using System.Text.Json;
using Together;
if(args.SequenceEqual(new[]{"--native-tools"})) {
    NativeToolChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});return;
}
if(args.SequenceEqual(new[]{"--coop"})) {
    static int Turns(List<FarmCell> path) {
        var directions=path.Zip(path.Skip(1),(a,b)=>(b.X-a.X,b.Y-a.Y)).ToArray();
        return directions.Zip(directions.Skip(1)).Count(pair=>pair.First!=pair.Second);
    }
    var openPath=AutonomyPolicy.Path(new(0,0),new(8,6),p=>p.X>=0&&p.X<10&&p.Y>=0&&p.Y<10);
    Check(openPath is {Count:15}&&Turns(openPath)<=1,"Open grid takes 14 steps with at most one turn");
    static bool WallGrid(FarmCell p)=>p.X>=0&&p.X<7&&p.Y>=0&&p.Y<5;
    static bool AroundWall(FarmCell p)=>WallGrid(p)&&(p.X!=3||p.Y==4);
    var wallPath=AutonomyPolicy.Path(new(0,2),new(6,2),AroundWall);
    Check(wallPath is {Count:11}&&wallPath.All(AroundWall)&&Turns(wallPath)==2&&
        AutonomyPolicy.Path(new(0,2),new(6,2),p=>WallGrid(p)&&p.X!=3)==null,
        "Wall detour takes 10 steps with two turns and a sealed wall is unreachable");
    FarmhandChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});
    LocalModelChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});
    var hostTools=CoopHostDirector.StableHostTools();
    JsonElement Function(object tool)=>JsonSerializer.SerializeToElement(tool).GetProperty("function");
    string? ToolName(JsonElement function)=>function.GetProperty("name").GetString();
    var hostFunctions=hostTools.Select(Function).ToDictionary(f=>ToolName(f)!);
    JsonElement HostParameters(string name)=>hostFunctions[name].GetProperty("parameters");
    IEnumerable<string?> Required(JsonElement parameters)=>parameters.GetProperty("required").EnumerateArray().Select(p=>p.GetString());
    Check(hostFunctions.Keys.ToHashSet().SetEquals(new[]{"host.crops","host.buy_seeds","host.fish","host.mine","host.clear_farm","host.forage",
            "host.build","host.ship_surplus","host.ship_and_donate","host.shop_upgrades","host.eat","host.ask_help"})&&
        JsonSerializer.SerializeToUtf8Bytes(hostTools).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(CoopHostDirector.StableHostTools())),
        "Host supplies all 12 tools with identical JSON across calls");
    var available=CoopHostDirector.AvailableHostTools(fish:true,forage:true);
    Check(CoopHostDirector.AvailableHostTools().Length==0&&available.SequenceEqual(new[]{"host.fish","host.forage"}),
        "Host marks only available strategic actions as callable");
    var clearOnly=CoopHostDirector.AvailableHostTools(clearFarm:true);
    var clearScopes=new[]{"crops"};
    Check(CoopHostDirector.LocalHostTool(CoopHostDirector.AvailableHostTools(forage:true),clearScopes)=="host.forage"&&
        CoopHostDirector.LocalHostTool(clearOnly,clearScopes)=="host.clear_farm"&&
        CoopHostDirector.LocalHostTool(clearOnly,new[]{"crops","blueprint"})==null&&
        CoopHostDirector.LocalHostTool(CoopHostDirector.AvailableHostTools(fish:true),clearScopes)==null&&
        CoopHostDirector.LocalHostTool(available,clearScopes)==null,
        "Host chooses locally only when a single action needs no model choice");
    var helpTasks=CoopToolCatalog.FarmHelpTasks(30,15);
    Check(CoopToolCatalog.FarmHelpTasks(29,15).Length==0&&helpTasks.SequenceEqual(new[]{"water"})&&
        CoopToolCatalog.FarmHelpTasks(29,16).SequenceEqual(new[]{"harvest"})&&
        CoopToolCatalog.FarmHelpTasks(30,16).SequenceEqual(new[]{"water","harvest"}),
        "Host help makes crop jobs available at their workload thresholds");
    foreach(var (name,property,choices) in new[]{
        ("host.clear_farm","scope",new[]{"crops","blueprint"}),("host.ask_help","task",new[]{"water","harvest"})
    }) {
        var parameters=HostParameters(name);
        var field=parameters.GetProperty("properties").GetProperty(property);
        Check(Required(parameters).SequenceEqual(new[]{property})&&field.GetProperty("type").GetString()=="string"&&
            field.GetProperty("enum").EnumerateArray().Select(p=>p.GetString()).SequenceEqual(choices),
            $"{name} declares all supported {property} values independently of availability");
    }
    int? ladderRetry=CoopMinePolicy.LadderRetrySeconds("no_reachable_revealed_ladder_mine_or_fight_first");
    string FloorStep(int elapsed,bool hasMonster=false)=>CoopMinePolicy.ChooseFloorStep(90,100,1400,6,hasMonster,
        elapsed>=(ladderRetry??0),hasNode:true,hasWeapon:true,hasPickaxe:true);
    Check(ladderRetry==30&&CoopMinePolicy.LadderRetrySeconds("no_path")==null&&
        FloorStep(0)=="mine_nodes"&&FloorStep(0,hasMonster:true)=="combat"&&FloorStep(29)=="mine_nodes"&&FloorStep(30)=="descend",
        "An unreachable ladder is skipped for 30 seconds while mining or fighting can proceed on the current floor");
    Check((CoopRobinMaterials.UnitPrice("(O)388",1),CoopRobinMaterials.UnitPrice("(O)390",1),
        CoopRobinMaterials.UnitPrice("(O)388",2),CoopRobinMaterials.UnitPrice("(O)390",3),CoopRobinMaterials.UnitPrice("(O)334",1))==(10,20,50,100,0),
        "Robin sells Wood and Stone at the correct Year 1 and later prices");
    int coopMaterials=298*CoopRobinMaterials.UnitPrice("(O)388",1)+100*CoopRobinMaterials.UnitPrice("(O)390",1);
    Check(CoopRobinMaterials.CanBuy(46701,4000,coopMaterials,2000)&&
        CoopRobinMaterials.CanBuy(10980,4000,coopMaterials,2000)&&!CoopRobinMaterials.CanBuy(10979,4000,coopMaterials,2000),
        "Robin material buying requires the full construction and material bill plus the cash reserve");
    var clintInputs=new[]{"(O)378","(O)380","(O)384",CoopClintMaterials.Coal};
    Check(clintInputs.Select(id=>CoopClintMaterials.UnitPrice(id,1)).SequenceEqual(new[]{75,150,400,150})&&
        new[]{2,3}.All(year=>clintInputs.Select(id=>CoopClintMaterials.UnitPrice(id,year)).SequenceEqual(new[]{150,250,750,250})),
        "Clint ore and coal use the native Year 1 and Year 2+ prices");
    int ironTopUp=10*CoopClintMaterials.UnitPrice("(O)380",2);
    Check(CoopClintMaterials.CanBuy(8000,5000,ironTopUp)&&!CoopClintMaterials.CanBuy(7999,5000,ironTopUp)&&
        CoopClintMaterials.CanBuy(27500,5000,ironTopUp,20000)&&!CoopClintMaterials.CanBuy(27499,5000,ironTopUp,20000),
        "Clint top-ups preserve both the tool upgrade price and active cash reserve");
    Check(CoopGearUpgrades.NextSeasonSeedReserve("spring",25)==0&&CoopGearUpgrades.NextSeasonSeedReserve("spring",26)==12000&&
        CoopGearUpgrades.NextSeasonSeedReserve("summer",28)==20000&&CoopGearUpgrades.NextSeasonSeedReserve("fall",28)==0&&
        CoopGearUpgrades.NextSeasonSeedReserve("winter",27)==12000&&CoopGearUpgrades.CashReserve("summer",27)==20000&&
        CoopGearUpgrades.CashReserve("fall",27)==500,
        "Pre-season seed reserves hold seed cash on Spring/Summer/Winter 26-28 and raise active gear reserves");
    Check(CoopGearUpgrades.Rod(2,1,2300-CoopGearUpgrades.CashReserve("spring",25))==("(T)FiberglassRod",1800)&&
        CoopGearUpgrades.Rod(2,1,2299-CoopGearUpgrades.CashReserve("spring",25))==null&&
        CoopGearUpgrades.Rod(2,1,2300-CoopGearUpgrades.CashReserve("spring",26))==null,
        "A guest can buy the fiberglass rod with 2300g before the end-of-season seed reserve starts");
    Check(CoopGearUpgrades.SafeWateringWindow(0,true,false,12)&&CoopGearUpgrades.SafeWateringWindow(0,false,true,12)&&
        CoopGearUpgrades.SafeWateringWindow(0,false,false,27)&&!CoopGearUpgrades.SafeWateringWindow(0,false,false,26)&&
        !CoopGearUpgrades.SafeWateringWindow(1,true,true,28),"Watering can upgrades require no dry crops and rain or the end of the season");
    var hostClint=CoopGearUpgrades.ClintTools(guest:false,safeWatering:true);
    var guestClint=CoopGearUpgrades.ClintTools(guest:true,safeWatering:true);
    Check(hostClint.Chunk(3).Select(tiers=>tiers[0].Kind.ToString()).SequenceEqual(new[]{"WateringCan","Pickaxe","Axe","Hoe"})&&
        hostClint.Chunk(3).All(tiers=>tiers.Select(t=>(t.Price,t.Bars)).SequenceEqual(new[]{(2000,"(O)334"),(5000,"(O)335"),(10000,"(O)336")}))&&
        guestClint.Select(t=>t.Item).SequenceEqual(new[]{"(T)CopperPickaxe","(T)SteelPickaxe","(T)GoldPickaxe",
            "(T)CopperWateringCan","(T)SteelWateringCan","(T)CopperAxe","(T)SteelAxe"})&&
        !CoopGearUpgrades.ClintTools(guest:false,safeWatering:false).Concat(CoopGearUpgrades.ClintTools(guest:true,safeWatering:false))
            .Any(t=>t.Kind==CoopToolLoadout.ToolKind.WateringCan),"Host and Guest Clint priorities keep the intended tool tiers and skip unsafe watering can upgrades");
    var waterMaps=new[]{"ForestRiver","ForestLake","Mountain","Beach","Town"};
    Check(waterMaps.All(map=>CoopHostDirector.NormalizeHostFishLocation(map)==map)&&
        new string?[]{null,"","Forest","Farm","Desert","Town/Beach"}.All(map=>CoopHostDirector.NormalizeHostFishLocation(map)==null),
        "Host preserves the selected valley water choice and rejects ambiguous or invalid locations");
    Check(CoopHostDirector.ResolveHostFishSpot("ForestRiver")==("Forest","River")&&
        CoopHostDirector.ResolveHostFishSpot("ForestLake")==("Forest","Lake"),"Host resolves Forest choices to distinct native fish areas");
    var fishingPermissions=new CoopPermissions{AllowFishing=true};
    Check(new[]{"ForestRiver","ForestLake"}.All(location=>CoopToolCatalog.ValidateCall("coop.fish",JsonSerializer.SerializeToElement(new{location}),fishingPermissions).Ok),
        "Guest fishing accepts both Forest water choices");
    var toolKinds=Enum.GetValues<CoopToolLoadout.ToolKind>();
    Check(toolKinds.Where(k=>CoopToolLoadout.ShouldStashForTrip("fish",k)).SequenceEqual(new[]{
        CoopToolLoadout.ToolKind.Axe,CoopToolLoadout.ToolKind.Hoe,CoopToolLoadout.ToolKind.WateringCan,
        CoopToolLoadout.ToolKind.Pickaxe,CoopToolLoadout.ToolKind.Scythe,CoopToolLoadout.ToolKind.Weapon}),"fishing stashes six tools and keeps the rod");
    Check(toolKinds.Where(k=>CoopToolLoadout.ShouldStashForTrip("mine",k)).SequenceEqual(new[]{
        CoopToolLoadout.ToolKind.Axe,CoopToolLoadout.ToolKind.Hoe,CoopToolLoadout.ToolKind.WateringCan,
        CoopToolLoadout.ToolKind.Scythe,CoopToolLoadout.ToolKind.FishingRod})&&
        !toolKinds.Any(k=>CoopToolLoadout.ShouldStashForTrip("water",k)),"mining stashes five tools and keeps the pickaxe and weapon; other jobs don't stash");
    Check(toolKinds.Where(k=>CoopToolLoadout.ShouldStashForTrip("volcano",k)).SequenceEqual(new[]{
        CoopToolLoadout.ToolKind.Axe,CoopToolLoadout.ToolKind.Hoe,CoopToolLoadout.ToolKind.Scythe,CoopToolLoadout.ToolKind.FishingRod}),
        "volcano trips stash four tools and keep the pickaxe, weapon and watering can");
    Check(new[]{"explore","forage","geodes"}.All(trip=>toolKinds.Where(k=>CoopToolLoadout.ShouldStashForTrip(trip,k)).SequenceEqual(new[]{
        CoopToolLoadout.ToolKind.Axe,CoopToolLoadout.ToolKind.Hoe,CoopToolLoadout.ToolKind.WateringCan,
        CoopToolLoadout.ToolKind.Pickaxe,CoopToolLoadout.ToolKind.Scythe,CoopToolLoadout.ToolKind.Weapon})),
        "exploring, foraging and geode trips stash six tools and keep the fishing rod for follow-up fishing");
    Check(CoopToolLoadout.ShouldUseToolStash(12,8,2)&&CoopToolLoadout.ShouldUseToolStash(24,7,2)&&
        !CoopToolLoadout.ShouldUseToolStash(24,8,2)&&!CoopToolLoadout.ShouldUseToolStash(12,0,1),"tool stashing requires two tools and a starter or crowded backpack");
    Check(!CoopBackpackPolicy.RoomForProduce(12,1)&&CoopBackpackPolicy.RoomForProduce(12,2)&&
        !CoopBackpackPolicy.RoomForProduce(24,2)&&CoopBackpackPolicy.RoomForProduce(24,3),
        "Starter backpacks need two free produce slots and upgraded backpacks need three");
    Check(new[]{"(O)309","(O)310","(O)311","(O)292","(O)891","(O)MossySeed"}.All(id=>!CoopBackpackPolicy.KeepSeed(id,24,5))&&
        !CoopBackpackPolicy.KeepSeed("(O)770",12,2)&&CoopBackpackPolicy.KeepSeed("(O)770",12,3)&&
        CoopBackpackPolicy.KeepSeed("(O)770",24,2)&&CoopBackpackPolicy.KeepSeed("(O)472",12,2),
        "Guest deposits tree seeds and releases Mixed Seeds only under starter backpack pressure");
    Check(CoopBackpackPolicy.HighValueFish(true,2,59)&&CoopBackpackPolicy.HighValueFish(true,4,100)&&
        CoopBackpackPolicy.HighValueFish(true,0,60)&&!CoopBackpackPolicy.HighValueFish(true,1,59)&&!CoopBackpackPolicy.HighValueFish(false,4,100),
        "Guest saves high quality or valuable fish for storage while ordinary fish remain snack candidates");
    CoopLegendaryFish[] eligible={new("(O)775","Glacierfish","Forest"),new("(O)682","Mutant Carp","Sewer")};
    JsonElement[] GuestFunctions(CoopPermissions perms)=>CoopToolCatalog.BuildTools(perms).Select(Function).ToArray();
    var gearSchema=GuestFunctions(new(){AllowSpending=true,DailyGoldLimit=0}).Single(f=>ToolName(f)=="coop.upgrade_gear").GetProperty("parameters");
    Check(!GuestFunctions(new(){AllowSpending=false,DailyGoldLimit=500}).Any(f=>ToolName(f)=="coop.upgrade_gear")&&
        !gearSchema.GetProperty("properties").EnumerateObject().Any()&&!Required(gearSchema).Any()&&
        !gearSchema.GetProperty("additionalProperties").GetBoolean(),
        "Guest gear schema depends on spending permission and takes no arguments");
    var guestFish=GuestFunctions(fishingPermissions).Single(f=>ToolName(f)=="coop.fish").GetProperty("parameters");
    foreach(var schema in new[]{HostParameters("host.fish"),guestFish}) {
        var props=schema.GetProperty("properties");
        Check(Required(schema).SequenceEqual(new[]{"location"})&&
            new[]{"location","target_fish"}.All(name=>{
                var field=props.GetProperty(name);
                return field.GetProperty("type").GetString()=="string"&&!field.TryGetProperty("enum",out _);
            }),"Fishing schema requires a location and allows an optional target_fish, both without dynamic enums");
    }
    var glacier=JsonSerializer.SerializeToElement(new{location="ForestLake",target_fish="(O)775",casts=3});
    var carp=JsonSerializer.SerializeToElement(new{location="Sewer",target_fish="(O)682"});
    var wrongMap=JsonSerializer.SerializeToElement(new{location="Beach",target_fish="(O)775"});
    var unknownFish=JsonSerializer.SerializeToElement(new{location="ForestLake",target_fish="(O)999"});
    var invalidTarget=JsonSerializer.SerializeToElement(new{location="ForestLake",target_fish=775});
    JsonElement[] OrdinaryFishing(string location)=>new[]{
        JsonSerializer.SerializeToElement(new{location}),
        JsonSerializer.SerializeToElement(new{location,target_fish=(string?)null}),
        JsonSerializer.SerializeToElement(new{location,target_fish=""}),
        JsonSerializer.SerializeToElement(new{location,target_fish=" \t"})
    };
    var ordinaryForest=OrdinaryFishing("ForestLake");
    var ordinarySewer=OrdinaryFishing("Sewer");
    foreach(var (role,resolve) in new (string,Func<JsonElement,CoopLegendaryFish[],(string Map,string Area,string Item,int Casts)?>)[]{
        ("Host",(args,fish)=>CoopHostDirector.ResolveHostFishCall(args,fish)),
        ("Guest",(args,fish)=>CoopToolCatalog.ResolveFishingCall(args,waterMaps,fish,1,8))
    }) {
        Check(ordinaryForest.All(args=>resolve(args,eligible)==("Forest","Lake","",4))&&
            ordinarySewer.All(args=>resolve(args,eligible)==null),
            $"{role} fishing treats absent, null or blank targets as ordinary fishing at available locations");
        Check(resolve(glacier,eligible)==("Forest","","(O)775",3)&&resolve(carp,eligible)==("Sewer","","(O)682",4)&&
            resolve(wrongMap,eligible)==null&&resolve(unknownFish,eligible)==null&&resolve(invalidTarget,eligible)==null,
            $"{role} targeted fishing requires an eligible fish ID and its matching location");
    }
    Check(CoopFarmBlueprint.PlantableSeasonSeeds("spring",11).Select(s=>s.Item).SequenceEqual(new[]{"(O)472","(O)475","(O)474","(O)473"})&&
        CoopFarmBlueprint.SeasonSeedPlan("spring",11).Count==0,"Spring 11 seeds remain plantable while offline mode saves for strawberries");
    Check(!CoopFarmBlueprint.MorningDirective("spring",false,"小克").Contains("矿洞",StringComparison.Ordinal)&&
        CoopFarmBlueprint.MorningDirective("spring",false,"Robin",mines:true).Contains("Robin，今天去矿洞",StringComparison.Ordinal),
        "Offline morning advice assigns mining by role, regardless of player name");
    var seedItems=new[]{"(O)472","(O)475"};
    var buildingIds=new[]{"Cabin","Coop"};
    var seedParameters=HostParameters("host.buy_seeds");
    var seedProperties=seedParameters.GetProperty("properties");
    var itemParameter=seedProperties.GetProperty("item");
    var countParameter=seedProperties.GetProperty("count");
    Check(Required(seedParameters).SequenceEqual(new[]{"item","count"})&&
        itemParameter.GetProperty("type").GetString()=="string"&&!itemParameter.TryGetProperty("enum",out _)&&
        countParameter.GetProperty("type").GetString()=="integer"&&countParameter.GetProperty("minimum").GetInt32()==1&&!countParameter.TryGetProperty("maximum",out _),
        "Host seed purchase schema requires a seed ID and a positive quantity without dynamic bounds");
    var buildParameters=HostParameters("host.build");
    var buildingParameter=buildParameters.GetProperty("properties").GetProperty("building_id");
    Check(Required(buildParameters).SequenceEqual(new[]{"building_id"})&&
        buildingParameter.GetProperty("type").GetString()=="string"&&!buildingParameter.TryGetProperty("enum",out _)&&
        !HostParameters("host.forage").GetProperty("properties").EnumerateObject().Any(),
        "Host construction requires a building ID without a dynamic enum, and forage takes no arguments");
    var farmTools=CoopHostDirector.AvailableHostTools(buySeeds:true,clearFarm:true,build:true,askHelp:true);
    bool Valid(string name,object args)=>CoopHostDirector.ValidHostCall(new(name,JsonSerializer.SerializeToElement(args)),
        farmTools,clearScopes,helpTasks,seedItems,buildingIds);
    Check(!Valid("host.mine",new{})&&!Valid("host.build","Cabin")&&
        Valid("host.clear_farm",new{scope="crops"})&&!Valid("host.clear_farm",new{scope="blueprint"})&&
        Valid("host.ask_help",new{task="water"})&&!Valid("host.ask_help",new{task="harvest"})&&
        Valid("host.build",new{building_id="Cabin"})&&!Valid("host.build",new{building_id="Barn"}),
        "Host rejects unavailable tools, malformed arguments, and unavailable scopes, tasks and buildings");
    Check(Valid("host.buy_seeds",new{item="(O)472",count=1})&&!Valid("host.buy_seeds",new{item="(O)473",count=1})&&
        new[]{0,-1}.All(count=>!Valid("host.buy_seeds",new{item="(O)472",count})),
        "Host seed purchases require an available seed and a positive count");
    var cabin=new CoopBuildingPlan("Cabin",61,21);
    var additional=new[]{(-2,0,1,2,true),(2,-1,2,1,false)};
    var clearance=BuildingPlanning.SiteClearanceTiles(new(cabin.X,cabin.Y),2,2,additional).ToArray();
    Check(clearance.Where(t=>!t.PassableOnly).Select(t=>t.Tile).ToHashSet().SetEquals(new FarmCell[]{
        new(61,21),new(62,21),new(61,22),new(62,22),new(63,20),new(64,20)}),
        "Building clearance requires buildable ground on the footprint and strict additional tiles");
    Check(clearance.Where(t=>t.PassableOnly).Select(t=>t.Tile).ToHashSet().SetEquals(new FarmCell[]{
        new(60,23),new(61,23),new(62,23),new(63,23),
        new(60,24),new(61,24),new(62,24),new(63,24),
        new(60,25),new(61,25),new(62,25),new(63,25),new(59,21),new(59,22)}),
        "Building clearance includes three apron rows, one tile wider on each side, and passable additional tiles");
    var blueprint=new CoopFarmBlueprint{Buildings=new[]{cabin},Facilities=new CoopPlacementPlan[]{
        new("(O)328",61,21),new("(O)329",60,25),new("(O)298",64,20),new("(O)329",60,22),new("(O)329",60,26)}};
    int DeferredFacilities(params CoopBuildingPlan[] built) {
        var pendingSites=blueprint.PendingBuildings(built)
            .SelectMany(b=>BuildingPlanning.SiteClearanceTiles(new(b.X,b.Y),2,2,additional)).Select(t=>t.Tile).ToHashSet();
        return blueprint.Facilities.Count(f=>pendingSites.Contains(new(f.X,f.Y)));
    }
    Check(DeferredFacilities()==3&&DeferredFacilities(cabin)==0,
        "Facilities overlap the pending footprint, apron and additional tiles only until the building exists");
    var customPlan=FarmhandPlanner.BuildResponsesPayload("model","Choose one host action.","host",new{time=900},
        FarmhandPlanner.ConvertToolsForResponses(hostTools),220);
    Check((string)customPlan["instructions"]=="Choose one host action.\n人格：host"&&((object[])customPlan["tools"]).Length==12,
        "Responses planning uses caller rules with the host tool catalog");
    return;
}
FarmhandChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});
LocalModelChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

