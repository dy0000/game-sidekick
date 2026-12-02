using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Objects;
using StardewValley.Tools;
using ToolKind=Together.CoopToolLoadout.ToolKind;

namespace Together;

internal static class CoopToolStorage {
    internal static bool IsPlayerChest(Chest chest)=>chest.playerChest.Value&&!chest.giftbox.Value;
    internal static int FreeSlots(Chest chest)=>chest.GetActualCapacity()-chest.GetItemsForPlayer().Count(i=>i!=null);
    internal static int BirthdayGiftSlot(Farmer farmer,bool needRoom=false)=>Enumerable.Range(0,farmer.Items.Count)
        .Where(i=>farmer.Items[i] is StardewValley.Object {bigCraftable.Value:false,questItem.Value:false} item&&
            CoopFarmBlueprint.IsBirthdayGiftCandidate(item.QualifiedItemId,item.Category)&&item.canBeGivenAsGift())
        .OrderByDescending(i=>needRoom&&farmer.Items[i].Stack==1)
        .ThenByDescending(i=>farmer.Items[i] is StardewValley.Object item?item.Category switch {
            -2 or -12=>2,-4=>1,_=>item.isForage()?1:0
        }:0).ThenByDescending(i=>farmer.Items[i].Quality).FirstOrDefault(-1);

    internal static bool FitsBirthdayItem(Chest chest,Item item)=>FreeSlots(chest)>0||chest.GetItemsForPlayer()
        .Any(i=>i!=null&&i.canStackWith(item)&&i.Stack<i.maximumStackSize());

    internal static int PutBirthdayItems(Chest chest,Farmer farmer,int slot,int count) {
        var item=farmer.Items[slot];
        var portion=item.getOne();
        int requested=portion.Stack=Math.Min(item.Stack,count);
        int moved=requested-(chest.addItem(portion)?.Stack??0);
        if(moved>0)farmer.Items[slot]=item.ConsumeStack(moved);
        return moved;
    }

    internal static string BirthdayFact(string honoree,string speaker,string? dish,string? gift) {
        string who=speaker==honoree?"今天自己过生日":$"今天给{honoree}过生日";
        string meal=dish!=null?$"，大家聚在农舍里一起吃了{dish}":"，大家聚在农舍里一起庆生";
        string present=gift!=null?$"，我还把{gift}放进农场共享箱当生日礼物了":"";
        return $"{who}{meal}{present}。";
    }

    internal static string BirthdayToast(string honoree,string speaker,string? dish,string? gift) {
        string toast=speaker==honoree?"谢谢大家陪我过生日！":$"{honoree}，生日快乐！";
        if(dish!=null)toast+=$"刚吃了{dish}，一起吃饭真热闹。";
        if(gift!=null)toast+=$"我把{gift}放在农场共享箱里了，记得收呀。";
        return toast;
    }
    internal static IEnumerable<Tool> OwnedTools(Chest chest,Farmer farmer) {
        string owner=farmer.UniqueMultiplayerID.ToString();
        return chest.GetItemsForPlayer().OfType<Tool>().Where(t=>t.modData.GetValueOrDefault(CoopToolLoadout.ToolOwnerKey)==owner);
    }

    internal static int[] StashSlots(Farmer farmer,string trip)=>StashSlots(farmer,kind=>CoopToolLoadout.ShouldStashForTrip(trip,kind));

    internal static int[] StashSlots(Farmer farmer,Func<ToolKind,bool> shouldStash) {
        string owner=farmer.UniqueMultiplayerID.ToString();
        return Enumerable.Range(0,farmer.Items.Count).Where(i=>farmer.Items[i] is Tool tool&&
            shouldStash(CoopHostDirector.ToolKindOf(tool))&&
            (tool.modData.GetValueOrDefault(CoopToolLoadout.ToolOwnerKey) is not {} tagged||tagged==owner)).ToArray();
    }

    internal static void StashLocked(Chest chest,Farmer farmer,string trip,int reserve=0) {
        var slots=StashSlots(farmer,trip);
        if(!CoopToolLoadout.ShouldUseToolStash(farmer.MaxItems,farmer.freeSpotsInInventory(),slots.Length)||FreeSlots(chest)<slots.Length+reserve)return;
        StashLocked(chest,farmer,slots);
    }

    internal static void StashLocked(Chest chest,Farmer farmer,IEnumerable<int> slots) {
        string owner=farmer.UniqueMultiplayerID.ToString();
        foreach(int slot in slots) {
            var tool=farmer.Items[slot];
            string? previous=tool.modData.GetValueOrDefault(CoopToolLoadout.ToolOwnerKey);
            tool.modData[CoopToolLoadout.ToolOwnerKey]=owner;
            if(chest.addItem(tool)==null)farmer.Items[slot]=null;
            else if(previous==null)tool.modData.Remove(CoopToolLoadout.ToolOwnerKey);
            else tool.modData[CoopToolLoadout.ToolOwnerKey]=previous;
        }
    }

