using System.Reflection;
using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Constants;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Tools;

namespace Together;

// Passive festivals run on ordinary maps and clocks. One admitted visit owns
// its walking, menus and optional rod; no background controller or replay loop.
public sealed partial class PlayerExecutor {
    private string passiveActivity="",passiveStage="";
    private Point? passiveTile;
    private bool passiveInteracted,passiveRewardPending,passiveFishing;
    private int passiveBudget,passiveKeep,passiveTier,passiveCasts,passiveBaseline,passiveRace=-1;
    private double passiveStepStarted;
    private IClickableMenu? passiveReward;
    private GameLocation? passiveBoundLocation;
    private static readonly BindingFlags PassiveFields=BindingFlags.Instance|BindingFlags.NonPublic;
    internal bool OwnsPassiveFishing=>Current?.skill=="player.festival_visit"&&passiveFishing&&Game1.currentLocation==passiveBoundLocation&&Game1.CurrentEvent==null;
    private static int BagCount(string id)=>Game1.player.Items.Where(i=>i?.QualifiedItemId==id).Sum(i=>i.Stack);
    private static string PassiveId(string activity)=>activity switch {"night_market" or "submarine"=>"NightMarket","desert" or "desert_willy" or "desert_marlon" or "desert_rating" or "desert_shop" or "desert_statue"=>"DesertFestival","trout"=>"TroutDerby","squid"=>"SquidFest",_=>throw new InvalidOperationException("unknown_passive_festival")};
    private static bool PassivePlace(string activity)=>activity switch {
        "night_market" or "submarine"=>Game1.currentLocation is BeachNightMarket,
        "desert" or "desert_willy" or "desert_marlon" or "desert_rating" or "desert_shop"=>Game1.currentLocation is DesertFestival,
        "desert_statue"=>Game1.currentLocation is StardewValley.Locations.MineShaft {mineLevel:>120},"trout"=>Game1.currentLocation is Forest,
        "squid"=>Game1.currentLocation is Beach,_=>false};
    internal static object ReadFestivalCalendar() {
        var entries=new List<FestivalCalendarEntry>();
        foreach(var festival in DataLoader.Festivals_FestivalDates(Game1.content).Where(f=>f.Key.StartsWith(Game1.currentSeason,StringComparison.Ordinal))) {
            var data=Game1.content.Load<Dictionary<string,string>>("Data/Festivals/"+festival.Key);
            var entry=FestivalCalendar.Entry(festival.Key,festival.Value,Game1.currentSeason,Game1.dayOfMonth,data.GetValueOrDefault("conditions"));
            if(entry!=null)entries.Add(entry);
        }
        return FestivalCalendar.View(entries,Game1.dayOfMonth);
    }
    internal static object ReadFestivals()=>new {
        festival_calendar=ReadFestivalCalendar(),
        traditional=Game1.CurrentEvent is {isFestival:true} e?new{id=e.id,name=e.FestivalName,supported=FestivalRules.Supported(e.id)}:null,
        passive=new[]{"night_market","submarine","desert","trout","squid"}.Select(a=>new {
            activity=a,id=PassiveId(a),today=Utility.IsPassiveFestivalDay(PassiveId(a)),open=Utility.IsPassiveFestivalOpen(PassiveId(a)),here=PassivePlace(a),
            location=a switch{"night_market" or "submarine"=>"BeachNightMarket","desert"=>"DesertFestival","trout"=>"Forest",_=>"Beach"},
            minimum_gold=a=="submarine"?1000:0,
            available=a=="night_market"?"免费咖啡、人鱼演出与贝壳解谜":a=="submarine"?"1000金原生潜艇票、钓鱼、上浮离船":a=="desert"?"学者问答、年度仙人掌、厨师餐食、一次免费赛跑竞猜":a=="trout"?"真实钓鱼、金色标签兑换奖励":"真实钓鱿鱼、按当天原生分数领取奖励"
        }),desert_side_activities=new{challenge_tool="festival.desert_challenge",challenges=new[]{"willy","marlon"},visits=new[]{"desert_willy","desert_marlon","desert_rating","desert_shop","desert_statue"},shop="desert_shop→shop.read→player.buy(trade_item=(O)CalicoEgg,trade_budget=明确预算)"},note="先到会场再调用player.festival_visit；普通游戏时间照常推进。费用须显式budget，渔获和赛跑不保证获胜；标签兑换尊重任务预留。"
    };
    private void StartPassiveFestival(JsonElement args) {
        passiveActivity=AgentToolRegistry.Text(args,"activity");string id=PassiveId(passiveActivity);
        passiveBudget=AgentToolRegistry.Number(args,"budget",0);passiveKeep=AgentToolRegistry.Number(args,"keep_gold",0);
        passiveTier=AgentToolRegistry.Number(args,"tier",1);passiveCasts=AgentToolRegistry.Number(args,"casts",12);
        if(passiveBudget is <0 or >2000||passiveKeep<0||passiveTier is <1 or >4||passiveCasts is <1 or >20)throw new InvalidOperationException("invalid_passive_festival_limits");
        if(!Utility.IsPassiveFestivalOpen(id)||!PassivePlace(passiveActivity))throw new InvalidOperationException("passive_festival_not_open_at_this_location");
        if(Game1.timeOfDay>=2200)throw new InvalidOperationException("passive_festival_too_late_return_home");
        if(passiveActivity is "trout" or "squid" or "submarine"&&!Game1.player.Items.Any(i=>i is FishingRod))throw new InvalidOperationException("fishing_rod_missing");
        if(passiveActivity=="submarine"&&(passiveBudget<1000||Game1.player.Money-1000<passiveKeep))throw new InvalidOperationException("submarine_ticket_budget_insufficient");
        CapacityAdapter.RequireSlots(Game1.player,passiveActivity=="desert"?2:1);
        passiveFishing=passiveRewardPending=false;passiveReward=null;passiveRace=-1;
        passiveBoundLocation=Game1.currentLocation;
        if(StartDesertActivity(args))return;
        PassiveStep(passiveActivity switch{"night_market"=>"coffee","submarine"=>"board","desert"=>"scholar",_=>"fish_start"});
        Current!.effects.Add(new{kind="passive_festival_entered",activity=passiveActivity,id,day=Game1.Date.TotalDays});
    }
    private void PassiveStep(string stage) {
        StopWalk();passiveStage=stage;passiveTile=null;passiveInteracted=false;passiveStepStarted=activeSeconds;
        passiveBaseline=BagCount(stage=="coffee"?"(O)395":stage=="pearl"?"(O)797":"(O)CalicoEgg");
        Current!.phase="festival_visit_"+stage;
    }
    private bool PassiveTravel(string to) {
        if(Game1.currentLocation.NameOrUniqueName==to){StopWalk();edge=null;passiveBoundLocation=Game1.currentLocation;return false;}
        destination=to;Travel();return true;
    }
    private Point PassiveFind(Func<GameLocation,int,int,bool> match) {
        var l=Game1.currentLocation;var layer=l.Map.Layers[0];
        for(int y=0;y<layer.LayerHeight;y++)for(int x=0;x<layer.LayerWidth;x++)if(match(l,x,y))return new(x,y);
        throw new InvalidOperationException("passive_festival_native_target_missing:"+passiveStage);
    }
    private void PassiveAction(string name)=>PassiveInteract(PassiveFind((l,x,y)=>l.GetTilePropertySplitBySpaces("Action","Buildings",x,y).FirstOrDefault()==name));
    private void PassiveTileIndex(string sheet,int index)=>PassiveInteract(PassiveFind((l,x,y)=>l.getTileIndexAt(x,y,"Buildings",sheet)==index));
    private void PassiveInteract(Point tile) {
        if(passiveInteracted)return;
        if(passiveTile==null){passiveTile=tile;var stand=Approach(tile,true);if(stand!=Game1.player.TilePoint)Walk(stand);}
        if(ownedController!=null&&!AtWalkTarget){MonitorWalk();return;}
        StopWalk();Adjacent(tile);Face(tile);passiveInteracted=true;passiveStepStarted=activeSeconds;
        Game1.currentLocation.checkAction(new xTile.Dimensions.Location(tile.X,tile.Y),Game1.viewport,Game1.player);
    }
    private void TickPassiveFestival() {
        if(Game1.fadeToBlack||Game1.locationRequest!=null){ObserveNativeTransition();return;}
        if(Game1.CurrentEvent!=null||Game1.currentMinigame!=null)throw new InvalidOperationException("passive_festival_interrupted_by_event");
        if(Game1.Date.TotalDays!=startDay||activeSeconds>1200)throw new InvalidOperationException("passive_festival_visit_timeout");
        if(Game1.player.controller!=null&&Game1.player.controller!=ownedController)throw new InvalidOperationException("festival_native_controller_busy");
        if(Game1.activeClickableMenu is BobberBar&&passiveFishing){TickFishing();return;}
        if(Game1.activeClickableMenu is ItemGrabMenu items) {
            bool rodReward=passiveFishing&&items.context is FishingRod;
            bool raceReward=passiveRewardPending&&passiveStage=="race_claim"&&ReferenceEquals(items.context,passiveBoundLocation);
            if((rodReward||passiveRewardPending)&&NativeRewards.IsReward(items)||raceReward) {
                if(passiveReward!=null&&!ReferenceEquals(passiveReward,items))throw new InvalidOperationException("passive_festival_reward_menu_replaced");
                passiveReward=items;if(DateTime.UtcNow<nextInteraction)return;nextInteraction=DateTime.UtcNow.AddMilliseconds(180);
                var step=NativeRewards.Step(items,raceReward?passiveBoundLocation:null);Current!.effects.Add(step.Evidence);
                if(step.Finished){passiveReward=null;passiveRewardPending=false;}return;
            }
        }
        if(Game1.activeClickableMenu is DialogueBox dialogue){PassiveDialogue(dialogue);return;}
        if(TickDesertActivityMenu())return;
        if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("passive_festival_unowned_menu");
        if(passiveFishing){TickPassiveFishing();return;}
        if(!Game1.player.CanMove||Game1.player.isEating||Game1.player.UsingTool)return;
        if(activeSeconds-passiveStepStarted>300)throw new InvalidOperationException("passive_festival_step_stalled:"+passiveStage);
        if(TickDesertActivity())return;
        switch(passiveStage) {
            case "coffee":
                if(BagCount("(O)395")>passiveBaseline){Current!.effects.Add(new{kind="native_night_market_coffee",count=BagCount("(O)395")-passiveBaseline});PassiveStep("mermaid");break;}
                if(Game1.currentLocation is BeachNightMarket night&&(bool)(typeof(BeachNightMarket).GetField("hasReceivedFreeGift",PassiveFields)?.GetValue(night)??throw new InvalidOperationException("night_market_gift_state_unavailable"))&&!passiveInteracted){Current!.effects.Add(new{kind="night_market_coffee_already_received"});PassiveStep("mermaid");break;}
                PassiveTileIndex("night market",69);break;
            case "mermaid":
                if(PassiveTravel("MermaidHouse"))break;
                // Observe the real show clock; never skip or advance its animation.
                float elapsed=(float)(typeof(MermaidHouse).GetField("oldStopWatchTime",PassiveFields)?.GetValue(Game1.currentLocation)??throw new InvalidOperationException("mermaid_native_clock_unavailable"));
                if(elapsed<68000)break;
                Current!.effects.Add(new{kind="native_mermaid_show_watched",elapsed_ms=elapsed});
                PassiveStep(Game1.player.mailReceived.Contains("gotPearl")?"return_market":"clam_0");break;
            case "clam_0":case "clam_1":case "clam_2":case "clam_3":case "clam_4":
                int tone=passiveStage[^1]-'0';int[] melody={0,4,3,1,2};
                PassiveTileIndex("mermaid_tiles",56+melody[tone]);
                if(passiveInteracted&&(tone==4||activeSeconds-passiveStepStarted>.5)){Current!.effects.Add(new{kind="native_mermaid_clam",tone=melody[tone]});PassiveStep(tone==4?"pearl":"clam_"+(tone+1));}break;
            case "pearl":
                if(Game1.player.mailReceived.Contains("gotPearl")&&BagCount("(O)797")>passiveBaseline){Current!.effects.Add(new{kind="native_mermaid_pearl_received",count=1});PassiveStep("return_market");}break;
            case "return_market":if(!PassiveTravel("BeachNightMarket"))PassiveFinish();break;
            case "board":if(!PassiveTravel("Submarine"))PassiveStep("submerge");break;
            case "submerge":
                if(Game1.currentLocation is Submarine sub&&sub.submerged.Value){if(sub.canFishHere())PassiveStep("fish_start");break;}
                PassiveTileIndex("submarine tiles",217);break;
            case "fish_start":
                passiveBoundLocation=Game1.currentLocation;
                origin=Game1.currentLocation.NameOrUniqueName;
                StartFishing(JsonSerializer.SerializeToElement(new{count=20,reserve_stamina=30,item=passiveActivity=="trout"?"(O)138":passiveActivity=="squid"?"(O)151":""}));
                passiveFishing=true;passiveStepStarted=activeSeconds;break;
            case "claim":PassiveAction(passiveActivity=="trout"?"TroutDerbyBooth":"SquidFestBooth");break;
            case "claimed":
                if(passiveRewardPending){if(activeSeconds-passiveStepStarted<2)break;passiveRewardPending=false;}
                Current!.effects.Add(new{kind="native_fishing_festival_claim_checked",activity=passiveActivity,score=PassiveFishingScore(),tags_turned_in=Game1.stats.Get("GoldenTagsTurnedIn"),squid_reward_tiers=Game1.player.mailReceived.Count(m=>m.StartsWith("GotSquidFestReward_"+Game1.year+"_"+Game1.dayOfMonth+"_"))});PassiveFinish();break;
            case "ascend":
                var boat=(Submarine)Game1.currentLocation;
                if(!boat.submerged.Value&&!boat.ascending.Value){PassiveStep("return_market");break;}
                if(!boat.ascending.Value)PassiveTileIndex("submarine tiles",217);break;
            case "scholar":
                var desert=(DesertFestival)Game1.currentLocation;
                if((int)(typeof(DesertFestival).GetField("_currentScholarQuestion",PassiveFields)?.GetValue(desert)??-1)==-2){Current!.effects.Add(new{kind="desert_scholar_previous_attempt_failed",retry=false});PassiveStep("cactus");break;}
                if(Game1.player.mailReceived.Contains(desert.GetScholarMail())) {
                    if(passiveInteracted&&BagCount("(O)CalicoEgg")<passiveBaseline+50)break;
                    Current!.effects.Add(new{kind="native_desert_scholar",already_claimed=!passiveInteracted,eggs=BagCount("(O)CalicoEgg")-passiveBaseline});PassiveStep("cactus");break;
                }
                PassiveAction("DesertScholar");break;
            case "cactus":
                var fair=(DesertFestival)Game1.currentLocation;
                if(Game1.player.mailReceived.Contains(fair.GetCactusMail())){Current!.effects.Add(new{kind="native_desert_cactus",already_claimed=!passiveInteracted});PassiveStep("meal");break;}
                PassiveAction("DesertCactusMan");break;
            case "meal":
                if(Game1.player.buffs.AppliedBuffs.ContainsKey("DesertFestival")){Current!.effects.Add(new{kind="native_desert_meal",buff="DesertFestival"});PassiveStep("race");break;}
                PassiveAction("DesertFood");break;
            case "race":
                var race=(DesertFestival)Game1.currentLocation;
                if(passiveInteracted&&passiveRace>=0&&(race.raceGuesses.ContainsKey(Game1.player.UniqueMultiplayerID)||!race.nextRaceGuesses.ContainsKey(Game1.player.UniqueMultiplayerID))&&
                    race.currentRaceState.Value>=DesertFestival.RaceState.RaceEnd){
                    bool prize=race.rewardsToCollect.TryGetValue(Game1.player.UniqueMultiplayerID,out int rewards)&&rewards>0||
                        race.specialRewardsCollected.TryGetValue(Game1.player.UniqueMultiplayerID,out bool collected)&&!collected;
                    if(prize)PassiveStep("race_claim");else{Current!.effects.Add(new{kind="native_desert_race_result",chosen=passiveRace,winner=race.lastRaceWinner.Value,eggs=0});PassiveFinish();}
                    break;
                }
                if(!passiveInteracted&&race.currentRaceState.Value is >=DesertFestival.RaceState.Go and <DesertFestival.RaceState.AnnounceWinner4)break;
                if(!race.CanMakeAnotherRaceGuess()&&passiveRace<0){Current!.effects.Add(new{kind="desert_races_closed"});PassiveFinish();break;}
                PassiveAction("DesertRacerMan");break;
            case "race_claim":
                if(!passiveInteracted)passiveRewardPending=true;
                PassiveAction("DesertRacerMan");
                if(passiveInteracted&&Game1.activeClickableMenu==null&&activeSeconds-passiveStepStarted>2){
                    Current!.effects.Add(new{kind="native_desert_race_result",chosen=passiveRace,winner=((DesertFestival)Game1.currentLocation).lastRaceWinner.Value,eggs=BagCount("(O)CalicoEgg")-passiveBaseline});PassiveFinish();}
                break;
        }
    }
    private int PassiveFishingScore()=>passiveActivity=="trout"?BagCount("(O)TroutDerbyTag"):passiveActivity=="squid"?(int)Game1.stats.Get(StatKeys.SquidFestScore(Game1.dayOfMonth,Game1.year)):Math.Max(0,NativeFishCount()-fishBaseline);
    private void TickPassiveFishing() {
        var rod=Game1.player.CurrentTool as FishingRod??throw new InvalidOperationException("fishing_rod_changed");
        bool idle=Game1.activeClickableMenu==null&&!Game1.player.UsingTool&&!rod.isFishing&&!rod.isCasting&&!rod.isTimingCast&&!rod.pullingOutOfWater&&!rod.fishCaught&&Game1.player.CanMove;
        int goal=passiveActivity=="squid"?(Game1.dayOfMonth==12?new[]{1,3,5,8}:new[]{2,5,7,10})[passiveTier-1]:passiveActivity=="submarine"?3:1;
        if(idle&&(PassiveFishingScore()>=goal||fishCasts>=passiveCasts||Game1.player.Stamina<38||Game1.timeOfDay>=2130)) {
            Current!.effects.Add(new{kind="native_passive_fishing_result",activity=passiveActivity,score=PassiveFishingScore(),goal,casts=fishCasts});
            passiveFishing=false;ReleaseFishing();PassiveStep(passiveActivity=="submarine"?"ascend":"claim");return;
        }
        TickFishing();
    }
    private void PassiveFinish(){Current!.effects.Add(new{kind="passive_festival_visit_finished",activity=passiveActivity});Finish("succeeded");}
    private void PassiveDialogue(DialogueBox menu) {
        if(DateTime.UtcNow<nextInteraction||menu.transitioning||menu.safetyTimer>0)return;
        nextInteraction=DateTime.UtcNow.AddMilliseconds(300);menu.finishTyping();
        if(!menu.isQuestion) {
            if(!passiveInteracted&&!passiveFishing&&passiveStage is not ("pearl" or "mermaid" or "claimed"))throw new InvalidOperationException("passive_festival_unowned_dialogue");
            Current!.effects.Add(new{kind="passive_festival_dialogue",text=menu.getCurrentString()});
            menu.receiveLeftClick(menu.xPositionOnScreen+16,menu.yPositionOnScreen+16);return;
        }
        if(!passiveInteracted)throw new InvalidOperationException("passive_festival_unowned_question");
        string question=Game1.currentLocation.lastQuestionKey??"",response=DesertActivityResponse(question)??((passiveStage,question) switch {
            ("coffee","GiftGiverQuestion")=>"Yes",("submerge","SubmergeQuestion")=>"Yes",("ascend","AscendQuestion")=>"Yes",
            ("scholar","DesertScholar")=>"Yes",("scholar","DesertScholar_Answer_")=>"Correct",("cactus","CactusMan")=>"Yes",
            ("meal","Cook_Intro" or "Cook_Intro2")=>"Yes",("meal","Cook_PickedIngredient")=>"4",("meal","Cook_ChoseSauce")=>"2",
            ("race","Race")=>"Yes",("race","Race_Guess_")=>menu.responses.FirstOrDefault(r=>int.TryParse(r.responseKey,out _))?.responseKey??throw new InvalidOperationException("desert_race_roster_unavailable"),
            ("claim","TroutDerbyBooth" or "SquidFestBooth")=>"Rewards",_=>throw new InvalidOperationException("passive_festival_unexpected_question:"+question)
        });
        int index=Array.FindIndex(menu.responses,r=>r.responseKey==response);
        if(index<0)throw new InvalidOperationException("passive_festival_response_missing");
        if(menu.responseCC==null||index>=menu.responseCC.Count)return;
        int moneyBefore=Game1.player.Money,tagsBefore=BagCount("(O)TroutDerbyTag");uint redeemedBefore=Game1.stats.Get("GoldenTagsTurnedIn");
        if(question=="SubmergeQuestion"&&(passiveBudget<1000||moneyBefore-1000<passiveKeep))throw new InvalidOperationException("submarine_ticket_budget_insufficient");
        if(question=="TroutDerbyBooth"&&tagsBefore>0) {
            var tag=Game1.player.Items.First(i=>i?.QualifiedItemId=="(O)TroutDerbyTag");ValidateConsumption?.Invoke(new Dictionary<Item,int>{{tag,1}},"","festival_trout_tag");
        }
        if(passiveStage=="claim")CapacityAdapter.RequireSlots(Game1.player,1);
        NativeMenuInput.ChooseResponse(menu,index);
        Current!.effects.Add(new{kind="native_passive_festival_answer",question,response});
        if(question=="SubmergeQuestion") {
            if(moneyBefore-Game1.player.Money!=1000||Game1.currentLocation is not Submarine s||!s.submerged.Value)throw new InvalidOperationException("submarine_ticket_not_verified");
            passiveBudget-=1000;Current.effects.Add(new{kind="native_festival_payment",cost=1000,activity="submarine"});
        }
        if(question=="Race_Guess_") {passiveRace=int.Parse(response);if(!((DesertFestival)Game1.currentLocation).nextRaceGuesses.TryGetValue(Game1.player.UniqueMultiplayerID,out int selected)||selected!=passiveRace)throw new InvalidOperationException("desert_race_guess_not_verified");}
        if(passiveStage=="claim") {
            if(passiveActivity=="trout"&&tagsBefore>0&&(tagsBefore-BagCount("(O)TroutDerbyTag")!=1||Game1.stats.Get("GoldenTagsTurnedIn")!=redeemedBefore+1))throw new InvalidOperationException("trout_tag_redemption_not_verified");
            PassiveStep("claimed");passiveInteracted=true;passiveRewardPending=true;
        }
    }
}
