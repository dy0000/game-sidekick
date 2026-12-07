using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.GameData.Locations;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Tools;

namespace Together;

// Deterministic eligibility only. Never call getFish/CheckGenericFishRequirements:
// those sample the live RNG and may evaluate catch side effects.
internal static class FishingRules {
    internal sealed record Site(Point Stand,int Direction,float Power,Point Bobber,int Depth);
    private static readonly CoopLegendaryFish[] LegendaryFish={
        new("(O)163","Legend","Mountain"),new("(O)159","Crimsonfish","Beach"),new("(O)160","Angler","Town"),
        new("(O)775","Glacierfish","Forest"),new("(O)682","Mutant Carp","Sewer")
    };
    internal static bool SewerUnlocked()=>Game1.player.hasRustyKey||Game1.MasterPlayer.hasRustyKey;
    internal static CoopLegendaryFish[] EligibleLegendaryFish() {
        // Match the rod selected by player.fish, including its bait and rod restrictions.
        var rod=Game1.player.Items.OfType<FishingRod>().OrderByDescending(r=>r.UpgradeLevel).FirstOrDefault();
        if(rod==null)return Array.Empty<CoopLegendaryFish>();
        return LegendaryFish.Where(f=>Game1.getLocationFromName(f.Location) is {} loc&&loc.canFishHere()&&
            (f.Id!="(O)159"||loc is Beach beach&&beach.bridgeFixed.Value)&&
            (f.Id!="(O)682"||SewerUnlocked())&&Eligible(loc,rod,f.Id)).ToArray();
    }

    // The Town manhole is an EnterSewer action, not an edge in the travel graph.
    internal static (string Skill,object Args)? ApproachFishingLocation(string destination) {
        if(destination!="Sewer")return ("player.travel",new{location=destination});
        var town=Game1.currentLocation;
        if(town.NameOrUniqueName!="Town")return ("player.travel",new{location="Town"});
        const int x=34,y=96;
        if(town.GetTilePropertySplitBySpaces("Action","Buildings",x,y).FirstOrDefault()!="EnterSewer")return null;
        var tile=Game1.player.TilePoint;
        return Math.Abs(tile.X-x)+Math.Abs(tile.Y-y)<=1
            ?("player.interact",new{x,y})
            :("player.move",new{x,y=y+1});
    }

    internal static bool FishingApproachSucceeded(string destination,PlayerAction action)=>action.status=="succeeded"&&
        (action.skill!="player.interact"||Game1.currentLocation.NameOrUniqueName==destination||
         Game1.activeClickableMenu is DialogueBox {isQuestion:false}&&Game1.player.mailReceived.Contains("OpenedSewer"));

