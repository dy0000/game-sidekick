using HarmonyLib;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Objects;
using StardewValley.Tools;
using SObject=StardewValley.Object;

namespace Together;

internal sealed partial class FarmhandCompanion {
    private sealed record Turn(string Speaker,string Text);
    private static FarmhandCompanion? chatObserver;
    private readonly List<Turn> conversation=new();
    private readonly Queue<string> recentSelf=new();
    private readonly Queue<(FarmhandHost.Order Order,string? FollowUpSpeaker)> chatInbox=new();
    private Profile persona=new();
    private ISidekickMemory? journal;
    private string chatSession="",advice="",lastPlan="",pendingFind="",findItem="";
    private int adviceDay=-1,findDay=-1;
    private Dictionary<(string Id,int Quality),int> priorBag=new();
    private int priorMineLevel,mineRetreatHp;
    private bool pendingFindMilestone,replyIsFollowUp;
    private DateTime nextSpeech,nextChat;
    private Task<FarmhandPlanner.Reply>? chatReply;
    private bool walkingTogether,announcedArrival;
    private int? companyFishFrom;
    private string? waitingOutside;
    private SidekickMemoryEntry[] duePromises=Array.Empty<SidekickMemoryEntry>();
    private (Task<(SidekickMemoryEntry[] Promises,SidekickMemoryEntry? Summary)> Task,bool Remind)? journalLoad;
    private SidekickMemoryEntry? previousSummary;
    private bool morningReminder;
    private CancellationTokenSource? chatCancellation;

    private void BeginConversation() {
        if(session is not {} binding)return;
        persona=FarmhandPrompt.ResolveProfile(config.CoopPersona,config.CoopPersonaRole,config.CoopPersonaStyle,config.CoopPersonaPrompt);
        profilePrefix=FarmhandPrompt.ProfilePrefix(persona,config.CoopPersona,config.CoopPersonaPrompt);
        OpenJournal(binding);
        if(config.CoopChat)OpenChat(binding);
    }

    private void OpenJournal(Session binding) {
        bool challenge=!string.IsNullOrWhiteSpace(config.CoopChallengeDir);
        string? path=!config.CoopRemember?null:challenge
            ?FarmhandMemory.ChallengePath(Path.GetFullPath(config.CoopChallengeDir,helper.DirectoryPath),binding.Guest.Name)
            :Path.Combine(helper.DirectoryPath,"data","farmhand",$"{binding.Farm}-{binding.Host}-{binding.Guest.UniqueMultiplayerID}.json");
        string ns=$"stardew-valley:{binding.Farm}:{binding.Host}:{binding.Guest.UniqueMultiplayerID}";
        string provider=!config.CoopRemember?"none":challenge?"local_json":config.CoopMemoryProvider;
        journal=SidekickMemoryFactory.Create(provider,path,ns,config.CoopMemoryEndpoint,config.CoopMemoryTokenFile,
            message=>monitor.LogOnce(message,StardewModdingAPI.LogLevel.Warn),config.CoopSharedMemory?config.CoopPersona:null);
        LoadPromises();
    }

    private void OpenChat(Session binding) {
        greetPending=greeted!=(binding.Farm,binding.Host,binding.Guest.UniqueMultiplayerID);
        greetAfter=DateTime.UtcNow.AddSeconds(1.5);
        chatSession=Guid.NewGuid().ToString("N");nextSpeech=DateTime.UtcNow.AddSeconds(12);nextChat=default;
        SendSpeech("hello");
    }

    internal void SetChatEnabled(bool enabled) {
        config.CoopChat=enabled;
        if(!running||session is not {} binding)return;
        if(enabled){OpenChat(binding);return;}
        greetPending=false;chatSession="";
        CancelChat();chatInbox.Clear();conversation.Clear();pendingFind="";
    }

    internal void SetRememberEnabled(bool enabled) {
        config.CoopRemember=enabled;
        if(!running||session is not {} binding)return;
        CancelChat();ForgetThought();conversation.Clear();pendingFind="";
        OpenJournal(binding);
    }

    private void EndConversation(bool notify) {
        if(notify)SendSpeech("bye");
        chatSession="";CancelChat();
        greetPending=false;
        walkingTogether=announcedArrival=morningReminder=false;
        companyFishFrom=null;
        bringRodRequested=false;
        duePromises=Array.Empty<SidekickMemoryEntry>();
        journalLoad=null;previousSummary=null;
        conversation.Clear();chatInbox.Clear();journal=null;advice="";lastPlan="";pendingFind="";findItem="";adviceDay=findDay=-1;
    }

    private void CancelChat() {
        if(chatReply is {IsCompleted:false})drainingTasks.Add(chatReply);
        chatCancellation?.Cancel();chatCancellation?.Dispose();chatCancellation=null;chatReply=null;
    }

    private bool ChatPeerAvailable()=>chatSession.Length>0&&session is {} binding&&helper.Multiplayer.GetConnectedPlayer(binding.Host)?.GetMod(modId)!=null;

