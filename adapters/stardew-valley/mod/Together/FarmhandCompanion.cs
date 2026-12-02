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

// A remote farmhand runs in its own SMAPI process with its own PlayerExecutor.
// Online peers (host, other humans, other AI farmhands) are observation and
// avoidance sources, never input targets or destinations to follow.
internal sealed partial class FarmhandCompanion {
    private sealed record Job(string Kind,string Map,Point Tile=default,int Slot=-1,object? Target=null,string Destination="",Point[]? Batch=null,string Mode="",int Count=0,int Param=0,string Item="",bool WithHost=false,string Area="");
    private sealed record Session(ulong Farm,long Host,Farmer Guest,int Slot,bool Stowed);
    private sealed record Thought(Task<FarmhandPlanner.PlanReply> Reply,CoopDecisionBasis Basis);

    private static readonly HashSet<string> BaseOutdoorMaps=new(StringComparer.Ordinal){"Farm","BusStop","Forest","Backwoods","Town","Beach","Mountain"};
    private static readonly Point[] Sides={new(0,1),new(-1,0),new(1,0),new(0,-1)};
    private readonly Dictionary<(string Kind,string Map,Point Tile,string Destination,string Mode,string Area),DateTime> retryAfter=new();
    private readonly Dictionary<(string Map,Point Tile),DateTime> unreachableTiles=new();
    private readonly Dictionary<string,DateTime> alertCooldown=new(StringComparer.Ordinal);
    private readonly List<Task> drainingTasks=new();
    private readonly CoopTileClaimTable tileClaims=new();
    private readonly Dictionary<string,(int Day,int Buildings,Point[] Sources)> waterSourceCache=new(StringComparer.Ordinal);
    private readonly List<CoopChestRef> hostSharedChests=new();
    private readonly List<CoopZone> hostWorkZones=new();

    private PlayerExecutor executor=null!;
    private Session? session;
    private Job? job;
    private readonly NativeCutsceneAdvance cutsceneAdvance=new(waitSeconds:1.5,onlyWhenStalled:false);
    private bool marlonScene;
    private ReadyCheckDialog? sleepMenu;
    private ShopMenu? gearShopMenu;
    private CoopPermissions perms=new();
    private bool running,sleepSubmitted,curfewAnnounced,professionAlerted;
    private string goal,lastModelError="",blockedReason="",lastActionError="";
    internal string LastActionError=>lastActionError;
    private readonly IModHelper helper;
    private readonly IMonitor monitor;
    private readonly string modId,modVersion;
    private readonly Config config;
    private DateTime nextDecision,nextModel,exploreAfter,nextHeartbeat,nextOvernightClick;
    private int day=-1,waterBefore,exploreCursor;
    private int birthdayPartyDoneDay=-1;
    private string? birthdayHonoree,birthdayGiftName;
    private Point? birthdayChest;
    private bool birthdayServed;
    private DateTime birthdayEndsAt;
    private bool BirthdayActive=>birthdayHonoree!=null&&Game1.timeOfDay<CoopHostDirector.BirthdayDinnerEnd;
    private long outSeq;
    private CancellationTokenSource? modelCancellation;
    private Thought? thought;
    private DateTime waitUntil;
    private ModelRequestBudget? guestBudget;
    private bool budgetReached;
    private string profilePrefix="";
    private Point[] activeClaimTiles=Array.Empty<Point>();
    private string activeClaimMap="";

    // Daily verified work counters for grounded work_summary memory.
    private int dayWatered,dayHarvested,dayForaged,dayCleared,dayFished,dayDeposited,dayShipped,dayAnimals,dayMachines,dayLevels,dayGoldSpent,dayFestivals;
    private int dayBundles,dayOrderDonations;
    private int fishBefore,moneyBefore,peerClaimPacketsReceived;

    internal PlayerExecutor? ActiveExecutor=>OwnsGuest()&&executor.Busy?executor:null;
    internal bool OwnsInput()=>OwnsGuest()&&executor.Busy&&Game1.activeClickableMenu==null;
    internal bool IsActiveGuest=>GuestWorld()&&CoopRoleRouter.Resolve(Context.IsWorldReady,Context.IsMultiplayer,Context.IsSplitScreen,Context.IsMainPlayer,config.CoopMode,config.CoopFarmhand)==CoopSessionRole.CoopFarmhand;
    internal bool IsRunning=>running;
    internal string CurrentGoal=>goal;
    internal int DayWateredCount=>dayWatered;
    internal int DayForagedCount=>dayForaged;
    internal int DayFishedCount=>dayFished;
    internal int DayClearedCount=>dayCleared;
    internal int DayGoldSpentCount=>dayGoldSpent;
    internal int DayFestivalsCount=>dayFestivals;
    internal int DayBundlesCount=>dayBundles;
    internal int DayOrderDonationsCount=>dayOrderDonations;
    internal int PeerClaimPacketsReceived=>peerClaimPacketsReceived;
    internal string ActiveJobKind=>job?.Kind??"";
    internal string[] CapabilityList()=>CoopProtocol.CapabilitiesFor(perms);
    internal object[] CurrentAuthorizedToolSpecs() {
        if(!Context.IsWorldReady)return Array.Empty<object>();
        var (options,ctx)=ObserveJobs(Map());
        var (locations,eligible)=GuestFishingOptions(options.FirstOrDefault(j=>j.Kind=="fish"));
        return CoopToolCatalog.BuildTools(perms,ctx with{CanFish=locations.Length>0||eligible.Length>0},locations,eligible);
    }
    private readonly CoopEventRing? eventRing;
    internal (bool Ok,string Reason) TryLabProcure(string shop,string item,int count,int maxUnitPrice) {
        var args=JsonSerializer.SerializeToElement(new{shop,item,count,max_unit_price=maxUnitPrice});
        var check=CoopToolCatalog.ValidateCall("coop.procure",args,perms);
        if(!check.Ok)return (false,check.Error);
        int estCost=Math.Clamp(count,1,20)*Math.Clamp(maxUnitPrice,1,2000);
        var eval=CoopSpendPolicy.Evaluate(perms,dayGoldSpent,estCost,Game1.player.Money,Game1.player.useSeparateWallets);
        if(!eval.Ok)return (false,eval.Reason);
        if(!running||!OwnsGuest()||executor.Busy)return (false,"guest_not_ready_or_busy");
        if(ResolveModelCall(new FarmhandPlanner.ToolCall("coop.procure",args),new List<Job>(),Map()) is not {} procureJob)
            return (false,"resolve_failed");
        Dispatch(procureJob);
        return executor.Busy?(true,"dispatched"):(false,lastActionError.Length>0?lastActionError:"dispatch_failed");
    }
    internal bool StartFromUi(int deferDecisionMs=0) {
        if(!running) {
            if(!IsActiveGuest||!Context.IsPlayerFree||Game1.player.controller!=null||
                Game1.MasterPlayer is not {} host||Game1.GetPlayer(host.UniqueMultiplayerID,onlyOnline:true)==null) {
                monitor.Log("请在独立客户端加入房主，选好帮手并关闭菜单后再启动。",LogLevel.Info);
                return false;
            }
            if(session==null)Start(host);
            else {
                if(!OwnsGuest())return false;
                running=true;blockedReason="";ForgetThought();nextDecision=default;waitUntil=default;
                BeginConversation();SendHello();SendHeartbeat(force:true);
            }
        }
        if(deferDecisionMs>0) {
            var until=DateTime.UtcNow.AddMilliseconds(deferDecisionMs);
            nextDecision=until;waitUntil=until;
        }
        return true;
    }
    internal void PauseFromUi()=>Stop("已从设置面板暂停");
    internal void SaveConfig(params string[] fields) {
        var current=Newtonsoft.Json.Linq.JObject.FromObject(config);
        var latest=helper.Data.ReadJsonFile<Newtonsoft.Json.Linq.JObject>("config.json")??current;
        foreach(string field in fields)latest[field]=current[field];
        helper.Data.WriteJsonFile("config.json",latest);
    }
    internal void SetGoalFromUi(string text){SetGoal(text);config.CoopGoal=goal;SaveConfig(nameof(Config.CoopGoal));SendHeartbeat(force:true);}
    internal void SetPersonaFromUi(string name){config.CoopPersona=name;config.CoopPersonaRole="";config.CoopPersonaStyle="";config.CoopPersonaPrompt="";config.CoopPersonaBias="";persona=FarmhandPrompt.ResolveProfile(config.CoopPersona,config.CoopPersonaRole,config.CoopPersonaStyle,config.CoopPersonaPrompt);profilePrefix=FarmhandPrompt.ProfilePrefix(persona,config.CoopPersona,config.CoopPersonaPrompt);SaveConfig(nameof(Config.CoopPersona),nameof(Config.CoopPersonaRole),nameof(Config.CoopPersonaStyle),nameof(Config.CoopPersonaPrompt),nameof(Config.CoopPersonaBias));ForgetThought();SendHello();SendHeartbeat(force:true);}
    internal string PermissionSummary()=>perms.Summary();
    internal string ZoneSummary()=>hostWorkZones.Count==0?"全农场（不限分区）":string.Join("；",hostWorkZones.Select(z=>$"{z.Map}[{z.X},{z.Y} {z.Width}×{z.Height}]"));
    internal string UiSubtitle()=>$"状态：{(running?"运行中":"已暂停")} · 位置：{LocationLabel(Map())} · 体力：{(int)Game1.player.Stamina}/{(int)Game1.player.MaxStamina} · 空槽：{FreeSlots()} · {(Game1.player.useSeparateWallets?"独立钱包":"共享钱包")}";
    internal string TodayProgressSummary()=>$"浇水{dayWatered} · 收获{dayHarvested} · 采集{dayForaged} · 清障{dayCleared} · 钓鱼{dayFished} · 动物{dayAnimals} · 机器{dayMachines} · 存箱{dayDeposited}";

    internal FarmhandCompanion(IModHelper helper,IMonitor monitor,string modId,string modVersion,Config config,CoopEventRing? eventRing=null) {
        this.helper=helper;this.monitor=monitor;this.modId=modId;this.modVersion=modVersion;this.config=config;this.eventRing=eventRing;
        perms=BuildDefaultPermissions(config);
        goal=config.CoopGoal??"";
    }

    private static CoopPermissions BuildDefaultPermissions(Config cfg)=>new() {
        AllowHarvest=cfg.CoopHarvest,
        AllowAutoProfession=cfg.CoopProfessions?.Count>0
    };

    public void Install() {
        executor=new() {
            AllowRouteClearance=false,
            AllowTravelEdge=TravelAllowed,
            WorkTargetStillAllowed=WorkStillAllowed,
            SkipDisallowedWorkTarget=true,
            CanCommitSleep=CanCommitCoopSleep,
            ShopOpened=()=>{if(job?.Kind=="upgrade_gear")gearShopMenu=Game1.activeClickableMenu as ShopMenu;},
            ValidatePurchase=(offerPrice,inFlightSpent)=>{
                var eval=CoopSpendPolicy.Evaluate(perms,dayGoldSpent+inFlightSpent,offerPrice,Game1.player.Money,Game1.player.useSeparateWallets);
                if(!eval.Ok)throw new InvalidOperationException(eval.Reason);
                if(job is {Kind:"upgrade_gear",Target:GearToolPreparation {Upgrade.Kind:ToolKind.WateringCan}}&&
                    !CoopHostDirector.SafeWateringUpgrade(Game1.getFarm()))throw new InvalidOperationException("watering_can_upgrade_window_closed");
            },
            NativeFinished=Finished
        };
        helper.Events.GameLoop.UpdateTicking+=(_,_)=>{if(OwnsGuest())executor.ObserveNativeTransition();};
        helper.Events.GameLoop.UpdateTicked+=(_,_)=>Tick();
        helper.Events.GameLoop.ReturnedToTitle+=(_,_)=>Reset();
        helper.Events.Multiplayer.PeerDisconnected+=(_,e)=>{
            tileClaims.ReleasePlayer(e.Peer.PlayerID);
            if(session?.Host==e.Peer.PlayerID)Stop("房主已断开");
        };
        helper.Events.Multiplayer.ModMessageReceived+=(_,e)=>Receive(e);
        InstallConversationListener();
        helper.Events.Input.ButtonPressed+=(_,e)=>{
            if(!IsActiveGuest)return;
            if(HandleOverlayClick(e.Button))return;
            if(e.Button==SButton.F10&&session!=null){helper.Input.Suppress(e.Button);Stop("已按 F10 暂停");return;}
            if(OwnsGuest()&&executor.Busy&&Game1.activeClickableMenu==null&&(e.Button.IsActionButton()||e.Button.IsUseToolButton()||e.Button is SButton.W or SButton.A or SButton.S or SButton.D or SButton.Up or SButton.Down or SButton.Left or SButton.Right))
                helper.Input.Suppress(e.Button);
        };
        helper.Events.Display.RenderedHud+=(_,e)=>DrawCoopOverlay(e.SpriteBatch);
    }

    internal void HandleOpenKey() {
        if(!IsActiveGuest)return;
        if(Game1.activeClickableMenu is CoopGuestMenu){Game1.exitActiveMenu();return;}
        if(session==null){StartFromUi();return;}
        if(Game1.activeClickableMenu==null)Game1.activeClickableMenu=new CoopGuestMenu(this,config,OverlayFont);
    }

    internal void HandleCommand(string[] args) {
        switch(args.FirstOrDefault()?.ToLowerInvariant()) {
            case "start":StartFromUi();break;
            case "pause":Stop("已从本机暂停");break;
            case "goal":SetGoal(string.Join(" ",args.Skip(1)));break;
            case "perms":monitor.Log($"联机权限：{perms.Summary()}",LogLevel.Info);break;
            case "trace":
                config.CoopTrace=args.ElementAtOrDefault(1)?.Equals("on",StringComparison.OrdinalIgnoreCase)??!config.CoopTrace;
                monitor.Log($"联机模型日志：{(config.CoopTrace?"开启":"关闭")}",LogLevel.Info);break;
            default:monitor.Log(StatusLine(),LogLevel.Info);break;
        }
    }

    private string StatusLine()=>session==null
        ?"农场帮手待命，加入主机后按 F8 启动。"
        :$"农场帮手：{(running?"自主运行":"正在交还控制")}；当前：{ActivityLabel()}；位置：{Map()}；体力：{(int)Game1.player.Stamina}/{(int)Game1.player.MaxStamina}；空槽：{FreeSlots()}；目标：{goal}；权限：{perms.Summary()}；模型：{(budgetReached?"今日额度已达上限":string.IsNullOrEmpty(lastModelError)?"正常":lastModelError)}";

    private static bool GuestWorld()=>Context.IsWorldReady&&Context.IsMultiplayer&&!Context.IsSplitScreen&&!Context.IsMainPlayer&&Game1.player.IsLocalPlayer;
    private bool OwnsGuest()=>session is {} bound&&GuestWorld()&&ReferenceEquals(Game1.player,bound.Guest)&&Game1.uniqueIDForThisGame==bound.Farm;
    private Farmer? Host()=>OwnsGuest()&&session is {} bound?Game1.GetPlayer(bound.Host,onlyOnline:true):null;
    private bool AnyHumanSleeping()=>OwnsGuest()&&(Game1.getOnlineFarmers().Any(f=>!ReferenceEquals(f,Game1.player)&&f.timeWentToBed.Value>0)||Game1.netReady.GetNumberReady("sleep")>(sleepSubmitted?1:0));
    private bool CanCommitCoopSleep()=>running&&CoopOvernightPolicy.ShouldCommitSleep(AnyHumanSleeping(),Game1.timeOfDay);
    private static string Home()=>Utility.getHomeOfFarmer(Game1.player).NameOrUniqueName;
    private static string Map()=>Game1.currentLocation.NameOrUniqueName;
    private static int FreeSlots()=>Game1.player.Items.Count(i=>i==null);

    private static bool IsDesertMap(string? map)=>map is "Desert" or "DesertFestival";
    private static bool IsIslandMap(string? map)=>map is "IslandSouth" or "IslandWest" or "IslandNorth" or "IslandEast" or "IslandSouthEast";
    private static bool IsVolcanoMap(string? map)=>!string.IsNullOrEmpty(map)&&(VolcanoDungeon.IsGeneratedLevel(map)||map=="Caldera");
    private static string MineLeaveTarget()=>Game1.currentLocation is MineShaft {mineLevel:>120}?"SkullCave":"Mine";
    private static int MineEvacuateHp()=>Game1.currentLocation is MineShaft {mineLevel:>120} or VolcanoDungeon
        ?Math.Max(45,Game1.player.maxHealth*50/100):Math.Max(30,Game1.player.maxHealth*40/100);
    private static string DesertTargetMap()=>Utility.IsPassiveFestivalOpen("DesertFestival")?"DesertFestival":"Desert";

    private bool CheckDesertBus(out int fare,out string code,out string message) {
        if(!Game1.MasterPlayer.mailReceived.Contains("ccVault")) {
            fare=0;code="desert_locked";message="通往沙漠的巴士还没修好呢，等金库修好巴士就能一起去沙漠啦。";return false;
        }
        fare=(Game1.getLocationFromName("BusStop") as BusStop)?.TicketPrice??500;
        var eval=CoopSpendPolicy.Evaluate(perms,dayGoldSpent,fare,Game1.player.Money,Game1.player.useSeparateWallets);
        if(!eval.Ok) {
            code="desert_spend_blocked";
            message=eval.Reason switch {
                "permission_denied:spending"=>"坐巴士去沙漠需要 500 金，目前 F8 里的“预算采购”权限还没开哦。",
                "daily_gold_limit_zero" or "daily_gold_limit_exceeded"=>$"去沙漠的车票要 {fare} 金，今天剩下的采购预算不太够啦。",
                _=>$"去沙漠的车票要 {fare} 金，现在钱包余额还不够呢。"
            };
            return false;
        }
        if(Game1.timeOfDay>=Math.Min(config.CoopCurfewTime-100,1930)) {
            code="desert_too_late";message="今天时间有点晚了，明天早点再坐巴士去沙漠吧。";return false;
        }
        if(!Game1.netWorldState.Value.canDriveYourselfToday.Value) {
            // Remote farmhands do not receive BusStop NPC sync while unoccupied;
            // gate by Pam's native 10:10-17:00 shift remotely and verify her tile once at BusStop.
            bool driver=Map()=="BusStop"
                ?Game1.currentLocation.characters.Any(n=>n.Name=="Pam"&&n.TilePoint==new Point(21,10))
                :Game1.timeOfDay is >=1010 and <1700;
            if(!driver) {
                code="desert_driver_away";message="潘姆现在还没在巴士站值班（一般是 10:10 到 17:00），等她到了就能坐车去沙漠啦。";return false;
            }
        }
        code="";message="";return true;
    }

