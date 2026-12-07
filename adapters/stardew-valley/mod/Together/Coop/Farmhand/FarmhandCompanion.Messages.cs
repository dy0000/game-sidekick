using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Enchantments;
using StardewValley.GameData.Crops;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.SpecialOrders;
using StardewValley.SpecialOrders.Objectives;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using ToolKind=Together.CoopToolLoadout.ToolKind;

namespace Together;

internal sealed partial class FarmhandCompanion {
    private void Announce(string text) {
        monitor.Log(text,LogLevel.Info);
        if(GuestWorld())Game1.addHUDMessage(new HUDMessage(text));
    }

    private void EmitBridgeEvent(string kind,string text,Dictionary<string,object?>? data=null,string reqId="",string model="",int? inputTokens=null,int? cacheReadTokens=null,int evDay=0) {
        string selfId=Context.IsWorldReady?Game1.player.UniqueMultiplayerID.ToString():"0";
        string selfName=Context.IsWorldReady?Game1.player.Name:"CoopHelper";
        eventRing?.Push(kind,selfId,selfName,text,data);
        if(session is {} binding&&helper.Multiplayer.GetConnectedPlayer(binding.Host)?.GetMod(modId)!=null)
            SendEnvelope("event_notice",new CoopEventNotice(kind,CoopProtocol.Plain(text,240),reqId,model,inputTokens,cacheReadTokens,evDay));
    }

    private long SendEnvelope<T>(string type,T payload,long[]? targetIds=null) {
        if(session is not {} binding)return 0;
        var recipients=targetIds??new[]{binding.Host};
        var env=CoopProtocol.Pack(type,chatSession.Length>0?chatSession:"nosession",++outSeq,payload);
        helper.Multiplayer.SendMessage(env,CoopProtocol.MessageType,new[]{modId},recipients);
        return env.Seq;
    }

    private void SendHello() {
        if(session is not {} binding)return;
        if(helper.Multiplayer.GetConnectedPlayer(binding.Host)?.GetMod(modId)==null)return;
        SendEnvelope("hello",new CoopHello(CoopProtocol.Plain(Game1.player.Name,40),modVersion,config.CoopPersona,running,perms.Clone(),CoopProtocol.CapabilitiesFor(perms)));
    }

    private void SendHeartbeat(bool force=false) {
        if(session is not {} binding||Game1.currentLocation==null||binding.Guest.teamRoot?.Value==null)return;
        if(!force&&DateTime.UtcNow<nextHeartbeat)return;
        nextHeartbeat=DateTime.UtcNow.AddSeconds(2);
        if(helper.Multiplayer.GetConnectedPlayer(binding.Host)?.GetMod(modId)==null)return;
        var usage=guestBudget?.ReadSnapshot()??(0,config.CoopMaxModelCallsPerDay<=0?int.MaxValue:config.CoopMaxModelCallsPerDay,0L,-1L);
        string phase=executor.Busy?executor.Current?.phase??"busy":storageTransferring?"storage":sleepSubmitted?"waiting_sleep":running?"idle":"releasing";
        var hb=new CoopHeartbeat(running,phase,Map(),Game1.player.TilePoint.X,Game1.player.TilePoint.Y,(int)Game1.player.Stamina,(int)Game1.player.MaxStamina,Game1.player.health,Game1.player.maxHealth,FreeSlots(),ActivityLabel(),goal,usage.Requests,usage.Limit,blockedReason,perms.Clone(),config.CoopPersona,Game1.player.useSeparateWallets,Game1.player.Money,PlayTogether);
        SendEnvelope("heartbeat",hb);
    }

    private void SendAlert(string code,string message) {
        if(alertCooldown.TryGetValue(code,out var until)&&DateTime.UtcNow<until)return;
        alertCooldown[code]=DateTime.UtcNow.AddSeconds(90);
        blockedReason=code;
        monitor.Log($"联机帮手提醒 [{code}]：{message}",LogLevel.Info);
        if(session is {} binding&&helper.Multiplayer.GetConnectedPlayer(binding.Host)?.GetMod(modId)!=null)
            SendEnvelope("alert",new CoopAlert(code,CoopProtocol.Plain(message,180),Map(),Game1.player.TilePoint.X,Game1.player.TilePoint.Y));
        if(!config.CoopUseModel)SayToHost(message);
    }

