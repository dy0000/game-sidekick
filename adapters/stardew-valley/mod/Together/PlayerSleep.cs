using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Characters;
using StardewValley.Locations;
namespace Together;

public sealed partial class PlayerExecutor {
    // 由 ModEntry 在启用"禁止过夜"时置位；sleep 请求据此硬拒绝。
    internal static Func<bool>? OvernightDisabled;
    private bool sleepLeavingMine,sleepReturningByTransit;
    private string returnJourneyDestination="";
    private Point? sleepEntranceStand;
    private bool BeginSleepEntranceRecovery(GameLocation location,string target) {
        if(Current?.skill!="player.sleep"||location!=Game1.getFarm()||target!=Utility.getHomeOfFarmer(Game1.player).NameOrUniqueName)return false;
        var door=Exits(location).FirstOrDefault(w=>w.TargetName==target);
        if(door==null)return false;
        var stand=new[]{new Point(door.X,door.Y+1),new(door.X-1,door.Y),new(door.X+1,door.Y)}.Where(p=>StaticMapPassable(location,p)).Select(p=>(Point?)p).FirstOrDefault();
        if(!stand.HasValue)return false;
        sleepEntranceStand=stand;
        Current.effects.Add(new{kind="sleep_entrance_recovery",location=location.NameOrUniqueName,target,door=new[]{door.X,door.Y},stand=new[]{stand.Value.X,stand.Value.Y}});
        if(AllowRouteClearance&&BeginClearance(ClearancePath(stand.Value,ordinary:null),stand.Value)) {
            Current.phase="walking_to_bed";
            return true;
        }
        return TickSleepEntranceRecovery();
    }
    private bool TickSleepEntranceRecovery() {
        if(sleepEntranceStand is not Point stand)return false;
        if(TickSleepRoute(stand))return true;
        if(Game1.player.TilePoint!=stand){MonitorWalk();return true;}
        StopWalk();sleepEntranceStand=null;origin="";edge=null;
        Current!.phase="returning_home";
        return false;
    }
    internal bool OwnsReturnJourneyMenu=>Busy&&(Current?.skill is "player.sleep" or "player.travel")&&(sleepLeavingMine||sleepReturningByTransit);
    private void StartSleepReturn() {
        // 不再硬拒 sleep：硬拒会让任务永远失败并反复重试，直播中表现为卡住。
        StartReturnJourney(Utility.getHomeOfFarmer(Game1.player).NameOrUniqueName);
    }
    private void StartReturnJourney(string targetDestination) {
        returnJourneyDestination=targetDestination;
        sleepLeavingMine=Game1.currentLocation is MineShaft&&Game1.currentLocation.NameOrUniqueName!=targetDestination&&!MineShaft.IsGeneratedLevel(targetDestination);
        if(sleepLeavingMine)StartMineAccess(JsonSerializer.SerializeToElement(new{mode="leave"}));
        else ContinueReturnJourney();
    }
    private static string? ReturnTransport(GameLocation location)=>location is Desert||location.NameOrUniqueName==NormalizeWarpTarget("Desert")||location.NameOrUniqueName is "SkullCave" or "SandyHouse" or "Club"?"from_desert":
        location is IslandLocation or IslandFarmHouse or VolcanoDungeon?"from_island":null;
    private void ContinueReturnJourney() {
        if(sleepLeavingMine&&Game1.currentLocation is MineShaft)throw new InvalidOperationException("return_mine_exit_not_verified");
        StopWalk();sleepLeavingMine=false;sleepReturningByTransit=false;edge=null;
        var location=Game1.currentLocation;
        string? route=ReturnTransport(location);
        var targetLocation=LoadedLocation(returnJourneyDestination);
        if(location.NameOrUniqueName!=returnJourneyDestination&&route!=null&&(targetLocation==null||ReturnTransport(targetLocation)!=route)) {
            // Return trips use the real free native interaction, never buy a ticket.
            sleepReturningByTransit=true;StartTransit(JsonSerializer.SerializeToElement(new{route,budget=0,keep_gold=0}));return;
        }
        destination=returnJourneyDestination;
        Current!.phase=Current.skill=="player.sleep"?"returning_home":"travelling";
    }
    private Pet? sleepBlocker;
    private Vector2 sleepBlockerPosition;
    private double sleepRecoveryStarted;
    private Point? sleepDestination;
    private readonly Dictionary<Pet,double> sleepPetRecoveryStarts=new();
    private static bool NativePetPushReachable(Rectangle playerBox,Point standing,Pet pet,int approachMargin=32) {
        // A large pet's centre may be two tiles away from a clear adjacent
        // standing tile. Its collision body, not its centre tile, defines the
        // nearby interaction; allow the half-tile gap left by tile-centre paths.
        var contact=playerBox;contact.Inflate(approachMargin,approachMargin);
        return Math.Abs(pet.StandingPixel.X/64-standing.X)<=1&&Math.Abs(pet.StandingPixel.Y/64-standing.Y)<=1||contact.Intersects(pet.GetBoundingBox());
    }
    private void ResetSleepRecovery(){returnJourneyDestination="";sleepEntranceStand=null;sleepLeavingMine=false;sleepReturningByTransit=false;sleepBlocker=null;sleepDestination=null;sleepPetRecoveryStarts.Clear();}
    private Point ChooseSleepDestination(Point preferred, Rectangle bedBounds) {
        var player=Game1.player;
        var occupied=player.TilePoint;
        if(occupied.Y==preferred.Y&&(occupied==preferred||bedBounds.Contains(occupied.X*64+32,occupied.Y*64+32))) {
            sleepDestination=occupied;return occupied;
        }
        if(sleepDestination is Point current && (sleepBlocker!=null&&sleepBlocker.Position==sleepBlockerPosition||Current?.phase=="walking_to_bed" && ownedController is not PlayerRouteController {Blocked:true}))return current;
        // Only use the native sleep row inside this exact bed, never a nearby floor tile.
        int left=(int)Math.Floor(bedBounds.Left/64.0),right=(int)Math.Floor((bedBounds.Right-1)/64.0);
        var candidates=Enumerable.Range(left,Math.Max(0,right-left+1)).Select(x=>new Point(x,preferred.Y))
            .Where(p=>p==preferred||bedBounds.Contains(p.X*64+32,p.Y*64+32))
            .OrderBy(p=>p==preferred?0:1);
        foreach(var tile in candidates) {
            if(tile==player.TilePoint || MeasuredPath(tile)?.Count>0){sleepDestination=tile;return tile;}
        }
        sleepDestination=preferred;return preferred;
    }
    private bool TickSleepRoute(Point bed) {
        var p=Game1.player;var location=Game1.currentLocation;
        if(p.TilePoint==bed){StopWalk();sleepBlocker=null;return false;}
        if(sleepBlocker!=null) {
            var pet=sleepBlocker;
            bool here=pet.currentLocation==location,yielded=pet.farmerPassesThrough,moved=pet.Position!=sleepBlockerPosition;
            if(here&&(yielded||moved)) {
                var clear=MeasuredPath(bed);
                if(clear?.Count>0) {
                    approachPath=clear;approachLocation=location;approachStart=p.TilePoint;approachEnd=bed;
                    // An idle Farmer update revokes native pass-through. Hand off the push this tick.
                    Current!.phase="walking_to_bed";Walk(bed,keepMoving:yielded);sleepBlocker=null;return false;
                }
            }
            if(!here||yielded) {
                StopWalk();sleepBlocker=null;Current!.phase="sleep_replan";return true;
            }
            if(activeSeconds-sleepRecoveryStarted>8)throw new InvalidOperationException("sleep_route_blocked:pet_did_not_yield");
            if(moved) {
                sleepBlockerPosition=pet.Position;
                Current!.phase="sleep_pet_clearing";
            }
            bool canPush=NativePetPushReachable(p.GetBoundingBox(),p.TilePoint,pet);
            if(Current!.phase=="sleep_pet_approach"&&!AtWalkTarget&&!canPush){MonitorWalk();return true;}
            if(ownedController!=null||boundaryDriving)StopWalk();
            if(!canPush&&Current.phase is "sleep_pet_clearing" or "sleep_pet_approach") {
                // Follow its native movement by pixels, with native collision,
                // instead of demanding a new tile-centre stand beside the bed.
                ApproachSleepPet(pet);return true;
            }
            if(!canPush)throw new InvalidOperationException("sleep_route_blocked:pet_not_adjacent");
            Current.phase="sleep_pet_yield";
            // Native collision must see the actual contact, including the small
            // vertical offset between this farmer and a sleeping pet's body.
            // A distant callback alone can nudge it into the bed edge and stall.
            ApproachSleepPet(pet);return true;
        }
        if(p.TilePoint==bed)return false;
        if(Current!.phase=="walking_to_bed"&&ownedController is not PlayerRouteController {Blocked:true})return false;
        StopWalk();
        var fresh=MeasuredPath(bed);
        if(fresh?.Count>0){approachPath=fresh;approachLocation=location;approachStart=p.TilePoint;approachEnd=bed;Current.phase="walking_to_bed";Walk(bed);return false;}
        // This route is diagnostic only. It may cross a pet's bounds, but is
        // never assigned to a movement controller; the real route must be clear.
        var pets=location.characters.OfType<Pet>().Where(n=>!n.IsInvisible&&!n.farmerPassesThrough).ToArray();
        Rectangle At(FarmCell tile){var box=p.GetBoundingBox();box.Offset(tile.X*64+32-box.Center.X,tile.Y*64+40-box.Center.Y);return box;}
        var potential=AutonomyPolicy.Path(new(p.TilePoint.X,p.TilePoint.Y),new(bed.X,bed.Y),tile=>
            Passable(location,new(tile.X,tile.Y))||StaticMapPassable(location,new(tile.X,tile.Y))&&pets.Any(n=>At(tile).Intersects(n.GetBoundingBox())));
        var blocker=potential?.SelectMany(tile=>pets.Where(n=>At(tile).Intersects(n.GetBoundingBox()))).FirstOrDefault();
        if(blocker==null)throw new InvalidOperationException("sleep_route_blocked:no_reachable_pet_recovery");
        // Large pets cover more than one tile. Search clear stands next to
        // their actual collision body, including diagonal approaches.
        var center=new Point(blocker.StandingPixel.X/64,blocker.StandingPixel.Y/64);
        var stands=(from dx in Enumerable.Range(-2,5) from dy in Enumerable.Range(-2,5)
            let tile=new Point(center.X+dx,center.Y+dy)
            where tile==p.TilePoint||Passable(location,tile)
            // Tile-centred collision-free stands can leave more than half a
            // tile to an offset pet body (39px in the live failure). Reach the
            // clear stand first, then close the gap using native pixel movement.
            where NativePetPushReachable(At(new(tile.X,tile.Y)),tile,blocker,64)
            let route=PreviewPath(location,tile) where tile==p.TilePoint||route?.Count>0
            orderby NativePetPushReachable(At(new(tile.X,tile.Y)),tile,blocker)?0:1,route?.Count??0 select tile).ToArray();
        if(stands.Length==0) {
            Current.effects.Add(new{kind="sleep_pet_unreachable",player_tile=new[]{p.TilePoint.X,p.TilePoint.Y},player_bounds=p.GetBoundingBox().ToString(),pet_position=blocker.Position.ToString(),pet_standing=blocker.StandingPixel.ToString(),pet_bounds=blocker.GetBoundingBox().ToString()});
            throw new InvalidOperationException("sleep_route_blocked:pet_unreachable");
        }
        if(!sleepPetRecoveryStarts.TryGetValue(blocker,out sleepRecoveryStarted))sleepPetRecoveryStarts[blocker]=sleepRecoveryStarted=activeSeconds;
        if(activeSeconds-sleepRecoveryStarted>8)throw new InvalidOperationException("sleep_route_blocked:pet_did_not_yield");
        sleepBlocker=blocker;sleepBlockerPosition=blocker.Position;
        Current.effects.Add(new{kind="sleep_dynamic_blocker",type=blocker.GetType().Name,name=blocker.Name,tile=new[]{blocker.TilePoint.X,blocker.TilePoint.Y},recovery="bounded_native_pet_push",seconds=8});
        // An already adjacent farmer is the recovery stand. Starting a one-tile
        // path here tries to recenter against the very pet blocking the bed;
        // its waypoint may never drain, so native pushing never begins.
        if(stands[0]==p.TilePoint)Current.phase=NativePetPushReachable(p.GetBoundingBox(),p.TilePoint,blocker)?"sleep_pet_yield":"sleep_pet_clearing";
        else {Current.phase="sleep_pet_approach";Walk(stands[0]);}
        return true;
    }
}
