using System.Text.Encodings.Web;
using System.Text.Json;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.GameData.Buildings;
using StardewValley.GameData.Crops;
using StardewValley.GameData.Machines;
using StardewValley.Internal;
using StardewValley.Inventories;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject=StardewValley.Object;
using ToolKind=Together.CoopToolLoadout.ToolKind;

namespace Together;

internal sealed partial class CoopHostDirector {
    private void Greet() {
        var peers=host.Peers.Values.Where(p=>p.ProtocolVersion==CoopProtocol.Version&&!greeted.GetValueOrDefault(p.PlayerId)).ToArray();
        if(peers.Length==0)return;
        foreach(var peer in peers.Where(p=>greeted.TryAdd(p.PlayerId,false))) {
            var permissions=new CoopPermissions{DailyGoldLimit=int.MaxValue};
            foreach(var (key,_,_) in CoopPermissions.Spec)permissions.ApplyKey(key,true);
            if(StrictStrawberryLock&&!Player.useSeparateWallets)permissions.AllowSpending=false;
            host.EnsurePeerPermissions(peer.PlayerId,permissions);
        }
        if(morningRally==null) {
            if(banter.HasValue)return;
            var farm=Game1.getFarm();
            var sisters=ChatSisters();
            if(config.CoopUseModel&&config.CoopChat) {
                if(sisters.Length==0)return;
                if(Time<620) {
                    int expectedSisters=farm.buildings.Count(b=>b.buildingType.Value=="Cabin"&&b.GetIndoors() is Cabin c&&!string.IsNullOrEmpty(c.owner?.Name));
                    if(sisters.Length<expectedSisters)return;
                }
            }
            string? strawberry=Season=="spring"?Game1.dayOfMonth switch {
                1=>"春13复活节可以买草莓种子，这段时间慢慢攒点钱",
                10=>"离春13复活节还有3天，准备冲刺攒草莓钱",
                12=>"明天就是春13复活节，今天把草莓预算留足",
                13=>"今天是复活节！上午9点去广场买草莓种子、参加寻蛋比赛",
                _=>null
            }:null;
            var (dry_crops,ripe_crops)=FarmCropWorkload(farm);
            if(TryStartBanter(new{mode="晨会",day=Game1.dayOfMonth,season=Season,weather=Weather(farm),gold=Player.Money,
                dry_crops,ripe_crops,
                blueprint_pct=BlueprintProgress(farm),
                egg_festival_note=strawberry,today_event=TodayEvent(farm),birthday_today=BirthdayToday(farm),
                yesterday=journal?.RecentSummaries(day-1,1).FirstOrDefault(n=>n.Day==day-1)?.Text,
                sisters=sisters.Select(p=>p.Name).ToArray(),my_recent_replies=recentSelf.ToArray()},true))return;
            morningRally="";
        }
        bool sendRally=config.CoopChat&&!morningRallySent&&morningRally.Length>0;
        if(sendRally) {
            morningRallySent=true;
            PublishHostSpeech(morningRally);
        }
        foreach(var peer in peers) {
            if(config.CoopChat&&peer.ChatSession.Length==0)continue;
            greeted[peer.PlayerId]=true;
            // Send the planning advice without logging another copy of the shared chat line.
            if(sendRally)host.SendOrder(peer.PlayerId,"advice",morningRally);
            else if(!config.CoopUseModel) {
                var farm=Game1.getFarm();
                bool mines=FarmhandPrompt.EffectiveBiasKey(peer.Persona)=="mine"||
                    CabinOwner(farm,1)?.UniqueMultiplayerID==peer.PlayerId;
                host.SendChatOrAdvice(peer.PlayerId,"advice",CoopFarmBlueprint.MorningDirective(Season,farm.IsRainingHere(),peer.Name,mines));
            }
        }
    }

    private static Farmer? CabinOwner(Farm farm,int slot)=>farm.buildings.Where(b=>b.buildingType.Value=="Cabin")
        .ElementAtOrDefault(slot)?.GetIndoors() is Cabin {owner:{isUnclaimedFarmhand:false} owner}?owner:null;

