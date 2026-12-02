using System.Reflection;
using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
namespace Together;
public sealed partial class PlayerExecutor {
    private string islandPuzzleMode="";
    private GameLocation? puzzleLocation;
    private Point? puzzleInteraction;
    private int puzzleBaseline,puzzleGemIndex,puzzleDifficulty,puzzleFailures;
    private bool puzzleSubmitted;
    private Event? gourmandScene;
    private readonly List<int> observedCrystalNotes=new();
    private readonly Dictionary<int,float> crystalGlow=new();
    private int[] puzzleGemSlots=Array.Empty<int>();
    private Item?[] puzzleGemItems=Array.Empty<Item?>();
    private ItemPedestal? puzzlePendingPedestal;
    private int puzzleGemBefore,puzzleCrystalBefore;
    private string puzzleGemId="";
    private static IReadOnlyList<IslandWestCave1.CaveCrystal> VisibleCrystals(IslandWestCave1 cave)=>(IReadOnlyList<IslandWestCave1.CaveCrystal>)(typeof(IslandWestCave1).GetField("crystals",BindingFlags.Instance|BindingFlags.NonPublic)?.GetValue(cave)??throw new InvalidOperationException("native_crystal_observation_schema_changed"));
    private static ItemPedestal[] GemPedestals(IslandShrine l)=>new[]{l.northPedestal,l.southPedestal,l.eastPedestal,l.westPedestal};
    internal static object ReadIslandPuzzles()=>new{
        gem_shrine=Game1.getLocationFromName("IslandShrine") is IslandShrine shrine?(object)new{completed=shrine.puzzleFinished.Value,pedestals=GemPedestals(shrine).Where(p=>p!=null).Select((p,i)=>new{direction=new[]{"north","south","east","west"}[i],tile=p.TileLocation,held=AgentToolRegistry.ItemInfo(p.heldObject.Value),matches=p.match.Value,locked=p.locked.Value}),note="宝石方向需根据实际雨天宝石鸟观察决定；不泄露未观察的原生答案"}:null,
        gourmand=Game1.getLocationFromName("IslandFarmCave") is IslandFarmCave cave?(object)new{completed_requests=cave.gourmandRequestsFulfilled.Value,required_item=cave.IndexForRequest(cave.gourmandRequestsFulfilled.Value),note="岛农场保留成熟且尚未收获的要求作物，先找青蛙验收再收割"}:null,
        crystals=Game1.currentLocation is IslandWestCave1 c?(object)new{completed=c.completed.Value,phase=c.netPhase.Value,difficulty=c.currentDifficulty.Value,failures=c.timesFailed.Value,visible=VisibleCrystals(c).Select(v=>new{v.id,tile=v.tileLocation,glowing=v.glowTimer>0})}:null,
        mermaid=Game1.getLocationFromName("IslandSouthEast") is IslandSouthEast sea?(object)new{completed=sea.mermaidPuzzleFinished.Value,present=sea.MermaidIsHere(),pool_walnut=sea.fishedWalnut.Value}:null,
        darts_walnuts=Game1.player.team.GetDroppedLimitedNutCount("Darts")
    };
    private void StartIslandPuzzle(JsonElement args) {
        islandPuzzleMode=AgentToolRegistry.Text(args,"puzzle");destination=islandPuzzleMode switch{"gem_shrine"=>"IslandShrine","crystals"=>"IslandWestCave1","gourmand"=>"IslandFarmCave",_=>throw new InvalidOperationException("unknown_island_puzzle")};
        puzzleLocation=Game1.getLocationFromName(destination)??throw new InvalidOperationException("native_island_puzzle_location_unavailable");puzzleInteraction=null;puzzleSubmitted=false;puzzleGemIndex=0;puzzlePendingPedestal=null;gourmandScene=null;
        observedCrystalNotes.Clear();crystalGlow.Clear();puzzleDifficulty=-1;
        if(puzzleLocation is IslandShrine shrine) {
            if(shrine.puzzleFinished.Value){Finish("succeeded");return;}
            puzzleGemSlots=new[]{"north_slot","south_slot","east_slot","west_slot"}.Select(key=>AgentToolRegistry.Number(args,key,-1)).ToArray();
            var pedestals=GemPedestals(shrine);puzzleGemItems=puzzleGemSlots.Select(slot=>slot>=0&&slot<Game1.player.Items.Count?Game1.player.Items[slot]:null).ToArray();
            for(int i=0;i<4;i++)if(!pedestals[i].match.Value) {
                int slot=puzzleGemSlots[i];if(slot<0||slot>=Game1.player.Items.Count||Game1.player.Items[slot] is not StardewValley.Object item||item.Category!=StardewValley.Object.GemCategory)throw new InvalidOperationException("observed_directional_gem_slots_required");
                if(pedestals[i].heldObject.Value!=null)throw new InvalidOperationException("remove_wrong_pedestal_gem_before_retry");
            }
        }
        if(puzzleLocation is IslandWestCave1 crystals) {
            if(crystals.completed.Value){Finish("succeeded");return;}
            if(crystals.isActivated.Value)throw new InvalidOperationException("crystal_sequence_already_started_observation_incomplete");puzzleFailures=crystals.timesFailed.Value;
        }
        if(puzzleLocation is IslandFarmCave gourmand) {
            puzzleBaseline=gourmand.gourmandRequestsFulfilled.Value;
            if(puzzleBaseline>=IslandFarmCave.TOTAL_GOURMAND_REQUESTS){Finish("succeeded");return;}
            string cropId=gourmand.IndexForRequest(puzzleBaseline);var farm=Game1.getLocationFromName("IslandWest");
            if(farm==null||!farm.terrainFeatures.Values.OfType<HoeDirt>().Any(d=>d.crop is {} crop&&crop.indexOfHarvest.Value==cropId&&crop.currentPhase.Value>=crop.phaseDays.Count-1&&(!crop.fullyGrown.Value||crop.dayOfCurrentPhase.Value<=0)))throw new InvalidOperationException("gourmand_requires_mature_unharvested_island_crop:"+cropId);
        }
        Current!.phase="island_puzzle_travel";
    }
    private void TickIslandPuzzle() {
        if(Game1.IsFading()||Game1.locationRequest!=null)return;
        if(islandPuzzleMode=="gourmand"&&puzzleSubmitted&&Game1.CurrentEvent is {} scene) {
            if(gourmandScene==null) {
                if(!scene.eventCommands.Any(command=>command.StartsWith("addTemporaryActor Gourmand ",StringComparison.Ordinal)))throw new InvalidOperationException("island_puzzle_unrelated_event");gourmandScene=scene;
            }
            if(scene!=gourmandScene)throw new InvalidOperationException("gourmand_event_changed");
            DismissPuzzleNotice();return;
        }
        if(puzzleLocation is IslandFarmCave frog&&frog.gourmandRequestsFulfilled.Value>puzzleBaseline){if(!Game1.player.CanMove||Game1.player.freezePause>0||Game1.player.UsingTool||Game1.eventUp)return;CompleteIslandPuzzle("gourmand_request_completed",new{requests=frog.gourmandRequestsFulfilled.Value,reward_walnuts_spawned=5});return;}
        if(Game1.activeClickableMenu!=null) {
            if(islandPuzzleMode!="gourmand"||Game1.currentLocation!=puzzleLocation)throw new InvalidOperationException("island_puzzle_menu_changed");
            if(Game1.activeClickableMenu is DialogueBox {isQuestion:true} question) {
                if(Game1.currentLocation.lastQuestionKey!="Gourmand")throw new InvalidOperationException("gourmand_question_changed");
                question.finishTyping();if(question.transitioning||question.safetyTimer>0)return;
                if(puzzleSubmitted)return;
                int yes=Array.FindIndex(question.responses,r=>r.responseKey=="Yes");if(yes<0||question.responseCC==null)return;puzzleSubmitted=true;NativeMenuInput.ChooseResponse(question,yes);Current!.phase="gourmand_scene";return;
            }
            DismissPuzzleNotice();return;
        }
        if(Game1.eventUp)throw new InvalidOperationException("island_puzzle_unrelated_event");
        if(Game1.currentLocation.NameOrUniqueName!=destination){Travel();return;}
        if(puzzleLocation is IslandShrine shrine){TickGemShrine(shrine);return;}
        if(puzzleLocation is IslandWestCave1 crystals){TickCrystalPuzzle(crystals);return;}
        if(puzzleSubmitted)return;
        PuzzleInteract("Gourmand");
    }
    private void CompleteIslandPuzzle(string kind,object evidence) {
        Current!.effects.Add(new{kind,evidence,note="核验原生谜题状态；地面奖励仍需实际拾取"});Current.completed=1;Finish("succeeded");
    }
    private void DismissPuzzleNotice() {
        if(Game1.activeClickableMenu is not DialogueBox {isQuestion:false} d)return;
        if(DateTime.UtcNow<nextInteraction)return;nextInteraction=DateTime.UtcNow.AddMilliseconds(250);d.finishTyping();if(d.transitioning||d.safetyTimer>0)return;NativeMenuInput.ClickMenu(d,new Rectangle(d.xPositionOnScreen+16,d.yPositionOnScreen+16,2,2));
    }
    private bool PuzzleInteract(string action) {
        var l=Game1.currentLocation;
        if(puzzleInteraction==null) {
            for(int y=0;y<l.Map.Layers[0].LayerHeight&&puzzleInteraction==null;y++)for(int x=0;x<l.Map.Layers[0].LayerWidth;x++)if(l.doesTileHaveProperty(x,y,"Action","Buildings")==action)try{var p=new Point(x,y);Walk(Approach(p,true));puzzleInteraction=p;break;}catch(InvalidOperationException){}
            if(puzzleInteraction==null)throw new InvalidOperationException("native_puzzle_action_unreachable:"+action);
        }
        if(!AtWalkTarget){MonitorWalk();return false;}StopWalk();Adjacent(puzzleInteraction.Value);Face(puzzleInteraction.Value);NativeMenuInput.InteractWorld(puzzleInteraction.Value);puzzleInteraction=null;return true;
    }
    private void TickGemShrine(IslandShrine shrine) {
        if(shrine.puzzleFinished.Value){CompleteIslandPuzzle("native_gem_shrine_completed",new{completed=true});return;}
        if(puzzlePendingPedestal!=null) {
            if(!puzzlePendingPedestal.match.Value) {
                if(puzzlePendingPedestal.heldObject.Value!=null)throw new InvalidOperationException("gem_direction_not_matched_observe_birds_and_recover_gem");
                if((DateTime.UtcNow-nextInteraction).TotalSeconds>3)throw new InvalidOperationException("native_pedestal_drop_not_verified");return;
            }
            int consumed=puzzleGemBefore-Game1.player.Items.Where(i=>i?.QualifiedItemId==puzzleGemId).Sum(i=>i.Stack);
            if(consumed!=1)throw new InvalidOperationException("native_pedestal_consumption_not_verified");Current!.effects.Add(new{kind="native_gem_pedestal",direction=new[]{"north","south","east","west"}[puzzleGemIndex],item=puzzleGemId,consumed});puzzleGemIndex++;puzzlePendingPedestal=null;
        }
        var pedestals=GemPedestals(shrine);while(puzzleGemIndex<4&&pedestals[puzzleGemIndex].match.Value)puzzleGemIndex++;
        if(puzzleGemIndex>=4)return;
        var pedestal=pedestals[puzzleGemIndex];var tile=pedestal.TileLocation.ToPoint();
        if(Math.Abs(Game1.player.TilePoint.X-tile.X)+Math.Abs(Game1.player.TilePoint.Y-tile.Y)>1) {
            if(DateTime.UtcNow>=nextInteraction){nextInteraction=DateTime.UtcNow.AddMilliseconds(500);Walk(Approach(tile,true));}else if(ownedController!=null)MonitorWalk();return;
        }
        StopWalk();int slot=puzzleGemSlots[puzzleGemIndex];var gem=Game1.player.Items[slot]??throw new InvalidOperationException("observed_gem_slot_changed");if(!ReferenceEquals(gem,puzzleGemItems[puzzleGemIndex]))throw new InvalidOperationException("observed_gem_slot_changed");ValidateConsumption?.Invoke(new Dictionary<Item,int>{{gem,1}},"","gem_shrine");PlayerSelection.Set(Game1.player,slot);
        puzzleGemId=gem.QualifiedItemId;puzzleGemBefore=Game1.player.Items.Where(i=>i?.QualifiedItemId==puzzleGemId).Sum(i=>i.Stack);puzzlePendingPedestal=pedestal;nextInteraction=DateTime.UtcNow;
        NativeMenuInput.InteractWorld(tile);
    }
    private void TickCrystalPuzzle(IslandWestCave1 c) {
        if(c.completed.Value){CompleteIslandPuzzle("native_crystal_puzzle_completed",new{failures=c.timesFailed.Value-puzzleFailures});return;}
        if(c.timesFailed.Value!=puzzleFailures)throw new InvalidOperationException("native_crystal_input_failed_reobserve");
        if(!c.isActivated.Value){PuzzleInteract("CrystalCaveActivate");return;}
        if(puzzleDifficulty!=c.currentDifficulty.Value){puzzleDifficulty=c.currentDifficulty.Value;observedCrystalNotes.Clear();crystalGlow.Clear();puzzleSubmitted=false;}
        foreach(var crystal in VisibleCrystals(c)) {
            float previous=crystalGlow.GetValueOrDefault(crystal.id);if(c.localPhase==1&&crystal.glowTimer>previous+1)observedCrystalNotes.Add(crystal.id);crystalGlow[crystal.id]=crystal.glowTimer;
        }
        if(puzzleSubmitted) {
            if(c.currentCrystalSequenceIndex.Value>puzzleCrystalBefore||c.netPhase.Value!=2){puzzleSubmitted=false;return;}
            if((DateTime.UtcNow-nextInteraction).TotalSeconds>3)throw new InvalidOperationException("native_crystal_press_not_observed");return;
        }
        if(c.netPhase.Value!=2)return;
        if(observedCrystalNotes.Count!=puzzleDifficulty)throw new InvalidOperationException("crystal_playback_observation_incomplete");
        int index=c.currentCrystalSequenceIndex.Value;if(index>=observedCrystalNotes.Count)return;
        if(PuzzleInteract("Crystal "+observedCrystalNotes[index])){puzzleCrystalBefore=index;puzzleSubmitted=true;nextInteraction=DateTime.UtcNow;}
    }
}