    internal static void WithdrawLocked(Chest chest,Farmer farmer,Func<Tool,bool>? needed=null,int reserve=0) {
        var items=chest.GetItemsForPlayer();
        foreach(var tool in OwnedTools(chest,farmer).OrderByDescending(t=>needed?.Invoke(t)==true).ToArray()) {
            int free=farmer.freeSpotsInInventory();
            if(free==0)break;
            if(free<=reserve&&needed?.Invoke(tool)!=true)continue;
            int slot=items.IndexOf(tool);
            if(farmer.addItemToInventory(tool)!=null)continue;
            items[slot]=null;
            tool.modData.Remove(CoopToolLoadout.ToolOwnerKey);
        }
        chest.clearNulls();
    }
}

// Multiplayer-safe shared chest deposit & tool withdrawal using native Chest mutex locks.
internal sealed partial class FarmhandCompanion {
    private const string SharedChestKey=FarmhandHost.SharedChestKey;
    private bool storageTransferring,storageLockRequested,bringRodRequested,morningToolsChecked;
    private string storageKind="deposit";
    private int storageToken;
    private string storageMap="";
    private Point storageTile;
    private DateTime storageDeadline;
    private (Job Target,bool StashAttempted)? pendingToolTrip;
    private sealed record GearToolPreparation(CoopGearUpgrades.ClintTool Upgrade,Point? Chest);

    private static bool IsSharedChest(Chest c)=>CoopToolStorage.IsPlayerChest(c)&&c.modData.GetValueOrDefault(SharedChestKey)=="output";
    private static bool IsToolsChest(Chest c)=>CoopToolStorage.IsPlayerChest(c)&&c.modData.GetValueOrDefault(SharedChestKey)=="tools";

    private static IEnumerable<(GameLocation Location,Point Tile,Chest Chest)> CandidateToolChests() {
        foreach(var loc in new GameLocation?[]{Game1.getFarm(),Utility.getHomeOfFarmer(Game1.player)}) {
            if(loc==null)continue;
            foreach(var pair in loc.objects.Pairs)
                if(pair.Value is Chest c&&CoopToolStorage.IsPlayerChest(c))yield return (loc,pair.Key.ToPoint(),c);
        }
    }

    private static bool HasOwnedTool<T>() where T:Tool=>HasOwnedTool(t=>t is T);
    private static bool HasOwnedTool(Func<Tool,bool> match)=>Game1.player.Items.OfType<Tool>().Any(match)||
        CandidateToolChests().Any(e=>CoopToolStorage.OwnedTools(e.Chest,Game1.player).Any(match));

    private static bool GearToolMatches(Tool tool,CoopGearUpgrades.ClintTool upgrade)=>
        CoopHostDirector.ToolKindOf(tool)==upgrade.Kind&&tool.UpgradeLevel==upgrade.FromLevel;

    private static int GearBarShortage(CoopGearUpgrades.ClintTool upgrade)=>CoopGearUpgrades.BarsRequired-
        Game1.player.Items.Where(i=>i?.QualifiedItemId==upgrade.Bars).Sum(i=>i.Stack);

    private bool SharedGearChest(Chest chest,Point tile)=>
        CoopPermissionGuard.AllowsChest(perms,"Farm",tile.X,tile.Y,hostSharedChests,IsSharedChest(chest)||IsToolsChest(chest));

    private GearToolPreparation? PlanGearWithdrawal(CoopGearUpgrades.ClintTool upgrade) {
        var player=Game1.player;
        bool needTool=!player.Items.OfType<Tool>().Any(t=>GearToolMatches(t,upgrade));
        int missingBars=GearBarShortage(upgrade);
        if(!needTool&&missingBars<=0)return new(upgrade,null);
        int slotsNeeded=(needTool?1:0)+(missingBars==CoopGearUpgrades.BarsRequired?1:0);
        if(!perms.AllowStorage||FreeSlots()<slotsNeeded)return null;

        var farm=Game1.getFarm();
        string map=Map();
        Point? toolChest=null,barChest=null;
        foreach(var entry in CandidateToolChests().Where(e=>e.Location==farm).OrderBy(e=>Distance(e.Tile))) {
            if(entry.Chest.GetMutex().IsLocked()||!Available(new("withdraw_gear",map,entry.Tile,Destination:"Farm")))continue;
            if(needTool&&toolChest==null&&CoopToolStorage.OwnedTools(entry.Chest,player).Any(t=>GearToolMatches(t,upgrade)))
                toolChest=entry.Tile;
            if(missingBars>0&&SharedGearChest(entry.Chest,entry.Tile)) {
                int bars=entry.Chest.GetItemsForPlayer().Where(i=>i?.QualifiedItemId==upgrade.Bars).Sum(i=>i.Stack);
                if(bars>0){barChest??=entry.Tile;missingBars-=bars;}
            }
            if((!needTool||toolChest!=null)&&missingBars<=0)return new(upgrade,toolChest??barChest);
        }
        return null;
    }

