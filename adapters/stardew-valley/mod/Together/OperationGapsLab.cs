using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Menus;
namespace Together;
public sealed partial class ModEntry {
    private object OperationGapsFixture(string mode,JsonElement args) {
        if(playerExecutor.Busy)throw new InvalidOperationException("fixture_requires_released_action");
        if(mode=="schema") {
            string tool=AgentToolRegistry.Text(args,"tool");var choice=JsonSerializer.SerializeToElement(new{finish_reason="tool_calls",message=new{tool_calls=new[]{new{id="gap-probe",type="function",function=new{name=NativeToolProtocol.Name(tool),arguments=args.GetProperty("args").GetRawText()}}}}});
            NativeToolProtocol.Decode(choice,new Dictionary<string,string>{{tool,AgentToolRegistry.Catalog[tool]}});return new{valid=true};
        }
        if(mode=="dismiss_notice") {
            if(Game1.activeClickableMenu is DialogueBox {isQuestion:false} d) {string message=d.getCurrentString();d.finishTyping();if(!d.transitioning&&d.safetyTimer<=0)NativeMenuInput.ClickMenu(d,new Rectangle(d.xPositionOnScreen+16,d.yPositionOnScreen+16,2,2));return new{message};}
            return new{question_requires_review=Game1.activeClickableMenu is DialogueBox {isQuestion:true}};
        }
        void Quiet(string name) {
            var l=Game1.getLocationFromName(name);if(l!=null&&l.TryGetLocationEvents(out _,out var events))foreach(string key in events.Keys)Game1.player.eventsSeen.Add(key.Split('/')[0]);
        }
        var farm=Game1.getFarm();
        if(mode=="setup") {
            PauseAutoplay("lab_operation_gaps");Settings.Autonomy=false;Game1.exitActiveMenu();
            Data.Business=new();Data.FarmInvestment=new();Data.FarmPolicy=new();Data.Maintenance=new(){Enabled=false};Data.Autoplay.Routine=new();Data.Autoplay.Schedule=new();
            for(int i=0;i<Game1.player.Items.Count;i++)Game1.player.Items[i]=null;
            farm.buildings.Clear();farm.resourceClumps.Clear();
            for(int x=7;x<42;x++)for(int y=18;y<43;y++){farm.objects.Remove(new(x,y));farm.terrainFeatures.Remove(new(x,y));}
            var building=new Building("Deluxe Coop",new Vector2(10,22));farm.buildings.Add(building);building.daysOfConstructionLeft.Value=0;building.FinishConstruction();
            farm.objects[new(32,25)]=new Fence(new Vector2(32,25),"1",true);
            farm.objects[new(31,25)]=new Fence(new Vector2(31,25),"1",false);farm.objects[new(33,25)]=new Fence(new Vector2(33,25),"1",false);
            Game1.timeOfDay=900;Game1.warpFarmer("Farm",13,27,false);
            return new{fixture="supplied_empty_coop_and_gate_in_isolated_clone",buildings=PlayerExecutor.ReadBuildings()};
        }
        if(mode=="menu") {Game1.exitActiveMenu();Game1.activeClickableMenu=new CarpenterMenu("Robin",farm);}
        if(mode=="obstacle")farm.objects[new(20,22)]=ItemRegistry.Create<StardewValley.Object>("(O)294");
        if(mode=="clear_obstacle")farm.objects.Remove(new(20,22));
        if(mode=="storage") {
            var b=farm.buildings.First();b.GetIndoors().objects[new(1,1)]=new StardewValley.Objects.Chest(true);
        }
        if(mode=="clear_storage")farm.buildings.First().GetIndoors().objects.Clear();
        if(mode=="crystals_enter") {Game1.exitActiveMenu();Game1.warpFarmer("IslandWestCave1",6,5,false);}
        if(mode=="gourmand_setup") {
            Game1.exitActiveMenu();var cave=Game1.RequireLocation<StardewValley.Locations.IslandFarmCave>("IslandFarmCave");var island=Game1.getLocationFromName("IslandWest");string cropId=cave.IndexForRequest(cave.gourmandRequestsFulfilled.Value);
            string seed=Game1.cropData.First(p=>p.Value.HarvestItemId==cropId).Key;var crop=new Crop(seed,30,30,island);crop.currentPhase.Value=crop.phaseDays.Count-1;
            island.objects.Remove(new(30,30));island.terrainFeatures[new(30,30)]=new StardewValley.TerrainFeatures.HoeDirt(1,island){crop=crop};Game1.player.mailReceived.Add("talkedToGourmand");
            Quiet("IslandFarmCave");Game1.warpFarmer("IslandFarmCave",4,7,false);return new{request=cave.gourmandRequestsFulfilled.Value,fixture="supplied_mature_unharvested_crop_not_earned_progress"};
        }
        if(mode=="gems_supply") {
            var shrine=Game1.currentLocation as StardewValley.Locations.IslandShrine??throw new InvalidOperationException("fixture_shrine_after_native_entry_required");
            int slot=0;foreach(var pedestal in new[]{shrine.northPedestal,shrine.southPedestal,shrine.eastPedestal,shrine.westPedestal})Game1.player.Items[slot++]=pedestal.requiredItem.Value.getOne();
        }
        if(mode=="gems_setup") {
            Game1.exitActiveMenu();for(int i=0;i<Game1.player.Items.Count;i++)Game1.player.Items[i]=null;
            var shrine=Game1.RequireLocation<StardewValley.Locations.IslandShrine>("IslandShrine");
            int slot=0;foreach(var pedestal in new[]{shrine.northPedestal,shrine.southPedestal,shrine.eastPedestal,shrine.westPedestal})Game1.player.Items[slot++]=pedestal.requiredItem.Value.getOne();
            Game1.warpFarmer("IslandShrine",24,30,false);return new{fixture="supplied_gems_direction_mapping_only_in_isolated_lab"};
        }
        if(mode=="darts_setup") {Game1.exitActiveMenu();Game1.currentMinigame=new StardewValley.Minigames.Darts(20);}
        if(mode=="mine_enter") {Game1.exitActiveMenu();Game1.enterMine(10);}
        if(mode=="tactics_setup") {
            Game1.exitActiveMenu();var l=Game1.currentLocation;
            if(l is not StardewValley.Locations.MineShaft)throw new InvalidOperationException("native_mine_required");
            l.objects.Clear();l.terrainFeatures.Clear();l.characters.Clear();l.resourceClumps.Clear();
            Point? start=null;
            for(int y=6;y<l.Map.Layers[0].LayerHeight-6&&start==null;y++)for(int x=6;x<l.Map.Layers[0].LayerWidth-6;x++)if(Enumerable.Range(x-5,11).All(at=>PlayerExecutor.Passable(l,new Point(at,y)))){start=new(x,y);break;}
            if(start==null)throw new InvalidOperationException("fixture_no_native_open_run");
            for(int i=0;i<Game1.player.Items.Count;i++)Game1.player.Items[i]=null;
            var sling=ItemRegistry.Create<StardewValley.Tools.Slingshot>("(W)32");sling.attachments[0]=ItemRegistry.Create<StardewValley.Object>("(O)390",5);Game1.player.Items[0]=sling;Game1.player.Items[1]=ItemRegistry.Create("(O)286",1);
            Game1.player.Position=start.Value.ToVector2()*64;Game1.player.health=Game1.player.maxHealth;Game1.timeOfDay=1000;
            return new{x=start.Value.X,y=start.Value.Y,location=l.NameOrUniqueName};
        }
        if(mode=="tailor") {
            Game1.exitActiveMenu();Game1.player.Items[0]=ItemRegistry.Create("(O)428");Game1.player.Items[1]=ItemRegistry.Create("(O)388",3);Game1.activeClickableMenu=new TailoringMenu();
        }
        if(mode=="furniture") {
            Game1.exitActiveMenu();var home=Utility.getHomeOfFarmer(Game1.player);home.furniture.Clear();home.objects.Clear();
            home.furniture.Add(new StardewValley.Objects.Furniture("0",new Vector2(3,5)));Game1.warpFarmer(home.NameOrUniqueName,6,5,false);
            return new{location=home.NameOrUniqueName};
        }
        if(mode=="dye") {
            Game1.exitActiveMenu();for(int i=0;i<Game1.player.Items.Count;i++)Game1.player.Items[i]=null;
            Game1.player.shirtItem.Value=ItemRegistry.Create<StardewValley.Objects.Clothing>("(S)1000");Game1.player.shirtItem.Value.dyeable.Value=true;
            var menu=new DyeMenu();var selected=new List<string>();
            foreach(string id in Game1.objectData.Keys) {
                var item=ItemRegistry.Create<StardewValley.Object>("(O)"+id);int pot=menu.GetPotIndex(item);
                if(pot<0||pot>=6||Game1.player.Items[pot]!=null||!item.canBeTrashed())continue;
                Game1.player.Items[pot]=item;selected.Add(item.QualifiedItemId);
                if(Enumerable.Range(0,6).All(i=>Game1.player.Items[i]!=null))break;
            }
            Game1.activeClickableMenu=menu;return new{selected};
        }
        if(mode=="appearance") {Game1.exitActiveMenu();Game1.activeClickableMenu=new CharacterCustomization(CharacterCustomization.Source.Wizard);}
        if(mode=="skin_setup") {
            Game1.exitActiveMenu();var data=DataLoader.Buildings(Game1.content);
            var type=data.First(p=>p.Key!="Cabin"&&p.Key!="Farmhouse"&&p.Value.Skins?.Any(s=>!s.ShowAsSeparateConstructionEntry&&GameStateQuery.CheckConditions(s.Condition,farm))==true).Key;
            var b=new Building(type,new Vector2(10,22));farm.buildings.Clear();farm.buildings.Add(b);b.daysOfConstructionLeft.Value=0;b.FinishConstruction();
            return new{type,skin=b.GetData().Skins.First(s=>!s.ShowAsSeparateConstructionEntry&&GameStateQuery.CheckConditions(s.Condition,farm)).Id};
        }
        if(mode=="appearance_shrine_setup") {
            Game1.exitActiveMenu();Game1.player.Money=2000;
            var state=JsonSerializer.SerializeToElement(PlayerExecutor.ReadShrines(),AgentJson.Options);string name=state.GetProperty("operations").EnumerateArray().First(e=>e.GetProperty("mode").GetString()=="appearance").GetProperty("location").GetString()!;
            var l=Game1.getLocationFromName(name)??throw new InvalidOperationException("fixture_appearance_map_unavailable");
            for(int y=0;y<l.Map.Layers[0].LayerHeight;y++)for(int x=0;x<l.Map.Layers[0].LayerWidth;x++)if(l.GetTilePropertySplitBySpaces("Action","Buildings",x,y).FirstOrDefault()=="WizardShrine") {
                var stand=new[]{new Point(x,y+1),new Point(x+1,y),new Point(x-1,y)}.First(p=>PlayerExecutor.Passable(l,p));Quiet(name);Game1.warpFarmer(name,stand.X,stand.Y,false);return new{location=name};
            }
            throw new InvalidOperationException("fixture_appearance_shrine_missing");
        }
        if(mode=="family_setup") {
            Game1.exitActiveMenu();Game1.player.Money=100000;Game1.timeOfDay=1200;Game1.player.spouse="Abigail";
            Game1.player.friendshipData["Abigail"]=new Friendship(2500){Status=FriendshipStatus.Married};Game1.player.divorceTonight.Value=false;Quiet("ManorHouse");Game1.warpFarmer("ManorHouse",5,5,false);
        }
        if(mode=="memory_setup") {
            Game1.exitActiveMenu();Game1.player.Money=100000;Game1.player.spouse=null;Game1.player.friendshipData["Abigail"].Status=FriendshipStatus.Divorced;Game1.warpFarmer("WitchHut",7,9,false);
        }
        if(mode=="children_setup") {
            Game1.exitActiveMenu();var home=Utility.getHomeOfFarmer(Game1.player);home.characters.Add(new StardewValley.Characters.Child("GapLabChild",true,false,Game1.player));Game1.player.Items[0]=ItemRegistry.Create("(O)74");Game1.warpFarmer("WitchHut",7,9,false);
        }
        if(mode=="shrine_setup") {
            Game1.exitActiveMenu();Game1.player.Money=100000;for(int i=0;i<Game1.player.Items.Count;i++)Game1.player.Items[i]=null;
            Game1.player.Items[0]=ItemRegistry.Create("(O)203",2);Game1.spawnMonstersAtNight=false;Game1.warpFarmer("WitchHut",7,9,false);
        }
        return new{buildings=PlayerExecutor.ReadBuildings(),gates=PlayerExecutor.ReadGates()};
    }
}

