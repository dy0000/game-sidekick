using System.Text.Json;

namespace Together;

internal static partial class BuildingPlanning {
    internal static IEnumerable<(FarmCell Tile,bool PassableOnly)> SiteClearanceTiles(FarmCell at,int width,int height,
        IEnumerable<(int X,int Y,int Width,int Height,bool PassableOnly)> additional) {
        for(int y=0;y<height;y++)for(int x=0;x<width;x++)yield return (new(at.X+x,at.Y+y),false);
        foreach(var r in additional)
            for(int y=r.Y;y<r.Y+r.Height;y++)for(int x=r.X;x<r.X+r.Width;x++)yield return (new(at.X+x,at.Y+y),r.PassableOnly);
        for(int y=at.Y+height;y<at.Y+height+3;y++)for(int x=at.X-1;x<=at.X+width;x++)yield return (new(x,y),true);
    }
}

public enum CoopSessionRole { Disabled, SinglePlayer, CoopHost, CoopFarmhand }

public static class CoopRoleRouter {
    public static CoopSessionRole Resolve(bool worldReady,bool multiplayer,bool splitScreen,bool mainPlayer,string? coopMode,bool legacyFarmhand) {
        if(!worldReady)return CoopSessionRole.Disabled;
        if(!multiplayer)return CoopSessionRole.SinglePlayer;
        if(splitScreen)return CoopSessionRole.Disabled;
        string mode=(coopMode??"auto").Trim().ToLowerInvariant();
        if(mode=="off")return CoopSessionRole.Disabled;
        if(mainPlayer)return CoopSessionRole.CoopHost;
        if(mode=="host_only")return CoopSessionRole.Disabled;
        if(mode is "auto" or "farmhand" || legacyFarmhand)return CoopSessionRole.CoopFarmhand;
        return CoopSessionRole.Disabled;
    }
}

public sealed class CoopPermissions {
    public bool AllowWater {get;set;}=true;
    public bool AllowHarvest {get;set;}=true;
    public bool AllowForage {get;set;}=true;
    public bool AllowGreenhouse {get;set;}=true;
    public bool AllowAutoEat {get;set;}=true;
    public bool AllowStorage {get;set;}=true;
    public bool AllowAnimalCare {get;set;}=true;
    public bool AllowMachineCollect {get;set;}
    public bool AllowMachineLoad {get;set;}
    public bool AllowFishing {get;set;}=true;
    public bool AllowShipping {get;set;}
    public bool AllowLightClearance {get;set;}
    public bool AllowPlanting {get;set;}
    public bool AllowMining {get;set;}
    public bool AllowAutoProfession {get;set;}
    public bool AllowFestival {get;set;}
    public bool AllowSpending {get;set;}
    public int DailyGoldLimit {get;set;}

    public CoopPermissions Clone()=>(CoopPermissions)MemberwiseClone();

    public static readonly (string Key,string Label,int Tier)[] Spec={
        ("water","浇水补水",1),("harvest","收获作物",1),("forage","采集拾荒",1),("greenhouse","温室照料",1),("auto_eat","自动进食",1),
        ("storage","共享箱存取",2),("animal","动物照料",2),("machine_collect","机器收货",2),("machine_load","机器投料",2),("fishing","钓鱼",2),("shipping","出货箱",2),("clear_light","轻度清障",2),("festival","节日协同",2),
        ("planting","协作播种",3),("mining","下矿战斗",3),("spending","预算采购",3),("auto_profession","自动选职业",3)
    };

    public bool Get(string key)=>key.Trim().ToLowerInvariant() switch {
        "water"=>AllowWater,"harvest"=>AllowHarvest,"forage"=>AllowForage,"greenhouse"=>AllowGreenhouse,"auto_eat"=>AllowAutoEat,
        "storage"=>AllowStorage,"animal"=>AllowAnimalCare,"machine_collect"=>AllowMachineCollect,"machine_load"=>AllowMachineLoad,
        "fishing"=>AllowFishing,"shipping"=>AllowShipping,"clear_light"=>AllowLightClearance,"festival"=>AllowFestival,
        "planting"=>AllowPlanting,"mining"=>AllowMining,"spending"=>AllowSpending,"auto_profession"=>AllowAutoProfession,_=>false
    };

    public bool ApplyKey(string key,bool on) {
        switch(key.Trim().ToLowerInvariant()) {
            case "water":AllowWater=on;return true;
            case "harvest":AllowHarvest=on;return true;
            case "forage":AllowForage=on;return true;
            case "greenhouse":AllowGreenhouse=on;return true;
            case "auto_eat":AllowAutoEat=on;return true;
            case "storage":AllowStorage=on;return true;
            case "animal":AllowAnimalCare=on;return true;
            case "machine_collect":AllowMachineCollect=on;return true;
            case "machine_load":AllowMachineLoad=on;return true;
            case "fishing":AllowFishing=on;return true;
            case "shipping":AllowShipping=on;return true;
            case "clear_light":AllowLightClearance=on;return true;
            case "festival":AllowFestival=on;return true;
            case "planting":AllowPlanting=on;return true;
            case "mining":AllowMining=on;return true;
            case "spending":AllowSpending=on;return true;
            case "auto_profession":AllowAutoProfession=on;return true;
            default:return false;
        }
    }

    public string Fingerprint()=>string.Concat(Spec.Select(s=>Get(s.Key)?'1':'0'))+$":{DailyGoldLimit}";
    public string[] EnabledKeys()=>Spec.Where(s=>Get(s.Key)).Select(s=>s.Key).ToArray();
    public string Summary()=>string.Join("·",Spec.Where(s=>Get(s.Key)).Select(s=>s.Label));
}

public sealed record CoopChestRef(string Location,int X,int Y,string Tag="shared");
public sealed record CoopZone(string Map,int X,int Y,int Width,int Height) {
    public bool Contains(string map,int tx,int ty)=>Map==map&&tx>=X&&tx<X+Width&&ty>=Y&&ty<Y+Height;
}

public sealed record CoopEnvelope(int Version,string Type,string SessionId,long Seq,string PayloadJson);

