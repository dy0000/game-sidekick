using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Pathfinding;

namespace Together;

// Native NPC pathing spends a whole update stopping at every intermediate tile.
// Consume that zero-movement waypoint in the same frame, then let the native
// controller perform one movement update. Clear corners use native two-axis input.
internal sealed class PlayerRouteController : PathFindController {
    private static bool inputPatched;
    public PlayerRouteController(Stack<Point>? path,GameLocation location,Farmer player,Point end):base(path,location,player,end){finalFacingDirection=-1;
        if(!inputPatched) {
            var input=typeof(Game1).GetNestedTypes(BindingFlags.NonPublic).SelectMany(AccessTools.GetDeclaredMethods)
                .Single(method=>method.Name=="<UpdateControlInput>b__0");
            new Harmony("StardewAgent.Together.route-input").Patch(input,transpiler:new HarmonyMethod(typeof(PlayerRouteController),nameof(KeepRouteAnimation)));
            inputPatched=true;
        }
        // BFS includes its origin. Re-centering there can push into a nearby NPC
        // even when the first real edge leads safely away from that NPC.
        if(pathToEndPoint?.Count>1&&pathToEndPoint.Peek()==player.TilePoint)pathToEndPoint.Pop();
    }
    private static IEnumerable<CodeInstruction> KeepRouteAnimation(IEnumerable<CodeInstruction> instructions) {
        var code=instructions.ToList();
        var setMoving=AccessTools.Method(typeof(Farmer),nameof(Farmer.setMoving));
        var halt=AccessTools.Method(typeof(Character),nameof(Character.Halt));
        var menu=AccessTools.PropertyGetter(typeof(Game1),nameof(Game1.activeClickableMenu));
        int releaseStops=0,idleStops=0;
        // Input runs before Farmer.Update. Its two idle-stop paths reset the sprite
        // every tick without a held key, even though the route supplies movement next.
        for(int i=3;i<code.Count;i++) {
            if(code[i].Calls(setMoving)&&code[i-1].LoadsConstant(64L)) {
                code[i].opcode=OpCodes.Call;code[i].operand=AccessTools.Method(typeof(PlayerRouteController),nameof(StopOnKeyRelease));releaseStops++;
            } else if(code[i].Calls(halt)&&code[i-3].Calls(menu)) {
                code[i].opcode=OpCodes.Call;code[i].operand=AccessTools.Method(typeof(PlayerRouteController),nameof(StopOnIdleInput));idleStops++;
            }
        }
        if(releaseStops==0||idleStops!=1)throw new InvalidOperationException("Could not locate Stardew's movement input stops.");
        return code;
    }
    private static void StopOnKeyRelease(Farmer p,byte command) {
        if(p.controller is not PlayerRouteController||Game1.activeClickableMenu!=null)p.setMoving(command);
    }
    private static void StopOnIdleInput(Farmer p) {
        if(p.controller is not PlayerRouteController||Game1.activeClickableMenu!=null)p.Halt();
    }
    internal Action<object>? RecoveryObserved;
    public override bool update(GameTime time) {
        var p=Game1.player;
        // Native update (not only its constructor) teleports to endPoint when
        // the map has no farmers. A controller retained through a warp must end.
        if(location!=Game1.currentLocation||p.currentLocation!=location){if(p.controller==this)p.Halt();RecoveryObserved?.Invoke(new{kind="stale_route_location_released",route_location=location.NameOrUniqueName,current=Game1.currentLocation.NameOrUniqueName});return true;}
        if(!isPlayerPresent())return false;
        bool finished=base.update(time);
        // A collision can leave directions set without advancing. The native
        // movement animation runs after this update, so clear them on a real stop.
        if((finished||pausedTimer>0)&&p.movementDirections.Count>0)p.Halt();
        return finished;
    }
    private Queue<Point>? localRoute;
    private DateTime nextLocalSearch;
    private Point? localSearchTarget;
    private Point? diagonalOrigin;
    private static bool Arrived(Rectangle box,Point tile) {
        var cell=new Rectangle(tile.X*64+2,tile.Y*64,60,64);
        return (cell.Contains(box)||box.Width>cell.Width&&cell.Contains(box.Center))&&cell.Bottom-box.Bottom>=2;
    }
    private static bool Clear(Rectangle box) {
        var p=Game1.player;var l=Game1.currentLocation;
        if(l.characters.Any(n=>!n.IsInvisible&&!n.farmerPassesThrough&&box.Intersects(n.GetBoundingBox())))return false;
        return PlayerExecutor.NativeBodyPassable(l,box);
    }
    private static void SetDirections(Farmer p,int first,int second=-1) {
        var directions=p.movementDirections;
        if(directions.Count==(second<0?1:2)&&directions.Contains(first)&&(second<0||directions.Contains(second)))return;
        directions.Clear();
        Set(first);
        if(second>=0)Set(second);
        void Set(int direction) {
            switch(direction){case 0:p.SetMovingUp(true);break;case 1:p.SetMovingRight(true);break;case 2:p.SetMovingDown(true);break;case 3:p.SetMovingLeft(true);break;}
        }
    }
    private static bool InRouteMap(Farmer p,GameLocation map)=>
        Game1.currentLocation==map&&p.currentLocation==map&&!Game1.fadeToBlack&&Game1.locationRequest==null;
    private static bool CanAdvance(Farmer p,GameLocation map)=>p.CanMove&&!p.UsingTool&&InRouteMap(p,map);
    private bool TryDiagonalStep(GameTime time,Farmer p,GameLocation map,Rectangle box) {
        // TilePoint can cross an edge while the body is still entering the destination.
        var from=diagonalOrigin??p.TilePoint;
        diagonalOrigin=null;
        if(pathToEndPoint.Count<2||!CanAdvance(p,map))return false;
        using var waypoints=pathToEndPoint.GetEnumerator();
        waypoints.MoveNext();var first=waypoints.Current;
        waypoints.MoveNext();var to=waypoints.Current;
        if(Math.Abs(to.X-from.X)!=1||Math.Abs(to.Y-from.Y)!=1)return false;
        var across=new Point(to.X,from.Y);var along=new Point(from.X,to.Y);
        if(first!=across&&first!=along)return false;
        if(map.characters.Any(n=>!n.IsInvisible&&!n.farmerPassesThrough&&
            Vector2.DistanceSquared(n.GetBoundingBox().Center.ToVector2(),box.Center.ToVector2())<=96*96))return false;
        if(!PlayerExecutor.Passable(map,across)||!PlayerExecutor.Passable(map,along)||!PlayerExecutor.Passable(map,to))return false;

        int dx=to.X*64+32-box.Center.X,dy=to.Y*64+40-box.Center.Y;
        // Release a centered axis so an offset starting position can finish without overshooting it.
        int horizontal=Math.Abs(dx)<=6?-1:dx>0?1:3,vertical=Math.Abs(dy)<=6?-1:dy>0?2:0;
        if(horizontal<0&&vertical<0)return false;
        SetDirections(p,horizontal<0?vertical:horizontal,horizontal<0?-1:vertical);
        int step=(int)Math.Ceiling(p.getMovementSpeed());
        // Farmer.MovePosition takes the vertical step first, then the horizontal step.
        var verticalBox=box;verticalBox.Offset(0,vertical<0?0:vertical==2?step:-step);
        var next=verticalBox;next.Offset(horizontal<0?0:horizontal==1?step:-step,0);
        var swept=Rectangle.Union(box,next);
        if(map.warps.Any(w=>{
            var tile=new Point(w.X,w.Y);
            return tile==across||tile==along||tile==to||
                w.X*64<=swept.Right&&(w.X+1)*64>swept.Left&&w.Y*64<=swept.Bottom&&(w.Y+1)*64>swept.Top;
        })||(horizontal>=0&&vertical>=0&&!Clear(verticalBox))||!Clear(next))return false;

        var before=p.Position;
        p.MovePosition(time,Game1.viewport,map);
        if(!InRouteMap(p,map))return true;
        if(p.Position==before)return false;
        if(!Arrived(p.GetBoundingBox(),to)){diagonalOrigin=from;return true;}
        pathToEndPoint.Pop();
        if(pathToEndPoint.Count==1)base.moveCharacter(time); // Finish with the native halt and callback.
        else {pathToEndPoint.Pop();timerSinceLastCheckPoint=0;}
        return true;
    }
    internal static Point? EscapeTile() {
        var origin=Game1.player.GetBoundingBox();var start=Game1.player.TilePoint;Point? reached=null;
        Rectangle At(FarmCell v)=>new(origin.X+v.X,origin.Y+v.Y,origin.Width,origin.Height);
        var route=LocalWalkRouting.Find(v=>{
            var box=At(v);var tile=new Point(box.Center.X/64,box.Center.Y/64);
            if(tile==start||!Arrived(box,tile)||!PlayerExecutor.Passable(Game1.currentLocation,tile))return false;
            reached=tile;return true;
        },(a,b)=>{
            for(int d=2;d<=8;d+=2)if(!Clear(At(new(a.X+(b.X-a.X)*d/8,a.Y+(b.Y-a.Y)*d/8))))return false;
            return true;
        });
        return route==null?null:reached;
    }
    private bool LocalStep(GameTime time) {
        if(localRoute==null||localRoute.Count==0){localRoute=null;return false;}
        var p=Game1.player;if(Game1.options.autoRun&&!p.running)p.setRunning(true);
        var box=p.GetBoundingBox();int step=(int)Math.Ceiling(p.getMovementSpeed());
        while(localRoute.Count>0&&Math.Abs(box.X-localRoute.Peek().X)+Math.Abs(box.Y-localRoute.Peek().Y)<step)localRoute.Dequeue();
        if(localRoute.Count==0){localRoute=null;return false;}
        var to=localRoute.Peek();int direction=box.X<to.X?1:box.X>to.X?3:box.Y<to.Y?2:0;
        var next=box;next.Offset(direction==1?step:direction==3?-step:0,direction==2?step:direction==0?-step:0);
        if(!Clear(next)){localRoute=null;return false;}
        Blocked=false;DynamicBlocker=null;SetDirections(p,direction);
        p.MovePosition(time,Game1.viewport,Game1.currentLocation);return true;
    }
    private bool TryLocalStep(GameTime time,Point tile) {
        if(localSearchTarget==tile&&DateTime.UtcNow<nextLocalSearch)return false;localSearchTarget=tile;nextLocalSearch=DateTime.UtcNow.AddSeconds(1);
        var origin=Game1.player.GetBoundingBox();var clock=System.Diagnostics.Stopwatch.StartNew();int probes=0;
        Rectangle At(FarmCell v)=>new(origin.X+v.X,origin.Y+v.Y,origin.Width,origin.Height);
        var path=LocalWalkRouting.Find(v=>Arrived(At(v),tile),(a,b)=>{
            // Check intermediate positions too: no jumping across a thin obstacle.
            for(int d=2;d<=8;d+=2){var at=new FarmCell(a.X+(b.X-a.X)*d/8,a.Y+(b.Y-a.Y)*d/8);probes++;if(!Clear(At(at)))return false;}return true;
        });
        RecoveryObserved?.Invoke(new{kind="local_collision_route",target=new[]{tile.X,tile.Y},origin=origin.ToString(),points=path?.Count??0,probes,elapsed_ms=clock.Elapsed.TotalMilliseconds});
        if(path==null)return false;localRoute=new Queue<Point>(path.Select(v=>new Point(origin.X+v.X,origin.Y+v.Y)));return LocalStep(time);
    }
    internal bool Blocked {get;private set;}
    internal Point BlockedTile {get;private set;}
    internal string? DynamicBlocker {get;private set;}
    private DateTime blockedSince;
    internal double BlockedSeconds=>Blocked?(DateTime.UtcNow-blockedSince).TotalSeconds:0;
    private void Block(Point tile,string? npc=null){if(!Blocked||DynamicBlocker!=npc)blockedSince=DateTime.UtcNow;Blocked=true;BlockedTile=tile;DynamicBlocker=npc;Game1.player.Halt();}
    protected override void moveCharacter(GameTime time) {
        if(LocalStep(time))return;
        if(pathToEndPoint.Count==0)return;
        var p=Game1.player;var map=Game1.currentLocation;
        if(Game1.options.autoRun&&!p.running)p.setRunning(true);
        var box=p.GetBoundingBox();var tile=pathToEndPoint.Peek();
        bool arrived=Arrived(box,tile);
        if(arrived&&diagonalOrigin==null) {
            Blocked=false;DynamicBlocker=null;
            base.moveCharacter(time);
            if(pathToEndPoint.Count==0||!CanAdvance(p,map))return;
            tile=pathToEndPoint.Peek();arrived=Arrived(box,tile);
        }
        if(TryDiagonalStep(time,p,map,box)){Blocked=false;DynamicBlocker=null;return;}
        // Native cardinal pathing clears diagonal input. Predict at its cardinal speed.
        if(p.movementDirections.Count>1)p.movementDirections.Clear();
        if(!arrived) {
            var cell=new Rectangle(tile.X*64+2,tile.Y*64,60,64);var next=box;int step=(int)Math.Ceiling(p.getMovementSpeed());
            if(box.Left<cell.Left&&box.Right<cell.Right)next.X+=step;else if(box.Right>cell.Right&&box.Left>cell.Left)next.X-=step;else if(box.Top<=cell.Top)next.Y+=step;else if(box.Bottom>=cell.Bottom-2)next.Y-=step;
            var npc=map.characters.FirstOrDefault(n=>!n.IsInvisible&&!n.farmerPassesThrough&&!box.Intersects(n.GetBoundingBox())&&next.Intersects(n.GetBoundingBox()));
            if(npc!=null&&!p.temporarilyInvincible&&p.TemporaryPassableTiles.IsEmpty()){
                if(TryLocalStep(time,tile))return;Block(tile,npc.Name);return;
            }
        }
        if(tile!=p.TilePoint&&!PlayerExecutor.Passable(map,tile)){
            // A blocked tile-centre box does not prove every offset corridor
            // is blocked. Use the same swept-body route as corner recovery.
            if(TryLocalStep(time,tile))return;
            Block(tile);return;
        }
        Blocked=false;DynamicBlocker=null;
        int count=pathToEndPoint.Count;var before=p.Position;
        base.moveCharacter(time);
        // Tile-centre occupancy is insufficient beside a building/bin corner.
        // Walk the same swept pixel corridor used by the read-only escape proof.
        if(pathToEndPoint.Count==count&&p.Position==before&&CanAdvance(p,map))TryLocalStep(time,tile);
    }
}
