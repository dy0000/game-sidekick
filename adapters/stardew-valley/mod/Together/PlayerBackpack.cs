using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Menus;

namespace Together;
public sealed partial class PlayerExecutor {
    private int backpackTargetSlots,backpackBudget,backpackKeep,backpackBeforeSlots,backpackBeforeMoney;
    private Point? backpackTile;
    private DialogueBox? backpackQuestion;
    private bool backpackSubmitted,backpackVerified;
    internal static bool IsBackpackQuestion()=>Game1.currentLocation.NameOrUniqueName=="SeedShop"&&
        !Game1.eventUp&&Game1.currentLocation.lastQuestionKey=="Backpack"&&Game1.activeClickableMenu is DialogueBox {isQuestion:true,characterDialogue:null};
    internal static object ReadBackpack()=>new{slots=Game1.player.MaxItems,next_slots=Game1.player.MaxItems switch{12=>24,24=>36,_=>0},
        price=Game1.player.MaxItems switch{12=>2000,24=>10000,_=>0},executor="player.upgrade_backpack",question_key=Game1.currentLocation.lastQuestionKey,
        note="背包在SeedShop独立BuyBackpack交互点购买，不在皮埃尔商品列表。明确target_slots、budget、keep_gold；一次只升一档。"};
    private void StartBackpack(JsonElement args) {
        backpackTargetSlots=AgentToolRegistry.Number(args,"target_slots",0);backpackBudget=AgentToolRegistry.Number(args,"budget",-1);backpackKeep=AgentToolRegistry.Number(args,"keep_gold",-1);
        if(backpackTargetSlots is not (24 or 36)||backpackBudget<0||backpackKeep<0)throw new InvalidOperationException("parameter_backpack_target_slots_budget_keep_gold_required");
        backpackTile=null;backpackQuestion=null;backpackSubmitted=backpackVerified=false;destination="SeedShop";
        Current!.phase=IsBackpackQuestion()?"backpack_confirm":"backpack_travel";
    }
    private int CheckBackpackCost() {
        int slots=Game1.player.MaxItems;
        if(slots+12!=backpackTargetSlots||slots is not (12 or 24))throw new InvalidOperationException("backpack_target_must_be_next_native_tier");
        int price=slots==12?2000:10000;
        if(backpackBudget<price||Game1.player.Money-price<backpackKeep)throw new InvalidOperationException("backpack_budget_or_keep_gold_insufficient");
        return price;
    }
    private void TickBackpack() {
        var p=Game1.player;
        if(Game1.currentLocation.NameOrUniqueName!="SeedShop"&&Current!.phase=="backpack_confirm")throw new InvalidOperationException("backpack_location_changed");
        if(backpackSubmitted) {
            if(!backpackVerified) {
                int cost=backpackBeforeMoney-p.Money;
                if(p.MaxItems!=backpackTargetSlots||p.MaxItems-backpackBeforeSlots!=12||cost!=(backpackBeforeSlots==12?2000:10000))
                    throw new InvalidOperationException("native_backpack_purchase_not_verified_do_not_retry");
                Current!.effects.Add(new{kind="native_backpack_upgrade",cost,slots_before=backpackBeforeSlots,slots_after=p.MaxItems});
                Current.completed=1;backpackVerified=true;
            }
            // The native purchase commits before its original question finishes
            // transitioning out. Keep waiting for that exact menu; never click
            // Purchase again or classify an already verified payment as failure.
            if(ReferenceEquals(Game1.activeClickableMenu,backpackQuestion))return;
            if(Game1.activeClickableMenu is DialogueBox {isQuestion:false} notice) {
                if(DateTime.UtcNow<nextInteraction)return;nextInteraction=DateTime.UtcNow.AddMilliseconds(400);
                notice.finishTyping();NativeMenuInput.ClickMenu(notice,new Rectangle(notice.xPositionOnScreen+16,notice.yPositionOnScreen+16,32,32));return;
            }
            if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("backpack_result_menu_requires_review");
            if(!p.CanMove||Game1.fadeToBlack)return;
            Finish("succeeded");return;
        }
        if(p.MaxItems>=backpackTargetSlots){Current!.effects.Add(new{kind="backpack_already_upgraded",slots=p.MaxItems});Finish("succeeded");return;}
        CheckBackpackCost();
        if(Current!.phase=="backpack_confirm") {
            if(!IsBackpackQuestion())throw new InvalidOperationException("backpack_native_offer_unavailable");
            var question=(DialogueBox)Game1.activeClickableMenu;
            question.finishTyping();
            int index=Array.FindIndex(question.responses,r=>r.responseKey=="Purchase");
            if(index<0)throw new InvalidOperationException("backpack_native_purchase_choice_missing");
            if(question.transitioning||question.safetyTimer>0||question.responseCC==null||index>=question.responseCC.Count)return;
            backpackBeforeSlots=p.MaxItems;backpackBeforeMoney=p.Money;
            backpackQuestion=question;
            NativeMenuInput.ChooseResponse(question,index);backpackSubmitted=true;return;
        }
        if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("backpack_travel_menu_requires_review");
        if(Game1.locationRequest!=null||Game1.fadeToBlack||!p.CanMove)return;
        if(Game1.currentLocation.NameOrUniqueName!=destination){Travel();return;}
        var l=Game1.currentLocation;
        if(backpackTile==null) {
            var layer=l.Map.Layers[0];var sites=new List<Point>();
            for(int y=0;y<layer.LayerHeight;y++)for(int x=0;x<layer.LayerWidth;x++)
                if(l.GetTilePropertySplitBySpaces("Action","Buildings",x,y).FirstOrDefault()=="BuyBackpack")sites.Add(new(x,y));
            foreach(var at in sites.OrderBy(t=>Vector2.DistanceSquared(t.ToVector2(),p.Tile)))try{Walk(Approach(at,true));backpackTile=at;break;}catch(InvalidOperationException){}
            if(backpackTile==null)throw new InvalidOperationException("backpack_native_counter_unreachable");
        }
        if(!AtWalkTarget){MonitorWalk();return;}StopWalk();Face(backpackTile.Value);Adjacent(backpackTile.Value);
        NativeMenuInput.InteractWorld(backpackTile.Value);Current.phase="backpack_confirm";
    }
}
