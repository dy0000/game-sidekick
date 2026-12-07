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

internal sealed partial class FarmhandCompanion {
    private string? CompanyFishingBlock()=>!perms.AllowFishing?"还没开钓鱼权限。你在 F8 里打开后再叫我吧。"
        :!HasFishingRod()?"我背包里还没有鱼竿，可以把备用竿放进标记的共享箱，再跟我说“去共享箱拿鱼竿一起钓”。"
        :Game1.timeOfDay>=Math.Min(config.CoopCurfewTime,CoopOvernightPolicy.FishingStopTime)?"今天已经到收竿时间了，咱们下次早点去。"
        :!RoomForProduce()?"我的背包快满了，先腾出空位再一起去吧。"
        :Game1.player.Stamina<=30?"我今天体力不够下竿了，陪你走走倒是可以。":null;

    private static bool HasScythe()=>HasOwnedTool(t=>t.isScythe());
    // Guest rod and pickaxe checks include owned tools stowed at home as well as on the farm.
    internal static bool HasFishingRod()=>HasOwnedTool<FishingRod>();
    internal static bool MarlonSwordEventAvailable()=>Game1.getLocationFromName("Mine") is {} mine&&
        mine.TryGetLocationEvents(out _,out var events)&&events.Keys.FirstOrDefault(key=>key.StartsWith("100162/",StringComparison.Ordinal)) is {} entry&&
        mine.checkEventPrecondition(entry)!="-1";
    internal static bool HasPickaxe()=>HasOwnedTool<Pickaxe>();
    internal static bool HasWeapon()=>HasOwnedTool(t=>t is MeleeWeapon w&&!w.isScythe());
    internal static bool CanFightMonster(Monster m)=>!m.IsInvisible&&m.Health>0&&
        (m is not Bug {isArmoredBug.Value:true}||Game1.player.Items.OfType<MeleeWeapon>().Any(w=>!w.isScythe()&&w.hasEnchantmentOfType<BugKillerEnchantment>()));

    // Guests can lose mining permission in a dungeon and use a tier-specific health threshold.
    private bool MustLeaveMine()=>Game1.currentLocation is MineShaft&&(!perms.AllowMining||ToolSlot(ToolKind.Weapon)<0||ToolSlot(ToolKind.Pickaxe)<0
        ||Game1.player.health<=MineEvacuateHp()||Game1.timeOfDay>=CoopOvernightPolicy.MiningStopTime
        ||FreeSlots()<=1||Game1.player.Stamina<=20);

    private bool MustLeaveVolcano()=>Game1.currentLocation is VolcanoDungeon volcano&&(!perms.AllowMining
        ||Game1.player.health<=MineEvacuateHp()||Game1.timeOfDay>=CoopOvernightPolicy.MiningStopTime
        ||FreeSlots()<=1||Game1.player.Stamina<=25
        ||volcano.level.Value>0&&!Game1.player.Items.Any(i=>i is WateringCan {WaterLeft:>0}));

    private static bool ActiveOrderDropboxMap(string name,bool leaving=false)=>Game1.player.team.specialOrders.Any(o=>
        (leaving||o.questState.Value==SpecialOrderStatus.InProgress)&&o.objectives.OfType<DonateObjective>().Any(d=>
            (leaving||!d.IsComplete()&&!d.confirmed.Value)&&d.GetDropboxLocationName()==name));

    // Guest fishing depends on granted permission, carry room and the co-op curfew.
    private bool CanFishNow(string map)=>map!="SkullCave"&&perms.AllowFishing&&RoomForToolTrip("fish",map)&&HasFishingRod()&&
        Game1.player.Stamina>30&&Game1.player.health>=30&&Game1.timeOfDay<CoopOvernightPolicy.FishingStopTime-30;

    private (string[] Locations,CoopLegendaryFish[] Eligible) GuestFishingOptions(Job? fish) {
        if(fish==null)return (Array.Empty<string>(),Array.Empty<CoopLegendaryFish>());
        bool inValley=!IsDesertMap(fish.Map)&&!IsIslandMap(fish.Map);
        var locations=(inValley?new[]{"ForestRiver","ForestLake","Mountain","Beach","Town"}:new[]{fish.Map}).Where(spot=>{
            var (map,area)=CoopToolCatalog.FishingSpot(spot);
            return LocationAllowed(map)&&Game1.getLocationFromName(map)?.canFishHere()==true&&Available(fish with{Destination=map,Area=area});
        }).ToArray();
        var eligible=inValley?FishingRules.EligibleLegendaryFish()
            .Where(f=>Available(fish with{Destination=f.Location,Area="",Item=f.Id})).ToArray():Array.Empty<CoopLegendaryFish>();
        return (locations,eligible);
    }

    internal static bool HasMineLadder(MineShaft shaft) {
        var b=shaft.Map?.GetLayer("Buildings");
        if(b==null)return false;
        for(int y=0;y<b.LayerHeight;y++)for(int x=0;x<b.LayerWidth;x++) {
            if(shaft.getTileIndexAt(x,y,"Buildings") is 173 or 174)return true;
        }
        return false;
    }
}
