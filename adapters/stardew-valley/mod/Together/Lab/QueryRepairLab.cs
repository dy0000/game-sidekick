using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.TerrainFeatures;
namespace Together;
public sealed partial class ModEntry {
    private Task<ModelReply>? queryLabReply;
    private Point? auditStandWall;
    private xTile.Tiles.Tile? auditStandOriginal;
    private StardewValley.Monsters.DustSpirit? combatLabMonster;
    private uint combatLabKills;
    private object QueryRepairFixture(string mode,JsonElement args) {
        // Caller enforces all three AgentLab gates. No fixture is an acceptance run.
        if(mode=="dialogue_close_probe_setup") {
            if(playerExecutor.Busy)throw new InvalidOperationException("fixture_requires_released_action");
            Game1.currentLocation.createQuestionDialogue("Leave the counter?",new[]{new Response("Leave","Leave")},"Blacksmith");
            Game1.player.CanMove=false;
            return new{fixture_only=true,can_move=Game1.player.CanMove,menu=Game1.activeClickableMenu?.GetType().Name};
        }
        if(mode=="dialogue_close_probe_read")return new{can_move=Game1.player.CanMove,dialogue_up=Game1.dialogueUp,menu=Game1.activeClickableMenu?.GetType().Name};
        if(mode=="tool_upgrade_probe_setup") {
            QueryRepairFixture("repeat_machine_setup",args);
            Game1.player.Money=30000;Game1.player.toolBeingUpgraded.Value=null;Game1.player.daysLeftForToolUpgrade.Value=0;
            for(int i=0;i<Game1.player.Items.Count;i++)Game1.player.Items[i]=null;
            Game1.player.Items[0]=ItemRegistry.Create("(T)CopperPickaxe");
            var chest=new StardewValley.Objects.Chest(true);chest.modData[WorkChestRole]="output";
            // Keep surplus for the cloned farm's existing sprinkler/bundle
            // commitments. This probe must not bypass native reservations.
            chest.GetItemsForPlayer().Add(ItemRegistry.Create("(O)335",10));Game1.getFarm().objects[new(63,21)]=chest;
            return new{fixture_only=true,money=Game1.player.Money,carried_iron=0,stored_iron=10};
        }
        if(mode=="tool_upgrade_probe_read")return new{money=Game1.player.Money,tool=Game1.player.toolBeingUpgraded.Value?.QualifiedItemId,days=Game1.player.daysLeftForToolUpgrade.Value,carried_iron=Game1.player.Items.Where(i=>i?.QualifiedItemId=="(O)335").Sum(i=>i.Stack)};
        if(mode=="mine_recovery_seed") {
            if(playerExecutor.Busy||WorkActorBusy("player"))throw new InvalidOperationException("fixture_requires_released_action");
            var mine=Game1.currentLocation as StardewValley.Locations.MineShaft??throw new InvalidOperationException("mine_fixture_required");
            mine.characters.Clear();mine.objects.Clear();mine.debris.Clear();
            Game1.timeOfDay=1000;Game1.player.health=Game1.player.maxHealth;Game1.player.Stamina=Game1.player.MaxStamina;
            for(int i=0;i<Game1.player.Items.Count;i++)Game1.player.Items[i]=null;
            Game1.player.Items[0]=ItemRegistry.Create("(W)11");Game1.player.Items[1]=ItemRegistry.Create("(T)SteelPickaxe");
            var ladder=mine.tileBeneathLadder+new Vector2(1,0);mine.createLadderAt(ladder);
            mine.characters.Add(new StardewValley.Monsters.GreenSlime(Game1.player.Position+new Vector2(128,0),1));
            // Inject only the completed child's failure. Recovery, ladder
            // selection, walking and floor transition use production execution.
            playerExecutor.Start("player.combat",JsonSerializer.SerializeToElement(new{count=1,min_health=40}));
            playerExecutor.Cancel();var failed=playerExecutor.Current!;
            failed.status="failed";failed.phase="failed";failed.error="combat_no_reachable_target";
            var job=new SemanticJob{goal="mine_trip",location=mine.NameOrUniqueName,Day=Game1.Date.TotalDays,MineFloor=mine.mineLevel,MineTarget=mine.mineLevel+1,Until=2200,Reserve=30,child_id=failed.command_id,ChildKind="mine_combat"};
            semanticJobs.Add(job.command_id,job);TickSemanticJob(job);
            return new{injected_child_failure=true,id=job.command_id,return_reason=job.MineReturnReason,child_kind=job.ChildKind,blocked=job.Excluded.Contains(MineCombatBlock(mine)),expected_level=mine.mineLevel+1};
        }
        if(mode=="combat_probe_setup") {
            PauseAutoplay("lab_combat_reach");Settings.Autonomy=false;Game1.exitActiveMenu();
            Data.Maintenance=new(){Enabled=false};Data.Business=new();Data.FarmInvestment=new();Data.Autoplay.Routine=new();
            Game1.enterMine(45);return new{setup_only=true};
        }
        if(mode=="combat_probe_spawn") {
            if(playerExecutor.Busy)throw new InvalidOperationException("fixture_requires_released_action");
            var mine=Game1.currentLocation as StardewValley.Locations.MineShaft??throw new InvalidOperationException("mine_fixture_required");
            foreach(var monster in mine.characters.OfType<StardewValley.Monsters.Monster>().ToArray())mine.characters.Remove(monster);
            mine.objects.Clear();mine.debris.Clear();
            var tiles=Enumerable.Range(3,mine.Map.Layers[0].LayerWidth-6).SelectMany(x=>Enumerable.Range(3,mine.Map.Layers[0].LayerHeight-6).Select(y=>new Point(x,y)));
            var at=tiles.Where(t=>Enumerable.Range(-2,5).All(dx=>Enumerable.Range(-2,5).All(dy=>PlayerExecutor.Passable(mine,new(t.X+dx,t.Y+dy))))).OrderBy(t=>Vector2.DistanceSquared(t.ToVector2(),Game1.player.Tile)).First();
            Game1.player.Position=new Vector2(at.X*64,(at.Y-1)*64);Game1.player.health=Game1.player.maxHealth;Game1.timeOfDay=1000;
            for(int i=0;i<Game1.player.Items.Count;i++)Game1.player.Items[i]=null;
            Game1.player.Items[0]=ItemRegistry.Create("(W)11");Game1.player.CurrentToolIndex=0;
            bool chasing=AgentToolRegistry.Text(args,"variant","chasing")=="chasing";
            combatLabMonster=new StardewValley.Monsters.DustSpirit(Game1.player.Position+new Vector2(chasing?100:128,chasing?0:-64),chasing){seenFarmer=true};
            mine.characters.Add(combatLabMonster);combatLabKills=Game1.player.stats.MonstersKilled;
            return new{fixture_only=true,variant=chasing?"chasing":"fleeing",weapon="(W)11",native_health=combatLabMonster.Health,farmer_box=Game1.player.GetBoundingBox().ToString(),enemy_box=combatLabMonster.GetBoundingBox().ToString()};
        }
        if(mode=="combat_probe_geometry") {
            var weapon=(StardewValley.Tools.MeleeWeapon)Game1.player.Items[0];var body=Game1.player.GetBoundingBox();int compared=0;
            for(int facing=0;facing<4;facing++)for(int frame=0;frame<6;frame++) {
                int x=facing==1?body.Right+48:facing==3?body.Left-48:body.Center.X,y=facing==0?body.Top-48:facing==2?body.Bottom+48:body.Center.Y;
                var one=Vector2.Zero;var two=Vector2.Zero;
                var native=weapon.getAreaOfEffect(x,y,facing,ref one,ref two,body,frame);
                if(native!=NativeScytheGeometry.Area(x,y,facing,body,frame,weapon.addedAreaOfEffect.Value,weapon.type.Value))throw new InvalidOperationException("native_melee_geometry_mismatch");compared++;
            }
            return new{compared_native_frames=compared,rng_scope="isolated AgentLab geometry comparison only; production preview never consumes RNG"};
        }
        if(mode=="combat_probe_read")return new{native_kills=Game1.player.stats.MonstersKilled-combatLabKills,enemy_health=combatLabMonster?.Health,enemy_present=combatLabMonster!=null&&Game1.currentLocation.characters.Contains(combatLabMonster),action=playerExecutor.Current};
        if(mode=="audit_machine_setup") {
            QueryRepairFixture("repeat_machine_setup",args);
            foreach(var s in SharedStorage())for(int i=0;i<s.Chest.GetItemsForPlayer().Count;i++)if(s.Chest.GetItemsForPlayer()[i]?.QualifiedItemId is "(O)380" or "(O)382")s.Chest.GetItemsForPlayer()[i]=null;
            int ore=AgentToolRegistry.Number(args,"ore",5),coal=AgentToolRegistry.Number(args,"coal",1);
            Game1.player.Items[0]=ore>0?ItemRegistry.Create("(O)380",ore):null;Game1.player.Items[1]=coal>0?ItemRegistry.Create("(O)382",coal):null;
            return new{setup_only=true};
        }
        if(mode=="audit_machine_kit") {
            var task=new ScheduledAgentTask{spec=new(){id="audit-kit-"+Guid.NewGuid().ToString("N"),actor="player",tool="player.machine",day=Game1.Date.TotalDays,args=JsonSerializer.SerializeToElement(new{mode="load",location="Farm",machine="(BC)13",item="(O)380",count=AgentToolRegistry.Number(args,"count",2)})}};
            try{var kit=DescribeKit(task);bool ready=PrepareTaskKit(task);return new{ready,needs=kit.Needs.Select(n=>new{n.Label,n.Count})};}
            catch(InvalidOperationException e){return new{ready=false,error=e.Message};}
        }
        if(mode=="audit_machine_future") {
            QueryRepairFixture("audit_machine_setup",JsonSerializer.SerializeToElement(new{ore=0,coal=1}));
            string intent="audit-future-"+Guid.NewGuid().ToString("N"),buyId=intent+"-buy";
            var buy=new ScheduledAgentTask{spec=new(){id=buyId,intent_id=intent,actor="player",tool="player.buy",day=Game1.Date.TotalDays,args=JsonSerializer.SerializeToElement(new{shop="lab-quote",item="(O)380",count=5})}};
            var load=new ScheduledAgentTask{spec=new(){id=intent+"-load",intent_id=intent,actor="player",tool="player.machine",after=new(){buyId},day=Game1.Date.TotalDays,args=JsonSerializer.SerializeToElement(new{mode="load",location="Farm",machine="(BC)13",item="(O)380",count=2})}};
            quoteEpoch=agentSaveEpoch;observedProducts["lab-quote:(O)380"]=(ItemRegistry.Create("(O)380"),1,Game1.Date.TotalDays);Data.Autoplay.Schedule.Tasks.Add(load);
            try{var kit=DescribeKit(buy);return new{needs=kit.Needs.Select(n=>new{n.Label,n.Count}),forecast_only=true,purchase_executed=false};}
            finally{Data.Autoplay.Schedule.Tasks.Remove(load);observedProducts.Remove("lab-quote:(O)380");}
        }
        if(mode is "audit_tool_store" or "audit_tool_return") {
            var farm=Game1.getFarm();var tile=new Vector2(59,20);
            if(mode=="audit_tool_store") {
                var chest=new StardewValley.Objects.Chest(true);chest.modData[WorkChestRole]="output";farm.objects[tile]=chest;
                chest.GetItemsForPlayer().Add(Game1.player.Items[0]);Game1.player.Items[0]=null;
            }else {
                var chest=(StardewValley.Objects.Chest)farm.objects[tile];var tool=chest.GetItemsForPlayer().First(i=>i is StardewValley.Tool t&&t.isScythe());
                chest.GetItemsForPlayer()[chest.GetItemsForPlayer().IndexOf(tool)]=null;Game1.player.Items[0]=tool;
            }
            return new{unchanged=CleanupProtectionUnchanged(Data.Maintenance.Orders.First(o=>o.Id=="repeat-lab"),new(65,23))};
        }
        if(mode=="audit_stand_setup") {
            QueryRepairFixture("repeat_cleanup_setup",args);QueryRepairFixture("repeat_cleanup_unprotect",args);
            var farm=Game1.getFarm();var target=new Point(65,23);var stands=new[]{new Point(65,24),new(64,23),new(66,23),new(65,22)};
            var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
            typeof(PlayerExecutor).GetField("workSlot",flags)!.SetValue(playerExecutor,0);typeof(PlayerExecutor).GetField("workSkill",flags)!.SetValue(playerExecutor,"clear");
            var method=typeof(PlayerExecutor).GetMethod("SafeSweep",flags)!;
            bool Safe(Point stand)=>(bool)method.Invoke(playerExecutor,new object[]{farm,target,stand,PlayerExecutor.StandingBox(stand)})!;
            int baseAreas=Data.FarmPolicy.Areas.Count;Point? chosen=null;
            foreach(var desired in stands) {
                Data.FarmPolicy.Areas.RemoveRange(baseAreas,Data.FarmPolicy.Areas.Count-baseAreas);
                foreach(var other in stands.Where(s=>s!=desired)) {
                    if(!Safe(other))continue;
                    bool found=false;
                    for(int x=61;x<=69&&!found;x++)for(int y=19;y<=27&&!found;y++)if(x!=target.X||y!=target.Y) {
                        Data.FarmPolicy.Areas.Add(new(){Id=$"audit-{x}-{y}",Location="Farm",X=x,Y=y,Width=1,Height=1,Enabled=true});
                        if(Safe(desired)&&!Safe(other))found=true;else Data.FarmPolicy.Areas.RemoveAt(Data.FarmPolicy.Areas.Count-1);
                    }
                }
                if(Safe(desired)&&stands.Where(s=>s!=desired).All(s=>!Safe(s))){chosen=desired;break;}
            }
            if(chosen==null)throw new InvalidOperationException("audit_single_safe_geometry_fixture_unavailable");
            var layer=farm.Map.GetLayer("Buildings");xTile.Tiles.Tile? wall=null;
            for(int x=0;x<layer.LayerWidth&&wall==null;x++)for(int y=0;y<layer.LayerHeight&&wall==null;y++)if(layer.Tiles[x,y] is {} t&&!t.TileIndexProperties.ContainsKey("Passable")&&!t.TileIndexProperties.ContainsKey("Shadow")&&!t.Properties.ContainsKey("Passable"))wall=t;
            if(wall==null)throw new InvalidOperationException("audit_wall_tile_unavailable");
            auditStandWall=chosen;auditStandOriginal=layer.Tiles[chosen.Value.X,chosen.Value.Y];
            layer.Tiles[chosen.Value.X,chosen.Value.Y]=new xTile.Tiles.StaticTile(layer,wall.TileSheet,wall.BlendMode,wall.TileIndex);
            return new{wall=new{x=chosen.Value.X,y=chosen.Value.Y},safe_geometry=stands.Select(s=>new{stand=new{x=s.X,y=s.Y},safe=Safe(s),permanent_passable=PlayerExecutor.PermanentStandPassable(farm,s)})};
        }
        if(mode=="audit_stand_remove") {
            var tile=auditStandWall??throw new InvalidOperationException("audit_wall_not_bound");Game1.getFarm().Map.GetLayer("Buildings").Tiles[tile.X,tile.Y]=auditStandOriginal;
            return new{unchanged=CleanupProtectionUnchanged(Data.Maintenance.Orders.First(o=>o.Id=="repeat-lab"),new(65,23)),permanent_passable=PlayerExecutor.PermanentStandPassable(Game1.getFarm(),tile)};
        }
        if(mode=="audit_stand_release_guards") {
            Data.FarmPolicy.Areas.RemoveAll(a=>a.Id.StartsWith("audit-",StringComparison.Ordinal));return new{setup_only=true,note="After checking wall-only cache invalidation, release narrow synthetic sweep guards for the native cleanup action."};
        }
        if(mode=="repeat_machine_setup") {
            if(playerExecutor.Busy||WorkActorBusy("player"))throw new InvalidOperationException("fixture_requires_released_action");
            PauseAutoplay("lab_repeat_machines");Settings.Autonomy=false;Game1.exitActiveMenu();
            Data.Maintenance=new(){Enabled=false};Data.Business=new();Data.FarmInvestment=new();Data.FarmPolicy=new();Data.Autoplay.Routine=new();
            var farm=Game1.getFarm();for(int x=59;x<=68;x++)for(int y=19;y<=25;y++){farm.objects.Remove(new(x,y));farm.terrainFeatures.Remove(new(x,y));}farm.debris.Clear();
            for(int i=0;i<Game1.player.Items.Count;i++)Game1.player.Items[i]=null;
            Game1.player.Items[0]=ItemRegistry.Create("(O)380",10);Game1.player.Items[1]=ItemRegistry.Create("(O)382",2);
            farm.objects[new(62,21)]=ItemRegistry.Create<StardewValley.Object>("(BC)13");farm.objects[new(64,21)]=ItemRegistry.Create<StardewValley.Object>("(BC)13");
            Game1.timeOfDay=1000;Game1.warpFarmer("Farm",61,22,false);return new{setup_only=true};
        }
        if(mode=="repeat_machine_busy") {
            var farm=Game1.getFarm();farm.objects[new(62,21)].heldObject.Value=ItemRegistry.Create<StardewValley.Object>("(O)335");farm.objects[new(62,21)].MinutesUntilReady=120;
            farm.objects[new(64,21)].heldObject.Value=null;farm.objects[new(64,21)].MinutesUntilReady=0;
            for(int i=0;i<Game1.player.Items.Count;i++)Game1.player.Items[i]=null;
            Game1.player.Items[0]=ItemRegistry.Create("(O)380",5);Game1.player.Items[1]=ItemRegistry.Create("(O)382",1);
            return new{setup_only=true};
        }
        if(mode=="repeat_machine_read") {
            var call=new AgentCall{id="repeat-machine-read",tool="machines.read",args=JsonSerializer.SerializeToElement(new{location="Farm",x=62,y=21})};
            var observed=JsonSerializer.SerializeToElement(PlayerExecutor.ReadMachines(call.args),AgentJson.Options);string? id=CaptureQuery(call,observed);
            var task=new ScheduledAgentTask{spec=new(){id="repeat-machine-kit",actor="player",tool="player.machine",day=Game1.Date.TotalDays,args=JsonSerializer.SerializeToElement(new{mode="load",location="Farm",machine="(BC)13",item="(O)380",count=20})}};
            var kit=DescribeKit(task);
            var fleet=new QueryResult{Tool="machines.read",Result=JsonSerializer.SerializeToElement(new{location="Farm",machines=Enumerable.Repeat(observed.GetProperty("machines")[0],20)})};
            var delivered=QueryResult.Pending(new[]{fleet});if(delivered.Length!=1)throw new InvalidOperationException("machine_fleet_observation_starved");
            return new{query_result_id=id,observed,observation=Data.Autoplay.Memory.Queries.First(q=>q.Id==id).Observation(),fleet_delivered=true,fleet_tokens=ContextBudget.Estimate(AgentJson.Encode(delivered)),needs=kit.Needs.Select(n=>new{n.Label,n.Count})};
        }
        if(mode=="repeat_cleanup_setup") {
            StallRegressionFixture("target_setup");var farm=Game1.getFarm();farm.objects.Remove(new(60,21));farm.debris.Clear();Game1.timeOfDay=1000;
            // Isolate this one target from nearer debris already in the cloned farm.
            Data.FarmPolicy.Areas.Clear();
            Data.FarmPolicy.Areas.Add(new(){Id="west",Location="Farm",X=0,Y=0,Width=65,Height=80,Enabled=true});
            Data.FarmPolicy.Areas.Add(new(){Id="east",Location="Farm",X=66,Y=0,Width=100,Height=80,Enabled=true});
            Data.FarmPolicy.Areas.Add(new(){Id="north",Location="Farm",X=65,Y=0,Width=1,Height=23,Enabled=true});
            Data.FarmPolicy.Areas.Add(new(){Id="south",Location="Farm",X=65,Y=24,Width=1,Height=80,Enabled=true});
            Data.Maintenance.Orders.Add(new(){Id="repeat-lab",Scopes=new(){"all"},Until=2400,Day=Game1.Date.TotalDays});
            return new{setup_only=true};
        }
        if(mode=="repeat_cleanup_read")return new{order=Data.Maintenance.Orders.First(o=>o.Id=="repeat-lab"),jobs=semanticJobs.Values.Where(j=>j.CleanupId=="repeat-lab").Select(j=>new{j.command_id,j.status,j.Attempts,j.stop_reason})};
        if(mode=="repeat_cleanup_unprotect") {
            var areas=Data.FarmPolicy.Areas;areas[0].Width=60;areas[1].X=71;areas[2].X=60;areas[2].Width=11;areas[2].Height=18;areas[3].X=60;areas[3].Y=29;areas[3].Width=11;
            var farm=Game1.getFarm();for(int x=60;x<=70;x++)for(int y=18;y<=28;y++)if(x!=65||y!=23){farm.objects.Remove(new(x,y));farm.terrainFeatures.Remove(new(x,y));}
            return new{unchanged=CleanupProtectionUnchanged(Data.Maintenance.Orders.First(o=>o.Id=="repeat-lab"),new(65,23))};
        }
        if(mode=="read")return new{actual_spent=NativePurchaseSpent(),pending=PendingQueries(),diary=DiaryContext(),schedule=AgentPlanRead(),snapshot=AgentSnapshot(),inventory=AgentToolRegistry.Inventory(),memory=AgentMemoryContext(),planting=PlantingExecutionFacts(),plans=farmPlantPlans.Values.Select(p=>new{p.Id,p.Seed,p.PossibleSeeds,verified_tiles=p.NativeCrops.Select(t=>new{tile=t.Key,crop=t.Value})}),queries=Data.Autoplay.Memory.Queries.Select(q=>new{q.Id,q.Tool,q.Delivered})};
        if(mode=="zero_energy_return_setup") {
            PauseAutoplay("lab_zero_energy_return");Game1.activeClickableMenu=null;
            var farm=Game1.getFarm();
            for(int x=56;x<=72;x++)for(int y=23;y<=27;y++){var tile=new Vector2(x,y);farm.objects.Remove(tile);farm.terrainFeatures.Remove(tile);}
            for(int x=58;x<=70;x++)farm.objects[new Vector2(x,25)]=(StardewValley.Object)ItemRegistry.Create("(O)674");
            for(int slot=5;slot<Game1.player.Items.Count;slot++)Game1.player.Items[slot]=null;
            foreach(string item in new[]{"(O)388","(O)390","(O)771","(O)92","(O)330"})Game1.player.addItemToInventory(ItemRegistry.Create(item,10));
            Game1.warpFarmer("Farm",64,26,false);Game1.player.Stamina=0;
            return new{fixture_setup=true,scope="synthetic weed barrier and bag pressure; subsequent walking stays native; never use this save for a trial",snapshot=AgentSnapshot(),inventory=AgentToolRegistry.Inventory()};
        }
        if(mode=="route"){var r=PlayerExecutor.ResolveRoute(Game1.currentLocation,AgentToolRegistry.Text(args,"destination","Farm"));return new{r.Reachable,r.Reason,r.Transitions,r.Evidence,first=r.First==null?null:new{r.First.X,r.First.Y,r.First.TargetName,r.First.TargetX,r.First.TargetY}};}
        if(mode=="route_site") {PauseAutoplay("lab_route_site");Game1.activeClickableMenu=null;Game1.warpFarmer("Town",13,85,false);return new{positioning=true};}
        if(mode=="collision_probe") {
            var l=Game1.currentLocation;var p=Game1.player;var origin=p.GetBoundingBox();
            var samples=Enumerable.Range(-24,49).SelectMany(y=>Enumerable.Range(-24,49).Select(x=>{
                var b=origin;b.Offset(x*4,y*4);return new{x=x*4,y=y*4,clear=!l.isCollidingPosition(b,Game1.viewport,true,0,false,p,false,false,false,true)};
            })).ToArray();
            return new{origin=origin.ToString(),position=p.Position.ToString(),escape=PlayerRouteController.EscapeTile()?.ToString(),samples,
                tiles=Enumerable.Range(11,6).SelectMany(x=>Enumerable.Range(83,6).Select(y=>new{x,y,action=l.doesTileHaveProperty(x,y,"Action","Buildings"),building=l.Map.GetLayer("Buildings").Tiles[x,y]?.TileIndex,back=l.Map.GetLayer("Back").Tiles[x,y]?.TileIndex}))};
        }
        if(mode=="stale_route_probe") {
            var before=Game1.player.Position;var other=Game1.getLocationFromName("FarmHouse");
            if(other==Game1.currentLocation)throw new InvalidOperationException("probe_requires_other_map");
            var controller=new PlayerRouteController(new Stack<Point>(new[]{new Point(4,4)}),other,Game1.player,new Point(4,4));
            bool ended=controller.update(Game1.currentGameTime);
            return new{ended,position_unchanged=Game1.player.Position==before,before=before.ToString(),after=Game1.player.Position.ToString()};
        }
        if(mode=="night_setup") {
            Game1.activeClickableMenu=null;Game1.timeOfDay=2300;Game1.player.addItemToInventory(ItemRegistry.Create("(O)131",1));
            Data.Business.Enabled=true;Data.Business.Automation=false;
            Data.Autoplay.TrialTargetDay=Game1.Date.TotalDays+1;Data.Autoplay.TrialTargetSleeps=Data.Autoplay.SleepDays+1;
            return new{day=Game1.Date.TotalDays,Data.Autoplay.SleepDays,inventory=AgentToolRegistry.Inventory(),shipping=Game1.getFarm().getShippingBin(Game1.player).Select(i=>i.QualifiedItemId).ToArray()};
        }
        if(mode=="shop_site") {PauseAutoplay("lab_shop_site");Game1.activeClickableMenu=null;Game1.timeOfDay=850;Game1.warpFarmer("Town",43,58,false);return new{positioning=true};}
        if(mode=="craft_setup") {PauseAutoplay("lab_known_recipe");Game1.activeClickableMenu=null;Game1.player.addItemToInventory(ItemRegistry.Create("(O)388",50));return new{setup_only=true,inventory=AgentToolRegistry.Inventory()};}
        if(mode=="seed_setup") {
            PauseAutoplay("lab_seed_setup");Game1.activeClickableMenu=null;
            if(!Game1.player.Items.Any(i=>i?.QualifiedItemId=="(O)770"))Game1.player.addItemToInventory(ItemRegistry.Create("(O)770",3));
            Game1.warpFarmer("Farm",64,18,false);
            return new{setup_only=true,inventory=AgentToolRegistry.Inventory()};
        }
        if(mode=="queries") {
            var calls=new[]{"location:SeedShop","craft:Chest","(O)472","location:FishShop","craft:Scarecrow","(O)770"}.Select((id,n)=>new AgentCall{id="read-"+n,tool="knowledge.search",args=JsonSerializer.SerializeToElement(new{id,purpose="核对对象后规划"})}).ToList();
            foreach(var call in calls)RecordToolAttempt(call,JsonSerializer.SerializeToElement(agentTools.Execute(call.tool,call.args),AgentJson.Options));
            return new{pending=PendingQueries(),snapshot=AgentSnapshot()};
        }
        if(mode=="model_query") {
            if(queryLabReply!=null&&!queryLabReply.IsCompleted)throw new InvalidOperationException("query_probe_busy");
            var delivered=JsonSerializer.SerializeToElement(PendingQueries(),AgentJson.Options);
            queryRequestIds=delivered.EnumerateArray().Select(q=>q.GetProperty("result_id").GetString()!).ToArray();
            string context=AgentJson.Encode(new{goal="这是隔离工具验证，请根据本批查询/终态观察解释下一步，调用一个world.read；不发劳动任务。",pending_queries=delivered,inventory=AgentToolRegistry.Inventory(),task_card=TaskCard(),active_actors=new[]{"player"}});
            string trace=Path.Combine(Helper.DirectoryPath,"logs",Game1.uniqueIDForThisGame.ToString(),agentSaveEpoch,"query-combination-model.jsonl");
            string file=Path.IsPathRooted(Settings.ApiKeyFile)?Settings.ApiKeyFile:Path.Combine(Helper.DirectoryPath,Settings.ApiKeyFile),model=Settings.Model;
            queryLabReply=Task.Run(()=>AutoplayModel.Ask(file,model,context,CancellationToken.None,trace,Settings.AutoplayInputTokenBudget,preferredInputTokenBudget:Settings.AutoplayPreferredInputTokenBudget));return new{started=true,trace};
        }
        if(mode=="model_result") {
            if(queryLabReply==null||!queryLabReply.IsCompleted)return new{status="running"};
            var reply=queryLabReply.GetAwaiter().GetResult();AcknowledgeQueries();return new{status="succeeded",reply.Json,reply.Tokens};
        }
        throw new InvalidOperationException("unknown_query_repair_fixture");
    }
}