if(args.Length==2&&args[0]=="--memory-replay"){MemoryRebuildChecks.Replay(args[1]);return;}

if(args.Length==2&&args[0]=="--observation-replay"){OperatingLoopChecks.Replay(args[1]);return;}
if(args.Length==2&&args[0]=="--reply-replay"){OperatingLoopChecks.ReplayReplies(args[1]);return;}
if(args.Length==2&&args[0]=="--decision-context-replay"){DecisionContextChecks.Replay(args[1]);return;}
PlantingAccountingChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});
OperatingRecoveryChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});
DecisionReviewChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});
OnDemandChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});
NativeToolChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});
DecisionContextChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

OperatingLoopChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

MemoryRebuildChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

LocalWalkChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});
ModelBudgetChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

ClearanceChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

AutonomyPolicyChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

Round4Checks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

CapacityChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

SurvivalChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

OperatingRevisionChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

BusinessChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

AutonomyDevelopmentChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

AutoplayChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

GoalChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

KnowledgeChecks.Run((value,label)=>{if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);});

void Check(bool value,string label){if(!value)throw new Exception(label);Console.WriteLine("PASS: "+label);}
void Reject(string json){try{Decision.Parse(json);throw new Exception("Invalid decision accepted");}catch(InvalidOperationException){}}
Reject("{\"decision\":\"accept\",\"speech\":\"好\",\"steps\":[]}");
Reject("{\"decision\":\"accept\",\"speech\":\"好\",\"steps\":[{\"skill\":\"teleport\",\"count\":1}]}");
Reject("{\"decision\":\"accept\",\"speech\":\"好\",\"steps\":[{\"skill\":\"mine\",\"count\":1000}]}");
Reject("{\"decision\":\"chat\",\"speech\":\"好\",\"steps\":[{\"skill\":\"mine\",\"count\":1}]}");
Reject("{\"decision\":\"accept\",\"speech\":\"好\",\"title\":null,\"steps\":[{\"skill\":\"rest\",\"count\":1}]}");
Console.WriteLine("PASS: unsafe/malformed plans rejected");
var proposal=Decision.Parse("{\"decision\":\"negotiate\",\"speech\":\"先挖两块，再一起休息？\",\"steps\":[{\"skill\":\"mine\",\"count\":2},{\"skill\":\"rest\",\"count\":1}]}");
var job=new Job {Steps=proposal.steps,Command="first"};
Check(!job.Advance() && job.Index==0 && job.DoneInStep==1 && job.Command==null,"first action does not fulfill promise");
var restored=JsonSerializer.Deserialize<Job>(JsonSerializer.Serialize(job))!;
Check(!restored.Advance() && restored.Index==1 && restored.DoneInStep==0,"save/restore preserves multi-action progress");
Check(restored.Advance() && restored.Status=="fulfilled" && restored.Completed==3,"promise fulfills only after every action");
var person=new Companion {Energy=3,Bond=1};person.Outcome("mine",true);
Check(person.Energy==0 && person.Bond==1,"individual actions do not multiply forced-commitment relationship cost");
person.Energy=99;person.Outcome("fish",false);Check(person.Energy==94,"fishing has a physical cost even when it satisfies interest");
person.Outcome("rest",false);Check(person.Energy==100,"rest restores energy without overflow");
var save=new SaveData {People=new(){["Abigail"]=new Companion{Proposal=proposal,Job=restored,Profile=Profile.Preset("钓鱼搭子")}}};
var loaded=JsonSerializer.Deserialize<SaveData>(JsonSerializer.Serialize(save))!;
Check(loaded.People["Abigail"].Job!.Status=="fulfilled" && loaded.People["Abigail"].Proposal!.decision=="negotiate","persona, proposal and memories serialize together");
person.Energy=20;person.NewDay(5);person.NewDay(5);
Check(person.Energy==20,"reloading the same day does not refill energy");
person.NewDay(6);person.NewDay(6);
Check(person.Energy==55,"new-day energy recovery happens once");