    private bool CheckIslandBoat(out int fare,out string code,out string message) {
        if(!Game1.MasterPlayer.mailReceived.Contains("willyBoatFixed")) {
            fare=0;code="island_locked";message="威利的船还没修好呢，等船修好就能一起坐船去姜岛啦。";return false;
        }
        if(!Game1.player.mailReceived.Contains("willyBackRoomInvitation")) {
            fare=0;code="island_invite_needed";message="我还没拆威利的后屋邀请信，鱼店后门现在锁着呢，帮我收下小屋信箱就能坐船去姜岛啦。";return false;
        }
        fare=(Game1.getLocationFromName("BoatTunnel") as BoatTunnel)?.TicketPrice??1000;
        var eval=CoopSpendPolicy.Evaluate(perms,dayGoldSpent,fare,Game1.player.Money,Game1.player.useSeparateWallets);
        if(!eval.Ok) {
            code="island_spend_blocked";
            message=eval.Reason switch {
                "permission_denied:spending"=>$"坐船去姜岛需要 {fare} 金，目前 F8 里的“预算采购”权限还没开哦。",
                "daily_gold_limit_zero" or "daily_gold_limit_exceeded"=>$"去姜岛的船票要 {fare} 金，今天剩下的采购预算不太够啦。",
                _=>$"去姜岛的船票要 {fare} 金，现在钱包余额还不够呢。"
            };
            return false;
        }
        if(Game1.timeOfDay>=Math.Min(config.CoopCurfewTime-100,1930)) {
            code="island_too_late";message="今天时间有点晚了，明天早点再坐船去姜岛吧。";return false;
        }
        if(Map() is not ("FishShop" or "BoatTunnel")&&Game1.timeOfDay is <800 or >=1700) {
            code="island_boat_closed";message="威利的鱼店目前没开门（08:00 到 17:00 可以买船票去姜岛），营业时间再一起出海吧。";return false;
        }
        code="";message="";return true;
    }

    private bool LocationAllowed(string name) {
        if(string.IsNullOrEmpty(name))return false;
        if(name=="FarmHouse")return BirthdayActive||Map()=="FarmHouse";
        if(name==Home()||BaseOutdoorMaps.Contains(name)||name=="FarmCave"&&perms.AllowForage)return true;
        if(name=="Sewer"&&(Map()=="Sewer"||perms.AllowFishing&&FishingRules.SewerUnlocked()))return true;
        if(name=="Desert"&&Game1.MasterPlayer.mailReceived.Contains("ccVault"))return true;
        if(name=="DesertFestival"&&perms.AllowFestival&&Utility.IsPassiveFestivalOpen("DesertFestival"))return true;
        if(name=="SkullCave"&&(perms.AllowMining&&(Game1.MasterPlayer.mailReceived.Contains("ccVault")||Game1.currentLocation is MineShaft {mineLevel:>120})||Map()=="SkullCave"))return true;
        if((IsIslandMap(name)||name is "FishShop" or "BoatTunnel")&&Game1.MasterPlayer.mailReceived.Contains("willyBoatFixed"))return true;
        if(name=="Greenhouse"&&perms.AllowGreenhouse)return true;
        if(name=="Mine"&&(perms.AllowMining||Map()=="Mine"))return true;
        if(MineShaft.IsGeneratedLevel(name)&&perms.AllowMining)return true;
        if(perms.AllowFestival&&(name is "BeachNightMarket" or "MermaidHouse"||name==TodayFestivalLocation()))return true;
        if(perms.AllowSpending&&CoopSpendPolicy.AllowedShops.Contains(name))return true;
        if(perms.AllowAnimalCare&&IsFarmAnimalBuilding(name))return true;
        if(perms.AllowStorage&&(name=="CommunityCenter"&&!Game1.MasterPlayer.mailReceived.Contains("JojaMember")&&Game1.MasterPlayer.mailReceived.Contains("ccDoorUnlock")&&Game1.MasterPlayer.mailReceived.Contains("canReadJunimoText")
            ||ActiveOrderDropboxMap(name)||IsHostSharedChestIndoor(name)))return true;
        // A completed donation or a permission change can close access while we're inside.
        if(name==Map()&&(name=="CommunityCenter"||ActiveOrderDropboxMap(name,leaving:true)))return true;
        if(IsVolcanoMap(name)&&(perms.AllowMining&&Game1.MasterPlayer.mailReceived.Contains("willyBoatFixed")||IsVolcanoMap(Map())))return true;
        return false;
    }

    private static string? TodayFestivalLocation()=>OpenFestivalLocation(CoopHostDirector.TodaySupportedFestival());
    private static string? OpenFestivalLocation((string Id,string Name,string Location,int Opens,int Closes)? festival)=>festival is {} fest&&
        Game1.timeOfDay>=fest.Opens&&Game1.timeOfDay<fest.Closes?fest.Location:null;

    private static bool IsFarmAnimalBuilding(string name)=>Game1.getFarm().buildings.Any(b=>b.GetIndoors()?.NameOrUniqueName==name&&(b.buildingType.Value.Contains("Coop",StringComparison.OrdinalIgnoreCase)||b.buildingType.Value.Contains("Barn",StringComparison.OrdinalIgnoreCase)));
    private bool IsHostSharedChestIndoor(string name)=>hostSharedChests.Any(c=>c.Location==name)||Game1.getFarm().buildings.Any(b=>b.GetIndoors() is {} inside&&inside.NameOrUniqueName==name&&inside.objects.Values.OfType<Chest>().Any(IsSharedChest));

    private static bool TownVenue(string? map)=>map is "Saloon" or "ArchaeologyHouse";
    private bool VisitingWithHost(string? map)=>TownVenue(map)&&WantsCompany&&!companyFishFrom.HasValue&&Host()?.currentLocation?.NameOrUniqueName==map;
    private (string Map,int Day,int Time)? closedVenue;
    private bool WaitForVenueDoor(string map) {
        // These two buildings have one public entrance from Town. With it closed the
        // general route search otherwise exhausts its budget trying other approaches.
        var now=(map,day,Game1.timeOfDay);
        if(closedVenue==now&&waitingOutside==map)return true;
        var town=Game1.getLocationFromName("Town");
        var door=PlayerExecutor.Exits(town).FirstOrDefault(e=>e.TargetName==map);
        var reason=door==null?null:PlayerExecutor.DoorAccess?.Invoke(town,door);
        if(reason==null){closedVenue=null;return false;}
        closedVenue=now;
        if(waitingOutside!=map) {
            string opening=reason.StartsWith("door_closed:")&&int.TryParse(reason[12..].Split('-')[0],out int opens)&&Game1.timeOfDay<opens
                ?$"门要到 {opens/100}:{opens%100:00} 才开。":"这会儿进不去。";
            RespondToHost($"我还没进{LocationLabel(map)}，{opening}你先逛，能进了我再来。");waitingOutside=map;
        }
        return true;
    }
    private bool TravelAllowed(GameLocation from,Warp edge,string destination)=>
        (LocationAllowed(from.NameOrUniqueName)||TownVenue(from.NameOrUniqueName)&&edge.TargetName=="Town")
        &&(LocationAllowed(edge.TargetName)||from.NameOrUniqueName=="Town"&&edge.TargetName==destination&&VisitingWithHost(destination));

    private void Start(Farmer host) {
        var guest=Game1.player;
        session=new(Game1.uniqueIDForThisGame,host.UniqueMultiplayerID,guest,guest.CurrentToolIndex,guest.netItemStowed.Value);
        running=true;sleepSubmitted=false;curfewAnnounced=false;professionAlerted=false;blockedReason="";lastModelError="";
        bool newDay=day!=Game1.Date.TotalDays;
        day=Game1.Date.TotalDays;retryAfter.Clear();alertCooldown.Clear();waterSourceCache.Clear();tileClaims.ReleasePlayer(guest.UniqueMultiplayerID);
        if(newDay){unreachableTiles.Clear();recentSelf.Clear();ResetDayCounters();ResetBirthday();}
        dayGoldSpent=Math.Max(dayGoldSpent,CoopDailySpendLedger.LoadForDay(SpendLedgerPath(),day));
        nextDecision=default;exploreAfter=default;waitUntil=default;nextHeartbeat=default;
        BeginConversation();
        RotateBudget();
        SendHello();
        SendHeartbeat(force:true);
        Announce("联机农场帮手开始自主行动（协议 v2），F10 暂停。");
    }

    private string? SpendLedgerPath()=>session is {} binding
        ?Path.Combine(helper.DirectoryPath,"data","farmhand",$"spend-{binding.Farm}-{binding.Host}-{binding.Guest.UniqueMultiplayerID}.json")
        :null;

    private void Stop(string reason) {
        if(!running)return;
        running=false;sleepSubmitted=false;ReleaseActiveClaims();ForgetThought();CancelStorageTransfer();
        SendHeartbeat(force:true);
        EndConversation(notify:true);
        Announce(reason);
    }

    private void Reset() {
        running=false;sleepSubmitted=false;curfewAnnounced=false;professionAlerted=false;
        marlonScene=morningToolsChecked=false;
        ReleaseActiveClaims();ForgetThought();CancelStorageTransfer();
        EndConversation(notify:false);
        recentSelf.Clear();
        greeted=null;
        executor.ClearWorld();session=null;sleepMenu=null;gearShopMenu=null;job=null;
        blockedReason="";lastModelError="";lastActionError="";
        perms=BuildDefaultPermissions(config);
        hostSharedChests.Clear();hostWorkZones.Clear();
        goal=config.CoopGoal??"";
        day=-1;ResetDayCounters();
        ResetBirthday();
        retryAfter.Clear();unreachableTiles.Clear();alertCooldown.Clear();
        tileClaims.Prune(long.MaxValue);waterSourceCache.Clear();
    }

    private void TryRelease() {
        CancelWork();CancelSleepMenu();CancelStorageTransfer();
        if(sleepMenu!=null||Game1.player.UsingTool||executor.Busy)return;
        if(session is {} bound) {
            if(bound.Slot>=0&&bound.Slot<bound.Guest.Items.Count)PlayerSelection.Set(bound.Guest,bound.Slot);
            bound.Guest.netItemStowed.Value=bound.Stowed;bound.Guest.UpdateItemStow();
        }
        executor.ClearStopped();session=null;job=null;
    }

    private void CancelWork() {
        if(executor.Busy&&job?.Kind=="fish"&&executor.OwnsFishing) {
            if(Game1.activeClickableMenu is ItemGrabMenu {context:FishingRod})executor.Tick();
            else executor.Cancel();
            return;
        }
        if(!executor.Busy||Game1.player.UsingTool)return;
        if(executor.Current?.phase=="work_impact")executor.Tick();
        if(executor.Busy)executor.Cancel();
    }

    private void CancelSleepMenu() {
        if(sleepMenu==null)return;
        if(!ReferenceEquals(Game1.activeClickableMenu,sleepMenu)){sleepMenu=null;return;}
        if(!sleepMenu.isCancelable())return;
        sleepMenu.cancel();
        if(!ReferenceEquals(Game1.activeClickableMenu,sleepMenu)){sleepMenu=null;sleepSubmitted=false;}
    }

    private void Announce(string text) {
        monitor.Log(text,LogLevel.Info);
        if(GuestWorld())Game1.addHUDMessage(new HUDMessage(text));
    }

    private void ResetDayCounters()=>dayWatered=dayHarvested=dayForaged=dayCleared=dayFished=dayDeposited=dayShipped=dayAnimals=dayMachines=dayLevels=dayGoldSpent=dayFestivals=dayBundles=dayOrderDonations=0;