    private void BroadcastClaims(string map,Point[] tiles,bool acquire) {
        if(session==null||tiles.Length==0)return;
        long self=Game1.player.UniqueMultiplayerID;
        long expires=DateTimeOffset.UtcNow.AddSeconds(15).ToUnixTimeMilliseconds();
        if(acquire) {
            activeClaimMap=map;activeClaimTiles=tiles;
            tileClaims.Acquire(self,map,tiles.Select(p=>(p.X,p.Y)),expires);
        } else {
            tileClaims.Release(self,map,tiles.Select(p=>(p.X,p.Y)));
        }
        var peers=helper.Multiplayer.GetConnectedPlayers().Where(p=>p.GetMod(modId)!=null).Select(p=>p.PlayerID).ToArray();
        if(peers.Length==0)return;
        var payload=new CoopClaim(self,map,tiles.Select(p=>new[]{p.X,p.Y}).ToArray(),expires,acquire?"acquire":"release");
        SendEnvelope("claim",payload,peers);
    }

    private void ReleaseActiveClaims() {
        if(activeClaimTiles.Length==0)return;
        BroadcastClaims(activeClaimMap,activeClaimTiles,acquire:false);
        activeClaimTiles=Array.Empty<Point>();activeClaimMap="";
    }

    private void Receive(ModMessageReceivedEventArgs e) {
        if(!IsActiveGuest||e.FromModID!=modId)return;
        // Handle v2 protocol messages (claims from any peer, control from host).
        if(e.Type==CoopProtocol.MessageType) {
            CoopEnvelope? env;
            try{env=e.ReadAs<CoopEnvelope>();}catch(Exception boundaryError) when(boundaryError is Newtonsoft.Json.JsonException or InvalidOperationException){BoundaryLog.Failure("Read farmhand message",boundaryError);return;}
            if(env==null||env.Version!=CoopProtocol.Version)return;
            if(env.Type=="claim"&&OwnsGuest()&&CoopProtocol.TryUnpack<CoopClaim>(env,"claim",out var claim)&&claim!=null) {
                var pts=claim.Tiles.Where(t=>t.Length==2).Select(t=>(t[0],t[1]));
                if(claim.Action=="acquire") {
#if SIDEKICK_LAB
                    if(claim.PlayerId!=Game1.player.UniqueMultiplayerID)peerClaimPacketsReceived++;
#endif
                    tileClaims.Acquire(claim.PlayerId,claim.Map,pts,claim.ExpiresUnixMs);
                }
                else tileClaims.Release(claim.PlayerId,claim.Map,pts);
                return;
            }
            long expectedHost=session?.Host??Game1.MasterPlayer?.UniqueMultiplayerID??-1;
            if(expectedHost!=e.FromPlayerID)return;
            if(env.Type=="sister_chat"&&OwnsGuest()&&config.CoopChat&&
                CoopProtocol.TryUnpack<FarmhandHost.SisterSpeech>(env,"sister_chat",out var speech)&&speech!=null&&
                FarmhandHost.IsSister(speech.Speaker)&&speech.Speaker!=Game1.player.Name&&CoopProtocol.Plain(speech.Text) is {Length:>0} line) {
                AddSisterTurn(speech.Speaker,line);
                ShowChatLine(speech.Speaker,line);
                return;
            }
            if(env.Type=="ping") {
                SendHelloToHost(e.FromPlayerID);
                if(OwnsGuest())SendHeartbeat(force:true);
                return;
            }
            if(env.Type=="hello_ack"&&CoopProtocol.TryUnpack<CoopHelloAck>(env,"hello_ack",out var ack)&&ack!=null) {
                if(ack.PermissionsOverride!=null){perms=ack.PermissionsOverride.Clone();ForgetThought();nextDecision=default;}
                if(ack.SharedChests!=null){hostSharedChests.Clear();hostSharedChests.AddRange(ack.SharedChests);}
                if(ack.WorkZones!=null){hostWorkZones.Clear();hostWorkZones.AddRange(ack.WorkZones);}
                if(!string.IsNullOrWhiteSpace(ack.GoalOverride))goal=ack.GoalOverride.Trim();
                EnforceActivePermissions("host_handshake_updated");
                if(OwnsGuest())SendHeartbeat(force:true);
                return;
            }
            if(env.Type=="order"&&CoopProtocol.TryUnpack<CoopOrder>(env,"order",out var order)&&order!=null) {
                if(OwnsGuest()||order.Action is "pause" or "resume" or "status" or "set_perms" or "set_chests" or "set_zones" or "goal" or "chat" or "advice" or "remember" or "forget")
                    ApplyHostOrder(order,e.FromPlayerID);
                return;
            }
            return;
        }
        // Backward-compatible v1 order handling.
        if(!OwnsGuest()||session?.Host!=e.FromPlayerID||e.Type!=FarmhandHost.MessageType)return;
        FarmhandHost.Order? legacy;
        try{legacy=e.ReadAs<FarmhandHost.Order>();}catch(Exception boundaryError) when(boundaryError is Newtonsoft.Json.JsonException or InvalidOperationException){BoundaryLog.Failure("Read legacy farmhand order",boundaryError);return;}
        if(legacy==null)return;
        ApplyHostOrder(new CoopOrder("v1-"+Guid.NewGuid().ToString("N")[..8],legacy.Action,legacy.Goal,legacy.Session),e.FromPlayerID);
    }