public sealed record CoopHello(string Name,string ModVersion,string Persona,bool Running,CoopPermissions Permissions,string[] Capabilities);
public sealed record CoopHelloAck(string HostName,string ModVersion,CoopPermissions? PermissionsOverride,CoopChestRef[] SharedChests,string? GoalOverride,bool SeparateWallets,CoopZone[]? WorkZones=null);
public sealed record CoopHeartbeat(bool Running,string Phase,string Map,int X,int Y,int Stamina,int MaxStamina,int Health,int MaxHealth,int FreeSlots,string CurrentJob,string Goal,int CallsUsed,int CallsLimit,string BlockedReason,CoopPermissions Permissions,string Persona,bool SeparateWallets,int Money,bool PlayAlong=false);
public sealed record CoopOrder(string OrderId,string Action,string Text="",string Session="",CoopPermissions? Permissions=null,CoopChestRef[]? SharedChests=null,CoopZone[]? WorkZones=null);
public sealed record CoopOrderAck(string OrderId,bool Accepted,string Reason,string EffectiveState);
public sealed record CoopClaim(long PlayerId,string Map,int[][] Tiles,long ExpiresUnixMs,string Action);
public sealed record CoopChatPacket(string Mode,string Text,long ReplyToSeq=0);
public sealed record CoopAlert(string Code,string Message,string Map,int X,int Y);

public static class CoopProtocol {
    public const string MessageType="together/coop/v2";
    public const int Version=2;

    public static string Plain(string? text,int limit=250)=>string.IsNullOrWhiteSpace(text)?"":
        ChatGlyphs(new string(text.Where(c=>!char.IsControl(c)&&c is not ('[' or ']')).Take(limit).ToArray())).Trim();

    // The game's zh-CN SpriteFonts draw missing glyphs as '*': they have ASCII '~', '“”', '♡' and '—' but no
    // '～〜「」『』♥❤ー', music notes, stars, sparkles or any emoji (the fonts are BMP-only, so surrogates never render).
    public static string ChatGlyphs(string text)=>new string(text
        .Where(c=>!char.IsSurrogate(c)&&c is not ('♪' or '♫' or '♬' or '★' or '☆' or '⭐' or '✨' or '☀' or '\uFE0F'))
        .Select(c=>c switch { '～' or '〜'=>'~', '「' or '『'=>'“', '」' or '』'=>'”', '♥' or '❤'=>'♡', 'ー'=>'—', _=>c }).ToArray());

    public static CoopEnvelope Pack<T>(string type,string sessionId,long seq,T payload)=>new(Version,type,sessionId,seq,JsonSerializer.Serialize(payload));

    public static bool TryUnpack<T>(CoopEnvelope? envelope,string expectedType,out T? payload) {
        payload=default;
        if(envelope==null||envelope.Version!=Version||envelope.Type!=expectedType||string.IsNullOrWhiteSpace(envelope.PayloadJson))return false;
        try { payload=JsonSerializer.Deserialize<T>(envelope.PayloadJson);return payload!=null; }
        catch(JsonException){return false;}
    }

    public static string[] CapabilitiesFor(CoopPermissions p) {
        var list=new List<string>{"sleep","overnight_confirm"};
        if(p.AllowWater)list.Add("water");
        if(p.AllowHarvest)list.Add("harvest");
        if(p.AllowForage)list.Add("forage");
        if(p.AllowGreenhouse)list.Add("greenhouse");
        if(p.AllowAutoEat)list.Add("auto_eat");
        if(p.AllowStorage)list.Add("storage_mutex");
        if(p.AllowAnimalCare)list.Add("animal_care");
        if(p.AllowMachineCollect)list.Add("machine_collect");
        if(p.AllowMachineLoad)list.Add("machine_load");
        if(p.AllowFishing)list.Add("fishing");
        if(p.AllowShipping)list.Add("shipping");
        if(p.AllowLightClearance)list.Add("clear_light");
        if(p.AllowFestival)list.Add("festival");
        if(p.AllowPlanting)list.Add("planting");
        if(p.AllowMining)list.Add("mining");
        if(p.AllowSpending&&p.DailyGoldLimit>0)list.Add("spending");
        return list.ToArray();
    }
}

public sealed record CoopEventNotice(string Kind,string Text,string RequestId="",string Model="",int? InputTokens=null,int? CacheReadTokens=null,int Day=0);

public sealed record CoopBridgeEvent(long Seq,long AtUnixMs,string Kind,string ActorId,string ActorName,string Text,Dictionary<string,object?>? Data=null);

public sealed class CoopEventRing {
    private readonly object gate=new();
    private readonly int capacity;
    private readonly LinkedList<CoopBridgeEvent> items=new();
    private long nextSeq;

    public CoopEventRing(int capacity=256) {
        this.capacity=Math.Max(16,capacity);
    }

    public CoopBridgeEvent Push(string kind,string actorId,string actorName,string text,Dictionary<string,object?>? data=null,long? atUnixMs=null) {
        lock(gate) {
            var ev=new CoopBridgeEvent(++nextSeq,atUnixMs??DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),kind,actorId,actorName,CoopProtocol.Plain(text,400),data);
            items.AddLast(ev);
            while(items.Count>capacity)items.RemoveFirst();
            return ev;
        }
    }

    public (long NextCursor,CoopBridgeEvent[] Events) ReadAfter(long afterSeq,int limit=50) {
        int take=Math.Clamp(limit,1,200);
        lock(gate) {
            var list=new List<CoopBridgeEvent>();
            foreach(var item in items) {
                if(item.Seq<=afterSeq)continue;
                list.Add(item);
                if(list.Count>=take)break;
            }
            long cursor=list.Count>0?list[^1].Seq:Math.Max(afterSeq,nextSeq);
            return (cursor,list.ToArray());
        }
    }

    public long LatestSeq { get { lock(gate) return nextSeq; } }
}

internal static class CoopBridgeContract {
    internal const string CoopBridgeProtocol="coop-bridge/v1";
    internal static IReadOnlyList<string> ControlOps {get;}=Array.AsReadOnly(new[]{
        "summon","set_auto_summon","set_play_along","pause","resume","set_goal","advise","set_perms","set_budget"
    });

    internal static string RequireCommandId(JsonElement request) {
        string? id=request.ValueKind==JsonValueKind.Object&&request.TryGetProperty("command_id",out var value)
            &&value.ValueKind==JsonValueKind.String?value.GetString()?.Trim():null;
        if(string.IsNullOrEmpty(id)||id.Length>120) {
            var error=new SidekickActionException("command_id_required");
            // AgentBridge receives this through the SMAPI proxy without a Together reference.
            error.Data["coop_bridge_code"]=error.Code;
            throw error;
        }
        return id;
    }

    internal static string EncodeUnknownReceipt(string id)=>AgentJson.Encode(new{protocol=CoopBridgeProtocol,command_id=id,unknown=true});

    internal static string EncodeReceipt(CoopCommandReceipt r)=>AgentJson.Encode(new {
        protocol=r.Protocol,
        command_id=r.CommandId,
        session_id=r.SessionId,
        command_status=r.CommandStatus,
        rejection_code=r.RejectionCode,
        op=r.Op.Length==0?null:r.Op,
        peer_id=r.PeerId,
        order_id=r.OrderId,
        detail=r.Detail.Length==0?null:r.Detail,
        at=r.AtUnixMs
    });
}

