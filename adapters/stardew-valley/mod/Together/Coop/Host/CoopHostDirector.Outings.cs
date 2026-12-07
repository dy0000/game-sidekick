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
    internal static (string Id,string Name,string Location,int Opens,int Closes)? TodaySupportedFestival() {
        string key=Season+Game1.dayOfMonth,id="festival_"+key;
        if(!FestivalRules.Supported(id)||!DataLoader.Festivals_FestivalDates(Game1.content).TryGetValue(key,out string? name))return null;
        var data=Game1.content.Load<Dictionary<string,string>>("Data/Festivals/"+key);
        return FestivalCalendar.Entry(key,name,Season,Game1.dayOfMonth,data.GetValueOrDefault("conditions"))
            is {location:{} location,opens:int opens,closes:int closes}?(id,name,location,opens,closes):null;
    }

    private bool PrepareFestival(Farm farm,int closes) {
        int room=Player.freeSpotsInInventory();
        if(Map!="Farm"||Time>=closes-100||room==0)return false;
        bool luau=Season=="summer"&&Game1.dayOfMonth==11;
        if(!luau&&!(Season=="fall"&&Game1.dayOfMonth==16))return false;
        string key=luau?"festival:luau_prep":"festival:fair_prep";
        if(!Ready(key))return false;
        static bool LuauFood(SObject item)=>item.Edibility>0&&item.sellToStorePrice()>=100&&Utility.highlightLuauSoupItems(item);
        var bag=Player.Items.OfType<SObject>().ToArray();
        if(luau&&bag.Any(o=>o.Quality>=2&&LuauFood(o)))return false;
        var carried=bag.Select(o=>o.QualifiedItemId).ToHashSet();
        // Use a single chest: take the largest share of the global shortlist.
        var batch=OutputChests(farm).SelectMany(chest=>chest.Chest.GetItemsForPlayer().OfType<SObject>()
                .Where(o=>!o.questItem.Value&&(luau?LuauFood(o):o.canBeShipped()&&o.sellToStorePrice()>=150&&!carried.Contains(o.QualifiedItemId)))
                .Select(o=>(Source:chest,Item:o)))
            .OrderByDescending(p=>luau?FestivalRules.SoupTaste(p.Item.Price,p.Item.Quality,p.Item.Edibility):0)
            .ThenByDescending(p=>p.Item.sellToStorePrice()).DistinctBy(p=>p.Item.QualifiedItemId)
            .Take(luau?1:Math.Min(9,room)).GroupBy(p=>p.Source).OrderByDescending(g=>g.Count()).FirstOrDefault();
        if(batch==null)return false;
        if(Distance(batch.Key.Tile,Player.TilePoint)>1)return WalkAdjacent(batch.Key.Tile,"festival_prep");
        retryAfter[key]=DateTime.MaxValue;
        var wanted=batch.Select(p=>p.Item).ToArray();
        return PullSharedChest(farm,batch.Key,items=>wanted.Where(items.Contains).Select(item=>(item,1)));
    }

    // The native festival ready check starts on a warp into the venue.
    internal static string FestivalEntryDestination(string map,string venue)=>map!=venue?venue:venue switch {
        "Beach"=>"Town","Forest"=>"Farm",_=>"BusStop"
    };


    private bool ClaimWillyPole()=>!HasFishingRod()&&Time is >=600 and <1700&&!Utility.isFestivalDay()&&
        Player.freeSpotsInInventory()>0&&FarmerCapabilities.WillyPoleEventAvailable(Game1.getLocationFromName("Beach"))&&Travel(Map=="Beach"?"Town":"Beach");

    private bool ClaimMarlonSword()=>!HasWeapon()&&!Utility.isFestivalDay()&&Player.freeSpotsInInventory()>0&&
        Time is >=600 and <2000&&Game1.stats.DaysPlayed>=5&&FarmhandCompanion.MarlonSwordEventAvailable()&&Travel(Map=="Mine"?"Mountain":"Mine");

    // Host fishing uses its daytime, festival and packing rules.
    private bool CanFishNow()=>Time<2030&&Player.Stamina>=35&&Player.health>=30&&!Utility.isFestivalDay()&&HasFishingRod()&&
        CanCarryTrip("fish",2,ToolKind.FishingRod);

    private bool CanFishAt(string map,string area)=>Game1.getLocationFromName(map)?.canFishHere()==true&&
        Ready("fish:"+map+area)&&(Map==map||Ready("travel:"+map));

    private bool Fish(string? location=null,int casts=4,string targetFish="",string area="") {
        if(location==null)(location,area)=Game1.isRaining&&Season is "spring" or "fall"?("Forest","River")
            :Day%3==0?("Beach",""):("Mountain","");
        string key="fish:"+location+area;
        if(!CanFishNow()||!CanFishAt(location,area))return false;
        var trip=new HostTrip("fish",location,area,casts,targetFish);
        if(PrepareTripTools(trip,2,ToolKind.FishingRod))return true;
        if(ToolSlot(ToolKind.FishingRod)<0||Player.freeSpotsInInventory()<2)return false;
        if(Map==location)return Start(key,"player.fish",new{count=casts,reserve_stamina=25,fish_area=area,item=targetFish});
        if(FishingRules.ApproachFishingLocation(location) is not {} approach) {
            retryAfter["travel:"+location]=DateTime.UtcNow.AddSeconds(20);
            return false;
        }
        if(!Start("travel:"+location,approach.Skill,approach.Args))return false;
        hostTrip=trip;
        return true;
    }

    private static int MineHealthFloor()=>Math.Max(30,Player.maxHealth*35/100);
    // The host uses its sleep schedule and a fixed health floor; the guest also checks permission and dungeon tier.
    private bool MustLeaveMine()=>Game1.currentLocation is MineShaft&&
        (ShouldSleep()||Time>=2030||Player.health<=MineHealthFloor()||Player.Stamina<=22||Player.freeSpotsInInventory()<=1||
         ToolSlot(ToolKind.Pickaxe)<0||ToolSlot(ToolKind.Weapon)<0);

    private bool CanMine()=>Day>=5&&Time<1900&&!Utility.isFestivalDay()&&Player.Stamina>=55&&Player.health>=Player.maxHealth*70/100&&
        HasPickaxe()&&HasWeapon()&&CanCarryTrip("mine",3,ToolKind.Pickaxe,ToolKind.Weapon)&&Game1.stats.DaysPlayed>=5&&
        Ready("mine:enter")&&(Map=="Mine"||Ready("travel:Mine"));

    private bool Mine() {
        if(Game1.currentLocation is MineShaft shaft) {
            if(MustLeaveMine())return Start("mine:leave","player.mine_access",new{mode="leave"});
            string combatKey="mine:combat:"+shaft.NameOrUniqueName;
            var monsters=Ready(combatKey)?shaft.characters.OfType<Monster>().Where(FarmhandCompanion.CanFightMonster).ToArray():Array.Empty<Monster>();
            if(monsters.Any(m=>Vector2.DistanceSquared(m.Position,Player.Position)<256*256)&&
                Start(combatKey,"player.combat",new{count=2,min_health=MineHealthFloor()}))return true;
            if(Player.freeSpotsInInventory()>0&&PlayerExecutor.TreasureChests(shaft).Any()&&Start("mine:treasure","player.treasure",new{}))return true;
            if(Ready("mine:descend")&&FarmhandCompanion.HasMineLadder(shaft)&&Start("mine:descend","player.mine_descend",new{}))return true;
            if(Ready("mine:clear")) {
                var tiles=ReachableWorkTiles(shaft,shaft.objects.Pairs.Where(p=>IsMineNode(p.Value)&&!OtherFarmerNear(shaft,p.Key)).Select(p=>p.Key),6);
                if(tiles.Length>0&&Start("mine:clear","player.work",new{skill="clear",slot=Slot(i=>i is Pickaxe),reserve_stamina=20,tiles}))return true;
            }
            if(monsters.Length>0&&Start(combatKey,"player.combat",new{count=2,min_health=MineHealthFloor()}))return true;
            return Start("mine:leave","player.mine_access",new{mode="leave"});
        }
        if(!CanMine())return false;
        var trip=new HostTrip("mine","Mine");
        if(PrepareTripTools(trip,3,ToolKind.Pickaxe,ToolKind.Weapon))return true;
        if(ToolSlot(ToolKind.Pickaxe)<0||ToolSlot(ToolKind.Weapon)<0||Player.freeSpotsInInventory()<3)return false;
        if(Map!="Mine") {
            if(!Travel("Mine"))return false;
            hostTrip=trip;return true;
        }
        int stop=Math.Min(115,Math.Max(1,MineShaft.lowestLevelReached)/5*5);
        return Start("mine:enter","player.mine_access",new{mode=stop>=5?"elevator":"enter",level=stop>=5?stop:1});
    }

    private bool CanForage(Farm farm)=>Forage(farm,execute:false);
    private bool Forage(Farm farm,bool execute=true,string? destination=null) {
        if(Time>=2115||Utility.isFestivalDay())return false;
        var current=Game1.currentLocation;
        string[] valley={"Forest","Mountain","Beach","Backwoods","BusStop"};
        int offset=Day%valley.Length;
        var locations=new GameLocation?[]{current,Game1.getLocationFromName("FarmCave"),farm}
            .Concat(valley.Skip(offset).Concat(valley.Take(offset)).Select(name=>Game1.getLocationFromName(name))).Distinct();
        foreach(var location in locations) {
            if(location==null)continue;
            string map=location.NameOrUniqueName,key="forage:"+map;
            if(destination!=null&&map!=destination||!Ready(key))continue;
            var candidates=location.objects.Pairs.Where(p=>IsForage(p.Value)&&!OtherFarmerNear(location,p.Key)).Select(p=>p.Key);
            if(location!=current) {
                if(!Ready("travel:"+map)||!candidates.Any()||!CanCarryTrip("forage",1))continue;
                var trip=new HostTrip("forage",map);
                if(execute&&Map=="Farm"&&location!=farm&&PrepareTripTools(trip,2))return true;
                if((!execute||Player.freeSpotsInInventory()>0)&&Travel(map,execute)) {
                    if(execute)hostTrip=trip;
                    return true;
                }
                continue;
            }
            var tiles=ReachableWorkTiles(location,candidates,Math.Min(8,Player.freeSpotsInInventory()));
            if(tiles.Length>0&&Start(key,"player.work",new{skill="forage",tiles},execute))return true;
            if(tiles.Length==0&&candidates.Any()&&Player.freeSpotsInInventory()>0)retryAfter[key]=DateTime.UtcNow.AddMinutes(4);
        }
        return false;
    }
}
