using Microsoft.Xna.Framework;
using System.Text.Json;
using StardewValley;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;

namespace Together;
public sealed partial class ModEntry {
    // Explicit installation setting binds this one-time adoption to one save.
    // Other farmers retain their own policies and zones.
    private void AdoptFarmDevelopment() {
        if(Settings.StagedFarmSaveId!=Game1.uniqueIDForThisGame.ToString()||Data.Maintenance.DevelopmentVersion>=1)return;
        var farm=Game1.getFarm();var home=FarmHome(farm);
        int w=farm.Map.Layers[0].LayerWidth,h=farm.Map.Layers[0].LayerHeight;
        if(Data.Maintenance.Zones.Count==0) {
            int split=w/2,top=Math.Max(8,home.Y+5),bottom=h-6;
            int cropX=Math.Max(split,home.X-18);
            int cropY=District(farm).Field.Count>0?Math.Min(top,District(farm).Field.Min(t=>t.Y)-1):top;
            var zones=new List<FarmZone>{
                new(){Id="staged-crops",Kind="crop",X=cropX,Y=cropY,Width=Math.Min(24,w-cropX-6),Height=Math.Min(32,h-16-cropY),AllowTrees=true},
                new(){Id="staged-ranch",Kind="production",X=8,Y=top,Width=split-16,Height=Math.Min(21,bottom-top-16),AllowTrees=true},
                new(){Id="staged-pasture",Kind="pasture",X=8,Y=top+Math.Min(21,bottom-top-16)+1,Width=split-16,Height=8},
                new(){Id="staged-woodland",Kind="woodland",X=8,Y=bottom-6,Width=split-16,Height=6},
                new(){Id="staged-processing",Kind="production",X=split-6,Y=top,Width=cropX-split+4,Height=Math.Min(21,bottom-top-16),AllowTrees=true},
                new(){Id="staged-endgame",Kind="production",X=split-6,Y=h-16,Width=w-split,Height=14,AllowTrees=true}
            };
            if(zones.Any(z=>z.Width<1||z.Height<1||z.Y+z.Height>h)||zones.Any(a=>zones.Any(b=>a!=b&&FarmCleanupRules.Overlap(a,b)))) {
                Data.Autoplay.Record("farm_development_blocked","map_requires_explicit_zones");return;
            }
            // Preserve established planting even when it lies outside the new schematic.
            if(District(farm).Field.Any(t=>zones.Any(z=>z.Contains(t)&&z.Kind!="crop"))) {
                Data.Autoplay.Record("farm_development_blocked","existing_field_requires_explicit_zones");return;
            }
            Data.Maintenance.Zones=zones;
        }
        if(!Data.Maintenance.Zones.Any(z=>z.Kind=="crop")||!Data.Maintenance.Zones.Any(z=>z.Id=="staged-ranch"&&z.Kind=="production")) {
            Data.Autoplay.Record("farm_development_blocked","existing_zones_require_explicit_ranch_and_crop");return;
        }
        Data.Maintenance.StagedDevelopment=true;Data.Maintenance.DevelopmentVersion=1;
        Data.Business.KeepGold=Math.Max(10000,Data.Business.KeepGold);
        Data.FarmInvestment.KeepGold=Math.Max(10000,Data.FarmInvestment.KeepGold);
        Data.Operating.Production.Reason="已解除旧暂停养殖要求；按清理、筒仓饲料、鸡舍牛棚、首批动物和每日照料分阶段发展，优先现金和全收集。";
        // Merge only: don't reset SubmittedDay or replay today's already queued chores.
        foreach(string task in new[]{"feed","pet","animal_collect","milk","shear"})Data.Autoplay.Routine.Assignments.TryAdd(task,"player");
        Data.Autoplay.Routine.Enabled=true;
        DevelopmentAccessOrder();
        Data.Autoplay.Record("farm_development_adopted",AgentJson.Encode(new{version=1,zones=Data.Maintenance.Zones,keep_gold=Data.Business.KeepGold,development_working_cash=5000,routine=Data.Autoplay.Routine.Assignments}));
    }
    private int DevelopmentReserve(bool capital)=>Data.Maintenance.StagedDevelopment?Math.Max(10000,Data.Business.KeepGold)+(capital?5000:0):0;
    private FarmCleanupOrder DevelopmentAccessOrder() {
        var order=Data.Maintenance.Orders.FirstOrDefault(o=>o.Id=="policy-staged-access-v1");
        if(order!=null)return order;
        order=new(){Id="policy-staged-access-v1",Scopes=new(){"roads","courtyard"},Recurring=true,Until=1800,Day=Game1.Date.TotalDays};
        Data.Maintenance.Orders.Add(order);return order;
    }
    private string PrepareDailyDevelopmentAccess(List<AgentTaskSpec> tasks) {
        if(!Data.Maintenance.StagedDevelopment||!Data.Maintenance.Enabled||!Data.Business.Enabled)return "";
        var order=DevelopmentAccessOrder();FarmCleanupRules.NewDay(order,Game1.Date.TotalDays);
        if(order.Status=="paused"||order.Status=="complete"&&order.RetryAt>BusinessMinute||!CleanupTargets().Any(t=>CleanupScopeMatches(order,t)))return "";
        if(Data.Autoplay.Schedule.Tasks.FirstOrDefault(t=>t.spec.id==order.TaskId&&!t.Terminal&&t.spec.day==Game1.Date.TotalDays) is {} existing)return existing.spec.id;
        order.Status="active";order.TaskId=$"routine-{Game1.Date.TotalDays}-{Data.Autoplay.Routine.Version}-access";
        tasks.Add(new(){id=order.TaskId,actor="player",tool="work.run",args=System.Text.Json.JsonSerializer.SerializeToElement(new{goal="cleanup",cleanup_id=order.Id,count=999,location="Farm",until=1800}),day=Game1.Date.TotalDays,deadline=1800,priority=80,purpose="先清理实际通道与建筑门前，再做牧场照料；保护牧草和保留林"});
        return order.TaskId;
    }
    private bool DevelopmentAccessReady() {
        var farm=Game1.getFarm();
        var grid=maintenanceCareAccess.Select(t=>new LayoutCell(t,false,PlayerExecutor.Passable(farm,new(t.X,t.Y)),false,false,false,false,0)).ToArray();
        var reached=FarmLayout.WalkDistances(grid,FarmHome(farm));
        return reached.ContainsKey(FarmHome(farm))&&farm.buildings.Where(b=>b.GetIndoors() is AnimalHouse&&!b.isUnderConstruction()&&b.humanDoor.Value.X>=0)
            .All(b=>reached.ContainsKey(new(b.tileX.Value+b.humanDoor.Value.X,b.tileY.Value+b.humanDoor.Value.Y+1)));
    }
    internal object ReadFarmConstruction(JsonElement args) {
        string id=AgentToolRegistry.Text(args,"blueprint");
        if(Game1.activeClickableMenu is StardewValley.Menus.CarpenterMenu||!Data.Maintenance.StagedDevelopment||id is not ("Silo" or "Coop" or "Barn")||
            Data.Maintenance.Zones.FirstOrDefault(z=>z.Id=="staged-ranch"&&z.Kind=="production") is not {} ranch||
            !DataLoader.Buildings(Game1.content).TryGetValue(id,out var blueprint))return playerExecutor.ReadConstruction(args);
        var farm=Game1.getFarm();var need=PlayerExecutor.ReadBuildNeeds(id);
        var stores=SharedStorage().Where(s=>!s.Chest.GetMutex().IsLocked()).SelectMany(s=>s.Chest.GetItemsForPlayer()).Where(i=>i!=null).ToArray();
        var bag=PlayerExecutor.CarriedConstructionStock();
        return new{blueprint=id,quote_source="native_building_data_preview",price=need.Cost,days=blueprint.BuildDays,keep_gold=DevelopmentReserve(true),
            materials=need.Materials.Select(m=>new{item=m.Key,count=m.Value,carried=bag.GetValueOrDefault(m.Key),warehouse=stores.Where(i=>i.QualifiedItemId==m.Key).Sum(i=>i.Stack)}),
            clearance=BuildingPlanning.RanchClearance(farm,id,blueprint,ranch,FarmHome(farm),ConstructionReservations),
            construction_underway=farm.buildings.Where(b=>b.isUnderConstruction()||b.daysUntilUpgrade.Value>0).Select(b=>b.buildingType.Value),
            next="先清clearance.cleanup给出的占地和门前，再备齐所需材料。去木匠开原生菜单后重新核对报价和合法位置；不要空手往返。"};
    }
    private bool DevelopmentBuildingSite(GameLocation location,string blueprint,Point at,int width,int height) {
        if(location!=Game1.getFarm()||!Data.Maintenance.StagedDevelopment)return true;
        var ranch=Data.Maintenance.Zones.FirstOrDefault(z=>z.Id=="staged-ranch"&&z.Kind=="production");
        var terminal=Data.Maintenance.Zones.FirstOrDefault(z=>z.Id=="staged-endgame"&&z.Kind=="production");
        bool endgame=blueprint.Contains("Obelisk",StringComparison.OrdinalIgnoreCase)||blueprint=="Gold Clock";
        if(endgame)return terminal!=null&&terminal.Contains(new(at.X-1,at.Y))&&terminal.Contains(new(at.X+width,at.Y+height+2));
        if(terminal!=null&&FarmCleanupRules.Overlap(terminal,new(){X=at.X,Y=at.Y,Width=width,Height=height+3}))return false;
        bool livestock=blueprint.Contains("Coop",StringComparison.OrdinalIgnoreCase)||blueprint.Contains("Barn",StringComparison.OrdinalIgnoreCase)||blueprint=="Silo";
        if(ranch==null)return !livestock;
        if(livestock)return ranch.Contains(new(at.X-1,at.Y))&&ranch.Contains(new(at.X+width,at.Y+height+2));
        return !FarmCleanupRules.Overlap(ranch,new(){X=at.X,Y=at.Y,Width=width,Height=height+3});
    }
    private void DevelopmentAnimalAdmission(FarmAnimal animal) {
        if(!Data.Maintenance.StagedDevelopment)return;
        var farm=Game1.getFarm();
        if(!farm.buildings.Any(b=>b.buildingType.Value=="Silo"&&!b.isUnderConstruction()))throw new InvalidOperationException("ranch_requires_completed_silo_before_animals");
        int animals=farm.getAllFarmAnimals().Count()+1;
        RefreshFacts(true);
        if(Facts.HayInSilo+Facts.Stock.Where(s=>s.Item=="(O)178").Sum(s=>s.Count)<animals*Data.Business.FeedDays)throw new InvalidOperationException("ranch_requires_feed_reserve_before_animals");
        var pail=ItemRegistry.Create("(T)MilkPail") as Tool;
        if(pail!=null&&animal.CanGetProduceWithTool(pail)&&!AvailableTool<MilkPail>())throw new InvalidOperationException("ranch_requires_milk_pail_before_cow");
    }
    private IReadOnlyDictionary<FarmCell,int> SprinklerFacilityCosts(GameLocation location,StardewValley.Object sprinkler,IReadOnlyList<LayoutCell> grid) {
        var home=FarmHome(location);var district=District(location);
        var crop=Data.Maintenance.Zones.FirstOrDefault(z=>z.Kind=="crop");
        HashSet<FarmCell> field=crop!=null?grid.Where(c=>crop.Contains(c.Tile)).Select(c=>c.Tile).ToHashSet():district.Field.ToHashSet();
        if(field.Count==0)field=location.terrainFeatures.Pairs.Where(p=>p.Value is HoeDirt).Select(p=>new FarmCell((int)p.Key.X,(int)p.Key.Y)).ToHashSet();
        if(field.Count==0)field=grid.Where(c=>c.Tile.Y>home.Y+3&&FarmDistrict.Distance(c.Tile,home)<20&&location.doesTileHaveProperty(c.Tile.X,c.Tile.Y,"Diggable","Back")!=null).Select(c=>c.Tile).ToHashSet();
        var probe=(StardewValley.Object)sprinkler.getOne();probe.TileLocation=Vector2.Zero;
        var offsets=probe.GetSprinklerTiles().ToArray();
        int radius=offsets.Length==0?1:(int)offsets.Max(t=>Math.Max(Math.Abs(t.X),Math.Abs(t.Y))),stride=radius*2+1;
        var existing=location.objects.Values.Where(o=>o.IsSprinkler()).ToArray();
        var same=existing.Where(o=>o.QualifiedItemId==sprinkler.QualifiedItemId&&field.Contains(new((int)o.TileLocation.X,(int)o.TileLocation.Y))).OrderBy(o=>FarmDistrict.Distance(new((int)o.TileLocation.X,(int)o.TileLocation.Y),home)).FirstOrDefault();
        var origin=same!=null?new FarmCell((int)same.TileLocation.X,(int)same.TileLocation.Y):crop!=null?new(crop.X+radius,crop.Y+radius):field.OrderBy(t=>FarmDistrict.Distance(t,home)).FirstOrDefault(home);
        var covered=existing.SelectMany(o=>o.GetSprinklerTiles()).ToHashSet();
        var zoning=FarmZoning.Reserve(grid,location.buildings.Select(b=>new FarmFootprint(b.tileX.Value,b.tileY.Value,b.tilesWide.Value,b.tilesHigh.Value,b.buildingType.Value=="Farmhouse")).ToArray(),home,PlayerExecutor.Exits(location).Select(e=>new FarmCell(e.X,e.Y)));
        bool CropTile(FarmCell tile)=>field.Contains(tile)&&!zoning.ContainsKey(tile)&&!IsPlacementProtected(location.NameOrUniqueName,new(tile.X,tile.Y))&&location.doesTileHaveProperty(tile.X,tile.Y,"Diggable","Back")!=null
            &&!location.objects.ContainsKey(new(tile.X,tile.Y))&&(!location.terrainFeatures.TryGetValue(new(tile.X,tile.Y),out var terrain)||terrain is HoeDirt);
        return grid.ToDictionary(c=>c.Tile,c=> {
            var t=c.Tile;
            if(!CropTile(t)||(t.X-origin.X)%stride!=0||(t.Y-origin.Y)%stride!=0)return 100000;
            var watered=offsets.Select(o=>new FarmCell(t.X+(int)o.X,t.Y+(int)o.Y)).ToArray();
            if(watered.Length==0||watered.Any(p=>!CropTile(p))||watered.All(p=>covered.Contains(new(p.X,p.Y))))return 100000;
            int nearField=district.Field.Count==0?0:district.Field.Min(p=>FarmDistrict.Distance(p,t));
            return watered.Count(p=>covered.Contains(new(p.X,p.Y)))*100+nearField*10+FarmDistrict.Distance(t,home);
        });
    }
    private IReadOnlyDictionary<FarmCell,int> GreenhouseSprinklerCosts(GameLocation location,StardewValley.Object sprinkler,IReadOnlyList<LayoutCell> grid) {
        var soil=grid.Where(c=>location.doesTileHaveProperty(c.Tile.X,c.Tile.Y,"Diggable","Back")!=null).Select(c=>c.Tile).ToHashSet();
        if(soil.Count==0)return grid.ToDictionary(c=>c.Tile,_=>100000);
        int left=soil.Min(t=>t.X),top=soil.Min(t=>t.Y),right=soil.Max(t=>t.X),bottom=soil.Max(t=>t.Y);
        var probe=(StardewValley.Object)sprinkler.getOne();probe.TileLocation=Vector2.Zero;
        var offsets=probe.GetSprinklerTiles().ToArray();int radius=offsets.Length==0?1:(int)offsets.Max(t=>Math.Max(Math.Abs(t.X),Math.Abs(t.Y))),stride=radius*2+1;
        var centers=new HashSet<FarmCell>();
        for(int y=top+radius;y<=bottom+radius;y+=stride)for(int x=left+radius;x<=right+radius;x+=stride)centers.Add(new(x,y));
        return grid.ToDictionary(c=>c.Tile,c=>centers.Contains(c.Tile)?FarmDistrict.Distance(c.Tile,new(left,top)):100000);
    }
}