    private IEnumerable<(GameLocation Location,Point Tile,Chest Chest)> CandidateChests() {
        var seen=new HashSet<(string,int,int)>();
        foreach(var r in hostSharedChests) {
            var loc=Game1.getLocationFromName(r.Location);
            if(loc!=null&&loc.objects.TryGetValue(new Vector2(r.X,r.Y),out var o)&&o is Chest c&&c.playerChest.Value&&!c.giftbox.Value&&seen.Add((r.Location,r.X,r.Y)))
                yield return (loc,new Point(r.X,r.Y),c);
        }
        var farm=Game1.getFarm();
        var locations=new[]{(GameLocation)farm,Utility.getHomeOfFarmer(Game1.player)}
            .Concat(farm.buildings.Select(b=>b.GetIndoors()).Where(l=>l!=null));
        foreach(var loc in locations) {
            if(loc==null)continue;
            foreach(var pair in loc.objects.Pairs) {
                if(pair.Value is not Chest c||!c.playerChest.Value||c.giftbox.Value)continue;
                if(!IsSharedChest(c)&&!(loc==farm&&IsToolsChest(c))&&loc.NameOrUniqueName!=Home())continue;
                var pt=pair.Key.ToPoint();
                if(seen.Add((loc.NameOrUniqueName,pt.X,pt.Y)))yield return (loc,pt,c);
            }
        }
    }

    private (GameLocation Location,Point Tile,Chest Chest)? FindReachableSharedChest() {
        var chests=CandidateChests().Where(e=>LocationAllowed(e.Location.NameOrUniqueName)).ToArray();
        bool hasOutput=chests.Any(e=>IsSharedChest(e.Chest));
        foreach(var entry in chests.Where(e=>!hasOutput||IsSharedChest(e.Chest)).OrderBy(e=>e.Location.NameOrUniqueName==Map()?0:1).ThenBy(e=>Distance(e.Tile))) {
            if(entry.Chest.GetMutex().IsLocked()||CoopToolStorage.FreeSlots(entry.Chest)<1)continue;
            return entry;
        }
        return null;
    }

    private (GameLocation Location,Point Tile,Chest Chest)? FindToolChest(string kind,Func<Chest,bool> matches) {
        foreach(var entry in CandidateToolChests().OrderBy(e=>kind=="stash_tools"&&!IsToolsChest(e.Chest)?1:0)
            .ThenBy(e=>e.Location.NameOrUniqueName==Map()?0:1).ThenBy(e=>Distance(e.Tile))) {
            if(!entry.Chest.GetMutex().IsLocked()&&Available(new(kind,Map(),entry.Tile,Destination:entry.Location.NameOrUniqueName))&&matches(entry.Chest))return entry;
        }
        return null;
    }

    private (GameLocation Location,Point Tile,Chest Chest)? FindToolStash(int count)=>
        FindToolChest("stash_tools",c=>CoopToolStorage.FreeSlots(c)>=count+(IsToolsChest(c)?0:4));

    private bool RoomForToolTrip(string kind,string map) {
        var player=Game1.player;
        bool HasRoom(int slots)=>kind=="explore"?slots>0:CoopBackpackPolicy.RoomForProduce(player.MaxItems,slots);
        int free=FreeSlots();
        if(HasRoom(free))return true;
        if(map!="Farm"||!perms.AllowStorage)return false;
        int cargo=CountDepositableItems();
        if(cargo>0&&FindReachableSharedChest() is {} output)
            free+=Math.Min(cargo,CoopToolStorage.FreeSlots(output.Chest));
        if(HasRoom(free))return true;
        int stash=CoopToolStorage.StashSlots(player,kind).Length;
        return CoopToolLoadout.ShouldUseToolStash(player.MaxItems,free,stash)&&
            HasRoom(free+stash)&&FindToolStash(stash)!=null;
    }

    private static int ToolSlot(ToolKind kind)=>Enumerable.Range(0,Game1.player.Items.Count)
        .FirstOrDefault(i=>CoopHostDirector.ToolKindOf(Game1.player.Items[i])==kind,-1);

