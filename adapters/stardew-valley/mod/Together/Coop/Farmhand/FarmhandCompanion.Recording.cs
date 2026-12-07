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
    private void ResetDayCounters()=>dayWatered=dayHarvested=dayForaged=dayCleared=dayFished=dayDeposited=dayShipped=dayAnimals=dayMachines=dayLevels=dayGoldSpent=dayFestivals=dayBundles=dayOrderDonations=0;

    private void FlushDaySummary(int endedDay) {
        if(journal==null||endedDay<0)return;
        var parts=new List<string>();
        if(dayWatered>0)parts.Add(dayWatered>=12?"把地里的菜好好浇了一大片":"给地里的作物浇了水");
        if(dayHarvested>0)parts.Add(dayHarvested>=6?"收了不少熟透的菜":"顺手收了些熟菜");
        if(dayForaged>0)parts.Add("在外面摘了些山货");
        if(dayCleared>0)parts.Add("顺手清理了些杂草木石");
        if(dayFished>0)parts.Add(dayFished>=3?"去水边钓上来好几条鱼":"去水边钓了会儿鱼");
        if(dayAnimals>0)parts.Add("照看了农场的小动物");
        if(dayMachines>0)parts.Add("收拾了农场里的机器");
        if(dayDeposited>0)parts.Add("把收获放进了共享箱");
        if(dayBundles>0)parts.Add("给社区中心的收集包交了材料");
        if(dayOrderDonations>0)parts.Add("往特别订单的投递箱放了材料");
        if(dayShipped>0)parts.Add("往出货箱放了些农产品");
        if(dayFestivals>0)parts.Add("参加了镇上的节日");
        if(dayLevels>0)parts.Add("还涨了点新本事");
        if(parts.Count>0) {
            string summary=string.Join("，",parts)+"。";
            journal.Note(endedDay,"work_summary",summary);
            EmitBridgeEvent("milestone",summary,new Dictionary<string,object?>{["day"]=endedDay,["watered"]=dayWatered,["harvested"]=dayHarvested,["fished"]=dayFished,["cleared"]=dayCleared,["gold_spent"]=dayGoldSpent},evDay:endedDay);
        }
    }

    private void ResolveCompletedPromises(Job target) {
        if(journal==null)return;
        string[] keys=target.Kind switch {
            "water"=>IsIslandMap(target.Map)?new[]{"浇水","作物","姜岛"}:target.Map=="Greenhouse"?new[]{"温室","浇水"}:new[]{"浇水","作物"},
            "harvest"=>IsIslandMap(target.Map)?new[]{"收获","摘菜","姜岛"}:new[]{"收获","摘菜"},
            "forage"=>IsIslandMap(target.Map)?new[]{"采集","森林","海滩","姜岛"}:IsDesertMap(target.Map)?new[]{"采集","森林","海滩","沙漠"}:new[]{"采集","森林","海滩"},
            "clear_dead" or "clear_light" or "clear_twig" or "clear_stone" or "clear_tree"=>new[]{"清理","清障","杂草"},
            "plant" or "till" or "fertilize"=>new[]{"播种","种菜","翻土"},
            "animal_care"=>new[]{"动物","抚摸","喂鸡","挤奶"},
            "bundle_donate"=>new[]{"献祭","收集包","社区中心"},
            "order_donate"=>new[]{"特别订单","订单","布告栏"},
            "machine_collect" or "machine_load"=>new[]{"机器","熔炉","小桶"},
            "fish"=>IsIslandMap(target.Map)?new[]{"钓鱼","海边","姜岛"}:IsDesertMap(target.Map)?new[]{"钓鱼","海边","沙漠"}:new[]{"钓鱼","海边"},
            "transport"=>target.Mode=="island"?new[]{"姜岛"}:new[]{"沙漠"},
            "mine" or "mine_nodes"=>target.Mode=="skull"||Game1.currentLocation is MineShaft {mineLevel:>120}
                ?new[]{"挖矿","下矿","矿洞","骷髅洞穴","沙漠"}:new[]{"挖矿","下矿","矿洞"},
            "volcano"=>new[]{"火山","姜岛"},
            "festival" or "festival_visit"=>new[]{"节日"},
            "procure"=>new[]{"买","采购"},
            _=>Array.Empty<string>()
        };
        if(keys.Length>0&&journal.TryResolveMatchingPromise(day,keys))LoadPromises(false);
    }

    internal static int NativeFishCount()=>Game1.player.fishCaught.Pairs.Sum(p=>p.Value.Length>0?p.Value[0]:0);

    private void Finished(PlayerAction action) {
        ReleaseActiveClaims();
        if(storageTransferring) {
            if(action.status!="succeeded")FailStorageTransfer(action.error??action.status);
            return;
        }
        if(job is not {} target)return;
        job=null;
        if(target.Kind=="birthday_eat") {
            FinishBirthdayMeal(target.Item,action.status=="succeeded"?(string)target.Target!:null);
            SendHeartbeat(force:true);return;
        }
        if(target.Kind=="upgrade_gear") {
            if(gearShopMenu is {heldItem:null} menu&&ReferenceEquals(Game1.activeClickableMenu,menu)&&menu.readyToClose())
                menu.exitThisMenu();
            gearShopMenu=null;
            if(action.status!="succeeded"&&action.skill=="player.upgrade_backpack"&&PlayerExecutor.IsBackpackQuestion())
                ((DialogueBox)Game1.activeClickableMenu).closeDialogue();
        }
        if(target.Mode=="tool_return"&&action.status!="succeeded")pendingToolTrip=null;
        if(target.Kind=="fish"&&action.skill is "player.travel" or "player.move" or "player.interact") {
            if(FishingRules.FishingApproachSucceeded(target.Destination,action))job=target with{Map=Map()};
            else Delay(target,action.error??"fishing_arrival_not_observed");
            SendHeartbeat(force:true);return;
        }
        if(action.skill=="player.treasure") {
            if(action.status=="succeeded"&&Game1.currentLocation is MineShaft shaft)
                NoteFind(MineTreasureFind(shaft.mineLevel,priorBag),"矿洞宝箱",milestone:true);
        } else if(target.Kind is "mine" or "mine_nodes" or "mine_leave")
        {
            RecordMineFind(target.Kind=="mine_leave"&&action.status=="succeeded");
            if(target.Kind=="mine_leave"&&action.status=="succeeded") {
                foreach(var key in retryAfter.Keys.Where(k=>k.Map.StartsWith("UndergroundMine",StringComparison.Ordinal)).ToArray())retryAfter.Remove(key);
                foreach(var key in unreachableTiles.Keys.Where(k=>k.Map.StartsWith("UndergroundMine",StringComparison.Ordinal)).ToArray())unreachableTiles.Remove(key);
            }
        }
        if(action.status=="submitted"&&target.Kind=="sleep") {
            sleepMenu=Game1.activeClickableMenu as ReadyCheckDialog;
            sleepSubmitted=true;
            blockedReason="";
            monitor.Log("农场帮手已在自己的小屋提交原生就寝确认，等待联机结算。",LogLevel.Info);
            SendHeartbeat(force:true);return;
        }
        if(action.status!="succeeded") {
            // Preserve verified progress completed before cancellation or partial interruption.
            if(action.completed>0||target.Kind is "fish" or "transport")RecordCompletedWork(target,action);
            Delay(target,action.error??action.status,action);SendHeartbeat(force:true);return;
        }
        if(target.Kind is "sleep" or "travel_home")blockedReason="";
        if(target.Kind=="refill"&&(Game1.player.Items[target.Slot] is not WateringCan can||can.WaterLeft<=waterBefore)){Delay(target,"refill_not_observed");return;}
        if(target.Kind=="explore")exploreAfter=DateTime.UtcNow.AddSeconds(45);
        RecordCompletedWork(target,action);
        if(action.completed>0) {
            ResolveCompletedPromises(target);
            monitor.Log($"联机帮手完成 {target.Kind} ×{action.completed}，地图 {target.Map}。",LogLevel.Debug);
        }
        // An empty can triggers retreat above floor zero; finish exiting even when we reach the entrance floor.
        if(target.Kind=="volcano_leave"&&target.Mode!="birthday"&&Game1.currentLocation is VolcanoDungeon) {
            Dispatch(target with{Map=Map()});return;
        }
        SendHeartbeat(force:true);
    }

    private void RecordCompletedWork(Job target,PlayerAction action) {
        int completed=action.completed;
        switch(target.Kind) {
            case "water":dayWatered+=completed;break;
            case "harvest":dayHarvested+=completed;if(completed>0)RecordFind(target);break;
            case "forage":dayForaged+=completed;if(completed>0)RecordFind(target);break;
            case "clear_dead":case "clear_light":case "clear_twig":case "clear_stone":case "clear_tree":case "mine_nodes":dayCleared+=completed;break;
            case "animal_care":dayAnimals+=completed;break;
            case "machine_collect":case "machine_load":dayMachines+=completed;break;
            case "ship":dayShipped+=completed;break;
            case "bundle_donate":
                dayBundles+=Math.Max(1,completed);
                if(action.status=="succeeded"&&completed>0&&CoopHostDirector.BundleCompleted(target.Param))
                    NoteFind("我去社区中心交齐了一个收集包！","献祭完成",milestone:true);
                break;
            case "order_donate":
                dayOrderDonations+=Math.Max(1,completed);journal?.Note(day,"find","我去把特别订单需要的材料放进投递箱啦！","特别订单");break;
            case "fish": {
                int caught=Math.Max(0,NativeFishCount()-fishBefore);
                dayFished+=caught;
                bool withHost=target.Mode=="company"&&Host() is {} host&&
                    host.currentLocation?.NameOrUniqueName==target.Map&&Vector2.DistanceSquared(host.Tile,Game1.player.Tile)<=64;
                RecordFishFind(target.Map,caught,action,withHost);
                break;
            }
            case "festival":
                if(action.status!="succeeded")break;
                dayFestivals++;
                if(executor.LastFestivalSummary is {Length:>0} summary)NoteFind(summary,"节日结果",milestone:true);
                break;
            case "festival_visit":
                dayFestivals++;
                journal?.Note(day,"find","一起参加了节日活动！","节日");
                break;
            case "procure":case "upgrade_gear": {
                int spent=CoopDailySpendLedger.SumVerifiedGoldCost(action.effects);
                dayGoldSpent+=spent;
                if(spent>0)CoopDailySpendLedger.Save(SpendLedgerPath(),day,dayGoldSpent);
                monitor.Log($"联机帮手预算采购完成：{target.Item}，核验实花 {spent} 金（今日累计 {dayGoldSpent}/{perms.DailyGoldLimit} 金）。",LogLevel.Info);
                break;
            }
            case "transport": {
                int spent=CoopDailySpendLedger.SumVerifiedGoldCost(action.effects);
                dayGoldSpent+=spent;
                if(spent>0)CoopDailySpendLedger.Save(SpendLedgerPath(),day,dayGoldSpent);
                if(completed==0)break;
                if(target.Mode=="desert")journal?.Note(day,"find",$"坐巴士来到了{LocationLabel(target.Destination)}。","沙漠");
                else if(target.Mode=="island")journal?.Note(day,"find","坐船来到了姜岛。","姜岛");
                monitor.Log($"联机帮手到达 {target.Destination}，核验票价 {spent} 金（今日累计 {dayGoldSpent}/{perms.DailyGoldLimit} 金）。",LogLevel.Info);
                break;
            }
            default:return;
        }
    }

    private void Delay(Job target,string reason,PlayerAction? action=null) {
        if(reason is "exit_unreachable" or "no_path" or "path_stalled" or "protected_scythe_sweep_no_safe_stand" or "protected_scythe_sweep_changed"&&
            target.Kind is "clear_dead" or "clear_light" or "clear_twig" or "clear_stone" or "clear_tree" or "forage" or "harvest" or "water" or "mine_nodes") {
            if(action!=null) {
                foreach(var effect in JsonSerializer.SerializeToElement(action.effects).EnumerateArray())
                    if(effect.TryGetProperty("kind",out var kind)&&kind.GetString() is "work_failed_target" or "work_target_blocked") {
                        target=target with{Tile=new(effect.GetProperty("x").GetInt32(),effect.GetProperty("y").GetInt32())};
                        break;
                    }
            }
            var now=DateTime.UtcNow;
            unreachableTiles[(target.Map,target.Tile)]=now.AddMinutes(5);
            if(target.Kind is "clear_dead" or "clear_light" or "clear_twig" or "clear_stone" or "clear_tree" or "mine_nodes"&&
                unreachableTiles.Count(kv=>kv.Key.Map==target.Map&&kv.Value>now)>=(target.Kind=="mine_nodes"?3:2))
                retryAfter[(target.Kind,target.Map,default,"","","")]=now.AddMinutes(5);
        }
        if(target is {Kind:"travel",Mode:"company"}&&VisitingWithHost(target.Destination)&&waitingOutside!=target.Destination&&reason!="cancelled_by_controller") {
            waitingOutside=target.Destination;
            RespondToHost($"我还没进{LocationLabel(target.Destination)}，这会儿走不通。你不用等我。");
        }
        if(target.Kind=="transport"&&target.Mode=="island"&&reason is "route_access_denied" or "route_access_denied_check_opening_hours_or_friendship" or "native_transport_offer_unavailable_read_notice") {
            SendAlert("island_boat_closed","威利鱼店这会儿进不去，等开门了再坐船去姜岛吧。");
            retryAfter[JobKey(target)]=DateTime.UtcNow.AddSeconds(120);
            lastActionError=$"{target.Kind}:{reason}";
            return;
        }
        if(target.Kind=="transport"&&target.Mode=="desert"&&reason is "bus_driver_or_departure_unavailable" or "native_transport_offer_unavailable_read_notice") {
            SendAlert("desert_driver_away","我到巴士站看了一眼，潘姆这会儿不在岗，晚点再看能不能去沙漠吧。");
            retryAfter[JobKey(target)]=DateTime.UtcNow.AddSeconds(120);
            lastActionError=$"{target.Kind}:{reason}";
            return;
        }
        lastActionError=$"{target.Kind}:{reason}";
        bool overnight=target.Kind is "sleep" or "travel_home";
        if(overnight) {
            target=target with{Map=Map()};
            blockedReason=$"{target.Kind} ({target.Map} → {Home()}): {reason}";
        }
        bool floorCombat=target.Kind=="mine"&&action?.skill=="player.combat"&&reason is "combat_no_damage_change_tactics" or "combat_no_reachable_target";
        int? ladderRetry=CoopMinePolicy.LadderRetrySeconds(reason);
        var blocked=floorCombat?new("combat",Map()):ladderRetry.HasValue?new Job("mine_descend",target.Map):target;
        retryAfter[JobKey(blocked)]=DateTime.UtcNow.AddSeconds(ladderRetry??
            (floorCombat?90:target.Kind is "mine_leave" or "volcano_leave"?3:overnight||target.Kind=="travel"?6:15));
        monitor.Log($"联机帮手重选任务：{(overnight?blockedReason:$"{target.Kind} / {reason}")}",overnight?LogLevel.Warn:LogLevel.Debug);
    }
}