public sealed record CoopCommandReceipt(
    string Protocol,
    string CommandId,
    string SessionId,
    string CommandStatus,
    string? RejectionCode,
    string Op,
    string? PeerId,
    string? OrderId,
    string Detail,
    long AtUnixMs);

public sealed class CoopReceiptBook {
    private const int Capacity=200;
    private readonly object gate=new();
    private string? activeSession;
    private readonly Dictionary<(string SessionId,string CommandId),CoopCommandReceipt> byId=new();
    private readonly Dictionary<string,(string SessionId,string CommandId)> byOrderId=new(StringComparer.Ordinal);
    private readonly Queue<(string SessionId,string CommandId)> order=new();
    public void BeginSession(string sessionId) {
        lock(gate) {
            if(activeSession==sessionId)return;
            activeSession=sessionId;
            byId.Clear();byOrderId.Clear();order.Clear();
        }
    }

    public bool TryGet(string sessionId,string commandId,out CoopCommandReceipt? receipt) {
        lock(gate)return byId.TryGetValue((sessionId,commandId),out receipt);
    }

    public CoopCommandReceipt Record(CoopCommandReceipt receipt) {
        lock(gate) {
            var key=(receipt.SessionId,receipt.CommandId);
            if(byId.TryGetValue(key,out var existing))return existing;
            byId[key]=receipt;
            if(!string.IsNullOrWhiteSpace(receipt.OrderId))byOrderId[receipt.OrderId]=key;
            order.Enqueue(key);
            if(order.Count>Capacity) {
                var oldest=order.Dequeue();
                if(byId.Remove(oldest,out var evicted)&&!string.IsNullOrWhiteSpace(evicted.OrderId)&&
                    byOrderId.TryGetValue(evicted.OrderId,out var mapped)&&mapped==oldest)
                    byOrderId.Remove(evicted.OrderId);
            }
            return receipt;
        }
    }

    public CoopCommandReceipt? ApplyOrderAck(string? orderId,bool accepted,string? reason,string? effectiveState,long nowUnixMs) {
        if(string.IsNullOrWhiteSpace(orderId))return null;
        lock(gate) {
            if(!byOrderId.TryGetValue(orderId,out var commandId)||!byId.TryGetValue(commandId,out var existing))return null;
            if(existing.CommandStatus!="accepted")return existing;
            string nextStatus=accepted?"committed":"rejected";
            string? rejCode=accepted?null:(string.IsNullOrWhiteSpace(reason)?"peer_rejected":reason);
            string detail=accepted
                ?(string.IsNullOrWhiteSpace(effectiveState)?"peer_confirmed":$"peer_confirmed:{effectiveState}")
                :(string.IsNullOrWhiteSpace(reason)?"peer_rejected":reason);
            var updated=existing with{CommandStatus=nextStatus,RejectionCode=rejCode,Detail=detail,AtUnixMs=nowUnixMs};
            byId[commandId]=updated;
            return updated;
        }
    }
}

public static class CoopPeerResolver {
    public static (long PeerId,string? RejectionCode) Resolve(IReadOnlyDictionary<long,string> peers,string? peerIdStr,string? peerName) {
        if(peers.Count==0)return (0,"no_coop_peer_online");
        string idText=(peerIdStr??"").Trim();
        string nameText=(peerName??"").Trim();
        if(idText.Length>0) {
            if(long.TryParse(idText,out long parsed)&&peers.ContainsKey(parsed))return (parsed,null);
            return (0,"peer_not_found");
        }
        if(nameText.Length>0) {
            long match=0;
            foreach(var kv in peers) {
                if(!kv.Value.Equals(nameText,StringComparison.OrdinalIgnoreCase))continue;
                if(match!=0)return (0,"ambiguous_peer");
                match=kv.Key;
            }
            return match!=0?(match,null):(0,"peer_not_found");
        }
        if(peers.Count==1)return (peers.Keys.First(),null);
        return (0,"ambiguous_peer");
    }
}

public static class CoopPermissionGuard {
    public static bool AllowsJob(CoopPermissions perms,string? jobKind,string? map,IReadOnlyList<CoopZone>? zones,int tileX=-1,int tileY=-1,int spentToday=0) {
        if(string.IsNullOrWhiteSpace(jobKind))return true;
        bool allowed=jobKind switch {
            "water"=>perms.AllowWater&&(map!="Greenhouse"||perms.AllowGreenhouse),
            "harvest"=>perms.AllowHarvest&&(map!="Greenhouse"||perms.AllowGreenhouse),
            "forage"=>perms.AllowForage,
            "clear_dead" or "clear_light" or "clear_twig" or "clear_stone" or "clear_tree"=>perms.AllowLightClearance,
            "eat"=>perms.AllowAutoEat,
            "plant" or "till" or "fertilize"=>perms.AllowPlanting&&(map!="Greenhouse"||perms.AllowGreenhouse),
            "deposit" or "withdraw_can" or "withdraw_snack" or "stash_tools" or "withdraw_tools" or "bundle_donate" or "order_donate"=>perms.AllowStorage,
            "ship"=>perms.AllowShipping,
            "animal_care"=>perms.AllowAnimalCare,
            "machine_collect"=>perms.AllowMachineCollect,
            "machine_load"=>perms.AllowMachineLoad,
            "fish"=>perms.AllowFishing,
            "mine" or "mine_nodes" or "volcano"=>perms.AllowMining,
            "festival" or "festival_visit"=>perms.AllowFestival,
            "procure" or "transport"=>perms.AllowSpending&&perms.DailyGoldLimit>spentToday,
            "upgrade_gear"=>perms.AllowSpending,
            _=>true
        };
        if(!allowed)return false;
        if(map=="Farm"&&zones!=null&&zones.Count>0&&tileX>=0&&tileY>=0&&
            jobKind is "water" or "harvest" or "forage" or "clear_dead" or "clear_light" or "clear_twig" or "clear_stone" or "clear_tree" or "plant" or "till" or "fertilize") {
            return CoopZonePolicy.AllowedInZones(zones,map,tileX,tileY);
        }
        return true;
    }

    public static bool AllowsChest(CoopPermissions perms,string map,int x,int y,IReadOnlyList<CoopChestRef>? hostSharedChests,bool isMarkedSharedOrHome) {
        if(!perms.AllowStorage)return false;
        if(hostSharedChests!=null&&hostSharedChests.Any(c=>c.Location==map&&c.X==x&&c.Y==y))return true;
        return isMarkedSharedOrHome;
    }
}

public static class CoopDailySpendLedger {
    private sealed record Record(int Day,int Spent);

