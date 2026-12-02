using System.Text.Json;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Minigames;
namespace Together;
public sealed partial class PlayerExecutor {
    private Darts? ownedDarts;
    private int dartsSeconds,dartsWalnutsBefore;
    private DateTime dartsStart;
    private bool dartsEntered,dartsWon;
    private int dartsPoints,dartsThrows;
    private Point? dartsCounter;
    internal bool OwnsDarts=>Busy&&Current?.skill=="player.darts"&&Game1.currentMinigame==ownedDarts;
    private void StartDarts(JsonElement args) {
        dartsSeconds=AgentToolRegistry.Number(args,"seconds",180);if(dartsSeconds is <30 or >600)throw new InvalidOperationException("bounded_darts_time_required");
        destination="IslandSouthEastCave";dartsWalnutsBefore=Game1.player.team.GetDroppedLimitedNutCount("Darts");dartsStart=DateTime.UtcNow;dartsEntered=false;dartsWon=false;ownedDarts=null;dartsCounter=null;
        if(Game1.currentMinigame is Darts game){ownedDarts=game;dartsEntered=true;}
        else if(!IslandSouthEastCave.isPirateNight())throw new InvalidOperationException("native_pirate_night_required");Current!.phase="darts_travel";
    }
    private void TickDarts() {
        if(Game1.currentMinigame is Darts game) {
            if(ownedDarts!=null&&ownedDarts!=game)throw new InvalidOperationException("darts_instance_changed");ownedDarts=game;dartsEntered=true;Current!.phase="darts_playing";
            dartsPoints=game.points;dartsThrows=game.throwsCount;dartsWon=game.currentGameState==Darts.GameState.GameOver&&game.points==0;
            if((DateTime.UtcNow-dartsStart).TotalSeconds>dartsSeconds){game.receiveKeyPress(Keys.Escape);throw new InvalidOperationException("darts_time_budget_reached");}return;
        }
        if(Game1.currentMinigame!=null)throw new InvalidOperationException("different_minigame_interrupted_darts");
        if(dartsEntered) {
            if(Game1.activeClickableMenu is DialogueBox {isQuestion:false} d) {
                if(DateTime.UtcNow<nextInteraction)return;nextInteraction=DateTime.UtcNow.AddMilliseconds(250);d.finishTyping();if(d.transitioning||d.safetyTimer>0)return;NativeMenuInput.ClickMenu(d,new Rectangle(d.xPositionOnScreen+16,d.yPositionOnScreen+16,2,2));return;
            }
            if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("darts_reward_menu_requires_review");
            Current!.effects.Add(new{kind="native_darts_result",won=dartsWon,points=dartsPoints,throws=dartsThrows,walnut_rewards_before=dartsWalnutsBefore,walnut_rewards_after=Game1.player.team.GetDroppedLimitedNutCount("Darts")});Current.completed=dartsWon?1:0;Finish(dartsWon?"succeeded":"failed",dartsWon?null:"native_darts_ended_without_win");return;
        }
        if(Game1.IsFading()||Game1.locationRequest!=null)return;
        if(Game1.activeClickableMenu is DialogueBox {isQuestion:true} q) {
            if(Game1.currentLocation.NameOrUniqueName!=destination||Game1.currentLocation.lastQuestionKey!="DartsGame")throw new InvalidOperationException("native_darts_question_changed");q.finishTyping();if(q.transitioning||q.safetyTimer>0||q.responseCC==null)return;
            int yes=Array.FindIndex(q.responses,r=>r.responseKey=="Yes");if(yes<0)throw new InvalidOperationException("native_darts_yes_missing");NativeMenuInput.ChooseResponse(q,yes);return;
        }
        if(Game1.activeClickableMenu!=null||Game1.eventUp)throw new InvalidOperationException("darts_travel_interrupted");
        if(Game1.currentLocation.NameOrUniqueName!=destination){Travel();return;}
        var l=Game1.currentLocation;
        if(dartsCounter==null) {
            for(int y=0;y<l.Map.Layers[0].LayerHeight&&dartsCounter==null;y++)for(int x=0;x<l.Map.Layers[0].LayerWidth;x++)if(l.doesTileHaveProperty(x,y,"Action","Buildings")=="DartsGame")try{var p=new Point(x,y);Walk(Approach(p,true));dartsCounter=p;break;}catch(InvalidOperationException){}
            if(dartsCounter==null)throw new InvalidOperationException("native_darts_counter_unreachable");
        }
        if(!AtWalkTarget){MonitorWalk();return;}StopWalk();NativeMenuInput.InteractWorld(dartsCounter.Value);
    }
    internal (Point Aim,bool Held) DartsInput(Darts game,GameTime time) {
        // Aim at visible scoring regions, compensate native sway, release near minimum charge.
        int desired=game.points>=60?60:game.points>=50?50:game.points>20?game.points/3*3:game.points;
        Vector2 aim=game.dartBoardCenter;
        if(desired!=50) {
            bool triple=desired>20;int value=triple?desired/3:desired;
            int index=Array.IndexOf(new[]{20,1,18,4,13,6,10,15,2,17,3,19,7,16,8,11,14,9,12,5},Math.Clamp(value,1,20));
            double angle=(90+18*index)*Math.PI/180;float radius=triple?50:30;aim-=new Vector2((float)Math.Cos(angle),(float)Math.Sin(angle))*radius;
        }
        aim-=new Vector2((float)Math.Sin(time.TotalGameTime.TotalSeconds*.75)*32,(float)Math.Sin(time.TotalGameTime.TotalSeconds*1.5)*32);
        bool held=game.currentGameState==Darts.GameState.Aiming||game.currentGameState==Darts.GameState.Charging&&game.chargeTime>.018f;
        return(game.TransformDraw(aim).ToPoint(),held);
    }
}
