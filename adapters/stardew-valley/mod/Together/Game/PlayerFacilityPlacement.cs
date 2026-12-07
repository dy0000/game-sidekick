using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;

namespace Together;
public sealed partial class PlayerExecutor {
    public Func<string,Point,bool>? PlacementProtected {get;set;}
    public Action<string,GameLocation,Point>? FacilityPlaced {get;set;}
    public Func<GameLocation,Item,IReadOnlyList<LayoutCell>,IReadOnlyDictionary<FarmCell,int>>? FacilityCosts {get;set;}
    public Func<bool>? CanRelocateIndustrial {get;set;}
    private string facilityItem="",facilityGoal="";
    private Point? facilitySite;
    private Point? facilitySource;
    private StardewValley.Object? facilityMoving;
    private bool facilitySourceReached;
    internal static bool IndustrialEquipment(Item item)=>item.QualifiedItemId is "(BC)13" or "(BC)20" or "(BC)HeavyFurnace";
    private static bool FacilityTerrainBlocked(GameLocation location,Vector2 tile,StardewValley.Object item)=>
        location.terrainFeatures.TryGetValue(tile,out var terrain)&&!(item.IsSprinkler()&&terrain is StardewValley.TerrainFeatures.HoeDirt {crop:null});
    private void StartFacilityPlacement(JsonElement args) {
        facilityItem=AgentToolRegistry.Text(args,"item");facilityGoal=AgentToolRegistry.Text(args,"goal_id");destination=AgentToolRegistry.Text(args,"location","Farm");
        var location=Game1.getLocationFromName(destination)??throw new InvalidOperationException("unknown_facility_location");
        facilitySource=null;facilityMoving=null;facilitySourceReached=false;
        bool fromX=args.TryGetProperty("from_x",out _),fromY=args.TryGetProperty("from_y",out _);
        if(fromX||fromY) {
            if(!fromX||!fromY||destination!="Farm"||StardewModdingAPI.Context.IsMultiplayer||CanRelocateIndustrial?.Invoke()!=true)throw new InvalidOperationException("industrial_move_requires_single_player_farm_source");
            facilitySource=new Point(AgentToolRegistry.Number(args,"from_x",-1),AgentToolRegistry.Number(args,"from_y",-1));
            if(!location.objects.TryGetValue(facilitySource.Value.ToVector2(),out var source)||source.QualifiedItemId!=facilityItem)throw new InvalidOperationException("industrial_move_source_changed");
            CheckIndustrialMove(source);facilityMoving=source;
        } else if(!Game1.player.Items.Any(i=>i is StardewValley.Object o&&(o.bigCraftable.Value||o.IsSprinkler())&&i.QualifiedItemId==facilityItem))throw new InvalidOperationException("carried_placeable_facility_required");
        facilitySite=null;Current!.phase="facility_travel";
    }
    private static void CheckIndustrialMove(StardewValley.Object item) {
        if(item is StardewValley.Objects.Chest chest) {
            if(!chest.playerChest.Value||chest.giftbox.Value||chest.GetMutex().IsLocked()||chest.QualifiedItemId is not ("(BC)130" or "(BC)232" or "(BC)BigChest" or "(BC)BigStoneChest"))throw new InvalidOperationException("industrial_move_chest_busy_or_unsupported");
        }else if(!IndustrialEquipment(item)||item.heldObject.Value!=null||item.readyForHarvest.Value||item.MinutesUntilReady>0)throw new InvalidOperationException("industrial_move_requires_idle_equipment");
    }
    private void TickFacilityPlacement() {
        if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("facility_menu_interrupted");
        if(Game1.locationRequest!=null||Game1.fadeToBlack||!Game1.player.CanMove||Game1.player.UsingTool)return;
        if(Game1.currentLocation.NameOrUniqueName!=destination){Travel();return;}
        var location=Game1.currentLocation;
        int slot=Enumerable.Range(0,Game1.player.Items.Count).FirstOrDefault(i=>Game1.player.Items[i]?.QualifiedItemId==facilityItem,-1);
        var item=facilityMoving??(slot<0?null:Game1.player.Items[slot] as StardewValley.Object)??throw new InvalidOperationException("facility_inventory_changed");
        if(facilitySource is Point source&&!facilitySourceReached) {
            if(!location.objects.TryGetValue(source.ToVector2(),out var live)||!ReferenceEquals(live,item))throw new InvalidOperationException("industrial_move_source_changed");
            if(Current!.phase!="facility_source_walk"){Walk(Approach(source,true));Current.phase="facility_source_walk";}
            if(!AtWalkTarget){MonitorWalk();return;}
            StopWalk();Adjacent(source);CheckIndustrialMove(item);facilitySourceReached=true;
        }
        if(facilitySite==null) {
            var anchors=Exits(location).Select(e=>new FarmCell(e.X,e.Y)).ToList();
            foreach(var b in location.buildings)if(b.humanDoor.Value.X>=0)anchors.Add(new(b.tileX.Value+b.humanDoor.Value.X,b.tileY.Value+b.humanDoor.Value.Y+1));
            foreach(var entry in location.objects.Pairs.Where(e=>e.Value.bigCraftable.Value))if(TryApproach(entry.Key.ToPoint(),true) is {} stand)anchors.Add(new(stand.X,stand.Y));
            var grid=new List<LayoutCell>();for(int y=0;y<location.Map.Layers[0].LayerHeight;y++)for(int x=0;x<location.Map.Layers[0].LayerWidth;x++) {
                var tile=new Point(x,y);bool passable=Passable(location,tile);grid.Add(new(new(x,y),false,passable,false,false,false,false,0));
                if(PlacementProtected?.Invoke(destination,tile)==true&&passable)anchors.Add(new(x,y));
            }
            var start=new FarmCell(Game1.player.TilePoint.X,Game1.player.TilePoint.Y);
            var costs=FacilityCosts?.Invoke(location,item,grid);
            if(facilitySource.HasValue&&(costs==null||costs.Count==0))throw new InvalidOperationException("industrial_move_requires_configured_zone");
            if(facilitySource is Point existing&&(costs?.GetValueOrDefault(new(existing.X,existing.Y),100000)??100000)<100000) {
                Current!.effects.Add(new{kind="industrial_facility_already_grouped",item=facilityItem,x=existing.X,y=existing.Y});Finish("succeeded");return;
            }
            int IrrigationGain(LayoutCell cell) {
                if(!item.IsSprinkler())return 0;
                var probe=(StardewValley.Object)item.getOne();probe.TileLocation=new Vector2(cell.Tile.X,cell.Tile.Y);
                var covered=location.objects.Values.Where(o=>o.IsSprinkler()).SelectMany(o=>o.GetSprinklerTiles()).ToHashSet();
                return probe.GetSprinklerTiles().Count(at=>!covered.Contains(at)&&location.terrainFeatures.TryGetValue(at,out var feature)&&feature is StardewValley.TerrainFeatures.HoeDirt {crop:not null})*10;
            }
            foreach(var cell in grid.Where(c=>c.Passable&&c.Tile!=start&&(costs?.GetValueOrDefault(c.Tile,0)??0)<100000).OrderByDescending(IrrigationGain).ThenBy(c=>costs?.GetValueOrDefault(c.Tile,0)??0).ThenBy(c=>Math.Abs(c.Tile.X-start.X)+Math.Abs(c.Tile.Y-start.Y)).ThenBy(c=>c.Tile.Y).ThenBy(c=>c.Tile.X)) {
                var tile=new Point(cell.Tile.X,cell.Tile.Y);var vector=tile.ToVector2();
                if(anchors.Contains(cell.Tile)||PlacementProtected?.Invoke(destination,tile)==true||location.objects.ContainsKey(vector)||FacilityTerrainBlocked(location,vector,item)||location.doesTileHaveProperty(tile.X,tile.Y,"Action","Buildings")!=null||location.doesTileHaveProperty(tile.X,tile.Y,"TouchAction","Back")!=null||!item.canBePlacedHere(location,vector))continue;
                if(TryApproach(tile,true) is not {} stand||!FarmLayout.KeepsAccess(grid,start,anchors,new[]{cell.Tile},new[]{new FarmCell(stand.X,stand.Y)})||!TryWalk(stand))continue;
                facilitySite=tile;Current!.phase="facility_walk";break;
            }
            if(facilitySite==null)throw new InvalidOperationException("no_clear_facility_site_preserving_access");
        }
        if(!AtWalkTarget){MonitorWalk();return;}
        StopWalk();var selected=facilitySite.Value;var at=selected.ToVector2();Adjacent(selected);Face(selected);
        if(location.objects.ContainsKey(at)||FacilityTerrainBlocked(location,at,item)||PlacementProtected?.Invoke(destination,selected)==true||!item.canBePlacedHere(location,at))throw new InvalidOperationException("facility_site_changed");
        if(facilitySource is Point old) {
            MoveIndustrialFacility(location,item,old,selected);return;
        }
        ValidateConsumption?.Invoke(new Dictionary<Item,int>{{item,1}},facilityGoal,facilityItem);PlayerSelection.Set(Game1.player,slot);Game1.player.netItemStowed.Value=false;
        int before=Game1.player.Items.Where(i=>i?.QualifiedItemId==facilityItem).Sum(i=>i.Stack);
        if(!Utility.tryToPlaceItem(location,item,selected.X*64,selected.Y*64)||!location.objects.TryGetValue(at,out var placed)||placed.QualifiedItemId!=facilityItem||before-Game1.player.Items.Where(i=>i?.QualifiedItemId==facilityItem).Sum(i=>i.Stack)!=1)throw new InvalidOperationException("native_facility_placement_not_verified");
        FacilityPlaced?.Invoke(facilityGoal,location,selected);
        Current!.effects.Add(new{kind="native_facility_placed",item=facilityItem,location=destination,x=selected.X,y=selected.Y,consumed=1});Current.completed=1;Finish("succeeded");
    }
    private void MoveIndustrialFacility(GameLocation location,StardewValley.Object item,Point source,Point site) {
        var from=source.ToVector2();var to=site.ToVector2();
        if(StardewModdingAPI.Context.IsMultiplayer||!location.objects.TryGetValue(from,out var live)||!ReferenceEquals(live,item))throw new InvalidOperationException("industrial_move_source_changed");
        CheckIndustrialMove(item);
        var chest=item as StardewValley.Objects.Chest;
        var contents=chest?.GetItemsForPlayer().Select(i=>(Item:i,Stack:i?.Stack??0)).ToArray();
        // Re-key the same native object in one game-thread tick. A chest never
        // turns into an inventory item or drops its contents, colors or modData.
        location.objects.Remove(from);
        bool movedAndVerified=false;
        try {
            item.TileLocation=to;location.objects.Add(to,item);
            if(location.objects.ContainsKey(from)||!location.objects.TryGetValue(to,out var moved)||!ReferenceEquals(moved,item)||item.TileLocation!=to||
                contents!=null&&!contents.SequenceEqual(chest!.GetItemsForPlayer().Select(i=>(Item:i,Stack:i?.Stack??0))))throw new InvalidOperationException("industrial_move_not_verified");
            movedAndVerified=true;
        }finally{
            if(!movedAndVerified){
                if(location.objects.TryGetValue(to,out var moved)&&ReferenceEquals(moved,item))location.objects.Remove(to);
                item.TileLocation=from;location.objects.Add(from,item);
            }
        }
        FacilityPlaced?.Invoke("",location,site);
        Current!.effects.Add(new{kind="industrial_facility_relocated",item=facilityItem,from_x=source.X,from_y=source.Y,x=site.X,y=site.Y});
        Current.completed=1;Finish("succeeded");
    }
}