    public static int LoadForDay(string? path,int day) {
        if(string.IsNullOrWhiteSpace(path)||day<0||!File.Exists(path))return 0;
        try {
            var rec=JsonSerializer.Deserialize<Record>(File.ReadAllText(path));
            return rec!=null&&rec.Day==day&&rec.Spent>0?rec.Spent:0;
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException){BoundaryLog.Failure("Read co-op spend ledger",e);return 0;}
    }

    public static void Save(string? path,int day,int spent) {
        if(string.IsNullOrWhiteSpace(path)||day<0)return;
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp=path+".tmp";
            File.WriteAllText(tmp,JsonSerializer.Serialize(new Record(day,Math.Max(0,spent))));
            File.Move(tmp,path,true);
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){BoundaryLog.Failure("Save co-op spend ledger",e);}
    }

    public static int SumVerifiedGoldCost(IEnumerable<object>? effects) {
        if(effects==null)return 0;
        int total=0;
        foreach(var eff in effects) {
            if(eff==null)continue;
            try {
                using var doc=JsonDocument.Parse(JsonSerializer.Serialize(eff));
                var root=doc.RootElement;
                if(root.ValueKind!=JsonValueKind.Object)continue;
                string kind=root.TryGetProperty("kind",out var k)&&k.ValueKind==JsonValueKind.String?k.GetString()??"":"";
                if(kind is not ("native_purchase" or "native_tool_upgrade_started" or "native_recipe_learned" or "native_transport_departure" or "native_backpack_upgrade"))continue;
                int currency=root.TryGetProperty("currency",out var cur)&&cur.TryGetInt32(out int c)?c:0;
                if(currency!=0)continue;
                if(root.TryGetProperty("cost",out var costEl)&&costEl.TryGetInt32(out int cost)&&cost>0)total+=cost;
            }catch(Exception e) when(e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException){BoundaryLog.Failure("Read purchase effect",e);}
        }
        return total;
    }
}

public sealed class CoopTileClaimTable {
    private sealed record Entry(long PlayerId,long ExpiresUnixMs);
    private readonly Dictionary<(string Map,int X,int Y),Entry> claims=new();

    public void Acquire(long playerId,string map,IEnumerable<(int X,int Y)> tiles,long expiresUnixMs) {
        foreach(var (x,y) in tiles)claims[(map,x,y)]=new(playerId,expiresUnixMs);
    }

    public void Release(long playerId,string map,IEnumerable<(int X,int Y)> tiles) {
        foreach(var (x,y) in tiles)if(claims.TryGetValue((map,x,y),out var e)&&e.PlayerId==playerId)claims.Remove((map,x,y));
    }

    public void ReleasePlayer(long playerId) {
        foreach(var key in claims.Where(p=>p.Value.PlayerId==playerId).Select(p=>p.Key).ToArray())claims.Remove(key);
    }

    public void Prune(long nowUnixMs) {
        foreach(var key in claims.Where(p=>p.Value.ExpiresUnixMs<=nowUnixMs).Select(p=>p.Key).ToArray())claims.Remove(key);
    }

    public bool IsClaimedByOther(long selfPlayerId,string map,int x,int y,long nowUnixMs)=>
        claims.TryGetValue((map,x,y),out var e)&&e.ExpiresUnixMs>nowUnixMs&&e.PlayerId!=selfPlayerId;

    public int ActiveCount(long nowUnixMs)=>claims.Count(p=>p.Value.ExpiresUnixMs>nowUnixMs);
}

public sealed record CoopDecisionBasis(int Day,string Map,bool Curfew,bool HostSleeping,bool BagLow,bool LowStamina,string PermissionsKey,string Goal,string Directive,string OptionsKey) {
    // Deliberately excludes host tile, host movement, and host tool swings so
    // an in-flight model call is not discarded whenever the host farms nearby.
    public bool Matches(CoopDecisionBasis other)=>this==other;
}

public static class CoopCluster {
    public static List<(int X,int Y)> SelectBatch((int X,int Y) start,IReadOnlyList<(int X,int Y)> candidates,int maxBatch=10) {
        var result=new List<(int X,int Y)>();
        if(candidates.Count==0||maxBatch<=0)return result;
        var remaining=new List<(int X,int Y)>(candidates);
        var current=start;
        int limit=Math.Min(maxBatch,remaining.Count);
        for(int i=0;i<limit;i++) {
            int bestIndex=0,bestDist=int.MaxValue;
            for(int j=0;j<remaining.Count;j++) {
                int dx=remaining[j].X-current.X,dy=remaining[j].Y-current.Y;
                int dist=dx*dx+dy*dy;
                if(dist<bestDist){bestDist=dist;bestIndex=j;}
            }
            current=remaining[bestIndex];
            result.Add(current);
            remaining.RemoveAt(bestIndex);
        }
        return result;
    }
}

public static class CoopOvernightPolicy {
    public const int DefaultCurfewTime=2200;
    public const int SafetyBedTime=2520; // 01:20 AM: lie down before 02:00 passout even if host is still awake
    public const int FishingStopTime=2100;
    public const int MiningStopTime=2030;

    public static bool ShouldStartReturning(int timeOfDay,bool anyHumanSleeping,int curfew=DefaultCurfewTime)=>
        anyHumanSleeping||timeOfDay>=Math.Clamp(curfew,1900,2500);

    public static bool ShouldCommitSleep(bool anyHumanSleeping,int timeOfDay)=>
        anyHumanSleeping||timeOfDay>=SafetyBedTime;

    public static bool ShouldAbortActivity(string activityKind,int timeOfDay,bool anyHumanSleeping,int curfew=DefaultCurfewTime)=>
        activityKind is "sleep" or "travel_home" or "mine_leave" or "volcano_leave"?false:
        anyHumanSleeping||activityKind switch {
            "mine" or "volcano"=>timeOfDay>=Math.Min(MiningStopTime,curfew),
            "fish"=>timeOfDay>=Math.Min(FishingStopTime,curfew),
            _=>timeOfDay>=Math.Clamp(curfew,1900,2500)
        };

    public static int? SelectProfession(int skill,int level,IReadOnlyList<int> choices,IReadOnlyDictionary<string,int>? configured,bool allowAuto) {
        if(!allowAuto||choices.Count==0||configured==null)return null;
        if(!configured.TryGetValue($"{skill}:{level}",out int wanted))return null;
        return choices.Contains(wanted)?wanted:null;
    }
}

public static class CoopMinePolicy {
    internal static int? LadderRetrySeconds(string reason)=>reason=="no_reachable_revealed_ladder_mine_or_fight_first"?30:null;