    private static ToolKind JobSlotTool(string kind)=>kind switch {
        "water" or "refill"=>ToolKind.WateringCan,
        "clear_dead" or "clear_light"=>ToolKind.Scythe,
        "clear_tree" or "clear_twig"=>ToolKind.Axe,
        "clear_stone"=>ToolKind.Pickaxe,
        "till"=>ToolKind.Hoe,
        _=>ToolKind.Other
    };

    private static string ToolTripKind(Job target)=>target switch {
        {Kind:"transport",Mode:"island",Item:"volcano"}=>"volcano",
        {Kind:"travel",Mode:"forage"}=>"explore",
        _=>target.Kind
    };

    private static ToolKind[] MissingJobTools(Job target) {
        var required=ToolTripKind(target) switch {
            "mine"=>new[]{ToolKind.Pickaxe,ToolKind.Weapon},
            "volcano"=>new[]{ToolKind.Pickaxe,ToolKind.Weapon,ToolKind.WateringCan},
            _=>null
        };
        if(required!=null)return required.Where(k=>ToolSlot(k)<0).ToArray();
        var kind=target.Kind=="fish"?ToolKind.FishingRod:JobSlotTool(target.Kind);
        if(target.Kind=="harvest"&&ToolSlot(ToolKind.Scythe)<0&&Game1.getLocationFromName(target.Map) is {} location&&
            (target.Batch??new[]{target.Tile}).Any(p=>location.terrainFeatures.GetValueOrDefault(p.ToVector2()) is StardewValley.TerrainFeatures.HoeDirt {crop:{} crop}&&
                crop.GetHarvestMethod()==StardewValley.GameData.Crops.HarvestMethod.Scythe))kind=ToolKind.Scythe;
        return kind!=ToolKind.Other&&ToolSlot(kind)<0?new[]{kind}:Array.Empty<ToolKind>();
    }

    private bool PrepareJobTools(Job target,bool stashAttempted) {
        string trip=ToolTripKind(target);
        bool produces=trip is "fish" or "mine" or "volcano";
        bool explore=trip=="explore"&&target.Destination!=Map();
        if(!stashAttempted&&(produces||explore)&&Map()=="Farm"&&perms.AllowStorage) {
            int free=FreeSlots();
            if(free<6&&CountDepositableItems()>0&&FindReachableSharedChest() is {} output) {
                pendingToolTrip=(target,false);
                BeginStorageDeposit(output);
                return true;
            }
            int count=CoopToolStorage.StashSlots(Game1.player,trip).Length;
            if(CoopToolLoadout.ShouldUseToolStash(Game1.player.MaxItems,free,count)&&FindToolStash(count) is {} stash) {
                pendingToolTrip=(target,true);
                BeginStorageTransfer("stash_tools",stash.Location.NameOrUniqueName,stash.Tile);
                return true;
            }
        }
        var missing=MissingJobTools(target);
        if(missing.Length>0) {
            if(perms.AllowStorage&&FindToolChest("withdraw_tools",c=>CoopToolStorage.OwnedTools(c,Game1.player)
                .Any(t=>missing.Contains(CoopHostDirector.ToolKindOf(t)))) is {} found) {
                if(FreeSlots()>0) {
                    pendingToolTrip=(target,stashAttempted);
                    BeginStorageTransfer("withdraw_tools",found.Location.NameOrUniqueName,found.Tile);
                    return true;
                }
                if(CountDepositableItems()>0&&FindReachableSharedChest() is {} output) {
                    pendingToolTrip=(target,stashAttempted);
                    BeginStorageDeposit(output);
                    return true;
                }
            }
            Delay(target,"required_tool_unavailable");return true;
        }
        if(produces&&!RoomForProduce()&&!(trip=="mine"&&Game1.currentLocation is StardewValley.Locations.MineShaft)||explore&&FreeSlots()==0) {
            Delay(target,"not_enough_trip_inventory_space");return true;
        }
        return false;
    }

    private bool ResumeToolJob() {
        if(pendingToolTrip is not {} pending)return false;
        pendingToolTrip=null;
        var target=pending.Target;
        if(target.Target is GearToolPreparation {Upgrade:var upgrade}) {
            if(!GearShopWindow()||GearBudget()<upgrade.Price||Game1.player.toolBeingUpgraded.Value!=null||
                !CoopHostDirector.AtShop("Clint","Blacksmith")||upgrade.Kind==ToolKind.WateringCan&&!CoopHostDirector.SafeWateringUpgrade(Game1.getFarm()))
                return false;
            if(PlanGearWithdrawal(upgrade) is not {} preparation){Delay(target,"gear_supplies_unavailable");return false;}
            Dispatch(target with{Map=Map(),Target=preparation});
            return true;
        }
        if(!CoopPermissionGuard.AllowsJob(perms,target.Kind,target.Map,hostWorkZones,target.Tile.X,target.Tile.Y,dayGoldSpent)||
            ToolTripKind(target)=="volcano"&&!perms.AllowMining||
            target is {Kind:"travel",Mode:"forage"}&&!perms.AllowForage||
            target.WithHost&&(!PlayTogether||walkingTogether||Host()?.currentLocation?.NameOrUniqueName!=target.Map))return false;
        if(Map()==target.Map)Dispatch(target,pending.StashAttempted);
        else {
            var back=new Job("travel",Map(),Destination:target.Map,Mode:"tool_return");
            if(LocationAllowed(target.Map)&&Available(back)) {
                pendingToolTrip=pending;
                Dispatch(back);
            }
        }
        return true;
    }

