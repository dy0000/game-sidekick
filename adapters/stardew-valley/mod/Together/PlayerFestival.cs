// Adapted from NagiBridge's MIT festival interfaces and NagiFestivalBots.
// Copyright (c) 2026 anqinou-art. See third-party/NagiBridge-MIT.txt.
// Use native walking/menus and observed score changes instead of coordinate warps.
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Menus;

namespace Together;
public sealed partial class PlayerExecutor {
    private Event? festivalEvent;
    private GameLocation? festivalLocation;
    private NPC? festivalFocus;
    private readonly HashSet<string> festivalTalked=new();
    private readonly HashSet<Point> festivalMissedEggs=new();
    private List<Point>? festivalEggs;
    private Point? festivalEgg;
    private string festivalPurpose="";
    private bool festivalMainRequested,festivalDanceAttempted,festivalHuntSeen,festivalInteractionPending;
    private bool festivalDanceAnswered;
    internal string? LastFestivalSummary {get;private set;}
    private bool festivalHadStrawHat;
    private string? festivalDancePartner;
    internal bool BuyEggFestivalStrawberries {get;set;}
    internal Action<int>? EggFestivalStrawberriesBought {get;set;}
    private bool festivalShopDone;
    private Point? festivalBooth;
    private const string EggFestivalShop="Festival_EggFestival_Pierre";
    private const string StrawberrySeeds="(O)745";
    private static readonly Func<ShopMenu,ISalable,ISalable?,int,int,int,bool> BuyFestivalStock=
        AccessTools.MethodDelegate<Func<ShopMenu,ISalable,ISalable?,int,int,int,bool>>(AccessTools.Method(typeof(ShopMenu),"tryToPurchaseItem"));
    private int festivalScoreBefore,festivalDanceInteractions,festivalNpcMoves;
    private double festivalLastProgress;