    private void SendHelloToHost(long hostId) {
        if(helper.Multiplayer.GetConnectedPlayer(hostId)?.GetMod(modId)==null)return;
        var env=CoopProtocol.Pack("hello",chatSession.Length>0?chatSession:"idle",++outSeq,new CoopHello(CoopProtocol.Plain(Game1.player.Name,40),modVersion,config.CoopPersona,running,perms.Clone(),CoopProtocol.CapabilitiesFor(perms)));
        helper.Multiplayer.SendMessage(env,CoopProtocol.MessageType,new[]{modId},new[]{hostId});
    }

    private void ApplyHostOrder(CoopOrder order,long hostId) {
        bool accepted=true;string reason="ok";
        switch(order.Action) {
            case "status":
                SendHelloToHost(hostId);
                if(OwnsGuest())SendHeartbeat(force:true);
                break;
            case "pause":Stop("房主已暂停农场帮手");break;
            case "resume":
                accepted=StartFromUi();
                if(!accepted)reason="guest_not_ready";
                break;
            case "goal":
                if(string.IsNullOrWhiteSpace(order.Text)||order.Text.Length>500){accepted=false;reason="invalid_goal";}
                else SetGoal(order.Text);
                break;
            case "harvest":
                if(order.Text is "on" or "off") {
                    perms.AllowHarvest=order.Text=="on";ForgetThought();nextDecision=default;
                    EnforceActivePermissions("harvest_revoked");
                    Announce(perms.AllowHarvest?"房主已开启收获。":"房主已暂停收获。");
                } else {accepted=false;reason="invalid_harvest_value";}
                break;
            case "play_along":
                if(order.Text is "on" or "off") {
                    bool on=order.Text=="on";
                    SetPlayAlong(on);
                    Announce(on?"房主已开启跟随陪玩。":"房主已关闭跟随陪玩，恢复自主活动。");
                } else {accepted=false;reason="invalid_play_along_value";}
                break;
            case "set_perms":
                if(order.Permissions!=null) {
                    perms=order.Permissions.Clone();ForgetThought();nextDecision=default;blockedReason="";
                    EnforceActivePermissions("permissions_revoked");
                    Announce($"房主已更新权限：{perms.Summary()}");
                } else {accepted=false;reason="missing_permissions";}
                break;
            case "set_chests":
                hostSharedChests.Clear();
                if(order.SharedChests!=null)hostSharedChests.AddRange(order.SharedChests);
                ForgetThought();nextDecision=default;
                EnforceActivePermissions("shared_chests_updated");
                Announce($"房主已更新共享箱列表（{hostSharedChests.Count} 个）。");
                break;
            case "set_zones":
                hostWorkZones.Clear();
                if(order.WorkZones!=null)hostWorkZones.AddRange(order.WorkZones);
                ForgetThought();nextDecision=default;
                EnforceActivePermissions("work_zones_updated");
                Announce($"房主已更新帮手负责片区（{hostWorkZones.Count} 块）。");
                break;
            case "birthday_party":
                if(!running||Game1.timeOfDay is <CoopHostDirector.BirthdayDinnerStart or >=CoopHostDirector.BirthdayArrivalCutoff||
                    birthdayPartyDoneDay==Game1.Date.TotalDays||birthdayHonoree!=null||
                    CoopProtocol.Plain(order.Text,40) is not {Length:>0} honoree) {
                    accepted=false;reason="birthday_invitation_unavailable";break;
                }
                birthdayHonoree=honoree;
                birthdayChest=order.SharedChests?.FirstOrDefault() is {Location:"Farm"} chest?new Point(chest.X,chest.Y):null;
                ForgetThought();waitUntil=nextDecision=default;pendingToolTrip=null;
                break;
            case "birthday_serve":
                birthdayServed=BirthdayActive;
                if(birthdayServed)nextDecision=default;
                else {accepted=false;reason="birthday_invitation_unavailable";}
                break;
            case "chat":case "advice":case "remember":case "forget":
                string? refusal=ReceiveConversation(new FarmhandHost.Order(order.Action,order.Text,order.Session));
                accepted=refusal==null;
                reason=refusal??"queued";
                if(accepted&&order.Action is "chat" or "advice"&&Host()?.Name is {Length:>0} hostName&&!order.Text.Contains(CoopHostDirector.BanterFollowUp))
                    ShowChatLine(hostName,CoopProtocol.Plain(order.Text.Replace("*","")));
                break;
            default:accepted=false;reason="unknown_action";break;
        }
        string effectiveState=reason=="queued"?"queued":running?"running":"paused";
        var ackEnv=CoopProtocol.Pack("order_ack",chatSession.Length>0?chatSession:"idle",++outSeq,new CoopOrderAck(order.OrderId,accepted,reason,effectiveState));
        helper.Multiplayer.SendMessage(ackEnv,CoopProtocol.MessageType,new[]{modId},new[]{hostId});
        if(OwnsGuest())SendHeartbeat(force:true);
    }