    internal static int Caught(string item)=>item.Length==0?Game1.player.fishCaught.Pairs.Sum(p=>p.Value.Length>0?p.Value[0]:0):Game1.player.fishCaught.TryGetValue(item,out var counts)&&counts.Length>0?counts[0]:0;
    internal static IEnumerable<SpawnFishData> Spawns(GameLocation location,string item) => (location.GetData()?.Fish??new()).Concat(Game1.locationData.TryGetValue("Default",out var defaults)?defaults.Fish??new():new()).Where(s=>ItemRegistry.QualifyItemId(s.ItemId??"")==item);
    internal static string? Block(GameLocation l,FishingRod rod,string item,SpawnFishData rule,Site? site=null) {
        bool magic=rod.HasMagicBait();var p=Game1.player;
        if(!DataLoader.Fish(Game1.content).TryGetValue(item.StartsWith("(O)")?item[3..]:item,out var raw))return "not_rod_fish_data";
        var f=raw.Split('/');if(KnowledgeRules.Field(f,1)=="trap")return "crab_pot_required";
        if(rule.Season.HasValue&&!magic&&rule.Season.Value!=Game1.GetSeasonForLocation(l))return "season";
        if(rule.RequireMagicBait&&!magic)return "magic_bait";
        if(p.FishingLevel<rule.MinFishingLevel)return "level";
        if(rule.CatchLimit>=0&&Caught(item)>=rule.CatchLimit)return "native_catch_limit";
        if(rod.QualifiedItemId=="(T)TrainingRod"&&(rule.CanUseTrainingRod==false||rule.CanUseTrainingRod==null&&KnowledgeRules.Integer(KnowledgeRules.Field(f,1))>=50))return "training_rod";
        if(!rule.IgnoreFishDataRequirements) {
            if(!magic&&!KnowledgeRules.InTime(KnowledgeRules.Field(f,5),Game1.timeOfDay))return "time";
            string weather=KnowledgeRules.Field(f,7);if(!magic&&weather is "rainy" or "sunny"&&(weather=="rainy")!=l.IsRainingHere())return "weather";
            if(p.FishingLevel<KnowledgeRules.Integer(KnowledgeRules.Field(f,12)))return "fish_level";
        }
        if(!p.fishCaught.Any()&&KnowledgeRules.Field(f,13)!="true")return "first_catch_tutorial";
        if(!string.IsNullOrWhiteSpace(rule.Condition)) {
            // Chance-dependent/custom position queries are not a promise of eligibility.
            if(rule.Condition.Contains("RANDOM",StringComparison.OrdinalIgnoreCase))return "random_condition_requires_runtime";
            if(l!=Game1.currentLocation&&(rule.Condition.Contains("PLAYER_LOCATION",StringComparison.Ordinal)||rule.Condition.Contains("PLAYER_TILE",StringComparison.Ordinal)))return "position_condition_requires_arrival";
            if(!GameStateQuery.CheckConditions(rule.Condition,l,p,random:new Random(0),ignoreQueryKeys:magic?GameStateQuery.MagicBaitIgnoreQueryKeys:null))return "native_unlock_condition";
        }
        if(site!=null) {
            if(rule.PlayerPosition is {} playerArea&&!playerArea.Contains(site.Stand))return "stand_area";
            if(rule.BobberPosition is {} bobberArea&&!bobberArea.Contains(site.Bobber))return "bobber_area";
            if(site.Depth<rule.MinDistanceFromShore||rule.MaxDistanceFromShore>=0&&site.Depth>rule.MaxDistanceFromShore)return "depth";
            if(rule.FishAreaId!=null&&(!l.TryGetFishAreaForTile(site.Bobber.ToVector2(),out var area,out _)||area!=rule.FishAreaId))return "fish_area";
        }
        return null;
    }
    internal static bool Eligible(GameLocation l,FishingRod rod,string item,Site? site=null)=>item.Length==0||Spawns(l,item).Any(r=>Block(l,rod,item,r,site)==null);
    internal static Point BobberAt(Vector2 standingPixel,int direction,float power,int level) {
        int added=level>=15?4:level>=8?3:level>=4?2:level>=1?1:0;
        float distance=Math.Max(128,power*(added+(direction%2==1?4:3))*64)-(direction%2==1?8:0);
        var delta=direction switch{0=>new Vector2(0,-distance),1=>new Vector2(distance,0),2=>new Vector2(0,distance),_=>new Vector2(-distance,0)};
        return ((standingPixel+delta)/64).ToPoint();
    }
    private static readonly float[] CastPowers={.98f,.8f,.55f,.35f};
    internal static bool FishingAtBank(Farmer host,FishingRod rod) {
        if(host.currentLocation is not {} location||!location.canFishHere())return false;
        if(rod.isFishing||rod.isCasting||rod.isReeling||rod.castedButBobberStillInAir||rod.pullingOutOfWater)return true;
        if(host.isMoving())return false;
        // Between casts use this farmer's standing position and casting range, not the whole map.
        var origin=host.TilePoint.ToVector2()*64+new Vector2(32);
        for(int dir=0;dir<4;dir++)foreach(float power in CastPowers) {
            var tile=BobberAt(origin,dir,power,host.FishingLevel);
            if(location.isTileOnMap(tile.ToVector2())&&location.isTileFishable(tile.X,tile.Y))return true;
        }
        return false;
    }
    internal static bool MatchesArea(GameLocation l,Point bobber,string fishArea)=>
        string.IsNullOrEmpty(fishArea)||l.TryGetFishAreaForTile(bobber.ToVector2(),out var area,out _)&&area==fishArea;

    internal static IEnumerable<Site> Sites(GameLocation l,FishingRod rod,string item,Point? near=null,string fishArea="") {
        if(!Eligible(l,rod,item))yield break;
        var layer=l.Map.Layers[0];var p=Game1.player;
        int x0=1,y0=1,x1=layer.LayerWidth-2,y1=layer.LayerHeight-2;
        if(near is {} c){x0=Math.Max(x0,c.X-6);x1=Math.Min(x1,c.X+6);y0=Math.Max(y0,c.Y-6);y1=Math.Min(y1,c.Y+6);}
        for(int y=y0;y<=y1;y++)for(int x=x0;x<=x1;x++) {
            if(l.farmers.Any(f=>f!=p&&Vector2.DistanceSquared(f.Tile,new Vector2(x,y))<=4))continue;
            if(near is {} center) {
                int d=(x-center.X)*(x-center.X)+(y-center.Y)*(y-center.Y);
                if(d is <9 or >36)continue;
            }
            var at=new Point(x,y);if(l.isWaterTile(x,y)||!PlayerExecutor.Passable(l,at))continue;
            for(int dir=0;dir<4;dir++)foreach(float power in CastPowers) {
                var bobber=BobberAt(at.ToVector2()*64+new Vector2(32),dir,power,p.FishingLevel);
                if(bobber.X<0||bobber.Y<0||bobber.X>=layer.LayerWidth||bobber.Y>=layer.LayerHeight||!l.isTileFishable(bobber.X,bobber.Y)||!MatchesArea(l,bobber,fishArea))continue;
                int depth=FishingRod.distanceToLand(bobber.X,bobber.Y,l);var site=new Site(at,dir,power,bobber,depth);
                if(!Eligible(l,rod,item,site))continue;
                // Release is sampled once per native update. Require both ends of
                // the small cast-power interval to stay in the same eligible area.
                var late=BobberAt(at.ToVector2()*64+new Vector2(32),dir,Math.Min(1,power+.025f),p.FishingLevel);
                if(late.X<0||late.Y<0||late.X>=layer.LayerWidth||late.Y>=layer.LayerHeight||!l.isTileFishable(late.X,late.Y)||!MatchesArea(l,late,fishArea)||!Eligible(l,rod,item,site with{Bobber=late,Depth=FishingRod.distanceToLand(late.X,late.Y,l)}))continue;
                yield return site;
            }
        }
    }
}
