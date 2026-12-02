using Microsoft.Xna.Framework;
using StardewValley;
using System.Text.Json;
namespace Together;

public sealed partial class PlayerExecutor {
    private double strollUntil;
    private int strollLegs;
    private void StartStroll(JsonElement args) {
        if(Game1.timeOfDay>=2200)throw new InvalidOperationException("late_night_return_home_before_strolling");
        strollUntil=Math.Clamp(AgentToolRegistry.Number(args,"seconds",30),1,60);strollLegs=0;
        NextStrollLeg();
    }
    private void NextStrollLeg() {
        var l=Game1.currentLocation;
        var exits=l.warps.Select(w=>(w.X,w.Y)).ToArray();
        var route=LeisureRouting.Find((Game1.player.TilePoint.X,Game1.player.TilePoint.Y),(x,y)=>
            Passable(l,new(x,y)),exits,Random.Shared,(x,y)=>x>=2&&y>=2&&x<l.Map.Layers[0].LayerWidth-2&&y<l.Map.Layers[0].LayerHeight-2);
        if(route==null)throw new InvalidOperationException("no_safe_interior_stroll_route");
        var end=route[^1];target=new(end.X,end.Y);destination=origin;
        // Walk consumes this route directly; no second search or obstacle clearing.
        approachStart=Game1.player.TilePoint;approachEnd=target;approachLocation=l;
        approachPath=new Stack<Point>(route.AsEnumerable().Reverse().Select(p=>new Point(p.X,p.Y)));
        Current!.phase="strolling";Walk(target);
    }
    private void TickStroll() {
        if(Game1.currentLocation.NameOrUniqueName!=origin||Game1.Date.TotalDays!=startDay){Finish("failed","stroll_location_or_day_changed");return;}
        if(Game1.activeClickableMenu!=null){Finish("failed","menu_interrupted_stroll");return;}
        if(Game1.locationRequest!=null||Game1.fadeToBlack){Finish("failed","transition_interrupted_stroll");return;}
        if(activeSeconds>=strollUntil&&strollLegs>0||Game1.timeOfDay>=2200){Finish("succeeded");return;}
        if(!Game1.player.CanMove||Game1.player.UsingTool)return;
        if(AtWalkTarget){strollLegs++;if(activeSeconds>=strollUntil){Finish("succeeded");return;}NextStrollLeg();return;}
        // Dynamic obstruction gets a fresh safe route, never a general route through an exit.
        if(DateTime.UtcNow-lastProgress>TimeSpan.FromSeconds(3)) {
            if(++retries>2){Finish("failed","stroll_path_stalled");return;}
            NextStrollLeg();return;
        }
        if(lastTile!=Game1.player.TilePoint){lastTile=Game1.player.TilePoint;lastProgress=DateTime.UtcNow;}
    }
}