    private (string Speaker,string Text,DateTime At) lastShownChat;
    private void ShowChatLine(string speaker,string text) {
        var now=DateTime.UtcNow;
        if(lastShownChat.Speaker==speaker&&lastShownChat.Text==text&&(now-lastShownChat.At).TotalSeconds<10)return;
        lastShownChat=(speaker,text,now);
        Game1.chatBox?.addInfoMessage($"[{speaker}] {text}");
    }

    private void EnforceActivePermissions(string reason) {
        if(storageTransferring) {
            bool chestOk=Game1.getLocationFromName(storageMap)?.objects.GetValueOrDefault(storageTile.ToVector2()) is Chest chest&&
                IsAuthorizedChest(chest,storageMap,storageTile);
            if(!chestOk) {
                CancelStorageTransfer();
                CancelWork();
                blockedReason=reason;
            }
        }
        if(job is {} active&&!(active.Kind=="transport"&&executor.Current?.phase=="transit_departed")) {
            bool jobOk=active.Mode=="birthday"?BirthdayActive:active.Mode=="willy_pole"?perms.AllowFishing:active.Mode=="marlon_sword"?perms.AllowMining:active.Kind=="travel"
                ?LocationAllowed(active.Destination)||active.Mode=="company"&&VisitingWithHost(active.Destination)
                :CoopPermissionGuard.AllowsJob(perms,active.Kind,active.Map,hostWorkZones,active.Tile.X,active.Tile.Y,dayGoldSpent);
            if(!jobOk||active is {Kind:"upgrade_gear",Param:>0}&&active.Param>perms.DailyGoldLimit-dayGoldSpent) {
                CancelWork();
                ReleaseActiveClaims();
                job=null;
                blockedReason=reason;
            }
        }
    }
}