    private void StartFestival() {
        LastFestivalSummary=null;
        var e=Game1.CurrentEvent;
        if(e is not {isFestival:true}||!FestivalRules.Supported(e.id))throw new InvalidOperationException("festival_not_supported");
        festivalHadStrawHat=e.id=="festival_spring13"&&HasStrawHat();
        festivalDancePartner=null;
        festivalEvent=e;festivalLocation=Game1.currentLocation;festivalFocus=null;festivalEgg=null;festivalEggs=null;
        festivalTalked.Clear();festivalMissedEggs.Clear();festivalPurpose="";
        festivalMainRequested=festivalDanceAttempted=festivalHuntSeen=festivalInteractionPending=false;festivalLastProgress=activeSeconds;
        festivalDanceAnswered=false;festivalDanceInteractions=festivalNpcMoves=0;
        festivalBooth=null;festivalShopDone=!BuyEggFestivalStrawberries||e.id!="festival_spring13";
        ResetFestivalActivities();
        Current!.phase="festival_social";
        Current.effects.Add(new{kind="festival_entered",id=e.id,name=e.FestivalName,automatic=true});
    }
    private void TickFestival() {
        var e=festivalEvent??throw new InvalidOperationException("festival_binding_missing");
        if(Game1.fadeToBlack||Game1.locationRequest!=null){StopWalk();return;}
        if(Game1.CurrentEvent!=e) {
            StopWalk();
            if(Game1.CurrentEvent!=null)throw new InvalidOperationException("festival_replaced_by_another_event");
            if(Game1.IsMasterGame&&!festivalMainRequested&&!festivalHuntSeen)throw new InvalidOperationException("festival_left_before_activity");
            Current!.effects.Add(new{kind="festival_ended",id=e.id,eggs_collected=e.id=="festival_spring13"?Current.completed:0});
            LastFestivalSummary=FestivalSummary(e);
            Finish("succeeded");return;
        }
        if(e.id=="festival_spring24"&&Game1.player.dancePartner.Value is {} partnerAtDance)
            festivalDancePartner=partnerAtDance.displayName;
        if(Game1.currentLocation!=festivalLocation) {
            // Moonlight Jellies changes the temporary map inside its native
            // main program. The exact bound event still owns this transition.
            if((Game1.IsMasterGame&&!festivalMainRequested)||e.playerControlSequence)throw new InvalidOperationException("festival_location_changed");
            StopWalk();festivalLocation=Game1.currentLocation;
            Current!.effects.Add(new{kind="festival_native_map_change",id=e.id,location=festivalLocation.NameOrUniqueName});
        }
        if(activeSeconds>600)throw new InvalidOperationException("festival_activity_timeout");
        // The native whistle ends player control. Release our path before any
        // dialogue/transition handling, including a whistle received mid-walk.
        bool hunting=e.id=="festival_spring13"&&e.playerControlSequence&&e.playerControlSequenceID=="eggHunt"&&e.festivalTimer>0;
        if(festivalHuntSeen&&!hunting){StopWalk();festivalEgg=null;Current!.phase="festival_program";}
        if(!e.playerControlSequence||Game1.activeClickableMenu!=null)StopWalk();
        if(e.playerControlSequence&&Game1.player.controller!=null&&Game1.player.controller!=ownedController)
            throw new InvalidOperationException("festival_native_controller_busy");
        if(TickFestivalActivityInput(e))return;
        if(festivalBooth.HasValue&&Game1.activeClickableMenu is ShopMenu shop){BuyStrawberries(shop);return;}
        if(Game1.activeClickableMenu is DialogueBox dialogue){TickFestivalDialogue(dialogue);return;}
        if(Game1.activeClickableMenu is ReadyCheckDialog)return;
        if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("festival_menu_requires_player:"+Game1.activeClickableMenu.GetType().Name);
        if(Game1.currentMinigame!=null)throw new InvalidOperationException("festival_minigame_not_supported");
        if(!Game1.player.CanMove||Game1.player.UsingTool||!e.playerControlSequence)return;
        if(EnterFestivalInterior())return;
        if(hunting){festivalHuntSeen=true;festivalMainRequested=true;TickEggHunt(e);return;}
        if(!festivalShopDone&&VisitEggFestivalShop(e))return;
        if(TickFestivalActivity(e))return;
        if(festivalMainRequested)return; // native main program ends/warps the player.
        if(activeSeconds-festivalLastProgress>30)throw new InvalidOperationException("festival_interaction_stalled");
        if(festivalInteractionPending) {
            // A dancer first says their greeting; the invitation is offered on
            // the next interaction. Keep that actor until the actual branch.
            bool greetAgain=festivalPurpose=="dance"&&!festivalDanceAnswered&&festivalDanceInteractions<3;
            if(festivalPurpose=="dance"&&festivalDanceAnswered)
                Current!.effects.Add(new{kind="flower_dance_invitation",npc=festivalFocus?.Name,accepted=Game1.player.dancePartner.Value==festivalFocus});
            if(!greetAgain)festivalFocus=null;
            festivalInteractionPending=false;
        }
        if(festivalFocus!=null){TickFestivalApproach();return;}
        foreach(var npc in e.actors.Where(n=>festivalTalked.Count<3&&n.Name!="Lewis"&&!n.IsInvisible&&!festivalTalked.Contains(n.Name)&&
            (e.id!="festival_winter25"||n.Name!=e.secretSantaRecipient?.Name)).OrderBy(n=>Vector2.DistanceSquared(n.Tile,Game1.player.Tile))) {
            festivalTalked.Add(npc.Name);
            if(TryFestivalApproach(npc,"talk"))return;
        }
        if(!Game1.IsMasterGame&&e.id=="festival_fall16"){BeginFestivalLeave();return;}
        if(StartFestivalActivity(e))return;
        if(e.id=="festival_spring24"&&!festivalDanceAttempted) {
            festivalDanceAttempted=true;
            var partner=e.actors.Where(n=>n.datable.Value&&!n.HasPartnerForDance&&(!n.isMarried()||n.Name==Game1.player.spouse)&&
                (Game1.player.getFriendshipLevelForNPC(n.Name)>=1000||n.Name==Game1.player.spouse))
                .OrderByDescending(n=>Game1.player.getFriendshipLevelForNPC(n.Name)).FirstOrDefault();
            if(partner!=null&&TryFestivalApproach(partner,"dance"))return;
            Current!.effects.Add(new{kind="flower_dance_no_available_partner",watching_allowed=true});
        }
        if(!Game1.IsMasterGame){festivalLastProgress=activeSeconds;return;}
        var host=e.actors.FirstOrDefault(n=>n.Name=="Lewis")??throw new InvalidOperationException("festival_host_missing");
        if(!TryFestivalApproach(host,"host"))throw new InvalidOperationException("festival_host_unreachable");
    }
    private static bool HasStrawHat()=>Game1.player.hat.Value?.QualifiedItemId=="(H)28"||
        Game1.player.Items.Any(i=>i?.QualifiedItemId=="(H)28");

