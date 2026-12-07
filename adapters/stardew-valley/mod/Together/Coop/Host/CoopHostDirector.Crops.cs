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
    private static bool NeedsCropSpace(Farm farm,Point[] cropZones)=>cropZones.Count(p=>Tillable(farm,p)||EmptySoil(farm,p))<24;

    private Point[] CropZoneTiles(Farm farm)=>plan.CropZones.SelectMany(z=>z.Tiles()).Distinct().Select(At)
        .Where(p=>farm.isTileOnMap(p.ToVector2())).ToArray();
    private IEnumerable<Point> BlueprintClearTiles()=>plan.ClearZones.SelectMany(z=>z.Tiles()).Select(At);
    private static bool IsDryCrop(HoeDirt dirt)=>dirt is {crop.dead.Value:false,state.Value:not HoeDirt.watered}&&!dirt.readyForHarvest();
    internal static (int Dry,int Ripe) FarmCropWorkload(Farm farm) {
        int dry=0,ripe=0;
        bool raining=farm.IsRainingHere();
        foreach(var soil in farm.terrainFeatures.Values.OfType<HoeDirt>()) {
            if(soil.readyForHarvest())ripe++;
            else if(!raining&&soil is {crop.dead.Value:false,state.Value:not HoeDirt.watered})dry++;
        }
        return (dry,ripe);
    }
    internal static bool SafeWateringUpgrade(Farm farm)=>CoopGearUpgrades.SafeWateringWindow(FarmCropWorkload(farm).Dry,
        farm.IsRainingHere(),Game1.weatherForTomorrow==Game1.weather_rain,Game1.dayOfMonth);
    private static bool DeadCrop(Farm farm,Point p)=>farm.terrainFeatures.GetValueOrDefault(p.ToVector2()) is HoeDirt {crop.dead.Value:true};
    private static bool EmptySoil(Farm farm,Point p)=>farm.terrainFeatures.GetValueOrDefault(p.ToVector2()) is HoeDirt {crop:null}&&
        !farm.objects.ContainsKey(p.ToVector2());
    private static bool Tillable(Farm farm,Point p)=>Open(farm,p)&&farm.doesTileHaveProperty(p.X,p.Y,"Diggable","Back")!=null;
    private static bool PlantableCropSeed(Farm farm,string id)=>CoopFarmBlueprint.PlantableForageSeed(id,Season)||
        id.StartsWith("(O)",StringComparison.Ordinal)&&PlantableCropDays(farm,id[3..]).HasValue;

    private static int? PlantableCropDays(Farm farm,string seedId) {
        if(!Crop.TryGetData(seedId,out var crop)||!crop.Seasons.Contains(farm.GetSeason()))return null;
        int days=crop.DaysInPhase.Sum();
        return days<=28-Game1.dayOfMonth?days:null;
    }

    private bool Crops(Farm farm,bool buySeeds,bool execute=true,bool urgentOnly=false) {
        var tiles=CropZoneTiles(farm);
        if(tiles.Length==0)return false;
        HoeDirt? Soil(Point p)=>farm.terrainFeatures.GetValueOrDefault(p.ToVector2()) as HoeDirt;
        var dry=tiles.Where(p=>Soil(p) is {} d&&IsDryCrop(d)).ToArray();
        int canSlot=Slot(i=>i is WateringCan);
        bool waterNow=!farm.IsRainingHere()&&dry.Length>0&&Player.Stamina>=32;
        bool deferWater=!urgentOnly&&Time<1500&&dry.Length<48&&Player.Stamina>25;
        bool TryWater() {
            int water=canSlot>=0?((WateringCan)Player.Items[canSlot]).WaterLeft:24;
            if(water>0&&Work("water",canSlot,dry,water,execute,needed:t=>t is WateringCan))return true;
            if(water==0&&Refill(farm,canSlot,execute))return true;
            return false;
        }
        if(waterNow&&!deferWater&&TryWater())return true;
        if(Player.freeSpotsInInventory()>0) {
            var ripe=tiles.Where(p=>Soil(p)?.readyForHarvest()==true).ToArray();
            bool NeedsScythe(Point p)=>Soil(p)?.crop?.GetHarvestMethod()==HarvestMethod.Scythe;
            int scythe=ToolSlot(ToolKind.Scythe);
            if(Work("harvest",-1,ripe.Where(p=>scythe>=0||!NeedsScythe(p)),execute:execute))return true;
            if(scythe<0&&Work("harvest",-1,ripe.Where(NeedsScythe),execute:execute,needed:t=>t.isScythe()))return true;
        }
        if(urgentOnly)return false;
        if(Work("clear_dead",ToolSlot(ToolKind.Scythe),tiles.Where(p=>Soil(p)?.crop?.dead.Value==true),execute:execute,needed:t=>t.isScythe()))return true;
        if(Player.Stamina<=25)return false;
        if(PlayerExecutor.HasHomeGift()&&Start("starter_seeds","player.collect_home_gifts",new{},execute))return true;
        var holes=tiles.Where(p=>EmptySoil(farm,p)).ToArray();
        var untiled=tiles.Where(p=>Tillable(farm,p)).ToArray();
        if(holes.Length+untiled.Length==0)return waterNow&&TryWater();
        string? priority=Season switch{"spring" when Game1.dayOfMonth<=20=>"(O)745","summer" when Game1.dayOfMonth<=19=>"(O)485",_=>null};
        bool Plantable(string id)=>PlantableCropSeed(farm,id);
        foreach(int seeds in Enumerable.Range(0,Player.Items.Count)
            .Where(i=>Player.Items[i] is {} item&&Plantable(item.QualifiedItemId))
            .OrderByDescending(i=>Player.Items[i].QualifiedItemId==priority)) {
            int count=Player.Items[seeds].Stack;
            if(Work("plant",seeds,holes,count,execute)||Work("till",ToolSlot(ToolKind.Hoe),untiled,count,execute,needed:t=>t is Hoe))return true;
        }
        if(waterNow&&TryWater())return true;
        if(holes.Any(p=>Ready("plant:"+p))||untiled.Any(p=>Ready("till:"+p))) {
            foreach(var stored in FarmChestStock(farm).Where(s=>Plantable(s.Key)&&Stock(s.Key)==0).OrderByDescending(s=>s.Key==priority))
                if(PullFarmChestItem(farm,stored.Key,Math.Min(stored.Value,holes.Length+untiled.Length),execute))return true;
        }
        if(!buySeeds)return false;
        var seedsForSale=AffordableSeasonSeeds(farm,holes.Length+untiled.Length).ToArray();
        if(seedsForSale.Length==0)return false;
        int offset=Season=="spring"?(Game1.dayOfMonth/3)%seedsForSale.Length:0;
        var (seed,maxAffordable)=seedsForSale[offset];
        return Procure("SeedShop","SeedShop",seed.Item,Math.Min(12,maxAffordable),seed.Price,execute);
    }

    private static IEnumerable<(CoopSeedPlan Seed,int Stock)> PierreSeedStock(Farm farm) {
        if(!DataLoader.Shops(Game1.content).TryGetValue("SeedShop",out var shop)) {
            foreach(var seed in CoopFarmBlueprint.PlantableSeasonSeeds(Season,Game1.dayOfMonth))
                yield return (seed,int.MaxValue);
            yield break;
        }
        if(shop.Currency!=0)yield break;
        foreach(var (item,offer) in ShopBuilder.GetShopStock("SeedShop",shop)) {
            if(item is SObject {IsRecipe:false,Stack:1} seed&&offer is {Price:>0,Stock:>0,TradeItem:null}&&
                offer.ActionsOnPurchase?.Count is not >0&&PlantableCropDays(farm,seed.ItemId) is int days)
                yield return (new(seed.QualifiedItemId,offer.Price,days),offer.Stock);
        }
    }

    private IEnumerable<(CoopSeedPlan Seed,int MaxAffordable)> AffordableSeasonSeeds(Farm farm,int openTiles) {
        if(StrictStrawberryLock||!PierreShopOpen()||openTiles==0)yield break;
        int freeSlots=Player.freeSpotsInInventory();
        foreach(var (seed,stock) in PierreSeedStock(farm)) {
            if(Player.Money<seed.Price||!Ready("buy:SeedShop:"+seed.Item))continue;
            int room=freeSlots*999+Player.Items.Where(i=>i?.QualifiedItemId==seed.Item&&i.Stack<i.maximumStackSize())
                .Sum(i=>i.maximumStackSize()-i.Stack);
            int maxBuy=Math.Min(999,Math.Min(stock,Math.Min(room,Math.Min(openTiles,Player.Money/seed.Price))));
            if(maxBuy>0)yield return (seed,maxBuy);
        }
    }

    private bool BuySeeds(Farm farm,string item,int count) {
        int openTiles=CropZoneTiles(farm).Count(p=>EmptySoil(farm,p)||Tillable(farm,p)||DeadCrop(farm,p));
        foreach(var (seed,maxAffordable) in AffordableSeasonSeeds(farm,openTiles))
            if(seed.Item==item)return Procure("SeedShop","SeedShop",item,Math.Clamp(count,1,maxAffordable),seed.Price);
        return false;
    }

    private bool Refill(Farm farm,int slot,bool execute) {
        if(Map!="Farm")return Travel("Farm",execute);
        var layer=farm.Map.Layers[0];
        var spots=from y in Enumerable.Range(0,layer.LayerHeight) from x in Enumerable.Range(0,layer.LayerWidth)
                  where farm.CanRefillWateringCanOnTile(x,y) select new Point(x,y);
        foreach(var tile in spots.OrderBy(p=>Distance(p,Player.TilePoint)).Take(24))
            if(Approach(tile,"refill","player.use_tool",slot,execute))return true;
        return false;
    }

    private bool CanClearFarm(Farm farm,IEnumerable<Point> points)=>Clear(farm,points,execute:false);
    private bool Clear(Farm farm,IEnumerable<Point> points,bool execute=true) {
        var steps=(from p in points.Distinct().OrderBy(p=>Distance(p,Player.TilePoint)) where farm.isTileOnMap(p.ToVector2())
                   let at=p.ToVector2() let obj=farm.objects.GetValueOrDefault(at) let terrain=farm.terrainFeatures.GetValueOrDefault(at)
                   let clump=farm.resourceClumps.FirstOrDefault(c=>c.occupiesTile(p.X,p.Y))
                   let rule=clump==null?null:ResourceRules.Clump(clump.parentSheetIndex.Value)
                   let skill=rule!=null?"break_clump":terrain is Grass?"grass":terrain is Tree {tapped.Value:false} t?t.growthStage.Value>=5?"chop":"prune":"clear"
                   let kind=rule is {} need?(need.Tool=="axe"?ToolKind.Axe:ToolKind.Pickaxe):
                       skill is "chop" or "prune"||obj?.IsTwig()==true?ToolKind.Axe:
                       skill=="grass"||obj?.IsWeeds()==true?ToolKind.Scythe:obj?.BaseName=="Stone"?ToolKind.Pickaxe:ToolKind.Other
                   let level=rule?.Level??0
                   let key=ClearKey(clump?.Tile.ToPoint()??p)
                   where kind!=ToolKind.Other&&(kind==ToolKind.Scythe||Player.Stamina>=32)&&Ready(key)
                   let slot=Slot(i=>i is Tool tool&&tool.UpgradeLevel>=level&&ToolKindOf(tool)==kind)
                   select (p,skill,slot,key,kind,level)).DistinctBy(t=>t.key).ToArray();
        var ready=steps.Where(t=>t.slot>=0).Take(16).ToArray();
        if(ready.Length==0)return steps.Length>0&&RetrieveFarmTools(farm,
            tool=>steps.Any(t=>ToolKindOf(tool)==t.kind&&tool.UpgradeLevel>=t.level),execute);
        if(Map!="Farm")return Travel("Farm",execute);
        if(!execute)return true;
        clearBatch=ready.SelectMany(t=>new[]{t.key,ClearKey(t.p)}).Distinct().ToArray();
        if(Start(ready[0].key,"player.work",new{skill="clear",reserve_stamina=ready.All(t=>t.kind==ToolKind.Scythe)?0:25,
            tiles=ready.Select(t=>new{x=t.p.X,y=t.p.Y}),steps=ready.Select(t=>new{t.skill,t.slot})}))return true;
        clearBatch=Array.Empty<string>();return false;
    }
}
