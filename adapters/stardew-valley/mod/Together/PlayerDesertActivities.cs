using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Quests;
using StardewValley.SpecialOrders;
using StardewValley.SpecialOrders.Objectives;

namespace Together;
public sealed partial class PlayerExecutor {
    private static RouteResolution DesertSocialReturnRoute(GameLocation festival,Point start) {
        // This return uses the native bus interaction, not a normal map warp.
        var reachable=ReachableTiles(festival,start,out bool exhausted);Point? stop=null;
        var layer=festival.Map.Layers[0];
        for(int y=0;y<layer.LayerHeight&&!stop.HasValue;y++)for(int x=0;x<layer.LayerWidth;x++)
            if(festival.doesTileHaveProperty(x,y,"TouchAction","Back")=="DesertBus"&&reachable.ContainsKey(new(x,y))){stop=new(x,y);break;}
        if(exhausted||!stop.HasValue||LoadedLocation("BusStop") is not {} bus)return new(null,start,0,"desert_return_bus_unreachable",Array.Empty<object>());
        var tail=ResolveRoute(bus,Utility.getHomeOfFarmer(Game1.player).NameOrUniqueName,new Point(22,10));
        return tail with {Transitions=tail.Transitions+1,Evidence=tail.Evidence.Append((object)new{kind="native_return_transport",route="from_desert",cost=0,tile=new[]{stop.Value.X,stop.Value.Y}}).ToArray()};
    }
    private string desertOrder="";
    private bool desertMarlonIntroduced;
    private int desertStatuesBefore,desertRatingEggs;
    private Quest? desertFishingQuest;
    private bool StartDesertActivity(JsonElement args) {
        desertOrder=AgentToolRegistry.Text(args,"order_id");desertFishingQuest=null;
        if(passiveActivity=="desert_willy"){PassiveStep("willy_accept");return true;}
        if(passiveActivity=="desert_marlon") {
            desertMarlonIntroduced=Game1.player.mailReceived.Contains("Desert_Festival_Marlon");PassiveStep("marlon");return true;
        }
        if(passiveActivity=="desert_rating"){desertRatingEggs=BagCount("(O)CalicoEgg");PassiveStep("gil");return true;}
        if(passiveActivity=="desert_shop"){PassiveStep("egg_shop");return true;}
        if(passiveActivity=="desert_statue"){desertStatuesBefore=MineShaft.totalCalicoStatuesActivatedToday;PassiveStep("calico_statue");return true;}
        return false;
    }
    private string? DesertActivityResponse(string question)=> (passiveStage,question) switch {
        ("willy_accept","Fishing_Quest")=>"Yes",("gil","Gil_EggRating")=>"Yes",_=>null
    };
    private bool TickDesertActivityMenu() {
        if(passiveStage=="egg_shop"&&Game1.activeClickableMenu is ShopMenu shop&&shop.ShopId=="DesertFestival_EggShop") {
            Current!.effects.Add(new{kind="native_desert_egg_shop_opened",shop=shop.ShopId,budget_required="player.buy trade_item=(O)CalicoEgg, trade_budget=explicit"});Finish("succeeded");return true;
        }
        if(passiveStage!="marlon"||Game1.activeClickableMenu is not SpecialOrdersBoard board||board.boardType!="DesertFestivalMarlon")return false;
        var choices=new[]{(Order:board.leftOrder,Button:board.acceptLeftQuestButton),(Order:board.rightOrder,Button:board.acceptRightQuestButton)}
            .Where(c=>c.Order!=null&&c.Button.visible&&(desertOrder.Length==0||c.Order.questKey.Value==desertOrder))
            .Where(c=>DesertOrderSupported(c.Order!))
            .OrderBy(c=>c.Order!.objectives.Sum(o=>o.GetMaxCount()));
        var selected=choices.FirstOrDefault();
        if(selected.Order==null)throw new InvalidOperationException("desert_marlon_no_supported_challenge_mummy_requires_crusader_weapon");
        StartQuestAcceptance(JsonSerializer.SerializeToElement(new{id=selected.Order.questKey.Value}));return true;
    }
    private static bool DesertOrderSupported(SpecialOrder order)=>!order.objectives.OfType<SlayObjective>().Any(o=>o.targetNames.Any(n=>n.Contains("Mummy")))||
        Game1.player.Items.OfType<StardewValley.Tools.MeleeWeapon>().Any(w=>!w.isScythe()&&w.hasEnchantmentOfType<StardewValley.Enchantments.CrusaderEnchantment>());
    private bool TickDesertActivity() {
        switch(passiveStage) {
            case "willy_accept":
                desertFishingQuest=Game1.player.questLog.FirstOrDefault(q=>q.id.Value==DesertFestival.FISHING_QUEST_ID&&!q.completed.Value);
                if(desertFishingQuest!=null) {
                    Current!.effects.Add(new{kind="native_desert_fishing_quest_accepted",quest=desertFishingQuest.id.Value,type=desertFishingQuest.GetType().Name});PassiveFinish();return true;
                }
                if(Game1.Date==Game1.player.lastDesertFestivalFishingQuest.Value){Current!.effects.Add(new{kind="desert_willy_already_accepted_today"});PassiveFinish();return true;}
                PassiveAction("DesertFishingBoard");return true;
            case "marlon":
                var current=Game1.player.team.specialOrders.FirstOrDefault(o=>o.orderType.Value=="DesertFestivalMarlon");
                if(current!=null){Current!.effects.Add(new{kind="native_desert_marlon_existing_order",order=current.questKey.Value,state=current.questState.Value.ToString()});PassiveFinish();return true;}
                if(!desertMarlonIntroduced&&Game1.player.mailReceived.Contains("Desert_Festival_Marlon")){desertMarlonIntroduced=true;passiveInteracted=false;passiveTile=null;}
                PassiveAction("DesertMarlon");return true;
            case "gil":
                if(Game1.player.team.highestCalicoEggRatingToday.Value==0){Current!.effects.Add(new{kind="desert_gil_no_earned_rating"});PassiveFinish();return true;}
                if(Game1.Date==Game1.player.lastGotPrizeFromGil.Value&&(!passiveInteracted||BagCount("(O)CalicoEgg")>desertRatingEggs)) {
                    Current!.effects.Add(new{kind="native_desert_gil_prize",rating=Game1.player.team.highestCalicoEggRatingToday.Value+1,eggs=BagCount("(O)CalicoEgg")-desertRatingEggs,already_claimed=!passiveInteracted});PassiveFinish();return true;
                }
                passiveRewardPending=true;PassiveAction("DesertGil");return true;
            case "egg_shop":PassiveAction("DesertEggShop");return true;
            case "calico_statue":
                if(MineShaft.totalCalicoStatuesActivatedToday>desertStatuesBefore){Current!.effects.Add(new{kind="native_calico_statue_activated",rating=Game1.player.team.calicoEggSkullCavernRating.Value,activated=MineShaft.totalCalicoStatuesActivatedToday-desertStatuesBefore});PassiveFinish();return true;}
                PassiveTileIndex("mine",284);return true;
        }
        return false;
    }
}
