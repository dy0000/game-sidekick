using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Tools;

namespace Together;
public sealed partial class ModEntry {
    private object FestivalProbe(string mode,string id,int year=1) {
        // RunLabScenario enforces EnableLab, single player and the AgentLab name.
        switch(mode) {
            case "setup":
                PauseAutoplay("lab_festival_setup");Settings.Autonomy=false;Data.Maintenance.Enabled=false;
                if(Game1.CurrentEvent!=null)throw new InvalidOperationException("festival_fixture_requires_no_event");
                Game1.exitActiveMenu();Game1.options.pauseWhenOutOfFocus=false;
                Game1.year=year;
                (Game1.currentSeason,Game1.dayOfMonth,Game1.timeOfDay)=id switch {
                    "spring13"=>("spring",13,1000),"spring24"=>("spring",24,1000),"summer28"=>("summer",28,2200),
                    "summer11"=>("summer",11,1000),"fall16"=>("fall",16,1000),"fall27"=>("fall",27,2200),
                    "winter8"=>("winter",8,1000),"winter25"=>("winter",25,1000),
                    _=>throw new InvalidOperationException("festival_fixture_unknown_id")
                };
                if(id=="spring24")Game1.player.friendshipData["Leah"]=new Friendship(1250);
                if(id is "summer11" or "winter25" or "fall16") {
                    Game1.player.MaxItems=36;while(Game1.player.Items.Count<36)Game1.player.Items.Add(null);
                    for(int i=5;i<36;i++)Game1.player.Items[i]=null;
                    if(id=="summer11")Game1.player.Items[5]=ItemRegistry.Create("(O)426",3,2);
                    if(id=="winter25")Game1.player.Items[5]=ItemRegistry.Create("(O)221",3);
                    if(id=="fall16") {
                        string[] items={"24","597","613","698","184","348","18","72","221"};
                        for(int i=0;i<items.Length;i++)Game1.player.Items[5+i]=ItemRegistry.Create("(O)"+items[i],3,i%3==0?2:0);
                    }
                }
                Game1.warpFarmer(id is "spring24" or "winter8"?"Forest":id is "summer28" or "summer11"?"Beach":"Town",id=="spring13"?12:20,id=="spring13"?54:20,false);
                break;
            case "enter":
                if(Game1.CurrentEvent==null) {
                    if(!Event.tryToLoadFestival(id,out var e))throw new InvalidOperationException("festival_fixture_native_load_failed");
                    Game1.currentLocation.startEvent(e);
                }
                break;
            case "run":playerExecutor.Start("player.festival",System.Text.Json.JsonSerializer.SerializeToElement(new{}));break;
            case "skip_social":playerExecutor.SkipFestivalSocialLab();break;
            case "read":break;
            default:throw new InvalidOperationException("festival_probe_mode_unknown");
        }
        return new{action=playerExecutor.Current,event_id=Game1.CurrentEvent?.id,control=Game1.CurrentEvent?.playerControlSequence,
            sequence=Game1.CurrentEvent?.playerControlSequenceID,timer=Game1.CurrentEvent?.festivalTimer,score=Game1.player.festivalScore,
            can_move=Game1.player.CanMove,location=Game1.currentLocation.NameOrUniqueName,tile=new[]{Game1.player.TilePoint.X,Game1.player.TilePoint.Y},
            position=new[]{Game1.player.Position.X,Game1.player.Position.Y},bounds=Game1.player.GetBoundingBox().ToString(),
            menu=Game1.activeClickableMenu?.GetType().Name,controller=Game1.player.controller?.GetType().Name,
            moving=Game1.player.isMoving(),using_tool=Game1.player.UsingTool,dance_partner=Game1.player.dancePartner.Value?.Name,calls=Data.Calls,
            bag=Game1.player.Items.Where(i=>i!=null).Select(i=>new{id=i.QualifiedItemId,quality=i.Quality,count=i.Stack}),
            soup_count=Game1.player.team.luauIngredients.Count,display_count=Game1.player.team.grangeDisplay.Count(i=>i!=null),
            gift_recipient=Game1.CurrentEvent?.secretSantaRecipient?.Name,
            grange_judged=Game1.CurrentEvent?.grangeJudged,grange_score=Game1.CurrentEvent?.grangeScore,
            host=Game1.CurrentEvent?.actors.Where(n=>n.Name=="Lewis").Select(n=>new{x=n.TilePoint.X,y=n.TilePoint.Y,moving=n.isMoving()}),
            rod=Game1.player.CurrentTool is FishingRod rod?new{rod.isFishing,rod.isNibbling,rod.isTimingCast,rod.fishCaught,rod.hit,rod.isReeling}:null};
    }
}
public sealed partial class PlayerExecutor {
    internal void SkipFestivalSocialLab() {
        if(!StardewModdingAPI.Context.IsWorldReady||Game1.player.Name!="AgentLab")throw new InvalidOperationException("isolated_lab_required");
        if(festivalEvent!=null)festivalTalked.UnionWith(festivalEvent.actors.Select(n=>n.Name));
    }
}
