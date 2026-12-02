using System.Text.Json;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;

namespace Together;

public sealed partial class ModEntry {
    internal const string CoopBridgeProtocol="coop-bridge/v1";
    internal readonly CoopEventRing CoopEvents=new(256);
    private readonly CoopReceiptBook coopReceipts=new(200);
    private long coopObserveRevision;

    private string ResolveCoopBridgeRole() {
        if(!Context.IsWorldReady)return "title";
        return CoopRoleRouter.Resolve(Context.IsWorldReady,Context.IsMultiplayer,Context.IsSplitScreen,Context.IsMainPlayer,Settings.CoopMode,Settings.CoopFarmhand) switch {
            CoopSessionRole.CoopHost=>"coop_host",
            CoopSessionRole.CoopFarmhand=>"coop_partner",
            CoopSessionRole.SinglePlayer=>"single_player",
            _=>"single_player"
        };
    }

    internal string CoopBridgeCapabilities() {
        return AgentJson.Encode(new {
            protocol=CoopBridgeProtocol,
            game_id="stardew-valley",
            version=ModManifest.Version.ToString(),
            role=ResolveCoopBridgeRole(),
            ready=Context.IsWorldReady,
            readonly_endpoints=new[]{"/coop/v1/capabilities","/coop/v1/observe","/coop/v1/tools","/coop/v1/receipts/{id}","/coop/v1/events"},
            control_ops=new[]{"summon","set_auto_summon","set_play_along","pause","resume","set_goal","advise","set_perms","set_budget"}
        });
    }

