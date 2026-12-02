using StardewValley;
using StardewValley.TerrainFeatures;
namespace Together;
public sealed partial class ModEntry {
    private FarmCell FarmHome(GameLocation l) {
        var home=l.buildings.FirstOrDefault(b=>b.buildingType.Value=="Farmhouse");
        return home==null?new(Game1.player.TilePoint.X,Game1.player.TilePoint.Y):new(home.tileX.Value+home.humanDoor.Value.X,home.tileY.Value+home.humanDoor.Value.Y+1);
    }
    private FarmDistrict District(GameLocation l) {
        if(!Data.Operating.Districts.TryGetValue(l.NameOrUniqueName,out var d))Data.Operating.Districts[l.NameOrUniqueName]=d=new();
        if(d.Field.Count==0)d.Field=FarmDistrict.LargestCluster(l.terrainFeatures.Pairs.Where(p=>p.Value is HoeDirt {crop:not null}).Select(p=>new FarmCell((int)p.Key.X,(int)p.Key.Y)),FarmHome(l));
        return d;
    }
    private List<LayoutCell> DistrictGrid(GameLocation l,List<LayoutCell> grid) {
        if(l.IsGreenhouse)return grid;
        var result=District(l).Constrain(grid,FarmHome(l));
        if(l==Game1.getFarm()&&Data.Maintenance.StagedDevelopment)result=result.Select(c=>c with{Plantable=c.Plantable&&Data.Maintenance.Zones.Any(z=>z.Kind=="crop"&&z.Contains(c.Tile))}).ToList();
        return result;
    }
    private IReadOnlySet<FarmCell> ConstructionReservations(GameLocation l,IReadOnlyList<LayoutCell> grid) {
        if(l!=Game1.getFarm())return new HashSet<FarmCell>();
        var anchors=PlayerExecutor.Exits(l).Select(e=>new FarmCell(e.X,e.Y)).ToList();
        foreach(var b in l.buildings)if(b.humanDoor.Value.X>=0)anchors.Add(new(b.tileX.Value+b.humanDoor.Value.X,b.tileY.Value+b.humanDoor.Value.Y+1));
        foreach(var o in l.objects.Pairs.Where(o=>o.Value.bigCraftable.Value)) {
            var tile=new FarmCell((int)o.Key.X,(int)o.Key.Y);
            anchors.AddRange(new[]{new FarmCell(tile.X-1,tile.Y),new(tile.X+1,tile.Y),new(tile.X,tile.Y-1),new(tile.X,tile.Y+1)}.Where(p=>grid.Any(c=>c.Tile==p&&c.Passable)).Take(1));
        }
        var footprints=l.buildings.Select(b=>new FarmFootprint(b.tileX.Value,b.tileY.Value,b.tilesWide.Value,b.tilesHigh.Value,b.buildingType.Value=="Farmhouse")).ToArray();
        var protectedTiles=grid.Where(c=>IsPlacementProtected(l.NameOrUniqueName,new(c.Tile.X,c.Tile.Y))||Data.Maintenance.Zones.Any(z=>z.Kind=="crop"&&z.Contains(c.Tile))).Select(c=>c.Tile);
        return FarmZoning.ConstructionReserve(grid,footprints,FarmHome(l),anchors,District(l).Field,protectedTiles);
    }
}
