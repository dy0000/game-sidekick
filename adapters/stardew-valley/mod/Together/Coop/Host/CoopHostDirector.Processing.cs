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
    // Hosts choose the first spare edible slot; guests score options by price and stamina.
    private static int FoodSlot(BundleNeed[] missing)=>Slot(i=>i is SObject food&&food.QualifiedItemId!="(O)266"&&
        NativeFoodRules.Block(food)==null&&CanSpare(food,1,missing));
    private bool Eat(BundleNeed[] missing)=>FoodSlot(missing) is int slot&&slot>=0&&Start("eat","player.eat",new{slot});

    private static IEnumerable<GameLocation> FarmProductionLocations(Farm farm)=>new GameLocation[]{farm}.Concat(
        farm.buildings.Where(b=>!b.isUnderConstruction()).Select(b=>b.GetIndoors()).OfType<Shed>());

    private static bool IdleProcessor(SObject machine)=>machine.heldObject.Value==null&&machine.QualifiedItemId is
        "(BC)12" or "(BC)15" or "(BC)24" or "(BC)16" or "(BC)13";

    private static bool CanLoad(GameLocation location,SObject machine,Item item,int reserve=0)=>
        machine.GetMachineData() is {} data&&MachineDataUtility.HasAdditionalRequirements(Player.Items,data.AdditionalConsumedItems,out _)&&
        MachineDataUtility.TryGetMachineOutputRule(machine,data,MachineOutputTrigger.ItemPlacedInMachine,item,Player,location,out _,out var trigger,out _,out _)&&
        item.Stack-reserve>=trigger.RequiredCount;

    private static bool KeepForProcessing(SObject item,GameLocation[] locations)=>item.Category is -75 or -79&&item.Price>=100&&
        locations.Any(l=>l.objects.Values.Any(m=>m.QualifiedItemId is "(BC)12" or "(BC)15"&&IdleProcessor(m)&&CanLoad(l,m,item)));

    private bool Smelt(Farm farm,GameLocation[] locations,bool execute=true) {
        const string furnace="(BC)13",coal="(O)382";
        if(Player.freeSpotsInInventory()>0)
            foreach(var location in locations.Where(l=>l.objects.Values.Any(m=>m.QualifiedItemId==furnace&&m.readyForHarvest.Value)))
                if(Start("collect_furnace:"+location.NameOrUniqueName,"player.machine",
                    new{mode="collect",location=location.NameOrUniqueName,machine=furnace,count=0},execute))return true;

        var idle=locations.Select(l=>(Location:l,Count:l.objects.Values.Count(m=>m.QualifiedItemId==furnace&&IdleProcessor(m))))
            .Where(e=>e.Count>0).ToArray();
        if(idle.Length==0)return false;
        var supplies=FarmChestStock(farm);
        int carriedCoal=Stock(coal),totalCoal=carriedCoal+supplies.GetValueOrDefault(coal);
        if(totalCoal==0)return false;
        var ores=new[]{"(O)378","(O)380","(O)384","(O)386","(O)909"}.Select(id=>(Id:id,Carried:Stock(id))).ToArray();
        foreach(var (location,slots) in idle) {
            foreach(var ore in ores.Select(o=>(o.Id,o.Carried,Batches:Math.Min(Math.Min(slots,totalCoal),(o.Carried+supplies.GetValueOrDefault(o.Id))/5)))
                .Where(o=>o.Batches>0).OrderByDescending(o=>o.Batches)) {
                string key=$"load:{location.NameOrUniqueName}:{furnace}:{ore.Id}";
                if(!Ready(key))continue;
                var shortages=new[]{(Item:ore.Id,Count:ore.Batches*5-ore.Carried),(Item:coal,Count:ore.Batches-carriedCoal)}
                    .Where(m=>m.Count>0).ToArray();
                if(shortages.Length==0) {
                    if(Start(key,"player.machine",new{mode="load",location=location.NameOrUniqueName,machine=furnace,item=ore.Id,count=0},execute))return true;
                } else if(MaterialsFit(shortages)&&shortages.Any(m=>PullFarmChestItem(farm,m.Item,m.Count,execute)))return true;
            }
        }
        return false;
    }

    private bool ProcessArtisanGoods(Farm farm,GameLocation[] locations,BundleNeed[] missing,bool execute=true) {
        bool room=Player.freeSpotsInInventory()>0;
        const string resin="(O)725";
        if(room) {
            foreach(var tap in farm.objects.Pairs.Where(p=>p.Value.readyForHarvest.Value&&
                p.Value.heldObject.Value?.QualifiedItemId is "(O)725" or "(O)724" or "(O)726"&&farm.terrainFeatures.GetValueOrDefault(p.Key) is Tree)) {
                string output=tap.Value.heldObject.Value!.QualifiedItemId;
                if(Start("tap_collect:"+output,"player.tap_tree",new{location="Farm",output},execute))return true;
            }
            foreach(var location in locations.Where(l=>l.objects.Values.Any(m=>m.readyForHarvest.Value&&m.GetMachineData()!=null)))
                if(Start("collect:"+location.NameOrUniqueName,"player.machine",new{mode="collect",location=location.NameOrUniqueName},execute))return true;
        }
        var stored=UncontestedChestStock(farm);
        var processors=locations.SelectMany(location=>location.objects.Values.Where(IdleProcessor).Select(machine=>(location,machine))).ToArray();
        foreach(var (location,machine) in processors)
            foreach(var input in Player.Items.OfType<SObject>().DistinctBy(o=>o.QualifiedItemId)) {
                int reserve=BundleReservations(input.QualifiedItemId,input.Category,missing,stored)
                    .Where(n=>input.Quality>=n.Quality).Select(n=>n.Count).DefaultIfEmpty().Max();
                if(!CanLoad(location,machine,input,reserve))continue;
                if(Start($"load:{location.NameOrUniqueName}:{machine.QualifiedItemId}:{input.QualifiedItemId}","player.machine",
                    new{mode="load",location=location.NameOrUniqueName,machine=machine.QualifiedItemId,item=input.QualifiedItemId,
                        count=machine.QualifiedItemId=="(BC)13"&&reserve==0?0:1},execute))return true;
            }
        if(Stock("(BC)105")>0&&farm.terrainFeatures.Pairs.Any(p=>p.Value is Tree {treeType.Value:"1",growthStage.Value:>=5,stump.Value:false,tapped.Value:false}&&
            !farm.objects.ContainsKey(p.Key))&&Start("tap_install","player.tap_tree",new{location="Farm",output=resin},execute))return true;
        return processors.Length>0&&OutputChests(farm,includeFallback:true).Any(shared=>PullSharedChest(farm,shared,
            items=>WithdrawBatch(items,missing,o=>true,UncontestedChestStock(farm,shared.Chest))
                .Where(x=>processors.Any(p=>CanLoad(p.location,p.machine,x.Item,x.Item.Stack-x.Count))).Take(1),execute));
    }

    private IEnumerable<(Point Tile,Chest Chest)> OutputChests(Farm farm,bool includeLocked=false,bool includeFallback=false) {
        Point? primary=plan.SharedChest is {} tile?At(tile):null;
        return FarmChests(farm,includeLocked).Select(p=>(Tile:p.Key.ToPoint(),Chest:(Chest)p.Value,
                Shared:p.Value.modData.GetValueOrDefault(FarmhandHost.SharedChestKey)=="output"))
            .Where(p=>p.Shared||includeFallback).OrderBy(p=>p.Shared?(p.Tile==primary?0:1):2)
            .ThenBy(p=>p.Shared?0:Distance(p.Tile,Player.TilePoint)).Select(p=>(p.Tile,p.Chest));
    }

    private IEnumerable<SObject> UncontestedChestStock(Farm farm,Chest? except=null)=>OutputChests(farm,includeFallback:true)
        .Where(shared=>shared.Chest!=except).SelectMany(shared=>shared.Chest.GetItemsForPlayer().OfType<SObject>());

    private static IEnumerable<(int Quality,int Count)> BundleReservations(string id,int category,BundleNeed[] missing,IEnumerable<SObject> stored)=>
        missing.Where(n=>n.Area!=CommunityCenter.AREA_Vault&&CoopFarmBlueprint.MatchesBundle(n.Item,id,category))
            .Select(n=>(n.Quality,Count:n.Count-stored.Where(o=>o.QualifiedItemId==id&&n.Matches(o)).Sum(o=>o.Stack))).Where(n=>n.Count>0);

    private static IEnumerable<(SObject Item,int Count)> WithdrawBatch(IEnumerable<Item> contents,BundleNeed[] missing,Func<SObject,bool> include,IEnumerable<SObject>? stored=null) {
        foreach(var group in contents.OfType<SObject>().Where(o=>!o.questItem.Value&&include(o)).GroupBy(o=>o.QualifiedItemId)) {
            int remaining=CoopFarmBlueprint.BundleSurplus(group.Select(o=>(o.Quality,o.Stack)),
                BundleReservations(group.Key,group.First().Category,missing,stored??Array.Empty<SObject>()));
            foreach(var item in group.OrderBy(o=>o.Quality)) {
                if(remaining==0)break;
                int count=Math.Min(remaining,item.Stack);remaining-=count;
                yield return (item,count);
            }
        }
    }

    private bool IsSurplusSellable(SObject o,GameLocation[] locations)=>!(o.Edibility>0&&IsMealOrFieldSnack(o))&&o.canBeShipped()&&
        CoopFarmBlueprint.EligibleSurplus(o.QualifiedItemId,o.Category,o.isForage(),KeepForProcessing(o,locations));

    private (int Gold,int FishCount,int FishGold,int TrashStacks) SurplusInChests(Farm farm,GameLocation[] locations,BundleNeed[] missing) {
        int gold=0,fishCount=0,fishGold=0,trashStacks=0;
        foreach(var (item,count) in WithdrawBatch(UncontestedChestStock(farm),missing,o=>IsSurplusSellable(o,locations))) {
            int value=Math.Max(0,item.sellToStorePrice())*count;
            gold+=value;
            if(item.Category==-4){fishCount+=count;fishGold+=value;}
            if(item.Category==-20)trashStacks++;
        }
        return (gold,fishCount,fishGold,trashStacks);
    }

    private bool ShipCarriedSurplus(Farm farm,GameLocation[] locations,BundleNeed[] missing,bool execute=true) {
        bool Sell(SObject o)=>IsSurplusSellable(o,locations);
        var lines=WithdrawBatch(Player.Items,missing,Sell,UncontestedChestStock(farm)).GroupBy(x=>x.Item.QualifiedItemId)
            .Select(g=>new{item=g.Key,count=Math.Min(999,g.Sum(x=>x.Count)),quality=0}).Take(24).ToArray();
        return lines.Length>0&&Start("ship","player.ship_items",new{items=lines},execute);
    }

    private bool ShipSurplus(Farm farm,GameLocation[] locations,BundleNeed[] missing,bool execute=true) {
        if(ShipCarriedSurplus(farm,locations,missing,execute))return true;
        bool Sell(SObject o)=>IsSurplusSellable(o,locations);
        int batch=Math.Max(6,Player.freeSpotsInInventory());
        return Ready("ship")&&OutputChests(farm,includeFallback:true).Any(shared=>PullSharedChest(farm,shared,
            items=>WithdrawBatch(items,missing,Sell,UncontestedChestStock(farm,shared.Chest)).Take(batch),execute,reserve:1,
            received:()=>shippingChestBatch=true));
    }
}