    internal string CoopBridgeObserve(string sessionId) {
        long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long rev=++coopObserveRevision;
        string role=ResolveCoopBridgeRole();
        var storage=new { game_path=Constants.GamePath, saves_path=Constants.SavesPath };
        if(!Context.IsWorldReady) {
            return AgentJson.Encode(new {
                protocol=CoopBridgeProtocol,
                observed_at=now,
                revision=rev,
                session_id=sessionId,
                game_id="stardew-valley",
                run_identity=(object?)null,
                role,
                ready=false,
                phase="idle",
                storage,
                maintenance=new{release="never-acquired",pendingActions=0,pendingTransactions=0,blockers=Array.Empty<string>()},
                live_state=new{menu=Game1.activeClickableMenu?.GetType().Name},
                game_data=new{online_count=0}
            });
        }

        var farm=Game1.getFarm();
        int dryCrops=farm.terrainFeatures.Values.OfType<HoeDirt>().Count(d=>d.crop is {dead.Value:false}&&!d.readyForHarvest()&&d.state.Value!=HoeDirt.watered);
        int wateredCrops=farm.terrainFeatures.Values.OfType<HoeDirt>().Count(d=>d.crop is {dead.Value:false}&&d.state.Value==HoeDirt.watered);
        int ripeCrops=farm.terrainFeatures.Values.OfType<HoeDirt>().Count(d=>d.readyForHarvest());
        int sharedChestItems=farm.objects.Values.OfType<Chest>()
            .Where(c=>c.modData.TryGetValue("stardewagent.together/chest-role",out var r)&&r=="output")
            .Sum(c=>c.GetItemsForPlayer().Where(i=>i!=null).Sum(i=>i!.Stack));

        bool isHost=role=="coop_host"&&coopHost!=null;
        bool isGuest=role=="coop_partner"&&coopFarmhand!=null;
        string domain=isHost?"stardew-coop-host":isGuest?"stardew-coop-partner":"stardew-single";
        string nativeId=isHost
            ?$"farm_{Game1.uniqueIDForThisGame}:host"
            :$"farm_{Game1.uniqueIDForThisGame}:{Game1.player.UniqueMultiplayerID}";
        var runIdentity=new { gameId="stardew-valley", nativeDomain=domain, nativeId, kind="activity" };

        object[] peers=isHost
            ?coopHost!.Peers.Values.Select(p=>new {
                actor_id=p.PlayerId.ToString(),
                name=p.Name,
                persona=p.Persona,
                running=p.Running,
                play_along=p.PlayAlong,
                phase=p.Phase,
                location=p.Map,
                tile=new[]{p.X,p.Y},
                vitals=new{hp=p.Health,max_hp=p.MaxHealth,energy=p.Stamina,max_energy=p.MaxStamina},
                free_slots=p.FreeSlots,
                money=p.Money,
                separate_wallets=p.SeparateWallets,
                active_job=p.CurrentJob,
                goal=p.Goal,
                blocked_reason=p.BlockedReason,
                last_ack=p.LastAckText,
                permissions=CoopProtocol.CapabilitiesFor(p.Permissions),
                daily_gold_limit=p.Permissions.DailyGoldLimit,
                recent_chat=p.RecentChat.TakeLast(6).ToArray(),
                recent_alerts=p.RecentAlerts.TakeLast(4).ToArray()
            }).Cast<object>().ToArray()
            :isGuest
                ?new object[]{new {
                    actor_id=Game1.player.UniqueMultiplayerID.ToString(),
                    name=Game1.player.Name,
                    persona=Settings.CoopPersona,
                    running=coopFarmhand!.IsRunning,
                    play_along=coopFarmhand.IsPlayAlong,
                    phase=coopFarmhand.IsRunning?"running":"idle",
                    location=Game1.currentLocation.NameOrUniqueName,
                    tile=new[]{Game1.player.TilePoint.X,Game1.player.TilePoint.Y},
                    vitals=new{hp=Game1.player.health,max_hp=Game1.player.maxHealth,energy=(int)Game1.player.Stamina,max_energy=(int)Game1.player.MaxStamina},
                    free_slots=Game1.player.Items.Count(i=>i==null),
                    money=Game1.player.Money,
                    separate_wallets=Game1.player.useSeparateWallets,
                    active_job=coopFarmhand.ActiveJobKind,
                    goal=coopFarmhand.CurrentGoal,
                    blocked_reason=coopFarmhand.LastActionError,
                    permissions=coopFarmhand.CapabilityList(),
                    verified_ledger=new {
                        watered=coopFarmhand.DayWateredCount,
                        fished=coopFarmhand.DayFishedCount,
                        cleared=coopFarmhand.DayClearedCount,
                        gold_spent=coopFarmhand.DayGoldSpentCount,
                        festivals=coopFarmhand.DayFestivalsCount
                    }
                }}
                :Array.Empty<object>();

        bool anyRunning=isHost?coopHost!.Peers.Values.Any(p=>p.Running):isGuest&&coopFarmhand!.IsRunning;
        string phase=anyRunning?"running":"idle";

        return AgentJson.Encode(new {
            protocol=CoopBridgeProtocol,
            observed_at=now,
            revision=rev,
            session_id=sessionId,
            game_id="stardew-valley",
            run_identity=runIdentity,
            role,
            ready=true,
            phase,
            storage,
            maintenance=new{release=anyRunning?"owned":"never-acquired",pendingActions=0,pendingTransactions=0,blockers=Array.Empty<string>()},
            live_state=new {
                clock=new{day=Game1.Date.TotalDays,time=Game1.timeOfDay,date=Game1.Date.ToString(),season=Game1.currentSeason},
                host=new {
                    name=Game1.MasterPlayer?.Name??Game1.player.Name,
                    location=Game1.MasterPlayer?.currentLocation?.NameOrUniqueName??Game1.currentLocation.NameOrUniqueName,
                    tile=Game1.MasterPlayer is {} mp?new[]{mp.TilePoint.X,mp.TilePoint.Y}:new[]{Game1.player.TilePoint.X,Game1.player.TilePoint.Y},
                    sleeping=(Game1.MasterPlayer?.timeWentToBed.Value??0)>0
                },
                peers
            },
            game_data=new {
                online_count=Game1.getOnlineFarmers().Count,
                cabin_count=isHost?coopHost!.CabinCount:0,
                auto_summon=isHost?coopHost!.AutoSummonEnabled:Settings.CoopAutoSummon,
                shared_wallet=!Game1.player.useSeparateWallets,
                money=Game1.player.Money,
                dry_crops=dryCrops,
                watered_crops=wateredCrops,
                ripe_crops=ripeCrops,
                shared_chest_items=sharedChestItems,
                latest_event_seq=CoopEvents.LatestSeq
            }
        });
    }

