using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Tools;
namespace Together;
public sealed partial class PlayerExecutor {
    private Slingshot? rangedTool;
    private Point rangedAim;
    private int rangedCount,rangedSlot,rangedAmmoBefore,rangedMinHealth;
    private double rangedStarted;
    private StardewValley.Object? tacticalBomb;
    private TemporaryAnimatedSprite? tacticalBombSprite;
    private Point bombTile,bombRetreat;
    private int bombRadius,bombSlot,bombHealth;
    private double bombPlacedAt;
    private void StartShoot(JsonElement args) {
        rangedSlot=AgentToolRegistry.Number(args,"slot",-1);rangedCount=AgentToolRegistry.Number(args,"count",1);rangedMinHealth=AgentToolRegistry.Number(args,"min_health",35);
        rangedTool=rangedSlot>=0&&rangedSlot<Game1.player.Items.Count?Game1.player.Items[rangedSlot] as Slingshot:null;
        if(rangedTool==null||rangedTool.attachments[0]==null||rangedCount is <1 or >20||rangedMinHealth<20)throw new InvalidOperationException("loaded_slingshot_and_bounded_count_required");
        if(rangedTool.CanAutoFire()||Game1.options.useLegacySlingshotFiring)throw new InvalidOperationException("standard_nonlegacy_slingshot_required");
        rangedAim=new(AgentToolRegistry.Number(args,"x",-1),AgentToolRegistry.Number(args,"y",-1));
        if(!Game1.currentLocation.isTileOnMap(rangedAim.X,rangedAim.Y))throw new InvalidOperationException("observed_aim_tile_required");
        if(rangedTool.attachments[0].QualifiedItemId=="(O)441"&&Game1.currentLocation is not (MineShaft or VolcanoDungeon))throw new InvalidOperationException("explosive_ammo_only_in_mines");
        Current!.phase="shoot_prepare";
    }
    private void TickShoot() {
        var p=Game1.player;var tool=rangedTool!;
        if(Game1.currentLocation.NameOrUniqueName!=origin||Game1.activeClickableMenu!=null||p.health<rangedMinHealth||Game1.timeOfDay>=2400)throw new InvalidOperationException("shoot_location_menu_health_or_time_changed");
        if(Current!.phase=="shoot_release") {
            if(p.UsingTool||p.usingSlingshot){if(Game1.currentGameTime.TotalGameTime.TotalSeconds-rangedStarted>4)throw new InvalidOperationException("native_shot_release_stalled");return;}
            int spent=rangedAmmoBefore-(tool.attachments[0]?.Stack??0);if(spent!=1)throw new InvalidOperationException("native_shot_ammo_not_verified_do_not_replay");
            Current.effects.Add(new{kind="native_slingshot_fired",x=rangedAim.X,y=rangedAim.Y,ammo_consumed=spent,note="原生发射，不等同命中或击杀"});Current.completed++;
            if(Current.completed>=rangedCount){Finish("succeeded");return;}Current.phase="shoot_prepare";
        }
        if(Current.phase=="shoot_prepare") {
            if(p.UsingTool||!p.CanMove)return;var ammo=tool.attachments[0]??throw new InvalidOperationException("slingshot_ammo_exhausted");
            if(ammo.QualifiedItemId=="(O)441")CheckTacticalArea(rangedAim,4);
            ValidateConsumption?.Invoke(new Dictionary<Item,int>{{ammo,1}},"","slingshot");StopWalk();PlayerSelection.Set(p,rangedSlot);rangedAmmoBefore=ammo.Stack;Face(rangedAim);
            NativeMenuInput.AimAt(rangedAim,()=>p.BeginUsingTool());rangedStarted=Game1.currentGameTime.TotalGameTime.TotalSeconds;Current.phase="shoot_charge";return;
        }
        if(Current.phase=="shoot_charge") {
            if(p.CurrentTool!=tool||!p.usingSlingshot)throw new InvalidOperationException("native_slingshot_charge_interrupted");
            if(Game1.currentGameTime.TotalGameTime.TotalSeconds-rangedStarted<tool.GetRequiredChargeTime()+.1)return;
            NativeMenuInput.AimAt(rangedAim,()=>{tool.tickUpdate(Game1.currentGameTime,p);tool.onRelease(Game1.currentLocation,rangedAim.X*64+32,rangedAim.Y*64+32,p);});Current.phase="shoot_release";
        }
    }
    private void ReleaseRanged() {
        if(Game1.player.CurrentTool==rangedTool&&Game1.player.usingSlingshot) {rangedTool!.finish();rangedTool.tickUpdate(Game1.currentGameTime,Game1.player);}
        if(Game1.player.usingSlingshot)throw new InvalidOperationException("native_slingshot_release_not_verified");
    }
    private void CheckTacticalArea(Point center,int radius) {
        var l=Game1.currentLocation;
        if(l is not (MineShaft or VolcanoDungeon))throw new InvalidOperationException("explosives_only_in_mines_or_volcano");
        for(int y=center.Y-radius;y<=center.Y+radius;y++)for(int x=center.X-radius;x<=center.X+radius;x++) {
            if(WorkProtected?.Invoke(l,new(x,y))==true||l.terrainFeatures.ContainsKey(new(x,y))||l.objects.TryGetValue(new(x,y),out var obj)&&!obj.IsWeeds()&&!obj.IsTwig()&&obj.BaseName!="Stone"&&!ResourceRules.Nodes.ContainsKey(obj.ItemId))throw new InvalidOperationException("explosive_area_contains_protected_assets");
        }
        var box=new Rectangle((center.X-radius)*64,(center.Y-radius)*64,(radius*2+1)*64,(radius*2+1)*64);
        if(l.characters.Any(n=>n is not Monster&&n.GetBoundingBox().Intersects(box))||l.farmers.Any(f=>f!=Game1.player&&f.GetBoundingBox().Intersects(box)))throw new InvalidOperationException("explosive_area_contains_bystanders");
    }
    private void StartBomb(JsonElement args) {
        bombSlot=AgentToolRegistry.Number(args,"slot",-1);tacticalBomb=bombSlot>=0&&bombSlot<Game1.player.Items.Count?Game1.player.Items[bombSlot] as StardewValley.Object:null;
        bombRadius=tacticalBomb?.QualifiedItemId switch{"(O)286"=>3,"(O)287"=>5,"(O)288"=>7,_=>throw new InvalidOperationException("observed_native_bomb_slot_required")};
        bombTile=new(AgentToolRegistry.Number(args,"x",-1),AgentToolRegistry.Number(args,"y",-1));bombRetreat=new(AgentToolRegistry.Number(args,"retreat_x",-1),AgentToolRegistry.Number(args,"retreat_y",-1));
        if(Game1.player.health<Math.Max(35,AgentToolRegistry.Number(args,"min_health",35)))throw new InvalidOperationException("bomb_health_reserve_required");
        CheckTacticalArea(bombTile,bombRadius+1);Adjacent(bombTile);
        if(Vector2.Distance(bombTile.ToVector2(),bombRetreat.ToVector2())<bombRadius+2||!Passable(Game1.currentLocation,bombRetreat))throw new InvalidOperationException("observed_safe_bomb_retreat_required");
        var path=PreviewPath(Game1.currentLocation,bombRetreat);if(path==null||path.Count*64.0/Math.Max(1,Game1.player.getMovementSpeed())/60>1.85)throw new InvalidOperationException("bomb_retreat_too_slow_for_native_fuse");
        ValidateConsumption?.Invoke(new Dictionary<Item,int>{{tacticalBomb!,1}},"","bomb");
        StopWalk();PlayerSelection.Set(Game1.player,bombSlot);string id=tacticalBomb!.QualifiedItemId;int before=Game1.player.Items.Where(i=>i?.QualifiedItemId==id).Sum(i=>i.Stack);
        if(!Utility.tryToPlaceItem(Game1.currentLocation,tacticalBomb,bombTile.X*64,bombTile.Y*64)||before-Game1.player.Items.Where(i=>i?.QualifiedItemId==id).Sum(i=>i.Stack)!=1)throw new InvalidOperationException("native_bomb_placement_not_verified_do_not_replay");
        tacticalBombSprite=Game1.currentLocation.temporarySprites.FirstOrDefault(s=>s.bombRadius==bombRadius&&s.position==bombTile.ToVector2()*64)??throw new InvalidOperationException("native_bomb_fuse_not_observed");
        bombHealth=Game1.player.health;bombPlacedAt=Game1.currentGameTime.TotalGameTime.TotalSeconds;
        // Reuse the preflight route. No search or resource clearing after lighting the fuse.
        approachPath=path;approachLocation=Game1.currentLocation;approachStart=Game1.player.TilePoint;approachEnd=bombRetreat;Walk(bombRetreat);Current!.phase="bomb_retreat";
        Current.effects.Add(new{kind="native_bomb_placed",item=id,x=bombTile.X,y=bombTile.Y,radius=bombRadius,consumed=1,retreat=bombRetreat});
    }
    private void TickBomb() {
        if(Game1.currentLocation.NameOrUniqueName!=origin||Game1.activeClickableMenu!=null)throw new InvalidOperationException("bomb_retreat_interrupted");
        if(Current!.phase=="bomb_retreat") {if(!AtWalkTarget){MonitorWalk();return;}StopWalk();Current.phase="bomb_wait_detonation";}
        if(Game1.currentLocation.temporarySprites.Contains(tacticalBombSprite!)) {
            if(Game1.currentGameTime.TotalGameTime.TotalSeconds-bombPlacedAt>8)throw new InvalidOperationException("native_bomb_fuse_stalled_do_not_replace");return;
        }
        if(Vector2.Distance(Game1.player.Tile,bombTile.ToVector2())<bombRadius+1)throw new InvalidOperationException("bomb_retreat_distance_not_verified");
        Current.effects.Add(new{kind="native_bomb_detonated",health_before=bombHealth,health_after=Game1.player.health,retreat=Game1.player.TilePoint});Current.completed=1;Finish("succeeded");
    }
}