    private bool RetrieveMorningTools() {
        if(morningToolsChecked||!perms.AllowStorage||Map()!="Farm"||Game1.timeOfDay>=830||job!=null||FreeSlots()==0)return false;
        if(FindToolChest("withdraw_tools",c=>CoopToolStorage.OwnedTools(c,Game1.player).Any()) is not {} found) {
            morningToolsChecked=!CandidateToolChests().Any(e=>CoopToolStorage.OwnedTools(e.Chest,Game1.player).Any());
            return false;
        }
        BeginStorageTransfer("withdraw_tools",found.Location.NameOrUniqueName,found.Tile);
        return true;
    }

    private static bool IsUntaggedTool(Item? item,bool rod)=>(rod?item is FishingRod:item is WateringCan)&&
        !item!.modData.ContainsKey(CoopToolLoadout.ToolOwnerKey);

    private (GameLocation Location,Point Tile,Chest Chest)? FindChestWithWateringCan() {
        foreach(var entry in CandidateChests()) {
            if(entry.Chest.GetMutex().IsLocked())continue;
            if(entry.Chest.GetItemsForPlayer().Any(i=>IsUntaggedTool(i,rod:false)))return entry;
        }
        return null;
    }

    private static int SnackShortage()=>FindFoodSlot()!=null?0:Math.Max(0,2-Game1.player.Items.Where(CoopHostDirector.IsSharedSnack).Sum(i=>i.Stack));

    private (GameLocation Location,Point Tile,Chest Chest)? FindChestWithSnacks() {
        if(SnackShortage()==0)return null;
        foreach(var entry in CandidateChests().Where(e=>e.Location.NameOrUniqueName is "Farm"||
            e.Location.NameOrUniqueName==Map())) {
            if(IsSharedChest(entry.Chest)&&LocationAllowed(entry.Location.NameOrUniqueName)&&!entry.Chest.GetMutex().IsLocked()&&
                entry.Chest.GetItemsForPlayer().Any(i=>CoopHostDirector.IsSharedSnack(i)&&CapacityAdapter.CanReceive(Game1.player,i,1)))return entry;
        }
        return null;
    }

    private static Item? FoodToKeep()=>FindFoodSlot() is int slot?Game1.player.Items[slot]:null;

    private static bool KeepInBag(Item item,Item? food,int freeSlots) {
        if(item is Tool)return true;
        if(item is not StardewValley.Object o||o.bigCraftable.Value||o.questItem.Value)return true;
        if(o.Category==-74)return CoopBackpackPolicy.KeepSeed(o.QualifiedItemId,Game1.player.MaxItems,freeSlots);
        return ReferenceEquals(item,food)||CoopHostDirector.IsMealOrFieldSnack(o);
    }

    private bool BeginBirthdayStorage(Point tile,bool wantsGift,bool wantsDish) {
        if(!perms.AllowStorage||Game1.currentLocation.objects.GetValueOrDefault(tile.ToVector2()) is not Chest chest||
            !CoopPermissionGuard.AllowsChest(perms,"Farm",tile.X,tile.Y,hostSharedChests,IsSharedChest(chest)))return false;
        int slot=wantsGift?CoopToolStorage.BirthdayGiftSlot(Game1.player,wantsDish&&FreeSlots()==0):-1;
        string? kind=slot>=0&&CoopToolStorage.FitsBirthdayItem(chest,Game1.player.Items[slot])?"birthday_gift":
            wantsDish&&FreeSlots()>0&&chest.GetItemsForPlayer().Any(CoopHostDirector.IsBirthdayDish)?"birthday_dish":null;
        if(kind==null)return false;
        if(!chest.GetMutex().IsLocked()&&Available(new(kind,"Farm",tile,Destination:"Farm")))
            BeginStorageTransfer(kind,"Farm",tile);
        return true;
    }

    private static int CountDepositableItems() {
        var food=FoodToKeep();
        int freeSlots=FreeSlots();
        return Game1.player.Items.Count(i=>i!=null&&!KeepInBag(i,food,freeSlots));
    }