    internal string CoopBridgeTools() {
        string role=ResolveCoopBridgeRole();
        if(role=="coop_host"&&coopHost!=null) {
            return AgentJson.Encode(new {
                protocol=CoopBridgeProtocol,
                role,
                peers=coopHost.Peers.Values.Select(p=>new {
                    actor_id=p.PlayerId.ToString(),
                    name=p.Name,
                    capabilities=CoopProtocol.CapabilitiesFor(p.Permissions),
                    daily_gold_limit=p.Permissions.DailyGoldLimit
                }).ToArray()
            });
        }
        if(role=="coop_partner"&&coopFarmhand!=null) {
            return AgentJson.Encode(new {
                protocol=CoopBridgeProtocol,
                role,
                capabilities=coopFarmhand.CapabilityList(),
                tools=coopFarmhand.CurrentAuthorizedToolSpecs()
            });
        }
        return AgentJson.Encode(new{protocol=CoopBridgeProtocol,role,capabilities=Array.Empty<string>(),tools=Array.Empty<object>()});
    }

    internal string CoopBridgeControl(string sessionId,string json) {
        using var doc=JsonDocument.Parse(json);
        var root=doc.RootElement;
        string Str(string k,string d="")=>root.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??d:d;
        bool? OptBool(string k)=>root.TryGetProperty(k,out var v)&&v.ValueKind is JsonValueKind.True or JsonValueKind.False?v.GetBoolean():null;
        int? OptInt(string k)=>root.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out int n)?n:null;

        string commandId=Str("command_id").Trim();
        string reqSession=Str("session_id").Trim();
        string op=Str("op").Trim();
        if(commandId.Length==0||commandId.Length>120)throw new InvalidOperationException("command_id_required");
        long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if(reqSession!=sessionId)return EncodeReceipt(new(CoopBridgeProtocol,commandId,sessionId,"rejected","stale_session",op,null,null,"session_id mismatch",now));
        if(coopReceipts.TryGet(sessionId,commandId,out var cached)&&cached!=null)return EncodeReceipt(cached);

        CoopCommandReceipt Reject(string code,string detail="",string? peerId=null)=>coopReceipts.Record(new(CoopBridgeProtocol,commandId,sessionId,"rejected",code,op,peerId,null,detail,now));
        CoopCommandReceipt Accept(string detail,string? peerId=null,string? orderId=null)=>coopReceipts.Record(new(CoopBridgeProtocol,commandId,sessionId,"accepted",null,op,peerId,orderId,detail,now));
        CoopCommandReceipt Commit(string detail,string? peerId=null,string? orderId=null)=>coopReceipts.Record(new(CoopBridgeProtocol,commandId,sessionId,"committed",null,op,peerId,orderId,detail,now));

        if(!Context.IsWorldReady)return EncodeReceipt(Reject("world_not_ready","game world not loaded"));

