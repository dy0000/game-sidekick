using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Menus;
using StardewValley.GameData.Buildings;
using StardewValley.TerrainFeatures;

namespace Together;
internal static partial class BuildingPlanning {
    // Read-only preview for clearing a planned ranch footprint before visiting
    // Robin. The live carpenter menu still validates the final placement.
    internal static object? RanchClearance(GameLocation farm,string id,BuildingData blueprint,FarmZone zone,FarmCell home,Func<GameLocation,IReadOnlyList<LayoutCell>,IReadOnlySet<FarmCell>> reservations) {
        int w=blueprint.Size.X,h=blueprint.Size.Y;
        if(w<1||h<1)return null;
        var cells=new List<LayoutCell>();
        for(int y=0;y<farm.Map.Layers[0].LayerHeight;y++)for(int x=0;x<farm.Map.Layers[0].LayerWidth;x++)cells.Add(new(new(x,y),false,PlayerExecutor.Passable(farm,new(x,y)),false,false,false,false,0));
        var access=FarmLayout.WalkDistances(cells,home);var reserved=reservations(farm,cells);
        var candidates=new List<(FarmCell Site,int Cost,int Distance,int Clear)>();
        for(int y=zone.Y+1;y+h+2<zone.Y+zone.Height;y++)for(int x=zone.X+1;x+w<zone.X+zone.Width;x++) {
            var site=new FarmCell(x,y);int cost=0,count=0,distance=int.MaxValue;bool valid=true;
            for(int py=y;py<y+h+3&&valid;py++)for(int px=x-1;px<=x+w&&valid;px++) {
                bool footprint=py<y+h&&px>=x&&px<x+w;
                var tile=new FarmCell(px,py);var point=new Point(px,py);var at=point.ToVector2();
                if(!PlayerExecutor.StaticMapPassable(farm,point)||(footprint&&reserved.Contains(tile))||farm.buildings.Any(b=>b.occupiesTile(at))||farm.resourceClumps.Any(c=>c.occupiesTile(px,py))){valid=false;break;}
                if(footprint) {
                    string flag=farm.doesTileHavePropertyNoNull(px,py,"Buildable","Back");
                    if(flag.Equals("f",StringComparison.OrdinalIgnoreCase)||!farm.HasMapPropertyWithValue("LooserBuildRestrictions")&&!flag.Equals("t",StringComparison.OrdinalIgnoreCase)&&!flag.Equals("true",StringComparison.OrdinalIgnoreCase)&&farm.doesTileHaveProperty(px,py,"Diggable","Back")==null){valid=false;break;}
                }
                if(farm.objects.TryGetValue(at,out var obj)) {
                    if(obj.bigCraftable.Value||obj.questItem.Value||obj.HasBeenInInventory||!(obj.IsWeeds()||obj.IsTwig()||obj.BaseName=="Stone")){valid=false;break;}
                    cost+=3;count++;
                }
                if(farm.terrainFeatures.TryGetValue(at,out var terrain))switch(terrain) {
                    case Tree t when zone.AllowTrees&&!t.tapped.Value:cost+=t.growthStage.Value>=5?12:4;count++;break;
                    case Grass:cost++;count++;break;
                    case Flooring when !footprint:break;
                    default:valid=false;break;
                }
                if(px==x-1||px==x+w||py==y+h+2)distance=Math.Min(distance,access.GetValueOrDefault(tile,int.MaxValue));
            }
            if(valid&&distance<int.MaxValue)candidates.Add((site,cost,distance,count));
        }
        if(candidates.Count==0)return null;
        var best=candidates.OrderBy(c=>c.Cost*4+c.Distance).ThenBy(c=>c.Site.Y).ThenBy(c=>c.Site.X).First();
        return new{blueprint=id,x=best.Site.X,y=best.Site.Y,obstacles=best.Clear,
            cleanup=new{scopes=new[]{"zone:"+zone.Id,"roads","courtyard"},remove_trees=true,bounds=new{x=best.Site.X-1,y=best.Site.Y,width=w+2,height=h+3}},
            note="这是可达的备地预览，包含建筑净空和门前三格；不要扩大到牧草或保留林。正式建造仍用罗宾原生菜单确认。"};
    }
    // Native 1.6 isBuildable reads Back properties from Game1.currentLocation,
    // even when called on a different location. Preview runs at Robin's counter.
    // Use the target's native collision APIs and map properties there; commit on
    // the farm still calls the original native method and native buildStructure.
    // The host preview excludes native farmer collisions and checks farmers in Clear.
    private static bool Buildable(GameLocation location,Vector2 tile,bool passableOnly=false,bool ignoreFarmers=false) {
        if(passableOnly||Game1.currentLocation==location&&!ignoreFarmers)return location.isBuildable(tile,passableOnly);
        var rect=location.GetBuildableRectangle();
        if(rect!=Rectangle.Empty&&!rect.Contains((int)tile.X,(int)tile.Y))return false;
        if(location.getBuildingAt(tile) is {} building&&!building.isMoving)return false;
        var collision=ignoreFarmers?CollisionMask.All&~CollisionMask.Farmers:CollisionMask.All;
        if(!location.CanItemBePlacedHere(tile,false,collision,~CollisionMask.Objects,true))return false;
        string flag=location.doesTileHavePropertyNoNull((int)tile.X,(int)tile.Y,"Buildable","Back");
        if(flag.Equals("f",StringComparison.OrdinalIgnoreCase))return false;
        return location.HasMapPropertyWithValue("LooserBuildRestrictions")||flag.Equals("t",StringComparison.OrdinalIgnoreCase)||flag.Equals("true",StringComparison.OrdinalIgnoreCase)||location.doesTileHaveProperty((int)tile.X,(int)tile.Y,"Diggable","Back")!=null;
    }
    public static List<Point> Sites(CarpenterMenu menu,CarpenterMenu.BlueprintEntry blueprint,Func<GameLocation,IReadOnlyList<LayoutCell>,IReadOnlySet<FarmCell>>? reservations=null,int limit=3,Func<GameLocation,string,Point,int,int,bool>? allowed=null,Point? preferred=null) {
        var l=menu.TargetLocation;
        int Preference(Point at)=>preferred is {} p?Math.Abs(at.X-p.X)+Math.Abs(at.Y-p.Y):0;
        if(blueprint.IsUpgrade)return l.buildings.Where(b=>b.buildingType.Value==blueprint.UpgradeFrom&&!b.isUnderConstruction()&&b.daysUntilUpgrade.Value==0)
            .Select(b=>new Point(b.tileX.Value,b.tileY.Value)).Where(at=>!preferred.HasValue||allowed?.Invoke(l,blueprint.Id,at,blueprint.TilesWide,blueprint.TilesHigh)!=false)
            .OrderBy(Preference).Take(limit).ToList();
        var anchors=PlayerExecutor.Exits(l).Select(e=>new FarmCell(e.X,e.Y)).ToList();
        FarmCell? homeAnchor=null;
        foreach(var b in l.buildings)if(b.humanDoor.Value.X>=0) {
            var front=new FarmCell(b.tileX.Value+b.humanDoor.Value.X,b.tileY.Value+Math.Max(b.humanDoor.Value.Y+1,b.tilesHigh.Value));
            anchors.Add(front);
            if(b.buildingType.Value=="Farmhouse")homeAnchor=front;
        }
        foreach(var o in l.objects.Pairs.Where(o=>o.Value.bigCraftable.Value)) {
            var around=new[]{new Point((int)o.Key.X+1,(int)o.Key.Y),new Point((int)o.Key.X-1,(int)o.Key.Y),new Point((int)o.Key.X,(int)o.Key.Y+1),new Point((int)o.Key.X,(int)o.Key.Y-1)};
            foreach(var p in around)if(PlayerExecutor.Passable(l,p)){anchors.Add(new(p.X,p.Y));break;}
        }
        int w=l.Map.Layers[0].LayerWidth,h=l.Map.Layers[0].LayerHeight;
        var grid=new List<LayoutCell>();for(int y=0;y<h;y++)for(int x=0;x<w;x++)grid.Add(new(new(x,y),false,PlayerExecutor.Passable(l,new(x,y)),false,false,false,false,0));
        var full=reservations?.Invoke(l,grid);
        // Selection and commit use the same protected land. A missing site means
        // clear/replan first, never silently discard fields, roads or reserves.
        var minimal=MinimalReservation(l,grid);
        var levels=new List<(string Name,IReadOnlySet<FarmCell>? Set)>();
        levels.Add(("full",full));
        var start=homeAnchor is {} hAnchor&&grid.Any(c=>c.Tile==hAnchor&&c.Passable)
            ?hAnchor:anchors.FirstOrDefault(a=>grid.Any(c=>c.Tile==a&&c.Passable));
        if(!grid.Any(c=>c.Tile==start&&c.Passable)) {
            throw new InvalidOperationException("building_site_no_passable_start_anchor:anchors="+string.Join("|",anchors.Select(a=>a.X+","+a.Y))+":exits="+PlayerExecutor.Exits(l).Count());
        }
        var candidates=new List<Point>();string levelUsed="none";
        foreach(var level in levels) {
            var tryCandidates=new List<Point>();
            for(int y=1;y<h-blueprint.TilesHigh-1;y++)for(int x=1;x<w-blueprint.TilesWide-1;x++) {
                var at=new Point(x,y);if(allowed?.Invoke(l,blueprint.Id,at,blueprint.TilesWide,blueprint.TilesHigh)==false||!Clear(l,blueprint,at,level.Set))continue;tryCandidates.Add(at);
            }
            if(tryCandidates.Count>0){candidates=tryCandidates;levelUsed=level.Name;break;}
        }
        if(candidates.Count==0) {
            // 只报"没有候选"无法判断卡在哪一项；这里给出失败原因分布，
            // 便于区分"地图不可建"与"只是被杂草树桩占着可以清出来"。
            var why=new Dictionary<string,int>();
            for(int y=1;y<h-blueprint.TilesHigh-1;y++)for(int x=1;x<w-blueprint.TilesWide-1;x++) {
                var reason=BlockReason(l,blueprint,new Point(x,y));
                if(reason!=null)why[reason]=why.GetValueOrDefault(reason)+1;
            }
            // 抽样确认 isBuildable 的真实返回值：区分"地块本身不可建"与"被占位物挡住"。
            int sampleOn=0,sampleBuild=0,sampleBuildPass=0;
            for(int y=1;y<h-1;y+=4)for(int x=1;x<w-1;x+=4) {
                sampleOn++;
                var v=new Vector2(x,y);
                if(Buildable(l,v))sampleBuild++;
                if(Buildable(l,v,true))sampleBuildPass++;
            }
            throw new InvalidOperationException("building_site_no_clear_candidate:blueprint="+blueprint.Id+":size="+blueprint.TilesWide+"x"+blueprint.TilesHigh+":full="+(full?.Count??0)+":minimal="+minimal.Count+":map="+w+"x"+h
                +":why="+string.Join(",",why.OrderByDescending(p=>p.Value).Take(6).Select(p=>p.Key+"="+p.Value))
                +":sample="+sampleBuild+"/"+sampleOn+":sample_passable="+sampleBuildPass+"/"+sampleOn
                +":farmers="+l.farmers.Count+":layer0="+(l.Map?.Layers.Count>0?l.Map.Layers[0].LayerWidth+"x"+l.Map.Layers[0].LayerHeight:"none"));
        }
        var result=new List<Point>();
        foreach(var at in candidates.OrderBy(Preference).ThenBy(p=>Math.Abs(p.X-start.X)+Math.Abs(p.Y-start.Y)).ThenBy(p=>p.Y).ThenBy(p=>p.X)) {
            var blocked=Enumerable.Range(at.Y,blueprint.TilesHigh).SelectMany(y=>Enumerable.Range(at.X,blueprint.TilesWide).Select(x=>new FarmCell(x,y)));
            var access=new List<FarmCell>();var door=blueprint.Data.HumanDoor;if(door.X>=0)access.Add(new(at.X+door.X,at.Y+Math.Max(door.Y+1,blueprint.TilesHigh)));
            var animal=blueprint.Data.AnimalDoor;if(animal.Width>0&&animal.Height>0)access.Add(new(at.X+animal.X,at.Y+Math.Max(animal.Bottom,blueprint.TilesHigh)));
            if(!FarmLayout.KeepsAccess(grid,start,anchors,blocked,access))continue;
            result.Add(at);if(result.Count>=limit)break;
        }
        if(result.Count==0) {
            throw new InvalidOperationException("building_site_all_candidates_break_access:candidates="+candidates.Count+":blueprint="+blueprint.Id+":anchors="+anchors.Count+":level="+levelUsed);
        }
        return result;
    }
    // 失败归因：区分"地图本身不能建"和"可以清出来的临时阻挡"。
    private static string? BlockReason(GameLocation l,CarpenterMenu.BlueprintEntry b,Point at) {
        for(int y=0;y<b.TilesHigh;y++)for(int x=0;x<b.TilesWide;x++) {
            var p=new Point(at.X+x,at.Y+y);var v=p.ToVector2();
            if(!l.isTileOnMap(p.X,p.Y))return "off_map";
            if(!Buildable(l,v))return "not_buildable";
            if(l.objects.TryGetValue(v,out var obj))return obj.IsWeeds()?"weeds":obj.IsTwig()?"twig":obj.BaseName=="Stone"?"stone":"object";
            if(l.terrainFeatures.TryGetValue(v,out var tf))return tf is StardewValley.TerrainFeatures.Grass?"grass":tf is StardewValley.TerrainFeatures.Tree?"tree":tf is StardewValley.TerrainFeatures.HoeDirt?"hoedirt":"terrain";
            if(l.farmers.Any(f=>f.GetBoundingBox().Intersects(new Rectangle(p.X*64,p.Y*64,64,64))))return "farmer_standing";
        }
        return null;
    }
    private static IEnumerable<(FarmCell Tile,bool PassableOnly)> SiteClearance(BuildingData data,Point at)=>
        SiteClearanceTiles(new(at.X,at.Y),data.Size.X,data.Size.Y,(data.AdditionalPlacementTiles??new()).Select(extra=>
            (extra.TileArea.X,extra.TileArea.Y,extra.TileArea.Width,extra.TileArea.Height,extra.OnlyNeedsToBePassable)));