    private static bool ShippableCargo(Item item,Item? food,int freeSlots)=>item is StardewValley.Object o&&
        !KeepInBag(item,food,freeSlots)&&o.canBeShipped()&&
        !CoopFarmBlueprint.ProtectedFromShipping(o.QualifiedItemId,o.Category);

    private static int CountShippableItems() {
        var food=FoodToKeep();
        int freeSlots=FreeSlots();
        return Game1.player.Items.Count(i=>i!=null&&ShippableCargo(i,food,freeSlots));
    }

    private static object[] BuildShipmentManifest() {
        var food=FoodToKeep();
        int freeSlots=FreeSlots();
        return Game1.player.Items.Where(i=>i!=null&&ShippableCargo(i,food,freeSlots))
            .GroupBy(i=>(i!.QualifiedItemId,i.Quality)).Take(16)
            .Select(g=>new{item=g.Key.QualifiedItemId,count=g.Sum(x=>x!.Stack),quality=g.Key.Quality})
            .Cast<object>().ToArray();
    }

    private void BeginStorageDeposit() {
        var found=FindReachableSharedChest();
        if(found==null){Delay(new("deposit",Map()),"no_unlocked_shared_chest");return;}
        BeginStorageDeposit(found.Value);
    }
    private void BeginStorageDeposit((GameLocation Location,Point Tile,Chest Chest) found) {
        var (loc,tile,_)=found;
        BeginStorageTransfer("deposit",loc.NameOrUniqueName,tile);
        SharePlan("deposit");
    }

    private void BeginWithdrawWateringCan() {
        var found=FindChestWithWateringCan();
        if(found is not {} entry){Delay(new("withdraw_can",Map()),"no_chest_with_watering_can");return;}
        var (loc,tile,_)=entry;
        BeginStorageTransfer("withdraw_can",loc.NameOrUniqueName,tile);
    }

    private void BeginStorageTransfer(string kind,string map,Point tile,int? timeout=null) {
        int seconds=timeout??(Map()==map?25:90);
        storageToken++;
        storageTransferring=true;storageLockRequested=false;storageKind=kind;
        storageMap=map;storageTile=tile;storageDeadline=DateTime.UtcNow.AddSeconds(seconds);
        job=new(kind,Map(),tile,Destination:map);
    }

    private void BringSharedRod() {
        bringRodRequested=false;
        if(!perms.AllowStorage||!perms.AllowFishing){SayToHost("共享箱或钓鱼权限关着，我先不拿。");return;}
        if(HasFishingRod()){walkingTogether=true;companyFishFrom=0;return;}
        if(!RoomForProduce()){SayToHost("背包快满了，鱼竿先留在箱里。");return;}
        foreach(var (loc,tile,chest) in CandidateChests()) {
            if(!IsSharedChest(chest)||!LocationAllowed(loc.NameOrUniqueName)
                ||chest.GetMutex().IsLocked()||!chest.GetItemsForPlayer().Any(i=>IsUntaggedTool(i,rod:true)))continue;
            BeginStorageTransfer("withdraw_rod",loc.NameOrUniqueName,tile,40);
            return;
        }
        SayToHost("我没找到能拿的鱼竿。把备用竿放进标记好的共享箱，关上箱子再叫我吧。");
    }

    private void CancelStorageTransfer(bool resumeToolTrip=false) {
        storageToken++;
        storageTransferring=false;storageLockRequested=false;storageKind="deposit";
        if(!resumeToolTrip)pendingToolTrip=null;
        if(job?.Kind is "deposit" or "withdraw_can" or "withdraw_rod" or "withdraw_snack" or "stash_tools" or "withdraw_tools" or "withdraw_gear" or "birthday_gift" or "birthday_dish")job=null;
    }

    private bool IsAuthorizedChest(Chest chest,string map,Point tile)=>CoopToolStorage.IsPlayerChest(chest)&&(storageKind switch {
        "stash_tools" or "withdraw_tools"=>perms.AllowStorage&&(map=="Farm"||map==Home()),
        "withdraw_gear"=>perms.AllowStorage&&perms.AllowSpending&&map=="Farm"&&
            (SharedGearChest(chest,tile)||pendingToolTrip?.Target.Target is GearToolPreparation {Upgrade:var upgrade}&&
                CoopToolStorage.OwnedTools(chest,Game1.player).Any(t=>GearToolMatches(t,upgrade))),
        "birthday_gift" or "birthday_dish"=>BirthdayActive&&Game1.timeOfDay<CoopHostDirector.BirthdayArrivalCutoff&&map=="Farm"&&tile==birthdayChest&&
            CoopPermissionGuard.AllowsChest(perms,map,tile.X,tile.Y,hostSharedChests,IsSharedChest(chest)),
        _=>CoopPermissionGuard.AllowsChest(perms,map,tile.X,tile.Y,hostSharedChests,IsSharedChest(chest)||map==Home()||map=="Farm"&&IsToolsChest(chest))
    });