    private void FlushDaySummary(int endedDay) {
        if(journal==null||endedDay<0)return;
        var parts=new List<string>();
        if(dayWatered>0)parts.Add(dayWatered>=12?"把地里的菜好好浇了一大片":"给地里的作物浇了水");
        if(dayHarvested>0)parts.Add(dayHarvested>=6?"收了不少熟透的菜":"顺手收了些熟菜");
        if(dayForaged>0)parts.Add("在外面摘了些山货");
        if(dayCleared>0)parts.Add("顺手清理了些杂草木石");
        if(dayFished>0)parts.Add(dayFished>=3?"去水边钓上来好几条鱼":"去水边钓了会儿鱼");
        if(dayAnimals>0)parts.Add("照看了农场的小动物");
        if(dayMachines>0)parts.Add("收拾了农场里的机器");
        if(dayDeposited>0)parts.Add("把收获放进了共享箱");
        if(dayBundles>0)parts.Add("给社区中心的收集包交了材料");
        if(dayOrderDonations>0)parts.Add("往特别订单的投递箱放了材料");
        if(dayShipped>0)parts.Add("往出货箱放了些农产品");
        if(dayFestivals>0)parts.Add("参加了镇上的节日");
        if(dayLevels>0)parts.Add("还涨了点新本事");
        if(parts.Count>0) {
            string summary=string.Join("，",parts)+"。";
            journal.Note(endedDay,"work_summary",summary);
            EmitBridgeEvent("milestone",summary,new Dictionary<string,object?>{["day"]=endedDay,["watered"]=dayWatered,["harvested"]=dayHarvested,["fished"]=dayFished,["cleared"]=dayCleared,["gold_spent"]=dayGoldSpent},evDay:endedDay);
        }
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
            try{env=e.ReadAs<CoopEnvelope>();}catch{return;}
            if(env==null||env.Version!=CoopProtocol.Version)return;
            if(env.Type=="claim"&&OwnsGuest()&&CoopProtocol.TryUnpack<CoopClaim>(env,"claim",out var claim)&&claim!=null) {
                var pts=claim.Tiles.Where(t=>t.Length==2).Select(t=>(t[0],t[1]));
                if(claim.Action=="acquire") {
                    if(claim.PlayerId!=Game1.player.UniqueMultiplayerID)peerClaimPacketsReceived++;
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
        try{legacy=e.ReadAs<FarmhandHost.Order>();}catch{return;}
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

    private void SetGoal(string? text) {
        if(string.IsNullOrWhiteSpace(text)||text.Length>500)return;
        goal=text.Trim();ForgetThought();nextDecision=default;Announce("农场帮手目标已更新："+goal);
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

    private void Tick() {

        if(session==null)return;
        if(!OwnsGuest()){Reset();return;}
        PruneDrainingTasks();
        tileClaims.Prune(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var host=Host();
        if(host==null)Stop("房主不在线，停止自主行动");
        if(!running){TryRelease();return;}
        // A farmhand can remain world-ready while the old location is detached.
        // UpdateTicking releases our path controller; resume the job on the new map.
        if(Game1.currentLocation==null||Game1.player.teamRoot?.Value==null
            ||job?.Kind is "travel" or "travel_home" or "explore" or "transport"&&(Game1.locationRequest!=null||Game1.fadeToBlack))return;
        if(day!=Game1.Date.TotalDays) {
            CancelStorageTransfer();
            FlushDaySummary(day);
            day=Game1.Date.TotalDays;ResetDayCounters();
            ResetBirthday();
            if(companyFishFrom.HasValue){companyFishFrom=null;walkingTogether=false;}
            bringRodRequested=morningToolsChecked=false;playScene="";playChoice="";
            LoadPromises();
            if(config.CoopUseModel)nextSpeech=DateTime.UtcNow.AddSeconds(12);
            sleepSubmitted=false;curfewAnnounced=false;professionAlerted=false;blockedReason="";
            lastPlan="";recentSelf.Clear();retryAfter.Clear();unreachableTiles.Clear();alertCooldown.Clear();waterSourceCache.Clear();
            nextDecision=nextModel=default;exploreAfter=default;waitUntil=default;ForgetThought();CancelChat();RotateBudget();
            SendHeartbeat(force:true);
        }
        SendHeartbeat();
        TickConversation();
        // Overnight / end-of-day menus MUST be handled BEFORE blocking on activeClickableMenu!=null!
        if(TickOvernightMenus())return;
        // Let the native ride finish before applying cutscene, curfew, or return-home rules.
        if(executor.Current?.phase=="transit_departed"&&(job?.Kind=="transport"||executor.OwnsReturnJourneyMenu)) {
            executor.Tick();return;
        }
        if(Game1.CurrentEvent is {isFestival:false} cutscene) {
            if(cutscene.id=="100162")marlonScene=true;
            if(executor.Busy)CancelWork();
            if(cutscene.skippable&&cutsceneAdvance.Tick(DateTime.UtcNow)) {
                if(cutscene.id!="100162")
                    monitor.Log(cutscene.id=="739330"?"已通过威利的原生海滩剧情领取竹鱼竿。":"联机帮手已自动跳过非节日过场剧情，避免后台窗口卡住。",LogLevel.Info);
                return;
            }
            if(Game1.activeClickableMenu is DialogueBox dialogue) {
                if(dialogue.isQuestion)SendAlert("cutscene_question","我这边触发了一段需要做选择的过场剧情，麻烦切过来看一眼呀。");
                else if(DateTime.UtcNow>=nextOvernightClick) {
                    nextOvernightClick=DateTime.UtcNow.AddMilliseconds(400);
                    dialogue.finishTyping();
                    dialogue.receiveLeftClick(dialogue.xPositionOnScreen+16,dialogue.yPositionOnScreen+16);
                }
            }
            return;
        }
        if(marlonScene) {
            marlonScene=false;
            if(Game1.player.Items.Any(i=>i?.QualifiedItemId=="(W)0"))monitor.Log("已通过马龙的原生矿洞剧情领取生锈剑。",LogLevel.Info);
        }
        bool humanSleeping=AnyHumanSleeping();
        var festival=CoopHostDirector.TodaySupportedFestival();
        string? festLoc=OpenFestivalLocation(festival);
        bool festivalPending=perms.AllowFestival&&festival is {} fest&&Game1.timeOfDay<fest.Closes;
        bool returning=Game1.timeOfDay>=2430||!festivalPending&&CoopOvernightPolicy.ShouldStartReturning(Game1.timeOfDay,humanSleeping,config.CoopCurfewTime);
        var map=Map();
        string? festivalDestination=null;
        if(festLoc!=null&&!returning&&Game1.CurrentEvent==null&&
            (Game1.netReady.GetNumberReady("festivalStart")>0||Game1.netReady.GetNumberReady("festival")>0||map!=festLoc&&host?.currentLocation?.NameOrUniqueName==festLoc))
            festivalDestination=CoopHostDirector.FestivalEntryDestination(map,festLoc);
        bool enterFestival=festivalDestination!=null&&perms.AllowFestival;
        if(festivalDestination!=null&&!perms.AllowFestival)
            SendAlert("festival_perm_needed","你在节日会场等我啦！目前 F8 里的“节日协同”权限是关闭的，打开后我就能马上进场陪你过节。");
        bool shouldCommitSleep=CoopOvernightPolicy.ShouldCommitSleep(humanSleeping,Game1.timeOfDay);
        if(sleepMenu!=null) {
            if(!ReferenceEquals(Game1.activeClickableMenu,sleepMenu)){sleepMenu=null;if(!Game1.player.isInBed.Value)sleepSubmitted=false;}
            else if(!shouldCommitSleep)CancelSleepMenu();
        }
        bool evacuate=MustLeaveMine();
        bool evacuateVolcano=MustLeaveVolcano()||Game1.currentLocation is VolcanoDungeon&&returning;
        if(birthdayHonoree!=null&&(returning||enterFestival||!BirthdayActive||
            map!="FarmHouse"&&Game1.timeOfDay>=CoopHostDirector.BirthdayArrivalCutoff)) EndBirthday();
        bool birthday=BirthdayActive;
        if(storageTransferring&&(storageKind is "birthday_gift" or "birthday_dish" ? !birthday : birthday)) {
            CancelStorageTransfer();CancelWork();
        }
        if(storageTransferring&&!evacuate&&!evacuateVolcano&&!enterFestival){TickStorageTransfer();return;}
        if(storageTransferring){CancelStorageTransfer();CancelWork();}
        if(executor.Busy) {
            if(job?.Kind=="birthday_eat") {executor.Tick();return;}
            if(birthday!=(job?.Mode=="birthday")&&job?.Kind is not ("mine_leave" or "volcano_leave")) {
                CancelWork();return;
            }
            if(job is {Kind:"travel",Mode:"festival_entry"}&&Game1.activeClickableMenu is ReadyCheckDialog){CancelWork();return;}
            if(evacuate&&job?.Kind!="mine_leave"){CancelWork();return;}
            if(evacuateVolcano&&job?.Kind!="volcano_leave"){CancelWork();return;}
            if(enterFestival&&job?.Kind is not ("mine_leave" or "volcano_leave" or "festival" or "festival_visit")&&job?.Destination!=festivalDestination){CancelWork();return;}
            if(job is {WithHost:true} shared&&(!PlayTogether||walkingTogether||host?.currentLocation?.NameOrUniqueName!=shared.Map||
                shared.Kind is not ("fish" or "refill" or "refill_walk" or "withdraw_can")&&Vector2.DistanceSquared(host.Tile,Game1.player.Tile)>400)){CancelWork();return;}
            if(job is {Mode:"company"} company&&(!WantsCompany||host?.currentLocation?.NameOrUniqueName!=(company.Kind=="travel"?company.Destination:company.Map)
                ||company.Kind=="fish"&&(!company.WithHost&&!EveningFishActive||!perms.AllowFishing||Vector2.DistanceSquared(host!.Tile,company.Tile.ToVector2())>36))) {
                CancelWork();return;
            }
            bool inFestival=job?.Kind is "festival" or "festival_visit";
            bool inTraditionalFestival=job?.Kind=="festival";
            bool inShop=job?.Kind is "procure" or "upgrade_gear";
            bool abortForTime=job!=null&&!inTraditionalFestival&&!(festivalPending&&!returning&&job.Mode=="festival_entry")&&
                CoopOvernightPolicy.ShouldAbortActivity(job.Kind,Game1.timeOfDay,humanSleeping,config.CoopCurfewTime);
            bool doorNotice=Game1.activeClickableMenu is DialogueBox {isQuestion:false}&&
                (executor.Current?.phase=="route_access_notice"||job is {Kind:"fish",Destination:"Sewer"}&&executor.Current?.skill=="player.interact");
            bool abortForMenu=Game1.activeClickableMenu!=null&&!doorNotice&&!executor.OwnsFishing&&!executor.OwnsReturnJourneyMenu&&!inFestival&&!inShop&&
                !(job?.Kind=="read_mail"&&Game1.activeClickableMenu is LetterViewerMenu)&&job?.Kind is not ("ship" or "deposit" or "bundle_donate" or "order_donate" or "mine" or "mine_leave" or "transport");
            if((Game1.eventUp&&!inFestival)||Game1.currentMinigame!=null||abortForMenu||
                (returning&&!inTraditionalFestival&&job?.Kind is not ("sleep" or "travel_home" or "mine_leave" or "volcano_leave")&&job?.Destination!=Home())||
                (job?.Kind=="sleep"&&!shouldCommitSleep)||abortForTime||
                (job?.Kind is "mine" or "mine_nodes" or "volcano"&&Game1.player.health<=MineEvacuateHp()))
                CancelWork();
            else executor.Tick();
            return;
        }
        // Multiplayer traditional festival handoff once inside the native festival event.
        if(perms.AllowFestival&&!Game1.fadeToBlack&&Game1.locationRequest==null&&Game1.CurrentEvent is {isFestival:true} activeFest&&FestivalRules.Supported(activeFest.id)&&activeFest.playerControlSequence&&Game1.player.CanMove) {
            if(Game1.activeClickableMenu is ReadyCheckDialog)return; // Wait for all online players to ready up.
            if(Available(new("festival",Map())))Dispatch(new("festival",Map()));
            return;
        }
        if(perms.AllowFestival&&Game1.activeClickableMenu is ReadyCheckDialog&&!sleepSubmitted)return;
        // On a new morning the player spawns on the bed tile with isInBed==true
        // and timeWentToBed==0. Only block decisions when sleep is actually submitted.
        if(!Context.IsPlayerFree||!Game1.player.CanMove||Game1.player.UsingTool||Game1.player.controller!=null||Game1.locationRequest!=null||Game1.fadeToBlack||Game1.activeClickableMenu!=null||sleepSubmitted||Game1.player.timeWentToBed.Value>0||DateTime.UtcNow<nextDecision)return;
        if(birthday&&host!=null) {nextDecision=DateTime.UtcNow.AddMilliseconds(350);TickBirthday(host,map);return;}
        if(map=="FarmHouse"&&birthdayPartyDoneDay==day&&!returning&&!enterFestival) {
            nextDecision=DateTime.UtcNow.AddMilliseconds(600);
            Dispatch(new("travel",map,Destination:"Farm",Mode:"birthday_exit"));return;
        }
        bool willyPole=perms.AllowFishing&&!HasFishingRod()&&!Game1.player.eventsSeen.Contains("739330")&&
            Game1.Date.TotalDays>=1&&Game1.timeOfDay is >=900 and <1700&&FreeSlots()>0;
        bool willyMail=willyPole&&Game1.mailbox.Contains("spring_2_1");
        var willyJob=willyMail?new Job("read_mail",map,Mode:"willy_pole"):
            willyPole&&WillyPoleEventAvailable()?new Job("travel",map,Destination:map=="Beach"?"Town":"Beach",Mode:"willy_pole"):null;
        var marlonJob=perms.AllowMining&&!HasWeapon()&&FreeSlots()>0&&Game1.MasterPlayer.mailReceived.Contains("landslideDone")&&
            Game1.timeOfDay<CoopOvernightPolicy.MiningStopTime-60&&!returning&&MarlonSwordEventAvailable()
            ?new Job("travel",map,Destination:map=="Mine"?"Mountain":"Mine",Mode:"marlon_sword"):null;
        if(willyJob!=null&&!Available(willyJob))willyJob=null;
        if(marlonJob!=null&&!Available(marlonJob))marlonJob=null;
        var unlockJob=FarmhandPrompt.EffectiveBiasKey(config.CoopPersona,config.CoopPersonaBias)=="mine"
            ?marlonJob??willyJob:willyJob??marlonJob;
        if(!evacuate&&!evacuateVolcano&&!enterFestival&&unlockJob==null&&DateTime.UtcNow<waitUntil)return;
        nextDecision=DateTime.UtcNow.AddMilliseconds(600);
        var fishingArrival=job is {Kind:"fish"}?job:null;
        if(fishingArrival!=null)job=null;
        if(evacuate){ForgetThought();waitUntil=default;Dispatch(new("mine_leave",map,Destination:MineLeaveTarget()));return;}
        if(evacuateVolcano){ForgetThought();waitUntil=default;Dispatch(new("volcano_leave",map,Destination:"IslandNorth"));return;}
        if(!LocationAllowed(map)&&!TownVenue(map)) {
            if(returning)Dispatch(new("travel_home",map,Destination:Home()));
            return;
        }
        if(returning) {
            pendingToolTrip=null;
            ForgetThought();
            executor.AllowRouteClearance=true;
            if(shouldCommitSleep&&!sleepSubmitted) {
                var sleep=new Job("sleep",map);
                if(!Available(sleep))return;
                if(!humanSleeping&&!curfewAnnounced&&(!config.CoopUseModel||Game1.timeOfDay>=2500)) {
                    curfewAnnounced=true;SayToHost("快凌晨两点啦，我先回小屋躺下等你一起休息。");
                }
                Dispatch(sleep);
                return;
            }
            if(map!=Home()){var home=new Job("travel_home",map,Destination:Home());if(Available(home))Dispatch(home);return;}
            return;
        }
        executor.AllowRouteClearance=perms.AllowLightClearance;
        if(enterFestival) {
            pendingToolTrip=null;
            var entry=new Job("travel",map,Destination:festivalDestination!,Mode:"festival_entry");
            if(Available(entry))Dispatch(entry);
            return;
        }
        if(fishingArrival is {} trip&&(trip.Destination==map||trip.Destination=="Sewer")&&CanFishNow(map)){Dispatch(trip);return;}
        if(ResumeToolJob()||RetrieveMorningTools())return;
        if(unlockJob!=null){ForgetThought();waitUntil=default;Dispatch(unlockJob);return;}
        if(!IsVolcanoMap(map)&&bringRodRequested){BringSharedRod();return;}
        if(!IsVolcanoMap(map)&&(walkingTogether||EveningFishActive)&&host!=null){WalkWithHost(host,map);return;}
        bool play=!IsVolcanoMap(map)&&!walkingTogether&&PlayTogether&&host!=null&&AdvicePriority().Length==0;
        if(!play&&TownVenue(map)&&!LocationAllowed(map)){Dispatch(new("travel",map,Destination:"Town"));return;}
        if(play&&TryPlayAlong(host!,map))return;
        var (options,toolCtx)=ObserveJobs(map);
        var (fishingLocations,eligibleLegendary)=GuestFishingOptions(config.CoopUseModel?options.FirstOrDefault(j=>j.Kind=="fish"):null);
        var available=options.Where(j=>j.Kind=="fish"&&config.CoopUseModel
            ?fishingLocations.Length>0||eligibleLegendary.Length>0:Available(j)).ToList();
        if(available.Count==0) {
            ForgetThought();
            if(!RoomForProduce()&&!perms.AllowStorage&&!perms.AllowShipping)SendAlert("bag_full","背包快满了，目前没开启共享箱或出货权限，麻烦帮我腾点空位或开下共享箱权限。");
            else if(Game1.player.Stamina<=20&&FindFoodSlot()==null)SendAlert("low_stamina","体力快见底了，背包里没有可吃的普通食物，我先歇着等你指示。");
            return;
        }
        blockedReason="";
        if(Choose(available,toolCtx,host!,map,fishingLocations:fishingLocations,eligibleLegendary:eligibleLegendary) is {} selected)Dispatch(selected);
    }

    private string? CompanyFishingBlock()=>!perms.AllowFishing?"还没开钓鱼权限。你在 F8 里打开后再叫我吧。"
        :!HasFishingRod()?"我背包里还没有鱼竿，可以把备用竿放进标记的共享箱，再跟我说“去共享箱拿鱼竿一起钓”。"
        :Game1.timeOfDay>=Math.Min(config.CoopCurfewTime,CoopOvernightPolicy.FishingStopTime)?"今天已经到收竿时间了，咱们下次早点去。"
        :!RoomForProduce()?"我的背包快满了，先腾出空位再一起去吧。"
        :Game1.player.Stamina<=30?"我今天体力不够下竿了，陪你走走倒是可以。":null;

    private void ResetBirthday() {
        birthdayPartyDoneDay=-1;birthdayHonoree=birthdayGiftName=null;birthdayChest=null;
        birthdayServed=false;birthdayEndsAt=default;
    }

    private void EndBirthday() {birthdayPartyDoneDay=Game1.Date.TotalDays;birthdayHonoree=null;}

    private static int BirthdayDishSlot()=>Enumerable.Range(0,Game1.player.Items.Count)
        .FirstOrDefault(i=>CoopHostDirector.IsBirthdayDish(Game1.player.Items[i]),-1);

    private void TickBirthday(Farmer host,string map) {
        if(birthdayEndsAt!=default) {
            if(DateTime.UtcNow>=birthdayEndsAt)EndBirthday();
            return;
        }
        if(Game1.currentLocation is MineShaft) {Dispatch(new("mine_leave",map,Destination:MineLeaveTarget(),Mode:"birthday"));return;}
        if(Game1.currentLocation is VolcanoDungeon) {Dispatch(new("volcano_leave",map,Destination:"IslandNorth",Mode:"birthday"));return;}
        if(map is not ("Farm" or "FarmHouse")) {Dispatch(new("travel",map,Destination:"Farm",Mode:"birthday"));return;}
        var farmer=Game1.player;
        int slot=BirthdayDishSlot();
        bool wantsGift=farmer.Name!=birthdayHonoree&&birthdayGiftName==null;
        if(map=="Farm"&&birthdayChest is {} chest&&BeginBirthdayStorage(chest,wantsGift,slot<0))return;
        if(host.currentLocation is not {NameOrUniqueName:"FarmHouse"} hostRoom||!CoopHostDirector.BirthdayInteriorTile(hostRoom,host.TilePoint))return;
        if(map=="Farm") {Dispatch(new("travel",map,Destination:"FarmHouse",Mode:"birthday"));return;}
        if(!CoopHostDirector.AtBirthdayTable(farmer,host)) {
            var room=Game1.currentLocation;
            var anchor=host.TilePoint;
            bool left=CoopHostDirector.BirthdaySisters(Game1.getFarm()).FirstOrDefault()==farmer.UniqueMultiplayerID;
            var seating=from dx in Enumerable.Range(-3,7) from dy in Enumerable.Range(-3,7)
                        where Math.Abs(dx)+Math.Abs(dy) is >=1 and <=3
                        let p=new Point(anchor.X+dx,anchor.Y+dy)
                        let move=new Job("birthday_seat",map,p,Mode:"birthday")
                        where Available(move)&&CoopHostDirector.BirthdayInteriorTile(room,p)&&!room.farmers.Any(f=>f.TilePoint==p)
                        orderby (left?dx<0:dx>0)?0:1,Distance(p)
                        select move;
            if(seating.FirstOrDefault(m=>PlayerExecutor.Passable(room,m.Tile)&&PlayerExecutor.PreviewPath(room,m.Tile)?.Count>0) is {} seat)
                Dispatch(seat);
            return;
        }
        if(!birthdayServed)return;
        if(slot>=0)Dispatch(new("birthday_eat",map,Slot:slot,Mode:"birthday",Item:birthdayHonoree!,Target:farmer.Items[slot].DisplayName));
        else FinishBirthdayMeal(birthdayHonoree!,null);
    }

    private void FinishBirthdayMeal(string honoree,string? eaten) {
        birthdayEndsAt=DateTime.UtcNow.AddSeconds(14);
        string fact=CoopToolStorage.BirthdayFact(honoree,Game1.player.Name,eaten,birthdayGiftName);
        if(config.CoopUseModel) {
            NoteFind(fact,"生日聚餐",share:false,milestone:true);
            nextSpeech=default;
            if(chatReply==null)RespondToHost(fact);
            else NoteFind(fact,"生日聚餐",share:true,milestone:true);
        } else SayToHost(CoopToolStorage.BirthdayToast(honoree,Game1.player.Name,eaten,birthdayGiftName),terminal:true);
    }

    private void WalkWithHost(Farmer host,string map,bool silentOutside=false) {
        string? destination=host.currentLocation?.NameOrUniqueName;
        executor.AllowRouteClearance=false;
        bool visit=VisitingWithHost(destination);
        if(destination==null||!((BaseOutdoorMaps.Contains(destination)||IsDesertMap(destination)||IsIslandMap(destination))&&LocationAllowed(destination)||visit)) {
            if(!silentOutside&&waitingOutside!=destination){RespondToHost("那里我暂时进不去，你出来以后我再去找你呀。");waitingOutside=destination;announcedArrival=false;}
            return;
        }
        if(waitingOutside!=destination||map==destination)waitingOutside=null;
        blockedReason="";
        if(map!=destination) {
            announcedArrival=false;
            if(!IsDesertMap(map)&&IsDesertMap(destination)&&map!="SkullCave") {
                if(CheckDesertBus(out int fare,out string code,out string msg)) {
                    Dispatch(new("transport",map,Destination:destination,Mode:"desert",Param:fare));return;
                }
                if(!silentOutside&&waitingOutside!=destination)SendAlert(code,msg);
                waitingOutside=destination;
                return;
            }
            if(!IsIslandMap(map)&&IsIslandMap(destination)) {
                if(CheckIslandBoat(out int fare,out string code,out string msg)) {
                    Dispatch(new("transport",map,Destination:"IslandSouth",Mode:"island",Param:fare));return;
                }
                if(!silentOutside&&waitingOutside!=destination)SendAlert(code,msg);
                waitingOutside=destination;announcedArrival=false;
                return;
            }
            if(visit&&WaitForVenueDoor(destination))return;
            Dispatch(new("travel",map,Destination:destination,Mode:"company"));return;
        }
        float dist=Vector2.DistanceSquared(Game1.player.Tile,host.Tile);
        bool byDoor(Point p)=>visit&&Game1.currentLocation.warps.Any(w=>Math.Abs(w.X-p.X)+Math.Abs(w.Y-p.Y)<=1);
        if(dist is >=4 and <=36&&!byDoor(Game1.player.TilePoint)) {
            if(EveningFishActive) {
                if(CompanyFishingBlock() is {} reason){companyFishFrom=null;walkingTogether=false;RespondToHost(reason);return;}
                Dispatch(new("fish",map,host.TilePoint,Destination:map,Mode:"company",Count:1));return;
            }
            if(!announcedArrival){announcedArrival=true;if(!silentOutside)RespondToHost(visit?$"我也到{LocationLabel(map)}啦，你慢慢逛，我就在旁边。":"我到啦，就在你旁边。");journal?.Note(day,"find",$"我们在{LocationLabel(map)}碰了面，我就在你旁边。","同行会合");}
            return;
        }
        var center=host.TilePoint;
        var spots=from x in Enumerable.Range(-4,9) from y in Enumerable.Range(-4,9)
                  where x*x+y*y>=(visit?5:10)&&x*x+y*y<=16
                  let p=new Point(center.X+x,center.Y+y)
                  where Game1.currentLocation.isTileOnMap(p.ToVector2())&&PlayerExecutor.Passable(Game1.currentLocation,p)
                      &&!TileClaimedOrCrowded(map,p)&&!byDoor(p)&&!Game1.currentLocation.warps.Any(w=>w.X==p.X&&w.Y==p.Y)
                  let candidate=new Job("company_walk",map,p,Mode:"company")
                  where Available(candidate) orderby Distance(p) select candidate;
        if(spots.FirstOrDefault() is {} next)Dispatch(next);
    }

    private bool TickOvernightMenus() {
        var menu=Game1.activeClickableMenu;
        if(menu==null)return false;
        if(menu is ShippingMenu) {
            if(NativeShippingConfirmation.Tick())return true;
            return false;
        }
        if(menu is LevelUpMenu level) {
            if(!level.isActive||!level.CanReceiveInput())return true;
            if(!level.isProfessionChooser) {
                level.okButtonClicked();dayLevels++;
                journal?.Note(day,"find","今天有一项技能升级啦！","升级");
                monitor.Log("联机帮手已原生确认无分支技能升级。",LogLevel.Info);
                return true;
            }
            if(!level.readyToClose())return true;
            var state=NativeMenuInput.ProfessionState(level);
            int? wanted=CoopOvernightPolicy.SelectProfession(state.Skill,state.Level,state.Choices,config.CoopProfessions,perms.AllowAutoProfession)
                ??(perms.AllowAutoProfession&&state.Choices.Count>0?state.Choices[0]:(int?)null);
            if(wanted is int profId) {
                int idx=state.Choices.IndexOf(profId);
                if(idx is 0 or 1) {
                    NativeMenuInput.ChooseProfession(level,(idx==0?level.leftProfession:level.rightProfession).bounds);
                    dayLevels++;professionAlerted=false;
                    monitor.Log($"联机帮手已按预设选择职业 {profId}。",LogLevel.Info);
                    return true;
                }
            }
            if(!professionAlerted) {
                professionAlerted=true;
                SendAlert("profession_choice",$"我升级到了 {state.Level} 级需要选职业（技能 {state.Skill}），麻烦切到我这边选一下，或在配置里预设职业。");
            }
            return true;
        }
        if(menu is ItemListMenu itemList) {
            if(itemList.okButton!=null&&DateTime.UtcNow>=nextOvernightClick) {
                nextOvernightClick=DateTime.UtcNow.AddMilliseconds(400);
                itemList.receiveLeftClick(itemList.okButton.bounds.Center.X,itemList.okButton.bounds.Center.Y);
            }
            return true;
        }
        if(!executor.Busy&&!Game1.eventUp&&menu is ItemGrabMenu grab) {
            if(DateTime.UtcNow>=nextOvernightClick&&grab.readyToClose()) {
                nextOvernightClick=DateTime.UtcNow.AddMilliseconds(400);
                if(grab.okButton!=null)grab.receiveLeftClick(grab.okButton.bounds.Center.X,grab.okButton.bounds.Center.Y);
                else grab.exitThisMenu();
            }
            return true;
        }
        if((Game1.player.isInBed.Value||sleepSubmitted||(!Game1.eventUp&&!executor.Busy))&&menu is DialogueBox {isQuestion:false} notice&&DateTime.UtcNow>=nextOvernightClick) {
            nextOvernightClick=DateTime.UtcNow.AddMilliseconds(400);
            notice.finishTyping();
            notice.receiveLeftClick(notice.xPositionOnScreen+16,notice.yPositionOnScreen+16);
            return true;
        }
        return false;
    }

    private bool OtherPlayerNear(string map,Point tile)=>Game1.getOnlineFarmers().Any(f=>!ReferenceEquals(f,Game1.player)&&f.currentLocation?.NameOrUniqueName==map&&
        Vector2.DistanceSquared(f.Tile,tile.ToVector2())<=(f.UsingTool?9:4));

    private bool TileClaimedByTeammate(string map,Point tile)=>tileClaims.IsClaimedByOther(Game1.player.UniqueMultiplayerID,map,tile.X,tile.Y,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private bool TileClaimedOrCrowded(string map,Point tile)=>OtherPlayerNear(map,tile)||TileClaimedByTeammate(map,tile);

    private bool TileUnreachable(string map,Point tile)=>unreachableTiles.TryGetValue((map,tile),out var until)&&DateTime.UtcNow<until;

    private static bool RoomForProduce()=>CoopBackpackPolicy.RoomForProduce(Game1.player.MaxItems,FreeSlots());
    private static float Distance(Point tile)=>Vector2.DistanceSquared(Game1.player.Tile,tile.ToVector2());
    private static bool Dry(HoeDirt soil)=>soil.crop is {dead.Value:false}&&!soil.readyForHarvest()&&soil.state.Value!=HoeDirt.watered;
    private static bool Ripe(HoeDirt soil,bool hasScythe)=>soil.readyForHarvest()&&(soil.crop?.GetHarvestMethod()!=HarvestMethod.Scythe||hasScythe);
    private static bool Forage(StardewValley.Object item)=>item.isForage()&&!item.bigCraftable.Value&&!item.questItem.Value;
    private static bool ClearableWildTree(GameLocation location,Vector2 tile,TerrainFeature? feature)=>
        feature is Tree {growthStage.Value:>=1,tapped.Value:false}&&!location.objects.ContainsKey(tile);
    private static bool HasScythe()=>HasOwnedTool(t=>t.isScythe());
    internal static bool HasFishingRod()=>HasOwnedTool<FishingRod>();
    private static bool WillyPoleEventAvailable()=>Game1.getLocationFromName("Beach") is {} beach&&
        beach.TryGetLocationEvents(out _,out var events)&&events.Keys.FirstOrDefault(key=>key.StartsWith("739330/",StringComparison.Ordinal)) is {} entry&&
        beach.checkEventPrecondition(entry)!="-1";
    internal static bool MarlonSwordEventAvailable()=>Game1.getLocationFromName("Mine") is {} mine&&
        mine.TryGetLocationEvents(out _,out var events)&&events.Keys.FirstOrDefault(key=>key.StartsWith("100162/",StringComparison.Ordinal)) is {} entry&&
        mine.checkEventPrecondition(entry)!="-1";
    internal static bool HasPickaxe()=>HasOwnedTool<Pickaxe>();
    internal static bool HasWeapon()=>HasOwnedTool(t=>t is MeleeWeapon w&&!w.isScythe());
    internal static bool CanFightMonster(Monster m)=>!m.IsInvisible&&m.Health>0&&
        (m is not Bug {isArmoredBug.Value:true}||Game1.player.Items.OfType<MeleeWeapon>().Any(w=>!w.isScythe()&&w.hasEnchantmentOfType<BugKillerEnchantment>()));

    private static int? FindFoodSlot() {
        int best=-1;int bestScore=int.MaxValue;
        var farmer=Game1.player;
        CoopHostDirector.BundleNeed[]? missing=null;
        for(int i=0;i<Game1.player.Items.Count;i++) {
            if(farmer.Items[i] is not StardewValley.Object {bigCraftable.Value:false,Category:not -74} o||NativeFoodRules.Block(o)!=null)continue;
            int price=o.sellToStorePrice();
            if(CoopBackpackPolicy.HighValueFish(o.Category==StardewValley.Object.FishCategory,o.Quality,price))continue;
            missing??=CoopHostDirector.MissingBundleRequirements().ToArray();
            if(!CoopHostDirector.CanSpare(o,1,missing))continue;
            // Prefer affordable ordinary food with decent stamina recovery.
            int score=price-(int)(o.staminaRecoveredOnConsumption()*2);
            if(score<bestScore){bestScore=score;best=i;}
        }
        return best>=0?best:null;
    }

    private bool MustLeaveMine()=>Game1.currentLocation is MineShaft&&(!perms.AllowMining||ToolSlot(ToolKind.Weapon)<0||ToolSlot(ToolKind.Pickaxe)<0
        ||Game1.player.health<=MineEvacuateHp()||Game1.timeOfDay>=CoopOvernightPolicy.MiningStopTime
        ||FreeSlots()<=1||Game1.player.Stamina<=20);

    private bool MustLeaveVolcano()=>Game1.currentLocation is VolcanoDungeon volcano&&(!perms.AllowMining
        ||Game1.player.health<=MineEvacuateHp()||Game1.timeOfDay>=CoopOvernightPolicy.MiningStopTime
        ||FreeSlots()<=1||Game1.player.Stamina<=25
        ||volcano.level.Value>0&&!Game1.player.Items.Any(i=>i is WateringCan {WaterLeft:>0}));

    private static bool ActiveOrderDropboxMap(string name,bool leaving=false)=>Game1.player.team.specialOrders.Any(o=>
        (leaving||o.questState.Value==SpecialOrderStatus.InProgress)&&o.objectives.OfType<DonateObjective>().Any(d=>
            (leaving||!d.IsComplete()&&!d.confirmed.Value)&&d.GetDropboxLocationName()==name));

    private static int? FindDonatableBundleId() {
        var mail=Game1.MasterPlayer.mailReceived;
        if(mail.Contains("JojaMember")||!mail.Contains("ccDoorUnlock")||!mail.Contains("canReadJunimoText")||!Game1.player.hasOrWillReceiveMail("canReadJunimoText"))return null;
        if(Game1.getLocationFromName("CommunityCenter") is not CommunityCenter cc||cc.areAllAreasComplete())return null;
        var items=Game1.player.Items.Where(i=>i!=null&&i is not Tool and not StardewValley.Object {bigCraftable.Value:true} and not StardewValley.Object {questItem.Value:true}).ToArray();
        foreach(var pair in Game1.netWorldState.Value.BundleData) {
            var parts=pair.Key.Split('/');
            if(parts.Length<2||!int.TryParse(parts[^1],out int bundleId))continue;
            int area=CommunityCenter.getAreaNumberFromName(parts[0]);
            if(area is <0 or >5 or 4||!cc.shouldNoteAppearInArea(area)||cc.isBundleComplete(bundleId))continue;
            var fields=pair.Value.Split('/');
            if(fields.Length<3)continue;
            var tokens=fields[2].Split(' ',StringSplitOptions.RemoveEmptyEntries);
            cc.bundles.TryGetValue(bundleId,out var donated);
            for(int i=0;i<tokens.Length/3;i++) {
                if(donated!=null&&i<donated.Length&&donated[i])continue;
                string rawId=tokens[i*3];
                if(rawId=="-1"||!int.TryParse(tokens[i*3+1],out int count)||!int.TryParse(tokens[i*3+2],out int quality))continue;
                string qualified=rawId.StartsWith('(')?rawId:"(O)"+rawId;
                bool isCategory=int.TryParse(rawId,out int category)&&category<0;
                if(items.Where(i=>i.Quality>=quality&&(i.ItemId==rawId||i.QualifiedItemId==qualified||isCategory&&i.Category==category)).Sum(i=>i.Stack)>=count)return bundleId;
            }
        }
        return null;
    }

    private static (string OrderKey,string DropBox,string Location)? FindDonatableSpecialOrder() {
        string map=Map();
        bool offValley=IsDesertMap(map)||IsIslandMap(map)||map=="SkullCave"||IsVolcanoMap(map);
        foreach(var order in Game1.player.team.specialOrders) {
            if(order.questState.Value!=SpecialOrderStatus.InProgress)continue;
            foreach(var d in order.objectives.OfType<DonateObjective>()) {
                if(d.IsComplete()||d.confirmed.Value)continue;
                string loc=d.GetDropboxLocationName();
                if(string.IsNullOrEmpty(loc)||loc!=map&&(offValley||IsDesertMap(loc)||IsIslandMap(loc)))continue;
                if(Game1.player.Items.Any(i=>i!=null&&i is not Tool and not StardewValley.Object {bigCraftable.Value:true}&&d.GetAcceptCount(i,i.Stack)>0))return (order.questKey.Value,d.dropBox.Value,loc);
            }
        }
        return null;
    }

    private (List<Job> Options,CoopToolContext Context) ObserveJobs(string map) {
        var list=new List<Job>();
        bool canWater=false,canHarvest=false,canForage=false,canRefill=false,canClear=false,canPlant=false,canDeposit=false,canShip=false,canAnimal=false,canMachCollect=false,canMachLoad=false,canFish=false,canMine=false;
        bool canBundle=false,canOrderDonate=false,canVolcano=false;
        var player=Game1.player;
        bool needsRecovery=player.Stamina<=25||player.health<player.maxHealth*70/100;
        int? snackSlot=perms.AllowAutoEat&&(needsRecovery||player.Stamina<player.MaxStamina*.85f)?FindFoodSlot():null;
        if(snackSlot is int food)
            list.Add(new("eat",map,Slot:food));
        bool canEat=list.Count>0;
        var exploreMaps=new List<string>();
        bool inValley=!IsDesertMap(map)&&!IsIslandMap(map)&&map!="SkullCave"&&!IsVolcanoMap(map)&&Game1.currentLocation is not MineShaft;
        var gear=inValley&&GearShopWindow()?FindGearUpgrade(map):null;
        if(gear!=null)list.Add(gear);
        if(map is "Farm"||map==Home()||inValley&&perms.AllowAutoEat&&needsRecovery&&snackSlot==null) {
            if(perms.AllowStorage&&FindChestWithSnacks() is {} snacks)
                list.Insert(0,new("withdraw_snack",map,snacks.Tile,Destination:snacks.Location.NameOrUniqueName));
        }
        if(map==Home()){list.Add(new("travel",map,Destination:"Farm"));return (list,new(false,false,false,false,false,false,false,false,false,false,false,false,false,canEat,Array.Empty<string>(),CanUpgradeGear:gear!=null));}

        if(Game1.currentLocation is VolcanoDungeon) {
            bool leave=MustLeaveVolcano();
            list.Add(new(leave?"volcano_leave":"volcano",map,Destination:"IslandNorth"));
            return (list,new(false,false,false,false,false,false,false,false,false,false,false,false,false,canEat,Array.Empty<string>(),CanVolcano:!leave));
        }
        if(map=="Caldera") {
            list.Add(new("travel",map,Destination:"IslandNorth"));
            return (list,new(false,false,false,false,false,false,false,false,false,false,false,false,false,canEat,Array.Empty<string>()));
        }

        // Inside a generated MineShaft: always prioritize safe exit on danger/curfew/full-bag, otherwise continue floor loop.
        if(Game1.currentLocation is MineShaft) {
            if(MustLeaveMine()) {
                list.Add(new("mine_leave",map,Destination:MineLeaveTarget()));
                return (list,new(false,false,false,false,false,false,false,false,false,false,false,false,true,canEat,Array.Empty<string>()));
            }
            if(HasPickaxe()) {
                canMine=true;
                list.Add(new("mine",map,Destination:MineLeaveTarget(),Param:Math.Max(1,MineShaft.lowestLevelReached)));
                return (list,new(false,false,false,false,false,false,false,false,false,false,false,false,true,canEat,Array.Empty<string>()));
            }
        }

        var location=Game1.currentLocation;var farmer=Game1.player;
        int canSlot=ToolSlot(ToolKind.WateringCan);
        bool hasCan=HasOwnedTool<WateringCan>();
        bool room=RoomForProduce();
        bool hasScythe=HasScythe();
        if(perms.AllowStorage) {
            if(inValley&&FindDonatableBundleId() is int bundleId) {
                canBundle=true;list.Add(new("bundle_donate",map,Destination:"CommunityCenter",Param:bundleId));
            }
            if(FindDonatableSpecialOrder() is {} ord) {
                canOrderDonate=true;list.Add(new("order_donate",map,Destination:ord.Location,Mode:ord.DropBox,Item:ord.OrderKey));
            }
        }

        // Storage deposit & shipping candidates when carrying storable cargo.
        int storableCount=CountDepositableItems();
        if(perms.AllowStorage&&storableCount>0&&(!room||storableCount>=8||farmer.MaxItems<=12&&FreeSlots()==2)&&FindReachableSharedChest()!=null) {
            canDeposit=true;list.Add(new("deposit",map));
        }
        if(perms.AllowShipping&&CountShippableItems()>0&&(!room||CountShippableItems()>=8)) {
            canShip=true;list.Add(new("ship",map));
        }

        // Crop work on the Valley farm, in the Greenhouse, or on the island farm.
        if(map is "Farm" or "IslandWest"||(map=="Greenhouse"&&perms.AllowGreenhouse)) {
            var soil=location.terrainFeatures.Pairs.Where(pair=>pair.Value is HoeDirt {crop:not null})
                .Select(pair=>(Tile:pair.Key.ToPoint(),Soil:(HoeDirt)pair.Value))
                .Where(row=>!TileClaimedOrCrowded(map,row.Tile)&&CoopZonePolicy.AllowedInZones(hostWorkZones,map,row.Tile.X,row.Tile.Y)).ToArray();

            if(perms.AllowWater&&hasCan&&farmer.Stamina>15) {
                var dryTiles=soil.Where(row=>!TileUnreachable(map,row.Tile)&&Dry(row.Soil)).Select(r=>(r.Tile.X,r.Tile.Y)).ToList();
                if(dryTiles.Count>0) {
                    var can=canSlot>=0?(WateringCan)farmer.Items[canSlot]:null;
                    if(can==null||can.WaterLeft>0) {
                        int maxBatch=Math.Min(can?.WaterLeft??10,10);
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),dryTiles,maxBatch).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){canWater=true;list.Add(new("water",map,batch[0],canSlot,Batch:batch));}
                    } else if(FindRefill(location,canSlot) is {} refill){canRefill=true;list.Add(refill);}
                }
            } else if(perms.AllowWater&&!hasCan&&perms.AllowStorage&&FindChestWithWateringCan()!=null) {
                list.Add(new("withdraw_can",map));
            }

            if(perms.AllowHarvest&&room) {
                var ripeTiles=soil.Where(row=>!TileUnreachable(map,row.Tile)&&Ripe(row.Soil,hasScythe)).Select(r=>(r.Tile.X,r.Tile.Y)).ToList();
                if(ripeTiles.Count>0) {
                    var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),ripeTiles,10).Select(p=>new Point(p.X,p.Y)).ToArray();
                    if(batch.Length>0){canHarvest=true;list.Add(new("harvest",map,batch[0],Batch:batch));}
                }
            }

            if(perms.AllowLightClearance) {
                var deadTiles=soil.Where(row=>row.Soil.crop?.dead.Value==true&&!TileUnreachable(map,row.Tile)).Select(r=>(r.Tile.X,r.Tile.Y)).ToList();
                int scytheSlot=ToolSlot(ToolKind.Scythe),axeSlot=ToolSlot(ToolKind.Axe),pickSlot=ToolSlot(ToolKind.Pickaxe);
                bool hasAxe=HasOwnedTool<Axe>(),hasPickaxe=HasPickaxe();
                if(deadTiles.Count>0&&hasScythe) {
                    var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),deadTiles,10).Select(p=>new Point(p.X,p.Y)).ToArray();
                    if(batch.Length>0){canClear=true;list.Add(new("clear_dead",map,batch[0],scytheSlot,Batch:batch));}
                } else if(map is "Farm" or "IslandWest") {
                    bool ClearanceCandidate(Point tile)=>!TileUnreachable(map,tile)&&!TileClaimedOrCrowded(map,tile)&&
                        CoopZonePolicy.AllowedInZones(hostWorkZones,map,tile.X,tile.Y);
                    var weeds=location.objects.Pairs.Where(p=>p.Value.IsWeeds()&&ClearanceCandidate(p.Key.ToPoint())).Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToList();
                    var twigs=farmer.Stamina>25&&hasAxe?location.objects.Pairs.Where(p=>p.Value.IsTwig()&&ClearanceCandidate(p.Key.ToPoint())).Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToList():new();
                    var stones=farmer.Stamina>25&&hasPickaxe?location.objects.Pairs.Where(p=>p.Value.BaseName=="Stone"&&ClearanceCandidate(p.Key.ToPoint())).Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToList():new();
                    if(hasScythe&&weeds.Count>0) {
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),weeds,8).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){canClear=true;list.Add(new("clear_light",map,batch[0],scytheSlot,Batch:batch));}
                    } else if(twigs.Count>0) {
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),twigs,8).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){canClear=true;list.Add(new("clear_twig",map,batch[0],axeSlot,Batch:batch));}
                    } else if(stones.Count>0) {
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),stones,8).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){canClear=true;list.Add(new("clear_stone",map,batch[0],pickSlot,Batch:batch));}
                    } else if(hasAxe&&farmer.Stamina>45) {
                        var trees=location.terrainFeatures.Pairs.Where(p=>ClearableWildTree(location,p.Key,p.Value)&&
                            ClearanceCandidate(p.Key.ToPoint()))
                            .Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToArray();
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),trees,4).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){canClear=true;list.Add(new("clear_tree",map,batch[0],axeSlot,Batch:batch));}
                    }
                }
            }

            if(perms.AllowPlanting) {
                int seedSlot=FindPlantableSeedSlot(location);
                int fertSlot=Enumerable.Range(0,farmer.Items.Count).FirstOrDefault(i=>farmer.Items[i] is StardewValley.Object {Category:-19},-1);
                var emptyTilled=location.terrainFeatures.Pairs.Where(p=>p.Value is HoeDirt {crop:null}&&!location.objects.ContainsKey(p.Key)&&!TileClaimedOrCrowded(map,p.Key.ToPoint())&&CoopZonePolicy.AllowedInZones(hostWorkZones,map,(int)p.Key.X,(int)p.Key.Y)).ToList();
                if(fertSlot>=0) {
                    string fertId=farmer.Items[fertSlot].QualifiedItemId;
                    var needFert=emptyTilled.Where(p=>((HoeDirt)p.Value).CanApplyFertilizer(fertId)&&ItemRegistry.QualifyItemId(((HoeDirt)p.Value).fertilizer.Value)!=fertId).Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToList();
                    if(needFert.Count>0) {
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),needFert,Math.Min(farmer.Items[fertSlot].Stack,8)).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){canPlant=true;list.Add(new("fertilize",map,batch[0],fertSlot,Batch:batch));}
                    }
                }
                if(seedSlot>=0) {
                    var emptyPts=emptyTilled.Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToList();
                    if(emptyPts.Count>0) {
                        int maxSeeds=Math.Min(farmer.Items[seedSlot].Stack,8);
                        var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),emptyPts,maxSeeds).Select(p=>new Point(p.X,p.Y)).ToArray();
                        if(batch.Length>0){canPlant=true;list.Add(new("plant",map,batch[0],seedSlot,Batch:batch));}
                    } else if(map is "Farm" or "IslandWest"&&farmer.Stamina>35) {
                        int hoeSlot=ToolSlot(ToolKind.Hoe);
                        if(HasOwnedTool<Hoe>()) {
                            var tillable=FindTillableFarmTiles(location,soil.Select(s=>s.Tile).ToArray(),Math.Min(farmer.Items[seedSlot].Stack,6));
                            if(tillable.Length>0){canPlant=true;list.Add(new("till",map,tillable[0],hoeSlot,Batch:tillable));}
                        }
                    }
                }
            }
        }

        // Cross-map Greenhouse check when on Farm.
        if(map=="Farm"&&perms.AllowGreenhouse&&Game1.MasterPlayer.mailReceived.Contains("ccPantry")&&Game1.getLocationFromName("Greenhouse") is {} gh) {
            bool ghNeedsWork=gh.terrainFeatures.Pairs.Any(p=>p.Value is HoeDirt d&&!TileUnreachable("Greenhouse",p.Key.ToPoint())&&
                (perms.AllowWater&&hasCan&&Dry(d)||perms.AllowHarvest&&room&&Ripe(d,hasScythe)));
            if(ghNeedsWork)list.Add(new("travel",map,Destination:"Greenhouse"));
        }
        if(map=="IslandSouth"&&Game1.MasterPlayer.mailReceived.Contains("Island_Turtle")&&Game1.getLocationFromName("IslandWest") is {} iw) {
            if(iw.terrainFeatures.Pairs.Any(p=>p.Value is HoeDirt d&&!TileUnreachable("IslandWest",p.Key.ToPoint())&&
                (perms.AllowWater&&hasCan&&Dry(d)||perms.AllowHarvest&&room&&Ripe(d,hasScythe))))
                list.Add(new("travel",map,Destination:"IslandWest"));
        }

        // Animal care (pet / collect / milk / shear) before 19:00.
        if(inValley&&perms.AllowAnimalCare&&Game1.timeOfDay<1840) {
            var animals=Game1.getFarm().getAllFarmAnimals();
            if(animals.Any(a=>a.currentLocation!=null&&!a.wasPet.Value)) {
                canAnimal=true;list.Add(new("animal_care",map,Mode:"pet"));
            } else if(room) {
                var ready=animals.Where(a=>a.currentLocation!=null&&!string.IsNullOrEmpty(a.currentProduce.Value)&&!a.isBaby()).ToArray();
                if(farmer.Items.FirstOrDefault(i=>i is MilkPail) is MilkPail pail&&ready.Any(a=>a.CanGetProduceWithTool(pail))) {
                    canAnimal=true;list.Add(new("animal_care",map,Mode:"milk"));
                } else if(farmer.Items.FirstOrDefault(i=>i is Shears) is Shears shears&&ready.Any(a=>a.CanGetProduceWithTool(shears))) {
                    canAnimal=true;list.Add(new("animal_care",map,Mode:"shear"));
                }
            }
        }

        // Machine collection & loading on Farm.
        bool HasReadyMachine(GameLocation farm)=>perms.AllowMachineCollect&&room&&farm.objects.Pairs.Any(p=>p.Value.GetMachineData()!=null&&p.Value.readyForHarvest.Value&&p.Value.heldObject.Value!=null&&!TileClaimedOrCrowded("Farm",p.Key.ToPoint()));
        if(map=="Farm"&&HasReadyMachine(location)) {
            canMachCollect=true;list.Add(new("machine_collect",map,Mode:"collect"));
        }
        if(map=="Farm"&&perms.AllowMachineLoad&&FindLoadableMachine(location) is {} loadSpec) {
            canMachLoad=true;list.Add(new("machine_load",map,Mode:"load",Destination:loadSpec.MachineId,Item:loadSpec.ItemId,Count:6));
        }
        bool farmNeedsWork=false,heavyFarmWork=false;
        if(inValley&&map!="Farm") {
            var farm=Game1.getFarm();
            var (dry,ripe)=CoopHostDirector.FarmCropWorkload(farm);
            heavyFarmWork=dry>=CoopToolCatalog.HeavyWaterCount&&perms.AllowWater&&hasCan&&farmer.Stamina>25||
                ripe>=CoopToolCatalog.HeavyHarvestCount&&perms.AllowHarvest&&room;
            farmNeedsWork=heavyFarmWork||HasReadyMachine(farm)||(perms.AllowMachineLoad&&FindLoadableMachine(farm)!=null)||farm.terrainFeatures.Pairs.Any(p=>p.Value is HoeDirt soil&&
                ((perms.AllowWater&&hasCan&&farmer.Stamina>15&&Dry(soil))||(perms.AllowHarvest&&room&&Ripe(soil,hasScythe)))&&
                !TileUnreachable("Farm",p.Key.ToPoint())&&!TileClaimedOrCrowded("Farm",p.Key.ToPoint())&&
                CoopZonePolicy.AllowedInZones(hostWorkZones,"Farm",(int)p.Key.X,(int)p.Key.Y));
        }

        // Forage on current map (batched!).
        if(perms.AllowForage&&FreeSlots()>0) {
            var forageTiles=location.objects.Pairs.Where(p=>Forage(p.Value)&&!TileUnreachable(map,p.Key.ToPoint())&&!TileClaimedOrCrowded(map,p.Key.ToPoint())).Select(p=>((int)p.Key.X,(int)p.Key.Y)).ToList();
            if(forageTiles.Count>0) {
                var batch=CoopCluster.SelectBatch((farmer.TilePoint.X,farmer.TilePoint.Y),forageTiles,8).Select(p=>new Point(p.X,p.Y)).ToArray();
                if(batch.Length>0){canForage=true;list.Add(new("forage",map,batch[0],Batch:batch));}
            }
        }

        // Fishing option (respecting fishing stop time 21:00 and persona preference).
        if(CanFishNow(map)) {
            string bias=FarmhandPrompt.EffectiveBiasKey(config.CoopPersona,config.CoopPersonaBias);
            string fishMap=map is "Beach" or "Mountain" or "Forest" or "Town"||IsDesertMap(map)||IsIslandMap(map)?map:(bias=="fish"?"Mountain":"Forest");
            canFish=true;list.Add(new("fish",map,Destination:fishMap,Count:4));
        }

        // Mining option (conservative thresholds).
        if(inValley&&perms.AllowMining&&RoomForToolTrip("mine",map)&&HasPickaxe()&&HasWeapon()&&farmer.Stamina>50&&farmer.health>=farmer.maxHealth*70/100&&Game1.timeOfDay<CoopOvernightPolicy.MiningStopTime-60) {
            canMine=true;list.Add(new("mine",map,Destination:"Mine",Param:Math.Max(1,MineShaft.lowestLevelReached)));
        }
        if((IsDesertMap(map)||map=="SkullCave")&&perms.AllowMining&&room&&HasPickaxe()&&HasWeapon()&&farmer.Stamina>55&&farmer.health>=farmer.maxHealth*75/100
            &&Game1.timeOfDay<CoopOvernightPolicy.MiningStopTime-60&&(farmer.hasSkullKey||Utility.IsPassiveFestivalDay("DesertFestival"))) {
            canMine=true;list.Add(new("mine",map,Destination:"SkullCave",Mode:"skull"));
        }
        if(map=="SkullCave"&&!canMine)list.Add(new("travel",map,Destination:DesertTargetMap()));
        if(IsIslandMap(map)&&perms.AllowMining&&room&&HasPickaxe()&&HasWeapon()&&HasOwnedTool(i=>i is WateringCan {WaterLeft:>0})
            &&farmer.Stamina>55&&farmer.health>=farmer.maxHealth*75/100&&Game1.timeOfDay<CoopOvernightPolicy.MiningStopTime-60) {
            canVolcano=true;list.Add(new("volcano",map,Destination:"IslandNorth"));
        }

        // M4.2: Multiplayer festival coordination (follow host into open traditional festival, or join free passive festival).
        bool canFestival=false;
        if(perms.AllowFestival&&TodayFestivalLocation() is {} festLoc&&Host()?.currentLocation?.NameOrUniqueName==festLoc&&map!=festLoc) {
            canFestival=true;list.Add(new("travel",map,Destination:festLoc,Mode:"festival_entry"));
        } else if(perms.AllowFestival&&Game1.timeOfDay<2100) {
            if(map=="DesertFestival"&&Utility.IsPassiveFestivalOpen("DesertFestival")) {
                if(HasFishingRod()&&room&&Game1.Date!=farmer.lastDesertFestivalFishingQuest.Value) {
                    canFestival=true;list.Add(new("festival_visit",map,Destination:"DesertFestival",Mode:"desert_willy"));
                } else if(!farmer.buffs.AppliedBuffs.ContainsKey("DesertFestival")) {
                    canFestival=true;list.Add(new("festival_visit",map,Destination:"DesertFestival",Mode:"desert"));
                }
            } else if(Utility.IsPassiveFestivalOpen("NightMarket")) {
                canFestival=true;list.Add(new("festival_visit",map,Destination:"BeachNightMarket",Mode:"night_market"));
            } else if(Utility.IsPassiveFestivalOpen("TroutDerby")&&HasFishingRod()&&room) {
                canFestival=true;list.Add(new("festival_visit",map,Destination:"Forest",Mode:"trout"));
            } else if(Utility.IsPassiveFestivalOpen("SquidFest")&&HasFishingRod()&&room) {
                canFestival=true;list.Add(new("festival_visit",map,Destination:"Beach",Mode:"squid"));
            }
        }

        // M4.3: Budget-capped spending context for model tool exposure.
        int remainingGold=Math.Max(0,perms.DailyGoldLimit-dayGoldSpent);
        bool canSpend=perms.AllowSpending&&remainingGold>0&&farmer.Money>0&&Game1.timeOfDay is >=900 and <1630&&room;

        string priority=AdvicePriority();
        bool hostInCurrentDesert=IsDesertMap(map)&&Host()?.currentLocation?.NameOrUniqueName==map;
        bool stayInDesert=IsDesertMap(map)&&(hostInCurrentDesert||priority is "desert" or "skull_mine"||list.Any(j=>j.Kind is "forage" or "fish" or "mine" or "festival_visit"));
        bool hostOnCurrentIsland=IsIslandMap(map)&&IsIslandMap(Host()?.currentLocation?.NameOrUniqueName);
        bool stayOnIsland=IsIslandMap(map)&&(hostOnCurrentIsland||priority is "island" or "volcano"||list.Any(j=>j.Kind is "water" or "harvest" or "forage" or "fish" or "volcano"||(j.Kind=="travel"&&IsIslandMap(j.Destination))));

        // Rotate explore maps instead of always picking the first exit!
        if(inValley&&perms.AllowForage&&!canForage&&farmer.Stamina<=25&&Game1.timeOfDay<2115&&!Utility.isFestivalDay()&&RoomForToolTrip("explore",map)) {
            foreach(string candidate in new[]{"FarmCave","Farm","Forest","Backwoods","BusStop","Beach","Mountain"}) {
                if(candidate==map||Game1.getLocationFromName(candidate) is not {} source||
                    !source.objects.Pairs.Any(p=>Forage(p.Value)&&!TileUnreachable(candidate,p.Key.ToPoint())&&!TileClaimedOrCrowded(candidate,p.Key.ToPoint())))continue;
                var travel=new Job("travel",map,Destination:candidate,Mode:"forage");
                if(Available(travel)){list.Add(travel);break;}
            }
        }
        if(inValley&&perms.AllowForage&&DateTime.UtcNow>=exploreAfter&&Game1.timeOfDay<1900&&RoomForToolTrip("explore",map)) {
            string[] pool={"Forest","Backwoods","BusStop","Beach","Mountain"};
            foreach(string candidate in pool)if(candidate!=map&&LocationAllowed(candidate)&&Game1.getLocationFromName(candidate) is {} src&&
                src.objects.Pairs.Any(p=>Forage(p.Value)&&!TileUnreachable(candidate,p.Key.ToPoint())&&!TileClaimedOrCrowded(candidate,p.Key.ToPoint())))exploreMaps.Add(candidate);
            if(exploreMaps.Count>0) {
                string nextDest=exploreMaps[exploreCursor%exploreMaps.Count];
                list.Add(new("explore",map,Destination:nextDest));
            }
        }
        if(map!="Farm"&&!stayInDesert&&!stayOnIsland&&map!="SkullCave"&&
            (farmNeedsWork||list.Where(Available).All(j=>j.Kind is "eat" or "fish" or "mine" or "deposit" or "ship"))) {
            var back=new Job("travel",map,Destination:"Farm",Mode:farmNeedsWork?"farm_work":"");
            list.Add(back);
            if(heavyFarmWork&&Available(back))exploreMaps.Add("Farm");
        }

        // Order fallback options by urgency + directive + persona bias.
        if(!IsDesertMap(map)&&map!="SkullCave") {
            string desertMap=DesertTargetMap();
            bool hostInDesert=Host()?.currentLocation?.NameOrUniqueName==desertMap;
            bool adviceDesert=priority is "desert" or "skull_mine";
            bool desertFestOpen=desertMap=="DesertFestival"&&perms.AllowFestival;
            if(LocationAllowed(desertMap)&&(hostInDesert||adviceDesert||desertFestOpen)) {
                if(CheckDesertBus(out int fare,out string code,out string msg))list.Add(new("transport",map,Destination:desertMap,Mode:"desert",Param:fare));
                else if(hostInDesert||adviceDesert)SendAlert(code,msg);
            }
        }
        if(!IsIslandMap(map)) {
            bool hostOnIsland=IsIslandMap(Host()?.currentLocation?.NameOrUniqueName);
            bool adviceIsland=priority=="island"||priority=="volcano"&&perms.AllowMining;
            if(LocationAllowed("IslandSouth")&&(hostOnIsland||adviceIsland)) {
                if(CheckIslandBoat(out int fare,out string code,out string msg)) {
                    canVolcano=priority=="volcano"&&perms.AllowMining;
                    list.Add(new("transport",map,Destination:"IslandSouth",Mode:"island",Param:fare,Item:canVolcano?"volcano":""));
                }
                else SendAlert(code,msg);
            }
        }
        list=list.OrderByDescending(j=>PriorityScore(j,priority,room)).ToList();
        return (list,new(canWater,canHarvest,canForage,canRefill,canClear,canPlant,canDeposit,canShip,canAnimal,canMachCollect,canMachLoad,canFish,canMine,canEat,exploreMaps.ToArray(),canFestival,canSpend,remainingGold,canBundle,canOrderDonate,canVolcano,CanUpgradeGear:gear!=null));
    }

    private bool GearShopWindow()=>perms.AllowSpending&&Game1.timeOfDay is >=900 and <1600&&!GameLocation.AreStoresClosedForFestival();
    private static int GearReserve()=>CoopGearUpgrades.CashReserve(Game1.currentSeason,Game1.dayOfMonth);
    private int GearBudget()=>Math.Min(Game1.player.Money-GearReserve(),perms.DailyGoldLimit-dayGoldSpent);

    private Job? FindGearUpgrade(string map) {
        var player=Game1.player;
        bool clintOpen=CoopHostDirector.AtShop("Clint","Blacksmith");
        if(clintOpen&&player.toolBeingUpgraded.Value is {} finished&&player.daysLeftForToolUpgrade.Value<=0&&FreeSlots()>0) {
            var claim=new Job("upgrade_gear",map,Destination:"Blacksmith",Mode:"claim_tool",Item:finished.QualifiedItemId);
            if(Available(claim))return claim;
        }
        int budget=GearBudget();
        if(budget<1800)return null;
        if(player.MaxItems<24&&budget>=2000&&CoopHostDirector.PierreShopOpen()&&CoopHostDirector.AtShop("Pierre","SeedShop")) {
            var backpack=new Job("upgrade_gear",map,Destination:"SeedShop",Mode:"backpack",Param:2000);
            if(Available(backpack))return backpack;
        }
        var owned=player.Items.OfType<Tool>().Concat(CandidateToolChests().SelectMany(e=>CoopToolStorage.OwnedTools(e.Chest,player))).ToArray();
        if(FreeSlots()>0&&CoopHostDirector.AtShop("Willy","FishShop")&&
            CoopGearUpgrades.Rod(player.FishingLevel,owned.OfType<FishingRod>().Select(r=>r.UpgradeLevel).DefaultIfEmpty().Max(),budget) is {} rod) {
            var fishing=new Job("upgrade_gear",map,Destination:"FishShop",Mode:"rod",Param:rod.Price,Item:rod.Item);
            if(Available(fishing))return fishing;
        }
        if(!clintOpen||player.toolBeingUpgraded.Value!=null)return null;
        foreach(var upgrade in CoopGearUpgrades.ClintTools(guest:true,CoopHostDirector.SafeWateringUpgrade(Game1.getFarm()))) {
            if(budget<upgrade.Price||owned.Where(t=>CoopHostDirector.ToolKindOf(t)==upgrade.Kind).Select(t=>t.UpgradeLevel).DefaultIfEmpty(-1).Max()!=upgrade.FromLevel)continue;
            var target=new Job("upgrade_gear",map,Destination:"Blacksmith",Mode:upgrade.Item,Param:upgrade.Price,Item:upgrade.Item);
            if(Available(target)&&PlanGearWithdrawal(upgrade) is {} preparation)return target with{Target=preparation};
        }
        return null;
    }

    private int PriorityScore(Job j,string advicePriority,bool hasRoom) {
        if(j.Mode=="festival_entry")return 105;
        int score=j.Kind switch {
            "mine_leave" or "volcano_leave"=>140,
            "eat"=>10,
            "deposit"=>!hasRoom?120:25,
            "ship"=>!hasRoom?110:20,
            "festival"=>105,
            "withdraw_can" or "withdraw_snack"=>95,
            "refill" or "refill_walk"=>90,
            "water"=>85,
            "harvest"=>80,
            "bundle_donate"=>!hasRoom?124:79,
            "festival_visit"=>78,
            "order_donate"=>!hasRoom?122:77,
            "transport" when j.Mode is "desert" or "island"=>76,
            "travel" when j.Destination is "Greenhouse" or "IslandWest"=>76,
            "animal_care"=>72,
            "machine_collect"=>68,
            "travel" when j.Mode=="farm_work"=>66,
            "machine_load"=>64,
            "clear_dead" or "clear_light"=>60,
            "clear_twig" or "clear_stone"=>57,
            "clear_tree"=>54,
            "travel" when j.Mode=="forage"=>53,
            "plant"=>58,
            "forage"=>55,
            "fish"=>FarmhandPrompt.EffectiveBiasKey(config.CoopPersona,config.CoopPersonaBias)=="fish"?74:40,
            "mine"=>Game1.currentLocation is MineShaft?92:(FarmhandPrompt.EffectiveBiasKey(config.CoopPersona,config.CoopPersonaBias)=="mine"?74:35),
            "volcano"=>Game1.currentLocation is VolcanoDungeon?92:(FarmhandPrompt.EffectiveBiasKey(config.CoopPersona,config.CoopPersonaBias)=="mine"?74:42),
            "explore"=>30,
            "travel"=>25,
            _=>10
        };
        if(j.Kind=="transport") {
            string? hostMap=Host()?.currentLocation?.NameOrUniqueName;
            if(j.Mode=="desert"&&hostMap==j.Destination||j.Mode=="island"&&IsIslandMap(hostMap))score+=40;
        }
        if(advicePriority.Length>0&&(j.Kind==advicePriority||j is {Kind:"travel",Mode:"farm_work"}&&advicePriority is "water" or "harvest"
            ||advicePriority=="greenhouse"&&(j.Destination=="Greenhouse"||j.Map=="Greenhouse")
            ||advicePriority=="desert"&&(j.Kind=="transport"&&j.Mode=="desert"||IsDesertMap(j.Map)&&j.Kind is "forage" or "fish" or "festival_visit")
            ||advicePriority=="skull_mine"&&(j.Kind=="transport"&&j.Mode=="desert"||j.Kind=="mine"&&(j.Mode=="skull"||j.Destination=="SkullCave"||Game1.currentLocation is MineShaft {mineLevel:>120}))
            ||advicePriority=="volcano"&&j.Kind=="transport"&&j.Mode=="island"
            ||advicePriority=="island"&&(j.Kind=="transport"&&j.Mode=="island"||IsIslandMap(j.Map)&&j.Kind is "water" or "harvest" or "forage" or "fish"||j.Kind=="travel"&&j.Destination=="IslandWest")))score+=60;
        return score;
    }

    private static int FindPlantableSeedSlot(GameLocation location) {
        for(int i=0;i<Game1.player.Items.Count;i++) {
            if(Game1.player.Items[i] is not StardewValley.Object {Category:-74} seed)continue;
            if(location.SeedsIgnoreSeasonsHere()||Crop.TryGetData(seed.ItemId,out var data)&&data.Seasons.Contains(Game1.season))return i;
        }
        return -1;
    }

    private Job? FindRefill(GameLocation location,int slot) {
        if(!Available(new("refill",Map()))||!Available(new("refill_walk",Map())))return null;
        string map=location.NameOrUniqueName;
        int bCount=location.buildings.Count;
        if(!waterSourceCache.TryGetValue(map,out var cached)||cached.Day!=day||cached.Buildings!=bCount) {
            var layer=location.Map.Layers[0];var sources=new List<Point>();
            for(int y=0;y<layer.LayerHeight;y++)for(int x=0;x<layer.LayerWidth;x++)if(location.CanRefillWateringCanOnTile(x,y))sources.Add(new(x,y));
            cached=(day,bCount,sources.ToArray());waterSourceCache[map]=cached;
        }
        foreach(var p in cached.Sources.OrderBy(Distance).Take(16)) {
            if(Math.Abs(Game1.player.TilePoint.X-p.X)+Math.Abs(Game1.player.TilePoint.Y-p.Y)<=1)return new("refill",map,p,slot);
            foreach(var side in Sides) {
                var stand=p+side;
                if(PlayerExecutor.Passable(location,stand)&&PlayerExecutor.PreviewPath(location,stand)?.Count>0)return new("refill_walk",map,stand);
            }
        }
        retryAfter[("refill",map,default,"","","")]=DateTime.UtcNow.AddSeconds(25);return null;
    }

    private Point[] FindTillableFarmTiles(GameLocation location,Point[] existingCrops,int maxCount) {
        var candidates=new List<(int X,int Y)>();
        var seeds=new HashSet<Point>();
        string map=location.NameOrUniqueName;
        if(hostWorkZones.Any(z=>z.Map==map)) {
            foreach(var z in hostWorkZones.Where(z=>z.Map==map))
                for(int y=z.Y;y<z.Y+z.Height;y++)for(int x=z.X;x<z.X+z.Width;x++)seeds.Add(new(x,y));
        } else {
            foreach(var c in existingCrops)foreach(var s in Sides)seeds.Add(c+s);
        }
        foreach(var pt in seeds) {
            if(!location.isTileOnMap(pt)||location.objects.ContainsKey(pt.ToVector2())||location.terrainFeatures.ContainsKey(pt.ToVector2()))continue;
            if(!PlayerExecutor.Passable(location,pt)||TileClaimedOrCrowded(map,pt))continue;
            if(location.doesTileHaveProperty(pt.X,pt.Y,"Diggable","Back")==null)continue;
            candidates.Add((pt.X,pt.Y));
            if(candidates.Count>=36)break;
        }
        return CoopCluster.SelectBatch((Game1.player.TilePoint.X,Game1.player.TilePoint.Y),candidates,maxCount).Select(p=>new Point(p.X,p.Y)).ToArray();
    }

    private (string MachineId,string ItemId)? FindLoadableMachine(GameLocation location) {
        var farmer=Game1.player;
        var food=FoodToKeep();
        int freeSlots=FreeSlots();
        var bagItems=farmer.Items.OfType<StardewValley.Object>().Where(o=>!KeepInBag(o,food,freeSlots)).ToArray();
        if(bagItems.Length==0)return null;
        foreach(var pair in location.objects.Pairs.OrderBy(p=>Distance(p.Key.ToPoint()))) {
            var machine=pair.Value;
            if(machine.GetMachineData()==null||machine.heldObject.Value!=null||TileClaimedOrCrowded(location.NameOrUniqueName,pair.Key.ToPoint()))continue;
            foreach(var item in bagItems) {
                try{PlayerExecutor.MachineConsumption(farmer,machine,item);return (machine.QualifiedItemId,item.QualifiedItemId);}
                catch(InvalidOperationException){}
            }
        }
        return null;
    }

    private bool WorkStillAllowed(Point tile) {
        if(!running||!OwnsGuest()||job is not {} target||target.Map!=Map())return false;
        if(target.Kind=="mine_nodes")return perms.AllowMining&&!TileClaimedByTeammate(target.Map,tile)&&
            Game1.currentLocation.objects.TryGetValue(tile.ToVector2(),out var ore)&&(ore.IsBreakableStone()||ResourceRules.Nodes.ContainsKey(ore.ItemId));
        if(TileClaimedOrCrowded(target.Map,tile))return false;
        if(target.Kind=="forage")return FreeSlots()>0&&Game1.currentLocation.objects.TryGetValue(tile.ToVector2(),out var item)&&Forage(item);
        if(target.Kind=="clear_light")return perms.AllowLightClearance&&Game1.currentLocation.objects.TryGetValue(tile.ToVector2(),out var w)&&w.IsWeeds();
        if(target.Kind=="clear_twig")return perms.AllowLightClearance&&Game1.currentLocation.objects.TryGetValue(tile.ToVector2(),out var tw)&&tw.IsTwig();
        if(target.Kind=="clear_stone")return perms.AllowLightClearance&&Game1.currentLocation.objects.TryGetValue(tile.ToVector2(),out var st)&&st.BaseName=="Stone";
        if(target.Kind=="clear_tree")return CoopPermissionGuard.AllowsJob(perms,target.Kind,target.Map,hostWorkZones,tile.X,tile.Y)&&
            ClearableWildTree(Game1.currentLocation,tile.ToVector2(),Game1.currentLocation.terrainFeatures.GetValueOrDefault(tile.ToVector2()));
        if(target.Kind=="clear_dead")return perms.AllowLightClearance&&Game1.currentLocation.terrainFeatures.TryGetValue(tile.ToVector2(),out var df)&&df is HoeDirt {crop.dead.Value:true};
        if(target.Kind=="till")return perms.AllowPlanting&&!Game1.currentLocation.terrainFeatures.ContainsKey(tile.ToVector2())&&!Game1.currentLocation.objects.ContainsKey(tile.ToVector2());
        if(target.Kind=="fertilize")return perms.AllowPlanting&&Game1.currentLocation.terrainFeatures.TryGetValue(tile.ToVector2(),out var ff)&&ff is HoeDirt {crop:null};
        if(target.Kind=="plant")return perms.AllowPlanting&&Game1.currentLocation.terrainFeatures.TryGetValue(tile.ToVector2(),out var pf)&&pf is HoeDirt {crop:null}&&!Game1.currentLocation.objects.ContainsKey(tile.ToVector2());
        return Game1.currentLocation.terrainFeatures.TryGetValue(tile.ToVector2(),out var feature)&&feature is HoeDirt soil&&
            (target.Kind=="water"?perms.AllowWater&&CanUseWateringCan(target.Slot)&&Dry(soil):target.Kind=="harvest"&&perms.AllowHarvest&&RoomForProduce()&&Ripe(soil,ToolSlot(ToolKind.Scythe)>=0));
    }

    private static bool CanUseWateringCan(int slot)=>slot>=0&&slot<Game1.player.Items.Count&&Game1.player.Items[slot] is WateringCan { WaterLeft:>0 };

    private void RotateBudget() {
        if(session is not {} binding)return;
        string path=Path.Combine(helper.DirectoryPath,"data","farmhand","usage",$"{binding.Farm}-{binding.Host}-{binding.Guest.UniqueMultiplayerID}",$"{day}.json");
        guestBudget=ModelRequestBudget.ForFarmhand(path,config.CoopModelTokenBudgetPerDay,config.CoopMaxModelCallsPerDay);
        budgetReached=false;
    }

    private string? TracePath()=>config.CoopTrace&&session is {} b
        ?Path.Combine(helper.DirectoryPath,"data","farmhand","traces",$"{b.Farm}-{b.Guest.UniqueMultiplayerID}",$"day-{day}.jsonl")
        :null;

    private void PruneDrainingTasks()=>drainingTasks.RemoveAll(t=>t.IsCompleted);
    private bool HasDrainingTasks(){PruneDrainingTasks();return drainingTasks.Count>0;}
    private string ModelKeyFile()=>Path.Combine(helper.DirectoryPath,config.ApiKeyFile);
    private bool CanCallModel(string keyFile)=>config.CoopUseModel&&!budgetReached&&config.CoopMaxModelCallsPerDay>=0&&guestBudget!=null&&File.Exists(keyFile)&&!HasDrainingTasks();

    private void LogModelOutcome(string purpose,int? input,int? cacheHit,bool budgetHit,string? error) {
        budgetReached|=budgetHit;
        if(!string.IsNullOrEmpty(error)&&error!="cancelled") {
            lastModelError=error;
            monitor.Log($"联机模型 {purpose} 未采用：{error}（已回退本地规则）",error is "no_tool_calls"?LogLevel.Trace:LogLevel.Warn);
        } else if(string.IsNullOrEmpty(error)) {
            lastModelError="";
        }
        if(input is {} tokens) {
            monitor.Log($"联机模型 {purpose}：输入 {tokens}，缓存命中 {cacheHit?.ToString()??"未知"}。",LogLevel.Trace);
            string reqId="coop-"+Guid.NewGuid().ToString("N")[..12];
            EmitBridgeEvent("usage",$"模型 {purpose} 调用：输入 {tokens}",new Dictionary<string,object?> {
                ["request_id"]=reqId,["purpose"]=purpose,["model"]=config.Model,["input_tokens"]=tokens,["output_tokens"]=(int?)null,["cache_read_tokens"]=cacheHit
            },reqId,config.Model,tokens,cacheHit,day);
        }
    }

    private bool CanFishNow(string map)=>map!="SkullCave"&&perms.AllowFishing&&RoomForToolTrip("fish",map)&&HasFishingRod()&&
        Game1.player.Stamina>30&&Game1.player.health>=30&&Game1.timeOfDay<CoopOvernightPolicy.FishingStopTime-30;

    private (string[] Locations,CoopLegendaryFish[] Eligible) GuestFishingOptions(Job? fish) {
        if(fish==null)return (Array.Empty<string>(),Array.Empty<CoopLegendaryFish>());
        bool inValley=!IsDesertMap(fish.Map)&&!IsIslandMap(fish.Map);
        var locations=(inValley?new[]{"ForestRiver","ForestLake","Mountain","Beach","Town"}:new[]{fish.Map}).Where(spot=>{
            var (map,area)=CoopToolCatalog.FishingSpot(spot);
            return LocationAllowed(map)&&Game1.getLocationFromName(map)?.canFishHere()==true&&Available(fish with{Destination=map,Area=area});
        }).ToArray();
        var eligible=inValley?FishingRules.EligibleLegendaryFish()
            .Where(f=>Available(fish with{Destination=f.Location,Area="",Item=f.Id})).ToArray():Array.Empty<CoopLegendaryFish>();
        return (locations,eligible);
    }

    private Job? Choose(List<Job> options,CoopToolContext toolCtx,Farmer host,string map,string? activity=null,
        string[]? fishingLocations=null,CoopLegendaryFish[]? eligibleLegendary=null) {
        string adviceText=CurrentAdvice();
        var fallback=(Game1.player.Stamina<=25||Game1.player.health<Game1.player.maxHealth*70/100?options.FirstOrDefault(j=>j.Kind=="eat"):null)??
            options.FirstOrDefault(j=>j.Kind is not ("eat" or "upgrade_gear")&&Available(j));
        var gear=options.FirstOrDefault(j=>j.Kind=="upgrade_gear");
        if(Game1.currentLocation is MineShaft&&fallback!=null) {
            ForgetThought();
            return fallback;
        }
        var basis=new CoopDecisionBasis(day,map,CoopOvernightPolicy.ShouldStartReturning(Game1.timeOfDay,AnyHumanSleeping(),config.CoopCurfewTime),AnyHumanSleeping(),!RoomForProduce(),Game1.player.Stamina<=25,perms.Fingerprint(),goal,adviceText+activity,gear==null?"":$"{gear.Mode}:{gear.Item}");
        fishingLocations??=Array.Empty<string>();
        eligibleLegendary??=Array.Empty<CoopLegendaryFish>();
        if(thought is {} active) {
            if(!config.CoopUseModel||!active.Basis.Matches(basis)){ForgetThought();nextModel=default;return config.CoopUseModel?null:fallback;}
            if(!active.Reply.IsCompleted)return null;
            thought=null;modelCancellation?.Dispose();modelCancellation=null;
            var reply=active.Reply.GetAwaiter().GetResult();
            LogModelOutcome("规划",reply.Input,reply.CacheHit,reply.BudgetReached,reply.Error);
            if(!greetPending&&chatReply==null&&DateTime.UtcNow>=nextSpeech&&!string.IsNullOrEmpty(reply.Speech)){SayToHost(reply.Speech.Replace("*",""),terminal:true);BumpSpeech();}
            foreach(var call in reply.Calls) {
                if(activity!=null) {
                    if(call.Name=="play_along"&&call.Args.ValueKind==JsonValueKind.Object&&call.Args.TryGetProperty("action",out var pick)&&pick.ValueKind==JsonValueKind.String&&options.FirstOrDefault(j=>j.Kind==pick.GetString()) is {} choice) {
                        playChoice=choice.Kind;monitor.Log($"{Game1.player.Name} 模型决策：play_along → {choice.Kind}",LogLevel.Info);return choice;
                    }
                    continue;
                }
                if(call.Name=="coop.fish") {
                    if(options.FirstOrDefault(o=>o.Kind=="fish") is {} fish&&
                        CoopToolCatalog.ResolveFishingCall(call.Args,fishingLocations,eligibleLegendary,1,8) is {} target) {
                        monitor.Log($"{Game1.player.Name} 模型决策：coop.fish → {target.Map}{target.Area} ({target.Casts}) {target.Item}".TrimEnd(),LogLevel.Info);
                        return fish with{Destination=target.Map,Area=target.Area,Count=target.Casts,Item=target.Item};
                    }
                    continue;
                }
                var check=CoopToolCatalog.ValidateCall(call.Name,call.Args,perms);
                if(!check.Ok){monitor.Log($"联机模型工具调用被拒绝：{call.Name} ({check.Error})",LogLevel.Warn);continue;}
                if(call.Name=="coop.wait") {
                    if(fallback!=null)continue;
                    int sec=Math.Clamp(AgentToolRegistry.Number(call.Args,"seconds",15),5,60);
                    monitor.Log($"{Game1.player.Name} 模型决策：coop.wait ({sec}s)",LogLevel.Info);
                    waitUntil=DateTime.UtcNow.AddSeconds(sec);return null;
                }
                if(ResolveModelCall(call,options,map) is {} resolved&&Available(resolved)) {
                    monitor.Log($"{Game1.player.Name} 模型决策：{call.Name} → {resolved.Kind} {resolved.Destination}".TrimEnd(),LogLevel.Info);
                    return resolved;
                }
            }
            nextModel=DateTime.UtcNow.AddSeconds(20);
            return fallback;
        }
        var keyFile=ModelKeyFile();
        if(fallback?.Kind=="withdraw_snack"||!CanCallModel(keyFile)||options.All(j=>j.Kind is "travel" or "refill_walk" or "withdraw_can" or "withdraw_snack"))return fallback;
        if(chatReply!=null||chatInbox.Count>0||DateTime.UtcNow<nextModel)return null;
        if(config.CoopChat&&guestBudget is {} budget) {
            var quota=budget.ReadSnapshot();
            if(quota.Limit!=int.MaxValue&&quota.Limit-quota.Requests<=Math.Min(2,quota.Limit))return fallback;
        }
        nextModel=DateTime.UtcNow.AddSeconds(8);
        var tools=activity==null?CoopToolCatalog.BuildTools(perms,toolCtx with{CanFish=fishingLocations.Length>0||eligibleLegendary.Length>0},
            fishingLocations,eligibleLegendary):new object[]{
            new{type="function",function=new{name="play_along",description="你和真人一起玩。看房主手中的工具、动作、周围可做的事和聊天，自己选一个合适的参与方式；hang_out 是陪着走或在旁边玩，不必逐项问房主。",parameters=new{type="object",properties=new{action=new{type="string",@enum=options.Select(j=>j.Kind).Distinct().ToArray()}},required=new[]{"action"}}}},
            new{type="function",function=new{name="coop.say",description="可选：顺手和房主聊一句简短自然的话（<=60字），不说话时无需调用。",parameters=new{type="object",properties=new{text=new{type="string"}},required=new[]{"text"}}}}
        };
        string? hostMap=host.currentLocation?.NameOrUniqueName;
        var (farm_dry_crops,farm_ripe_crops)=CoopHostDirector.FarmCropWorkload(Game1.getFarm());
        var seen=new {
            goal=FarmhandPrompt.Short(goal,280),
            self=Game1.player.Name,
            sisters=Game1.getOnlineFarmers().Where(p=>p!=Game1.player&&p!=host).Select(p=>new{
                name=p.Name,map=p.currentLocation?.NameOrUniqueName,tool=p.CurrentTool?.DisplayName,using_tool=p.UsingTool
            }).ToArray(),
            persona_bias=FarmhandPrompt.PersonaBias(config.CoopPersona,config.CoopPersonaBias),
            advice=FarmhandPrompt.Short(adviceText,180),
            verified_notes=journal?.Recall(goal+" "+adviceText,day,planning:true)
                .Where(n=>n.Kind!="promise"||day-n.Day<=2&&FarmhandPrompt.PromiseDue(n,day)).ToArray(),
            day,season=Game1.currentSeason,day_of_month=Game1.dayOfMonth,weekday=Game1.shortDayNameFromDayOfSeason(Game1.dayOfMonth),
            time=Game1.timeOfDay,map,raining=Game1.currentLocation.IsRainingHere(),
            farm_dry_crops,farm_ripe_crops,
            weather=Game1.isLightning?"storm":Game1.isRaining?"rain":Game1.isSnowing?"snow":"sunny",
            gold=Game1.player.Money,fishing_level=Game1.player.FishingLevel,mining_level=Game1.player.MiningLevel,
            available_gear_upgrade=gear==null?null:new{kind=gear.Target is GearToolPreparation?"tool":gear.Mode,
                shop=gear.Destination,item=gear.Item,cost=gear.Param,target_slots=gear.Mode=="backpack"?24:(int?)null},
            eligible_legendary_fish=eligibleLegendary,
            mine_lowest_level=MineShaft.lowestLevelReached,has_fishing_rod=HasFishingRod(),has_weapon=HasWeapon(),
            stamina=(int)Game1.player.Stamina,max_stamina=(int)Game1.player.MaxStamina,
            health=Game1.player.health,free_slots=FreeSlots(),
            separate_wallets=Game1.player.useSeparateWallets,
            host=new{map=FarmhandPrompt.Short(hostMap,64),same_map=hostMap==map,activity=activity??(host.UsingTool?host.CurrentTool switch{
                    FishingRod=>"fishing",WateringCan=>"watering",Pickaxe=>"mining_or_clearing",Hoe=>"tilling",Axe=>"chopping",_=>"using_tool"
                }:host.isMoving()?"walking":"idle"),
                tool=host.CurrentTool?.DisplayName,using_tool=host.UsingTool,tile=new[]{host.TilePoint.X,host.TilePoint.Y}},
            recent_chat=conversation.TakeLast(6).ToArray(),my_recent_replies=recentSelf.ToArray(),due_promises=duePromises.Select(p=>p.Text).ToArray(),
            available=options.Select(j=>new{j.Kind,j.Mode,Destination=j.Kind=="fish"?null:j.Destination,
                locations=j.Kind=="fish"?fishingLocations.Concat(eligibleLegendary.Select(f=>f.Location)).Distinct().ToArray():null,
                batch=j.Batch?.Length??1,item=j.Kind=="eat"?Game1.player.Items[j.Slot]?.DisplayName:null}).ToArray()
        };
        modelCancellation=new();
        thought=new(FarmhandPlanner.ChooseTool(keyFile,config.Model,profilePrefix,seen,tools,guestBudget!,TracePath(),modelCancellation.Token,config.ModelApiMode),basis);
        return null;
    }

    private Job? ResolveModelCall(FarmhandPlanner.ToolCall call,List<Job> options,string currentMap) {
        string Str(string k)=>call.Args.ValueKind==JsonValueKind.Object&&call.Args.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        int Int(string k,int d)=>call.Args.ValueKind==JsonValueKind.Object&&call.Args.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out int n)?n:d;
        return call.Name switch {
            "coop.farm_work"=>ResolveFarmWork(Str("skill"),Str("map"),Int("batch_size",10),options,currentMap),
            "coop.refill_can"=>options.FirstOrDefault(o=>o.Kind is "refill" or "refill_walk"),
            "coop.explore" when Str("destination")=="Farm"=>options.FirstOrDefault(o=>o is {Kind:"travel",Destination:"Farm",Mode:"farm_work"}),
            "coop.explore"=>Str("destination") is {Length:>0} dest&&BaseOutdoorMaps.Contains(dest)&&!IsDesertMap(currentMap)&&!IsIslandMap(currentMap)&&!IsVolcanoMap(currentMap)&&currentMap!="SkullCave"&&LocationAllowed(dest)?new Job("explore",currentMap,Destination:dest):options.FirstOrDefault(o=>o.Kind=="explore"),
            "coop.deposit_items"=>options.FirstOrDefault(o=>o.Kind=="deposit"),
            "coop.bundle_donate"=>options.FirstOrDefault(o=>o.Kind=="bundle_donate"),
            "coop.order_donate"=>options.FirstOrDefault(o=>o.Kind=="order_donate"),
            "coop.ship_items"=>options.FirstOrDefault(o=>o.Kind=="ship"),
            "coop.animal_care"=>options.FirstOrDefault(o=>o.Kind=="animal_care"&&o.Mode==Str("mode"))??options.FirstOrDefault(o=>o.Kind=="animal_care"),
            "coop.machine_tend"=>Str("mode")=="load"?options.FirstOrDefault(o=>o.Kind=="machine_load"):options.FirstOrDefault(o=>o.Kind=="machine_collect"),
            "coop.mine" when IsDesertMap(currentMap)||currentMap=="SkullCave"=>options.FirstOrDefault(o=>o.Kind=="mine"&&o.Mode=="skull"),
            "coop.mine" when IsIslandMap(currentMap)||IsVolcanoMap(currentMap)=>null,
            "coop.mine" when options.FirstOrDefault(o=>o.Kind=="mine") is {} mine=>mine with{Param=Math.Clamp(Int("target_level",mine.Param),1,120)},
            "coop.volcano"=>options.FirstOrDefault(o=>o.Kind=="volcano")??options.FirstOrDefault(o=>o.Kind=="transport"&&o.Mode=="island"),
            "coop.festival"=>ResolveFestivalCall(Str("mode"),options,currentMap),
            "coop.upgrade_gear"=>options.FirstOrDefault(o=>o.Kind=="upgrade_gear"),
            "coop.procure"=>new Job("procure",currentMap,Destination:Str("shop"),Mode:Str("shop"),Count:Math.Clamp(Int("count",1),1,20),Param:Math.Clamp(Int("max_unit_price",100),1,2000),Item:Str("item")),
            "coop.eat"=>options.FirstOrDefault(o=>o.Kind=="eat"),
            _=>null
        };
    }

    private Job? ResolveFestivalCall(string mode,List<Job> options,string currentMap) {
        if(!perms.AllowFestival)return null;
        if(mode=="traditional") {
            if(TodayFestivalLocation() is not {} loc)return null;
            return currentMap==loc?new Job("festival",currentMap):new Job("travel",currentMap,Destination:loc,Mode:"festival_entry");
        }
        if(mode is "desert" or "desert_willy")return !IsDesertMap(currentMap)
            ?options.FirstOrDefault(o=>o.Kind=="transport"&&o.Mode=="desert")
            :new Job("festival_visit",currentMap,Destination:"DesertFestival",Mode:mode);
        string dest=mode switch{"night_market"=>"BeachNightMarket","trout"=>"Forest","squid"=>"Beach",_=>""};
        return dest.Length>0?new Job("festival_visit",currentMap,Destination:dest,Mode:mode):null;
    }

    private Job? ResolveFarmWork(string skill,string requestedMap,int batchSize,List<Job> options,string currentMap) {
        if(IsDesertMap(requestedMap)) {
            if(!IsDesertMap(currentMap))return options.FirstOrDefault(o=>o.Kind=="transport"&&o.Mode=="desert");
            requestedMap=currentMap;
        }
        if(IsIslandMap(requestedMap)&&!IsIslandMap(currentMap))return options.FirstOrDefault(o=>o.Kind=="transport"&&o.Mode=="island");
        if(!string.IsNullOrEmpty(requestedMap)&&requestedMap!=currentMap&&LocationAllowed(requestedMap))
            return new Job("travel",currentMap,Destination:requestedMap,Mode:skill=="forage"?"forage":"");
        var match=options.FirstOrDefault(o=>o.Kind==skill||skill=="clear_light"&&o.Kind is "clear_dead" or "clear_twig" or "clear_stone" or "clear_tree");
        if(match==null)return null;
        if(match.Batch is {Length:>0}&&batchSize<match.Batch.Length)
            return match with{Batch=match.Batch.Take(batchSize).ToArray()};
        return match;
    }

    private void ForgetThought() {
        if(thought is {} active&&!active.Reply.IsCompleted)drainingTasks.Add(active.Reply);
        thought=null;modelCancellation?.Cancel();modelCancellation?.Dispose();modelCancellation=null;
    }

    private bool Available(Job target) {
        var now=DateTime.UtcNow;
        if(retryAfter.TryGetValue(JobKey(target),out var at)&&now<at)return false;
        if(target.Kind is "clear_dead" or "clear_light" or "clear_twig" or "clear_stone" or "clear_tree"&&
            retryAfter.TryGetValue((target.Kind,target.Map,default,"","",""),out var kindAt)&&now<kindAt)return false;
        // A failed approach cools down the activity that would use that route, too.
        return target.Kind is not ("fish" or "mine")||target.Map==target.Destination||
            !retryAfter.TryGetValue(JobKey(new("travel",target.Map,Destination:target.Destination)),out var routeRetry)||now>=routeRetry;
    }
    private static (string,string,Point,string,string,string) JobKey(Job target)=>(target.Kind,target.Map,target.Kind is "refill" or "refill_walk" or "deposit" or "bundle_donate" or "order_donate" or "ship" or "fish" or "mine" or "volcano" or "volcano_leave" or "animal_care" or "machine_collect" or "transport"?default:target.Tile,target.Destination,target.Mode,target.Area);

    private void Dispatch(Job target,bool stashAttempted=false) {
        if(!running||!OwnsGuest()||executor.Busy||storageTransferring||target.Map!=Map()||!Available(target))return;
        if(target.Kind=="harvest"&&!perms.AllowHarvest)return;
        if(target.Kind=="deposit"){BeginStorageDeposit();return;}
        if(target.Kind=="withdraw_can"){BeginWithdrawWateringCan();return;}
        if(target.Kind=="withdraw_snack"){BeginStorageTransfer(target.Kind,target.Destination,target.Tile);return;}
        if(target.Target is GearToolPreparation {Chest:{} chest}) {
            pendingToolTrip=(target,stashAttempted);
            BeginStorageTransfer("withdraw_gear","Farm",chest);
            return;
        }
        if(target.Kind=="mine"&&Game1.currentLocation is not MineShaft&&perms.AllowStorage&&perms.AllowAutoEat&&FindFoodSlot()==null&&
            FindChestWithSnacks() is {} snacks) {
            string snackMap=snacks.Location.NameOrUniqueName;
            if(Available(new("withdraw_snack",target.Map,snacks.Tile,Destination:snackMap))) {
                pendingToolTrip=(target with{Map=snackMap},stashAttempted);
                BeginStorageTransfer("withdraw_snack",snackMap,snacks.Tile);
                return;
            }
        }
        if(PrepareJobTools(target,stashAttempted))return;
        var kind=JobSlotTool(target.Kind);
        if(kind!=ToolKind.Other)target=target with{Slot=ToolSlot(kind)};
        if(target.Kind=="water"&&Game1.player.Items[target.Slot] is WateringCan canToFill) {
            if(canToFill.WaterLeft==0) {
                if(FindRefill(Game1.currentLocation,target.Slot) is {} refill)Dispatch(refill with{WithHost=target.WithHost});
                return;
            }
            if(target.Batch is {} batch&&batch.Length>canToFill.WaterLeft)target=target with{Batch=batch.Take(canToFill.WaterLeft).ToArray()};
        }
        job=target;
        try {
            PrepareFind(target);
            switch(target.Kind) {
                case "bundle_donate":
                    executor.Start("player.bundle",JsonSerializer.SerializeToElement(new{bundle=target.Param,budget=0,keep_gold=Game1.player.Money}));break;
                case "order_donate":
                    executor.Start("player.order_donate",JsonSerializer.SerializeToElement(new{order=target.Item,dropbox=target.Mode}));break;
                case "travel":case "travel_home":case "explore":
                    if(target.Kind=="explore")exploreCursor++;
                    executor.Start("player.travel",JsonSerializer.SerializeToElement(new{location=target.Destination}));break;
                case "read_mail":
                    executor.Start("player.read_mail",JsonSerializer.SerializeToElement(new{count=1}));break;
                case "transport": {
                    var eval=CoopSpendPolicy.Evaluate(perms,dayGoldSpent,target.Param,Game1.player.Money,Game1.player.useSeparateWallets);
                    if(!eval.Ok)throw new InvalidOperationException(eval.Reason);
                    int keepGold=Game1.player.useSeparateWallets?eval.KeepGold:0;
                    executor.Start("player.transport",JsonSerializer.SerializeToElement(new{route=target.Mode,budget=eval.Budget,keep_gold=keepGold}));break;
                }
                case "sleep":
                    executor.Start("player.sleep",JsonSerializer.SerializeToElement(new{}));break;
                case "eat":case "birthday_eat":
                    executor.Start("player.eat",JsonSerializer.SerializeToElement(new{slot=target.Slot}));break;
                case "company_walk":case "refill_walk":case "birthday_seat":
                    executor.Start("player.move",JsonSerializer.SerializeToElement(new{x=target.Tile.X,y=target.Tile.Y}));break;
                case "refill":
                    if(target.Slot<0||target.Slot>=Game1.player.Items.Count||Game1.player.Items[target.Slot] is not WateringCan can||!Game1.currentLocation.CanRefillWateringCanOnTile(target.Tile.X,target.Tile.Y))
                        throw new InvalidOperationException("refill_target_changed");
                    waterBefore=can.WaterLeft;
                    executor.Start("player.use_tool",JsonSerializer.SerializeToElement(new{x=target.Tile.X,y=target.Tile.Y,slot=target.Slot}));break;
                case "water":case "harvest":case "forage":case "clear_dead":case "clear_light":case "clear_twig":case "clear_stone":case "plant":case "till":case "fertilize": {
                    var tiles=target.Batch is {Length:>0}?target.Batch:new[]{target.Tile};
                    BroadcastClaims(target.Map,tiles,acquire:true);
                    string workSkill=target.Kind is "clear_light" or "clear_twig" or "clear_stone"?"clear":target.Kind;
                    var tileArgs=tiles.Select(p=>new{x=p.X,y=p.Y}).ToArray();
                    executor.Start("player.work",JsonSerializer.SerializeToElement(new{skill=workSkill,slot=target.Slot,reserve_stamina=12,tiles=tileArgs}));break;
                }
                case "clear_tree": {
                    var tiles=target.Batch!;
                    BroadcastClaims(target.Map,tiles,acquire:true);
                    var location=Game1.currentLocation;
                    executor.Start("player.work",JsonSerializer.SerializeToElement(new{skill="clear",slot=target.Slot,reserve_stamina=25,
                        tiles=tiles.Select(p=>new{x=p.X,y=p.Y}),
                        steps=tiles.Select(p=>new{skill=location.terrainFeatures.GetValueOrDefault(p.ToVector2()) is Tree {growthStage.Value:>=5}?"chop":"prune",slot=target.Slot})}));
                    break;
                }
                case "animal_care":
                    executor.Start("player.care",JsonSerializer.SerializeToElement(new{mode=target.Mode,count=0}));break;
                case "machine_collect":
                    executor.Start("player.machine",JsonSerializer.SerializeToElement(new{mode="collect",location=target.Map,count=12}));break;
                case "machine_load":
                    executor.Start("player.machine",JsonSerializer.SerializeToElement(new{mode="load",location=target.Map,machine=target.Destination,item=target.Item,count=Math.Clamp(target.Count,1,12)}));break;
                case "ship": {
                    var manifest=BuildShipmentManifest();
                    if(manifest.Length==0)throw new InvalidOperationException("no_shippable_items");
                    if(IsDesertMap(target.Map)||IsIslandMap(target.Map)) {
                        job=new("travel",target.Map,Destination:"Farm");
                        executor.Start("player.travel",JsonSerializer.SerializeToElement(new{location="Farm"}));break;
                    }
                    executor.Start("player.ship_items",JsonSerializer.SerializeToElement(new{items=manifest}));break;
                }
                case "fish":
                    if(Map()!=target.Destination) {
                        var (skill,args)=FishingRules.ApproachFishingLocation(target.Destination)??throw new InvalidOperationException("sewer_entrance_missing");
                        executor.Start(skill,JsonSerializer.SerializeToElement(args));break;
                    }
                    fishBefore=NativeFishCount();
                    int casts=Math.Clamp(target.Count,1,8);
                    executor.Start("player.fish",target.Mode=="company"
                        ?JsonSerializer.SerializeToElement(new{count=1,reserve_stamina=20,near_x=target.Tile.X,near_y=target.Tile.Y})
                        :JsonSerializer.SerializeToElement(new{count=casts,reserve_stamina=20,fish_area=target.Area,item=target.Item}));break;
                case "volcano_leave":
                    executor.Start("player.volcano_step",JsonSerializer.SerializeToElement(new{mode="retreat"}));break;
                case "volcano":
                    if(Game1.currentLocation is VolcanoDungeon volcano) {
                        bool nearby=volcano.level.Value>0&&volcano.characters.OfType<StardewValley.Monsters.Monster>().Any(m=>!m.IsInvisible&&m.Health>0&&m is not StardewValley.Monsters.LavaLurk&&Vector2.DistanceSquared(m.Position,Game1.player.Position)<256*256);
                        if(nearby&&HasWeapon())executor.Start("player.combat",JsonSerializer.SerializeToElement(new{count=2,min_health=MineEvacuateHp()}));
                        else executor.Start("player.volcano_step",JsonSerializer.SerializeToElement(new{mode="advance"}));
                    } else executor.Start("player.volcano_step",JsonSerializer.SerializeToElement(new{mode="enter"}));
                    break;
                case "mine_leave":
                    executor.Start("player.mine_access",JsonSerializer.SerializeToElement(new{mode="leave"}));break;
                case "mine":
                    if((target.Mode=="skull"||target.Destination=="SkullCave")&&Game1.currentLocation is not MineShaft) {
                        executor.Start("player.mine_access",JsonSerializer.SerializeToElement(new{mode="skull"}));break;
                    }
                    if(Map()!="Mine"&&Game1.currentLocation is not MineShaft) {
                        job=new("travel",Map(),Destination:"Mine");
                        executor.Start("player.travel",JsonSerializer.SerializeToElement(new{location="Mine"}));break;
                    }
                    if(Game1.currentLocation is MineShaft shaft) {
                        if(FreeSlots()>0&&PlayerExecutor.TreasureChests(shaft).Any()) {
                            executor.Start("player.treasure",JsonSerializer.SerializeToElement(new{}));break;
                        }
                        string map=target.Map;
                        bool hasAnyMonster=Available(new("combat",map))&&shaft.characters.OfType<Monster>().Any(CanFightMonster);
                        bool nearbyMonster=hasAnyMonster&&shaft.characters.OfType<Monster>().Any(m=>CanFightMonster(m)&&Vector2.DistanceSquared(m.Position,Game1.player.Position)<256*256);
                        bool hasLadder=Available(new("mine_descend",map))&&HasMineLadder(shaft);
                        var oreNodes=Available(new("mine_nodes",map))?shaft.objects.Pairs.Where(p=>p.Value.IsBreakableStone()||ResourceRules.Nodes.ContainsKey(p.Value.ItemId))
                            .Select(p=>p.Key.ToPoint()).Where(p=>!TileUnreachable(map,p)&&!TileClaimedByTeammate(map,p)).ToArray():Array.Empty<Point>();
                        var separated=oreNodes.Where(p=>!OtherPlayerNear(map,p)).ToArray();
                        var targets=separated.Length>0?separated:oreNodes;
                        int pickSlot=Enumerable.Range(0,Game1.player.Items.Count).FirstOrDefault(i=>Game1.player.Items[i] is Pickaxe,-1);
                        string step=CoopMinePolicy.ChooseFloorStep(Game1.player.health,Game1.player.maxHealth,Game1.timeOfDay,FreeSlots(),
                            nearbyMonster||(!hasLadder&&targets.Length==0&&hasAnyMonster),hasLadder,targets.Length>0,HasWeapon(),pickSlot>=0);
                        if(step=="leave"){job=new("mine_leave",Map(),Destination:MineLeaveTarget());executor.Start("player.mine_access",JsonSerializer.SerializeToElement(new{mode="leave"}));}
                        else if(step=="combat")executor.Start("player.combat",JsonSerializer.SerializeToElement(new{count=2,min_health=MineEvacuateHp()}));
                        else if(step=="descend")executor.Start("player.mine_descend",JsonSerializer.SerializeToElement(new{}));
                        else {
                            var nodeBatch=CoopCluster.SelectBatch((Game1.player.TilePoint.X,Game1.player.TilePoint.Y),targets.Select(p=>(p.X,p.Y)).ToArray(),6).Select(p=>new Point(p.X,p.Y)).ToArray();
                            job=new("mine_nodes",Map(),nodeBatch[0],pickSlot,Batch:nodeBatch);
                            BroadcastClaims(map,nodeBatch,acquire:true);
                            executor.Start("player.work",JsonSerializer.SerializeToElement(new{skill="clear",slot=pickSlot,reserve_stamina=18,tiles=nodeBatch.Select(p=>new{x=p.X,y=p.Y}).ToArray()}));
                        }
                    } else {
                        int unlocked=(Math.Min(115,MineShaft.lowestLevelReached)/5)*5;
                        int floor=Math.Min(unlocked,target.Param>=5?(target.Param/5)*5:0);
                        executor.Start("player.mine_access",JsonSerializer.SerializeToElement(new{mode=floor>=5?"elevator":"enter",level=floor>=5?floor:1}));
                    }
                    break;
                case "festival":
                    executor.Start("player.festival",JsonSerializer.SerializeToElement(new{}));break;
                case "festival_visit":
                    if(Map()!=target.Destination) {
                        job=new("travel",Map(),Destination:target.Destination,Mode:target.Mode);
                        executor.Start("player.travel",JsonSerializer.SerializeToElement(new{location=target.Destination}));break;
                    }
                    executor.Start("player.festival_visit",JsonSerializer.SerializeToElement(new{activity=target.Mode,budget=0,keep_gold=Game1.player.Money,casts=6}));break;
                case "upgrade_gear":
                    if(target.Mode=="claim_tool")
                        executor.Start("player.service",JsonSerializer.SerializeToElement(new{location=target.Destination,service="claim_tool"}));
                    else if(target.Mode=="backpack")
                        executor.Start("player.upgrade_backpack",JsonSerializer.SerializeToElement(new{target_slots=24,budget=target.Param,keep_gold=GearReserve()}));
                    else if(target.Target is GearToolPreparation {Upgrade:var upgrade})
                        executor.Start("player.procure",JsonSerializer.SerializeToElement(new{location=target.Destination,shop="ClintUpgrade",item=target.Item,
                            count=1,max_unit_price=target.Param,budget=target.Param,keep_gold=GearReserve(),trade_item=upgrade.Bars,trade_budget=CoopGearUpgrades.BarsRequired}));
                    else
                        executor.Start("player.procure",JsonSerializer.SerializeToElement(new{location=target.Destination,shop="FishShop",item=target.Item,
                            count=1,max_unit_price=target.Param,budget=target.Param,keep_gold=GearReserve()}));
                    break;
                case "procure": {
                    int estCost=Math.Clamp(target.Count,1,20)*Math.Clamp(target.Param,1,2000);
                    var eval=CoopSpendPolicy.Evaluate(perms,dayGoldSpent,estCost,Game1.player.Money,Game1.player.useSeparateWallets);
                    if(!eval.Ok)throw new InvalidOperationException(eval.Reason);
                    string shopId=target.Mode=="ScienceHouse"?"Carpenter":target.Mode;
                    moneyBefore=Game1.player.Money;
                    int keepGold=Game1.player.useSeparateWallets?eval.KeepGold:0;
                    executor.Start("player.procure",JsonSerializer.SerializeToElement(new{location=target.Destination,shop=shopId,item=target.Item,count=target.Count,max_unit_price=target.Param,budget=eval.Budget,keep_gold=keepGold}));break;
                }
            }
            if(executor.Busy){if(job.Mode is not ("company" or "birthday" or "birthday_exit"))SharePlan(job.Kind);SendHeartbeat(force:true);}
        }catch(InvalidOperationException e){ReleaseActiveClaims();if(job!=null){Delay(job,e.Message);job=null;}if(target.Mode=="tool_return")pendingToolTrip=null;}
    }

    internal static bool HasMineLadder(MineShaft shaft) {
        var b=shaft.Map?.GetLayer("Buildings");
        if(b==null)return false;
        for(int y=0;y<b.LayerHeight;y++)for(int x=0;x<b.LayerWidth;x++) {
            if(shaft.getTileIndexAt(x,y,"Buildings") is 173 or 174)return true;
        }
        return false;
    }

    private void ResolveCompletedPromises(Job target) {
        if(journal==null)return;
        string[] keys=target.Kind switch {
            "water"=>IsIslandMap(target.Map)?new[]{"浇水","作物","姜岛"}:target.Map=="Greenhouse"?new[]{"温室","浇水"}:new[]{"浇水","作物"},
            "harvest"=>IsIslandMap(target.Map)?new[]{"收获","摘菜","姜岛"}:new[]{"收获","摘菜"},
            "forage"=>IsIslandMap(target.Map)?new[]{"采集","森林","海滩","姜岛"}:IsDesertMap(target.Map)?new[]{"采集","森林","海滩","沙漠"}:new[]{"采集","森林","海滩"},
            "clear_dead" or "clear_light" or "clear_twig" or "clear_stone" or "clear_tree"=>new[]{"清理","清障","杂草"},
            "plant" or "till" or "fertilize"=>new[]{"播种","种菜","翻土"},
            "animal_care"=>new[]{"动物","抚摸","喂鸡","挤奶"},
            "bundle_donate"=>new[]{"献祭","收集包","社区中心"},
            "order_donate"=>new[]{"特别订单","订单","布告栏"},
            "machine_collect" or "machine_load"=>new[]{"机器","熔炉","小桶"},
            "fish"=>IsIslandMap(target.Map)?new[]{"钓鱼","海边","姜岛"}:IsDesertMap(target.Map)?new[]{"钓鱼","海边","沙漠"}:new[]{"钓鱼","海边"},
            "transport"=>target.Mode=="island"?new[]{"姜岛"}:new[]{"沙漠"},
            "mine" or "mine_nodes"=>target.Mode=="skull"||Game1.currentLocation is MineShaft {mineLevel:>120}
                ?new[]{"挖矿","下矿","矿洞","骷髅洞穴","沙漠"}:new[]{"挖矿","下矿","矿洞"},
            "volcano"=>new[]{"火山","姜岛"},
            "festival" or "festival_visit"=>new[]{"节日"},
            "procure"=>new[]{"买","采购"},
            _=>Array.Empty<string>()
        };
        if(keys.Length>0&&journal.TryResolveMatchingPromise(day,keys))LoadPromises(false);
    }

    internal static int NativeFishCount()=>Game1.player.fishCaught.Pairs.Sum(p=>p.Value.Length>0?p.Value[0]:0);

    private void Finished(PlayerAction action) {
        ReleaseActiveClaims();
        if(storageTransferring) {
            if(action.status!="succeeded")FailStorageTransfer(action.error??action.status);
            return;
        }
        if(job is not {} target)return;
        job=null;
        if(target.Kind=="birthday_eat") {
            FinishBirthdayMeal(target.Item,action.status=="succeeded"?(string)target.Target!:null);
            SendHeartbeat(force:true);return;
        }
        if(target.Kind=="upgrade_gear") {
            if(gearShopMenu is {heldItem:null} menu&&ReferenceEquals(Game1.activeClickableMenu,menu)&&menu.readyToClose())
                menu.exitThisMenu();
            gearShopMenu=null;
            if(action.status!="succeeded"&&action.skill=="player.upgrade_backpack"&&PlayerExecutor.IsBackpackQuestion())
                ((DialogueBox)Game1.activeClickableMenu).closeDialogue();
        }
        if(target.Mode=="tool_return"&&action.status!="succeeded")pendingToolTrip=null;
        if(target.Kind=="fish"&&action.skill is "player.travel" or "player.move" or "player.interact") {
            if(FishingRules.FishingApproachSucceeded(target.Destination,action))job=target with{Map=Map()};
            else Delay(target,action.error??"fishing_arrival_not_observed");
            SendHeartbeat(force:true);return;
        }
        if(action.skill=="player.treasure") {
            if(action.status=="succeeded"&&Game1.currentLocation is MineShaft shaft)
                NoteFind(MineTreasureFind(shaft.mineLevel,priorBag),"矿洞宝箱",milestone:true);
        } else if(target.Kind is "mine" or "mine_nodes" or "mine_leave")
        {
            RecordMineFind(target.Kind=="mine_leave"&&action.status=="succeeded");
            if(target.Kind=="mine_leave"&&action.status=="succeeded") {
                foreach(var key in retryAfter.Keys.Where(k=>k.Map.StartsWith("UndergroundMine",StringComparison.Ordinal)).ToArray())retryAfter.Remove(key);
                foreach(var key in unreachableTiles.Keys.Where(k=>k.Map.StartsWith("UndergroundMine",StringComparison.Ordinal)).ToArray())unreachableTiles.Remove(key);
            }
        }
        if(action.status=="submitted"&&target.Kind=="sleep") {
            sleepMenu=Game1.activeClickableMenu as ReadyCheckDialog;
            sleepSubmitted=true;
            blockedReason="";
            monitor.Log("农场帮手已在自己的小屋提交原生就寝确认，等待联机结算。",LogLevel.Info);
            SendHeartbeat(force:true);return;
        }
        if(action.status!="succeeded") {
            // Preserve verified progress completed before cancellation or partial interruption.
            if(action.completed>0||target.Kind is "fish" or "transport")RecordCompletedWork(target,action);
            Delay(target,action.error??action.status,action);SendHeartbeat(force:true);return;
        }
        if(target.Kind is "sleep" or "travel_home")blockedReason="";
        if(target.Kind=="refill"&&(Game1.player.Items[target.Slot] is not WateringCan can||can.WaterLeft<=waterBefore)){Delay(target,"refill_not_observed");return;}
        if(target.Kind=="explore")exploreAfter=DateTime.UtcNow.AddSeconds(45);
        RecordCompletedWork(target,action);
        if(action.completed>0) {
            ResolveCompletedPromises(target);
            monitor.Log($"联机帮手完成 {target.Kind} ×{action.completed}，地图 {target.Map}。",LogLevel.Debug);
        }
        // An empty can triggers retreat above floor zero; finish exiting even when we reach the entrance floor.
        if(target.Kind=="volcano_leave"&&target.Mode!="birthday"&&Game1.currentLocation is VolcanoDungeon) {
            Dispatch(target with{Map=Map()});return;
        }
        SendHeartbeat(force:true);
    }

    private void RecordCompletedWork(Job target,PlayerAction action) {
        int completed=action.completed;
        switch(target.Kind) {
            case "water":dayWatered+=completed;break;
            case "harvest":dayHarvested+=completed;if(completed>0)RecordFind(target);break;
            case "forage":dayForaged+=completed;if(completed>0)RecordFind(target);break;
            case "clear_dead":case "clear_light":case "clear_twig":case "clear_stone":case "clear_tree":case "mine_nodes":dayCleared+=completed;break;
            case "animal_care":dayAnimals+=completed;break;
            case "machine_collect":case "machine_load":dayMachines+=completed;break;
            case "ship":dayShipped+=completed;break;
            case "bundle_donate":
                dayBundles+=Math.Max(1,completed);
                if(action.status=="succeeded"&&completed>0&&CoopHostDirector.BundleCompleted(target.Param))
                    NoteFind("我去社区中心交齐了一个收集包！","献祭完成",milestone:true);
                break;
            case "order_donate":
                dayOrderDonations+=Math.Max(1,completed);journal?.Note(day,"find","我去把特别订单需要的材料放进投递箱啦！","特别订单");break;
            case "fish": {
                int caught=Math.Max(0,NativeFishCount()-fishBefore);
                dayFished+=caught;
                bool withHost=target.Mode=="company"&&Host() is {} host&&
                    host.currentLocation?.NameOrUniqueName==target.Map&&Vector2.DistanceSquared(host.Tile,Game1.player.Tile)<=64;
                RecordFishFind(target.Map,caught,action,withHost);
                break;
            }
            case "festival":
                if(action.status!="succeeded")break;
                dayFestivals++;
                if(executor.LastFestivalSummary is {Length:>0} summary)NoteFind(summary,"节日结果",milestone:true);
                break;
            case "festival_visit":
                dayFestivals++;
                journal?.Note(day,"find","一起参加了节日活动！","节日");
                break;
            case "procure":case "upgrade_gear": {
                int spent=CoopDailySpendLedger.SumVerifiedGoldCost(action.effects);
                dayGoldSpent+=spent;
                if(spent>0)CoopDailySpendLedger.Save(SpendLedgerPath(),day,dayGoldSpent);
                monitor.Log($"联机帮手预算采购完成：{target.Item}，核验实花 {spent} 金（今日累计 {dayGoldSpent}/{perms.DailyGoldLimit} 金）。",LogLevel.Info);
                break;
            }
            case "transport": {
                int spent=CoopDailySpendLedger.SumVerifiedGoldCost(action.effects);
                dayGoldSpent+=spent;
                if(spent>0)CoopDailySpendLedger.Save(SpendLedgerPath(),day,dayGoldSpent);
                if(completed==0)break;
                if(target.Mode=="desert")journal?.Note(day,"find",$"坐巴士来到了{LocationLabel(target.Destination)}。","沙漠");
                else if(target.Mode=="island")journal?.Note(day,"find","坐船来到了姜岛。","姜岛");
                monitor.Log($"联机帮手到达 {target.Destination}，核验票价 {spent} 金（今日累计 {dayGoldSpent}/{perms.DailyGoldLimit} 金）。",LogLevel.Info);
                break;
            }
            default:return;
        }
    }

    private void Delay(Job target,string reason,PlayerAction? action=null) {
        if(reason is "exit_unreachable" or "no_path" or "path_stalled" or "protected_scythe_sweep_no_safe_stand" or "protected_scythe_sweep_changed"&&
            target.Kind is "clear_dead" or "clear_light" or "clear_twig" or "clear_stone" or "clear_tree" or "forage" or "harvest" or "water" or "mine_nodes") {
            if(action!=null) {
                foreach(var effect in JsonSerializer.SerializeToElement(action.effects).EnumerateArray())
                    if(effect.TryGetProperty("kind",out var kind)&&kind.GetString() is "work_failed_target" or "work_target_blocked") {
                        target=target with{Tile=new(effect.GetProperty("x").GetInt32(),effect.GetProperty("y").GetInt32())};
                        break;
                    }
            }
            var now=DateTime.UtcNow;
            unreachableTiles[(target.Map,target.Tile)]=now.AddMinutes(5);
            if(target.Kind is "clear_dead" or "clear_light" or "clear_twig" or "clear_stone" or "clear_tree" or "mine_nodes"&&
                unreachableTiles.Count(kv=>kv.Key.Map==target.Map&&kv.Value>now)>=(target.Kind=="mine_nodes"?3:2))
                retryAfter[(target.Kind,target.Map,default,"","","")]=now.AddMinutes(5);
        }
        if(target is {Kind:"travel",Mode:"company"}&&VisitingWithHost(target.Destination)&&waitingOutside!=target.Destination&&reason!="cancelled_by_controller") {
            waitingOutside=target.Destination;
            RespondToHost($"我还没进{LocationLabel(target.Destination)}，这会儿走不通。你不用等我。");
        }
        if(target.Kind=="transport"&&target.Mode=="island"&&reason is "route_access_denied" or "route_access_denied_check_opening_hours_or_friendship" or "native_transport_offer_unavailable_read_notice") {
            SendAlert("island_boat_closed","威利鱼店这会儿进不去，等开门了再坐船去姜岛吧。");
            retryAfter[JobKey(target)]=DateTime.UtcNow.AddSeconds(120);
            lastActionError=$"{target.Kind}:{reason}";
            return;
        }
        if(target.Kind=="transport"&&target.Mode=="desert"&&reason is "bus_driver_or_departure_unavailable" or "native_transport_offer_unavailable_read_notice") {
            SendAlert("desert_driver_away","我到巴士站看了一眼，潘姆这会儿不在岗，晚点再看能不能去沙漠吧。");
            retryAfter[JobKey(target)]=DateTime.UtcNow.AddSeconds(120);
            lastActionError=$"{target.Kind}:{reason}";
            return;
        }
        lastActionError=$"{target.Kind}:{reason}";
        bool overnight=target.Kind is "sleep" or "travel_home";
        if(overnight) {
            target=target with{Map=Map()};
            blockedReason=$"{target.Kind} ({target.Map} → {Home()}): {reason}";
        }
        bool floorCombat=target.Kind=="mine"&&action?.skill=="player.combat"&&reason is "combat_no_damage_change_tactics" or "combat_no_reachable_target";
        int? ladderRetry=CoopMinePolicy.LadderRetrySeconds(reason);
        var blocked=floorCombat?new("combat",Map()):ladderRetry.HasValue?new Job("mine_descend",target.Map):target;
        retryAfter[JobKey(blocked)]=DateTime.UtcNow.AddSeconds(ladderRetry??
            (floorCombat?90:target.Kind is "mine_leave" or "volcano_leave"?3:overnight||target.Kind=="travel"?6:15));
        monitor.Log($"联机帮手重选任务：{(overnight?blockedReason:$"{target.Kind} / {reason}")}",overnight?LogLevel.Warn:LogLevel.Debug);
    }

    private string ActivityLabel()=>EveningFishActive?(job?.Kind=="fish"?"陪你一起钓鱼":"去岸边一起钓鱼")
        :companyFishFrom.HasValue&&job==null?"等傍晚一起钓鱼"
        :job==null&&PlayTogether&&running&&!sleepSubmitted?"跟随陪玩中"
        :job==null&&walkingTogether&&running&&!sleepSubmitted?(announcedArrival?"在你身边":"去找你同行")
        :job?.Kind=="transport"&&job.Mode=="island"?"坐船去姜岛"
        :JobLabel(job?.Kind);

    private static string JobLabel(string? kind)=>kind switch {
        "water"=>"批量浇水","harvest"=>"批量收获","forage"=>"批量采集","refill" or "refill_walk"=>"水壶补水",
        "clear_dead" or "clear_light" or "clear_twig" or "clear_stone" or "clear_tree"=>"轻度清障","plant" or "till" or "fertilize"=>"协作播种","deposit"=>"存入共享箱","withdraw_can"=>"取回水壶","withdraw_snack"=>"从共享箱拿零食",
        "ship"=>"出货箱出货","animal_care"=>"照料动物","machine_collect"=>"收取机器","machine_load"=>"机器投料","fish"=>"钓鱼","mine" or "mine_nodes"=>"矿洞探索",
        "bundle_donate"=>"社区中心献祭","order_donate"=>"提交特别订单","volcano"=>"火山地牢探险","volcano_leave"=>"撤离火山",
        "festival" or "festival_visit"=>"参加节日","procure"=>"预算采购","upgrade_gear"=>"升级装备","withdraw_gear"=>"取回待升级工具和金属锭",
        "company_walk"=>"陪房主散步","transport"=>"坐巴士出行",
        "eat"=>"进食回体","explore"=>"外出采集","travel" or "travel_home"=>"赶路","sleep"=>"回屋休息",_=>"待安排"
    };
}
