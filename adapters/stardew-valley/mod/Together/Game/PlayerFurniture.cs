using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Objects;
namespace Together;
public sealed partial class PlayerExecutor {
    private Furniture? layoutFurniture;
    private Point layoutSource,layoutDestination;
    private string layoutMode="";
    private int layoutRotations;
    private bool layoutPickupSent;
    internal static object ReadFurniture()=>new{location=Game1.currentLocation.NameOrUniqueName,furniture=Game1.currentLocation.furniture.Select(f=>new{item=f.QualifiedItemId,x=(int)f.TileLocation.X,y=(int)f.TileLocation.Y,width=f.getTilesWide(),height=f.getTilesHigh(),rotation=f.currentRotation.Value,rotations=f.rotations.Value,removable=f.canBeRemoved(Game1.player),held=AgentToolRegistry.ItemInfo(f.heldObject.Value),occupied=f.HasSittingFarmers()}).ToArray()};
    private void StartFurniture(JsonElement args) {
        destination=AgentToolRegistry.Text(args,"location",origin);var l=Game1.getLocationFromName(destination)??throw new InvalidOperationException("unknown_furniture_location");
        layoutMode=AgentToolRegistry.Text(args,"mode");layoutRotations=AgentToolRegistry.Number(args,"rotate",0);layoutPickupSent=false;
        if(layoutMode is not ("move" or "pickup" or "place")||layoutRotations is <0 or >3)throw new InvalidOperationException("invalid_furniture_operation");
        layoutDestination=new(AgentToolRegistry.Number(args,"to_x",-1),AgentToolRegistry.Number(args,"to_y",-1));
        string id=AgentToolRegistry.Text(args,"item");
        if(layoutMode=="place") {
            int slot=AgentToolRegistry.Number(args,"slot",-1);
            layoutFurniture=slot>=0&&slot<Game1.player.Items.Count?Game1.player.Items[slot] as Furniture:null;
            if(layoutFurniture==null||layoutFurniture.QualifiedItemId!=id)throw new InvalidOperationException("observed_inventory_furniture_required");
            Current!.phase="furniture_place";
        }else {
            layoutSource=new(AgentToolRegistry.Number(args,"x",-1),AgentToolRegistry.Number(args,"y",-1));
            layoutFurniture=l.furniture.FirstOrDefault(f=>f.TileLocation==layoutSource.ToVector2()&&f.QualifiedItemId==id)??throw new InvalidOperationException("observed_exact_furniture_required");
            if(!layoutFurniture.canBeRemoved(Game1.player))throw new InvalidOperationException("native_furniture_not_removable_empty_occupied_or_held");
            CapacityAdapter.RequireSlots(Game1.player,1);Current!.phase="furniture_pickup";
        }
    }
    private void TickFurniture() {
        if(Game1.locationRequest!=null||Game1.IsFading())return;
        if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("furniture_interrupted_by_menu");
        if(Game1.currentLocation.NameOrUniqueName!=destination){Travel();return;}
        var l=Game1.currentLocation;var f=layoutFurniture!;
        if(Current!.phase=="furniture_pickup") {
            if(layoutPickupSent) {
                if(l.furniture.Contains(f)){if((DateTime.UtcNow-nextInteraction).TotalSeconds>8)throw new InvalidOperationException("native_furniture_pickup_not_completed");return;}
                if(!Game1.player.Items.Any(i=>ReferenceEquals(i,f)))throw new InvalidOperationException("native_furniture_pickup_not_in_inventory");
                Current.effects.Add(new{kind="native_furniture_picked_up",item=f.QualifiedItemId,x=layoutSource.X,y=layoutSource.Y});
                if(layoutMode=="pickup"){Current.completed=1;Finish("succeeded");return;}
                Current.phase="furniture_place";
            }else {
                if(!l.furniture.Contains(f)||!f.canBeRemoved(Game1.player))throw new InvalidOperationException("furniture_target_changed");
                if(!l.CanFreePlaceFurniture()&&!f.IsCloseEnoughToFarmer(Game1.player)) {
                    if(DateTime.UtcNow>=nextInteraction){nextInteraction=DateTime.UtcNow.AddMilliseconds(500);Walk(Approach(layoutSource,true));}else if(ownedController!=null)MonitorWalk();return;
                }
                StopWalk();layoutPickupSent=true;nextInteraction=DateTime.UtcNow;
                if(!l.LowPriorityLeftClick(f.GetBoundingBox().Center.X,f.GetBoundingBox().Center.Y,Game1.player))throw new InvalidOperationException("native_furniture_pickup_rejected");return;
            }
        }
        int slot=Enumerable.Range(0,Game1.player.Items.Count).FirstOrDefault(i=>ReferenceEquals(Game1.player.Items[i],f),-1);if(slot<0)throw new InvalidOperationException("furniture_inventory_target_changed");
        if(!l.CanFreePlaceFurniture()&&Math.Abs(Game1.player.TilePoint.X-layoutDestination.X)+Math.Abs(Game1.player.TilePoint.Y-layoutDestination.Y)>1) {
            if(DateTime.UtcNow>=nextInteraction){nextInteraction=DateTime.UtcNow.AddMilliseconds(500);Walk(Approach(layoutDestination,true));}else if(ownedController!=null)MonitorWalk();return;
        }
        StopWalk();for(int i=0;i<layoutRotations;i++)f.rotate();layoutRotations=0;
        var footprint=new Rectangle(layoutDestination.X,layoutDestination.Y,f.getTilesWide(),f.getTilesHigh());
        foreach(var exit in Exits(l))if(footprint.Contains(exit.X,exit.Y)||footprint.Contains(exit.X,exit.Y-1))throw new InvalidOperationException("furniture_would_block_exit");
        PlayerSelection.Set(Game1.player,slot);int before=Game1.player.Items.Where(i=>i?.QualifiedItemId==f.QualifiedItemId).Sum(i=>i.Stack);
        if(!Utility.tryToPlaceItem(l,f,layoutDestination.X*64,layoutDestination.Y*64))throw new InvalidOperationException("native_furniture_placement_rejected_item_retained");
        var placed=l.furniture.FirstOrDefault(p=>p.TileLocation==layoutDestination.ToVector2()&&p.QualifiedItemId==f.QualifiedItemId)
            ??l.furniture.Where(table=>table.GetBoundingBox().Contains(layoutDestination.X*64+32,layoutDestination.Y*64+32)).Select(table=>table.heldObject.Value).OfType<Furniture>().FirstOrDefault(p=>p.QualifiedItemId==f.QualifiedItemId);
        if(placed==null||before-Game1.player.Items.Where(i=>i?.QualifiedItemId==f.QualifiedItemId).Sum(i=>i.Stack)!=1)throw new InvalidOperationException("native_furniture_placement_not_verified");
        Current.effects.Add(new{kind="native_furniture_placed",item=placed.QualifiedItemId,x=layoutDestination.X,y=layoutDestination.Y,rotation=placed.currentRotation.Value});Current.completed=1;Finish("succeeded");
    }
}
