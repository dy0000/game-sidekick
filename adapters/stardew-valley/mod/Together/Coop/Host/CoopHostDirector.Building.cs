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
    private bool NeedsBuildMaterials(Farm farm) {
        if(StrictStrawberryLock||ConstructionInProgress(farm))return false;
        var types=DataLoader.Buildings(Game1.content);
        return plan.PendingBuildings(ObservedBuildings(farm,types))
            .Where(b=>b.EarliestDay<=Day&&types.ContainsKey(b.Id))
            .Any(next=>{
                var (cost,materials)=PlayerExecutor.ReadBuildNeeds(next.Id);
                return Player.Money>=cost&&materials.Any(m=>m.Key is "(O)388" or "(O)390"&&Stock(m.Key)<m.Value);
            });
    }

    private static bool ConstructionInProgress(Farm farm)=>farm.buildings.Any(b=>b.isUnderConstruction()||b.daysUntilUpgrade.Value>0);
    private static bool RobinShopOpen()=>ShopHours()&&Game1.shortDayNameFromDayOfSeason(Game1.dayOfMonth)!="Tue"&&AtShop("Robin","ScienceHouse");

    private IEnumerable<(CoopBuildingPlan Building,BuildingData Data,int Cost,Dictionary<string,int> Materials)> PendingBuildingTargets(Farm farm) {
        var types=DataLoader.Buildings(Game1.content);
        foreach(var next in plan.PendingBuildings(ObservedBuildings(farm,types))) {
            if(!types.TryGetValue(next.Id,out var data))continue;
            var (cost,materials)=PlayerExecutor.ReadBuildNeeds(next.Id);
            yield return (next,data,cost,materials);
        }
    }

    private IEnumerable<CoopBuildingPlan> BuildableTargets(Farm farm,
        IEnumerable<(CoopBuildingPlan Building,BuildingData Data,int Cost,Dictionary<string,int> Materials)> pending) {
        if(StrictStrawberryLock||ConstructionInProgress(farm))yield break;
        bool robinOpen=RobinShopOpen();
        foreach(var (next,data,cost,materials) in pending)
            if(StartBuildingWork(farm,next,data,cost,materials,robinOpen,execute:false))yield return next;
    }

    private bool Build(Farm farm,string? preferredId=null,bool execute=true) {
        if(StrictStrawberryLock||ConstructionInProgress(farm))return false;
        bool robinOpen=RobinShopOpen();
        foreach(var (next,data,cost,materials) in PendingBuildingTargets(farm)) {
            if(preferredId!=null&&next.Id!=preferredId||!StartBuildingWork(farm,next,data,cost,materials,robinOpen,execute))continue;
            if(execute)build=next;
            return true;
        }
        return false;
    }

    private bool StartBuildingWork(Farm farm,CoopBuildingPlan next,BuildingData data,int cost,Dictionary<string,int> materials,bool robinOpen,bool execute) {
        int buildReserve=next.Id=="Cabin"?0:SeasonSeedReserve;
        if(next.EarliestDay>Day||Player.Money<cost+buildReserve||!Ready("build:"+next))return false;
        if(string.IsNullOrEmpty(data.BuildingToUpgrade)) {
            var at=new Point(next.X,next.Y);
            if(Clear(farm,BuildingPlanning.SiteClearanceTiles(data,at),execute))return true;
            if(!BuildingPlanning.Clear(farm,data,at,ignoreFarmer:Player))return false;
        } else if(!farm.buildings.Any(b=>b.buildingType.Value==data.BuildingToUpgrade&&Distance(new(b.tileX.Value,b.tileY.Value),new(next.X,next.Y))<=2))
            return false;
        if(!robinOpen||data.Builder!="Robin"||config.CoopUseModel&&
            (!Ready("robin:"+next)||!GameStateQuery.CheckConditions(data.BuildCondition,farm,Player,random:new Random(0))))return false;
        var shortages=materials.Select(m=>(Item:m.Key,Count:m.Value-Stock(m.Key))).Where(m=>m.Count>0).ToArray();
        if(shortages.Length>0)return PrepareRobinMaterials(farm,cost,shortages,Math.Max(2000,buildReserve),execute);
        return Start("robin:"+next,"player.service",new{service="build",location="ScienceHouse",blueprint=next.Id,budget=Player.Money-buildReserve},execute);
    }

    private bool PrepareRobinMaterials(Farm farm,int cost,(string Item,int Count)[] shortages,int reserve,bool execute) {
        if(!MaterialsFit(shortages))return false;
        var chestStock=FarmChestStock(farm);
        var needs=shortages.Select(m=>{
            int fromChest=Math.Min(m.Count,chestStock.GetValueOrDefault(m.Item));
            return (m.Item,FromChest:fromChest,ToBuy:m.Count-fromChest,Price:CoopRobinMaterials.UnitPrice(m.Item,Game1.year));
        }).ToArray();
        if(needs.Any(m=>m.ToBuy>0&&m.Price==0))return false;
        int missingCost=needs.Sum(m=>m.ToBuy*m.Price);
        if(missingCost>0&&!CoopRobinMaterials.CanBuy(Player.Money,cost,missingCost,reserve))return false;
        foreach(var m in needs)
            if(m.FromChest>0&&PullFarmChestItem(farm,m.Item,m.FromChest,execute))return true;
        foreach(var m in needs.Where(m=>m.ToBuy>0)) {
            int count=Math.Min(250,Math.Min(m.ToBuy,ReceiveRoom(ItemRegistry.Create(m.Item),0)));
            if(count>0&&Procure("ScienceHouse","Carpenter",m.Item,count,m.Price,execute,cost+reserve+missingCost-count*m.Price))return true;
        }
        return false;
    }

    private static Dictionary<string,int> FarmChestStock(Farm farm,bool includeLocked=false)=>FarmChests(farm,includeLocked)
        .SelectMany(p=>((Chest)p.Value).GetItemsForPlayer().OfType<SObject>())
        .GroupBy(i=>i.QualifiedItemId).ToDictionary(g=>g.Key,g=>g.Sum(i=>i.Stack));

    private static bool MaterialsFit((string Item,int Count)[] shortages) {
        int slotsNeeded=0;
        foreach(var (item,count) in shortages) {
            var stack=ItemRegistry.Create(item);
            int room=Player.Items.Where(i=>i!=null&&i.canStackWith(stack)).Sum(i=>i.maximumStackSize()-i.Stack);
            int stackSize=stack.maximumStackSize();
            slotsNeeded+=(Math.Max(0,count-room)+stackSize-1)/stackSize;
        }
        return slotsNeeded<=Player.freeSpotsInInventory();
    }

    private static int CoreFacility(CoopPlacementPlan target)=>target.Item switch {
        "(BC)13"=>0,"(O)621"=>1,"(BC)24"=>2,"(BC)16"=>3,"(BC)9"=>4,_=>int.MaxValue
    };

    private IEnumerable<string> PlaceFacilities(Farm farm,IEnumerable<CoopPlacementPlan> targets,bool execute) {
        var pendingSites=PendingBuildingTargets(farm).Where(p=>string.IsNullOrEmpty(p.Data.BuildingToUpgrade))
            .SelectMany(p=>BuildingPlanning.SiteClearanceTiles(p.Data,new(p.Building.X,p.Building.Y))).ToHashSet();
        foreach(var target in targets)
            if(target.Item!="(BC)130"&&!pendingSites.Contains(new(target.X,target.Y))&&!Placed(farm,target)&&Place(farm,target,execute))
                yield return $"摆放{ItemRegistry.GetDataOrErrorItem(target.Item).DisplayName}(0g)";
    }

    private bool CoreFarmReady(Farm farm)=>plan.CoreFarmReady(Player.MaxItems,
        farm.buildings.Where(b=>!b.isUnderConstruction(ignoreUpgrades:false)).Select(b=>b.buildingType.Value));

    private IEnumerable<string> Furnish(Farm farm,bool execute,bool allowSpending=true,bool skipPriority=false) {
        bool decor=CoreFarmReady(farm);
        foreach(string facility in PlaceFacilities(farm,plan.Facilities
            .Where(p=>!skipPriority||CoreFacility(p)==int.MaxValue)
            .Select(p=>(Target:p,Decor:CoopFarmBlueprint.IsDecorativeFacility(p.Item)))
            .Where(p=>decor||!p.Decor).OrderBy(p=>p.Decor).Select(p=>p.Target),execute))yield return facility;
        foreach(var tree in plan.FruitTrees) {
            var tile=new Point(tree.X,tree.Y);
            if(!Open(farm,tile)||FruitTree.IsGrowthBlocked(tile.ToVector2(),farm))continue;
            if(Stock(tree.Item)>0) {
                if(Start("orchard:"+tile,"player.orchard",new{location="Farm",mode="plant",item=tree.Item,count=1,tile=new{x=tile.X,y=tile.Y}},execute))
                    yield return $"种植{ItemRegistry.GetDataOrErrorItem(tree.Item).DisplayName}(0g)";
            } else if(PullFarmChestItem(farm,tree.Item,1,execute)) {
                yield return $"取出{ItemRegistry.GetDataOrErrorItem(tree.Item).DisplayName}(0g)";
            } else if(allowSpending&&!StrictStrawberryLock&&(config.CoopUseModel?PierreShopOpen():ShopHours())&&Player.freeSpotsInInventory()>0&&
                ItemRegistry.Create(tree.Item) is SObject sapling&&sapling.IsFruitTreeSapling()) {
                int price=sapling.salePrice()*2;
                int saplingReserve=SeasonSeedReserve;
                if(Player.Money>=Math.Max(config.CoopUseModel?price:2000,price+saplingReserve)&&Procure("SeedShop","SeedShop",tree.Item,1,config.CoopUseModel?price:Player.Money-saplingReserve,execute,keepGold:saplingReserve))
                    yield return $"购买{sapling.DisplayName}({price}g)";
            }
        }
    }

    private bool Place(Farm farm,CoopPlacementPlan target,bool execute=true) {
        var tile=new Point(target.X,target.Y);
        if(!Ready("place:"+tile)||!Ready("place_walk:"+tile))return false;
        var flowerSeed=CoopFarmBlueprint.DecorativeFlowerSeed(target.Item);
        if(flowerSeed!=null) {
            if(!Crop.TryGetData(flowerSeed[3..],out var crop)||!crop.Seasons.Contains(farm.GetSeason()))return false;
            int seedSlot=Slot(i=>i.QualifiedItemId==flowerSeed);
            bool soil=EmptySoil(farm,tile);
            if(!soil&&!Tillable(farm,tile))return false;
            if(seedSlot<0)return PullFarmChestItem(farm,flowerSeed,1,execute);
            return soil?Work("plant",seedSlot,new[]{tile},1,execute):Work("till",ToolSlot(ToolKind.Hoe),new[]{tile},1,execute,needed:t=>t is Hoe);
        }
        bool tapper=target.Item=="(BC)105";
        if(tapper&&(farm.terrainFeatures.GetValueOrDefault(tile.ToVector2()) is not Tree {growthStage.Value:>=5,stump.Value:false,tapped.Value:false} tree||
            tree.isTemporaryGreenRainTree.Value&&farm.GetSeason()==StardewValley.Season.Summer||
            tree.GetData()?.CanBeTapped()!=true||farm.objects.ContainsKey(tile.ToVector2())))return false;
        bool open=tapper||Open(farm,tile)||farm.terrainFeatures.GetValueOrDefault(tile.ToVector2()) is HoeDirt {crop:null}&&
            !farm.objects.ContainsKey(tile.ToVector2())&&ItemRegistry.Create(target.Item) is SObject o&&o.IsSprinkler();
        int slot=Slot(i=>i.QualifiedItemId==target.Item);
        if(slot>=0)return !open?Clear(farm,new[]{tile},execute):Map!="Farm"?Travel("Farm",execute):Approach(tile,"place","player.place",slot,execute);
        if(!open&&!CanClearFarm(farm,new[]{tile}))return false;
        if(PullFarmChestItem(farm,target.Item,1,execute))return true;
        string? recipeName=string.IsNullOrEmpty(target.Recipe)?target.Item switch {
            "(BC)13"=>"Furnace","(O)621"=>"Quality Sprinkler","(BC)24"=>"Mayonnaise Machine","(BC)16"=>"Cheese Press",
            "(BC)9"=>"Lightning Rod","(BC)8"=>"Scarecrow","(O)599"=>"Sprinkler","(O)645"=>"Iridium Sprinkler",
            "(BC)15"=>"Preserves Jar","(BC)12"=>"Keg","(BC)10"=>"Bee House","(BC)105"=>"Tapper",
            _=>RobinRecipes.FirstOrDefault(r=>r.Item==target.Item).Recipe
        }:target.Recipe;
        if(recipeName==null||!Player.craftingRecipes.ContainsKey(recipeName))return false;
        var recipe=new CraftingRecipe(recipeName);
        var crafted=recipe.createItem();
        if(crafted.QualifiedItemId!=target.Item)return false;
        if(!recipe.doesFarmerHaveIngredientsInInventory()) {
            var shortages=recipe.recipeList.Select(m=>(Item:ItemRegistry.QualifyItemId(m.Key)??m.Key,Required:m.Value))
                .Select(m=>(m.Item,Count:m.Required-Stock(m.Item))).Where(m=>m.Count>0).ToArray();
            var chestStock=FarmChestStock(farm);
            if(shortages.Any(m=>chestStock.GetValueOrDefault(m.Item)<m.Count))return false;
            return MaterialsFit(shortages)&&PullFarmChestItem(farm,shortages[0].Item,shortages[0].Count,execute);
        }
        return CapacityAdapter.After(Player,CapacityAdapter.Ingredients(Player,recipe),crafted).Feasible&&
            Start("craft:"+target.Item,"player.craft",new{recipe=recipeName,count=1},execute);
    }

    private static bool Open(Farm farm,Point p)=>farm.isTileOnMap(p.ToVector2())&&PlayerExecutor.StaticMapPassable(farm,p)&&
        !farm.objects.ContainsKey(p.ToVector2())&&!farm.terrainFeatures.ContainsKey(p.ToVector2())&&
        !farm.resourceClumps.Any(c=>c.occupiesTile(p.X,p.Y))&&farm.getBuildingAt(p.ToVector2())==null;
    private static bool Placed(Farm farm,CoopPlacementPlan p) {
        var tile=new Vector2(p.X,p.Y);
        // In 1.6 Fence inherits Object's (O) qualifier and keeps the fence item ID.
        if(farm.objects.GetValueOrDefault(tile)?.QualifiedItemId==p.Item)return true;
        return farm.terrainFeatures.GetValueOrDefault(tile) switch {
            Flooring floor=>ItemRegistry.QualifyItemId(floor.GetData()?.ItemId)==p.Item,
            Tree tree=>tree.treeType.Value==CoopFarmBlueprint.DecorativeTreeType(p.Item),
            Grass grass=>p.Item switch {
                "(O)297"=>grass.grassType.Value==Grass.springGrass,
                "(O)BlueGrassStarter"=>grass.grassType.Value==Grass.blueGrass,
                _=>false
            },
            HoeDirt {crop:{dead.Value:false} crop}=>CoopFarmBlueprint.DecorativeFlowerSeed(p.Item) is {} seed&&
                (crop.netSeedIndex.Value==seed[3..]||crop.indexOfHarvest.Value==p.Item[3..]),
            _=>false
        };
    }
    private static IEnumerable<CoopBuildingPlan> ObservedBuildings(Farm farm,Dictionary<string,BuildingData> types) {
        foreach(var b in farm.buildings.Where(b=>!b.isUnderConstruction()))
            for(string? type=b.buildingType.Value;!string.IsNullOrEmpty(type);type=types.GetValueOrDefault(type)?.BuildingToUpgrade)
                yield return new(type,b.tileX.Value,b.tileY.Value);
    }
}