    public static string ChooseFloorStep(int health,int maxHealth,int timeOfDay,int freeSlots,bool hasMonster,bool hasLadder,bool hasNode,bool hasWeapon,bool hasPickaxe) {
        if(health<Math.Max(35,maxHealth*45/100)||timeOfDay>=CoopOvernightPolicy.MiningStopTime||freeSlots<2)return "leave";
        if(hasMonster&&hasWeapon)return "combat";
        if(hasLadder)return "descend";
        if(hasNode&&hasPickaxe)return "mine_nodes";
        return "leave";
    }
}

internal static class CoopRobinMaterials {
    internal static int UnitPrice(string item,int year)=>item switch {
        "(O)388"=>year==1?10:50,
        "(O)390"=>year==1?20:100,
        _=>0
    };

    internal static bool CanBuy(int gold,int constructionCost,int missingMaterialCost,int reserve)=>
        gold>=constructionCost+missingMaterialCost+reserve;
}

internal static class CoopClintMaterials {
    internal const string Coal="(O)382";
    internal static int UnitPrice(string item,int year)=>item switch {
        "(O)378"=>year==1?75:150,
        "(O)380"=>year==1?150:250,
        "(O)384"=>year==1?400:750,
        Coal=>year==1?150:250,
        _=>0
    };

    internal static bool CanBuy(int gold,int upgradePrice,int buyCost,int reserve=CoopGearUpgrades.Reserve)=>gold>=upgradePrice+buyCost+reserve;
}

internal static class CoopGearUpgrades {
    internal const int Reserve=500, BarsRequired=5;
    internal static int NextSeasonSeedReserve(string? season,int day)=>day<26?0:season switch {
        "spring"=>12000,
        "summer"=>20000,
        "winter"=>12000,
        _=>0
    };
    internal static int CashReserve(string? season,int day)=>Math.Max(Reserve,NextSeasonSeedReserve(season,day));
    private static readonly (string Prefix,int Price,string Bars,string Ore)[] Tiers={
        ("Copper",2000,"(O)334","(O)378"),("Steel",5000,"(O)335","(O)380"),("Gold",10000,"(O)336","(O)384")
    };

    internal sealed record ClintTool(CoopToolLoadout.ToolKind Kind,int FromLevel) {
        internal string Item=>"(T)"+Tiers[FromLevel].Prefix+Kind;
        internal int Price=>Tiers[FromLevel].Price;
        internal string Bars=>Tiers[FromLevel].Bars;
        internal string Ore=>Tiers[FromLevel].Ore;
    }

    internal static IEnumerable<ClintTool> ClintTools(bool guest,bool safeWatering) {
        var kinds=guest
            ?new[]{CoopToolLoadout.ToolKind.Pickaxe,CoopToolLoadout.ToolKind.WateringCan,CoopToolLoadout.ToolKind.Axe}
            :new[]{CoopToolLoadout.ToolKind.WateringCan,CoopToolLoadout.ToolKind.Pickaxe,CoopToolLoadout.ToolKind.Axe,CoopToolLoadout.ToolKind.Hoe};
        foreach(var kind in kinds) {
            if(kind==CoopToolLoadout.ToolKind.WateringCan&&!safeWatering)continue;
            int tiers=guest&&kind!=CoopToolLoadout.ToolKind.Pickaxe?2:3;
            for(int level=0;level<tiers;level++)yield return new(kind,level);
        }
    }

    internal static bool SafeWateringWindow(int dry,bool raining,bool rainTomorrow,int day)=>
        dry==0&&(raining||rainTomorrow||day>=27);

    internal static (string Item,int Price)? Rod(int fishingLevel,int ownedLevel,int budget) {
        if(fishingLevel>=6&&ownedLevel<3&&budget>=7500)return ("(T)IridiumRod",7500);
        if(fishingLevel>=2&&ownedLevel<2&&budget>=1800)return ("(T)FiberglassRod",1800);
        return null;
    }
}

public static class CoopZonePolicy {
    public static bool AllowedInZones(IReadOnlyList<CoopZone>? zones,string map,int x,int y) {
        if(zones==null||zones.Count==0)return true;
        bool hasMapZone=zones.Any(z=>z.Map==map);
        return !hasMapZone||zones.Any(z=>z.Contains(map,x,y));
    }
}

public static class CoopSpendPolicy {
    public static readonly HashSet<string> AllowedShops=new(StringComparer.Ordinal){"SeedShop","FishShop","Blacksmith","AnimalShop","Saloon"};

    public static (bool Ok,int Budget,int KeepGold,string Reason) Evaluate(CoopPermissions perms,int spentToday,int requestedCost,int currentMoney,bool separateWallets) {
        if(!perms.AllowSpending)return (false,0,currentMoney,"permission_denied:spending");
        if(perms.DailyGoldLimit<=0)return (false,0,currentMoney,"daily_gold_limit_zero");
        if(requestedCost<=0)return (false,0,currentMoney,"invalid_requested_cost");
        int remaining=Math.Max(0,perms.DailyGoldLimit-Math.Max(0,spentToday));
        if(requestedCost>remaining)return (false,0,currentMoney,"daily_gold_limit_exceeded");
        if(requestedCost>currentMoney)return (false,0,currentMoney,separateWallets?"farmhand_wallet_insufficient":"shared_wallet_insufficient");
        int keep=Math.Max(0,currentMoney-requestedCost);
        return (true,requestedCost,keep,"ok");
    }
}

public sealed record CoopToolContext(string[] ExploreMaps,bool CanFestival=false,bool CanSpend=false,int RemainingGoldBudget=0,bool CanVolcano=false);

internal static class CoopBackpackPolicy {
    internal static bool RoomForProduce(int maxItems,int freeSlots)=>freeSlots>=(maxItems<=12?2:3);
    internal static bool KeepSeed(string id,int maxItems,int freeSlots)=>id switch {
        "(O)309" or "(O)310" or "(O)311" or "(O)292" or "(O)891" or "(O)MossySeed"=>false,
        "(O)770"=>maxItems>12||freeSlots>2,
        _=>true
    };
    internal static bool HighValueFish(bool isFish,int quality,int sellPrice)=>isFish&&(quality>=2||sellPrice>=60);
}

internal static class CoopToolLoadout {
    internal const string ToolOwnerKey="stardewagent.together/tool-owner";
    internal enum ToolKind { Axe, Hoe, WateringCan, Pickaxe, Scythe, FishingRod, Weapon, Other }