        string role=ResolveCoopBridgeRole();
        if(role=="coop_host"&&coopHost!=null) {
            if(op=="summon") {
                var res=coopHost.SummonPartner();
                return EncodeReceipt(res.Ok?Commit(res.Message):Reject("summon_failed",res.Message));
            }
            if(op=="set_auto_summon") {
                bool? on=OptBool("enabled");
                if(!on.HasValue)return EncodeReceipt(Reject("invalid_auto_summon_args","enabled boolean required"));
                bool cur=coopHost.SetAutoSummon(on.Value);
                return EncodeReceipt(Commit(cur?"已开启进房自动双开召唤":"已关闭进房自动双开召唤"));
            }
            var (pid,resolveErr)=ResolveTargetPeer(Str("peer_id"),Str("peer_name"));
            if(pid==0)return EncodeReceipt(Reject(resolveErr??"no_coop_peer_online",ResolveErrorDetail(resolveErr)));
            string pidText=pid.ToString();
            switch(op) {
                case "pause": {
                    string oid=coopHost.SendOrder(pid,"pause");
                    return EncodeReceipt(Accept("pause_dispatched",pidText,oid));
                }
                case "resume": {
                    string oid=coopHost.SendOrder(pid,"resume");
                    return EncodeReceipt(Accept("resume_dispatched",pidText,oid));
                }
                case "set_play_along": {
                    bool? on=OptBool("enabled");
                    if(!on.HasValue)return EncodeReceipt(Reject("invalid_play_along_args","enabled boolean required",pidText));
                    string oid=coopHost.SendOrder(pid,"play_along",on.Value?"on":"off");
                    return EncodeReceipt(Accept(on.Value?"play_along=on":"play_along=off",pidText,oid));
                }
                case "set_goal": {
                    string text=CoopProtocol.Plain(Str("text"),400);
                    if(text.Length==0)return EncodeReceipt(Reject("empty_goal","goal text required",pidText));
                    string oid=coopHost.UpdatePeerGoal(pid,text);
                    return EncodeReceipt(Accept("goal_dispatched",pidText,oid));
                }
                case "advise": {
                    string text=CoopProtocol.Plain(Str("text"),400);
                    if(text.Length==0)return EncodeReceipt(Reject("empty_advice","advice text required",pidText));
                    string oid=coopHost.SendChatOrAdvice(pid,"advice",text);
                    return EncodeReceipt(Accept("advice_dispatched",pidText,oid));
                }
                case "set_perms": {
                    string key=Str("key").Trim();
                    bool? on=OptBool("enabled");
                    if(key.Length==0||!on.HasValue)return EncodeReceipt(Reject("invalid_perm_args","key and enabled required",pidText));
                    var next=coopHost.Peers[pid].Permissions.Clone();
                    if(!next.ApplyKey(key,on.Value))return EncodeReceipt(Reject("unknown_perm_key",key,pidText));
                    if(OptInt("gold_limit") is int gl)next.DailyGoldLimit=Math.Clamp(gl,0,50000);
                    string oid=coopHost.UpdatePeerPermissions(pid,next);
                    return EncodeReceipt(Accept(next.Summary(),pidText,oid));
                }
                case "set_budget": {
                    int? gl=OptInt("gold_limit");
                    if(!gl.HasValue||gl.Value<0||gl.Value>50000)return EncodeReceipt(Reject("invalid_budget","gold_limit must be 0..50000",pidText));
                    var next=coopHost.Peers[pid].Permissions.Clone();
                    next.DailyGoldLimit=gl.Value;
                    next.AllowSpending=gl.Value>0;
                    string oid=coopHost.UpdatePeerPermissions(pid,next);
                    return EncodeReceipt(Accept($"budget={gl.Value}",pidText,oid));
                }
                default:
                    return EncodeReceipt(Reject("unsupported_op",op,pidText));
            }
        }

        if(role=="coop_partner"&&coopFarmhand!=null) {
            string selfId=Game1.player.UniqueMultiplayerID.ToString();
            switch(op) {
                case "pause":coopFarmhand.PauseFromUi();return EncodeReceipt(Commit("paused",selfId));
                case "resume":return EncodeReceipt(coopFarmhand.StartFromUi()
                    ?Commit("resumed",selfId)
                    :Reject("guest_not_ready","close menus and wait until the farmhand can move",selfId));
                case "set_play_along": {
                    bool? on=OptBool("enabled");
                    if(!on.HasValue)return EncodeReceipt(Reject("invalid_play_along_args","enabled boolean required",selfId));
                    coopFarmhand.SetPlayAlong(on.Value);
                    return EncodeReceipt(Commit(on.Value?"play_along=on":"play_along=off",selfId));
                }
                case "set_goal": {
                    string text=CoopProtocol.Plain(Str("text"),400);
                    if(text.Length==0)return EncodeReceipt(Reject("empty_goal","goal text required",selfId));
                    coopFarmhand.SetGoalFromUi(text);
                    return EncodeReceipt(Commit("goal_updated",selfId));
                }
                default:
                    return EncodeReceipt(Reject("partner_op_not_allowed",op,selfId));
            }
        }