    private void FailStorageTransfer(string reason) {
        Delay(new(storageKind,Map(),storageTile,Destination:storageMap),reason);
        CancelStorageTransfer(resumeToolTrip:storageKind=="stash_tools");
    }

    private bool NextToStorageChest()=>Math.Abs(Game1.player.TilePoint.X-storageTile.X)+Math.Abs(Game1.player.TilePoint.Y-storageTile.Y)<=1;

    private void TickStorageTransfer() {
        if(!running||!OwnsGuest()||!perms.AllowStorage||CoopOvernightPolicy.ShouldStartReturning(Game1.timeOfDay,AnyHumanSleeping(),config.CoopCurfewTime)) {
            CancelStorageTransfer();CancelWork();return;
        }
        if(DateTime.UtcNow>storageDeadline){FailStorageTransfer("chest_transfer_timeout");CancelWork();return;}
        if(executor.Busy){executor.Tick();return;}
        if(Game1.locationRequest!=null||Game1.fadeToBlack||!Context.IsPlayerFree)return;
        if(Map()!=storageMap) {
            try{executor.Start("player.travel",JsonSerializer.SerializeToElement(new{location=storageMap}));}
            catch(InvalidOperationException e){FailStorageTransfer(e.Message);}
            return;
        }
        if(!NextToStorageChest()) {
            var stands=Sides.Select(s=>storageTile+s).Where(p=>PlayerExecutor.Passable(Game1.currentLocation,p)&&PlayerExecutor.PreviewPath(Game1.currentLocation,p)?.Count>0).OrderBy(Distance).ToArray();
            if(stands.Length==0){FailStorageTransfer("chest_unreachable");return;}
            try{executor.Start("player.move",JsonSerializer.SerializeToElement(new{x=stands[0].X,y=stands[0].Y}));}
            catch(InvalidOperationException e){FailStorageTransfer(e.Message);}
            return;
        }
        if(!Game1.currentLocation.objects.TryGetValue(storageTile.ToVector2(),out var obj)||obj is not Chest chest||!chest.playerChest.Value) {
            FailStorageTransfer("chest_missing");return;
        }
        if(storageLockRequested)return;
        var mutex=chest.GetMutex();
        if(mutex.IsLocked()){FailStorageTransfer("chest_locked_by_peer");return;}
        storageLockRequested=true;
        int capturedToken=storageToken;
        storageDeadline=DateTime.UtcNow.AddSeconds(5); // Never hold or wait on a mutex beyond 5s in multiplayer!
        mutex.RequestLock(()=>{
            bool completed=false;
            try {
                // Guard against late lock callbacks arriving after timeout, cancellation, or permission revocation.
                if(!OwnsGuest()||!running||capturedToken!=storageToken||Map()!=storageMap||!NextToStorageChest()||
                    !ReferenceEquals(Game1.currentLocation.objects.GetValueOrDefault(storageTile.ToVector2()),chest)||!IsAuthorizedChest(chest,storageMap,storageTile))return;
                CompleteStorageTransfer(chest);
                completed=true;
            }finally {
                mutex.ReleaseLock();
                if(capturedToken==storageToken){CancelStorageTransfer(resumeToolTrip:completed);SendHeartbeat(force:true);}
            }
        },()=>{
            if(capturedToken==storageToken)FailStorageTransfer("chest_lock_denied");
        });
    }

    private void CompleteStorageTransfer(Chest chest) {
        switch(storageKind) {
            case "deposit":DepositItemsLocked(chest);break;
            case "withdraw_snack":WithdrawSnacksLocked(chest);break;
            case "withdraw_gear":WithdrawGearLocked(chest);break;
            case "birthday_gift": {
                var farmer=Game1.player;
                int slot=CoopToolStorage.BirthdayGiftSlot(farmer,FreeSlots()==0&&BirthdayDishSlot()<0);
                if(slot<0)break;
                string gift=farmer.Items[slot].DisplayName;
                if(CoopToolStorage.PutBirthdayItems(chest,farmer,slot,1)==1)birthdayGiftName=gift;
                break;
            }
            case "birthday_dish": {
                var dishes=chest.GetItemsForPlayer();
                var dish=dishes.FirstOrDefault(CoopHostDirector.IsBirthdayDish);
                if(dish==null)break;
                var serving=dish.getOne();serving.Stack=1;
                if(Game1.player.addItemToInventory(serving)!=null)break;
                int slot=dishes.IndexOf(dish);
                dishes[slot]=dish.ConsumeStack(1);
                chest.clearNulls();
                break;
            }
            case "stash_tools":
                CoopToolStorage.StashLocked(chest,Game1.player,ToolTripKind(pendingToolTrip!.Value.Target),IsToolsChest(chest)?0:4);
                morningToolsChecked=true;
                break;
            case "withdraw_tools":
                if(pendingToolTrip is {} pending) {
                    var needed=MissingJobTools(pending.Target);
                    CoopToolStorage.WithdrawLocked(chest,Game1.player,
                        t=>CoopHostDirector.ToolKindOf(t) is var kind&&needed.Contains(kind)&&ToolSlot(kind)<0,FreeSlots());
                }
                else CoopToolStorage.WithdrawLocked(chest,Game1.player);
                break;
            default:WithdrawToolLocked(chest);break;
        }
    }