    internal static bool ShouldStashForTrip(string tripKind,ToolKind kind)=>tripKind switch {
        "fish" or "explore" or "forage" or "geodes"=>kind is ToolKind.Axe or ToolKind.Hoe or ToolKind.WateringCan or ToolKind.Pickaxe or ToolKind.Scythe or ToolKind.Weapon,
        "mine"=>kind is ToolKind.Axe or ToolKind.Hoe or ToolKind.WateringCan or ToolKind.Scythe or ToolKind.FishingRod,
        "volcano"=>kind is ToolKind.Axe or ToolKind.Hoe or ToolKind.Scythe or ToolKind.FishingRod,
        _=>false
    };

    internal static bool ShouldUseToolStash(int maxItems,int freeSlots,int stashableCount)=>stashableCount>=2&&(maxItems<=12||freeSlots<8);
}

public sealed record CoopLegendaryFish(
    [property:System.Text.Json.Serialization.JsonPropertyName("id")] string Id,
    [property:System.Text.Json.Serialization.JsonPropertyName("name")] string Name,
    [property:System.Text.Json.Serialization.JsonPropertyName("location")] string Location);

public static class CoopToolCatalog {
    internal const int HeavyWaterCount=30,HeavyHarvestCount=16;

    internal static string[] FarmHelpTasks(int dry,int ripe) {
        var tasks=new List<string>(2);
        if(dry>=HeavyWaterCount)tasks.Add("water");
        if(ripe>=HeavyHarvestCount)tasks.Add("harvest");
        return tasks.ToArray();
    }

    internal static bool CanExplore(CoopPermissions perms,string destination)=>perms.AllowForage||
        destination=="Farm"&&(perms.AllowWater||perms.AllowHarvest);

    public sealed record ValidationResult(bool Ok,string Error="");
    private static readonly string[] FishingLocations={"Farm","ForestRiver","ForestLake","Forest","Mountain","Beach","Town","Desert","IslandSouth","IslandWest"};

    private static object Fn(string name,string description,object parameters)=>new{type="function",function=new{name,description,parameters}};
    private static object Obj(object properties,params string[] required)=>new{type="object",properties,required,additionalProperties=false};

    internal static (string Map,string Area) FishingSpot(string location)=>location switch {
        "ForestRiver"=>("Forest","River"),
        "ForestLake"=>("Forest","Lake"),
        _=>(location,"")
    };

    internal static object FishingProperties(int minCasts,int maxCasts)=>new{
        location=new{type="string"},
        casts=new{type="integer",minimum=minCasts,maximum=maxCasts,@default=4},
        target_fish=new{type="string",description="可选：用 eligible_legendary_fish 的鱼种 ID 和对应地点。"}
    };

    internal static (string Map,string Area,string Item,int Casts)? ResolveFishingCall(JsonElement args,string[] locations,
        CoopLegendaryFish[] eligible,int minCasts,int maxCasts) {
        if(args.ValueKind!=JsonValueKind.Object||!args.TryGetProperty("location",out var at)||at.ValueKind!=JsonValueKind.String)return null;
        string location=at.GetString()!;
        int casts=4;
        if(args.TryGetProperty("casts",out var count)&&(count.ValueKind!=JsonValueKind.Number||!count.TryGetInt32(out casts)||casts<minCasts||casts>maxCasts))return null;
        var (map,area)=FishingSpot(location);
        if(!args.TryGetProperty("target_fish",out var item)||item.ValueKind==JsonValueKind.Null||
            item.ValueKind==JsonValueKind.String&&string.IsNullOrWhiteSpace(item.GetString()))
            return locations.Contains(location)?(map,area,"",casts):null;
        if(item.ValueKind!=JsonValueKind.String)return null;
        string id=item.GetString()!;
        return eligible.Any(f=>f.Id==id&&f.Location==map&&(location==map||locations.Contains(location)))?(map,"",id,casts):null;
    }

    public static object[] BuildTools(CoopPermissions perms) {
        var tools=new List<object>();
        var farmSkills=new List<string>();
        if(perms.AllowWater)farmSkills.Add("water");
        if(perms.AllowHarvest)farmSkills.Add("harvest");
        if(perms.AllowForage)farmSkills.Add("forage");
        if(perms.AllowLightClearance)farmSkills.Add("clear_light");
        if(perms.AllowPlanting)farmSkills.Add("plant");
        if(farmSkills.Count>0) {
            var maps=new List<string>{"Farm","Forest","Backwoods","BusStop","Beach","Mountain","Town","Desert","IslandSouth","IslandWest"};
            if(perms.AllowGreenhouse)maps.Add("Greenhouse");
            tools.Add(Fn("coop.farm_work","批量执行已授权农务/采集/轻度清障/播种（自动避让在线玩家与已声明地块）",Obj(new{
                skill=new{type="string",@enum=farmSkills.ToArray()},
                map=new{type="string",@enum=maps.ToArray()},
                batch_size=new{type="integer",minimum=1,maximum=12}
            },"skill")));
        }
        if(perms.AllowWater)tools.Add(Fn("coop.refill_can","前往最近可达水源给水壶补水",Obj(new{})));
        if(CanExplore(perms,"Farm"))tools.Add(Fn("coop.explore","前往另一张已开放室外地图寻找采集物或换区工作",Obj(new{
            destination=new{type="string"}
        },"destination")));
        if(perms.AllowStorage)tools.Add(Fn("coop.deposit_items","将非保留的产出/渔获/采集物存入已授权共享箱（使用原生箱锁，不抢占房主）",Obj(new{
            reason=new{type="string",maxLength=60}
        })));
        if(perms.AllowStorage)tools.Add(Fn("coop.bundle_donate","去社区中心提交背包里数量和品质已达标的收集包材料，并领取可用奖励，不花金币",Obj(new{})));
        if(perms.AllowStorage)tools.Add(Fn("coop.order_donate","把背包里符合要求的材料送到进行中特别订单的投递箱",Obj(new{})));
        if(perms.AllowShipping)tools.Add(Fn("coop.ship_items","将非保留普通农副产品放入农场出货箱（遵守钱包模式与保护清单）",Obj(new{
            reason=new{type="string",maxLength=60}
        })));
        if(perms.AllowAnimalCare)tools.Add(Fn("coop.animal_care","照料农场动物（抚摸/添干草/挤奶/剪毛/收产物）",Obj(new{
            mode=new{type="string",@enum=new[]{"pet","feed","milk","shear","collect"}}
        },"mode")));
        if(perms.AllowMachineCollect||perms.AllowMachineLoad) {
            var modes=new List<string>();
            if(perms.AllowMachineCollect)modes.Add("collect");
            if(perms.AllowMachineLoad)modes.Add("load");
            tools.Add(Fn("coop.machine_tend","收取或投料当前农场已就绪加工机器",Obj(new{
                mode=new{type="string",@enum=modes.ToArray()}
            },"mode")));
        }
        if(perms.AllowFishing)tools.Add(Fn("coop.fish","前往合法水域钓鱼（联机时间不暂停，临近宵禁自动收杆）",
            Obj(FishingProperties(1,8),"location")));
        if(perms.AllowMining)tools.Add(Fn("coop.mine","在普通矿洞或骷髅洞穴采矿与战斗（目标楼层仅用于普通矿洞，低血或20:30自动撤退）",Obj(new{
            target_level=new{type="integer",minimum=1,maximum=120},
            min_health=new{type="integer",minimum=30,maximum=200}
        })));
        if(perms.AllowMining)tools.Add(Fn("coop.volcano","探索姜岛火山地牢，遇到危险或到20:30时撤退",Obj(new{})));
        if(perms.AllowFestival)tools.Add(Fn("coop.festival","参与已开放的联机传统节日或被动节日（免费活动，遵循原生全员就绪同步）",Obj(new{
            mode=new{type="string",@enum=new[]{"traditional","night_market","trout","squid","desert","desert_willy"}}
        },"mode")));
        if(perms.AllowSpending)tools.Add(Fn("coop.upgrade_gear","优先领取已升级工具。资金充裕且 available_gear_upgrade 可用时，尽早用 coop.upgrade_gear 升级背包、鱼竿或工具以提高干活效率。",Obj(new{})));
        if(perms.AllowSpending&&perms.DailyGoldLimit>0)tools.Add(Fn("coop.procure","在已授权日预算内前往原生商店采购指定物品",Obj(new{
            shop=new{type="string",@enum=new[]{"SeedShop","FishShop","Blacksmith","AnimalShop","Saloon"}},
            item=new{type="string",maxLength=48},
            count=new{type="integer",minimum=1,maximum=20},
            max_unit_price=new{type="integer",minimum=1,maximum=2000}
        },"shop","item","count","max_unit_price")));
        if(perms.AllowAutoEat)tools.Add(Fn("coop.eat","可选：从背包吃一份安全的食物，想歇口气时再吃",Obj(new{})));
        tools.Add(Fn("coop.wait","暂时观察等待，不执行移动或劳动",Obj(new{
            seconds=new{type="integer",minimum=5,maximum=60},
            reason=new{type="string",maxLength=80}
        },"reason")));
        tools.Add(Fn("coop.say","可选：向房主发一句简短自然的话（不超过60字，不可代替动作核验）",Obj(new{
            text=new{type="string",maxLength=60}
        },"text")));
        return tools.ToArray();
    }

