using System.Text.Json;
using StardewValley;
using StardewValley.Constants;
using StardewValley.Tools;

namespace Together;
public sealed partial class ModEntry {
    private string desertLabCommand="";
    private object PassiveFestivalProbe(string mode,string id,int year,int day,int tier=1,string challenge="",int book=0) {
        bool? guardOk=null;
        // Existing lab admission enforces single player + AgentLab + EnableLab.
        switch(mode) {
            case "ai_setup":
                PassiveFestivalProbe("setup",id,year,day);
                Settings.RecordModelTrace=true;
                // This early-game source has never seen the pet introduction;
                // the copied fixture starts after that unrelated Farm cutscene.
                Game1.player.eventsSeen.Add("1590166");
                break;
            case "ai_departure":Game1.warpFarmer("Farm",64,16,false);break;
            case "setup":
                desertLabCommand="";
                PauseAutoplay("lab_passive_festival_setup");Settings.Autonomy=false;Data.Maintenance.Enabled=false;
                if(Game1.CurrentEvent!=null)throw new InvalidOperationException("passive_fixture_requires_no_event");
                Game1.exitActiveMenu();Game1.options.pauseWhenOutOfFocus=false;Game1.year=year;
                (Game1.currentSeason,Game1.dayOfMonth,Game1.timeOfDay)=id switch {
                    "night_market" or "submarine"=>("winter",14+day,1700),"desert"=>("spring",14+day,1000),
                    "trout"=>("summer",19+day,630),"squid"=>("winter",11+day,630),_=>throw new InvalidOperationException("unknown_passive_fixture")
                };
                Game1.player.Money=5000;Game1.player.Stamina=400;Game1.player.fishingLevel.Value=10;
                Game1.player.MaxItems=36;while(Game1.player.Items.Count<36)Game1.player.Items.Add(null);
                for(int i=5;i<36;i++)Game1.player.Items[i]=null;
                var rod=ItemRegistry.Create<FishingRod>("(T)IridiumRod");rod.attachments[0]=ItemRegistry.Create<StardewValley.Object>("(O)DeluxeBait",100);
                Game1.player.Items[5]=rod;Game1.player.fishCaught["(O)145"]=new[]{1,10};
                Game1.player.mailReceived.Add("ccVault");Game1.player.mailReceived.Remove("gotPearl");
                // Normal day initialization populates this set before map loading.
                // Reproduce that fixture state after moving the copied save's date.
                Game1.netWorldState.Value.ActivePassiveFestivals.Clear();
                Game1.netWorldState.Value.ActivePassiveFestivals.Add(id is "night_market" or "submarine"?"NightMarket":id=="desert"?"DesertFestival":id=="trout"?"TroutDerby":"SquidFest");
                if(id=="desert") {
                    Game1.RequireLocation<StardewValley.Locations.DesertFestival>("DesertFestival").DayUpdate(Game1.dayOfMonth);
                    StardewValley.Locations.DesertFestival.SetupFestivalDay();
                    if(challenge.Length>0) {
                        Game1.player.Items[6]=ItemRegistry.Create("(W)4");var pick=Game1.player.Items.OfType<Pickaxe>().First();pick.UpgradeLevel=4;
                        Game1.player.Items[7]=ItemRegistry.Create("(O)Salad",10);Game1.player.maxHealth=180;Game1.player.health=180;Game1.player.combatLevel.Value=10;Game1.player.miningLevel.Value=10;
                        // Place the fixture NPC at his actual festival schedule start.
                        var willy=Game1.getCharacterFromName("Willy");willy.IsInvisible=false;willy.isSleeping.Value=false;
                        var schedules=Game1.content.Load<Dictionary<string,string>>("Characters\\schedules\\Willy");
                        var schedule=schedules.FirstOrDefault(p=>p.Key.Contains("DesertFestival"));
                        if(schedule.Value!=null){var entry=schedule.Value.Split('/').Select(s=>s.Split(' ')).FirstOrDefault(s=>s.Length>4&&s[1] is "Desert" or "DesertFestival");if(entry!=null)Game1.warpCharacter(willy,"DesertFestival",new Microsoft.Xna.Framework.Vector2(int.Parse(entry[2]),int.Parse(entry[3])));}
                    }
                }
                Game1.netWorldState.Value.canDriveYourselfToday.Value=true;
                Game1.warpFarmer(id=="submarine"?"Town":id=="night_market"?"BeachNightMarket":id=="desert"?"DesertFestival":id=="trout"?"Forest":"Beach",
                    id=="submarine"?43:id=="desert"?32:id is "trout"?90:20,id=="submarine"?90:id=="desert"?55:id=="trout"?80:20,false);
                break;
            case "arrive":agentTools.Execute("player.travel",JsonSerializer.SerializeToElement(new{location="Beach"}));break;
            case "return_bus":agentTools.Execute("player.transport",JsonSerializer.SerializeToElement(new{route="from_desert",budget=0}));break;
            case "take_bus":agentTools.Execute("player.transport",JsonSerializer.SerializeToElement(new{route="desert",budget=500}));break;
            case "race_prize":
                // A separate native reward boundary fixture, not a claimed race win.
                var race=Game1.RequireLocation<StardewValley.Locations.DesertFestival>("DesertFestival");
                race.rewardsToCollect[Game1.player.UniqueMultiplayerID]=1;
                race.specialRewardsCollected[Game1.player.UniqueMultiplayerID]=true;
                agentTools.Execute("player.festival_visit",JsonSerializer.SerializeToElement(new{activity="desert"}));
                playerExecutor.ClaimPendingRacePrizeLab();break;
            case "run":agentTools.Execute("player.festival_visit",JsonSerializer.SerializeToElement(new{activity=id,budget=id=="submarine"?1000:0,casts=20,tier}));break;
            case "squid_reward":
                // Reward-boundary fixture only: no high-score fishing claim.
                int score=(day==1?new[]{1,3,5,8}:new[]{2,5,7,10})[tier-1];
                Game1.stats.Set(StatKeys.SquidFestScore(Game1.dayOfMonth,Game1.year),(uint)score);
                foreach(var mail in Game1.player.mailReceived.Where(m=>m.StartsWith("GotSquidFestReward_")).ToArray())Game1.player.mailReceived.Remove(mail);
                if(book==1)Game1.player.mailReceived.Add("GotCrabbingBook");else Game1.player.mailReceived.Remove("GotCrabbingBook");
                agentTools.Execute("player.festival_visit",JsonSerializer.SerializeToElement(new{activity="squid",tier,casts=20}));playerExecutor.ClaimSquidRewardLab();break;
            case "challenge":
                RunLabScenario(JsonSerializer.Serialize(new{scenario="agent_schedule_probe"}));
                var job=JsonSerializer.SerializeToElement(QueueLegacyAction(new AgentCall{tool="festival.desert_challenge",args=JsonSerializer.SerializeToElement(new{challenge,target_level=40,until=1900,reserve_stamina=50})}),AgentJson.Options);
                desertLabCommand=job.GetProperty("task_id").GetString()!;break;
            case "egg_shop":desertLabCommand="";agentTools.Execute("player.festival_visit",JsonSerializer.SerializeToElement(new{activity="desert_shop"}));break;
            case "combat_setup":Game1.enterMine(121);break;
            case "combat_run":
                var combatMine=Game1.currentLocation as StardewValley.Locations.MineShaft??throw new InvalidOperationException("combat_boundary_requires_mine");
                foreach(var monster in combatMine.characters.OfType<StardewValley.Monsters.Monster>().ToArray())combatMine.characters.Remove(monster);
                var origin=Game1.player.TilePoint;
                var blocked=Enumerable.Range(-6,13).SelectMany(x=>Enumerable.Range(-6,13).Select(y=>new Microsoft.Xna.Framework.Point(origin.X+x,origin.Y+y)))
                    .Where(at=>at.X>=0&&at.Y>=0&&at.X<combatMine.Map.Layers[0].LayerWidth&&at.Y<combatMine.Map.Layers[0].LayerHeight&&Math.Abs(at.X-origin.X)+Math.Abs(at.Y-origin.Y)>=3&&!PlayerExecutor.Passable(combatMine,at))
                    .OrderBy(at=>Math.Abs(at.X-origin.X)+Math.Abs(at.Y-origin.Y)).First();
                combatMine.characters.Add(new StardewValley.Monsters.Serpent(blocked.ToVector2()*64));
                agentTools.Execute("player.combat",JsonSerializer.SerializeToElement(new{count=1,min_health=40}));
                playerExecutor.Current!.effects.Add(new{kind="lab_seeded_flying_enemy",tile=new[]{blocked.X,blocked.Y},natural_festival_win=false});break;
            case "shop_read":return PlayerExecutor.ReadShop(JsonSerializer.SerializeToElement(new{}));
            case "shop_buy":
                var shop=Game1.activeClickableMenu as StardewValley.Menus.ShopMenu??throw new InvalidOperationException("native_egg_shop_required");
                var offer=shop.itemPriceAndStock.Where(p=>p.Value.TradeItem=="CalicoEgg"&&p.Value.Stock>0&&p.Value.ActionsOnPurchase?.Count is not >0&&p.Key.CanBuyItem(Game1.player)).OrderBy(p=>p.Value.TradeItemCount).First();
                agentTools.Execute("player.buy",JsonSerializer.SerializeToElement(new{shop=shop.ShopId,item=offer.Key.QualifiedItemId,count=1,currency=shop.currency,budget=offer.Value.Price,max_unit_price=offer.Value.Price,trade_item="(O)CalicoEgg",trade_budget=offer.Value.TradeItemCount??5}));break;
            case "fishing_debug":
                var fish=Game1.player.questLog.OfType<StardewValley.Quests.FishingQuest>().First();var fishingRod=Game1.player.Items.OfType<FishingRod>().First();
                return new{item=fish.ItemId.Value,spawns=FishingRules.Spawns(Game1.currentLocation,fish.ItemId.Value).Select(s=>new{s.ItemId,block=FishingRules.Block(Game1.currentLocation,fishingRod,fish.ItemId.Value,s)}),sites=FishingRules.Sites(Game1.currentLocation,fishingRod,fish.ItemId.Value).Count(),generic_sites=FishingRules.Sites(Game1.currentLocation,fishingRod,"").Count()};
            case "budget_guard":
                int before=Game1.player.Money;
                agentTools.Execute("player.festival_visit",JsonSerializer.SerializeToElement(new{activity="submarine",budget=0}));
                guardOk=playerExecutor.Current is {status:"failed",error:"submarine_ticket_budget_insufficient"}&&Game1.player.Money==before&&Game1.activeClickableMenu==null&&Game1.player.controller==null;
                break;
            case "contracts":
                var tools=AgentToolDiscovery.Select(AgentToolRegistry.Catalog,JsonSerializer.SerializeToElement(new{now=AgentSnapshot()}));
                var cap=NativeCosts.PurchaseCap("player.festival_visit",JsonSerializer.SerializeToElement(new{budget=1000}));
                var costs=NativeCosts.Read(JsonSerializer.SerializeToElement(new{kind="native_festival_payment",cost=1000})).ToArray();
                guardOk=tools.ContainsKey("festival.read")&&tools.ContainsKey("player.festival_visit")&&cap==1000&&costs.Length==1&&costs[0] is {Currency:"gold",Amount:1000}&&
                    ToolLocationContract.Bind("player.festival_visit","Farm","player.travel","","BeachNightMarket")=="BeachNightMarket";
                break;
            case "read":break;
            default:throw new InvalidOperationException("unknown_passive_probe_mode");
        }
        return new{action=desertLabCommand.Length>0?AgentReceipt(desertLabCommand,false):(object?)playerExecutor.Current,child=playerExecutor.Current,guard_ok=guardOk,autoplay_status=Data.Autoplay.Status,autoplay_detail=Data.Autoplay.Detail,sleeps=Data.Autoplay.SleepDays,festivals=PlayerExecutor.ReadFestivals(),day=Game1.Date.TotalDays,time=Game1.timeOfDay,
            location=Game1.currentLocation.NameOrUniqueName,location_type=Game1.currentLocation.GetType().Name,tile=new[]{Game1.player.TilePoint.X,Game1.player.TilePoint.Y},
            menu=Game1.activeClickableMenu?.GetType().Name,controller=Game1.player.controller?.GetType().Name,can_move=Game1.player.CanMove,
            moving=Game1.player.isMoving(),using_tool=Game1.player.UsingTool,transitioning=Game1.fadeToBlack||Game1.locationRequest!=null,event_id=Game1.CurrentEvent?.id,calls=Data.Calls,money=Game1.player.Money,stamina=Game1.player.Stamina,
            route_debug=playerExecutor.PassiveRouteDebugLab(),
            bag=Game1.player.Items.Where(i=>i!=null).Select(i=>new{id=i.QualifiedItemId,quality=i.Quality,count=i.Stack}),
            squid_score=Game1.stats.Get(StatKeys.SquidFestScore(Game1.dayOfMonth,Game1.year)),tags_redeemed=Game1.stats.Get("GoldenTagsTurnedIn"),
            reward_mail=Game1.player.mailReceived.Where(m=>m is "gotPearl" or "GotCrabbingBook"||m.Contains("Scholar")||m.Contains("Cactus")||m.StartsWith("GotSquidFestReward_")),
            desert=new{willy=Game1.getCharacterFromName("Willy")?.currentLocation?.NameOrUniqueName,schedule=Game1.content.Load<Dictionary<string,string>>("Characters\\schedules\\Willy").Where(p=>p.Key.Contains("DesertFestival")),quests=Game1.player.questLog.Where(q=>q.id.Value=="98765").Select(q=>new{type=q.GetType().Name,completed=q.completed.Value,description=q.currentObjective}),orders=Game1.player.team.specialOrders.Select(o=>new{id=o.questKey.Value,state=o.questState.Value.ToString(),objectives=o.objectives.Select((o,i)=>OrderRules.Describe(o,i))}),rating=Game1.player.team.highestCalicoEggRatingToday.Value,statues=StardewValley.Locations.MineShaft.totalCalicoStatuesActivatedToday,claimed=Game1.Date==Game1.player.lastGotPrizeFromGil.Value},
            race=Game1.currentLocation is StardewValley.Locations.DesertFestival f?new{state=f.currentRaceState.Value.ToString(),winner=f.lastRaceWinner.Value,guesses=f.nextRaceGuesses.Pairs.Select(p=>p.Value)}:null};
    }
}
public sealed partial class PlayerExecutor {
    internal void ClaimSquidRewardLab() {
        if(Game1.player.Name!="AgentLab"||Current is not {skill:"player.festival_visit",status:"running"}||passiveActivity!="squid")throw new InvalidOperationException("isolated_squid_reward_fixture_required");
        Current.effects.Add(new{kind="lab_seeded_squid_score",score=PassiveFishingScore(),earned_fishing_score=false});PassiveStep("claim");
    }
    internal void ClaimPendingRacePrizeLab() {
        if(Game1.player.Name!="AgentLab"||Current is not {skill:"player.festival_visit",status:"running"}||Game1.currentLocation is not StardewValley.Locations.DesertFestival)throw new InvalidOperationException("isolated_pending_prize_fixture_required");
        Current.effects.Add(new{kind="lab_seeded_pending_race_prize",expected=20,earned_race_win=false});
        PassiveStep("race_claim");
    }
    internal object PassiveRouteDebugLab() {
        var l=Game1.currentLocation;var p=Game1.player;
        var next=p.nextPosition(0);var warp=l.isCollidingWithWarp(next,p);
        return new{position=p.Position.ToString(),bounds=p.GetBoundingBox().ToString(),p.freezePause,Game1.freezeControls,sitting=p.IsSitting(),directions=p.movementDirections,
            next=ownedController?.pathToEndPoint?.Count>0?ownedController.pathToEndPoint.Peek().ToString():null,
            up_collision=!NativeBodyPassable(l,next),
            up_warp=warp==null?null:new{warp.TargetName,warp.TargetX,warp.TargetY,warp.X,warp.Y},
            neighbors=l.characters.Where(n=>Microsoft.Xna.Framework.Vector2.DistanceSquared(n.Tile,p.Tile)<25).Select(n=>new{n.Name,bounds=n.GetBoundingBox().ToString()})};
    }
}
