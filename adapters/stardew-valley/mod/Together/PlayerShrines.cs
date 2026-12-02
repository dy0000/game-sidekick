using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Menus;
namespace Together;
public sealed partial class PlayerExecutor {
    private string shrineMode="",shrineAction="",shrineQuestion="",shrineSpouse="";
    private Point? shrineTile;
    private DialogueBox? submittedShrineQuestion;
    private DateTime shrineSubmittedAt;
    private int shrineCost,shrineBudget,shrineReserve,shrineMoney,shrineOfferingBefore;
    private string shrineOffering="";
    private bool shrineCommitSent,shrineMonsterState;
    private static GameLocation? AppearanceShrineLocation() {
        foreach(var l in Game1.locations.Where(l=>l.Name.Contains("Wizard",StringComparison.Ordinal))) {
            if(l.Map==null)continue;
            for(int y=0;y<l.Map.Layers[0].LayerHeight;y++)for(int x=0;x<l.Map.Layers[0].LayerWidth;x++)if(l.GetTilePropertySplitBySpaces("Action","Buildings",x,y).FirstOrDefault()=="WizardShrine")return l;
        }
        return null;
    }
    internal static object ReadShrines()=>new{spouse=Game1.player.spouse,divorce_pending=Game1.player.divorceTonight.Value,divorced=Game1.player.isDivorced(),children=Game1.player.getChildren().Select(c=>c.Name).ToArray(),night_monsters=Game1.spawnMonstersAtNight,operations=new[]{new{mode="divorce",location="ManorHouse",cost=Game1.player.hasRoommate()?0:50000,offering=""},new{mode="cancel_divorce",location="ManorHouse",cost=0,offering=""},new{mode="memory_wipe",location="WitchHut",cost=30000,offering=""},new{mode="doves",location="WitchHut",cost=0,offering="(O)74"},new{mode="night_monsters",location="WitchHut",cost=0,offering="(O)203"},new{mode="appearance",location=AppearanceShrineLocation()?.NameOrUniqueName??"unavailable",cost=500,offering=""}}};
    private void StartShrine(JsonElement args) {
        shrineMode=AgentToolRegistry.Text(args,"mode");shrineSpouse=Game1.player.spouse??"";shrineOffering="";shrineCost=0;shrineTile=null;shrineCommitSent=false;submittedShrineQuestion=null;
        shrineBudget=AgentToolRegistry.Number(args,"budget",0);shrineReserve=AgentToolRegistry.Number(args,"keep_gold",0);
        if(shrineBudget<0||shrineReserve<0)throw new InvalidOperationException("invalid_shrine_budget");
        if(shrineMode is "divorce" or "cancel_divorce") {
            if(shrineSpouse.Length==0||AgentToolRegistry.Text(args,"spouse")!=shrineSpouse)throw new InvalidOperationException("observed_exact_spouse_required");
            destination="ManorHouse";shrineAction="DivorceBook";
            if(shrineMode=="divorce") {if(Game1.player.divorceTonight.Value)throw new InvalidOperationException("divorce_already_pending_do_not_replay");shrineCost=Game1.player.hasRoommate()?0:50000;shrineQuestion="divorce";}
            else {if(!Game1.player.divorceTonight.Value)throw new InvalidOperationException("no_pending_divorce");shrineQuestion="divorceCancel";}
        }else if(shrineMode=="memory_wipe") {if(!Game1.player.isDivorced())throw new InvalidOperationException("no_divorced_relationships");destination="WitchHut";shrineAction="EvilShrineCenter";shrineQuestion="evilShrineCenter";shrineCost=30000;}
        else if(shrineMode=="doves") {if(Game1.player.getChildrenCount()==0)throw new InvalidOperationException("no_children");destination="WitchHut";shrineAction="EvilShrineLeft";shrineQuestion="evilShrineLeft";shrineOffering="(O)74";}
        else if(shrineMode=="night_monsters") {
            if(!args.TryGetProperty("enabled",out var enabled)||enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new InvalidOperationException("explicit_night_monster_state_required");shrineMonsterState=enabled.GetBoolean();
            if(Game1.spawnMonstersAtNight==shrineMonsterState){Finish("succeeded");return;}
            destination="WitchHut";shrineAction="EvilShrineRight";shrineQuestion=shrineMonsterState?"evilShrineRightActivate":"evilShrineRightDeActivate";shrineOffering="(O)203";
        }else if(shrineMode=="appearance"){destination=AppearanceShrineLocation()?.NameOrUniqueName??throw new InvalidOperationException("native_appearance_shrine_not_found");shrineAction="WizardShrine";shrineQuestion="WizardShrine";shrineCost=500;}
        else throw new InvalidOperationException("unknown_shrine_mode");
        string confirmation=shrineMode is "divorce" or "cancel_divorce"?shrineMode+":"+shrineSpouse:shrineMode;
        if(AgentToolRegistry.Text(args,"confirm")!=confirmation)throw new InvalidOperationException("explicit_shrine_intent_required:"+confirmation);
        CheckShrinePayment();Current!.phase="shrine_travel";
    }
    private void CheckShrinePayment() {
        if(Game1.player.spouse!=shrineSpouse&&shrineMode is "divorce" or "cancel_divorce")throw new InvalidOperationException("shrine_spouse_changed");
        if(shrineCost>shrineBudget||Game1.player.Money-shrineCost<shrineReserve)throw new InvalidOperationException("shrine_budget_or_reserve_insufficient");
        if(shrineOffering.Length>0) {
            var item=Game1.player.Items.FirstOrDefault(i=>i?.QualifiedItemId==shrineOffering)??throw new InvalidOperationException("native_shrine_offering_required");
            ValidateConsumption?.Invoke(new Dictionary<Item,int>{{item,1}},"","shrine");
        }
    }
    private void TickShrine() {
        if(Game1.IsFading()||Game1.locationRequest!=null)return;
        if(shrineCommitSent) {
            if(Current!.phase!="shrine_result") {
                bool verified=shrineMode switch{"divorce"=>Game1.player.divorceTonight.Value,"cancel_divorce"=>!Game1.player.divorceTonight.Value,"memory_wipe"=>!Game1.player.isDivorced(),"doves"=>Game1.player.getChildrenCount()==0,"night_monsters"=>Game1.spawnMonstersAtNight==shrineMonsterState,"appearance"=>Game1.activeClickableMenu is CharacterCustomization {source:CharacterCustomization.Source.Wizard},_=>false};
                int spent=shrineMoney-Game1.player.Money;
                int expected=shrineMode=="cancel_divorce"?(Game1.player.hasRoommate()?0:-50000):shrineCost;
                int offeringSpent=shrineOffering.Length==0?0:shrineOfferingBefore-Game1.player.Items.Where(i=>i?.QualifiedItemId==shrineOffering).Sum(i=>i.Stack);
                if(!verified||spent!=expected||offeringSpent!=(shrineOffering.Length==0?0:1))throw new InvalidOperationException("native_shrine_commit_not_verified_do_not_replay");
                Current.effects.Add(new{kind="native_shrine_service",mode=shrineMode,cost=Math.Max(0,spent),refund=Math.Max(0,-spent),offering=shrineOffering,offering_consumed=offeringSpent,pending_overnight=shrineMode=="divorce",state=ReadShrines()});Current.completed=1;Current.phase="shrine_result";
                if(shrineMode=="appearance"){Finish("succeeded");return;}
            }
            if(Game1.activeClickableMenu is DialogueBox {isQuestion:false} d) {d.finishTyping();if(d.transitioning||d.safetyTimer>0)return;NativeMenuInput.ClickMenu(d,new Rectangle(d.xPositionOnScreen+16,d.yPositionOnScreen+16,2,2));return;}
            if(Game1.activeClickableMenu==submittedShrineQuestion&&(DateTime.UtcNow-shrineSubmittedAt).TotalSeconds<4)return;
            if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("shrine_result_requires_review");if(!Game1.player.CanMove)return;Finish("succeeded");return;
        }
        if(Game1.activeClickableMenu is DialogueBox {isQuestion:true} question) {
            if(Game1.currentLocation.NameOrUniqueName!=destination||Game1.currentLocation.lastQuestionKey!=shrineQuestion)throw new InvalidOperationException("shrine_question_changed");question.finishTyping();if(question.transitioning||question.safetyTimer>0)return;
            int yes=Array.FindIndex(question.responses,r=>r.responseKey=="Yes");if(yes<0)throw new InvalidOperationException("native_shrine_yes_missing");if(question.responseCC==null)return;
            CheckShrinePayment();shrineMoney=Game1.player.Money;shrineOfferingBefore=Game1.player.Items.Where(i=>i?.QualifiedItemId==shrineOffering).Sum(i=>i.Stack);shrineCommitSent=true;submittedShrineQuestion=question;shrineSubmittedAt=DateTime.UtcNow;
            NativeMenuInput.ChooseResponse(question,yes);return;
        }
        if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("shrine_menu_requires_review");if(!Game1.player.CanMove)return;
        if(Game1.currentLocation.NameOrUniqueName!=destination){Travel();return;}
        var l=Game1.currentLocation;
        if(shrineTile==null) {
            for(int y=0;y<l.Map.Layers[0].LayerHeight&&shrineTile==null;y++)for(int x=0;x<l.Map.Layers[0].LayerWidth;x++)if(l.GetTilePropertySplitBySpaces("Action","Buildings",x,y).FirstOrDefault()==shrineAction)try{var tile=new Point(x,y);Walk(Approach(tile,true));shrineTile=tile;break;}catch(InvalidOperationException){}
            if(shrineTile==null)throw new InvalidOperationException("native_shrine_unreachable");
        }
        if(!AtWalkTarget){MonitorWalk();return;}StopWalk();Adjacent(shrineTile.Value);Face(shrineTile.Value);NativeMenuInput.InteractWorld(shrineTile.Value);
        if(Game1.activeClickableMenu is not DialogueBox {isQuestion:true})throw new InvalidOperationException("native_shrine_not_available");Current!.phase="shrine_question";
    }
}
