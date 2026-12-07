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
    private void RegisterFarmChests(Farm farm) {
        Point? primary=plan.SharedChest is {} shared?At(shared):null;
        var chests=farm.objects.Pairs.Where(p=>p.Value is Chest {QualifiedItemId:"(BC)130"} c&&CoopToolStorage.IsPlayerChest(c))
            .Select(p=>(Tile:p.Key.ToPoint(),Chest:(Chest)p.Value)).ToArray();
        bool NearHouse(Point tile)=>tile.X>=68&&tile.Y<=19;
        int outputs=OutputChests(farm,includeLocked:true).Count()+
            chests.Count(e=>e.Tile==primary&&e.Chest.modData.GetValueOrDefault(FarmhandHost.SharedChestKey)!="output");
        foreach(var (tile,chest) in chests.OrderBy(e=>Distance(e.Tile,primary??new Point(68,17)))) {
            string? existing=chest.modData.GetValueOrDefault(FarmhandHost.SharedChestKey);
            string role=tile==primary?"output":existing??"";
            if(NearHouse(tile)&&outputs<10&&role is "" or "tools") {
                role="output";outputs++;
            }
            if(role=="")role="tools";
            if(role!=existing) {
                chest.modData[FarmhandHost.SharedChestKey]=role;
                if(chest.playerChoiceColor.Value==Color.Black)
                    chest.playerChoiceColor.Value=role=="output"?new Color(208,146,77):new Color(94,153,180);
            }
            if(role=="output")host.RegisterSharedChest("Farm",tile.X,tile.Y);
        }
    }

    private bool SharedChest(Farm farm) {
        const string chestId="(BC)130",woodId="(O)388";
        var targets=plan.Facilities.Where(p=>p.Item==chestId);
        if(plan.SharedChest is {} primary)targets=targets.Prepend(new(chestId,primary.X,primary.Y,"Chest"));
        var sites=targets.Where(p=>Open(farm,new(p.X,p.Y))).ToArray();
        bool expanding=sites.Length==0;
        if(expanding) {
            var shared=OutputChests(farm,includeLocked:true).ToArray();
            if(shared.Length>=10||shared.Sum(e=>CoopToolStorage.FreeSlots(e.Chest))>=18)return false;
            var reserved=CropZoneTiles(farm).Concat(plan.Facilities.Concat(plan.FruitTrees).Select(p=>new Point(p.X,p.Y))).ToHashSet();
            foreach(var exit in PlayerExecutor.Exits(farm)) {
                reserved.Add(new(exit.X,exit.Y));
                reserved.Add(new(exit.X,exit.Y+1));
            }
            foreach(var building in farm.buildings) {
                int x=building.tileX.Value,y=building.tileY.Value;
                var humanDoor=building.humanDoor.Value;
                if(humanDoor.X>=0)reserved.Add(new(x+humanDoor.X,y+Math.Max(humanDoor.Y+1,building.tilesHigh.Value)));
                if(building.GetData()?.AnimalDoor is {Width:>0} door)
                    for(int dx=door.X;dx<door.Right;dx++)reserved.Add(new(x+dx,y+Math.Max(door.Bottom,building.tilesHigh.Value)));
                if(building is ShippingBin)
                    for(int dx=-1;dx<=building.tilesWide.Value;dx++)
                        for(int dy=-1;dy<=building.tilesHigh.Value;dy++)reserved.Add(new(x+dx,y+dy));
            }
            sites=(from x in Enumerable.Range(68,8) from y in Enumerable.Range(14,5)
                   let tile=new Point(x,y)
                   where !reserved.Contains(tile)&&Open(farm,tile)&&
                       farm.doesTileHaveProperty(x,y,"Action","Buildings")==null&&farm.doesTileHaveProperty(x,y,"TouchAction","Back")==null
                   orderby Distance(tile,Player.TilePoint)
                   select new CoopPlacementPlan(chestId,x,y,"Chest")).ToArray();
            if(sites.Length==0)return false;
        }
        bool hasChest=Stock(chestId)>0;
        int wood=Stock(woodId);
        int woodPrice=0;
        bool needsChestRoom=false;
        if(!hasChest) {
            if(!Player.craftingRecipes.ContainsKey("Chest"))return false;
            // Pulling exactly the missing wood can fill the last slot; crafting consumes that stack.
            if(Player.freeSpotsInInventory()==0) {
                if(wood<50)return false;
                needsChestRoom=!Player.Items.Any(i=>i?.QualifiedItemId==woodId&&i.Stack==50);
                if(needsChestRoom&&ClutterChest(farm).Chest!=null)return false;
            }
            if(wood<50&&wood+FarmChests(farm).Sum(p=>((Chest)p.Value).GetItemsForPlayer()
                .Where(i=>i?.QualifiedItemId==woodId).Sum(i=>i.Stack))<50) {
                woodPrice=CoopRobinMaterials.UnitPrice(woodId,Game1.year);
                if(!expanding||StrictStrawberryLock||!RobinShopOpen()||Player.Money<50*woodPrice+SeasonSeedReserve)return false;
            }
        }
        if(Crops(farm,buySeeds:false,urgentOnly:true))return true;
        if(needsChestRoom) {
            var stack=SelectChestRoomStack(Player.Items,woodId);
            return stack!=null&&Start("chest_room","player.ship_items",
                new{items=new[]{new{item=stack.QualifiedItemId,count=stack.Stack,quality=stack.Quality}}});
        }
        if(woodPrice>0)return Procure("ScienceHouse","Carpenter",woodId,50,woodPrice,keepGold:SeasonSeedReserve);
        if(!hasChest&&wood<50)return PullFarmChestItem(farm,woodId,50-wood);
        return sites.Any(target=>Place(farm,target with{Recipe="Chest"}));
    }

    private SObject? SelectChestRoomStack(IEnumerable<Item> items,string woodId)=>items.OfType<SObject>()
        .Where(o=>!o.questItem.Value&&o.canBeShipped()&&o.QualifiedItemId!=woodId&&(!config.CoopUseModel||o.Category!=-4))
        // Native shipping takes the first eligible stack of the requested item and quality.
        .DistinctBy(o=>(o.QualifiedItemId,o.Quality))
        .OrderBy(o=>o.QualifiedItemId=="(O)92"?0:1).ThenBy(o=>o.sellToStorePrice()*o.Stack).ThenBy(o=>o.Stack)
        .FirstOrDefault();

    internal static ToolKind ToolKindOf(Item? item)=>item switch {
        Axe=>ToolKind.Axe,Hoe=>ToolKind.Hoe,WateringCan=>ToolKind.WateringCan,Pickaxe=>ToolKind.Pickaxe,
        Tool tool when tool.isScythe()=>ToolKind.Scythe,FishingRod=>ToolKind.FishingRod,MeleeWeapon=>ToolKind.Weapon,
        _=>ToolKind.Other
    };

    private static int ToolSlot(ToolKind kind)=>Slot(i=>ToolKindOf(i)==kind);
    // Host tool checks only include farm chests; guests also check the cabin.
    private static bool HasFishingRod()=>HasTool(ToolKind.FishingRod);
    private static bool HasPickaxe()=>HasTool(ToolKind.Pickaxe);
    private static bool HasWeapon()=>HasTool(ToolKind.Weapon);
    private static bool HasTool(ToolKind kind)=>ToolSlot(kind)>=0||FindOwnedToolsInFarmChests(Game1.getFarm()).Any(e=>ToolKindOf(e.Tool)==kind);

    private static IEnumerable<(Point Tile,Chest Chest,Tool Tool)> FindOwnedToolsInFarmChests(Farm farm)=>
        from pair in farm.objects.Pairs where pair.Value is Chest c&&CoopToolStorage.IsPlayerChest(c)
        let chest=(Chest)pair.Value from tool in CoopToolStorage.OwnedTools(chest,Player) select (pair.Key.ToPoint(),chest,tool);

    private IEnumerable<(Point Tile,Chest Chest)> FarmToolStashes(Farm farm,int count,bool optionalOnly=false) {
        if(optionalOnly?count==0:!CoopToolLoadout.ShouldUseToolStash(Player.MaxItems,Player.freeSpotsInInventory(),count))yield break;
        Point? primary=plan.SharedChest is {} tile?At(tile):null;
        foreach(var pair in FarmChests(farm).OrderBy(p=>p.Key.ToPoint()==primary?2:
            p.Value.modData.GetValueOrDefault(FarmhandHost.SharedChestKey)=="tools"?0:1).ThenBy(p=>Distance(p.Key.ToPoint(),Player.TilePoint))) {
            var at=pair.Key.ToPoint();var chest=(Chest)pair.Value;
            if(CoopToolStorage.FreeSlots(chest)>=(optionalOnly?1:count))yield return (at,chest);
        }
    }

    private bool CanCarryTrip(string kind,int minFree,params ToolKind[] required) {
        int free=Player.freeSpotsInInventory()-required.Count(k=>ToolSlot(k)<0);
        if(free>=minFree)return true;
        if(Map!="Farm")return false;
        var farm=Game1.getFarm();
        int clutter=StashableSlots(farm).Count();
        if(clutter>0)free+=Math.Min(clutter,OutputChests(farm,includeFallback:true).Sum(e=>CoopToolStorage.FreeSlots(e.Chest)));
        if(free>=minFree)return true;
        int count=CoopToolStorage.StashSlots(Player,kind).Length;
        return free+count>=minFree&&FarmToolStashes(farm,count).Any();
    }

    private bool PrepareTripTools(HostTrip trip,int minFree,params ToolKind[] required) {
        var farm=Game1.getFarm();
        var missing=required.Where(k=>ToolSlot(k)<0).ToArray();
        if(Map=="Farm"&&Map!=trip.Map&&StashClutter(farm,minFree:6,stashOptionalTools:false)) {
            hostTrip=trip;return true;
        }
        bool stash=trip.Kind!="geodes"||Player.freeSpotsInInventory()<(trip.Map=="Blacksmith"?4:2);
        if(stash&&Map=="Farm"&&Map!=trip.Map&&(missing.Length==0||Player.freeSpotsInInventory()==0)) {
            foreach(var (tile,chest) in FarmToolStashes(farm,CoopToolStorage.StashSlots(Player,trip.Kind).Length))
                if(TransferFarmChest(farm,tile,chest,"stash_tools",(box,farmer)=>CoopToolStorage.StashLocked(box,farmer,trip.Kind))) {
                    hostTrip=trip;return true;
                }
        }
        if(missing.Length>0&&RetrieveFarmTools(farm,t=>missing.Contains(ToolKindOf(t)),reserve:minFree+missing.Length-1)) {
            hostTrip=trip;return true;
        }
        return false;
    }

    private bool RetrieveFarmTools(Farm farm,Func<Tool,bool>? needed=null,bool execute=true,int reserve=0) {
        if(Player.freeSpotsInInventory()==0)return false;
        foreach(var entry in FindOwnedToolsInFarmChests(farm).Where(e=>(needed==null||needed(e.Tool))&&!e.Chest.GetMutex().IsLocked())
            .DistinctBy(e=>e.Tile).OrderBy(e=>Distance(e.Tile,Player.TilePoint)))
            if(TransferFarmChest(farm,entry.Tile,entry.Chest,"withdraw_tools",(chest,farmer)=>CoopToolStorage.WithdrawLocked(chest,farmer,needed,reserve),execute))return true;
        return false;
    }

    private bool TransferFarmChest(Farm farm,Point tile,Chest chest,string kind,Action<Chest,Farmer> transfer,bool execute=true) {
        if(Map!="Farm")return Travel("Farm",execute);
        if(Distance(tile,Player.TilePoint)>1)return WalkAdjacent(tile,kind,execute);
        if(!execute)return true;
        chestTransferPending=true;
        var farmer=Player;
        var mutex=chest.GetMutex();
        mutex.RequestLock(()=>{
            try {
                if(OwnsInput()&&Player==farmer&&Game1.currentLocation==farm&&Distance(tile,farmer.TilePoint)<=1&&
                    ReferenceEquals(farm.objects.GetValueOrDefault(tile.ToVector2()),chest))transfer(chest,farmer);
            }finally{chestTransferPending=false;mutex.ReleaseLock();}
        },()=>chestTransferPending=false);
        return true;
    }

    private static bool OptionalFarmTool(ToolKind kind)=>kind is ToolKind.FishingRod or ToolKind.Weapon;

    private bool IsPreparedChestStock(string id)=>preparedChestStock.TryGetValue(id,out int stock)&&stock==Stock(id);

    private IEnumerable<int> StashableSlots(Farm farm) {
        int keptFoodSlot=FoodSlot(MissingBundleRequirements().ToArray());
        bool openCropTiles=CropZoneTiles(farm).Any(p=>EmptySoil(farm,p)||Tillable(farm,p)||DeadCrop(farm,p));
        var buildMaterials=build is {} pending?PlayerExecutor.ReadBuildNeeds(pending.Id).Materials:null;
        for(int slot=0;slot<Player.Items.Count;slot++)
            if(Player.Items[slot] is {} item&&item is not (Tool or SObject {questItem.Value:true})&&
                CoopFarmBlueprint.ShouldStashLooseItem(IsPreparedChestStock(item.QualifiedItemId)||
                    birthdayDishesPrepared>0&&birthdayPartyDoneDay!=Day&&IsBirthdayDish(item)&&BirthdayMealsReserved(),
                    buildMaterials?.ContainsKey(item.QualifiedItemId)==true,
                    openCropTiles&&PlantableCropSeed(farm,item.QualifiedItemId),slot==keptFoodSlot))yield return slot;
    }

    private (Point Tile,Chest Chest) ClutterChest(Farm farm)=>
        OutputChests(farm,includeFallback:true).FirstOrDefault(e=>CoopToolStorage.FreeSlots(e.Chest)>0);

    private bool StashClutter(Farm farm,int minFree=ClutterBagReserve,bool stashOptionalTools=true) {
        if(Map=="Farm")minFree=Math.Max(minFree,ClutterBagReserve);
        if(Player.freeSpotsInInventory()<minFree) {
            var (at,box)=ClutterChest(farm);
            if(box!=null&&StashableSlots(farm).Any())
                return TransferFarmChest(farm,at,box,"stash_clutter",(chest,farmer)=>{
                    foreach(int slot in StashableSlots(farm).ToArray())farmer.Items[slot]=chest.addItem(farmer.Items[slot]);
                });
        }
        if(!stashOptionalTools||Map!="Farm")return false;
        int count=CoopToolStorage.StashSlots(Player,OptionalFarmTool).Length;
        var (tile,toolChest)=FarmToolStashes(farm,count,optionalOnly:true).FirstOrDefault();
        return toolChest!=null&&TransferFarmChest(farm,tile,toolChest,"stash_tools",(chest,farmer)=>
            CoopToolStorage.StashLocked(chest,farmer,CoopToolStorage.StashSlots(farmer,OptionalFarmTool).Take(CoopToolStorage.FreeSlots(chest))));
    }

    internal static bool IsSharedSnack(Item? item)=>item is SObject {Edibility:>0,questItem.Value:false,bigCraftable.Value:false} o&&
        !(IsBirthdayDish(o)&&BirthdayMealsReserved())&&
        (IsMealOrFieldSnack(o)||o.QualifiedItemId is "(O)296" or "(O)153" or "(O)157" or "(O)399" or "(O)78" or "(O)196" or "(O)410");

    private bool ShareSnacks(Farm farm) {
        if(BirthdayMealsReserved())return false;
        var (tile,box)=OutputChests(farm).FirstOrDefault(shared=>CoopToolStorage.FreeSlots(shared.Chest)>0);
        if(box==null)return false;
        if(OutputChests(farm).SelectMany(e=>e.Chest.GetItemsForPlayer()).Where(IsSharedSnack).Sum(i=>i.Stack)>=3) {
            snackToShare=null;return false;
        }
        var mutex=box.GetMutex();
        if(snackToShare is {} id) {
            if(Slot(i=>i.QualifiedItemId==id)<0){snackToShare=null;return false;}
            if(Map!="Farm")return Travel("Farm");
            if(Distance(tile,Player.TilePoint)>1)return WalkAdjacent(tile,"share_snacks");
            chestTransferPending=true;
            var farmer=Player;
            mutex.RequestLock(()=>{
                try {
                    if(!OwnsInput()||Player!=farmer||Game1.currentLocation!=farm||Distance(tile,farmer.TilePoint)>1||
                        !ReferenceEquals(farm.objects.GetValueOrDefault(tile.ToVector2()),box))return;
                    snackToShare=null;
                    int slot=Slot(i=>i.QualifiedItemId==id);
                    if(slot<0||box.GetItemsForPlayer().Where(IsSharedSnack).Sum(i=>i.Stack)>=3)return;
                    var item=farmer.Items[slot];var snack=item.getOne();snack.Stack=1;
                    if(box.addItem(snack)!=null)return;
                    farmer.Items[slot]=item.ConsumeStack(1);
                    farmer.modData[LastSnackDayKey]=Day.ToString();
                    string name=id switch{"(O)403"=>"野外小食","(O)194"=>"荷包蛋",_=>"生鱼片"};
                    string who=PresentSisters() is {Length:>0} s?string.Join("、",s):"大家";
                    Milestone("snack:"+id,$"{Player.Name}第一次把{name}放进共享箱，留给{who}。",share:false);
                    if(config.CoopUseModel)ShareHighlight($"把刚准备好的{name}放进共享箱留给{who}了。");
                    else PublishHostSpeech(id switch {
                        "(O)403"=>$"{who}，箱里那块野外小食留着呢，肥鱼这回忍住没偷吃哦。",
                        "(O)194"=>$"给{who}煎了个荷包蛋放箱里啦，配口热白饭肯定香。",
                        _=>$"箱里有我刚做的生鱼片，{who}路过记得尝一口呀。"
                    });
                }finally{chestTransferPending=false;mutex.ReleaseLock();}
            },()=>chestTransferPending=false);
            return true;
        }
        if(int.TryParse(Player.modData.GetValueOrDefault(LastSnackDayKey),out int lastDay)&&Day-lastDay<2)return false;
        BundleNeed[]? missing=null;
        foreach(var (recipe,output,cooking) in new[]{("Fried Egg","(O)194",true),("Sashimi","(O)227",true),("Field Snack","(O)403",false)}) {
            if(cooking&&Player.HouseUpgradeLevel<1||!(cooking?Player.cookingRecipes:Player.craftingRecipes).ContainsKey(recipe))continue;
            var native=new CraftingRecipe(recipe,cooking);
            if(!native.doesFarmerHaveIngredientsInInventory())continue;
            missing??=MissingBundleRequirements().ToArray();
            var inputs=CapacityAdapter.Ingredients(Player,native);
            if(inputs.Any(p=>p.Key is SObject item&&!CanSpare(item,p.Value,missing))||
                !CapacityAdapter.After(Player,inputs,native.createItem()).Feasible)continue;
            if(Start("make_snack:"+output,cooking?"player.cook":"player.craft",new{recipe,count=1}))return true;
        }
        return false;
    }

    private bool ShareSurplusBars(Farm farm) {
        if(Map!="Farm")return false;
        bool shopWindow=Time is >=900 and <1630&&Player.toolBeingUpgraded.Value==null;
        int keep=shopWindow?5:0;
        var shared=OutputChests(farm,includeLocked:true).ToArray();
        foreach(string barId in new[]{"(O)334","(O)335","(O)336"}) {
            if(IsPreparedChestStock(barId))continue;
            int carried=Stock(barId);
            if(carried<(shopWindow?10:1))continue;
            var stock=shared.Select(e=>(e.Tile,e.Chest,Bars:e.Chest.GetItemsForPlayer().Sum(i=>i?.QualifiedItemId==barId?i.Stack:0))).ToArray();
            if(!shopWindow&&carried<3&&Time<2000) {
                int chestBars=stock.Sum(e=>e.Bars);
                if(chestBars>=5||chestBars+carried<5)continue;
            }
            var (tile,chest,_)=stock.OrderByDescending(e=>e.Bars).FirstOrDefault(e=>!e.Chest.GetMutex().IsLocked()&&
                (CoopToolStorage.FreeSlots(e.Chest)>0||e.Chest.GetItemsForPlayer().Any(i=>i?.QualifiedItemId==barId&&i.Stack<i.maximumStackSize())));
            if(chest==null)continue;
            return TransferFarmChest(farm,tile,chest,"share_bars",(box,farmer)=>{
                int remaining=Stock(barId)-keep;
                for(int slot=0;slot<farmer.Items.Count&&remaining>0;slot++) {
                    var item=farmer.Items[slot];
                    if(item?.QualifiedItemId!=barId)continue;
                    int count=Math.Min(remaining,item.Stack);
                    var bars=item.getOne();bars.Stack=count;
                    int moved=count-(box.addItem(bars)?.Stack??0);
                    if(moved==0)break;
                    farmer.Items[slot]=item.ConsumeStack(moved);
                    remaining-=moved;
                }
            });
        }
        return false;
    }

    private static IEnumerable<KeyValuePair<Vector2,SObject>> FarmChests(Farm farm,bool includeLocked=false)=>farm.objects.Pairs
        .Where(p=>p.Value is Chest c&&CoopToolStorage.IsPlayerChest(c)&&(includeLocked||!c.GetMutex().IsLocked()));

    private bool PullFarmChestItem(Farm farm,string qualifiedId,int shortage,bool execute=true) {
        if(shortage<=0)return false;
        bool hasStack=Player.Items.Any(i=>i?.QualifiedItemId==qualifiedId&&i.Stack<i.maximumStackSize());
        if(!hasStack&&Player.freeSpotsInInventory()==0)return false;
        foreach(var shared in OutputChests(farm,includeFallback:true)) {
            if(PullSharedChest(farm,shared,items=>{
                var batch=new List<(SObject,int)>();
                int left=shortage;
                foreach(var o in items.OfType<SObject>().Where(o=>o.QualifiedItemId==qualifiedId)) {
                    int take=Math.Min(left,o.Stack);
                    batch.Add((o,take));left-=take;
                    if(left==0)break;
                }
                return batch;
            },execute))return true;
        }
        return false;
    }

    private static int ReceiveRoom(Item item,int reserve)=>Player.freeSpotsInInventory()>reserve?item.maximumStackSize():
        Player.Items.Where(i=>i!=null&&i.canStackWith(item)).Sum(i=>Math.Max(0,i.maximumStackSize()-i.Stack));

    private bool PullSharedChest(Farm farm,(Point Tile,Chest Chest) shared,Func<IInventory,IEnumerable<(SObject Item,int Count)>> select,bool execute=true,int reserve=0,Action? received=null) {
        var (tile,chest)=shared;
        var mutex=chest.GetMutex();
        if(mutex.IsLocked()||!select(chest.GetItemsForPlayer()).Any(x=>ReceiveRoom(x.Item,reserve)>0))return false;
        if(Map!="Farm")return Travel("Farm",execute);
        if(Distance(tile,Player.TilePoint)>1)return WalkAdjacent(tile,"shared_chest",execute);
        if(!execute)return true;
        chestTransferPending=true;
        var farmer=Player;
        mutex.RequestLock(()=>{
            try {
                if(!OwnsInput()||Player!=farmer||Game1.currentLocation!=farm||Distance(tile,farmer.TilePoint)>1||
                    !ReferenceEquals(farm.objects.GetValueOrDefault(tile.ToVector2()),chest))return;
                var items=chest.GetItemsForPlayer();
                foreach(var (item,wanted) in select(items).ToArray()) {
                    int count=Math.Min(wanted,ReceiveRoom(item,reserve));
                    if(count==0)continue;
                    int index=items.IndexOf(item);
                    // A sister's ore has already been in her bag. Let the native
                    // pickup callback register this first ore for the host.
                    bool firstCopper=item.HasBeenInInventory&&item.QualifiedItemId=="(O)378"&&
                        !farmer.craftingRecipes.ContainsKey("Furnace")&&!farmer.hasOrWillReceiveMail("copperFound");
                    var transfer=count==item.Stack&&!firstCopper?item:item.getOne();
                    if(firstCopper)transfer.HasBeenInInventory=false;
                    transfer.Stack=count;
                    var leftover=farmer.addItemToInventory(transfer);
                    int moved=count-(leftover?.Stack??0);
                    // Only mark stock that actually reached the bag.
                    if(moved>0) {
                        preparedChestStock[item.QualifiedItemId]=Stock(item.QualifiedItemId);
                        received?.Invoke();
                    }
                    if(item==transfer)items[index]=leftover;
                    else {
                        item.Stack-=moved;
                        if(item.Stack==0)items[index]=null;
                    }
                }
                chest.clearNulls();
            }finally{chestTransferPending=false;mutex.ReleaseLock();}
        },()=>chestTransferPending=false);
        return true;
    }
}