var fisher=new Companion{Profile=Profile.Preset("钓鱼搭子"),Energy=80};
fisher.Life.Tick(1,600,true,fisher.Profile);
var situation=new Situation{Day=1,Minute=600,Location="Beach",Fishing=true,NearPlayer=true};
Check(LifePlanner.Select(fisher,situation)!.Id=="fish","personal preference produces executable independent goal");
fisher.Energy=10;Check(LifePlanner.Select(fisher,situation)!.Id=="rest","real fatigue beats preferred leisure");
fisher.Energy=80;situation.Threat=true;Check(LifePlanner.Select(fisher,situation)!.Id=="defend","immediate danger overrides personal preference");
situation.Threat=false;fisher.Life.RetryAfter["fish"]=660;
Check(!LifePlanner.Options(fisher,situation).Any(o=>o.Id=="fish"),"failed goal is excluded until its retry window");
fisher.Life.Interest=50;fisher.Life.Tick(1,610,false,fisher.Profile);var value=fisher.Life.Interest;
fisher.Life.Tick(1,610,false,fisher.Profile);Check(value==fisher.Life.Interest,"paused clock does not inflate needs");
fisher.Life.Complete("fish",1,630,"实际钓鱼一次",true);
var roundTrip=JsonSerializer.Deserialize<Companion>(JsonSerializer.Serialize(fisher))!;
Check(roundTrip.Life.WishProgress==1 && roundTrip.Life.Experiences.Count==1,"personal wishes and evidence survive serialization");
situation.Minute=23*60;Check(!LifePlanner.Options(fisher,situation).Any(o=>o.Id=="fish"),"late night stops initiating new leisure or labor");

