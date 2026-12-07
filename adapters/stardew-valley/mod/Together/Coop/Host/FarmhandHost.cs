using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Objects;

namespace Together;

public sealed class CoopHostSaveData {
    public Dictionary<long,CoopPermissions> Permissions {get;set;}=new();
    public Dictionary<long,string> Goals {get;set;}=new();
    public List<CoopChestRef> SharedChests {get;set;}=new();
    public List<CoopZone> WorkZones {get;set;}=new();
}

internal sealed class CoopPeerState {
    internal long PlayerId {get;set;}
    internal string Name {get;set;}="农场伙伴";
    internal string ModVersion {get;set;}="";
    internal int ProtocolVersion {get;set;}=1;
    internal string Persona {get;set;}="农场伙伴";
    internal string ChatSession {get;set;}="";
    internal bool Running {get;set;}
    internal bool PlayAlong {get;set;}
    internal string Phase {get;set;}="待命";
    internal string Map {get;set;}="";
    internal int X {get;set;}
    internal int Y {get;set;}
    internal int Stamina {get;set;}
    internal int MaxStamina {get;set;}=270;
    internal int Health {get;set;}
    internal int MaxHealth {get;set;}=100;
    internal int FreeSlots {get;set;}=12;
    internal string CurrentJob {get;set;}="待安排";
    internal string Goal {get;set;}="";
    internal int CallsUsed {get;set;}
    internal int CallsLimit {get;set;}=int.MaxValue;
    internal string BlockedReason {get;set;}="";
    internal bool SeparateWallets {get;set;}
    internal int Money {get;set;}
    internal CoopPermissions Permissions {get;set;}=new();
    internal DateTime LastSeen {get;set;}=DateTime.UtcNow;
    internal string LastAckText {get;set;}="";
    internal List<string> RecentChat {get;set;}=new();
    internal List<string> RecentAlerts {get;set;}=new();
}

internal sealed partial class FarmhandHost {
    internal const string MessageType="together/farmhand-order/v1";
    internal const string ChatType="together/farmhand-chat/v1";
    internal const string SaveKey="together-coop-host-v1";
    internal const string SharedChestKey="stardewagent.together/chest-role";
    internal event Action<string,string,string,string>? ChatLogged;

    internal sealed record Order(string Action,string Goal="",string Session="");
    internal sealed record Speech(string Kind,string Session,string Text="");

    internal static string Plain(string? text,int limit=250)=>CoopProtocol.Plain(text,limit);
    internal static bool IsHost()=>Context.IsWorldReady&&Context.IsMultiplayer&&!Context.IsSplitScreen&&Context.IsMainPlayer;

    private readonly IModHelper helper;
    private readonly IMonitor monitor;
    private readonly string modId,modVersion;
    private readonly Config config;
    private readonly CoopEventRing? eventRing;
    private readonly CoopReceiptBook? receiptBook;
    private readonly CoopAutoSummon? autoSummon;
    private readonly Dictionary<long,CoopPeerState> peers=new();
    private CoopHostSaveData hostData=new();
    private long outSeq;
    private SpriteFont? hudFont;
    private Rectangle hudBounds;
    private bool hudCollapsed;

    private SpriteFont HudFont {
        get {hudFont??=Game1.content.Load<SpriteFont>("Fonts/SmallFont.zh-CN");hudFont.LineSpacing=24;return hudFont;}
    }

    internal IReadOnlyDictionary<long,CoopPeerState> Peers=>peers;
    internal CoopHostSaveData SavedData=>hostData;
    internal bool AutoSummonEnabled=>config.CoopAutoSummon;
    internal int CabinCount=>autoSummon?.CountCabins()??0;

    internal (bool Ok,string Message) SummonPartner()=>autoSummon!=null
        ?autoSummon.SummonPartner(automatic:false)
        :(false,"自动召唤模块未初始化。");

    internal bool ToggleAutoSummon()=>SetAutoSummon(!AutoSummonEnabled);

    internal bool SetAutoSummon(bool enabled) {
        config.CoopAutoSummon=enabled;
        var current=Newtonsoft.Json.Linq.JObject.FromObject(config);
        var latest=helper.Data.ReadJsonFile<Newtonsoft.Json.Linq.JObject>("config.json")??current;
        latest[nameof(Config.CoopAutoSummon)]=enabled;
        helper.Data.WriteJsonFile("config.json",latest);
        return config.CoopAutoSummon;
    }