    private void SendSpeech(string kind,string text="") {
        if(!ChatPeerAvailable()||session is not {} binding)return;
        if(kind=="say"&&text.Length>0)SendEnvelope("chat",new CoopChatPacket("proactive",text));
        helper.Multiplayer.SendMessage(new FarmhandHost.Speech(kind,chatSession,text),FarmhandHost.ChatType,new[]{modId},new[]{binding.Host});
    }

    private void SayToHost(string? text,bool terminal=false) {
        string line=CoopProtocol.Plain(text);
        if(!running||line.Length==0||!ChatPeerAvailable())return;
        SendSpeech("say",terminal?line+CoopHostDirector.BanterFollowUp:line);
        Game1.chatBox?.addInfoMessage($"[{Game1.player.Name}] {line}");
        AddTurn(Game1.player.Name,line);
        while(recentSelf.Count>=10)recentSelf.Dequeue();
        recentSelf.Enqueue(line);
    }

    private void InstallConversationListener() {
        chatObserver=this;
        new Harmony(modId+".coop-guest-chat").Patch(AccessTools.Method(typeof(ChatBox),nameof(ChatBox.receiveChatMessage)),
            postfix:new HarmonyMethod(typeof(FarmhandCompanion),nameof(ObserveChat)));
    }

    private static void ObserveChat(long sourceFarmer,int chatKind,string message) {
        if(chatObserver is not {running:true} guest||!guest.config.CoopChat||!guest.OwnsGuest()||
            sourceFarmer==Game1.player.UniqueMultiplayerID||chatKind is not (ChatBox.chatMessage or ChatBox.userNotificationMessage))return;
        int close=message.IndexOf(']');
        if(message.StartsWith('[')&&close>1) {
            string label=message[1..close].Replace(" · AI","",StringComparison.Ordinal);
            if(FarmhandHost.IsSister(label)){guest.AddSisterTurn(label,message[(close+1)..]);return;}
        }
        if(chatKind==ChatBox.chatMessage&&Game1.GetPlayer(sourceFarmer,onlyOnline:true) is {} speaker)
            guest.AddSisterTurn(speaker.Name,message);
    }

    private void AddSisterTurn(string speaker,string text) {
        if(!FarmhandHost.IsSister(speaker)||speaker==Game1.player.Name)return;
        string line=CoopProtocol.Plain(text,144);
        if(line.Length>0)AddTurn(speaker,line);
    }

    private void AddTurn(string speaker,string text) {
        var turn=new Turn(speaker,FarmhandPrompt.Short(text,144));
        if(conversation.LastOrDefault()==turn)return;
        conversation.Add(turn);
        if(conversation.Count>FarmhandPrompt.ConversationTurns+1)conversation.RemoveAt(0);
    }

    private string CurrentAdvice()=>adviceDay==day?advice:"";

    private void LoadPromises(bool remind=true) {
        if(journal is HttpSidekickMemory remote) {
            if(remind){duePromises=Array.Empty<SidekickMemoryEntry>();previousSummary=null;morningReminder=false;}
            bool loadSummary=remind||journalLoad is {Remind:true};
            journalLoad=(ReadJournal(remote,day,loadSummary),loadSummary);
        } else {
            journalLoad=null;previousSummary=null;
            ApplyPromises(journal?.OpenPromises(day)??Array.Empty<SidekickMemoryEntry>(),remind);
        }
    }

    private static async Task<(SidekickMemoryEntry[] Promises,SidekickMemoryEntry? Summary)> ReadJournal(HttpSidekickMemory remote,int day,bool loadSummary) {
        await remote.PendingWrites().ConfigureAwait(false);
        var promises=remote.OpenPromisesAsync(day);
        var summaries=loadSummary?remote.RecentSummariesAsync(day-1,1):Task.FromResult(Array.Empty<SidekickMemoryEntry>());
        await Task.WhenAll(promises,summaries).ConfigureAwait(false);
        return (await promises.ConfigureAwait(false),(await summaries.ConfigureAwait(false)).FirstOrDefault());
    }

    private void ApplyPromises(SidekickMemoryEntry[] open,bool remind) {
        foreach(var promise in open.Where(p=>day-p.Day>2))journal!.ResolvePromise(promise.Text,"expired");
        duePromises=open.Where(p=>day-p.Day<=2&&FarmhandPrompt.PromiseDue(p,day)).ToArray();
        if(remind)morningReminder=duePromises.Any(p=>p.Day<day);
    }