var traveller=new Companion{Profile=Profile.Preset("钓鱼搭子"),Energy=80};traveller.Life.Interest=90;
var travelSituation=new Situation{Day=1,Minute=900,Location="Farm",CanReachBeach=true,NearPlayer=true};
var trip=LifePlanner.Select(traveller,travelSituation)!;
Check(trip.Id=="beach_trip" && trip.Steps[0].location=="Beach","personal preference can form an independent cross-map goal");
travelSituation.CanReachBeach=false;Check(!LifePlanner.Options(traveller,travelSituation).Any(o=>o.Id=="beach_trip"),"cross-map wish requires a real route");

var worker=new Companion{Profile=Profile.Preset("农场伙伴"),Energy=80};
var farmSituation=new Situation{Day=1,Minute=600,Location="Farm",Refill=1,FarmProject=true,NearPlayer=true};
Check(LifePlanner.Select(worker,farmSituation)!.Id=="refill","available authorised machine supplies produce shared work");
farmSituation.Refill=0;farmSituation.Deposit=1;
Check(LifePlanner.Select(worker,farmSituation)!.Id=="deposit","leftover physical cargo has an executable storage goal");

var episodes=new List<Experience>{new(){Day=1,Minute=900,Summary="在海边钓鱼，收获0件"},new(){Day=20,Minute=800,Summary="浇水两次"},new(){Day=22,Minute=800,Summary="未来尚未发生的钓鱼"}};
var recall=MemoryRecall.Select(episodes,"还记得那次空军钓鱼吗",20,1);
Check(recall.Count==1 && recall[0].Day==1,"older relevant experience beats unrelated recent work and excludes future history");


