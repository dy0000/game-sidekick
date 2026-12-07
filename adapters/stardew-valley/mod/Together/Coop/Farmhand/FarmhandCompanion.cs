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
    private int fishBefore,moneyBefore;

    internal PlayerExecutor? ActiveExecutor=>OwnsGuest()&&executor.Busy?executor:null;
    internal bool OwnsInput()=>OwnsGuest()&&executor.Busy&&Game1.activeClickableMenu==null;
    internal bool IsActiveGuest=>GuestWorld()&&CoopRoleRouter.Resolve(Context.IsWorldReady,Context.IsMultiplayer,Context.IsSplitScreen,Context.IsMainPlayer,config.CoopMode,config.CoopFarmhand)==CoopSessionRole.CoopFarmhand;
    internal bool IsRunning=>running;
    internal string CurrentGoal=>goal;
    internal int DayWateredCount=>dayWatered;
    internal int DayFishedCount=>dayFished;
    internal int DayClearedCount=>dayCleared;
    internal int DayGoldSpentCount=>dayGoldSpent;
    internal int DayFestivalsCount=>dayFestivals;
    internal string ActiveJobKind=>job?.Kind??"";
    internal string[] CapabilityList()=>CoopProtocol.CapabilitiesFor(perms);
    internal object[] CurrentAuthorizedToolSpecs()=>Context.IsWorldReady?CoopToolCatalog.BuildTools(perms):Array.Empty<object>();
    private readonly CoopEventRing? eventRing;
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
    internal void SetPersonaFromUi(string name) {
        bool leaveSharedMemory=config.CoopSharedMemory&&config.CoopPersona?.Trim()!=name;
        config.CoopPersona=name;config.CoopPersonaRole="";config.CoopPersonaStyle="";config.CoopPersonaPrompt="";config.CoopPersonaBias="";
        if(leaveSharedMemory)config.CoopSharedMemory=false;
        persona=FarmhandPrompt.ResolveProfile(config.CoopPersona,config.CoopPersonaRole,config.CoopPersonaStyle,config.CoopPersonaPrompt);
        profilePrefix=FarmhandPrompt.ProfilePrefix(persona,config.CoopPersona,config.CoopPersonaPrompt);
        SaveConfig(nameof(Config.CoopPersona),nameof(Config.CoopPersonaRole),nameof(Config.CoopPersonaStyle),nameof(Config.CoopPersonaPrompt),nameof(Config.CoopPersonaBias),nameof(Config.CoopSharedMemory));
        if(leaveSharedMemory&&running&&session is {} binding){CancelChat();OpenJournal(binding);}
        ForgetThought();SendHello();SendHeartbeat(force:true);
    }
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

    private void SetGoal(string? text) {
        if(string.IsNullOrWhiteSpace(text)||text.Length>500)return;
        goal=text.Trim();ForgetThought();nextDecision=default;Announce("农场帮手目标已更新："+goal);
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
            willyPole&&FarmerCapabilities.WillyPoleEventAvailable(Game1.getLocationFromName("Beach"))?new Job("travel",map,Destination:map=="Beach"?"Town":"Beach",Mode:"willy_pole"):null;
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
}