    private string AdvicePriority() {
        string hint=CurrentAdvice();
        if(hint.Length==0)return "";
        var mentions=new[]{
            ("火山","volcano"),("献祭","bundle_donate"),("收集包","bundle_donate"),("社区中心","bundle_donate"),
            ("特别订单","order_donate"),("订单","order_donate"),("布告栏","order_donate"),
            ("姜岛","island"),("骷髅洞穴","skull_mine"),("沙漠矿洞","skull_mine"),("沙漠","desert"),
            ("钓鱼","fish"),("海边","fish"),("挖矿","mine"),("下矿","mine"),
            ("节日","festival_visit"),("夜市","festival_visit"),
            ("箱子","deposit"),("存箱","deposit"),("出货","ship"),
            ("动物","animal_care"),("喂鸡","animal_care"),("抚摸","animal_care"),
            ("机器","machine_collect"),("清障","clear_light"),("杂草","clear_light"),
            ("播种","plant"),("种菜","plant"),
            ("温室","greenhouse"),
            ("浇水","water"),("收获","harvest"),("摘菜","harvest"),("采集","forage"),("补水","refill")
        };
        foreach(var (word,kind) in mentions)if(hint.Contains(word,StringComparison.Ordinal))return kind;
        return "";
    }

    private string? ReceiveConversation(FarmhandHost.Order order) {
        if(!OwnsGuest()||!running)return "guest_not_running";
        if(!config.CoopChat||chatSession.Length==0)return "chat_disabled";
        if(order.Session.Length>0&&chatSession!=order.Session)return "stale_chat_session";
        int separator=order.Action=="chat"?order.Goal.IndexOf(CoopHostDirector.BanterFollowUp):-1;
        string text=CoopProtocol.Plain(separator<0?order.Goal:order.Goal[..separator]);
        if(text.Length==0)return "empty_text";
        if(chatInbox.Count>=4)return "chat_queue_full";
        chatInbox.Enqueue((order with{Goal=text},separator<0?null:order.Goal[(separator+1)..]));
        return null;
    }

    private void Answer(FarmhandHost.Order order,string? followUpSpeaker) {
        string text=order.Goal;
        string speaker=followUpSpeaker??Host()?.Name??"房主";
        AddTurn(FarmhandHost.IsSister(speaker)?speaker:"房主",text);
        if(followUpSpeaker!=null) {
            string key=ModelKeyFile();
            if(CanCallModel(key)) {
                StartChat(key,new{mode="接一句话",incoming=text,incoming_speaker=speaker,map=Map(),time=Game1.timeOfDay,
                    job=ActivityLabel(),recent_chat=conversation.SkipLast(1).ToArray(),my_recent_replies=recentSelf.ToArray(),
                    intent="直接接 incoming_speaker 的话，像当面和这位伙伴聊天。"},followUp:true);
            } else if(!config.CoopUseModel) {
                SayToHost(Fallback("chat",journal?.Recall(text,day)??Array.Empty<SidekickMemoryEntry>()),terminal:true);
                BumpSpeech();
            }
            return;
        }
        if(order.Action is "chat" or "advice"&&FarmhandPrompt.ChatPhrase(text) is "去共享箱拿鱼竿一起钓" or "从共享箱拿鱼竿一起钓") {
            if(!perms.AllowStorage||!perms.AllowFishing){RespondToHost("先在 F8 打开共享箱和钓鱼权限，我才能去拿竿。",text);return;}
            bringRodRequested=true;ForgetThought();waitUntil=nextDecision=default;
            RespondToHost("打算先去共享箱拿鱼竿，拿到再来会合。",text);return;
        }
        if(order.Action is "chat" or "advice"&&FarmhandPrompt.FishingInvitation(text) is int from) {
            if(CompanyFishingBlock() is {} why){RespondToHost(why,text);return;}
            companyFishFrom=from;
            if(from<=Game1.timeOfDay)walkingTogether=true;
            announcedArrival=false;waitingOutside=null;
            ForgetThought();waitUntil=nextDecision=default;
            RespondToHost(from>Game1.timeOfDay?"约好傍晚六点后会合，一起钓鱼。":"准备带鱼竿去房主选的水边一起钓。",text);return;
        }
        if(order.Action is "chat" or "advice"&&FarmhandPrompt.CompanyRequest(text) is {} mode) {
            if(mode=="play") {
                SetPlayAlong(true);
                RespondToHost("已经切到跟随陪玩，会在房主附近搭把手。",text);
            } else if(mode=="walk") {
                SwitchWalk(once:true,cancelUnrelated:true);
                RespondToHost("手头的事做完就来会合，和房主一起走。",text);
            } else {
                SetPlayAlong(false);
                RespondToHost("已经恢复自由活动，接下来去照料农场。",text);
            }
            return;
        }
        if(order.Action=="remember") {
            if(!config.CoopRemember){RespondToHost("长期记忆已关闭，无法保存这条记录。",text);return;}
            bool isPromise=text.Contains("明天",StringComparison.Ordinal)||text.Contains("记得帮",StringComparison.Ordinal)||text.Contains("别忘",StringComparison.Ordinal);
            if(isPromise){journal?.NotePromise(day,text);LoadPromises(false);}
            else journal?.Note(day,"preference",text);
            ForgetThought();nextModel=default;
            RespondToHost(journal?.Durable==true?(isPromise?"已经记进约定，按条件安排。":"已经记下这个偏好，规划农活时会参考。"):"这次暂时记着，长期记忆没能保存。",text);
            return;
        }
        if(order.Action=="forget") {
            bool ok=journal?.Forget(text)==true;
            if(ok)LoadPromises(false);
            ForgetThought();nextModel=default;
            RespondToHost(ok?$"已忘掉和“{FarmhandPrompt.Short(text,32)}”相关的记忆。":"没找到相关的记忆条目。",text);
            return;
        }
        if(order.Action=="advice") {
            advice=text;adviceDay=day;ForgetThought();nextDecision=default;nextModel=default;waitUntil=default;
            if(config.CoopRemember&&text.Contains("明天",StringComparison.Ordinal)){journal?.NotePromise(day,text);LoadPromises(false);}
        } else if(config.CoopRemember&&text.Contains("明天",StringComparison.Ordinal)&&(text.Contains("帮我",StringComparison.Ordinal)||text.Contains("记得",StringComparison.Ordinal)||text.Contains("先",StringComparison.Ordinal))&&!text.Contains('?')&&!text.Contains('？')) {
            journal?.NotePromise(day,text);LoadPromises(false);
        }
        string file=ModelKeyFile();
        if(!CanCallModel(file)) {
            if(!config.CoopUseModel)SayToHost(Fallback(order.Action,journal?.Recall(text,day)??Array.Empty<SidekickMemoryEntry>()));
            return;
        }
        if(chatReply!=null)return;
        var view=new Dictionary<string,object?> {
            ["goal"]=FarmhandPrompt.Short(goal,220),
            ["advice"]=order.Action=="advice"?null:FarmhandPrompt.Short(CurrentAdvice(),160),
            ["incoming"]=FarmhandPrompt.Short(text,250),
            ["incoming_speaker"]=speaker,
            ["mode"]=order.Action,
            ["map"]=FarmhandPrompt.Short(Map(),64),
            ["host_map"]=Host()?.currentLocation?.NameOrUniqueName,["walking_together"]=WantsCompany,
            ["time"]=Game1.timeOfDay,
            ["stamina"]=(int)Game1.player.Stamina,
            ["free_slots"]=FreeSlots(),
            ["enabled_abilities"]=perms.EnabledKeys(),
            ["job"]=ActivityLabel(),
            ["recent_chat"]=conversation.SkipLast(1).TakeLast(FarmhandPrompt.ConversationTurns).ToArray(),
            ["my_recent_replies"]=recentSelf.ToArray()
        };
        // Take the local part on the game thread; the model request awaits the remote part.
        var notes=journal?.RecallAsync(text,day)??Task.FromResult(Array.Empty<SidekickMemoryEntry>());
        StartChat(file,view,loadNotes:async()=>view["verified_notes"]=await notes.ConfigureAwait(false));
    }