var relation=new RelationshipState();relation.Apply("promise-1","promise_kept",1);relation.Apply("promise-1","promise_kept",1);
Check(relation.Trust==36 && relation.Cooperation==36,"replayed promise result cannot duplicate relationship reward");
var comfort=relation.Comfort;relation.Apply("quiet-1","quiet",1);relation.Apply("decline-1","declined",1);relation.Apply("fail-1","external_failure",1);
Check(relation.Comfort==comfort,"quiet mode, refusal and external failure do not penalise friendship");
relation.Apply("force-1","forced",1);relation.Apply("force-1","forced",1);
Check(relation.Comfort==comfort-2,"forced commitment affects relationship once, not once per action");
var social=new SocialState();social.Open(1,"hello","source-1");social.PlaySeconds=179;
Check(!social.CanOpen(1),"ordinary sharing cannot interrupt again before three minutes of active play");
social.PlaySeconds=180;Check(social.CanOpen(1),"sharing resumes after real active-play interval");social.Open(1,"second","source-2");
social.PlaySeconds=360;social.Open(1,"third","source-3");social.PlaySeconds=1000;Check(!social.CanOpen(1),"ordinary proactive openings capped at three per day");
social.Mode="quiet";Check(!social.CanOpen(2),"quiet mode persists across days without stopping autonomous work");
social.ObserveShared("a","fish","Beach",1,true);social.ObserveShared("a","fish","Beach",1,true);social.ObserveShared("b","fish","Beach",2,false);
Check(social.Habits.Count==1 && social.Habits[0].Days.Count==1 && !social.Habits[0].Confirmed,"only voluntary distinct-day participation suggests a habit; confirmation is separate");
social.PlayerNotes[1]="今天很开心";social.CloseDay(1,new[]{new Experience{Id="real-event",Day=1,Summary="收了一株作物"}},Array.Empty<SharedProject>());
social.CloseDay(1,Array.Empty<Experience>(),Array.Empty<SharedProject>());
Check(social.Diary.Count==1 && social.Diary[0].Sources.SequenceEqual(new[]{"real-event"}) && social.Diary[0].PlayerNote=="今天很开心","diary is sourced, idempotent and separates player notes");
social.Forget();Check(social.Topics.Count+social.Habits.Count+social.Diary.Count+social.Preferences.Count+social.PlayerNotes.Count==0,"forget clears derived memories as well as raw topics");
var migrated=JsonSerializer.Deserialize<SaveData>("{\"SchemaVersion\":2,\"People\":{\"Abigail\":{\"Energy\":70}}}")!;
Check(migrated.People["Abigail"].Social.Relationship.Trust==35 && migrated.FarmPolicy.DailyBudget==0,"old saves gain safe social defaults and no spending permission");
var checkpoint=new Job{Steps=new(){new(){skill="fish"}},RemainingSeconds=7,PartialReceipts=new(){"caught-before-pause"}};
var timedRestore=JsonSerializer.Deserialize<Job>(JsonSerializer.Serialize(checkpoint))!;
Check(timedRestore.RemainingSeconds==7 && timedRestore.PartialReceipts.Count==1,"interrupted timed activity survives serialization without replaying captured partial result");

var togetherReward=new SocialState();togetherReward.Relationship.Apply("joint-event","promise_kept",3);togetherReward.ObserveShared("joint-event","fish","Beach",3,true);
Check(togetherReward.Relationship.Trust==36 && togetherReward.Relationship.Comfort==41,"keeping a promise and shared time have independent idempotent effects");
var journal=new SocialState();
journal.CloseDay(2,new[]{new Experience{Id="rest-proof",Day=2,Skill="rest",Location="Farm",PlayerParticipated=true,Summary="internal command result"},new Experience{Id="fish:partial",Day=2,Skill="fish",Summary="钓鱼进行了 5 秒，安排还未结束"}},Array.Empty<SharedProject>());
Check(journal.Diary[0].Text.Contains("歇了一会儿") && journal.Diary[0].Text.Contains("安排还未结束") && !journal.Diary[0].Text.Contains("internal command"),"journal uses grounded natural language without turning partial work into completion");