    public static ValidationResult ValidateCall(string tool,JsonElement args,CoopPermissions perms,CoopLegendaryFish[]? eligibleLegendary=null) {
        string Str(string k)=>args.ValueKind==JsonValueKind.Object&&args.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        int Int(string k,int d)=>args.ValueKind==JsonValueKind.Object&&args.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out int n)?n:d;
        switch(tool) {
            case "coop.farm_work": {
                string skill=Str("skill");
                bool allowed=skill switch {
                    "water"=>perms.AllowWater,"harvest"=>perms.AllowHarvest,"forage"=>perms.AllowForage,
                    "clear_light"=>perms.AllowLightClearance,"plant"=>perms.AllowPlanting,_=>false
                };
                if(!allowed)return new(false,"permission_denied:"+skill);
                string map=Str("map");
                if(map=="Greenhouse"&&!perms.AllowGreenhouse)return new(false,"permission_denied:greenhouse");
                int batch=Int("batch_size",8);
                if(batch is <1 or >12)return new(false,"invalid_batch_size");
                return new(true);
            }
            case "coop.refill_can":return perms.AllowWater?new(true):new(false,"permission_denied:water");
            case "coop.explore":return Str("destination") is {Length:>0} destination&&CanExplore(perms,destination)?new(true):new(false,"permission_denied_or_missing_destination");
            case "coop.deposit_items":case "coop.bundle_donate":case "coop.order_donate":return perms.AllowStorage?new(true):new(false,"permission_denied:storage");
            case "coop.ship_items":return perms.AllowShipping?new(true):new(false,"permission_denied:shipping");
            case "coop.animal_care": {
                string mode=Str("mode");
                return perms.AllowAnimalCare&&mode is "pet" or "feed" or "milk" or "shear" or "collect"?new(true):new(false,"permission_denied_or_invalid_mode");
            }
            case "coop.machine_tend": {
                string mode=Str("mode");
                if(mode=="collect"&&perms.AllowMachineCollect)return new(true);
                if(mode=="load"&&perms.AllowMachineLoad)return new(true);
                return new(false,"permission_denied:machine_"+mode);
            }
            case "coop.fish": {
                if(!perms.AllowFishing)return new(false,"permission_denied:fishing");
                return ResolveFishingCall(args,FishingLocations,eligibleLegendary??Array.Empty<CoopLegendaryFish>(),1,10)!=null
                    ?new(true):new(false,"invalid_fish_args");
            }
            case "coop.mine":case "coop.volcano":return perms.AllowMining?new(true):new(false,"permission_denied:mining");
            case "coop.festival": {
                string mode=Str("mode");
                return perms.AllowFestival&&mode is "traditional" or "night_market" or "trout" or "squid" or "desert" or "desert_willy"?new(true):new(false,"permission_denied_or_invalid_festival_mode");
            }
            case "coop.upgrade_gear":
                if(!perms.AllowSpending)return new(false,"permission_denied:spending");
                return args.ValueKind==JsonValueKind.Object&&!args.EnumerateObject().Any()?new(true):new(false,"invalid_upgrade_gear_args");
            case "coop.procure": {
                if(!perms.AllowSpending||perms.DailyGoldLimit<=0)return new(false,"permission_denied:spending");
                string shop=Str("shop"),item=Str("item");int count=Int("count",0),unit=Int("max_unit_price",0);
                if(!CoopSpendPolicy.AllowedShops.Contains(shop)||item.Length==0||count is <1 or >20||unit is <1 or >2000)return new(false,"invalid_procure_args");
                if((long)count*unit>perms.DailyGoldLimit)return new(false,"exceeds_daily_gold_limit");
                return new(true);
            }
            case "coop.eat":return perms.AllowAutoEat?new(true):new(false,"permission_denied:auto_eat");
            case "coop.wait":return new(true);
            case "coop.say":return Str("text").Length>0?new(true):new(false,"empty_speech");
            default:return new(false,"unknown_coop_tool:"+tool);
        }
    }
}

public sealed record PartnerAppearancePreset(
    string Key,
    string Name,
    bool IsMale,
    int Skin,
    int HairStyle,
    byte HairR, byte HairG, byte HairB,
    byte EyeR, byte EyeG, byte EyeB,
    string ShirtId,
    byte ShirtR, byte ShirtG, byte ShirtB,
    string PantsId,
    byte PantsR, byte PantsG, byte PantsB,
    int Accessory=-1,
    string HatId=""
);