    private void RespondToHost(string fact,string? incoming=null) {
        if(!config.CoopUseModel){SayToHost(fact);return;}
        string file=ModelKeyFile();
        if(chatReply==null&&ChatPeerAvailable()&&(incoming!=null||DateTime.UtcNow>=nextSpeech)&&CanCallModel(file))
            StartChat(file,new{mode="接话",fact,incoming,incoming_speaker=Host()?.Name,map=Map(),time=Game1.timeOfDay,
                recent_chat=conversation.ToArray(),my_recent_replies=recentSelf.ToArray(),intent="只用 fact 中的事实自然接话。"});
    }

    private void StartChat(string file,object view,bool followUp=false,Func<Task>? loadNotes=null) {
        replyIsFollowUp=followUp;
        chatCancellation=new();
        chatReply=FarmhandPlanner.Chat(file,config.Model,profilePrefix,view,guestBudget!,TracePath(),chatCancellation.Token,config.ModelApiMode,loadNotes:loadNotes);
    }

    private string Tone(string neutral,string cute,string playful,string quiet,string warm) {
        string meta=$"{config.CoopPersona} {config.CoopPersonaRole} {config.CoopPersonaStyle} {config.CoopPersonaPrompt}";
        if(meta.Contains("猫")||meta.Contains("喵")||meta.Contains("软萌")||meta.Contains("元气"))return cute;
        if(config.CoopPersona=="贴心恋人"||meta.Contains("恋人")||meta.Contains("温柔")||meta.Contains("贴心"))return warm;
        if(config.CoopPersona=="慢热朋友"||persona.Temperament.Sociability<40||meta.Contains("慢热")||meta.Contains("高冷")||meta.Contains("话少"))return quiet;
        if(config.CoopPersona is "钓鱼伙伴" or "钓鱼搭子" or "冒险伙伴" or "冒险搭子"||meta.Contains("损友")||meta.Contains("吐槽")||meta.Contains("搞笑")||meta.Contains("幽默")||meta.Contains("摸鱼"))return playful;
        return neutral;
    }