    private void WithdrawGearLocked(Chest chest) {
        var target=pendingToolTrip!.Value.Target;
        var upgrade=((GearToolPreparation)target.Target!).Upgrade;
        var player=Game1.player;
        bool HasTool()=>player.Items.OfType<Tool>().Any(t=>GearToolMatches(t,upgrade));
        bool hadTool=HasTool();
        if(!hadTool)CoopToolStorage.WithdrawLocked(chest,player,t=>GearToolMatches(t,upgrade)&&!HasTool(),reserve:player.MaxItems);

        int shortage=GearBarShortage(upgrade),left=shortage;
        if(left>0&&SharedGearChest(chest,storageTile)) {
            var items=chest.GetItemsForPlayer();
            for(int slot=0;slot<items.Count&&left>0;slot++) {
                if(items[slot] is not {} item||item.QualifiedItemId!=upgrade.Bars)continue;
                var bars=item.getOne();
                int count=bars.Stack=Math.Min(item.Stack,left);
                int moved=count-(player.addItemToInventory(bars)?.Stack??0);
                item.Stack-=moved;left-=moved;
                if(item.Stack==0)items[slot]=null;
            }
            chest.clearNulls();
        }
        if(left==shortage&&(hadTool||!HasTool())) {
            Delay(target,"gear_supplies_unavailable");
            pendingToolTrip=null;
        }
    }

    private void DepositItemsLocked(Chest chest) {
        int moved=0;
        var player=Game1.player;
        var food=FoodToKeep();
        int freeSlots=FreeSlots();
        for(int i=0;i<player.Items.Count;i++) {
            var item=player.Items[i];
            if(item==null||KeepInBag(item,food,freeSlots))continue;
            int beforeStack=item.Stack;
            var leftover=chest.addItem(item);
            if(leftover==null){player.Items[i]=null;moved+=beforeStack;}
            else if(leftover.Stack<beforeStack){player.Items[i]=leftover;moved+=beforeStack-leftover.Stack;}
        }
        if(moved>0) {
            dayDeposited+=moved;
            monitor.Log($"联机帮手已通过原生箱锁向 {storageMap} ({storageTile.X},{storageTile.Y}) 存入 {moved} 件物品。",LogLevel.Info);
        }
    }

    private static void WithdrawSnacksLocked(Chest chest) {
        if(!IsSharedChest(chest))return;
        var items=chest.GetItemsForPlayer();
        int left=SnackShortage();
        for(int slot=0;slot<items.Count&&left>0;slot++) {
            var item=items[slot];
            if(!CoopHostDirector.IsSharedSnack(item))continue;
            var snack=item.getOne();
            int count=snack.Stack=Math.Min(item.Stack,left);
            int moved=count-(Game1.player.addItemToInventory(snack)?.Stack??0);
            item.Stack-=moved;left-=moved;
            if(item.Stack==0)items[slot]=null;
        }
        chest.clearNulls();
    }

    private void WithdrawToolLocked(Chest chest) {
        var items=chest.GetItemsForPlayer();
        bool rod=storageKind=="withdraw_rod";
        if(rod&&(!perms.AllowFishing||!IsSharedChest(chest)))return;
        var tool=items.FirstOrDefault(i=>IsUntaggedTool(i,rod));
        if(tool==null||FreeSlots()<1){if(rod)SayToHost("没能拿到鱼竿，看看共享箱和我的背包空位吧。");return;}
        int idx=items.IndexOf(tool);
        if(Game1.player.addItemToInventory(tool)==null) {
            items[idx]=null;
            chest.clearNulls();
            if(rod){walkingTogether=true;companyFishFrom=0;announcedArrival=false;waitingOutside=null;SayToHost("鱼竿拿到了，你到水边等我！");}
            else monitor.Log("联机帮手已从共享箱取回水壶。",LogLevel.Info);
        }
    }
}