    internal FarmhandHost(IModHelper helper,IMonitor monitor,string modId,string modVersion,Config config,CoopEventRing? eventRing=null,CoopReceiptBook? receiptBook=null,CoopAutoSummon? autoSummon=null) {
        this.helper=helper;this.monitor=monitor;this.modId=modId;this.modVersion=modVersion;this.config=config;this.eventRing=eventRing;this.receiptBook=receiptBook;this.autoSummon=autoSummon;
    }

    internal void Install() {
        helper.Events.GameLoop.SaveLoaded+=(_,_)=>{
            peers.Clear();
            if(IsHost()) {
                try{hostData=helper.Data.ReadSaveData<CoopHostSaveData>(SaveKey)??new();}
                catch(Exception boundaryError) when(boundaryError is Newtonsoft.Json.JsonException or InvalidOperationException or IOException or UnauthorizedAccessException){BoundaryLog.Failure("Load co-op host save",boundaryError);hostData=new();}
            }
        };
        helper.Events.GameLoop.Saving+=(_,_)=>{
            if(IsHost()) {
                try{helper.Data.WriteSaveData(SaveKey,hostData);}catch(Exception e){monitor.Log($"联机房主配置保存失败：{e.Message}",LogLevel.Warn);}
            }
        };
        helper.Events.GameLoop.ReturnedToTitle+=(_,_)=>{peers.Clear();hostData=new();hudBounds=Rectangle.Empty;};
        helper.Events.Multiplayer.PeerDisconnected+=(_,e)=>peers.Remove(e.Peer.PlayerID);
        helper.Events.Multiplayer.PeerConnected+=(_,e)=>{
            if(!IsHost()||e.Peer.GetMod(modId)==null)return;
            // Ping newly connected Together peer so it announces itself if running.
            SendEnvelope(e.Peer.PlayerID,"ping",new{host=Game1.player.Name,version=modVersion});
        };
        helper.Events.Multiplayer.ModMessageReceived+=(_,e)=>OnMessage(e);
        helper.Events.Display.RenderedHud+=(_,e)=>DrawHostHud(e.SpriteBatch);
        helper.Events.Input.ButtonPressed+=(_,e)=>{
            if(!IsHost()||e.Button!=SButton.MouseLeft||Game1.activeClickableMenu!=null||hudBounds.Width<=0)return;
            var at=new Point(Game1.getMouseX(true),Game1.getMouseY(true));
            if(!hudBounds.Contains(at))return;
            helper.Input.Suppress(e.Button);
            if(at.Y<hudBounds.Y+38)hudCollapsed=!hudCollapsed;
        };
        helper.Events.GameLoop.GameLaunched+=(_,_)=>RegisterChatCommand();
    }

    private void RegisterChatCommand() {
        string command=modId+"_chat";
        if(ChatCommands.Exists(command))return;
        ChatCommands.Register(command,(args,chat)=>{
            if(!IsHost())return;
            var words=args.Skip(1).ToList();
            if(words.Count==0){chat.addInfoMessage("用法：/ai <聊天>、/ai 建议 <方向>、/ai 记住 <偏好>、/ai 忘掉 <关键词>、/ai 状态。多个帮手时先写 @玩家ID。按 F8 打开联机管理面板。");return;}
            if(words[0]=="状态"||words[0].Equals("status",StringComparison.OrdinalIgnoreCase)) {
                if(peers.Count==0){chat.addInfoMessage("暂无在线的 AI 帮手。请先在帮手端按 F8 启动。");return;}
                foreach(var p in peers.Values)chat.addInfoMessage($"[{p.Name}({p.PlayerId})] {(p.Running?"运行":"暂停")} · {p.Map} · {p.CurrentJob} · 体力 {p.Stamina} · 空槽 {p.FreeSlots}");
                return;
            }
            long id;
            if(words[0].StartsWith('@')) {
                string target=words[0][1..];
                if(target.Length==0){chat.addErrorMessage("请在 @ 后写伙伴名字或玩家 ID。");return;}
                bool numeric=long.TryParse(target,out _);
                var resolved=CoopPeerResolver.Resolve(peers.ToDictionary(p=>p.Key,p=>p.Value.Name),numeric?target:null,numeric?null:target);
                if(resolved.PeerId==0){chat.addErrorMessage(resolved.RejectionCode=="ambiguous_peer"?"有同名伙伴，请用 @玩家ID。":"找不到这个在线伙伴。");return;}
                id=resolved.PeerId;
                words.RemoveAt(0);
            } else if(peers.Count==1)id=peers.Keys.Single();
            else {chat.addErrorMessage(peers.Count==0?"没有在线的 AI 帮手。请先在帮手端按 F8。":"有多个 AI，请用 /ai @伙伴名字 <内容>。同名时用玩家 ID。");return;}
            string action=words.FirstOrDefault() switch {"建议" or "advise"=>"advice","记住" or "remember"=>"remember","忘掉" or "forget"=>"forget",_=>"chat"};
            if(action!="chat")words.RemoveAt(0);
            string text=Plain(string.Join(" ",words));
            if(text.Length==0)return;
            SendChatOrAdvice(id,action,text);
            chat.addInfoMessage($"[我 → {peers[id].Name}] {text}");
        },_=>"和正在联机的 AI 农场帮手聊天、给建议或查状态（按 F8 打开管理面板）。",aliases:ChatCommands.Exists("ai")?null:new[]{"ai"},mainOnly:true,multiplayerOnly:true,cheatsOnly:false);
    }