    private static string HumanizeSummary(string raw) {
        string s=raw.Trim();
        int prefix=s.IndexOf("天完成了：",StringComparison.Ordinal);
        if(s.StartsWith("第",StringComparison.Ordinal)&&prefix>=0)s=s[(prefix+5)..];
        if(s.StartsWith("我做了这些事：",StringComparison.Ordinal))s=s["我做了这些事：".Length..];
        if(!System.Text.RegularExpressions.Regex.IsMatch(s,@"\d+[格处份条次台件金]"))return s;
        var soft=new List<string>();
        if(s.Contains("浇水"))soft.Add("给地里的菜浇了水");
        if(s.Contains("收获"))soft.Add("收了些熟菜");
        if(s.Contains("采集"))soft.Add("在外面摘了些山货");
        if(s.Contains("清障"))soft.Add("清理了些杂草木石");
        if(s.Contains("钓鱼"))soft.Add("去水边钓了会儿鱼");
        if(s.Contains("动物"))soft.Add("照看了小动物");
        if(s.Contains("机器"))soft.Add("收拾了农场里的机器");
        if(s.Contains("存箱"))soft.Add("把东西整进了共享箱");
        if(s.Contains("出货"))soft.Add("放了些东西到出货箱");
        return soft.Count>0?string.Join("，",soft)+"。":s;
    }

    private string Fallback(string action,SidekickMemoryEntry[] notes) {
        if(action=="advice")return AdvicePriority().Length>0
            ?Tone("好嘞，我下一轮先按你说的来安排！","收到喵~这就先照你说的来！","行，听你的，我这就改道先干这个！","好，我按你说的调整。","好呀，我都听你的，这就去安排~")
            :Tone("收到，我会往这个方向安排的。","好呀，我记住这个方向啦喵~","行，记心里了，看情况我就这么干。","嗯，我会照着这个方向来。","收到啦，我会照着你喜欢的节奏来~");
        var input=conversation[^1].Text;
        bool yesterday=input.Contains("昨天",StringComparison.Ordinal);
        notes=notes.Where(n=>n.SourceGame==null&&(!yesterday||n.Day==day-1)).ToArray();
        if(yesterday&&previousSummary is {} previous&&previous.Day==day-1&&notes.All(n=>n.Kind!="work_summary"))
            notes=notes.Append(previous).ToArray();
        if(input.Contains("钓")&&notes.FirstOrDefault(n=>n.Kind=="find"&&n.Text.StartsWith("和你一起钓鱼")) is {} outing)return outing.Text;
        if((input.Contains("干了什么",StringComparison.Ordinal)||input.Contains("忙了什么",StringComparison.Ordinal)||input.Contains("做了什么",StringComparison.Ordinal))&&notes.FirstOrDefault(n=>n.Kind=="work_summary") is {} summary) {
            string did=HumanizeSummary(summary.Text);
            return Tone(
                $"昨天{did}干得还挺顺手！",
                $"昨天{did}是不是很能干喵~",
                $"昨天{did}可没偷懒哦！",
                $"昨天{did}",
                $"昨天{did}忙完心里可踏实啦~");
        }
        if((input.Contains("记得",StringComparison.Ordinal)||input.Contains("偏好",StringComparison.Ordinal)||input.Contains("约定",StringComparison.Ordinal)||input.Contains("明天",StringComparison.Ordinal))&&notes.FirstOrDefault(n=>n.Kind is "preference" or "promise") is {} pref) {
            string p=FarmhandPrompt.Short(pref.Text,36);
            return Tone(
                $"记得呢！你说过“{p}”，放心交给我吧。",
                $"记牢啦喵！你说过“{p}”，绝对不会忘的~",
                $"放心，我记性好着呢，“{p}”早就记小本本上了！",
                $"记得，“{p}”。",
                $"当然记得呀，“{p}”，我会一直留心的~");
        }
        if(yesterday||input.Contains("上次",StringComparison.Ordinal))return Tone(
            "那件事我这边没翻到记录，不过现在可以重新安排！",
            "呜，那件事我没翻到记录喵，你再告诉我一次吧~",
            "这茬我真没记下，要不你再给我提个醒？",
            "这边没翻到那条记录。",
            "那件事我一时没翻到记录呢，你再和我说说好不好~");
        if(input.Contains("在哪")||input.Contains("哪里"))return $"我在{LocationLabel(Map())}呢。"+(WantsCompany?"正往你这边过来。":"想一起逛的话叫我一声就行！");
        if(input.Contains("发现",StringComparison.Ordinal)&&notes.FirstOrDefault(n=>n.Kind=="find") is {} find)
            return Tone($"说到发现，我记得{find.Text}",$"嘿嘿，我还记得{find.Text}喵~",$"那可太有印象了，{find.Text}",$"记得{find.Text}",$"我记得呢，{find.Text}");
        if(PlanLine(job?.Kind) is {Length:>0} plan)return plan;
        return Tone(
            "我正在农场附近看看有什么要忙的，有事随时叫我！",
            "我正四处转悠找活干呢，想聊什么随时叫我喵~",
            "我这儿正寻思干点啥呢，有啥吩咐尽管说！",
            "我在看看附近有什么要做的。",
            "我正在农场里慢慢收拾呢，你想做什么都可以叫我呀~");
    }