    private static string? TodayEvent(Farm farm) {
        var events=new List<string>(3);
        if(TodaySupportedFestival() is {} fest) {
            int minutes=fest.Opens%100;
            string opens=$"{fest.Opens/100}点"+(minutes!=0?$"{minutes}分":"");
            events.Add($"今天是{fest.Name}（{opens}去{FarmhandCompanion.LocationLabel(fest.Location)}参加）");
        }
        if(Game1.dayOfMonth==1&&Day>1) {
            string season=Season switch{"spring"=>"春季","summer"=>"夏季","fall"=>"秋季",_=>"冬季"};
            events.Add($"今天是{season}第1天，换季啦！");
        }
        if(farm.IsLightningHere())events.Add("今天打雷下雨");
        else if(Season=="winter"&&Game1.dayOfMonth==1)events.Add("冬天第一场雪");
        return events.Count>0?string.Join("；",events):null;
    }

    private string[] PresentSisters()=>host.Peers.Values.Where(p=>p.Running).Select(p=>p.Name).Distinct().ToArray();
    private static string Weather(Farm farm)=>farm.IsLightningHere()?"雷雨":farm.IsRainingHere()?"下雨":farm.IsSnowingHere()?"下雪":"晴朗";

    private void ResetBanter() {
        CancelHostPlan();nextHostPlan=default;hostTrip=null;recentChat.Clear();
        banterCancellation?.Cancel();banterCancellation?.Dispose();banterCancellation=null;
        banter=null;modelBudget=null;morningRally=null;morningRallySent=false;sisterChat=null;nextBanter=default;recentSelf.Clear();highlights.Clear();
        forwardToOtherSister=false;
        lastAnyChatAt=DateTime.UtcNow;banterRepliesInRow=spontaneousCountToday=lastSpontaneousWindow=0;
    }

    private void ShareHighlight(string fact) {
        if(config.CoopChat&&config.CoopUseModel&&!string.IsNullOrWhiteSpace(fact))highlights.Enqueue(fact);
    }

    private bool TryStartBanter(object observation,bool rally=false,string? speaker=null) {
        if(!config.CoopUseModel||!config.CoopChat||modelBudget==null)return false;
        string keyFile=Path.Combine(helper.DirectoryPath,config.ApiKeyFile);
        if(!File.Exists(keyFile))return false;
        banterCancellation=new();
        banter=(FarmhandPlanner.Chat(keyFile,config.Model,HostPersona(),observation,
            modelBudget,null,banterCancellation.Token,config.ModelApiMode,HostChatRules),rally,speaker);
        return true;
    }

    private void TickBanter() {
        if(banter is {} request) {
            if(!request.Task.IsCompleted)return;
            banter=null;banterCancellation!.Dispose();banterCancellation=null;
            var result=request.Task.IsCompletedSuccessfully?request.Task.Result:null;
            if(result?.BudgetReached==true)modelBudget=null;
            if(result?.Input is int input)
                monitor.Log($"联机房主模型聊天：输入 {input}，缓存命中 {result.CacheHit?.ToString()??"未知"}。",LogLevel.Trace);
            string line=config.CoopUseModel?CoopProtocol.Plain(result?.Text?.Replace("*",""),45):"";
            if(request.Rally){morningRally=line;return;}
            PublishHostSpeech(line,request.Speaker==null,request.Speaker);
        }
        var now=DateTime.UtcNow;
        if(!config.CoopChat||now<nextBanter||Time<1200&&morningRally==null)return;
        if(sisterChat is {} chat) {
            sisterChat=null;
            banterRepliesInRow=0;
            var chatSisters=ChatSisters();
            CoopPeerState? target=null;
            if(!chat.Text.Contains(Player.Name,StringComparison.Ordinal)) {
                target=chatSisters.FirstOrDefault(p=>p.Name!=chat.Speaker&&chat.Text.Contains(p.Name,StringComparison.Ordinal)&&
                    (chat.Text.StartsWith(p.Name,StringComparison.Ordinal)||IsQuestion(chat.Text)));
                if(target==null&&chatSisters.Length>=2&&chatSisters.Any(p=>p.Name==chat.Speaker)) {
                    forwardToOtherSister=!forwardToOtherSister;
                    if(forwardToOtherSister)target=chatSisters.FirstOrDefault(p=>p.Name!=chat.Speaker);
                }
            }
            if(target!=null)InviteFollowUp(target,chat.Speaker,chat.Text);
            else if(!TryStartBanter(new{mode="闲聊",speaker=chat.Speaker,incoming=chat.Text,time=Time,sisters=PresentSisters(),
                my_recent_replies=recentSelf.ToArray(),
                verified_notes=journal?.Recall(chat.Text,Day).Where(n=>n.Kind!="work_summary").ToArray()??Array.Empty<SidekickMemoryEntry>()},speaker:chat.Speaker))return;
            nextBanter=now.AddSeconds(25);
            return;
        }
        if(highlights.TryDequeue(out string? highlight)) {
            banterRepliesInRow=0;
            if(TryStartBanter(new{mode="分享经历",fact=highlight,time=Time,map=Map,sisters=PresentSisters(),my_recent_replies=recentSelf.ToArray(),
                intent="像跟伙伴们随口说话：有收获就分享，遇到挫折就吐槽，需要帮忙就直接开口。只根据 fact 说话。"}))
                nextBanter=now.AddSeconds(25);
            return;
        }
        int window=Time switch{>=1100 and <=1430=>1,>=1530 and <=1830=>2,>=1930 and <=2130=>3,_=>0};
        if(window==0||window==lastSpontaneousWindow||spontaneousCountToday>=3||now-lastAnyChatAt<TimeSpan.FromSeconds(65)||modelBudget==null)return;
        var sisters=PresentSisters();
        if(sisters.Length==0)return;
        nextBanter=now.AddSeconds(25);
        if(!TryStartBanter(new{mode="随口聊聊",time=Time,map=Map,activity=DescribeHostActivity(),
            weather=Weather(Game1.getFarm()),gold=Player.Money,stamina=(int)Player.Stamina,sisters,my_recent_replies=recentSelf.ToArray()}))return;
        spontaneousCountToday++;
        lastSpontaneousWindow=window;
        banterRepliesInRow=0;
    }