    private CoopPeerState GetOrCreatePeer(long id) {
        string name=Plain(Game1.GetPlayer(id,onlyOnline:true)?.Name,40);
        if(!peers.TryGetValue(id,out var state)) {
            state=new CoopPeerState{PlayerId=id,Name=name.Length>0?name:"农场伙伴"};
            if(hostData.Permissions.TryGetValue(id,out var savedPerm))state.Permissions=savedPerm.Clone();
            if(hostData.Goals.TryGetValue(id,out var savedGoal))state.Goal=savedGoal;
            peers[id]=state;
        } else if(name.Length>0)state.Name=name;
        state.LastSeen=DateTime.UtcNow;
        return state;
    }

    private void OnMessage(ModMessageReceivedEventArgs e) {
        if(!IsHost()||e.FromModID!=modId||helper.Multiplayer.GetConnectedPlayer(e.FromPlayerID)?.GetMod(modId)==null)return;
        if(e.Type==CoopProtocol.MessageType) {
            CoopEnvelope? env;
            try{env=e.ReadAs<CoopEnvelope>();}catch(Exception boundaryError) when(boundaryError is Newtonsoft.Json.JsonException or InvalidOperationException){BoundaryLog.Failure("Read co-op host message",boundaryError);return;}
            if(env==null)return;
            if(env.Version!=CoopProtocol.Version) {
                Game1.chatBox?.addErrorMessage($"[同行联机] 帮手 {e.FromPlayerID} 协议版本不兼容（收到 v{env.Version}，本机 v{CoopProtocol.Version}），请更新到同版本。");
                return;
            }
            var peer=GetOrCreatePeer(e.FromPlayerID);
            peer.ProtocolVersion=CoopProtocol.Version;
            if(env.SessionId.Length>0&&env.SessionId!="nosession")peer.ChatSession=env.SessionId;
            if(env.Type=="hello"&&CoopProtocol.TryUnpack<CoopHello>(env,"hello",out var hello)&&hello!=null) {
                peer.Name=hello.Name.Length>0?hello.Name:peer.Name;
                peer.ModVersion=hello.ModVersion;peer.Persona=hello.Persona;peer.Running=hello.Running;
                if(!hostData.Permissions.ContainsKey(e.FromPlayerID))peer.Permissions=hello.Permissions.Clone();
                var ack=new CoopHelloAck(Plain(Game1.player.Name,40),modVersion,
                    hostData.Permissions.TryGetValue(e.FromPlayerID,out var pOv)?pOv:null,
                    hostData.SharedChests.ToArray(),
                    hostData.Goals.TryGetValue(e.FromPlayerID,out var gOv)?gOv:null,
                    Game1.player.useSeparateWallets,
                    hostData.WorkZones.ToArray());
                SendEnvelope(e.FromPlayerID,"hello_ack",ack);
                eventRing?.Push("peer_online",e.FromPlayerID.ToString(),peer.Name,$"{peer.Name} 已上线（{peer.Persona}）",new Dictionary<string,object?>{["persona"]=peer.Persona,["running"]=peer.Running,["version"]=peer.ModVersion});
                return;
            }
            if(env.Type=="heartbeat"&&CoopProtocol.TryUnpack<CoopHeartbeat>(env,"heartbeat",out var hb)&&hb!=null) {
                if(env.SessionId=="nosession")peer.ChatSession="";
                peer.Running=hb.Running;peer.PlayAlong=hb.PlayAlong;peer.Phase=hb.Phase;peer.Map=hb.Map;peer.X=hb.X;peer.Y=hb.Y;
                peer.Stamina=hb.Stamina;peer.MaxStamina=hb.MaxStamina;peer.Health=hb.Health;peer.MaxHealth=hb.MaxHealth;
                peer.FreeSlots=hb.FreeSlots;peer.CurrentJob=hb.CurrentJob;peer.Goal=hb.Goal;
                peer.CallsUsed=hb.CallsUsed;peer.CallsLimit=hb.CallsLimit;peer.BlockedReason=hb.BlockedReason;
                peer.Permissions=hb.Permissions.Clone();peer.Persona=hb.Persona;
                peer.SeparateWallets=hb.SeparateWallets;peer.Money=hb.Money;
                return;
            }
            if(env.Type=="order_ack"&&CoopProtocol.TryUnpack<CoopOrderAck>(env,"order_ack",out var oAck)&&oAck!=null) {
                peer.LastAckText=oAck.Accepted?$"已生效 ({oAck.EffectiveState})":$"被拒绝 ({oAck.Reason})";
                receiptBook?.ApplyOrderAck(oAck.OrderId,oAck.Accepted,oAck.Reason,oAck.EffectiveState,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                monitor.Log($"帮手 {peer.Name} 回执 [{oAck.OrderId}]：{peer.LastAckText}",LogLevel.Debug);
                eventRing?.Push("order_ack",e.FromPlayerID.ToString(),peer.Name,peer.LastAckText,new Dictionary<string,object?>{["order_id"]=oAck.OrderId,["accepted"]=oAck.Accepted,["state"]=oAck.EffectiveState,["reason"]=oAck.Reason});
                return;
            }
            if(env.Type=="alert"&&CoopProtocol.TryUnpack<CoopAlert>(env,"alert",out var alert)&&alert!=null) {
                ChatLogged?.Invoke(peer.Name,Game1.player.Name,"alert",alert.Message);
                string line=$"[{alert.Code}] {Plain(alert.Message,160)}";
                peer.BlockedReason=alert.Code;
                peer.RecentAlerts.Add(line);if(peer.RecentAlerts.Count>8)peer.RecentAlerts.RemoveAt(0);
                Game1.addHUDMessage(new HUDMessage($"[{peer.Name} 提醒] {Plain(alert.Message,90)}",HUDMessage.error_type));
                eventRing?.Push("alert",e.FromPlayerID.ToString(),peer.Name,Plain(alert.Message,200),new Dictionary<string,object?>{["code"]=alert.Code,["map"]=alert.Map,["x"]=alert.X,["y"]=alert.Y});
                return;
            }
            if(env.Type=="chat"&&CoopProtocol.TryUnpack<CoopChatPacket>(env,"chat",out var chatPkt)&&chatPkt!=null) {
                ChatLogged?.Invoke(peer.Name,Game1.player.Name,"chat",chatPkt.Text);
                string txt=Plain(chatPkt.Text);
                if(txt.Length>0){
                    peer.RecentChat.Add($"{peer.Name}：{txt}");if(peer.RecentChat.Count>16)peer.RecentChat.RemoveAt(0);
                    eventRing?.Push("peer_chat",e.FromPlayerID.ToString(),peer.Name,txt,new Dictionary<string,object?>{["mode"]=chatPkt.Mode});
                }
                return;
            }
            if(env.Type=="event_notice"&&CoopProtocol.TryUnpack<CoopEventNotice>(env,"event_notice",out var notice)&&notice!=null) {
                ChatLogged?.Invoke(peer.Name,Game1.player.Name,notice.Kind,notice.Text);
                var data=new Dictionary<string,object?>();
                if(notice.Kind=="usage") {
                    data["request_id"]=notice.RequestId;data["model"]=notice.Model;data["input_tokens"]=notice.InputTokens;
                    data["output_tokens"]=(int?)null;data["cache_read_tokens"]=notice.CacheReadTokens;
                } else if(notice.Day>0) data["day"]=notice.Day;
                eventRing?.Push(notice.Kind,e.FromPlayerID.ToString(),peer.Name,notice.Text,data);
                return;
            }
            return;
        }
        // Legacy v1 chat display.
        if(e.Type!=ChatType)return;
        Speech? speech;
        try{speech=e.ReadAs<Speech>();}catch(Exception boundaryError) when(boundaryError is Newtonsoft.Json.JsonException or InvalidOperationException){BoundaryLog.Failure("Read co-op speech",boundaryError);return;}
        if(speech==null||!Guid.TryParseExact(speech.Session,"N",out _))return;
        var p=GetOrCreatePeer(e.FromPlayerID);
        if(speech.Kind=="hello"){p.ChatSession=speech.Session;return;}
        if(p.ChatSession!=speech.Session)return;
        if(speech.Kind=="bye"){p.Running=false;p.ChatSession="";return;}
        if(speech.Kind!="say"||Plain(speech.Text) is not {Length:>0} text)return;
        ChatLogged?.Invoke(p.Name,Game1.player.Name,"chat",speech.Text);
        Game1.chatBox?.addInfoMessage($"[{p.Name}] {text}");
        RelaySisterSpeech(p.Name,text,p.PlayerId);
    }

    internal sealed record SisterSpeech(string Speaker,string Text);
    internal static bool IsSister(string? name,IEnumerable<CoopPeerState>? registeredPeers=null)=>
        !string.IsNullOrWhiteSpace(name)&&(name==Game1.MasterPlayer?.Name||
            (registeredPeers!=null?registeredPeers.Any(p=>p.Name==name):Game1.getOnlineFarmers().Any(p=>p.Name==name)));

    internal void RelaySisterSpeech(string speaker,string text,long source=0) {
        foreach(var peer in peers.Values.Where(p=>p.PlayerId!=source&&p.ChatSession.Length>0&&p.ProtocolVersion==CoopProtocol.Version))
            SendEnvelope(peer.PlayerId,"sister_chat",new SisterSpeech(speaker,text));
    }

    private void SendEnvelope<T>(long targetId,string type,T payload) {
        var env=CoopProtocol.Pack(type,"host",++outSeq,payload);
        helper.Multiplayer.SendMessage(env,CoopProtocol.MessageType,new[]{modId},new[]{targetId});
    }

    internal string SendOrder(long targetId,string action,string text="",CoopPermissions? permissions=null,CoopChestRef[]? chests=null,CoopZone[]? zones=null) {
        string orderId="ord-"+Guid.NewGuid().ToString("N")[..8];
        peers.TryGetValue(targetId,out var p);
        string sess=p?.ChatSession??"";
        var order=new CoopOrder(orderId,action,text,sess,permissions,chests,zones);
        SendEnvelope(targetId,"order",order);
        // Only send legacy v1 fallback if peer has not confirmed Protocol v2, avoiding duplicate execution!
        if((p==null||p.ProtocolVersion<CoopProtocol.Version)&&action is "pause" or "goal" or "harvest")
            helper.Multiplayer.SendMessage(new Order(action,text,sess),MessageType,new[]{modId},new[]{targetId});
        return orderId;
    }

    internal string ToggleZoneAroundHost() {
        var loc=Game1.currentLocation;var pt=Game1.player.TilePoint;
        if(loc.NameOrUniqueName!="Farm")return "请在农场站位处划定帮手负责片区。";
        int existing=hostData.WorkZones.FindIndex(z=>z.Contains("Farm",pt.X,pt.Y));
        string msg;
        if(existing>=0) {
            hostData.WorkZones.RemoveAt(existing);
            msg="已移除当前脚下的帮手负责片区。";
        } else {
            var zone=new CoopZone("Farm",Math.Max(0,pt.X-6),Math.Max(0,pt.Y-6),13,13);
            hostData.WorkZones.Add(zone);
            msg=$"已划定农场片区 ({zone.X},{zone.Y}) 13×13 为帮手负责区。";
        }
        foreach(long peerId in peers.Keys)SendOrder(peerId,"set_zones",zones:hostData.WorkZones.ToArray());
        Game1.addHUDMessage(new HUDMessage(msg));
        return msg;
    }

    internal string SendChatOrAdvice(long targetId,string action,string text) {
        if(!peers.TryGetValue(targetId,out var p))return "";
        p.RecentChat.Add($"我：{text}");if(p.RecentChat.Count>16)p.RecentChat.RemoveAt(0);
        ChatLogged?.Invoke(Game1.player.Name,p.Name,action,text);
        return SendOrder(targetId,action,text);
    }

    internal void EnsurePeerPermissions(long id,CoopPermissions permissions) {
        if(!hostData.Permissions.TryGetValue(id,out var current)||current.Fingerprint()!=permissions.Fingerprint())
            UpdatePeerPermissions(id,permissions);
    }

    internal void RegisterSharedChest(string map,int x,int y) {
        if(Game1.getLocationFromName(map)?.objects.GetValueOrDefault(new Vector2(x,y)) is not Chest {playerChest.Value:true,giftbox.Value:false} chest)return;
        if(chest.modData.GetValueOrDefault(SharedChestKey)!="output")chest.modData[SharedChestKey]="output";
        var entry=new CoopChestRef(map,x,y);
        if(hostData.SharedChests.Contains(entry))return;
        hostData.SharedChests.Add(entry);
        foreach(long id in peers.Keys)SendOrder(id,"set_chests",chests:hostData.SharedChests.ToArray());
    }

    internal string UpdatePeerPermissions(long targetId,CoopPermissions updated) {
        hostData.Permissions[targetId]=updated.Clone();
        if(peers.TryGetValue(targetId,out var p))p.Permissions=updated.Clone();
        return SendOrder(targetId,"set_perms",permissions:updated);
    }

    internal string UpdatePeerGoal(long targetId,string newGoal) {
        string clean=Plain(newGoal,400);
        if(clean.Length==0)return "";
        hostData.Goals[targetId]=clean;
        if(peers.TryGetValue(targetId,out var p))p.Goal=clean;
        return SendOrder(targetId,"goal",clean);
    }

    internal string ToggleNearestChestAsShared() {
        var loc=Game1.currentLocation;var pt=Game1.player.TilePoint;
        var near=loc.objects.Pairs
            .Where(p=>p.Value is Chest c&&c.playerChest.Value&&!c.giftbox.Value&&Vector2.DistanceSquared(p.Key,pt.ToVector2())<=9)
            .OrderBy(p=>Vector2.DistanceSquared(p.Key,pt.ToVector2()))
            .FirstOrDefault();
        if(near.Value is not Chest chest)return "附近 3 格内没有可标记的玩家箱子。";
        int x=(int)near.Key.X,y=(int)near.Key.Y;
        string locName=loc.NameOrUniqueName;
        int existing=hostData.SharedChests.FindIndex(c=>c.Location==locName&&c.X==x&&c.Y==y);
        string msg;
        if(existing>=0) {
            hostData.SharedChests.RemoveAt(existing);
            chest.modData.Remove(SharedChestKey);
            msg=$"已取消共享箱标记：{locName} ({x},{y})";
        } else {
            hostData.SharedChests.Add(new CoopChestRef(locName,x,y,"shared"));
            chest.modData[SharedChestKey]="output";
            msg=$"已标记为联机共享箱：{locName} ({x},{y})";
        }
        foreach(long peerId in peers.Keys)SendOrder(peerId,"set_chests",chests:hostData.SharedChests.ToArray());
        Game1.addHUDMessage(new HUDMessage(msg));
        return msg;
    }

    internal void HandleCommand(string[] args) {
        if(!IsHost()){monitor.Log("此命令需要房主在非分屏的原生联机存档中使用。",LogLevel.Info);return;}
        var connected=helper.Multiplayer.GetConnectedPlayers().Where(peer=>peer.GetMod(modId)!=null).ToArray();
        string cmd=args.FirstOrDefault()?.ToLowerInvariant()??"list";
        if(cmd=="summon") {
            var res=SummonPartner();
            monitor.Log(res.Message,res.Ok?LogLevel.Info:LogLevel.Warn);
            return;
        }
        if(cmd=="list") {
            if(connected.Length==0){monitor.Log("没有已连接且安装 Together 的帮手客户端。",LogLevel.Info);return;}
            foreach(var cp in connected) {
                if(peers.TryGetValue(cp.PlayerID,out var st))
                    monitor.Log($"{cp.PlayerID}：{st.Name} [{(st.Running?"运行中":"暂停")}] 地图={st.Map} 工作={st.CurrentJob} 体力={st.Stamina}/{st.MaxStamina} 空槽={st.FreeSlots} 权限={st.Permissions.Summary()}",LogLevel.Info);
                else
                    monitor.Log($"{cp.PlayerID}：{Game1.GetPlayer(cp.PlayerID,onlyOnline:true)?.Name??"玩家"}（已连接，帮手端尚未按 F8 启动）",LogLevel.Info);
            }
            return;
        }
        if(cmd=="chest") {
            string sub=args.ElementAtOrDefault(1)?.ToLowerInvariant()??"toggle";
            if(sub=="list"){monitor.Log(hostData.SharedChests.Count==0?"尚未标记共享箱。":string.Join("；",hostData.SharedChests.Select(c=>$"{c.Location}({c.X},{c.Y})")),LogLevel.Info);return;}
            monitor.Log(ToggleNearestChestAsShared(),LogLevel.Info);return;
        }
        if(cmd=="zone") {
            string sub=args.ElementAtOrDefault(1)?.ToLowerInvariant()??"toggle";
            if(sub=="clear"){hostData.WorkZones.Clear();foreach(long pid in peers.Keys)SendOrder(pid,"set_zones",zones:Array.Empty<CoopZone>());monitor.Log("已清空帮手负责片区限制。",LogLevel.Info);return;}
            if(sub=="list"){monitor.Log(hostData.WorkZones.Count==0?"当前不限农场片区。":string.Join("；",hostData.WorkZones.Select(z=>$"{z.Map}[{z.X},{z.Y} {z.Width}×{z.Height}]")),LogLevel.Info);return;}
            monitor.Log(ToggleZoneAroundHost(),LogLevel.Info);return;
        }
        if(args.Length<2||!long.TryParse(args[1],out long id)||!connected.Any(p=>p.PlayerID==id)) {
            monitor.Log("请先用 together_coop list 查找目标帮手 ID。",LogLevel.Info);return;
        }
        switch(cmd) {
            case "status":
                if(peers.TryGetValue(id,out var s))monitor.Log($"{s.Name}({id})：{(s.Running?"运行中":"暂停")} · {s.Map}({s.X},{s.Y}) · {s.CurrentJob} · 体力 {s.Stamina}/{s.MaxStamina} · 空槽 {s.FreeSlots} · 模型 {s.CallsUsed}/{(s.CallsLimit==int.MaxValue?"不限":s.CallsLimit.ToString())} · 阻塞={s.BlockedReason} · 回执={s.LastAckText}",LogLevel.Info);
                else monitor.Log($"帮手 {id} 尚未上报心跳。",LogLevel.Info);
                break;
            case "pause":SendOrder(id,"pause");monitor.Log($"已向帮手 {id} 发送 pause，等待客户端 ACK。",LogLevel.Info);break;
            case "resume":SendOrder(id,"resume");monitor.Log($"已向帮手 {id} 发送 resume，等待客户端 ACK。",LogLevel.Info);break;
            case "goal": {
                string g=string.Join(" ",args.Skip(2));
                if(string.IsNullOrWhiteSpace(g)||g.Length>500){monitor.Log("用法：together_coop goal <ID> <目标>",LogLevel.Info);return;}
                UpdatePeerGoal(id,g);monitor.Log($"已向帮手 {id} 下发新目标。",LogLevel.Info);break;
            }
            case "harvest": {
                string val=args.ElementAtOrDefault(2)?.ToLowerInvariant()??"";
                if(val is not ("on" or "off")){monitor.Log("用法：together_coop harvest <ID> on|off",LogLevel.Info);return;}
                var cur=GetOrCreatePeer(id).Permissions.Clone();cur.AllowHarvest=val=="on";UpdatePeerPermissions(id,cur);
                monitor.Log($"已向帮手 {id} 设置 harvest={val}。",LogLevel.Info);break;
            }
            case "perm": {
                string key=args.ElementAtOrDefault(2)??"";string val=args.ElementAtOrDefault(3)?.ToLowerInvariant()??"";
                if(val is not ("on" or "off")){monitor.Log("用法：together_coop perm <ID> <key> on|off",LogLevel.Info);return;}
                var cur=GetOrCreatePeer(id).Permissions.Clone();
                if(!cur.ApplyKey(key,val=="on")){monitor.Log($"未知权限键：{key}；可选：{string.Join(",",CoopPermissions.Spec.Select(x=>x.Key))}",LogLevel.Info);return;}
                UpdatePeerPermissions(id,cur);monitor.Log($"已向帮手 {id} 设置 {key}={val}。",LogLevel.Info);break;
            }
            case "budget": {
                if(!int.TryParse(args.ElementAtOrDefault(2),out int gold)||gold is <0 or >1000000){monitor.Log("用法：together_coop budget <ID> <每日金币上限 0..1000000>",LogLevel.Info);return;}
                var cur=GetOrCreatePeer(id).Permissions.Clone();cur.DailyGoldLimit=gold;if(gold>0)cur.AllowSpending=true;
                UpdatePeerPermissions(id,cur);monitor.Log($"已向帮手 {id} 设置每日采购预算上限 {gold} 金（spending={(cur.AllowSpending?"on":"off")}）。",LogLevel.Info);break;
            }
            default:monitor.Log("用法：together_coop list / status <ID> / pause <ID> / resume <ID> / goal <ID> <目标> / perm <ID> <key> on|off / budget <ID> <金币> / chest [list|toggle]",LogLevel.Info);break;
        }
    }


    private void DrawHostHud(SpriteBatch b) {
        if(!IsHost()||!config.AgentOverlay||Game1.activeClickableMenu!=null) {hudBounds=Rectangle.Empty;return;}
        var f=HudFont;
        const int header=38;
        int width=Math.Clamp(Game1.uiViewport.Width/4,300,350);
        int x=Math.Max(8,Game1.uiViewport.Width-width-16);
        int y=Math.Min(260,Math.Max(50,Game1.uiViewport.Height/3));
        int ix=x+18,iw=width-36;
        var shown=peers.Values.Take(4).ToList();
        int body=hudCollapsed?0:(shown.Count==0?54:shown.Count*54)+34;
        int height=header+(hudCollapsed?6:12+body);
        hudBounds=new(x,y,width,height);
        float alpha=0.72f+Math.Clamp(config.AgentOverlayOpacity,.3f,.95f)*0.28f;
        CoopUi.HudPanel(b,hudBounds,alpha);

        bool anyAlert=shown.Any(p=>!string.IsNullOrEmpty(p.BlockedReason));
        Color head=peers.Count==0?CoopUi.Muted:anyAlert?CoopUi.Berry:CoopUi.Leaf;
        CoopUi.Dot(b,ix+6,y+21,head,12,peers.Count>0&&!anyAlert);
        CoopUi.Text(b,f,"同行房主",ix+20,y+11,CoopUi.Ink,18);
        CoopUi.TextRight(b,f,peers.Count==0?"等待帮手":$"{peers.Count} 位帮手",ix+iw-24,y+13,CoopUi.InkSoft,15);
        CoopUi.Text(b,f,hudCollapsed?"+":"-",ix+iw-10,y+9,CoopUi.InkSoft,20);
        if(hudCollapsed)return;
        CoopUi.Divider(b,ix,y+header,iw);

        int cy=y+header+12;
        if(shown.Count==0) {
            CoopUi.Text(b,f,"正在等待 AI 伙伴进房",ix,cy+4,CoopUi.InkSoft,16);
            CoopUi.Text(b,f,"自动双开中，也可按 F8 一键召唤",ix,cy+28,CoopUi.Muted,14);
            cy+=54;
        } else foreach(var p in shown) {
            Color c=!p.Running?CoopUi.Gold:!string.IsNullOrEmpty(p.BlockedReason)?CoopUi.Berry:CoopUi.Leaf;
            CoopUi.Dot(b,ix+5,cy+11,c,10);
            CoopUi.Text(b,f,CoopUi.Fit(f,p.Name,iw*0.45f,17),ix+18,cy+1,CoopUi.Ink,17);
            string job=!string.IsNullOrEmpty(p.BlockedReason)?p.BlockedReason:p.Running?p.CurrentJob:"已暂停";
            CoopUi.TextRight(b,f,CoopUi.Fit(f,job,iw*0.5f,15),ix+iw,cy+3,c==CoopUi.Leaf?CoopUi.InkSoft:CoopUi.Shade(c,.8f),15);
            float st=p.MaxStamina>0?p.Stamina/(float)p.MaxStamina:0;
            CoopUi.Bar(b,new Rectangle(ix+18,cy+30,iw-110,10),st,st<.3f?CoopUi.Berry:CoopUi.Leaf);
            CoopUi.TextRight(b,f,$"空槽 {p.FreeSlots}",ix+iw,cy+25,p.FreeSlots<=1?CoopUi.Berry:CoopUi.Muted,14);
            cy+=54;
        }
        CoopUi.Divider(b,ix,cy+2,iw);
        CoopUi.Text(b,f,$"F8 控制台 · 共享箱 {hostData.SharedChests.Count} 个",ix,cy+10,CoopUi.Muted,14);
    }
}