    private void TickConversation() {
        if(journalLoad is {} load&&load.Task.IsCompleted) {
            journalLoad=null;
            try {
                var (promises,summary)=load.Task.GetAwaiter().GetResult();
                if(load.Remind)previousSummary=summary;
                ApplyPromises(promises,load.Remind);
            } catch(Exception e) {BoundaryLog.Failure("Load farmhand journal",e);}
        }
        if(greetPending&&session is {} s&&(chatInbox.Count>0||
            config.CoopUseModel&&DateTime.UtcNow>=greetAfter&&ChatPeerAvailable())) {
            greetPending=false;greeted=(s.Farm,s.Host,s.Guest.UniqueMultiplayerID);
            if(config.CoopRemember)Game1.player.modData[MetHostKey]=s.Host.ToString();
        } else if(!config.CoopUseModel)GreetOnJoining();
        if(chatReply is {IsCompleted:true} done) {
            chatReply=null;chatCancellation?.Dispose();chatCancellation=null;
            var reply=done.GetAwaiter().GetResult();
            LogModelOutcome("对话",reply.Input,reply.CacheHit,reply.BudgetReached,reply.Error);
            string line=CoopProtocol.Plain(reply.Text);
            if(line.Length>0)SayToHost(line,terminal:replyIsFollowUp);
            BumpSpeech();
        }
        if(chatReply==null&&thought?.Reply.IsCompleted!=false&&DateTime.UtcNow>=nextChat&&chatInbox.TryPeek(out var incoming)&&
            (incoming.FollowUpSpeaker==null||DateTime.UtcNow>=nextSpeech)) {
            chatInbox.Dequeue();nextChat=DateTime.UtcNow.AddSeconds(2);Answer(incoming.Order,incoming.FollowUpSpeaker);
        }
        if(morningReminder&&!greetPending&&chatReply==null&&chatInbox.Count==0&&thought?.Reply.IsCompleted!=false&&
            DateTime.UtcNow>=nextSpeech&&ChatPeerAvailable()) {
            morningReminder=false;
            if(duePromises.LastOrDefault(p=>p.Day<day) is {} p) {
                string txt=FarmhandPrompt.Short(p.Text,36);
                string file=ModelKeyFile();
                if(CanCallModel(file))StartChat(file,new{mode="早安约定",promise=txt,map=Map(),time=Game1.timeOfDay,recent_chat=conversation.ToArray(),
                    my_recent_replies=recentSelf.ToArray()});
                else if(!config.CoopUseModel) {
                    SayToHost(Tone(
                        $"早呀，还记得你说的“{txt}”，我这就安排上！",
                        $"早呀喵！还记着你说的“{txt}”，这就去办~",
                        $"放心，你托我的“{txt}”我没忘，这就开工！",
                        $"记得“{txt}”，我去安排。",
                        $"早呀~你说的“{txt}”我都记着呢，这就去忙啦。"));
                    BumpSpeech();
                }
            }
        }
        if(pendingFind.Length==0)return;
        if(findDay!=day){pendingFind="";return;}
        if(chatReply==null&&chatInbox.Count==0&&thought?.Reply.IsCompleted!=false&&DateTime.UtcNow>=nextSpeech&&ChatPeerAvailable()) {
            string file=ModelKeyFile();
            if(CanCallModel(file)) {
                StartChat(file,new{mode="分享发现",fact=pendingFind,map=Map(),time=Game1.timeOfDay,recent_chat=conversation.ToArray(),
                    my_recent_replies=recentSelf.ToArray(),
                    intent="像跟伙伴随口聊刚经历的事：有收获就开心分享，遇到挫折就轻松吐槽。只说 fact 里发生的事。"});
            } else if(!config.CoopUseModel) {SayToHost(pendingFind);BumpSpeech();}
            pendingFind="";
        }
    }

    private void BumpSpeech()=>nextSpeech=DateTime.UtcNow.AddSeconds(Math.Clamp(60-persona.Temperament.Sociability/4,35,55));

    private void SharePlan(string kind) {
        if(config.CoopUseModel)return;
        if(kind==lastPlan||pendingFind.Length>0||chatReply!=null||DateTime.UtcNow<nextSpeech||!ChatPeerAvailable())return;
        string line=PlanLine(kind);
        if(line.Length==0)return;
        lastPlan=kind;SayToHost(line);BumpSpeech();
    }

