using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Objects;

namespace Together;
public sealed partial class PlayerExecutor {
    private Building? managedBuilding;
    private CarpenterMenu? managementMenu;
    private string buildingMode="";
    private Point buildingDestination;
    private JsonElement buildingArgs;
    private bool buildingCommitSent;
    private GameLocation? managedInterior;
    internal static object ReadBuildings()=>Game1.getFarm().buildings.Select(b=>new{
        type=b.buildingType.Value,x=b.tileX.Value,y=b.tileY.Value,width=b.tilesWide.Value,height=b.tilesHigh.Value,
        interior=b.GetIndoors()?.NameOrUniqueName,construction=b.isUnderConstruction(),skin=b.skinId.Value,
        paintable=b.CanBePainted(),paint_regions=BuildingPaintRegions(b),reskinnable=b.CanBeReskinned(true),
        animal_door=b.GetData()?.AnimalDoor.Width>0?(object)new{open=b.animalDoorOpen.Value,x=b.tileX.Value+b.animalDoor.X,y=b.tileY.Value+b.animalDoor.Y}:null,
        animals=b.GetIndoors() is AnimalHouse h?h.animalsThatLiveHere.ToArray():Array.Empty<long>(),
        demolition_blocked=DemolitionContents(b),
        skins=b.GetData()?.Skins?.Where(s=>!s.ShowAsSeparateConstructionEntry&&GameStateQuery.CheckConditions(s.Condition,b.GetParentLocation())).Select(s=>new{s.Id,s.Name})
    }).ToArray();
    private static object[] BuildingPaintRegions(Building b) {
        var data=DataLoader.PaintData(Game1.content);string? key=b.GetPaintDataKey(data);if(key==null||!data.TryGetValue(key,out var raw))return Array.Empty<object>();
        var fields=raw.Replace("\n","").Replace("\t","").Split('/');var result=new List<object>();
        for(int i=0;i+1<fields.Length;i+=2) {
            var range=fields[i+1].Split(' ',StringSplitOptions.RemoveEmptyEntries);int low=-100,high=100;
            if(range.Length>=2&&int.TryParse(range[0],out int a)&&int.TryParse(range[1],out int z)){low=a;high=z;}
            result.Add(new{region=i/2,id=fields[i],min_lightness=low,max_lightness=high});
        }
        return result.ToArray();
    }
    private static string? DemolitionContents(Building b) {
        var l=b.GetIndoors();
        if(b.isUnderConstruction()||b.daysUntilUpgrade.Value>0)return "under_construction";
        if(l is Cabin or FarmHouse)return "inhabited_home";
        if(l is AnimalHouse h&&h.animalsThatLiveHere.Count>0)return "animal_home";
        if(l!=null&&(l.farmers.Any()||l.characters.Any()||l.objects.Count()>0||l.furniture.Count>0||l.terrainFeatures.Count()>0||l.debris.Count>0))return "interior_not_empty";
        if(b.buildingChests.Any(c=>c.Items.Any(i=>i!=null)))return "building_storage_not_empty";
        if(b.buildingType.Value=="Silo"&&Game1.getFarm().piecesOfHay.Value>0)return "stored_hay";
        return null;
    }
    private void StartBuildingManagement(JsonElement args) {
        if(Game1.activeClickableMenu is not CarpenterMenu {onFarm:false,readOnly:false} menu)throw new InvalidOperationException("native_carpenter_selection_menu_required");
        managedBuilding=null;managementMenu=menu;buildingArgs=args.Clone();buildingCommitSent=false;
        int x=AgentToolRegistry.Number(args,"x",-1),y=AgentToolRegistry.Number(args,"y",-1);
        managedBuilding=menu.TargetLocation.buildings.FirstOrDefault(b=>b.tileX.Value==x&&b.tileY.Value==y&&b.buildingType.Value==AgentToolRegistry.Text(args,"type"))??throw new InvalidOperationException("observed_exact_building_required");
        var b=managedBuilding;managedInterior=b.GetIndoors();buildingMode=AgentToolRegistry.Text(args,"mode");
        if(b.isUnderConstruction()||b.daysUntilUpgrade.Value>0)throw new InvalidOperationException("building_under_construction");
        if(buildingMode=="demolish") {
            if(AgentToolRegistry.Text(args,"confirm")!=$"demolish:{b.buildingType.Value}:{x},{y}")throw new InvalidOperationException("explicit_exact_demolition_confirmation_required");
            if(DemolitionContents(b) is {} reason)throw new InvalidOperationException("demolition_refused:"+reason);
            if(!menu.CanDemolishThis(b))throw new InvalidOperationException("native_demolition_forbidden");
        }else if(buildingMode=="move") {
            buildingDestination=new(AgentToolRegistry.Number(args,"to_x",-1),AgentToolRegistry.Number(args,"to_y",-1));
            if(buildingDestination==new Point(x,y)){Current!.completed=0;Finish("succeeded");return;}
            CheckBuildingDestination(false);
        }else if(buildingMode is "paint" or "skin") {
            if(!menu.HasPermissionsToPaint(b))throw new InvalidOperationException("native_building_appearance_permission_denied");
            if(buildingMode=="paint"&&!b.CanBePainted()||buildingMode=="skin"&&!b.CanBeReskinned(true))throw new InvalidOperationException("building_appearance_not_available");
        }else throw new InvalidOperationException("unknown_building_management_mode");
        var button=buildingMode switch {"move"=>menu.moveButton,"demolish"=>menu.demolishButton,_=>menu.paintButton};
        if(!button.visible)throw new InvalidOperationException("native_building_management_button_unavailable");
        NativeMenuInput.ClickMenu(menu,button.bounds);Current!.phase="building_management_view";
    }
    private void CheckBuildingDestination(bool moving) {
        var b=managedBuilding!;var l=managementMenu!.TargetLocation;var at=buildingDestination;
        if(ConstructionSiteAllowed?.Invoke(l,b.buildingType.Value,at,b.tilesWide.Value,b.tilesHigh.Value)==false)throw new InvalidOperationException("building_destination_outside_planned_zone");
        // Keep native placement authoritative, but reject crops, roads and reservations before a commit.
        int w=l.Map.Layers[0].LayerWidth,h=l.Map.Layers[0].LayerHeight;
        var grid=new List<LayoutCell>();for(int y=0;y<h;y++)for(int x=0;x<w;x++)grid.Add(new(new(x,y),false,Passable(l,new(x,y)),false,false,false,false,0));
        var reserved=ConstructionReservations?.Invoke(l,grid);
        for(int y=at.Y;y<at.Y+b.tilesHigh.Value;y++)for(int x=at.X;x<at.X+b.tilesWide.Value;x++) {
            var tile=new Vector2(x,y);
            bool own=b.occupiesTile(tile);
            if(!l.isTileOnMap(x,y)||l.objects.ContainsKey(tile)||l.terrainFeatures.ContainsKey(tile)||reserved?.Contains(new(x,y))==true&&!own||l.buildings.Any(other=>other!=b&&other.occupiesTile(tile)))throw new InvalidOperationException("building_destination_not_clear");
        }
        for(int y=at.Y+b.tilesHigh.Value;y<at.Y+b.tilesHigh.Value+3;y++)for(int x=at.X-1;x<at.X+b.tilesWide.Value+1;x++)
            if(!Passable(l,new(x,y))&&!b.occupiesTile(new Vector2(x,y)))throw new InvalidOperationException("building_destination_apron_not_clear");
        if(moving&&!b.isMoving)throw new InvalidOperationException("native_move_selection_lost");
    }
    private void TickBuildingManagement() {
        var menu=managementMenu!;var b=managedBuilding!;
        if(Game1.IsFading()||Game1.locationRequest!=null)return;
        if(Current!.phase=="building_management_cleanup") {
            if(Game1.activeClickableMenu==null){Finish("succeeded");return;}
            if(Game1.activeClickableMenu!=menu)throw new InvalidOperationException("building_result_menu_changed");
            if(menu.freeze)return;
            if(menu.onFarm){menu.receiveKeyPress(Microsoft.Xna.Framework.Input.Keys.Escape);return;}
            if(menu.readyToClose())menu.exitThisMenu();return;
        }
        if(Game1.activeClickableMenu!=menu)throw new InvalidOperationException("building_management_menu_changed");
        if(buildingCommitSent) {
            bool verified=buildingMode=="demolish"?!menu.TargetLocation.buildings.Contains(b):b.tileX.Value==buildingDestination.X&&b.tileY.Value==buildingDestination.Y&&!b.isMoving&&b.GetIndoors()==managedInterior;
            if(!verified){if((DateTime.UtcNow-nextInteraction).TotalSeconds>8)throw new InvalidOperationException("native_building_commit_not_verified_do_not_replay");return;}
            Current.effects.Add(new{kind="native_building_"+buildingMode,type=b.buildingType.Value,x=b.tileX.Value,y=b.tileY.Value,interior=b.GetIndoors()?.NameOrUniqueName});Current.completed=1;Current.phase="building_management_cleanup";return;
        }
        if(!menu.onFarm||menu.freeze||Game1.currentLocation!=menu.TargetLocation)return;
        var child=menu.GetChildMenu();
        if(child!=null) {
            ApplyBuildingAppearance(child,b);Current.completed=1;Current.phase="building_management_cleanup";return;
        }
        if(!menu.TargetLocation.buildings.Contains(b))throw new InvalidOperationException("building_target_changed");
        Point tile=Current.phase=="building_move_selected"?buildingDestination:new(b.tileX.Value,b.tileY.Value);
        int sx=tile.X*64+32-Game1.viewport.X,sy=tile.Y*64+32-Game1.viewport.Y;
        if(sx<128||sx>Game1.viewport.Width-192||sy<128||sy>Game1.viewport.Height-192){Game1.panScreen(sx<128?-16:sx>Game1.viewport.Width-192?16:0,sy<128?-16:sy>Game1.viewport.Height-192?16:0);return;}
        if(buildingMode=="move"&&Current.phase!="building_move_selected") {
            NativeMenuInput.ClickWorld(menu,tile);if(!b.isMoving)throw new InvalidOperationException("native_building_move_selection_rejected");Current.phase="building_move_selected";return;
        }
        if(buildingMode=="move")CheckBuildingDestination(true);
        if(buildingMode=="demolish"&&DemolitionContents(b) is {} blocked)throw new InvalidOperationException("demolition_refused:"+blocked);
        if(buildingMode is "paint" or "skin"){NativeMenuInput.ClickWorld(menu,tile);if(menu.GetChildMenu()==null)throw new InvalidOperationException("native_building_appearance_rejected");return;}
        buildingCommitSent=true;nextInteraction=DateTime.UtcNow;string command=Current.command_id;
        // The native demolition handler captures the exact building before requesting its witnessed lock.
        // Do not acquire that non-reentrant lock a second time.
        NativeMenuInput.ClickWorld(menu,tile);
    }
    private void ApplyBuildingAppearance(IClickableMenu child,Building b) {
        if(buildingMode=="skin"&&child is BuildingPaintMenu paint) {
            if(!paint.appearanceButton.visible)throw new InvalidOperationException("native_skin_button_unavailable");
            NativeMenuInput.ClickMenu(paint,paint.appearanceButton.bounds);child=paint.GetChildMenu()??throw new InvalidOperationException("native_skin_menu_not_open");
        }
        if(buildingMode=="skin"&&child is BuildingSkinMenu skin&&skin.Building==b) {
            string id=AgentToolRegistry.Text(buildingArgs,"skin");var entry=skin.Skins.FirstOrDefault(s=>(s.Id??"")==id)??throw new InvalidOperationException("observed_available_skin_required");
            skin.SetSkin(entry);if((b.skinId.Value??"")!=id)throw new InvalidOperationException("native_skin_not_verified");NativeMenuInput.ClickMenu(skin,skin.OkButton.bounds);
            if(menuParentPaint(managementMenu!) is {} parent)NativeMenuInput.ClickMenu(parent,parent.okButton.bounds);
            Current!.effects.Add(new{kind="native_building_skin",skin=id});return;
        }
        if(buildingMode=="paint"&&child is BuildingPaintMenu p&&p.building==b) {
            int region=AgentToolRegistry.Number(buildingArgs,"region",-1),hue=AgentToolRegistry.Number(buildingArgs,"hue",-1),sat=AgentToolRegistry.Number(buildingArgs,"saturation",-1),light=AgentToolRegistry.Number(buildingArgs,"lightness",-101);
            if(region<0||region>=p.regions.Count||hue is <0 or >360||sat is <0 or >75||light<p.regions[region].MinBrightness||light>p.regions[region].MaxBrightness)throw new InvalidOperationException("paint_values_outside_native_range");
            p.SetRegion(region);var sliders=p.colorSliderPanel;sliders.hueSlider.SetValue(hue==360?359:hue+1);sliders.hueSlider.SetValue(hue);sliders.saturationSlider.SetValue(sat);sliders.lightnessSlider.SetValue(light);
            // The sliders invoke native ApplyColors; verify its actual backing color fields.
            var c=b.netBuildingPaintColor.Value;int[] values=region switch{0=>new[]{c.Color1Hue.Value,c.Color1Saturation.Value,c.Color1Lightness.Value},1=>new[]{c.Color2Hue.Value,c.Color2Saturation.Value,c.Color2Lightness.Value},_=>new[]{c.Color3Hue.Value,c.Color3Saturation.Value,c.Color3Lightness.Value}};
            if(!values.SequenceEqual(new[]{hue,sat,light}))throw new InvalidOperationException("native_building_paint_not_verified");
            NativeMenuInput.ClickMenu(p,p.okButton.bounds);Current!.effects.Add(new{kind="native_building_painted",region,hue,saturation=sat,lightness=light});return;
        }
        throw new InvalidOperationException("unexpected_native_building_appearance_menu");
    }
    private static BuildingPaintMenu? menuParentPaint(CarpenterMenu menu)=>menu.GetChildMenu() as BuildingPaintMenu;
}