    private string DescribeHostActivity() {
        if(!executor.Busy)return "刚忙完手头的农活在农场转转";
        string Where(string map)=>FarmhandCompanion.LocationLabel(map);
        if(actionKey.StartsWith("geodes:",StringComparison.Ordinal))return "正在铁匠铺开晶洞";
        if(actionKey.StartsWith("museum:",StringComparison.Ordinal))return "正在去博物馆捐新发现";
        return Job switch {
            "player.fish"=>$"正在{Where(Map)}钓鱼",
            "player.work" when actionKey.StartsWith("forage:",StringComparison.Ordinal)=>$"正在{Where(Map)}采野果",
            "player.work" when actionKey.StartsWith("water:",StringComparison.Ordinal)=>"正在农场浇水",
            "player.work" when actionKey.StartsWith("harvest:",StringComparison.Ordinal)=>"正在农场收菜",
            _ when actionKey.StartsWith("mine:",StringComparison.Ordinal)=>"正在矿洞里探险挖矿",
            "player.build" or "player.upgrade_house" =>"正在安排农场新建筑",
            "player.work"=>"正在整理田地",
            "player.festival"=>"正在参加镇上的节日",
            "player.travel"=>$"正在{Where(Map)}赶路",
            _=>"正在忙农场的事"
        };
    }

    private CoopPeerState[] ChatSisters()=>host.Peers.Values.Where(p=>p.Running&&p.ChatSession.Length>0).OrderBy(p=>p.PlayerId).ToArray();
    private static bool IsQuestion(string line)=>line.Contains('？')||line.Contains('?');
    private void InviteFollowUp(CoopPeerState target,string speaker,string line) {
        if(banterRepliesInRow>=1)return;
        banterRepliesInRow++;
        host.SendOrder(target.PlayerId,"chat",line+BanterFollowUp+speaker);
    }

    private void PublishHostSpeech(string line,bool spontaneous=false,string? speaker=null) {
        if(!config.CoopChat||line.Length==0)return;
        while(recentSelf.Count>=10)recentSelf.Dequeue();
        recentSelf.Enqueue(line);
        nextBanter=DateTime.UtcNow.AddSeconds(25);
        RecordChat(Player.Name,"all","chat",line);
        Game1.chatBox?.addInfoMessage($"[{Player.Name}] {line}");
        host.RelaySisterSpeech(Player.Name,line,Player.UniqueMultiplayerID);
        if((spontaneous||speaker!=null&&IsQuestion(line))&&banterRepliesInRow<1&&ChatSisters() is {Length:>0} sisters) {
            var target=sisters.FirstOrDefault(p=>line.Contains(p.Name,StringComparison.Ordinal))??
                sisters.FirstOrDefault(p=>p.Name==speaker)??sisters[Math.Max(0,spontaneousCountToday-1)%sisters.Length];
            InviteFollowUp(target,Player.Name,line);
        }
    }
}
