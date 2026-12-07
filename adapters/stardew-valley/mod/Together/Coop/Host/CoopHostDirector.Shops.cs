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
    private IEnumerable<string> ShopAndFurnish(Farm farm,bool execute) {
        foreach(string backpack in BackpackUpgrades(execute))yield return backpack;
        bool clintOpen=Time is >=900 and <1600&&!GameLocation.AreStoresClosedForFestival()&&AtShop("Clint","Blacksmith");
        if(clintOpen&&Player.toolBeingUpgraded.Value!=null&&Player.daysLeftForToolUpgrade.Value<=0&&Player.freeSpotsInInventory()>0&&
            Start("clint:claim","player.service",new{location="Blacksmith",service="claim_tool"},execute))yield return "领取升级工具(0g)";
        bool marnieOpen=!StrictStrawberryLock&&Time is >=900 and <1600&&Game1.shortDayNameFromDayOfSeason(Game1.dayOfMonth) is not ("Mon" or "Tue")&&
            AtShop("Marnie","AnimalShop")&&!GameLocation.AreStoresClosedForFestival();
        if(marnieOpen&&BuyHay(farm,execute) is {} hay)yield return hay;
        foreach(string core in PlaceFacilities(farm,plan.Facilities.Where(p=>CoreFacility(p)<int.MaxValue).OrderBy(CoreFacility),execute))yield return core;
        foreach(string gear in ShopToolUpgrades(farm,clintOpen,execute))yield return gear;
        if(TendAnimals(farm,execute))yield return "照料畜禽(0g)";
        if(marnieOpen&&Time<1530)
            foreach(string animal in Livestock(farm,execute))yield return animal;
        foreach(string bridge in RepairBeachBridge(farm,execute))yield return bridge;
        foreach(string materials in BuyClintMaterials(farm,clintOpen,execute))yield return materials;
        foreach(string upgrade in ShopUpgrades(farm,execute))yield return upgrade;
        if(CheckCart(execute))yield return "旅行商车";
        foreach(string facility in Furnish(farm,execute,skipPriority:true))yield return facility;
    }

    private bool CheckCart(bool execute=true) {
        if(StrictStrawberryLock||Time is <600 or >=2000||Game1.shortDayNameFromDayOfSeason(Game1.dayOfMonth) is not ("Fri" or "Sun")||
            Game1.getLocationFromName("Forest") is not Forest {travelingMerchantDay:true}||Player.freeSpotsInInventory()==0||
            Stock("(O)266")+Stock("(O)485")>0||Player.Money<=0)return false;
        foreach(string item in new[]{"(O)266","(O)485"}) {
            if(cartChecks.Contains(item))continue;
            if(execute)cartChecks.Add(item);
            if(Procure("Forest","Traveler",item,1,Player.Money,execute))return true;
        }
        return false;
    }

    private IEnumerable<string> BackpackUpgrades(bool execute) {
        if(StrictStrawberryLock||!PierreShopOpen()||!AtShop("Pierre","SeedShop"))yield break;
        int backpackReserve=Math.Max(config.CoopUseModel?0:600,SeasonSeedReserve);
        if(Player.MaxItems<24&&Player.Money>=2000+backpackReserve&&
            Start("backpack:24","player.upgrade_backpack",new{target_slots=24,budget=2000,keep_gold=backpackReserve},execute))
            yield return "24格背包(2000g)";
        if(Player.MaxItems==24&&Player.Money>=10000+backpackReserve&&
            Start("backpack:36","player.upgrade_backpack",new{target_slots=36,budget=10000,keep_gold=backpackReserve},execute))
            yield return "36格背包(10000g)";
    }

    private IEnumerable<string> ShopToolUpgrades(Farm farm,bool clintOpen,bool execute) {
        if(StrictStrawberryLock||Time is <900 or >=1700||GameLocation.AreStoresClosedForFestival())yield break;
        var owned=Player.Items.OfType<Tool>().Concat(FindOwnedToolsInFarmChests(farm).Select(e=>e.Tool)).ToArray();
        int toolReserve=Math.Max(config.CoopUseModel?0:1500,SeasonSeedReserve);
        var upgrades=clintOpen&&Player.toolBeingUpgraded.Value==null
            ?CoopGearUpgrades.ClintTools(guest:false,SafeWateringUpgrade(farm)).Where(u=>Player.Money>=u.Price+toolReserve&&
                Ready("clint:"+u.Item)&&owned.Where(t=>ToolKindOf(t)==u.Kind).Select(t=>t.UpgradeLevel).DefaultIfEmpty(-1).Max()==u.FromLevel).ToArray()
            :Array.Empty<CoopGearUpgrades.ClintTool>();
        Dictionary<string,int>? chestStock=null;
        foreach(var upgrade in upgrades) {
            int shortage=CoopGearUpgrades.BarsRequired-Stock(upgrade.Bars);
            string label=$"{ItemRegistry.GetDataOrErrorItem(upgrade.Item).DisplayName}({upgrade.Price}g)";
            bool Matches(Tool t)=>ToolKindOf(t)==upgrade.Kind&&t.UpgradeLevel==upgrade.FromLevel;
            if(shortage>0) {
                chestStock??=FarmChestStock(farm,includeLocked:true);
                if(chestStock.GetValueOrDefault(upgrade.Bars)>=shortage&&PullFarmChestItem(farm,upgrade.Bars,shortage,execute))
                    yield return "为"+label+"准备金属锭";
            } else if(!Player.Items.OfType<Tool>().Any(Matches)) {
                if(RetrieveFarmTools(farm,Matches,execute,reserve:Player.MaxItems))yield return "从农场工具箱取回"+label+"的待升级工具";
            } else if(UpgradeTool(upgrade,toolReserve,execute))yield return label;
        }
        if(Player.freeSpotsInInventory()>0&&AtShop("Willy","FishShop")&&
            CoopGearUpgrades.Rod(Player.FishingLevel,owned.OfType<FishingRod>().Select(r=>r.UpgradeLevel).DefaultIfEmpty().Max(),Player.Money-SeasonSeedReserve) is {} rod&&
            Procure("FishShop","FishShop",rod.Item,1,rod.Price,execute,keepGold:SeasonSeedReserve))
            yield return $"{ItemRegistry.GetDataOrErrorItem(rod.Item).DisplayName}({rod.Price}g)";
    }

    private IEnumerable<string> BuyClintMaterials(Farm farm,bool clintOpen,bool execute) {
        if(!clintOpen||StrictStrawberryLock||Player.toolBeingUpgraded.Value!=null||!farm.objects.Values.Any(o=>o.QualifiedItemId=="(BC)13"))yield break;
        var owned=Player.Items.OfType<Tool>().Concat(FindOwnedToolsInFarmChests(farm).Select(e=>e.Tool)).ToArray();
        int toolReserve=Math.Max(config.CoopUseModel?0:1500,SeasonSeedReserve);
        var chestStock=FarmChestStock(farm,includeLocked:true);
        int Total(string item)=>Stock(item)+chestStock.GetValueOrDefault(item);
        foreach(var upgrade in CoopGearUpgrades.ClintTools(guest:false,SafeWateringUpgrade(farm))) {
            if(Player.Money<upgrade.Price+toolReserve||!Ready("clint:"+upgrade.Item)||
                owned.Where(t=>ToolKindOf(t)==upgrade.Kind).Select(t=>t.UpgradeLevel).DefaultIfEmpty(-1).Max()!=upgrade.FromLevel)continue;
            int missingBars=CoopGearUpgrades.BarsRequired-Total(upgrade.Bars);
            if(missingBars<=0)continue;
            foreach(var (item,count) in new[]{(upgrade.Ore,5*missingBars-Total(upgrade.Ore)),(CoopClintMaterials.Coal,missingBars-Total(CoopClintMaterials.Coal))}) {
                if(count<=0)continue;
                int unitPrice=CoopClintMaterials.UnitPrice(item,Game1.year);
                int clintReserve=CoopGearUpgrades.CashReserve(Season,Game1.dayOfMonth);
                if(CoopClintMaterials.CanBuy(Player.Money,upgrade.Price,count*unitPrice,clintReserve)&&MaterialsFit(new[]{(item,count)})&&
                    Procure("Blacksmith","Blacksmith",item,count,unitPrice,execute,keepGold:upgrade.Price+clintReserve))
                    yield return $"购买{count}份{ItemRegistry.GetDataOrErrorItem(item).DisplayName}炼锭({count*unitPrice}g)";
            }
        }
    }

    private IEnumerable<string> RepairBeachBridge(Farm farm,bool execute) {
        if(StrictStrawberryLock||!Ready("beach:bridge")||Game1.getLocationFromName("Beach") is not Beach {bridgeFixed.Value:false})yield break;
        int shortage=300-Stock("(O)388");
        if(shortage<=0) {
            if(Start("beach:bridge","player.beach",new{mode="bridge"},execute))yield return "修复海滩东侧木桥(0g)";
        } else if(RobinShopOpen()&&PrepareRobinMaterials(farm,0,new[]{("(O)388",shortage)},Math.Max(2000,SeasonSeedReserve),execute))
            yield return "为海滩修桥准备木材";
    }

    private IEnumerable<string> ShopUpgrades(Farm farm,bool execute) {
        if(StrictStrawberryLock||!RobinShopOpen())yield break;
        bool model=config.CoopUseModel;
        int kitchenReserve=Math.Max(model?0:8000,SeasonSeedReserve);
        if((model||Day>=32)&&Player.HouseUpgradeLevel==0&&Player.daysUntilHouseUpgrade.Value<0&&Player.Money>=10000+kitchenReserve&&
            !farm.buildings.Any(b=>b.isUnderConstruction(ignoreUpgrades:false))) {
            int shortage=450-Stock("(O)388");
            if(shortage>0) {
                if(PrepareRobinMaterials(farm,10000,new[]{(Item:"(O)388",Count:shortage)},Math.Max(2000,kitchenReserve),execute))
                    yield return "为厨房升级准备木材";
            } else if(Start("kitchen","player.upgrade_house",new{budget=10000,keep_gold=kitchenReserve},execute))
                yield return "厨房升级(10000g)";
        }
        int recipeReserve=Math.Max(model?0:2000,SeasonSeedReserve);
        if(model||Player.Money>=2500) {
            foreach(var (recipe,item,budget) in RobinRecipes) {
                if(Player.Money>=budget+recipeReserve&&!Player.craftingRecipes.ContainsKey(recipe)&&plan.Facilities.Any(p=>p.Recipe==recipe||p.Item==item)&&
                    Start("recipe:"+recipe,"player.procure",new{location="ScienceHouse",shop="Carpenter",item,count=1,recipe=true,
                        max_unit_price=budget,budget,keep_gold=recipeReserve},execute))yield return $"{ItemRegistry.GetDataOrErrorItem(item).DisplayName}配方({budget}g)";
            }
        }
    }

    private bool UpgradeTool(CoopGearUpgrades.ClintTool upgrade,int keepGold,bool execute)=>Start("clint:"+upgrade.Item,"player.procure",
        new{location="Blacksmith",shop="ClintUpgrade",item=upgrade.Item,count=1,max_unit_price=upgrade.Price,budget=upgrade.Price,
            keep_gold=keepGold,trade_item=upgrade.Bars,trade_budget=CoopGearUpgrades.BarsRequired},execute);

    internal static bool AtShop(string owner,string location)=>Game1.getCharacterFromName(owner)?.currentLocation?.NameOrUniqueName==location;

    private static int GeodeCount()=>Player.Items.OfType<SObject>().Where(o=>Utility.IsGeode(o)).Sum(o=>o.Stack);
    private static int GeodeBatchSize(int count,int free)=>Math.Min(40,Math.Min(count,Math.Min(free-1,Player.Money/25)));

    private bool GeodesAndMuseum(Farm farm,out int goldCost,bool execute=true,bool allowSpending=true,string? destination=null) {
        goldCost=0;
        if(Time is <900 or >=MuseumClosingCutoff||StrictStrawberryLock||Utility.isFestivalDay()||
            GameLocation.AreStoresClosedForFestival())return false;
        int free=Player.freeSpotsInInventory();
        if(Time<1530&&destination is null or "Blacksmith"&&allowSpending&&Player.Money>=(config.CoopUseModel?100:500)&&
            AtShop("Clint","Blacksmith")&&Ready("geodes:open")) {
            int carried=GeodeCount();
            int total=carried+UncontestedChestStock(farm).Where(o=>Utility.IsGeode(o)).Sum(o=>o.Stack);
            if(total>=4) {
                var trip=new HostTrip("geodes","Blacksmith");
                int slotsNeeded=carried>=4?3:4;
                if(execute&&PrepareTripTools(trip,3)||OutputChests(farm,includeFallback:true).Any(shared=>PullSharedChest(farm,shared,
                    items=>items.OfType<SObject>().Where(o=>Utility.IsGeode(o)).Select(o=>(o,o.Stack)),execute,reserve:3))||
                    !execute&&free<slotsNeeded&&CanCarryTrip("geodes",slotsNeeded)) {
                    if(execute)hostTrip=trip;
                    goldCost=GeodeBatchSize(total,Math.Max(3,free))*25;
                    return true;
                }
                if(carried>=4&&free>=3&&Start("geodes:open","player.service",new{location=trip.Map,service="geodes"},execute)) {
                    goldCost=GeodeBatchSize(carried,free)*25;return true;
                }
            }
        }
        if(destination is null or "ArchaeologyHouse"&&Ready("museum:open")&&
            Game1.getLocationFromName("ArchaeologyHouse") is LibraryMuseum museum) {
            var carried=Player.Items.Where(i=>i!=null&&museum.isItemSuitableForDonation(i)).Select(i=>i.QualifiedItemId).ToHashSet();
            IEnumerable<SObject> NewDonations(IInventory items)=>items.OfType<SObject>()
                .Where(o=>!carried.Contains(o.QualifiedItemId)&&museum.isItemSuitableForDonation(o)).DistinctBy(o=>o.QualifiedItemId);
            var trip=new HostTrip("geodes","ArchaeologyHouse");
            var outputs=OutputChests(farm,includeFallback:true).Where(shared=>NewDonations(shared.Chest.GetItemsForPlayer()).Any()).ToArray();
            if((carried.Count>0||outputs.Length>0)&&execute&&PrepareTripTools(trip,2)||
                outputs.Any(shared=>PullSharedChest(farm,shared,items=>NewDonations(items).Select(o=>(o,1)),execute))) {
                if(execute)hostTrip=trip;
                return true;
            }
            return carried.Count>0&&Start("museum:open","player.service",new{location=trip.Map,service="museum_donate"},execute)||
                !execute&&free==0&&outputs.Length>0&&CanCarryTrip("geodes",1);
        }
        return false;
    }

    internal static bool IsMealOrFieldSnack(SObject item)=>item.QualifiedItemId=="(O)403"||item.Category==-7;
}
