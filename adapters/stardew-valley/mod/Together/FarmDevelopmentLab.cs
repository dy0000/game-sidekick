using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Menus;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;

namespace Together;
public sealed partial class ModEntry {
    // Entry is guarded by RunLabScenario: never admitted on a personal farmer.
    private object FarmDevelopmentFixture(string mode,JsonElement args) {
        var farm=Game1.getFarm();
        int Number(string key,int value=0)=>AgentToolRegistry.Number(args,key,value);
        string Text(string key,string value="")=>AgentToolRegistry.Text(args,key,value);
        if(mode=="setup") {
            PauseAutoplay("lab_farm_development");Settings.Autonomy=false;Settings.StagedFarmSaveId=Game1.uniqueIDForThisGame.ToString();
            Game1.exitActiveMenu();Data.Business=new();Data.FarmInvestment=new();Data.FarmPolicy=new();Data.Maintenance=new(){Enabled=false};Data.Autoplay.Routine=new();Data.SharedGoals.Clear();Data.Autoplay.Schedule=new();
            Game1.player.Money=200000;Game1.player.Stamina=Game1.player.MaxStamina;Game1.player.health=Game1.player.maxHealth;
            for(int i=0;i<Game1.player.Items.Count;i++)Game1.player.Items[i]=null;
            foreach(var id in new[]{"(T)IridiumAxe","(T)IridiumPickaxe","(T)IridiumHoe","(T)IridiumWateringCan","(W)47","(T)MilkPail"})Game1.player.addItemToInventoryBool(ItemRegistry.Create(id));
            foreach(string recipe in new[]{"Quality Sprinkler","Iridium Sprinkler","Mayonnaise Machine","Cheese Press","Keg","Preserves Jar"})Game1.player.craftingRecipes[recipe]=0;
            int submitted=Data.Autoplay.Routine.SubmittedDay=Game1.Date.TotalDays;
            AdoptFarmDevelopment();
            if(!Data.Maintenance.StagedDevelopment||Data.Autoplay.Routine.SubmittedDay!=submitted)throw new InvalidOperationException("plan_adoption_or_routine_replay_regression");
            foreach(var entry in farm.objects.Pairs.Where(p=>p.Value.IsSprinkler()).ToArray())farm.objects.Remove(entry.Key);
            // Supplied fixture ground: clear obstacles only inside the two construction/crop districts.
            // Pasture and woodland remain intact for preservation checks.
            foreach(var z in Data.Maintenance.Zones.Where(z=>z.Kind is "crop" or "production"))
                for(int y=z.Y;y<z.Y+z.Height;y++)for(int x=z.X;x<z.X+z.Width;x++){farm.objects.Remove(new(x,y));farm.terrainFeatures.Remove(new(x,y));}
            farm.resourceClumps.Clear();
            Game1.warpFarmer("Farm",FarmHome(farm).X,FarmHome(farm).Y,false);
            return new{fixture="supplied_stock_and_ground_not_earned_progress",zones=Data.Maintenance.Zones,home=FarmHome(farm),submitted_day_unchanged=true};
        }
        if(mode=="supply") {
            foreach(var entry in args.GetProperty("items").EnumerateArray()) {
                var item=ItemRegistry.Create(AgentToolRegistry.Text(entry,"item"),AgentToolRegistry.Number(entry,"count",1));
                if(!Game1.player.addItemToInventoryBool(item))throw new InvalidOperationException("fixture_inventory_full");
            }
            Game1.player.Stamina=Game1.player.MaxStamina;
        }
        if(mode=="tilled_centers") {
            var zone=Data.Maintenance.Zones.First(z=>z.Kind=="crop");
            for(int y=zone.Y;y<zone.Y+zone.Height;y++)for(int x=zone.X;x<zone.X+zone.Width;x++)if(!farm.objects.ContainsKey(new(x,y))&&farm.doesTileHaveProperty(x,y,"Diggable","Back")!=null)farm.terrainFeatures[new(x,y)]=new HoeDirt(0,farm);
        }
        if(mode=="seed_coverage") {
            var covered=farm.objects.Values.Where(o=>o.IsSprinkler()).SelectMany(o=>o.GetSprinklerTiles()).Distinct().Where(t=>!farm.objects.ContainsKey(t)&&farm.doesTileHaveProperty((int)t.X,(int)t.Y,"Diggable","Back")!=null).ToArray();
            foreach(var tile in covered)farm.terrainFeatures[tile]=new HoeDirt(0,farm){crop=new Crop("481",(int)tile.X,(int)tile.Y,farm)};
            Game1.timeOfDay=2300;var home=Utility.getHomeOfFarmer(Game1.player);var bed=home.GetPlayerBedSpot();Game1.warpFarmer(home.NameOrUniqueName,bed.X-2,bed.Y+1,false);
            return new{seeded=covered.Length,dry=covered.Count(t=>(farm.terrainFeatures[t] as HoeDirt)?.state.Value!=1)};
        }
        if(mode=="empty_upgrade") {
            // Model a harvested season boundary, retaining the old items in stock.
            foreach(var entry in farm.objects.Pairs.Where(p=>p.Value.IsSprinkler()).ToArray()){Game1.player.addItemToInventoryBool(entry.Value.getOne());farm.objects.Remove(entry.Key);}
            foreach(var entry in farm.terrainFeatures.Pairs.Where(p=>p.Value is HoeDirt).ToArray())farm.terrainFeatures[entry.Key]=new HoeDirt(0,farm);
            Game1.player.Stamina=Game1.player.MaxStamina;Game1.timeOfDay=900;
            Game1.warpFarmer("Farm",FarmHome(farm).X,FarmHome(farm).Y,false);
        }
        if(mode=="build_menu") {
            Game1.exitActiveMenu();string builder=Text("builder","Robin");
            Game1.activeClickableMenu=new CarpenterMenu(builder,farm);
        }
        if(mode=="apron_probe") {
            var menu=Game1.activeClickableMenu as CarpenterMenu??throw new InvalidOperationException("carpenter_menu_required");
            var blueprint=menu.Blueprints.First(b=>b.Id==Text("blueprint","Coop"));
            var sites=BuildingPlanning.Sites(menu,blueprint,ConstructionReservations,allowed:DevelopmentBuildingSite);var at=sites[0];
            var apron=new Vector2(at.X,at.Y+blueprint.TilesHigh+2);
            bool before=BuildingPlanning.Clear(farm,blueprint,at,ConstructionReservations(farm,DevelopmentGrid(farm)));
            farm.objects[apron]=ItemRegistry.Create<StardewValley.Object>("(O)294");
            bool blocked=!BuildingPlanning.Clear(farm,blueprint,at,ConstructionReservations(farm,DevelopmentGrid(farm)));farm.objects.Remove(apron);
            var full=DevelopmentGrid(farm).Select(c=>c.Tile).ToHashSet();bool fallback=false;
            try{BuildingPlanning.Sites(menu,blueprint,(_,_)=>full);}catch(InvalidOperationException e){fallback=e.Message.StartsWith("building_site_no_clear_candidate");}
            if(!before||!blocked||!fallback)throw new InvalidOperationException("construction_apron_or_reservation_regression");
            return new{clear_site=at,front_third_row_blocks=true,hard_reservations_never_dropped=true};
        }
        if(mode=="bed") {
            Game1.exitActiveMenu();Game1.timeOfDay=2300;var home=Utility.getHomeOfFarmer(Game1.player);var bed=home.GetPlayerBedSpot();Game1.warpFarmer(home.NameOrUniqueName,bed.X-2,bed.Y+1,false);
        }
        if(mode=="clock") {Game1.timeOfDay=Number("time",900);Game1.player.Stamina=Game1.player.MaxStamina;}
        if(mode=="quiet_plant_fixture") {
            // Story flags are fixture-only, alongside supplied unlocks/materials.
            // Keep unrelated pending farm introductions out of the planting test.
            var suppressed=new List<string>();
            if(farm.TryGetLocationEvents(out _,out var events))foreach(var key in events.Keys) {
                string id=farm.checkEventPrecondition(key);if(id=="-1")continue;
                Game1.player.eventsSeen.Add(id);suppressed.Add(id);
            }
            return new{fixture_suppressed_farm_events=suppressed};
        }
        if(mode=="vendor_entry") {
            Game1.exitActiveMenu();var shop=Game1.getLocationFromName("AnimalShop");var exit=PlayerExecutor.Exits(shop).First();
            var stand=new[]{new Point(exit.X,exit.Y-1),new(exit.X-1,exit.Y),new(exit.X+1,exit.Y)}.First(p=>PlayerExecutor.Passable(shop,p));
            Game1.warpFarmer("AnimalShop",stand.X,stand.Y,false);
        }
        if(mode=="animal_menu") {
            Game1.exitActiveMenu();Game1.timeOfDay=1000;Game1.activeClickableMenu=new PurchaseAnimalsMenu(Utility.getPurchaseAnimalStock(farm),farm);
            if(Text("requested")=="Brown Chicken"&&Game1.farmAnimalData.TryGetValue("White Chicken",out var stock)&&stock.AlternatePurchaseTypes?.FirstOrDefault(a=>GameStateQuery.CheckConditions(a.Condition)) is {} variants)
                for(int seed=0;seed<100;seed++)if(variants.AnimalIds[new Random(seed).Next(variants.AnimalIds.Count)]!="Brown Chicken"){Game1.random=new Random(seed);break;}
            return PlayerExecutor.ReadAnimalShop();
        }
        if(mode=="supply_shop") {Game1.exitActiveMenu();Game1.timeOfDay=1000;if(!Utility.TryOpenShopMenu("AnimalShop","Marnie",true))throw new InvalidOperationException("native_animal_supply_shop_failed");}
        if(mode=="mature_products") {
            foreach(var animal in farm.getAllFarmAnimals()) {
                animal.age.Value=30;animal.fullness.Value=255;animal.happiness.Value=255;animal.wasPet.Value=false;
                if(animal.type.Value.Contains("Cow"))animal.currentProduce.Value="184";
                else if(animal.home?.GetIndoors() is AnimalHouse house) {
                    var tile=new Vector2(3+(animal.type.Value.Contains("Brown")?1:0),5);
                    var egg=ItemRegistry.Create<StardewValley.Object>(animal.type.Value.Contains("Brown")?"(O)180":"(O)176");egg.TileLocation=tile;egg.IsSpawnedObject=true;egg.HasBeenInInventory=false;house.objects[tile]=egg;
                }
            }
            Game1.timeOfDay=1000;
        }
        if(mode=="daily_access") {
            Data.Business.Enabled=true;Data.Business.Automation=false;Data.Maintenance.Enabled=true;
            Data.Autoplay.Routine.Enabled=true;Data.Autoplay.Routine.SubmittedDay=-1;
            Data.Autoplay.Routine.Assignments=new(){{"feed","player"},{"pet","player"},{"animal_collect","player"},{"milk","player"}};
            Data.Autoplay.Status="running";agentLabProbe=true;agentNext=DateTime.UtcNow.AddMinutes(10);agentStarting=false;agentNeedsDecision=false;agentWakeReasons.Clear();
            TickDailyAutomation();
        }
        if(mode=="greenhouse") {
            Game1.exitActiveMenu();farm.greenhouseUnlocked.Value=true;Game1.player.mailReceived.Add("ccPantry");
            var greenhouse=Game1.getLocationFromName("Greenhouse");
            foreach(var entry in greenhouse.objects.Pairs.Where(p=>p.Value.IsSprinkler()).ToArray())greenhouse.objects.Remove(entry.Key);
            var soil=DevelopmentGrid(greenhouse).Where(c=>greenhouse.doesTileHaveProperty(c.Tile.X,c.Tile.Y,"Diggable","Back")!=null).Select(c=>c.Tile).ToArray();
            int left=soil.Min(t=>t.X),top=soil.Min(t=>t.Y);
            foreach(var tile in soil)greenhouse.terrainFeatures[new(tile.X,tile.Y)]=new HoeDirt(0,greenhouse){crop=(tile.X-left-2)%5==0&&(tile.Y-top-2)%5==0?null:new Crop("481",tile.X,tile.Y,greenhouse)};
            Game1.warpFarmer("Greenhouse",10,21,false);
        }
        if(mode=="greenhouse_read") {
            var g=Game1.getLocationFromName("Greenhouse");var crops=g.terrainFeatures.Values.OfType<HoeDirt>().Count(d=>d.crop!=null);
            return new{sprinklers=g.objects.Values.Where(o=>o.IsSprinkler()).Select(o=>new{x=o.TileLocation.X,y=o.TileLocation.Y}),crops,dry=g.terrainFeatures.Values.OfType<HoeDirt>().Count(d=>d.crop!=null&&d.state.Value!=1)};
        }
        if(mode=="endgame") {
            Game1.exitActiveMenu();Game1.player.Money=30000000;Game1.player.mailReceived.Add("hasMagicInk");Game1.player.mailReceived.Add("ccVault");Game1.player.mailReceived.Add("Visited_Island");
            for(int i=0;i<Game1.player.Items.Count;i++)if(Game1.player.Items[i] is not Tool)Game1.player.Items[i]=null;
            var zone=Data.Maintenance.Zones.First(z=>z.Id=="staged-endgame");
            zone.Y=farm.Map.Layers[0].LayerHeight-16;zone.Height=14;
            var crop=Data.Maintenance.Zones.First(z=>z.Id=="staged-crops");crop.Height=Math.Min(crop.Height,zone.Y-crop.Y);
            for(int y=zone.Y;y<zone.Y+zone.Height;y++)for(int x=zone.X;x<zone.X+zone.Width;x++){farm.objects.Remove(new(x,y));farm.terrainFeatures.Remove(new(x,y));}
            foreach(var m in DataLoader.Buildings(Game1.content).Where(b=>b.Key.Contains("Obelisk")||b.Key=="Gold Clock").SelectMany(b=>b.Value.BuildMaterials??new()).GroupBy(m=>m.ItemId))
                if(!Game1.player.addItemToInventoryBool(ItemRegistry.Create(ItemRegistry.QualifyItemId(m.Key)??m.Key,m.Sum(i=>i.Amount)+10)))throw new InvalidOperationException("fixture_inventory_full_for_endgame");
        }
        if(mode=="money")Game1.player.Money=Number("money",15000);
        if(mode=="metadata")return new{carpenter=typeof(CarpenterMenu).GetConstructors().Select(c=>c.ToString()),animalshop=typeof(PurchaseAnimalsMenu).GetConstructors().Select(c=>c.ToString()),shops=typeof(Utility).GetMethods().Where(m=>m.Name.Contains("Shop")||m.Name.Contains("AnimalStock")).Select(m=>m.ToString()),terminal=DataLoader.Buildings(Game1.content).Where(b=>b.Key.Contains("Obelisk")||b.Key=="Gold Clock").Select(b=>new{b.Key,b.Value.BuildCondition,b.Value.BuildMaterials})};
        return FarmDevelopmentRead();
    }
    private List<LayoutCell> DevelopmentGrid(GameLocation farm) {
        var grid=new List<LayoutCell>();for(int y=0;y<farm.Map.Layers[0].LayerHeight;y++)for(int x=0;x<farm.Map.Layers[0].LayerWidth;x++)grid.Add(new(new(x,y),false,PlayerExecutor.Passable(farm,new(x,y)),false,false,false,false,0));return grid;
    }
    private object FarmDevelopmentRead() {
        var farm=Game1.getFarm();var sprinklers=farm.objects.Values.Where(o=>o.IsSprinkler()).ToArray();var covered=sprinklers.SelectMany(o=>o.GetSprinklerTiles()).Distinct().Where(t=>!farm.objects.ContainsKey(t)).ToHashSet();
        var dirt=farm.terrainFeatures.Pairs.Where(p=>p.Value is HoeDirt {crop:not null}).ToArray();
        return new{day=Game1.Date.TotalDays,time=Game1.timeOfDay,Game1.player.Money,location=Game1.currentLocation.NameOrUniqueName,can_move=Game1.player.CanMove,transitioning=Game1.locationRequest!=null||Game1.fadeToBlack,menu=Game1.activeClickableMenu?.GetType().Name,busy=playerExecutor.Busy,
            zones=Data.Maintenance.Zones,staged=Data.Maintenance.StagedDevelopment,routine=Data.Autoplay.Routine.Assignments,development_keep_gold=DevelopmentReserve(true),
            sprinklers=sprinklers.Select(o=>new{item=o.QualifiedItemId,x=(int)o.TileLocation.X,y=(int)o.TileLocation.Y}),coverage=covered.Count,crops=dirt.Length,dry=dirt.Count(p=>((HoeDirt)p.Value).state.Value!=1),covered_crops=dirt.Count(p=>covered.Contains(p.Key)),
            buildings=farm.buildings.Select(b=>new{type=b.buildingType.Value,x=b.tileX.Value,y=b.tileY.Value,days=b.daysOfConstructionLeft.Value,upgrade=b.daysUntilUpgrade.Value}),
            hay=farm.piecesOfHay.Value,animals=farm.getAllFarmAnimals().Select(a=>new{id=a.myID.Value,type=a.type.Value,name=a.Name,pet=a.wasPet.Value,fullness=a.fullness.Value,produce=a.currentProduce.Value}),
            routine_tasks=Data.Autoplay.Schedule.Tasks.Where(t=>t.spec.id.StartsWith($"routine-{Game1.Date.TotalDays}-")).Select(t=>new{t.spec.id,t.state,t.error,t.spec.args,t.spec.sequence_after,t.receipt}),
            protected_trees=farm.terrainFeatures.Pairs.Where(p=>p.Value is Tree tree&&!tree.isTemporaryGreenRainTree.Value&&Data.Maintenance.Zones.Any(z=>z.Kind is "woodland" or "pasture"&&z.Contains(new((int)p.Key.X,(int)p.Key.Y)))).Select(p=>$"{p.Key.X},{p.Key.Y}"),
            protected_grass=farm.terrainFeatures.Pairs.Where(p=>p.Value is Grass&&Data.Maintenance.Zones.Any(z=>z.Kind is "woodland" or "pasture"&&z.Contains(new((int)p.Key.X,(int)p.Key.Y)))).Select(p=>$"{p.Key.X},{p.Key.Y}"),
            inventory=Game1.player.Items.Where(i=>i!=null).GroupBy(i=>i.QualifiedItemId).ToDictionary(g=>g.Key,g=>g.Sum(i=>i.Stack)),grass=farm.terrainFeatures.Values.Count(t=>t is Grass),trees=farm.terrainFeatures.Values.Count(t=>t is Tree)};
    }
}
