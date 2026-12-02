using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Buildings;
namespace Together;
public sealed partial class PlayerExecutor {
    private Building? doorBuilding;
    private Fence? doorGate;
    private Point accessDoorTile;
    private bool accessDoorOpen;
    internal static object ReadGates()=>Game1.currentLocation.objects.Pairs.Where(p=>p.Value is Fence).Select(p=>new{x=(int)p.Key.X,y=(int)p.Key.Y,gate=((Fence)p.Value).isGate.Value,open=((Fence)p.Value).gatePosition.Value!=0,health=((Fence)p.Value).health.Value}).ToArray();
    private void StartAccessDoor(JsonElement args) {
        if(!args.TryGetProperty("open",out var raw)||raw.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new InvalidOperationException("explicit_door_state_required");
        accessDoorOpen=raw.GetBoolean();doorBuilding=null;doorGate=null;
        int x=AgentToolRegistry.Number(args,"x",-1),y=AgentToolRegistry.Number(args,"y",-1);
        if(Current!.skill=="player.animal_door") {
            doorBuilding=Game1.getFarm().buildings.FirstOrDefault(b=>b.tileX.Value==x&&b.tileY.Value==y&&b.buildingType.Value==AgentToolRegistry.Text(args,"type"))??throw new InvalidOperationException("observed_exact_building_required");
            if(doorBuilding.isUnderConstruction()||doorBuilding.GetData()?.AnimalDoor.Width is not >0)throw new InvalidOperationException("native_animal_door_unavailable");
            destination=doorBuilding.GetParentLocation().NameOrUniqueName;
            accessDoorTile=new(x+doorBuilding.animalDoor.X,y+doorBuilding.animalDoor.Y);
        }else {
            destination=AgentToolRegistry.Text(args,"location",origin);var l=Game1.getLocationFromName(destination)??throw new InvalidOperationException("unknown_gate_location");accessDoorTile=new(x,y);
            doorGate=l.objects.GetValueOrDefault(accessDoorTile.ToVector2()) as Fence;
            if(doorGate?.isGate.Value!=true)throw new InvalidOperationException("observed_gate_required");
        }
        Current.phase="access_door_travel";
    }
    private void TickAccessDoor() {
        if(Game1.IsFading()||Game1.locationRequest!=null)return;
        if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("door_interrupted_by_menu");
        if(Game1.currentLocation.NameOrUniqueName!=destination){Travel();return;}
        if(doorBuilding!=null&&!Game1.currentLocation.buildings.Contains(doorBuilding)||doorGate!=null&&Game1.currentLocation.objects.GetValueOrDefault(accessDoorTile.ToVector2())!=doorGate)throw new InvalidOperationException("door_target_changed");
        bool open=doorBuilding?.animalDoorOpen.Value??doorGate!.gatePosition.Value!=0;
        if(open==accessDoorOpen){Current!.effects.Add(new{kind="native_door_state",location=destination,x=accessDoorTile.X,y=accessDoorTile.Y,open,changed=Current.phase=="access_door_verify"});Current.completed=Current.phase=="access_door_verify"?1:0;Finish("succeeded");return;}
        if(Current!.phase=="access_door_verify")throw new InvalidOperationException("native_door_state_not_verified");
        if(!Game1.player.CanMove||Game1.player.UsingTool)return;
        if(Math.Abs(Game1.player.TilePoint.X-accessDoorTile.X)+Math.Abs(Game1.player.TilePoint.Y-accessDoorTile.Y)>1) {
            if(DateTime.UtcNow>=nextInteraction){nextInteraction=DateTime.UtcNow.AddMilliseconds(500);Walk(Approach(accessDoorTile,true));}else if(ownedController!=null)MonitorWalk();return;
        }
        StopWalk();Face(accessDoorTile);
        if(doorBuilding!=null)doorBuilding.ToggleAnimalDoor(Game1.player);else doorGate!.toggleGate(Game1.player,accessDoorOpen);
        Current.phase="access_door_verify";
    }
}