        return EncodeReceipt(Reject("coop_session_required","requires multiplayer host or partner"));
    }

    internal string CoopBridgeChat(string sessionId,string json) {
        using var doc=JsonDocument.Parse(json);
        var root=doc.RootElement;
        string Str(string k,string d="")=>root.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??d:d;

        string commandId=Str("command_id").Trim();
        string reqSession=Str("session_id").Trim();
        string text=CoopProtocol.Plain(Str("text"),400);
        string mode=Str("mode","chat").Trim();
        if(commandId.Length==0||commandId.Length>120)throw new InvalidOperationException("command_id_required");
        long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if(reqSession!=sessionId)return EncodeReceipt(new(CoopBridgeProtocol,commandId,sessionId,"rejected","stale_session","chat",null,null,"session_id mismatch",now));
        if(coopReceipts.TryGet(sessionId,commandId,out var cached)&&cached!=null)return EncodeReceipt(cached);

        CoopCommandReceipt Reject(string code,string detail="",string? peerId=null)=>coopReceipts.Record(new(CoopBridgeProtocol,commandId,sessionId,"rejected",code,"chat",peerId,null,detail,now));
        CoopCommandReceipt Accept(string detail,string? peerId=null,string? orderId=null)=>coopReceipts.Record(new(CoopBridgeProtocol,commandId,sessionId,"accepted",null,"chat",peerId,orderId,detail,now));

        if(text.Length==0)return EncodeReceipt(Reject("empty_text","chat text required"));
        if(mode is not ("chat" or "advice" or "remember" or "forget"))return EncodeReceipt(Reject("invalid_chat_mode",mode));
        if(ResolveCoopBridgeRole()=="coop_host"&&coopHost!=null) {
            var (pid,resolveErr)=ResolveTargetPeer(Str("peer_id"),Str("peer_name"));
            if(pid==0)return EncodeReceipt(Reject(resolveErr??"no_coop_peer_online",ResolveErrorDetail(resolveErr)));
            string oid=coopHost.SendChatOrAdvice(pid,mode,text);
            return EncodeReceipt(Accept($"dispatched:{mode}",pid.ToString(),oid));
        }
        return EncodeReceipt(Reject("host_required","chat bridge requires coop_host"));
    }

    internal string CoopBridgeReceipt(string sessionId,string commandId) {
        if(coopReceipts.TryGet(sessionId,commandId,out var receipt)&&receipt!=null)return EncodeReceipt(receipt);
        return AgentJson.Encode(new{protocol=CoopBridgeProtocol,command_id=commandId,unknown=true});
    }

    internal string CoopBridgeEvents(long afterSeq,int limit) {
        var (nextCursor,events)=CoopEvents.ReadAfter(Math.Max(0,afterSeq),limit);
        return AgentJson.Encode(new {
            protocol=CoopBridgeProtocol,
            after=Math.Max(0,afterSeq),
            next_cursor=nextCursor,
            events=events.Select(e=>new {
                seq=e.Seq,
                at=e.AtUnixMs,
                kind=e.Kind,
                actor_id=e.ActorId,
                actor_name=e.ActorName,
                text=e.Text,
                data=e.Data
            }).ToArray()
        });
    }

    private (long PeerId,string? RejectionCode) ResolveTargetPeer(string peerIdStr,string peerName) {
        if(coopHost==null||coopHost.Peers.Count==0)return (0,"no_coop_peer_online");
        var peerNames=coopHost.Peers.ToDictionary(kv=>kv.Key,kv=>kv.Value.Name);
        return CoopPeerResolver.Resolve(peerNames,peerIdStr,peerName);
    }

    private static string ResolveErrorDetail(string? code)=>code switch {
        "peer_not_found"=>"requested peer_id or peer_name is not online",
        "ambiguous_peer"=>"multiple AI farmhands match; specify peer_id",
        _=>"no connected AI farmhand"
    };

    private static string EncodeReceipt(CoopCommandReceipt r)=>AgentJson.Encode(new {
        protocol=r.Protocol,
        command_id=r.CommandId,
        session_id=r.SessionId,
        command_status=r.CommandStatus,
        rejection_code=r.RejectionCode,
        op=r.Op,
        peer_id=r.PeerId,
        order_id=r.OrderId,
        detail=r.Detail,
        at=r.AtUnixMs
    });
}