    public static IEnumerable<Point> SiteClearanceTiles(BuildingData data,Point at)=>
        SiteClearance(data,at).Select(t=>new Point(t.Tile.X,t.Tile.Y));

    public static bool Clear(GameLocation l,CarpenterMenu.BlueprintEntry b,Point at,IReadOnlySet<FarmCell>? reserved=null)=>
        Clear(l,b.Data,at,reserved);

    public static bool Clear(GameLocation l,BuildingData data,Point at,IReadOnlySet<FarmCell>? reserved=null,Farmer? ignoreFarmer=null) {
        foreach(var (p,passableOnly) in SiteClearance(data,at)) {
            var v=new Vector2(p.X,p.Y);
            if(!passableOnly&&reserved?.Contains(p)==true||!l.isTileOnMap(p.X,p.Y)||!Buildable(l,v,passableOnly,ignoreFarmer!=null)||
                l.objects.ContainsKey(v)||l.terrainFeatures.TryGetValue(v,out var terrain)&&!(passableOnly&&terrain is Flooring)||
                l.farmers.Any(f=>f!=ignoreFarmer&&f.GetBoundingBox().Intersects(new Rectangle(p.X*64,p.Y*64,64,64))))return false;
        }
        var door=data.HumanDoor;if(door.X<0)return true;
        var front=new Vector2(at.X+door.X,at.Y+Math.Max(door.Y+1,data.Size.Y));
        return l.isBuildable(front,true)||l.isPath(front);
    }

    // 最小保留：建筑占地（含 1 格外扩，保证门与通道）与出口内侧相邻格。
    // 只保护"不能动"的部分，不把整条服务道路算作禁建区。
    private static HashSet<FarmCell> MinimalReservation(GameLocation l,IReadOnlyList<LayoutCell> grid) {
        var set=new HashSet<FarmCell>();
        foreach(var b in l.buildings) {
            for(int y=b.tileY.Value-1;y<=b.tileY.Value+b.tilesHigh.Value;y++)
                for(int x=b.tileX.Value-1;x<=b.tileX.Value+b.tilesWide.Value;x++)set.Add(new FarmCell(x,y));
        }
        foreach(var e in PlayerExecutor.Exits(l)) {
            set.Add(new FarmCell(e.X,e.Y));
            foreach(var n in new[]{new FarmCell(e.X+1,e.Y),new(e.X-1,e.Y),new(e.X,e.Y+1),new(e.X,e.Y-1)})set.Add(n);
        }
        return set;
    }
}