    private static string PlanLine(string? kind)=>kind switch {
        "water"=>"这边还有没浇的作物，我去批量照顾一片。",
        "harvest"=>"有一片作物熟了，我去收一部分，给你留出干活的位置。",
        "refill" or "refill_walk"=>"水壶没水了，我先去补点水。",
        "forage" or "explore"=>"我去附近找些采集物，看看能不能发现好东西。",
        "deposit"=>"背包带了不少东西，我先去共享箱放一趟。",
        "bundle_donate"=>"包里有社区中心收集包要的东西，我去帮忙献祭一下。",
        "order_donate"=>"包里有特别订单要的材料，我去投递箱交一下。",
        "ship"=>"我去把可出货的产出放进出货箱。",
        "animal_care"=>"我去照料一下农场的小动物们。",
        "machine_collect"=>"有机器做好了，我去帮忙收一下。",
        "fish"=>"手头农活先告一段落，我去水边钓会儿鱼。",
        "transport"=>"我去乘车或搭船出发啦。",
        "mine"=>"我去矿洞探探路，顺便攒点矿石，注意血量会早点撤回来。",
        "volcano"=>"我去姜岛火山探探路，注意血量会早点撤回来。",
        "sleep"=>"我到自己的小屋了，准备按联机流程一起休息。",
        _=>""
    };

    private void PrepareFind(Job target) {
        if(target.Kind is "mine" or "mine_nodes" or "mine_leave") {
            priorMineLevel=MineShaft.lowestLevelReached;
            mineRetreatHp=MineEvacuateHp();
        }
        if(target.Kind is "fish" or "mine" or "mine_nodes" or "mine_leave" or "forage" or "harvest")
            priorBag=SnapshotBag();
        findItem=target.Kind switch {
            "forage" when Game1.currentLocation.objects.TryGetValue(target.Tile.ToVector2(),out var obj)=>obj.QualifiedItemId,
            "harvest" when Game1.currentLocation.terrainFeatures.TryGetValue(target.Tile.ToVector2(),out var tf)&&tf is StardewValley.TerrainFeatures.HoeDirt {crop:not null} soil=>ItemRegistry.QualifyItemId(soil.crop.indexOfHarvest.Value)??"",
            _=>""
        };
    }

    internal static Dictionary<(string Id,int Quality),int> SnapshotBag()=>Game1.player.Items.OfType<Item>()
        .GroupBy(i=>(i.QualifiedItemId,i.Quality)).ToDictionary(g=>g.Key,g=>g.Sum(i=>i.Stack));

    internal static IEnumerable<(Item Item,int Count)> BagGains(Dictionary<(string Id,int Quality),int> before)=>Game1.player.Items.OfType<Item>()
        .GroupBy(i=>(i.QualifiedItemId,i.Quality))
        .Select(g=>(Item:g.First(),Count:g.Sum(i=>i.Stack)-before.GetValueOrDefault(g.Key)))
        .Where(g=>g.Count>0);

    internal static string QualityLabel(int quality)=>quality switch {4=>"铱星品质的",2=>"金星品质的",1=>"银星品质的",_=>""};
    private static bool FishingTreasure(Item item)=>item is MeleeWeapon or Ring||
        item is SObject o&&(o.Category==SObject.GemCategory||o.Category==-12||o.Type=="Arch"||Utility.IsGeode(o));
    internal static bool RareMineLoot(Item item)=>item is SObject o&&
        (o.Category==SObject.GemCategory||Utility.IsGeode(o)||o.QualifiedItemId is "(O)74" or "(O)384" or "(O)386" or "(O)909");
    internal static int NewMineElevator(int before)=>Game1.currentLocation is MineShaft {mineLevel:var floor}&&
        floor>before&&floor<=120&&floor%5==0&&MineShaft.lowestLevelReached>=floor?floor:0;

    private void RecordFind(Job target) {
        if(findItem.Length==0)return;
        if(BagGains(priorBag).Where(g=>g.Item.QualifiedItemId==findItem)
            .Select(g=>g.Item).OrderByDescending(i=>i.Quality).FirstOrDefault() is not {} found)return;
        string fact=$"在{LocationLabel(target.Map)}{(target.Kind=="forage"?"采到":"摘到")}了{QualityLabel(found.Quality)}{found.DisplayName}。";
        NoteFind(fact,found.DisplayName,share:target.Kind=="forage"||found.Quality>=2);
    }

    internal static IEnumerable<(string Fact,string Subject,bool Milestone)> FishingFinds(
        Dictionary<(string Id,int Quality),int> before,string map,int caught,PlayerAction action,bool includeOrdinary,bool withHost=false) {
        var gains=BagGains(before).Select(g=>g.Item).ToArray();
        string where=(withHost?"和你一起钓鱼时，我在":"在")+LocationLabel(map);
        string treasure=string.Join("、",gains.Where(FishingTreasure).Select(i=>i.DisplayName).Distinct());
        if(treasure.Length>0)yield return ($"{where}钓鱼开出宝箱，捞到了{treasure}！","钓鱼宝藏",true);
        var fish=gains.OfType<SObject>().Where(o=>o.Category==SObject.FishCategory).ToArray();
        string rare=string.Join("、",fish.Where(o=>o.Quality>=2||o.sellToStorePrice()>=120)
            .Select(o=>QualityLabel(o.Quality)+o.DisplayName).Distinct());
        if(rare.Length>0)yield return ($"{where}钓到了{rare}！","钓鱼好货",true);
        else if(caught>0&&includeOrdinary) {
            string names=string.Join("、",fish.Select(o=>o.DisplayName).Distinct());
            yield return ($"{where}钓到了{(names.Length>0?names:"鱼")}（共 {caught} 条）。","钓鱼收获",false);
        }
        if(caught==0&&fish.Length==0&&action.status is "succeeded" or "failed") {
            string trash=string.Join("、",gains.OfType<SObject>().Where(o=>o.Category==SObject.junkCategory).Select(o=>o.DisplayName).Distinct());
            if(trash.Length>0)yield return ($"{where}钓了半天一条鱼没上钩，光拉上来{trash}……","钓鱼空军",true);
            else if(action.error is "no_reachable_native_cast_site" or "location_not_fishable")
                yield return ($"{where}没找到能下竿的地方，白跑一趟啦！","钓鱼空军",false);
            else yield return ($"{where}蹲着钓了半天一条鱼都没钓着，今天空军啦！","钓鱼空军",false);
        }
    }

