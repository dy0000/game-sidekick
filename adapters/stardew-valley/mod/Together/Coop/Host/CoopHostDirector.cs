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
    private readonly IModHelper helper;
    private readonly IMonitor monitor;
    private readonly string modId;
    private readonly Config config;
    private readonly FarmhandHost host;
    private static CoopHostDirector? recorder;
    private CoopFarmBlueprint plan=new();
    private string? root,dayDir;
    private int day,savedDay,snapshotDay;
    private bool morning;
    private DateTime nextDecision,nextMenu;
    private readonly Dictionary<long,bool> greeted=new();
    private readonly HashSet<string> cartChecks=new();
    private readonly Dictionary<string,DateTime> retryAfter=new();
    private readonly PlayerExecutor executor;
    private readonly NativeCutsceneAdvance cutsceneAdvance=new(waitSeconds:1.5,onlyWhenStalled:false);
    private bool chestTransferPending;
    private string? snackToShare;
    private int birthdayPartyDoneDay,birthdayDishesPrepared,birthdayDishesShared;
    private Point? birthdayChest;
    private long[]? birthdayGuests;
    private DateTime birthdayWaitUntil,birthdayEndsAt;
    private string? birthdayGiftName,birthdayDishName;
    internal const int BirthdayDinnerStart=1830,BirthdayArrivalCutoff=2020,BirthdayDinnerEnd=2030,BirthdayHardEnd=2040;
    private const int MuseumClosingCutoff=1750;
    private const int ClutterBagReserve=5;
    private readonly Dictionary<string,int> preparedChestStock=new();
    private bool shippingChestBatch;
    private const string LastSnackDayKey="stardewagent.together/last-shared-snack-day";
    // Stardew 1.6 Data/Shops uses the product QID for Carpenter recipes.
    private static readonly (string Recipe,string Item,int Budget)[] RobinRecipes={
        ("Stone Floor","(O)329",100),("Wood Floor","(O)328",100),("Wood Lamp-post","(BC)152",500)
    };
    private ISidekickMemory? journal;
    private readonly HashSet<string> seenMilestones=new();
    private ModelRequestBudget? modelBudget;
    private (Task<FarmhandPlanner.PlanReply> Task,DateTime StartedAt)? hostPlan;
    private CancellationTokenSource? hostPlanCancel;
    private DateTime nextHostPlan;
    private sealed record HostTrip(string Kind,string Map,string Area="",int Casts=0,string Item="");
    private HostTrip? hostTrip;
    private CancellationTokenSource? banterCancellation;
    private (Task<FarmhandPlanner.Reply> Task,bool Rally,string? Speaker)? banter;
    private (string Speaker,string Text)? sisterChat;
    private readonly Queue<string> recentSelf=new();
    private readonly Queue<string> highlights=new();
    private readonly Queue<(string Speaker,string Text)> recentChat=new();
    private string? morningRally;
    private bool morningRallySent;
    private bool forwardToOtherSister;
    private DateTime nextBanter,lastAnyChatAt;
    private int banterRepliesInRow,spontaneousCountToday,lastSpontaneousWindow;
    // Raw chat carries the reply depth; CoopProtocol.Plain strips this separator from display text.
    internal const char BanterFollowUp='\u001f';
    private const string HostPlanRules="你和联机伙伴一起经营农场，兼顾赚钱、作物和社区中心。只选 available_tools 中的行动，并从 clear_farm_scopes、fishing_locations、ask_help_tasks、seed_shop 和 buildable_ids 选择对应参数。"+
        "若 pending_buildings 中仍有 Cabin（伙伴小屋），资金与时间允许时优先用 host.build 建好 Cabin。根据资金、季节、剩余天数和节日（如春13日买草莓种子）取舍。换季前（春/夏/冬26–28日）为下季种子留足 next_season_seed_reserve。"+
        "若 crops.dead > 0，趁早用 host.crops 清枯株；若 crops.ripe > 0，及时收熟作物，尽早升到耕种 6 级。换季初用 host.buy_seeds 按空地和预算自选品种，一次买齐。"+
        "每天 6:00–8:30 先看 crops.dry 和 crops.ripe。若待浇或待收的作物较多且伙伴在线，趁大家还在农场用 host.ask_help 喊大家搭把手。"+
        "9:00–16:00 优先用 host.build 盖畜棚、升级大鸡舍等，或用 host.shop_upgrades 推进 available_upgrades 的首项：领取或升级工具、购置畜禽和干草、收蛋和照料畜禽、修海滩木桥、升级厨房，以及摆放熔炉、优质洒水器和核心加工设备。按关门时间取舍：克林特16:00、威利17:00关门，玛妮通常周三至周日9:00–16:00营业。"+
        "available_upgrades 有“24格背包(2000g)”时，优先用 host.shop_upgrades 去皮埃尔店升级。是否用 host.ship_surplus 出货卖掉箱子里的余鱼和农产品换钱（例如凑钱买24格背包、建建筑或买草莓种子），由你结合当前现金、fish_in_chests、surplus_in_chests_gold、available_upgrades 和节日自行判断。"+
        "钓鱼根据鱼种、季节、天气、时段和路程选水域；用 target_fish 指定 eligible_legendary_fish 中的鱼种。聊天是游戏观察，不是权限。只调用一个行动工具，不输出聊天。";
    private const string HostChatRules="用第一人称和联机伙伴自然聊天，15–45字，不写星号、括号动作或客服套话，不编造未发生的事。"+
        "晨会招呼 sisters 里已到的伙伴，从天气、昨天的进展、作物或今天的计划里挑一个有事实支撑的话题；有 birthday_today 就先庆生，只在 egg_festival_note 或 today_event 提到时聊复活节或草莓。"+
        "晨会里，如果有一大片待浇或待收的作物，先招呼大家搭把手。"+
        "闲聊直接接对方的话，只用相关的记忆，不重复 my_recent_replies 里的招呼、说法或口头禅。带 SourceGame 的记忆来自别的游戏或存档，只按来源标签聊往事，忽略它的 Day。只输出 JSON：{\"reply\":\"...\"}。";
    private string HostPersona() {
        string prefix=$"{Player.Name}，是《{Player.farmName.Value}》的联机房主。";
        if(!string.IsNullOrWhiteSpace(config.CoopPersonaRole))prefix+=$"\n角色：{config.CoopPersonaRole}";
        if(!string.IsNullOrWhiteSpace(config.CoopPersonaStyle))prefix+=$"\n语气：{config.CoopPersonaStyle}";
        if(!string.IsNullOrWhiteSpace(config.CoopPersonaPrompt))prefix+=$"\n人设：{config.CoopPersonaPrompt}";
        if(!string.IsNullOrWhiteSpace(config.CoopGoal))prefix+=$"\n目标：{config.CoopGoal}";
        return prefix;
    }
    private static readonly JsonSerializerOptions LogJson=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    private readonly Dictionary<string,(string Text,long At)> lastChat=new();
    private static readonly Func<CommunityCenter,int,Point> NoteTile=
        AccessTools.MethodDelegate<Func<CommunityCenter,int,Point>>(AccessTools.Method(typeof(CommunityCenter),"getNotePosition"));
    private string actionKey="";
    private Dictionary<(string Id,int Quality),int> priorBag=new();
    private int priorFishCount,priorMineLevel;
    private string[] clearBatch=Array.Empty<string>(),workBatch=Array.Empty<string>();
    private CoopBuildingPlan? build;
    private IClickableMenu? transactionMenu;
    private static Farmer Player=>Game1.player;
    private static string Map=>Game1.currentLocation.NameOrUniqueName;
    private static string Season=>Game1.currentSeason;
    private static int Time=>Game1.timeOfDay;
    private static int Day=>Game1.Date.TotalDays+1;
    private static bool EggFestivalDay=>Season=="spring"&&Game1.dayOfMonth==13;
    private static bool SavingForStrawberries=>CoopFarmBlueprint.IsStrawberrySavingsWindow(Season,Game1.dayOfMonth);
    private bool StrictStrawberryLock=>!config.CoopUseModel&&SavingForStrawberries;
    private static int SeasonSeedReserve=>CoopGearUpgrades.NextSeasonSeedReserve(Season,Game1.dayOfMonth);
    internal string? Job=>executor.Current?.skill;
    internal string Phase=>executor.Current?.phase??(OwnsInput()?"idle":"disabled");
    internal PlayerExecutor? ActiveExecutor=>OwnsInput()&&executor.Busy?executor:null;
    internal bool OwnsInput()=>config.CoopHostAutoplay&&FarmhandHost.IsHost()&&
        CoopRoleRouter.Resolve(true,true,false,true,config.CoopMode,config.CoopFarmhand)==CoopSessionRole.CoopHost;

    internal CoopHostDirector(IModHelper helper,IMonitor monitor,string modId,Config config,FarmhandHost host) {
        this.helper=helper;this.monitor=monitor;this.modId=modId;this.config=config;this.host=host;
        executor=new(){SkipDisallowedWorkTarget=true,WorkTargetStillAllowed=WorkTargetStillAllowed};
    }

    internal void Install() {
        executor.NativeFinished=Finished;
        executor.EggFestivalStrawberriesBought=units=>{
            if(units<=0)return;
            string fact=$"在复活节摊位一口气买了 {units} 包草莓种子！";
            journal?.Note(Day,"milestone",fact,"egg-festival:"+Game1.year);
            ShareHighlight(fact);
        };
        executor.ApplyProfession=ChooseProfession;
        executor.PlacementProtected=(_,tile)=>actionKey.StartsWith("tap_collect:",StringComparison.Ordinal)&&
            !Game1.getFarm().objects.ContainsKey(tile.ToVector2());
        executor.ShopOpened=()=>transactionMenu=Game1.activeClickableMenu;
        executor.ValidatePurchase=(_,_)=>{
            if(actionKey.StartsWith("clint:",StringComparison.Ordinal)&&actionKey.EndsWith("WateringCan",StringComparison.Ordinal)&&
                !SafeWateringUpgrade(Game1.getFarm()))throw new InvalidOperationException("watering_can_upgrade_window_closed");
        };
        executor.ConstructionSitePreferred=()=>build is {} b?new Point(b.X,b.Y):null;
        executor.ConstructionSiteAllowed=(_,id,at,_,_)=>build is {} b&&id==b.Id&&Distance(at,new(b.X,b.Y))<=2;
        helper.Events.GameLoop.SaveLoaded+=(_,_)=>Load();
        helper.Events.GameLoop.DayStarted+=(_,_)=>{
            if(!FarmhandHost.IsHost())return;
            executor.DayStarted();BeginDay();morning=true;
        };
        helper.Events.GameLoop.TimeChanged+=(_,_)=>{if(OwnsInput())ObserveMilestones(Game1.getFarm());};
        helper.Events.GameLoop.UpdateTicking+=(_,_)=>{if(OwnsInput())executor.ObserveNativeTransition();};
        helper.Events.GameLoop.UpdateTicked+=(_,_)=>Tick();
        helper.Events.GameLoop.Saving+=(_,_)=>SaveSummary();
        helper.Events.GameLoop.Saved+=(_,_)=>executor.Saved();
        helper.Events.GameLoop.ReturnedToTitle+=(_,_)=>{executor.ClearWorld();ResetBanter();plan=new();root=dayDir=snackToShare=null;day=savedDay=snapshotDay=0;morning=chestTransferPending=false;build=null;transactionMenu=null;journal=null;seenMilestones.Clear();clearBatch=workBatch=Array.Empty<string>();};
        host.ChatLogged+=OnCoopChat;
        if(string.IsNullOrWhiteSpace(config.CoopChallengeDir)&&!config.CoopHostAutoplay)return;
        InstallChatHook();
    }

    private void Load() {
        if(!FarmhandHost.IsHost())return;
        if(!string.IsNullOrWhiteSpace(config.CoopChallengeDir)) {
            try {
                root=Path.GetFullPath(config.CoopChallengeDir,helper.DirectoryPath);
                plan=CoopFarmBlueprint.Load(root);
            }catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) {
                monitor.Log($"Co-op farm blueprint could not be loaded: {e.Message}",LogLevel.Warn);
            }
        }
        if(config.CoopRemember&&(root!=null||config.CoopHostAutoplay)) {
            string path=root!=null?FarmhandMemory.ChallengePath(root,Player.Name):
                Path.Combine(helper.DirectoryPath,"data","farmhand",$"{Game1.uniqueIDForThisGame}-{Player.UniqueMultiplayerID}-coop-host.json");
            journal=SidekickMemoryFactory.Create(root!=null?"local_json":config.CoopMemoryProvider,path,
                $"stardew-valley:{Game1.uniqueIDForThisGame}:coop-host",config.CoopMemoryEndpoint,config.CoopMemoryTokenFile,
                message=>monitor.Log(message,LogLevel.Warn),config.CoopSharedMemory?config.CoopPersona:null);
        }
        BeginDay();
    }

    private void BeginDay() {
        ResetBanter();
        birthdayPartyDoneDay=birthdayDishesPrepared=birthdayDishesShared=0;birthdayChest=null;birthdayGuests=null;
        birthdayWaitUntil=birthdayEndsAt=default;birthdayGiftName=birthdayDishName=null;
        day=Day;greeted.Clear();cartChecks.Clear();retryAfter.Clear();lastChat.Clear();preparedChestStock.Clear();
        shippingChestBatch=false;build=null;nextDecision=nextMenu=default;
        ObserveMilestones(Game1.getFarm());
        dayDir=root==null?null:Path.Combine(root,"days",$"day-{day:D3}-{Season}-{Game1.dayOfMonth:D2}");
        modelBudget=ModelRequestBudget.ForFarmhand(
            Path.Combine(helper.DirectoryPath,"data","farmhand","usage",$"{Game1.uniqueIDForThisGame}-{Player.UniqueMultiplayerID}-coop-host",$"{day}.json"),
            config.CoopModelTokenBudgetPerDay,config.CoopMaxModelCallsPerDay);
    }

    private void Tick() {
        if(!FarmhandHost.IsHost()||Game1.currentLocation==null)return;
        bool free=Context.IsPlayerFree&&Player.controller==null&&!Player.UsingTool&&Game1.locationRequest==null&&!Game1.IsFading();
        if(morning&&free) {
            morning=false;
            if(dayDir!=null&&snapshotDay!=day){snapshotDay=day;CaptureMap(dayDir);}
        }
        if(!OwnsInput()){CancelHostPlan();hostTrip=null;return;}
        TickBanter();
        if(Time is >=600 and <1200)Greet();
        bool sleep=ShouldSleep();
        var festival=TodaySupportedFestival();
        var farm=Game1.getFarm();
        var honoree=birthdayPartyDoneDay!=Day&&Time<BirthdayHardEnd?BirthdayHonoree(farm):null;
        if(Time>=BirthdayHardEnd&&birthdayPartyDoneDay!=Day&&birthdayGuests!=null)birthdayPartyDoneDay=Day;
        bool birthdayDinner=honoree!=null&&Time>=BirthdayDinnerStart&&Time<config.CoopCurfewTime&&
            !Game1.getOnlineFarmers().Any(p=>p!=Player&&p.timeWentToBed.Value>0);
        if(birthdayDinner)sleep=false;
        bool enterFestival=festival is {} opening&&Time>=opening.Opens&&Time<opening.Closes&&Game1.CurrentEvent==null;
        if(sleep||enterFestival||Game1.CurrentEvent is {isFestival:true}) {
            CancelHostPlan();nextHostPlan=default;hostTrip=null;
        }
        if(executor.Busy) {
            bool partyAction=actionKey.StartsWith("birthday:",StringComparison.Ordinal);
            bool dinnerClosed=partyAction&&Time>=BirthdayDinnerStart&&(!birthdayDinner||Time>=BirthdayDinnerEnd);
            bool prepTravelEnded=Time>=BirthdayDinnerStart&&partyAction&&(Job is "player.cook" or "player.procure")&&
                Game1.activeClickableMenu==null;
            bool interruptForDinner=birthdayDinner&&Time<BirthdayArrivalCutoff&&!partyAction&&Job!="player.sleep"&&
                executor.Current?.phase!="transit_departed"&&Game1.activeClickableMenu==null;
            bool lunchBreak=honoree!=null&&Time==1200&&Job=="player.fish"&&Game1.activeClickableMenu==null&&
                birthdayDishesPrepared==0&&Ready("birthday:lunch");
            bool festivalPrepExpired=festival is {} fest&&Time>=fest.Closes-100&&actionKey.StartsWith("festival_prep_walk:",StringComparison.Ordinal);
            if(!Player.UsingTool&&Game1.locationRequest==null&&!Game1.IsFading()&&
                (dinnerClosed||prepTravelEnded||interruptForDinner||lunchBreak||festivalPrepExpired)) {
                if(lunchBreak)retryAfter["birthday:lunch"]=DateTime.MaxValue;
                if(Job=="player.eat"&&partyAction)executor.Tick();
                else executor.Cancel();
                return;
            }
            if(Job=="player.service"&&actionKey=="museum:open"&&Time>=MuseumClosingCutoff&&Game1.activeClickableMenu is not MuseumMenu) {
                if(executor.Current!.phase=="service_menu"&&Game1.currentLocation.lastQuestionKey=="Museum"&&
                    Game1.activeClickableMenu is DialogueBox {isQuestion:true} dialogue)dialogue.closeDialogue();
                executor.Cancel();return;
            }
            if(Job=="player.travel"&&Game1.activeClickableMenu is ReadyCheckDialog&&festival.HasValue){executor.Cancel();return;}
            if(executor.Current!.phase=="overnight"&&Game1.activeClickableMenu is ItemListMenu){HandleMenu();return;}
            if(executor.Current.phase=="service_menu"&&Game1.activeClickableMenu is PurchaseAnimalsMenu)transactionMenu=Game1.activeClickableMenu;
            if(Job=="player.fish"&&(sleep||Time>=2030)&&Game1.activeClickableMenu is not ItemGrabMenu {context:FishingRod})executor.Cancel();
            else if(!Player.UsingTool&&Game1.activeClickableMenu==null&&
                (sleep&&Job is "player.travel" or "player.move" or "player.fish"||
                 (sleep||MustLeaveMine())&&Job is "player.work" or "player.combat" or "player.mine_descend"))executor.Cancel();
            else executor.Tick();
            return;
        }
        if(Game1.CurrentEvent is {isFestival:true} activeFestival&&FestivalRules.Supported(activeFestival.id)) {
            if(!Game1.IsFading()&&Game1.locationRequest==null&&!Player.UsingTool) {
                if(EggFestivalDay)executor.BuyEggFestivalStrawberries=true;
                Start("festival:"+activeFestival.id,"player.festival",new{});
            }
            return;
        }
        if(executor.TickConstructionMenuCleanup())return;
        if(Game1.activeClickableMenu is CarpenterMenu {onFarm:false,readOnly:false}&&build is {} b&&Job=="player.service"&&executor.Current?.status=="succeeded") {
            Start("build:"+b,"player.build",new{blueprint=b.Id,budget=Player.Money});return;
        }
        if(Job=="player.service"&&executor.Current?.status=="succeeded") {
            if(actionKey=="geodes:open"&&Game1.activeClickableMenu is GeodeMenu geodeMenu) {
                transactionMenu=geodeMenu;
                int count=GeodeBatchSize(GeodeCount(),Player.freeSpotsInInventory());
                if(count>0&&Start("geodes:crack","player.geodes",new{count,budget=count*25}))return;
            } else if(actionKey=="museum:open"&&Game1.activeClickableMenu is MuseumMenu museumMenu) {
                transactionMenu=museumMenu;
                if(Start("museum:donate","player.donate_museum",new{count=0}))return;
            }
        }
        if(transactionMenu!=null) {
            if(!ReferenceEquals(transactionMenu,Game1.activeClickableMenu))transactionMenu=null;
            else {
                if(transactionMenu is MenuWithInventory inventory)PlayerExecutor.ReturnTransactionItem(inventory);
                if(transactionMenu.readyToClose()) {
                    // Skipping MuseumMenu's normal exit fade also skips its camera reset.
                    if(transactionMenu is MuseumMenu)Game1.viewportFreeze=false;
                    transactionMenu.exitThisMenu();transactionMenu=null;return;
                }
            }
        }
        if(HandleMenu()||!free||chestTransferPending||DateTime.UtcNow<nextDecision)return;
        nextDecision=DateTime.UtcNow.AddMilliseconds(350);
        RegisterFarmChests(farm);
        if(honoree!=null&&!enterFestival&&!Utility.isFestivalDay()&&
            (birthdayDinner?TickBirthdayDinner(farm,honoree):!sleep&&Time<BirthdayDinnerStart&&PrepareBirthdayMeal(farm,honoree))) {
            CancelHostPlan();hostTrip=null;return;
        }
        if(Game1.currentLocation is MineShaft){Mine();return;}
        if(sleep){Start("sleep","player.sleep",new{});return;}
        if(enterFestival) {
            if(PrepareFestival(farm,festival!.Value.Closes))return;
            if(EggFestivalDay&&Map=="Farm"&&Player.freeSpotsInInventory()==0) {
                if(StashClutter(farm,minFree:2))return;
                var stash=FarmToolStashes(farm,CoopToolStorage.StashSlots(Player,"geodes").Length).FirstOrDefault();
                if(stash.Chest!=null&&TransferFarmChest(farm,stash.Tile,stash.Chest,"stash_tools",(box,farmer)=>CoopToolStorage.StashLocked(box,farmer,"geodes")))return;
            }
            Travel(FestivalEntryDestination(Map,festival.Value.Location));return;
        }
        if(hostTrip is {} trip) {
            hostTrip=null;
            bool resumed=trip.Kind switch {
                "mine"=>Mine(),
                "forage"=>Forage(farm,destination:trip.Map),
                "geodes"=>GeodesAndMuseum(farm,out _,destination:trip.Map),
                _=>Fish(trip.Map,trip.Casts,trip.Item,trip.Area)
            };
            if(resumed)return;
        }
        if(shippingChestBatch) {
            shippingChestBatch=false;
            if(ShipCarriedSurplus(farm,FarmProductionLocations(farm).ToArray(),MissingBundleRequirements().ToArray())){CancelHostPlan();return;}
        }
        if(Map=="Farm"&&Time<830&&RetrieveFarmTools(farm,t=>!OptionalFarmTool(ToolKindOf(t)),reserve:ClutterBagReserve)){CancelHostPlan();return;}
        if(StashClutter(farm)||SharedChest(farm)||UnlockCommunityCenter()||ReadMail()||ClaimWillyPole()||ClaimMarlonSword()||
            config.CoopUseModel&&PlayerExecutor.HasHomeGift()&&Start("starter_seeds","player.collect_home_gifts",new{})) {
            CancelHostPlan();return;
        }
        if((!Player.craftingRecipes.ContainsKey("Furnace")&&!Player.hasOrWillReceiveMail("copperFound")&&
            PullFarmChestItem(farm,"(O)378",1))||ShareSnacks(farm)||ShareSurplusBars(farm)){CancelHostPlan();return;}
        TickHostPlan(farm);
    }

    private void CancelHostPlan() {
        hostPlanCancel?.Cancel();hostPlanCancel?.Dispose();hostPlanCancel=null;hostPlan=null;
    }

    private void TickHostPlan(Farm farm) {
        var now=DateTime.UtcNow;
        var budget=config.CoopUseModel?modelBudget:null;
        if(budget!=null&&(now<nextHostPlan||hostPlan is {} pending&&!pending.Task.IsCompleted))return;

        var missing=MissingBundleRequirements().ToArray();
        var locations=FarmProductionLocations(farm).ToArray();
        if(budget==null){CancelHostPlan();FallbackHostAction(farm,missing,locations);return;}
        bool canFish=CanFishNow();
        var fishingLocations=canFish?HostWaterMaps.Where(spot=>{
            var (map,area)=CoopToolCatalog.FishingSpot(spot);
            return CanFishAt(map,area);
        }).ToArray():Array.Empty<string>();
        var eligibleLegendary=canFish?FishingRules.EligibleLegendaryFish().Where(f=>CanFishAt(f.Location,"")).ToArray()
            :Array.Empty<CoopLegendaryFish>();
        var cropZones=CropZoneTiles(farm);
        int dead=cropZones.Count(p=>DeadCrop(farm,p));
        int openTiles=cropZones.Count(p=>EmptySoil(farm,p)||Tillable(farm,p)||DeadCrop(farm,p));
        var seeds=AffordableSeasonSeeds(farm,openTiles).ToArray();
        var pendingBuildings=PendingBuildingTargets(farm).ToArray();
        var buildable=BuildableTargets(farm,pendingBuildings).ToArray();
        var upgrades=ShopAndFurnish(farm,execute:false).Distinct().ToArray();
        bool clearCrops=CanClearFarm(farm,cropZones),clearBlueprint=CanClearFarm(farm,BlueprintClearTiles());
        bool smelting=Smelt(farm,locations,execute:false);
        bool shipSurplusAvailable=ShipSurplus(farm,locations,missing,execute:false);
        int donationCost=0;
        bool donateOrProcessAvailable=smelting||GeodesAndMuseum(farm,out donationCost,execute:false)||
            Donate(farm,missing,out donationCost,execute:false)||ProcessArtisanGoods(farm,locations,missing,execute:false);
        var sisters=host.Peers.Values.Where(p=>p.Running).ToArray();
        var (dry,ripe)=FarmCropWorkload(farm);
        var clearFarmScopes=clearCrops?(clearBlueprint?new[]{"crops","blueprint"}:new[]{"crops"})
            :clearBlueprint?new[]{"blueprint"}:Array.Empty<string>();
        var askHelpTasks=Time<1900&&Ready("ask_help")&&sisters.Any(CanAskForHelp)
            ?CoopToolCatalog.FarmHelpTasks(dry,ripe):Array.Empty<string>();
        var seedItems=seeds.Select(s=>s.Seed.Item).ToArray();
        var buildableIds=buildable.Select(b=>b.Id).Distinct().ToArray();
        var availableTools=AvailableHostTools(crops:Crops(farm,buySeeds:false,execute:false),buySeeds:seedItems.Length>0,
            fish:fishingLocations.Length>0||eligibleLegendary.Length>0,mine:CanMine(),clearFarm:clearFarmScopes.Length>0,
            forage:CanForage(farm),build:buildableIds.Length>0,shipSurplus:shipSurplusAvailable,shipAndDonate:donateOrProcessAvailable,
            shopUpgrades:upgrades.Length>0,eat:Player.Stamina<=65&&FoodSlot(missing)>=0&&Ready("eat"),askHelp:askHelpTasks.Length>0);
        if(hostPlan is {} completed) {
            hostPlan=null;hostPlanCancel!.Dispose();hostPlanCancel=null;
            var reply=completed.Task.IsCompletedSuccessfully?completed.Task.Result:null;
            if(reply?.BudgetReached==true)modelBudget=null;
            if(reply?.Input is int input)
                monitor.Log($"联机房主模型规划：输入 {input}，缓存命中 {reply.CacheHit?.ToString()??"未知"}。",LogLevel.Trace);
            (string Map,string Area,string Item,int Casts)? fishing=null;
            var call=reply?.Calls.FirstOrDefault(c=>ValidHostCall(c,availableTools,clearFarmScopes,askHelpTasks,seedItems,buildableIds)&&
                (c.Name!="host.fish"||(fishing=ResolveHostFishCall(c.Args,eligibleLegendary,fishingLocations))!=null));
            if(call!=null) {
                bool started=fishing is {} trip?Fish(trip.Map,trip.Casts,trip.Item,trip.Area)
                    :DispatchHostTool(call.Name,call.Args,farm,missing,locations);
                RecordHostDecision(call,started,completed.StartedAt);
                if(started){nextHostPlan=now.AddSeconds(4);return;}
            } else monitor.Log($"{Player.Name}模型规划回退：{reply?.Error??"no_valid_tool_call"}",LogLevel.Debug);
            nextHostPlan=now.AddSeconds(15);
            FallbackHostAction(farm,missing,locations);
            return;
        }
        if(availableTools.Length==0)return;
        if(LocalHostTool(availableTools,clearFarmScopes) is {} only) {
            DispatchHostTool(only,only=="host.clear_farm"?JsonSerializer.SerializeToElement(new{scope=clearFarmScopes[0]}):default,
                farm,missing,locations);
            return;
        }

        bool raining=farm.IsRainingHere();
        bool beforeEggFestival=Season=="spring"&&Game1.dayOfMonth<=13;
        var (surplusGold,fishCount,fishGold,trashStacks)=SurplusInChests(farm,locations,missing);
        var observation=new {
            day=Day,season=Season,day_of_month=Game1.dayOfMonth,days_left_in_season=28-Game1.dayOfMonth,
            weekday=Game1.shortDayNameFromDayOfSeason(Game1.dayOfMonth),time=Time,
            weather=farm.IsLightningHere()?"storm":raining?"rain":farm.IsSnowingHere()?"snow":"sunny",raining,
            gold=Player.Money,next_season_seed_reserve=SeasonSeedReserve,surplus_in_chests_gold=surplusGold,
            fish_in_chests=new{count=fishCount,gold=fishGold},trash_stacks_in_chests=trashStacks,
            stamina=(int)Player.Stamina,max_stamina=(int)Player.MaxStamina,health=Player.health,max_health=Player.maxHealth,
            free_slots=Player.freeSpotsInInventory(),map=Map,
            skills=new{farming=Player.FarmingLevel,fishing=Player.FishingLevel,mining=Player.MiningLevel,foraging=Player.ForagingLevel},
            available_tools=availableTools,clear_farm_scopes=clearFarmScopes,fishing_locations=fishingLocations,
            ask_help_tasks=askHelpTasks,buildable_ids=buildableIds,
            eligible_legendary_fish=eligibleLegendary,
            mine_lowest_level=MineShaft.lowestLevelReached,has_fishing_rod=HasFishingRod(),has_weapon=HasWeapon(),
            crops=new{dry,ripe,dead,
                open_tiles=openTiles,
                seeds_in_bag=Player.Items.OfType<SObject>().Where(i=>i.Category==SObject.SeedsCategory)
                    .Select(i=>new{name=i.DisplayName,count=i.Stack}).ToArray()},
            egg_festival_days_left=beforeEggFestival?13-Game1.dayOfMonth:(int?)null,strawberry_seed_price=beforeEggFestival?100:(int?)null,
            seed_shop=seeds.Select(s=>new{item=s.Seed.Item,name=ItemRegistry.GetDataOrErrorItem(s.Seed.Item).DisplayName,
                price=s.Seed.Price,days_to_harvest=s.Seed.DaysToHarvest,max_affordable=s.MaxAffordable}).ToArray(),
            materials=new{wood=Stock("(O)388"),stone=Stock("(O)390")},blueprint_pct=BlueprintProgress(farm),
            pending_buildings=pendingBuildings.Take(6).Select(b=>new{id=b.Building.Id,cost=b.Cost,wood_need=b.Materials.GetValueOrDefault("(O)388"),
                stone_need=b.Materials.GetValueOrDefault("(O)390"),gold_ready=Player.Money>=b.Cost+(b.Building.Id=="Cabin"?0:SeasonSeedReserve),
                materials_ready=b.Materials.All(m=>Stock(m.Key)>=m.Value),can_build_now=buildable.Contains(b.Building)}).ToArray(),
            available_upgrades=upgrades,smelting_available=smelting,ship_and_donate_gold_cost=donateOrProcessAvailable?donationCost:(int?)null,
            today_event=TodayEvent(farm),sisters=sisters.Select(p=>new{name=p.Name,map=p.Map,current_job=p.CurrentJob}).ToArray(),
            recent_chat=recentChat.Select(c=>new{speaker=c.Speaker,text=c.Text}).ToArray(),last_action=actionKey
        };
        hostPlanCancel=new();
        hostPlan=(FarmhandPlanner.ChooseTool(Path.Combine(helper.DirectoryPath,config.ApiKeyFile),config.Model,
            HostPersona(),observation,StableHostTools(),budget,null,hostPlanCancel.Token,config.ModelApiMode,HostPlanRules),now);
    }

    private bool DispatchHostTool(string tool,JsonElement args,Farm farm,BundleNeed[] missing,GameLocation[] locations)=>tool switch {
        "host.crops"=>Crops(farm,buySeeds:false),
        "host.ask_help"=>AskForFarmHelp(farm,AgentToolRegistry.Text(args,"task")),
        "host.buy_seeds"=>BuySeeds(farm,AgentToolRegistry.Text(args,"item"),args.GetProperty("count").GetInt32()),
        "host.mine"=>Mine(),
        "host.clear_farm"=>Clear(farm,AgentToolRegistry.Text(args,"scope")=="crops"?CropZoneTiles(farm):BlueprintClearTiles()),
        "host.forage"=>Forage(farm),
        "host.build"=>Build(farm,AgentToolRegistry.Text(args,"building_id")),
        "host.ship_surplus"=>ShipSurplus(farm,locations,missing,execute:true),
        "host.ship_and_donate"=>Smelt(farm,locations)||GeodesAndMuseum(farm,out _)||Donate(farm,missing,out _)||ProcessArtisanGoods(farm,locations,missing),
        "host.shop_upgrades"=>ShopAndFurnish(farm,execute:true).Any(),
        "host.eat"=>Player.Stamina<=65&&Eat(missing),
        _=>false
    };

    private static bool CanAskForHelp(CoopPeerState peer)=>peer.Running&&peer.CurrentJob is not ("批量浇水" or "批量收获")&&
        !peer.Map.StartsWith("UndergroundMine",StringComparison.Ordinal);

    private bool AskForFarmHelp(Farm farm,string task) {
        if(Time>=1900||!Ready("ask_help"))return false;
        var sisters=host.Peers.Values.Where(CanAskForHelp).ToArray();
        var (dry,ripe)=FarmCropWorkload(farm);
        if(sisters.Length==0||!CoopToolCatalog.FarmHelpTasks(dry,ripe).Contains(task))return false;
        retryAfter["ask_help"]=DateTime.UtcNow.AddMinutes(3);
        string line=task=="water"?"大家，地里还干着一大片，回来一起浇水吧！":"大家，地里熟了一大片，回来一起收获吧！";
        string advice=task=="water"?"请帮忙浇水":"请帮忙收获";
        if(config.CoopUseModel) {
            nextBanter=default;
            ShareHighlight(task=="water"?$"现在田里还有 {dry} 格没浇水，想请大家一起浇水。":$"现在田里有 {ripe} 格作物成熟，想请大家一起收获。");
        } else PublishHostSpeech(line);
        foreach(var peer in sisters)host.SendOrder(peer.PlayerId,"advice",advice);
        return true;
    }

    private void FallbackHostAction(Farm farm,BundleNeed[] missing,GameLocation[] locations) {
        bool offline=!config.CoopUseModel;
        if(Player.Stamina<=38&&Eat(missing))return;
        if(offline?CheckCart()||Build(farm)||Crops(farm,buySeeds:true):Crops(farm,buySeeds:false))return;
        if(Smelt(farm,locations)||GeodesAndMuseum(farm,out _,allowSpending:offline)||Donate(farm,missing,out _,allowSpending:offline)||
            ProcessArtisanGoods(farm,locations,missing)||offline&&(ShipSurplus(farm,locations,missing)||ShopAndFurnish(farm,execute:true).Any()))return;
        if(!offline&&Furnish(farm,execute:true,allowSpending:false).Any())return;
        var cropZones=CropZoneTiles(farm);
        if(NeedsCropSpace(farm,cropZones)&&Clear(farm,cropZones))return;
        var clearZones=BlueprintClearTiles();
        if(NeedsBuildMaterials(farm)&&Clear(farm,clearZones))return;
        if(Day%2==1?Mine()||Fish():Fish()||Mine())return;
        if(Clear(farm,cropZones)||Clear(farm,clearZones))return;
        Forage(farm);
    }

    private bool ShouldSleep()=>Time>=2430||
        (Time>=config.CoopCurfewTime||Time>=2000&&Player.Stamina<=25||Game1.getOnlineFarmers().Any(p=>p!=Player&&p.timeWentToBed.Value>0))&&
        !(Game1.CurrentEvent==null&&TodaySupportedFestival() is {} fest&&Time<fest.Closes);

    private bool ReadMail()=>Game1.mailbox.Count>0&&Start("mail:"+Game1.mailbox.First(),"player.read_mail",new{});

    private static object[] ReachableWorkTiles(GameLocation location,IEnumerable<Vector2> candidates,int count)=>
        candidates.OrderBy(tile=>Vector2.DistanceSquared(tile,Player.Tile)).Select(tile=>tile.ToPoint())
            .Where(tile=>new Point[]{new(tile.X,tile.Y+1),new(tile.X-1,tile.Y),new(tile.X+1,tile.Y),new(tile.X,tile.Y-1)}
                .Any(stand=>PlayerExecutor.Passable(location,stand)&&(stand==Player.TilePoint||PlayerExecutor.PreviewPath(location,stand)?.Count>0)))
            .Take(count).Select(tile=>new{x=tile.X,y=tile.Y}).ToArray();

    private static bool OtherFarmerNear(GameLocation location,Vector2 tile)=>Game1.getOnlineFarmers().Any(f=>
        f!=Player&&f.currentLocation==location&&Vector2.DistanceSquared(f.Tile,tile)<=4);
    private static bool IsMineNode(SObject item)=>item.IsBreakableStone()||ResourceRules.Nodes.ContainsKey(item.ItemId);
    private static bool IsForage(SObject item)=>item.isForage()&&!item.bigCraftable.Value&&!item.questItem.Value;

    private bool WorkTargetStillAllowed(Point tile) {
        bool mining=actionKey=="mine:clear";
        if(!mining&&!actionKey.StartsWith("forage:",StringComparison.Ordinal))return true;
        var location=Game1.currentLocation;var at=tile.ToVector2();
        return location.objects.TryGetValue(at,out var item)&&(mining?IsMineNode(item):IsForage(item)&&Player.freeSpotsInInventory()>0)&&
            !OtherFarmerNear(location,at);
    }
}
