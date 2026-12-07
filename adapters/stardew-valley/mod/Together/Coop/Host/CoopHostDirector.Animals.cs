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
    private bool TendAnimals(Farm farm,bool execute) {
        if(Time>=1840)return false;
        if(!farm.IsRainingHere()&&Season!="winter"&&Time<1700)
            foreach(var b in farm.buildings) {
                if(!b.isUnderConstruction()&&b.GetIndoors() is AnimalHouse h&&h.animalsThatLiveHere.Count>0&&
                    b.GetData()?.AnimalDoor.Width>0&&!b.animalDoorOpen.Value&&
                    Start($"animal_door:{b.tileX.Value},{b.tileY.Value}","player.animal_door",
                        new{type=b.buildingType.Value,x=b.tileX.Value,y=b.tileY.Value,open=true},execute))return true;
            }
        var animals=farm.getAllFarmAnimals();
        var houses=farm.buildings.Select(b=>b.GetIndoors()).OfType<AnimalHouse>().ToArray();
        bool room=Player.freeSpotsInInventory()>0;
        if(room) {
            var produce=animals.Select(a=>a.GetAnimalData()).Where(d=>d!=null)
                .SelectMany(d=>(d.ProduceItemIds??new()).Concat(d.DeluxeProduceItemIds??new()))
                .Select(p=>ItemRegistry.QualifyItemId(p.ItemId)).ToHashSet();
            if(new[]{(GameLocation)farm}.Concat(houses).SelectMany(l=>l.objects.Values).Any(o=>
                o.QualifiedItemId=="(BC)165"&&o.heldObject.Value is Chest c&&!c.isEmpty()||
                !o.bigCraftable.Value&&o.IsSpawnedObject&&produce.Contains(o.QualifiedItemId))&&
                Start("animal:collect","player.care",new{mode="collect",count=0},execute))return true;
        }
        const string hay="(O)178";
        int missingHay=houses.Sum(h=>Math.Max(0,h.animalsThatLiveHere.Count-
            h.objects.Pairs.Count(o=>o.Value.QualifiedItemId==hay&&h.doesTileHaveProperty((int)o.Key.X,(int)o.Key.Y,"Trough","Back")!=null)));
        if(missingHay>0&&Ready("animal:feed")) {
            int carriedHay=Stock(hay),siloHay=farm.piecesOfHay.Value;
            if(siloHay==0&&PullFarmChestItem(farm,hay,missingHay-carriedHay,execute))return true;
            if((siloHay>0||carriedHay>0)&&Start("animal:feed","player.care",new{mode="feed",count=0},execute))return true;
        }
        if(animals.Any(a=>a.currentLocation!=null&&!a.wasPet.Value)&&
            Start("animal:pet","player.care",new{mode="pet",count=0},execute))return true;
        if(!room)return false;
        var ready=animals.Where(a=>a.currentLocation!=null&&!string.IsNullOrEmpty(a.currentProduce.Value)&&!a.isBaby()).ToArray();
        return Player.Items.OfType<MilkPail>().FirstOrDefault() is {} pail&&ready.Any(a=>a.CanGetProduceWithTool(pail))&&
            Start("animal:milk","player.care",new{mode="milk",count=0},execute)||
            Player.Items.OfType<Shears>().FirstOrDefault() is {} shears&&ready.Any(a=>a.CanGetProduceWithTool(shears))&&
            Start("animal:shear","player.care",new{mode="shear",count=0},execute);
    }

    private string? BuyHay(Farm farm,bool execute) {
        const string hay="(O)178";
        const int price=50;
        int animals=farm.getAllFarmAnimals().Count;
        if(animals==0)return null;
        int target=animals*(Season=="winter"||Season=="fall"&&Game1.dayOfMonth>=22?14:5);
        int total=farm.piecesOfHay.Value+Stock(hay)+FarmChests(farm,includeLocked:true)
            .Sum(p=>((Chest)p.Value).GetItemsForPlayer().CountId(hay));
        if(total>=target)return null;
        int feedCost=Math.Max(0,animals-total)*price;
        int reserve=Math.Min(SeasonSeedReserve,Math.Max(0,Player.Money-feedCost));
        int affordable=Math.Min(999,(Player.Money-reserve)/price);
        int count=Math.Min(target-total,Math.Min(affordable,ReceiveRoom(ItemRegistry.Create(hay),0)));
        return count>0&&Procure("AnimalShop","AnimalShop",hay,count,price,execute,keepGold:reserve)?$"购买{count}份干草({count*price}g)":null;
    }

    private IEnumerable<string> Livestock(Farm farm,bool execute) {
        var animals=farm.getAllFarmAnimals();
        int animalReserve=SeasonSeedReserve;
        if(Player.freeSpotsInInventory()>0&&Player.Money>=1000+animalReserve) {
            string owner=Player.UniqueMultiplayerID.ToString();
            var owned=Player.Items.OfType<Tool>().Concat(farm.objects.Values.OfType<Chest>().Where(CoopToolStorage.IsPlayerChest)
                .SelectMany(c=>c.GetItemsForPlayer().OfType<Tool>())
                .Where(t=>t.modData.GetValueOrDefault(CoopToolLoadout.ToolOwnerKey) is not {} tagged||tagged==owner)).ToArray();
            if(animals.Any(a=>a.GetAnimalData()?.HarvestTool=="Milk Pail")&&!owned.OfType<MilkPail>().Any()&&
                Procure("AnimalShop","AnimalShop","(T)MilkPail",1,1000,execute,keepGold:animalReserve))yield return "购置挤奶桶(1000g)";
            if(animals.Any(a=>a.GetAnimalData()?.HarvestTool=="Shears")&&!owned.OfType<Shears>().Any()&&
                Procure("AnimalShop","AnimalShop","(T)Shears",1,1000,execute,keepGold:animalReserve))yield return "购置剪毛刀(1000g)";
        }
        foreach(var goal in plan.Animals) {
            int have=animals.Count(a=>a.type.Value==goal.Type);
            if(have>=goal.Count||!Game1.farmAnimalData.TryGetValue(goal.Type,out var data)||Player.Money<data.PurchasePrice+animalReserve||
                !string.IsNullOrEmpty(data.RequiredBuilding)&&!farm.isBuildingConstructed(data.RequiredBuilding)||
                !string.IsNullOrEmpty(data.UnlockCondition)&&!GameStateQuery.CheckConditions(data.UnlockCondition,farm,Player)||
                !farm.buildings.Any(b=>!b.isUnderConstruction()&&b.GetIndoors() is AnimalHouse house&&!house.isFull()&&b.GetData()?.ValidOccupantTypes?.Contains(data.House)==true))continue;
            if(Start("animal:"+goal.Type,"player.acquire_animal",new{type=goal.Type,name=$"{Player.Name}{Day}号{animals.Count+1}",budget=Player.Money-animalReserve},execute))
                yield return $"购置畜禽 {goal.Type}({data.PurchasePrice}g)";
        }
    }
}
