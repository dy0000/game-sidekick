using System.Text.Json;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Quests;
using StardewValley.SpecialOrders;
using StardewValley.Tools;

namespace Together;
public sealed partial class ModEntry {
    internal object StartDesertChallenge(JsonElement args) {
        var node=System.Text.Json.Nodes.JsonNode.Parse(args.GetRawText())!.AsObject();
        node.Remove("order_id");node["desert_order"]=AgentToolRegistry.Text(args,"order_id");
        node["goal"]="desert_trip";node["reserve_stamina"]=AgentToolRegistry.Number(args,"reserve_stamina",50);node["until"]=AgentToolRegistry.Number(args,"until",1900);
        return StartManagedWork(JsonSerializer.SerializeToElement(node));
    }
    private void ConfigureDesertTrip(SemanticJob j,JsonElement args) {
        j.DesertChallenge=AgentToolRegistry.Text(args,"challenge");
        j.DesertOrder=AgentToolRegistry.Text(args,"desert_order");
        if(j.actor!="player"||Game1.currentLocation is not DesertFestival||!Utility.IsPassiveFestivalOpen("DesertFestival")||j.DesertChallenge is not ("willy" or "marlon"))throw new InvalidOperationException("desert_challenge_requires_open_festival_and_player");
        if(j.Until>2200||Game1.timeOfDay>=j.Until)throw new InvalidOperationException("desert_challenge_requires_daytime_budget");
        if(j.DesertChallenge=="willy"&&!Game1.player.Items.Any(i=>i is FishingRod))throw new InvalidOperationException("fishing_rod_missing");
        if(j.DesertChallenge=="marlon"&&(!Game1.player.Items.Any(i=>i is Pickaxe)||!Game1.player.Items.Any(i=>i is MeleeWeapon w&&!w.isScythe())))throw new InvalidOperationException("desert_marlon_requires_pickaxe_and_weapon");
        j.DesertEggsBefore=Game1.player.Items.CountId("CalicoEgg");j.MineRegion="skull";j.MineTarget=AgentToolRegistry.Number(args,"target_level",40);
        if(j.MineTarget is <5 or >100)throw new InvalidOperationException("desert_mine_depth_limit_5_to_100");
        j.requested=0;
    }
    private static bool MineHasCalicoStatue(MineShaft mine) {
        var layer=mine.Map.Layers[0];
        for(int y=0;y<layer.LayerHeight;y++)for(int x=0;x<layer.LayerWidth;x++)if(mine.getTileIndexAt(x,y,"Buildings","mine")==284&&PlayerExecutor.CanReachInteraction(mine,new(x,y)))return true;
        return false;
    }
    private void TickDesertTrip(SemanticJob j) {
        if(j.DesertStage=="accept") {
            j.DesertStage="objective";
            WorkChild(j,"player.festival_visit",new{activity=j.DesertChallenge=="willy"?"desert_willy":"desert_marlon",order_id=j.DesertOrder},"desert_accept");return;
        }
        if(j.DesertChallenge=="willy") {
            var quest=Game1.player.questLog.FirstOrDefault(q=>q.id.Value==DesertFestival.FISHING_QUEST_ID);
            if(j.DesertStage=="returning") {
                bool complete=j.NativeQuest?.completed.Value==true;
                int earned=Game1.player.Items.CountId("CalicoEgg")-j.DesertEggsBefore;
                j.evidence.Add(new{kind="native_desert_willy_result",quest_completed=complete,eggs=earned,day=Utility.GetDayOfPassiveFestival("DesertFestival")});
                StopSemanticWork(j,complete&&earned>0?"native_desert_fishing_reward_verified":"desert_fishing_reward_not_verified",complete&&earned>0);return;
            }
            if(quest==null){StopSemanticWork(j,"desert_willy_no_active_daily_quest");return;}
            j.NativeQuest=quest;
            bool ready=quest is FishingQuest fish?fish.numberFished.Value>=fish.numberToFish.Value:Game1.player.Items.ContainsId("GoldenBobber");
            if(ready) {
                var willy=Game1.getCharacterFromName("Willy");
                if(willy?.currentLocation is not DesertFestival){StopSemanticWork(j,"desert_willy_not_at_festival_reobserve_schedule");return;}
                j.DesertStage="returning";
                if(quest is ItemDeliveryQuest) {
                    int slot=Enumerable.Range(0,Game1.player.Items.Count).First(i=>Game1.player.Items[i]?.QualifiedItemId=="(O)GoldenBobber");
                    WorkChild(j,"player.social",new{npc="Willy",mode="deliver",quest_id=DesertFestival.FISHING_QUEST_ID,slot},"desert_willy_return");
                }else WorkChild(j,"player.social",new{npc="Willy",mode="deliver",quest_id=DesertFestival.FISHING_QUEST_ID},"desert_willy_return");
                return;
            }
            if(j.Attempts>=40||Game1.timeOfDay>=j.Until-100){StopSemanticWork(j,"desert_fishing_supply_time_or_attempt_limit");return;}
            if(Game1.player.Stamina<j.Reserve+10){if(TryWorkFood(j))return;StopSemanticWork(j,"desert_fishing_supply_time_or_attempt_limit");return;}
            if(Game1.currentLocation is not DesertFestival){WorkChild(j,"player.travel",new{location="DesertFestival"},"desert_fish_travel");return;}
            // DesertFestival inherits its pond via a LOCATION_FISH query; the
            // native daily quest, not a flat spawn lookup, counts the target fish.
            WorkChild(j,"player.fish",new{count=1,reserve_stamina=j.Reserve},"desert_fish_attempt");return;
        }
        var order=j.DesertNativeOrder??=Game1.player.team.specialOrders.FirstOrDefault(o=>o.orderType.Value=="DesertFestivalMarlon");
        if(order==null){StopSemanticWork(j,"desert_marlon_no_accepted_order");return;}
        if(j.DesertStage=="objective") {
            j.order_id=order.questKey.Value;int index=Enumerable.Range(0,order.objectives.Count).FirstOrDefault(i=>!order.objectives[i].failOnCompletion.Value&&!order.objectives[i].IsComplete(),-1);
            j.objective=index;j.OrderObjective=index>=0?order.objectives[index]:null;
            bool finished=order.questState.Value==SpecialOrderStatus.Complete;
            if(finished&&Game1.currentLocation is not MineShaft){j.DesertStage="rating";return;}
            if(finished&&j.MineReturnReason.Length==0)j.MineReturnReason="native_order_objective_reached";
            if(Game1.timeOfDay>=j.Until-100&&j.MineReturnReason.Length==0)j.MineReturnReason="desert_challenge_time_return";
            TickMineTrip(j);return;
        }
        if(j.DesertStage=="rating") {
            if(Game1.currentLocation is not DesertFestival){WorkChild(j,"player.travel",new{location="DesertFestival"},"desert_rating_return");return;}
            j.DesertStage="finished";WorkChild(j,"player.festival_visit",new{activity="desert_rating"},"desert_gil_claim");return;
        }
        bool won=order.questState.Value==SpecialOrderStatus.Complete&&!order.unclaimedRewards.ContainsKey(Game1.player.UniqueMultiplayerID);
        j.evidence.Add(new{kind="native_desert_marlon_result",order=order.questKey.Value,completed=won,objectives=order.objectives.Select((o,i)=>OrderRules.Describe(o,i)),rating=Game1.player.team.highestCalicoEggRatingToday.Value+1,eggs=Game1.player.Items.CountId("CalicoEgg")-j.DesertEggsBefore,reason=j.MineReturnReason});
        bool ratingClaimed=Game1.player.team.highestCalicoEggRatingToday.Value==0||Game1.Date==Game1.player.lastGotPrizeFromGil.Value;
        StopSemanticWork(j,won&&ratingClaimed?"native_desert_marlon_challenge_verified":"desert_marlon_returned_with_partial_progress",won&&ratingClaimed);
    }
}