public static class CoopAutoSummonPolicy {
    public const string EnvAutoJoin="GAME_SIDEKICK_AUTO_JOIN";
    public const string EnvAutoStart="GAME_SIDEKICK_AUTO_START";
    public const string EnvAutoSilent="GAME_SIDEKICK_AUTO_SILENT";
    public const string EnvPartnerName="GAME_SIDEKICK_PARTNER_NAME";
    public const string EnvPartnerIndex="GAME_SIDEKICK_PARTNER_INDEX";

    // Curated visually distinct default appearances (all clearly distinguishable from the default male host)
    private static readonly PartnerAppearancePreset[] DefaultAppearances={
        // #0 小麦: sunny golden-haired farm girl in warm amber top & denim skirt
        new("xiaomai","小麦",false,0,19,245,190,74,72,160,92,"1177",252,188,68,"3",68,136,214,-1),
        // #1 阿渔: ocean-blue-haired fishing girl in sky-blue top & deep navy pants
        new("ayu","阿渔",false,0,24,56,178,248,46,146,232,"1177",102,214,246,"0",38,66,128,-1),
        // #2 小石 / 阿星: energetic crimson-haired boy in fresh mint-green shirt & khaki pants
        new("xiaoshi","小石",true,1,4,224,68,84,204,124,44,"1176",88,204,126,"0",124,94,64,-1),
        // #3 小禾: gentle lavender-haired girl in sakura-pink top & plum skirt
        new("xiaohe","小禾",false,0,28,184,122,242,148,86,214,"1177",248,142,186,"3",112,78,168,-1),
        // #4 银发青衣少年
        new("silver","小银",true,0,12,226,234,245,74,174,178,"1176",66,176,168,"0",52,62,78,-1),
        // #5 薄荷绿发元气少女
        new("mint","薄荷",false,1,21,88,218,162,56,158,128,"1177",250,152,118,"3",62,116,102,-1),
    };

    private static readonly PartnerAppearancePreset[] NamedAppearances={
        // 小鲸 (DeepSeek 蓝鲸娘): sea-salt blue wavy long hair (#24) + navy-white Sailor Shirt + ocean Pleated Skirt + Blue Ribbon
        new("xiaojing","小鲸",false,0,24,72,186,248,38,126,224,"1019",255,255,255,"4",48,108,196,-1,"Blue Ribbon"),
        // 小白 (ChatGPT 白龙娘): snow-silver extra-long hime hair (#26) + amethyst eyes + Gold Trimmed Shirt + amethyst-lavender Skirt + Tiara
        new("xiaobai","小白",false,0,26,244,240,255,152,86,224,"1222",255,255,255,"3",146,106,208,-1,"Tiara"),
        // 小克 (Claude 大小姐): caramel-gold long wavy ojou-sama curls (#34) + amber eyes + crimson-tie Neat Bow Shirt + terracotta Pleated Skirt + Butterfly Bow
        new("xiaoke","小克",false,0,34,234,146,56,166,92,38,"1087",255,255,255,"4",178,76,54,-1,"Butterfly Bow"),
        // 柚柚: creamy tangerine hair + warm butter-yellow top + coral pleated skirt + daisy flower
        new("youyou","柚柚",false,0,19,255,178,92,92,178,108,"1177",255,232,140,"3",242,140,98,-1,"Daisy"),
        // 团子: strawberry-pink cute twin/princess hair + milk-pink top + berry pleated skirt + cat ears
        new("tuanzi","团子",false,0,28,255,148,188,178,88,182,"1177",255,222,236,"3",232,98,156,-1,"Cat Ears"),
    };

    public static string DefaultPartnerName(int index)=>DefaultAppearances[Math.Max(0,index)%DefaultAppearances.Length].Name;

    public static PartnerAppearancePreset DefaultPartnerAppearance(int index,string? partnerName=null) {
        string name=(partnerName??"").Trim();
        foreach(var named in NamedAppearances)
            if(named.Name==name||named.Key.Equals(name,StringComparison.OrdinalIgnoreCase))return named;
        if(index>=0)return DefaultAppearances[index%DefaultAppearances.Length];
        if(name=="阿星")name="小石";
        foreach(var preset in DefaultAppearances)
            if(preset.Name==name)return preset;
        int hash=0;
        foreach(char ch in name)hash=unchecked(hash*31+ch);
        return DefaultAppearances[Math.Abs(hash%DefaultAppearances.Length)];
    }

    public static string ShouldAutoSummonOnHostLoad(bool isHost,bool autoSummonEnabled,bool isAutoChild,
#if SIDEKICK_LAB
        bool enableLab,
#endif
        int cabinCount,int onlineRemotePeers,int activeChildProcesses) {
        if(!isHost)return "skip_not_host";
#if SIDEKICK_LAB
        if(enableLab)return "skip_lab";
#endif
        if(isAutoChild)return "skip_child_process";
        if(!autoSummonEnabled)return "skip_disabled";
        if(cabinCount<=0)return "need_cabin";
        if(onlineRemotePeers>0||activeChildProcesses>0)return "already_present";
        return "summon";
    }

    public static (bool Ok,string Code,string Message) CanSummonAnother(bool isHost,bool isAutoChild,int cabinCount,int onlineRemotePeers,int pendingSpawns) {
        if(!isHost)return (false,"host_required","只有在联机房主存档里才能召唤 AI 伙伴哦。");
        if(isAutoChild)return (false,"child_forbidden","AI 伙伴窗口不能再嵌套召唤新窗口。");
        if(cabinCount<=0)return (false,"need_cabin","农场还没有联机小屋：先找罗宾花 100 金建一间小屋吧！");
        int occupied=Math.Max(0,onlineRemotePeers)+Math.Max(0,pendingSpawns);
        if(occupied>=cabinCount)return (false,"cabins_full",$"当前 {cabinCount} 间小屋已满员；再去罗宾那建一间 100 金小屋就能再摇一位 AI 伙伴！");
        return (true,"ok","");
    }

    public static string ResolveSmapiLauncher(string gamePath,bool isWindows,Func<string,bool> fileExists) {
        if(string.IsNullOrWhiteSpace(gamePath))return "";
        string[] candidates=isWindows
            ?new[]{"StardewModdingAPI.exe"}
            :new[]{"StardewModdingAPI","StardewModdingAPI.bin.x86_64","StardewModdingAPI.sh"};
        foreach(string name in candidates) {
            string full=Path.Combine(gamePath,name);
            if(fileExists(full))return full;
        }
        return "";
    }
}
