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
    private bool Available(Job target) {
        var now=DateTime.UtcNow;
        if(retryAfter.TryGetValue(JobKey(target),out var at)&&now<at)return false;
        if(target.Kind is "clear_dead" or "clear_light" or "clear_twig" or "clear_stone" or "clear_tree"&&
            retryAfter.TryGetValue((target.Kind,target.Map,default,"","",""),out var kindAt)&&now<kindAt)return false;
        // A failed approach cools down the activity that would use that route, too.
        return target.Kind is not ("fish" or "mine")||target.Map==target.Destination||
            !retryAfter.TryGetValue(JobKey(new("travel",target.Map,Destination:target.Destination)),out var routeRetry)||now>=routeRetry;
    }
    private static (string,string,Point,string,string,string) JobKey(Job target)=>(target.Kind,target.Map,target.Kind is "refill" or "refill_walk" or "deposit" or "bundle_donate" or "order_donate" or "ship" or "fish" or "mine" or "volcano" or "volcano_leave" or "animal_care" or "machine_collect" or "transport"?default:target.Tile,target.Destination,target.Mode,target.Area);

    private void Dispatch(Job target,bool stashAttempted=false) {
        if(!running||!OwnsGuest()||executor.Busy||storageTransferring||target.Map!=Map()||!Available(target))return;
        if(target.Kind=="harvest"&&!perms.AllowHarvest)return;
        if(target.Kind=="deposit"){BeginStorageDeposit();return;}
        if(target.Kind=="withdraw_can"){BeginWithdrawWateringCan();return;}
        if(target.Kind=="withdraw_snack"){BeginStorageTransfer(target.Kind,target.Destination,target.Tile);return;}
        if(target.Target is GearToolPreparation {Chest:{} chest}) {
            pendingToolTrip=(target,stashAttempted);
            BeginStorageTransfer("withdraw_gear","Farm",chest);
            return;
        }
        if(target.Kind=="mine"&&Game1.currentLocation is not MineShaft&&perms.AllowStorage&&perms.AllowAutoEat&&FindFoodSlot()==null&&
            FindChestWithSnacks() is {} snacks) {
            string snackMap=snacks.Location.NameOrUniqueName;
            if(Available(new("withdraw_snack",target.Map,snacks.Tile,Destination:snackMap))) {
                pendingToolTrip=(target with{Map=snackMap},stashAttempted);
                BeginStorageTransfer("withdraw_snack",snackMap,snacks.Tile);
                return;
            }
        }
        if(PrepareJobTools(target,stashAttempted))return;
        var kind=JobSlotTool(target.Kind);
        if(kind!=ToolKind.Other)target=target with{Slot=ToolSlot(kind)};
        if(target.Kind=="water"&&Game1.player.Items[target.Slot] is WateringCan canToFill) {
            if(canToFill.WaterLeft==0) {
                if(FindRefill(Game1.currentLocation,target.Slot) is {} refill)Dispatch(refill with{WithHost=target.WithHost});
                return;
            }
            if(target.Batch is {} batch&&batch.Length>canToFill.WaterLeft)target=target with{Batch=batch.Take(canToFill.WaterLeft).ToArray()};
        }
        job=target;
        try {
            PrepareFind(target);
            switch(target.Kind) {
                case "bundle_donate":
                    executor.Start("player.bundle",JsonSerializer.SerializeToElement(new{bundle=target.Param,budget=0,keep_gold=Game1.player.Money}));break;
                case "order_donate":
                    executor.Start("player.order_donate",JsonSerializer.SerializeToElement(new{order=target.Item,dropbox=target.Mode}));break;
                case "travel":case "travel_home":case "explore":
                    if(target.Kind=="explore")exploreCursor++;
                    executor.Start("player.travel",JsonSerializer.SerializeToElement(new{location=target.Destination}));break;
                case "read_mail":
                    executor.Start("player.read_mail",JsonSerializer.SerializeToElement(new{count=1}));break;
                case "transport": {
                    var eval=CoopSpendPolicy.Evaluate(perms,dayGoldSpent,target.Param,Game1.player.Money,Game1.player.useSeparateWallets);
                    if(!eval.Ok)throw new InvalidOperationException(eval.Reason);
                    int keepGold=Game1.player.useSeparateWallets?eval.KeepGold:0;
                    executor.Start("player.transport",JsonSerializer.SerializeToElement(new{route=target.Mode,budget=eval.Budget,keep_gold=keepGold}));break;
                }
                case "sleep":
                    executor.Start("player.sleep",JsonSerializer.SerializeToElement(new{}));break;
                case "eat":case "birthday_eat":
                    executor.Start("player.eat",JsonSerializer.SerializeToElement(new{slot=target.Slot}));break;
                case "company_walk":case "refill_walk":case "birthday_seat":
                    executor.Start("player.move",JsonSerializer.SerializeToElement(new{x=target.Tile.X,y=target.Tile.Y}));break;
                case "refill":
                    if(target.Slot<0||target.Slot>=Game1.player.Items.Count||Game1.player.Items[target.Slot] is not WateringCan can||!Game1.currentLocation.CanRefillWateringCanOnTile(target.Tile.X,target.Tile.Y))
                        throw new InvalidOperationException("refill_target_changed");
                    waterBefore=can.WaterLeft;
                    executor.Start("player.use_tool",JsonSerializer.SerializeToElement(new{x=target.Tile.X,y=target.Tile.Y,slot=target.Slot}));break;
                case "water":case "harvest":case "forage":case "clear_dead":case "clear_light":case "clear_twig":case "clear_stone":case "plant":case "till":case "fertilize": {
                    var tiles=target.Batch is {Length:>0}?target.Batch:new[]{target.Tile};
                    BroadcastClaims(target.Map,tiles,acquire:true);
                    string workSkill=target.Kind is "clear_light" or "clear_twig" or "clear_stone"?"clear":target.Kind;
                    var tileArgs=tiles.Select(p=>new{x=p.X,y=p.Y}).ToArray();
                    executor.Start("player.work",JsonSerializer.SerializeToElement(new{skill=workSkill,slot=target.Slot,reserve_stamina=12,tiles=tileArgs}));break;
                }
                case "clear_tree": {
                    var tiles=target.Batch!;
                    BroadcastClaims(target.Map,tiles,acquire:true);
                    var location=Game1.currentLocation;
                    executor.Start("player.work",JsonSerializer.SerializeToElement(new{skill="clear",slot=target.Slot,reserve_stamina=25,
                        tiles=tiles.Select(p=>new{x=p.X,y=p.Y}),
                        steps=tiles.Select(p=>new{skill=location.terrainFeatures.GetValueOrDefault(p.ToVector2()) is Tree {growthStage.Value:>=5}?"chop":"prune",slot=target.Slot})}));
                    break;
                }
                case "animal_care":
                    executor.Start("player.care",JsonSerializer.SerializeToElement(new{mode=target.Mode,count=0}));break;
                case "machine_collect":
                    executor.Start("player.machine",JsonSerializer.SerializeToElement(new{mode="collect",location=target.Map,count=12}));break;
                case "machine_load":
                    executor.Start("player.machine",JsonSerializer.SerializeToElement(new{mode="load",location=target.Map,machine=target.Destination,item=target.Item,count=Math.Clamp(target.Count,1,12)}));break;
                case "ship": {
                    var manifest=BuildShipmentManifest();
                    if(manifest.Length==0)throw new InvalidOperationException("no_shippable_items");
                    if(IsDesertMap(target.Map)||IsIslandMap(target.Map)) {
                        job=new("travel",target.Map,Destination:"Farm");
                        executor.Start("player.travel",JsonSerializer.SerializeToElement(new{location="Farm"}));break;
                    }
                    executor.Start("player.ship_items",JsonSerializer.SerializeToElement(new{items=manifest}));break;
                }
                case "fish":
                    if(Map()!=target.Destination) {
                        var (skill,args)=FishingRules.ApproachFishingLocation(target.Destination)??throw new InvalidOperationException("sewer_entrance_missing");
                        executor.Start(skill,JsonSerializer.SerializeToElement(args));break;
                    }
                    fishBefore=NativeFishCount();
                    int casts=Math.Clamp(target.Count,1,8);
                    executor.Start("player.fish",target.Mode=="company"
                        ?JsonSerializer.SerializeToElement(new{count=1,reserve_stamina=20,near_x=target.Tile.X,near_y=target.Tile.Y})
                        :JsonSerializer.SerializeToElement(new{count=casts,reserve_stamina=20,fish_area=target.Area,item=target.Item}));break;
                case "volcano_leave":
                    executor.Start("player.volcano_step",JsonSerializer.SerializeToElement(new{mode="retreat"}));break;
                case "volcano":
                    if(Game1.currentLocation is VolcanoDungeon volcano) {
                        bool nearby=volcano.level.Value>0&&volcano.characters.OfType<StardewValley.Monsters.Monster>().Any(m=>!m.IsInvisible&&m.Health>0&&m is not StardewValley.Monsters.LavaLurk&&Vector2.DistanceSquared(m.Position,Game1.player.Position)<256*256);
                        if(nearby&&HasWeapon())executor.Start("player.combat",JsonSerializer.SerializeToElement(new{count=2,min_health=MineEvacuateHp()}));
                        else executor.Start("player.volcano_step",JsonSerializer.SerializeToElement(new{mode="advance"}));
                    } else executor.Start("player.volcano_step",JsonSerializer.SerializeToElement(new{mode="enter"}));
                    break;
                case "mine_leave":
                    executor.Start("player.mine_access",JsonSerializer.SerializeToElement(new{mode="leave"}));break;
                case "mine":
                    if((target.Mode=="skull"||target.Destination=="SkullCave")&&Game1.currentLocation is not MineShaft) {
                        executor.Start("player.mine_access",JsonSerializer.SerializeToElement(new{mode="skull"}));break;
                    }
                    if(Map()!="Mine"&&Game1.currentLocation is not MineShaft) {
                        job=new("travel",Map(),Destination:"Mine");
                        executor.Start("player.travel",JsonSerializer.SerializeToElement(new{location="Mine"}));break;
                    }
                    if(Game1.currentLocation is MineShaft shaft) {
                        if(FreeSlots()>0&&PlayerExecutor.TreasureChests(shaft).Any()) {
                            executor.Start("player.treasure",JsonSerializer.SerializeToElement(new{}));break;
                        }
                        string map=target.Map;
                        bool hasAnyMonster=Available(new("combat",map))&&shaft.characters.OfType<Monster>().Any(CanFightMonster);
                        bool nearbyMonster=hasAnyMonster&&shaft.characters.OfType<Monster>().Any(m=>CanFightMonster(m)&&Vector2.DistanceSquared(m.Position,Game1.player.Position)<256*256);
                        bool hasLadder=Available(new("mine_descend",map))&&HasMineLadder(shaft);
                        var oreNodes=Available(new("mine_nodes",map))?shaft.objects.Pairs.Where(p=>p.Value.IsBreakableStone()||ResourceRules.Nodes.ContainsKey(p.Value.ItemId))
                            .Select(p=>p.Key.ToPoint()).Where(p=>!TileUnreachable(map,p)&&!TileClaimedByTeammate(map,p)).ToArray():Array.Empty<Point>();
                        var separated=oreNodes.Where(p=>!OtherPlayerNear(map,p)).ToArray();
                        var targets=separated.Length>0?separated:oreNodes;
                        int pickSlot=Enumerable.Range(0,Game1.player.Items.Count).FirstOrDefault(i=>Game1.player.Items[i] is Pickaxe,-1);
                        string step=CoopMinePolicy.ChooseFloorStep(Game1.player.health,Game1.player.maxHealth,Game1.timeOfDay,FreeSlots(),
                            nearbyMonster||(!hasLadder&&targets.Length==0&&hasAnyMonster),hasLadder,targets.Length>0,HasWeapon(),pickSlot>=0);
                        if(step=="leave"){job=new("mine_leave",Map(),Destination:MineLeaveTarget());executor.Start("player.mine_access",JsonSerializer.SerializeToElement(new{mode="leave"}));}
                        else if(step=="combat")executor.Start("player.combat",JsonSerializer.SerializeToElement(new{count=2,min_health=MineEvacuateHp()}));
                        else if(step=="descend")executor.Start("player.mine_descend",JsonSerializer.SerializeToElement(new{}));
                        else {
                            var nodeBatch=CoopCluster.SelectBatch((Game1.player.TilePoint.X,Game1.player.TilePoint.Y),targets.Select(p=>(p.X,p.Y)).ToArray(),6).Select(p=>new Point(p.X,p.Y)).ToArray();
                            job=new("mine_nodes",Map(),nodeBatch[0],pickSlot,Batch:nodeBatch);
                            BroadcastClaims(map,nodeBatch,acquire:true);
                            executor.Start("player.work",JsonSerializer.SerializeToElement(new{skill="clear",slot=pickSlot,reserve_stamina=18,tiles=nodeBatch.Select(p=>new{x=p.X,y=p.Y}).ToArray()}));
                        }
                    } else {
                        int unlocked=(Math.Min(115,MineShaft.lowestLevelReached)/5)*5;
                        int floor=Math.Min(unlocked,target.Param>=5?(target.Param/5)*5:0);
                        executor.Start("player.mine_access",JsonSerializer.SerializeToElement(new{mode=floor>=5?"elevator":"enter",level=floor>=5?floor:1}));
                    }
                    break;
                case "festival":
                    executor.Start("player.festival",JsonSerializer.SerializeToElement(new{}));break;
                case "festival_visit":
                    if(Map()!=target.Destination) {
                        job=new("travel",Map(),Destination:target.Destination,Mode:target.Mode);
                        executor.Start("player.travel",JsonSerializer.SerializeToElement(new{location=target.Destination}));break;
                    }
                    executor.Start("player.festival_visit",JsonSerializer.SerializeToElement(new{activity=target.Mode,budget=0,keep_gold=Game1.player.Money,casts=6}));break;
                case "upgrade_gear":
                    if(target.Mode=="claim_tool")
                        executor.Start("player.service",JsonSerializer.SerializeToElement(new{location=target.Destination,service="claim_tool"}));
                    else if(target.Mode=="backpack")
                        executor.Start("player.upgrade_backpack",JsonSerializer.SerializeToElement(new{target_slots=24,budget=target.Param,keep_gold=GearReserve()}));
                    else if(target.Target is GearToolPreparation {Upgrade:var upgrade})
                        executor.Start("player.procure",JsonSerializer.SerializeToElement(new{location=target.Destination,shop="ClintUpgrade",item=target.Item,
                            count=1,max_unit_price=target.Param,budget=target.Param,keep_gold=GearReserve(),trade_item=upgrade.Bars,trade_budget=CoopGearUpgrades.BarsRequired}));
                    else
                        executor.Start("player.procure",JsonSerializer.SerializeToElement(new{location=target.Destination,shop="FishShop",item=target.Item,
                            count=1,max_unit_price=target.Param,budget=target.Param,keep_gold=GearReserve()}));
                    break;
                case "procure": {
                    int estCost=Math.Clamp(target.Count,1,20)*Math.Clamp(target.Param,1,2000);
                    var eval=CoopSpendPolicy.Evaluate(perms,dayGoldSpent,estCost,Game1.player.Money,Game1.player.useSeparateWallets);
                    if(!eval.Ok)throw new InvalidOperationException(eval.Reason);
                    string shopId=target.Mode=="ScienceHouse"?"Carpenter":target.Mode;
                    moneyBefore=Game1.player.Money;
                    int keepGold=Game1.player.useSeparateWallets?eval.KeepGold:0;
                    executor.Start("player.procure",JsonSerializer.SerializeToElement(new{location=target.Destination,shop=shopId,item=target.Item,count=target.Count,max_unit_price=target.Param,budget=eval.Budget,keep_gold=keepGold}));break;
                }
            }
            if(executor.Busy){if(job.Mode is not ("company" or "birthday" or "birthday_exit"))SharePlan(job.Kind);SendHeartbeat(force:true);}
        }catch(InvalidOperationException e){ReleaseActiveClaims();if(job!=null){Delay(job,e.Message);job=null;}if(target.Mode=="tool_return")pendingToolTrip=null;}
    }

    private string ActivityLabel()=>EveningFishActive?(job?.Kind=="fish"?"陪你一起钓鱼":"去岸边一起钓鱼")
        :companyFishFrom.HasValue&&job==null?"等傍晚一起钓鱼"
        :job==null&&PlayTogether&&running&&!sleepSubmitted?"跟随陪玩中"
        :job==null&&walkingTogether&&running&&!sleepSubmitted?(announcedArrival?"在你身边":"去找你同行")
        :job?.Kind=="transport"&&job.Mode=="island"?"坐船去姜岛"
        :JobLabel(job?.Kind);

    private static string JobLabel(string? kind)=>kind switch {
        "water"=>"批量浇水","harvest"=>"批量收获","forage"=>"批量采集","refill" or "refill_walk"=>"水壶补水",
        "clear_dead" or "clear_light" or "clear_twig" or "clear_stone" or "clear_tree"=>"轻度清障","plant" or "till" or "fertilize"=>"协作播种","deposit"=>"存入共享箱","withdraw_can"=>"取回水壶","withdraw_snack"=>"从共享箱拿零食",
        "ship"=>"出货箱出货","animal_care"=>"照料动物","machine_collect"=>"收取机器","machine_load"=>"机器投料","fish"=>"钓鱼","mine" or "mine_nodes"=>"矿洞探索",
        "bundle_donate"=>"社区中心献祭","order_donate"=>"提交特别订单","volcano"=>"火山地牢探险","volcano_leave"=>"撤离火山",
        "festival" or "festival_visit"=>"参加节日","procure"=>"预算采购","upgrade_gear"=>"升级装备","withdraw_gear"=>"取回待升级工具和金属锭",
        "company_walk"=>"陪房主散步","transport"=>"坐巴士出行",
        "eat"=>"进食回体","explore"=>"外出采集","travel" or "travel_home"=>"赶路","sleep"=>"回屋休息",_=>"待安排"
    };
}