    private void RecordFishFind(string map,int caught,PlayerAction action,bool withHost) {
        var finds=FishingFinds(priorBag,map,caught,action,includeOrdinary:true,withHost:withHost).ToArray();
        // Keep each journal subject, but share one account if the same trip yielded several finds.
        for(int i=0;i<finds.Length;i++) {
            var find=finds[i];
            NoteFind(find.Fact,withHost&&find.Subject=="钓鱼收获"?"同行钓鱼":find.Subject,share:i==0,milestone:find.Milestone,
                shareFact:i==0&&finds.Length>1?string.Concat(finds.Select(f=>f.Fact)):null);
        }
    }

    internal static string MineTreasureFind(int floor,Dictionary<(string Id,int Quality),int> before) {
        string loot=string.Join("、",BagGains(before).Select(g=>g.Item.DisplayName).Distinct());
        return $"打开了矿洞第 {floor} 层的宝箱"+(loot.Length>0?$"，拿到了{loot}！":"！");
    }

    private void RecordMineFind(bool retreated) {
        var gains=BagGains(priorBag).Where(g=>RareMineLoot(g.Item)||g.Item.QualifiedItemId is "(O)378" or "(O)380").ToArray();
        string haul=gains.Length==0?"":$"在矿洞捡到了{string.Join("、",gains.Select(g=>$"{g.Count} 份{g.Item.DisplayName}"))}。";
        int floor=NewMineElevator(priorMineLevel);
        if(retreated&&Game1.player.health<=mineRetreatHp)
            NoteFind(haul+"矿洞里血量见底了，赶紧先溜回地面缓一口气，差点交代在下面啦！","矿洞撤退",milestone:true);
        else if(floor>0)
            NoteFind(haul+$"在矿洞打到了第 {floor} 层，开出了新的电梯层。","矿洞电梯",milestone:true);
        else if(haul.Length>0)NoteFind(haul,"矿洞收获",milestone:gains.Any(g=>RareMineLoot(g.Item)));
    }

    private void NoteFind(string fact,string subject,bool share=true,bool milestone=false,string? shareFact=null) {
        bool noted=journal?.Note(day,"find",fact,subject)==true;
        if(config.CoopChat&&share&&(milestone||noted||!config.CoopRemember)&&
            (milestone||!pendingFindMilestone||pendingFind.Length==0||findDay!=day)) {
            pendingFind=shareFact??fact;findDay=day;pendingFindMilestone=milestone;
        }
    }

    internal static string LocationLabel(string map)=>map switch {
        _ when ContextReadyHome(map)=>"自己的小屋","FarmHouse"=>"房主家",
        "Farm"=>"农场","Greenhouse"=>"温室","Forest"=>"森林","Backwoods"=>"深林小路",
        "Desert"=>"卡利科沙漠","DesertFestival"=>"沙漠节","SkullCave"=>"骷髅洞穴","SandyHouse"=>"绿洲商店",
        "BoatTunnel"=>"威利船屋","FishShop"=>"威利鱼店","IslandSouth"=>"姜岛南滩","IslandWest"=>"姜岛农场",
        "IslandNorth"=>"姜岛北部","IslandEast"=>"姜岛丛林","IslandSouthEast"=>"姜岛海湾",
        "CommunityCenter"=>"社区中心","Caldera"=>"火山锻造台","ScienceHouse"=>"罗宾木匠店","Blacksmith"=>"铁匠铺","WizardHouse"=>"法师塔",
        _ when VolcanoDungeon.IsGeneratedLevel(map)=>$"姜岛火山 {map[14..]} 层",
        "BusStop"=>"巴士站","Beach"=>"海滩","Mountain"=>"山区湖边","Town"=>"小镇","Mine"=>"矿洞","Saloon"=>"星之果实餐吧","ArchaeologyHouse"=>"博物馆",_=>"附近"
    };
    private static bool ContextReadyHome(string map)=>StardewModdingAPI.Context.IsWorldReady&&Game1.IsClient&&map==Home();
}