    private bool VisitEggFestivalShop(Event e) {
        if(!festivalBooth.HasValue) {
            festivalShopDone=true;
            if(Game1.player.Money<100||festivalLocation?.Map.GetLayer("Buildings") is not {} layer)return false;
            var booths=from y in Enumerable.Range(0,layer.LayerHeight) from x in Enumerable.Range(0,layer.LayerWidth)
                      let action=festivalLocation.GetTilePropertySplitBySpaces("Action","Buildings",x,y)
                      where action.Length>=2&&action[0] is "Shop" or "OpenShop"&&action[1] is "shop" or EggFestivalShop
                      orderby Vector2.DistanceSquared(new Vector2(x,y),Game1.player.Tile)
                      select new Point(x,y);
            foreach(var booth in booths) {
                try {
                    var stand=Approach(booth,true);
                    if(stand!=Game1.player.TilePoint)Walk(stand);
                    festivalBooth=booth;festivalShopDone=false;Current!.phase="festival_strawberry_shop";return true;
                }catch(InvalidOperationException ex) when(ex.Message is "no_path" or "exit_unreachable") {}
            }
            return false;
        }
        if(ownedController!=null&&!AtWalkTarget) {
            try{MonitorWalk();return true;}
            catch(InvalidOperationException ex) when(ex.Message is "path_stalled" or "no_path" or "exit_unreachable") {
                StopWalk();festivalBooth=null;festivalShopDone=true;festivalLastProgress=activeSeconds;return false;
            }
        }
        StopWalk();var tile=festivalBooth.Value;Adjacent(tile);Face(tile);
        e.checkAction(new xTile.Dimensions.Location(tile.X,tile.Y),Game1.viewport,Game1.player);
        if(Game1.activeClickableMenu is ShopMenu)return true;
        festivalBooth=null;festivalShopDone=true;festivalLastProgress=activeSeconds;
        return Game1.activeClickableMenu!=null;
    }
    private void BuyStrawberries(ShopMenu shop) {
        if(shop.ShopId!=EggFestivalShop&&shop.ShopId!="festival_spring13_"+EggFestivalShop)
            throw new InvalidOperationException("festival_shop_changed");
        var p=Game1.player;
        if(shop.heldItem is Item held) {
            shop.heldItem=p.addItemToInventory(held);
            if(shop.heldItem!=null)throw new InvalidOperationException("festival_seed_capacity_changed");
        }
        if(shop.currency==0&&shop.forSale.FirstOrDefault(i=>i.QualifiedItemId==StrawberrySeeds) is Item seeds&&
            shop.itemPriceAndStock[seeds] is {Price:>0,TradeItem:null} offer) {
            int room=p.freeSpotsInInventory()*seeds.maximumStackSize()+p.Items.Where(i=>i?.canStackWith(seeds)==true).Sum(i=>i.maximumStackSize()-i.Stack);
            int count=Math.Min(Math.Min(offer.Stock,p.Money/offer.Price),Math.Min(room,seeds.maximumStackSize())/seeds.Stack);
            if(count>0&&seeds.CanBuyItem(p)) {
                int before=p.Money;
                if(BuyFestivalStock(shop,seeds,null,count,shop.xPositionOnScreen,shop.yPositionOnScreen)) {
                    shop.forSale.Remove(seeds);shop.itemPriceAndStock.Remove(seeds);
                }
                if(shop.heldItem is Item purchased) {
                    int units=purchased.Stack;
                    shop.heldItem=p.addItemToInventory(purchased);
                    if(shop.heldItem!=null)throw new InvalidOperationException("festival_seed_capacity_changed");
                    Current!.effects.Add(new{kind="native_festival_purchase",item=StrawberrySeeds,units,cost=before-p.Money});
                    EggFestivalStrawberriesBought?.Invoke(units);
                    return;
                }
            }
        }
        if(!shop.readyToClose())return;
        shop.exitThisMenu();festivalBooth=null;festivalShopDone=true;festivalLastProgress=activeSeconds;
    }
    private bool TryFestivalApproach(NPC npc,string purpose) {
        try {
            var stand=Approach(npc.TilePoint,true);
            if(festivalFocus!=npc||festivalPurpose!=purpose)festivalNpcMoves=0;
            festivalFocus=npc;festivalPurpose=purpose;festivalInteractionPending=false;Current!.phase="festival_"+purpose;
            if(stand!=Game1.player.TilePoint)Walk(stand);
            festivalLastProgress=activeSeconds;return true;
        }catch(InvalidOperationException ex) when(ex.Message is "no_path" or "exit_unreachable") {
            Current!.effects.Add(new{kind="festival_npc_unreachable",npc=npc.Name,purpose});festivalFocus=null;return false;
        }
    }
    private void TickFestivalApproach() {
        var npc=festivalFocus!;
        if(ownedController!=null&&!AtWalkTarget){
            try{MonitorWalk();}catch(InvalidOperationException ex) when(ex.Message is "path_stalled" or "no_path" or "exit_unreachable") {
                StopWalk();
                if(festivalPurpose is "talk" or "dance") {
                    festivalFocus=null;festivalLastProgress=activeSeconds;
                    Current!.effects.Add(new{kind="festival_npc_unreachable",npc=npc.Name,purpose=festivalPurpose,error=ex.Message});
                }else if(++festivalNpcMoves>2||!TryFestivalApproach(npc,festivalPurpose))
                    throw new InvalidOperationException("festival_host_unreachable");
            }
            return;
        }
        StopWalk();
        if(Math.Abs(Game1.player.TilePoint.X-npc.TilePoint.X)+Math.Abs(Game1.player.TilePoint.Y-npc.TilePoint.Y)>1) {
            if(festivalPurpose=="talk") {
                Current!.effects.Add(new{kind="festival_social_npc_moved",npc=npc.Name});festivalFocus=null;festivalLastProgress=activeSeconds;return;
            }
            if(++festivalNpcMoves<=2&&TryFestivalApproach(npc,festivalPurpose))return;
            throw new InvalidOperationException("festival_npc_moved_reobserve");
        }
        if(DateTime.UtcNow<nextInteraction)return;
        nextInteraction=DateTime.UtcNow.AddMilliseconds(500);Face(npc.TilePoint);
        int command=festivalEvent!.currentCommand;
        festivalEvent.checkAction(new xTile.Dimensions.Location(npc.TilePoint.X,npc.TilePoint.Y),Game1.viewport,Game1.player);
        if(festivalPurpose=="dance")festivalDanceInteractions++;
        bool opened=Game1.activeClickableMenu!=null||festivalEvent.currentCommand!=command;
        Current!.effects.Add(new{kind="festival_npc_interaction",npc=npc.Name,purpose=festivalPurpose,opened});
        festivalLastProgress=activeSeconds;
        if(!opened&&festivalPurpose=="host")throw new InvalidOperationException("festival_host_did_not_offer_start");
        festivalInteractionPending=opened;
        if(!opened)festivalFocus=null;
    }
    private void TickFestivalDialogue(DialogueBox dialogue) {
        if(DateTime.UtcNow<nextInteraction||dialogue.transitioning||dialogue.safetyTimer>0)return;
        nextInteraction=DateTime.UtcNow.AddMilliseconds(500);
        dialogue.finishTyping();
        if(!dialogue.isQuestion) {
            Current!.effects.Add(new{kind="festival_dialogue",text=dialogue.getCurrentString()});
            dialogue.receiveLeftClick(dialogue.xPositionOnScreen+16,dialogue.yPositionOnScreen+16);
            festivalLastProgress=activeSeconds;return;
        }
        if(AnswerFestivalActivityQuestion(dialogue))return;
        // Only the known actor's start/invite question is authorized here.
        // Do not guess an index, answer unrelated purchases, or bypass callbacks.
        // Native Flower Dance greetings can turn into the invitation question
        // even during ordinary social chat (StringsFromCSFiles Event.cs.1738).
        // Decline that optional branch without changing the chosen dance partner.
        bool optionalDance=festivalEvent?.id=="festival_spring24"&&festivalPurpose=="talk"&&
            dialogue.responses.Length==2&&dialogue.responses.Select(r=>r.responseKey).ToHashSet(StringComparer.Ordinal).SetEquals(new[]{"danceAsk","null"});
        string key=optionalDance?"null":festivalPurpose=="dance"?"danceAsk":"yes";
        if(festivalMainRequested||festivalFocus==null||dialogue.characterDialogue?.speaker!=festivalFocus||festivalPurpose is not ("host" or "dance")&&!optionalDance)
            throw new InvalidOperationException("festival_question_requires_player");
        int index=Array.FindIndex(dialogue.responses,r=>r.responseKey.Equals(key,StringComparison.OrdinalIgnoreCase));
        if(index<0) {
            Current!.effects.Add(new{kind="festival_unrecognized_question",keys=dialogue.responses.Select(r=>r.responseKey).ToArray()});
            throw new InvalidOperationException("festival_expected_response_missing");
        }
        // finishTyping reveals text now; DialogueBox.update creates response
        // components on the following native frame. That is a wait, not refusal.
        if(dialogue.responseCC==null||index>=dialogue.responseCC.Count)return;
        NativeMenuInput.ClickMenu(dialogue,dialogue.responseCC[index].bounds);
        Current!.effects.Add(new{kind="festival_answer",npc=festivalFocus.Name,key});
        if(festivalPurpose=="host"){
            festivalMainRequested=true;Current.phase="festival_program";
            if(festivalEvent!.id=="festival_fall16")festivalActivityStage="judging";
        }
        else if(festivalPurpose=="dance")festivalDanceAnswered=true;
        festivalLastProgress=activeSeconds;
    }
    private void TickEggHunt(Event e) {
        Current!.phase="festival_egg_hunt";
        if(festivalEgg is {} wanted) {
            if(!e.festivalProps.Any(p=>p.isColliding(EggBox(wanted)))){StopWalk();festivalEgg=null;return;}
            if(ownedController!=null&&!AtWalkTarget){
                try{MonitorWalk();}catch(InvalidOperationException ex) when(ex.Message=="path_stalled") {
                    StopWalk();festivalMissedEggs.Add(wanted);festivalEgg=null;
                    Current.effects.Add(new{kind="festival_egg_unreachable",tile=new[]{wanted.X,wanted.Y}});
                }
                return;
            }
            StopWalk();Face(wanted);
            festivalScoreBefore=Game1.player.festivalScore;
            e.checkAction(new xTile.Dimensions.Location(wanted.X,wanted.Y),Game1.viewport,Game1.player);
            int gained=Game1.player.festivalScore-festivalScoreBefore;
            bool removed=!e.festivalProps.Any(p=>p.isColliding(EggBox(wanted)));
            if(gained>0&&removed)Current.completed+=gained;
            else festivalMissedEggs.Add(wanted);
            Current.effects.Add(new{kind="native_egg_pickup",tile=new[]{wanted.X,wanted.Y},gained,removed,score=Game1.player.festivalScore});
            festivalEgg=null;return;
        }
        if(festivalEggs==null) {
            festivalEggs=new();var paths=Game1.currentLocation.Map.GetLayer("Paths")??throw new InvalidOperationException("festival_egg_paths_missing");
            for(int x=0;x<paths.LayerWidth;x++)for(int y=0;y<paths.LayerHeight;y++) {
                var tile=paths.Tiles[x,y];
                if(tile!=null&&tile.TileSheet.Id.StartsWith("fest",StringComparison.OrdinalIgnoreCase))festivalEggs.Add(new(x,y));
            }
        }
        foreach(var egg in festivalEggs.Where(p=>!festivalMissedEggs.Contains(p)&&e.festivalProps.Any(prop=>prop.isColliding(EggBox(p))))
            .OrderBy(p=>Math.Abs(p.X-Game1.player.TilePoint.X)+Math.Abs(p.Y-Game1.player.TilePoint.Y))) {
            try {
                var stand=Approach(egg,true);festivalEgg=egg;
                if(stand!=Game1.player.TilePoint)Walk(stand);
                return;
            }catch(InvalidOperationException ex) when(ex.Message is "no_path" or "exit_unreachable") {festivalMissedEggs.Add(egg);}
        }
        StopWalk(); // no remaining reachable eggs; wait for the native whistle.
    }
    private static Rectangle EggBox(Point p)=>new(p.X*64,p.Y*64,64,64);
}
