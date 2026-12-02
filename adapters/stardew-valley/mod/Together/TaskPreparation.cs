using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Objects;
using StardewValley.Tools;

namespace Together;
public sealed partial class ModEntry {
    private sealed record KitNeed(string Label,int Count,Func<Item,bool> Accept);
    private sealed record KitTransfer(Item Item,int Count,bool IntoBag);
    private sealed class KitPlan {
        public ScheduledAgentTask Task=null!;
        public string Origin="",Child="",Phase="",StorageLocation="";
        public Point OriginTile,ChestTile;
        public List<KitNeed> Needs=new();
        public List<ScheduledAgentTask> Trip=new();
        public bool KeepUnknown,Departure,Outputs,MultipleStorage;
        public HashSet<(string Location,Point Tile)> VisitedStorage=new();
        public Item? ExpectedOutput;
        public List<string> Reasons=new();
        public DateTime Started=DateTime.UtcNow;
    }
    private KitPlan? preparation;
    private readonly HashSet<string> preparedTasks=new();
    private string preparationSummary="尚无整备任务";
    private void ResetPreparation(){preparation=null;preparedTasks.Clear();preparationSummary="等待任务";Data.Autoplay.Capacity.Constraints.RemoveAll(c=>c.RootCause=="loadout_shape_unsupported:multiple_storage");}
    private List<ScheduledAgentTask> KitTrip(ScheduledAgentTask task) {
        var trip=new List<ScheduledAgentTask>{task};
        // Follow explicit same-intent dependencies only. Tool requirements are a
        // union; ordered outputs offset later consumables without creating stock.
        for(int n=0;n<3;n++) {
            // The native claim supplies a tool which is intentionally absent
            // from bag/storage until Clint hands it back. Prepare dependent
            // work after that receipt, not as a prerequisite for the claim.
            if(trip[^1].spec.tool=="player.service"&&AgentToolRegistry.Text(trip[^1].spec.args,"service")=="claim_tool")break;
            var next=Data.Autoplay.Schedule.Tasks.FirstOrDefault(t=>t.state=="queued"&&t.spec.actor=="player"&&t.spec.intent_id==task.spec.intent_id&&!trip.Contains(t)&&t.spec.after.Contains(trip[^1].spec.id)&&t.spec.day==Game1.Date.TotalDays);
            if(next==null)break;trip.Add(next);
        }
        return trip;
    }
    private void RejectKitShape(ScheduledAgentTask task,string shape) {
        string root="loadout_shape_unsupported:"+shape;RefreshCapacityVersion();
        bool repeat=Data.Autoplay.Capacity.Constraints.Any(c=>c.Actor==task.spec.actor&&c.RootCause==root&&c.CapacityVersion==Data.Autoplay.Capacity.Version);
        RecordCapacityConstraint(root,task.spec.actor);
        Data.Autoplay.Record("loadout_shape_rejected",AgentJson.Encode(new{task.spec.id,task.spec.tool,shape,root,repeat,version=Data.Autoplay.Capacity.Version,transfer_started=false}));
        throw new InvalidOperationException(repeat?"known_failure_conditions_unchanged:"+root:root);
    }
    private KitPlan DescribeKit(ScheduledAgentTask task,List<ScheduledAgentTask>? trip=null) {
        trip??=KitTrip(task);
        var plan=new KitPlan{Task=task,Trip=trip,Origin=Game1.currentLocation.NameOrUniqueName,OriginTile=Game1.player.TilePoint};
        var future=new PreparationCredits<Item>();var required=new List<KitNeed>();var toolLabels=new HashSet<string>();
        foreach(var t in trip)if(LoadoutSafety.Unsupported(t.spec.tool,AgentToolRegistry.Text(t.spec.args,"mode")) is {} shape)RejectKitShape(task,shape);
        void Tool<T>(string label) where T:Item {
            if(!toolLabels.Add(label))return;
            int best=AvailableTools<StardewValley.Tool>().Where(t=>t is T).Select(t=>t.UpgradeLevel).DefaultIfEmpty(0).Max();
            required.Add(new(label,1,i=>i is T&&(i is not StardewValley.Tool tool||tool.UpgradeLevel>=best)));
        }
        void Scythe(){if(toolLabels.Add("镰刀"))required.Add(new("镰刀",1,i=>i is Tool tool&&tool.isScythe()));}
        void Weapon(){
            if(!toolLabels.Add("防身武器"))return;
            var best=AvailableTools<MeleeWeapon>().Where(w=>!w.isScythe()).OrderByDescending(w=>w.maxDamage.Value).ThenByDescending(w=>w.minDamage.Value).FirstOrDefault();
            required.Add(new("防身武器",1,i=>i is MeleeWeapon w&&!w.isScythe()&&(best==null||w.maxDamage.Value>=best.maxDamage.Value&&w.minDamage.Value>=best.minDamage.Value)));
        }
        void Id(string id,int count){if(id.Length>0&&count>0)plan.Needs.Add(new(id,count,i=>i.QualifiedItemId==id));}
        foreach(var t in trip) {
            plan.Needs=new();
            var a=t.spec.args;string tool=t.spec.tool,goal=AgentToolRegistry.Text(a,"goal");int count=Math.Max(1,AgentToolRegistry.Number(a,"count",1));
            if(tool is "player.darts" or "player.island_puzzle" or "player.tailor" or "player.dye" or "player.appearance" or "player.furniture" or "player.shoot" or "player.bomb" or "player.building" or "player.animal_door" or "player.gate" or "player.shrine") {
                // These native workflows bind observed inventory slots/targets themselves. Preserve the
                // carried kit and slot identities instead of packing away their declared inputs.
                plan.KeepUnknown=true;
                if(tool=="player.shrine") {
                    string mode=AgentToolRegistry.Text(a,"mode");if(mode=="doves")Id("(O)74",1);if(mode=="night_monsters")Id("(O)203",1);
                }
                if(tool is "player.tailor" or "player.furniture")plan.Outputs=true;
            }else if(tool=="player.build") {
                plan.KeepUnknown=true; // Construction only withdraws declared materials; never unload unrelated cargo.
                var build=PlayerExecutor.ReadBuildNeeds(AgentToolRegistry.Text(a,"blueprint"));
                string? funds=ConstructionBudget.Funds(build.Cost,AgentToolRegistry.Number(a,"budget",0),AgentToolRegistry.Number(a,"keep_gold",0),Game1.player.Money);
                if(funds!=null)throw new InvalidOperationException(funds);
                foreach(var material in build.Materials)Id(material.Key,material.Value);
            }else if(tool=="work.run") {
                switch(goal) {
                    case "plant":
                        if(!farmPlantPlans.TryGetValue(AgentToolRegistry.Text(a,"plan_id"),out var field)||field.Day!=Game1.Date.TotalDays||field.Epoch!=agentSaveEpoch)throw new InvalidOperationException("read_farm_plan_first");
                        var location=Game1.getLocationFromName(field.Location)??throw new InvalidOperationException("planting_location_missing");
                        var tiles=field.PreparationTiles.Concat(field.Tiles).Distinct().Select(t=>new Vector2(t.X,t.Y)).ToArray();
                        if(tiles.Any(v=>location.terrainFeatures.GetValueOrDefault(v) is not StardewValley.TerrainFeatures.HoeDirt))Tool<Hoe>("锄头");
                        if(tiles.Any(v=>location.terrainFeatures.GetValueOrDefault(v) is StardewValley.TerrainFeatures.HoeDirt soil?soil.state.Value!=1:!(Game1.IsRainingHere(location)&&location.IsOutdoors)))Tool<WateringCan>("水壶");
                        foreach(var v in tiles) {
                            if(location.terrainFeatures.GetValueOrDefault(v) is StardewValley.TerrainFeatures.Tree)Tool<Axe>("斧头");
                            if(!location.objects.TryGetValue(v,out var obstacle))continue;
                            if(obstacle.IsTwig())Tool<Axe>("斧头");else if(obstacle.BaseName=="Stone")Tool<Pickaxe>("镐");else if(obstacle.IsWeeds())Scythe();
                        }
                        int unplanted=field.Tiles.Count(t=>Game1.getLocationFromName(field.Location)?.terrainFeatures.GetValueOrDefault(new(t.X,t.Y)) is not StardewValley.TerrainFeatures.HoeDirt {crop:not null});
                        Id(field.Seed,unplanted);Id(field.Fertilizer,unplanted);break;
                    case "cleanup":if(AvailableTool<Axe>())Tool<Axe>("斧头");if(AvailableTool<Pickaxe>())Tool<Pickaxe>("镐");if(AvailableTools<StardewValley.Tool>().Any(t=>t.isScythe()))Scythe();plan.Outputs=true;break;
                    case "wood":Tool<Axe>("斧头");plan.Outputs=true;plan.ExpectedOutput=ItemRegistry.Create("(O)388");break;
                    case "stone":case "hardwood":case "resource":
                        if(goal=="hardwood")Tool<Axe>("斧头");else Tool<Pickaxe>("镐");plan.Outputs=true;plan.ExpectedOutput=ItemRegistry.Create(goal=="stone"?"(O)390":goal=="hardwood"?"(O)709":AgentToolRegistry.Text(a,"item"));break;
                    case "fiber":Scythe();plan.Outputs=true;plan.ExpectedOutput=ItemRegistry.Create("(O)771");break;
                    case "water":case "refill":Tool<WateringCan>("水壶");break;
                    case "clear_dead":Scythe();break;
                    case "harvest":
                        var harvestLocation=Game1.getLocationFromName(AgentToolRegistry.Text(a,"location"))??Game1.currentLocation;
                        if(harvestLocation.terrainFeatures.Values.OfType<StardewValley.TerrainFeatures.HoeDirt>().Any(soil=>soil.readyForHarvest()&&soil.crop?.GetHarvestMethod()==StardewValley.GameData.Crops.HarvestMethod.Scythe))Scythe();
                        plan.Outputs=true;break;
                    case "forage":case "animal_collect":plan.Outputs=true;break;
                    case "milk":Tool<MilkPail>("奶桶");plan.Outputs=true;break;
                    case "shear":Tool<Shears>("剪刀");plan.Outputs=true;break;
                    case "fish":Tool<FishingRod>("鱼竿");plan.Outputs=true;plan.Departure=true;break;
                    case "mine_trip":case "volcano_trip":Tool<Pickaxe>("镐");Weapon();Tool<WateringCan>("水壶");plan.Outputs=true;plan.Departure=true;break;
                    case "feed":case "pet":break;
                    default:plan.KeepUnknown=true;break;
                }
            }else if(tool is "player.craft" or "player.cook") {
                string recipeName=AgentToolRegistry.Text(a,"recipe");bool cooking=tool=="player.cook";
                if(!(cooking?Game1.player.cookingRecipes:Game1.player.craftingRecipes).ContainsKey(recipeName))throw new InvalidOperationException("recipe_not_known");
                var recipe=new CraftingRecipe(recipeName,cooking);
                foreach(var need in recipe.recipeList){string ingredient=need.Key;plan.Needs.Add(new("配方材料:"+ingredient,checked(need.Value*count),i=>CraftingRecipe.ItemMatchesForCrafting(i,ingredient)));}
                // Seasoning changes the native output quality; preserve it rather
                // than promising a lower-quality output or eating the last unit.
                if(cooking)Id("(O)917",Game1.player.Items.Where(i=>i?.QualifiedItemId=="(O)917").Sum(i=>i.Stack));
            }else if(tool=="player.machine") {
                if(AgentToolRegistry.Text(a,"mode","collect")=="load") {
                    var sources=Game1.player.Items.Where(i=>i!=null).Concat(SharedStorage().Where(s=>!s.Chest.GetMutex().IsLocked()).SelectMany(s=>s.Chest.GetItemsForPlayer().Where(i=>i!=null))).ToArray();
                    int MachineStock(string id) {
                        var sample=ItemRegistry.Create(id);
                        int physical=Math.Max(0,sources.Where(i=>i.QualifiedItemId==id).Sum(i=>i.Stack)-required.Where(n=>n.Accept(sample)).Sum(n=>n.Count));
                        return physical+future.Available(i=>i.QualifiedItemId==id);
                    }
                    foreach(var need in PlayerExecutor.MachinePreparationNeeds(a,sources,MachineStock))Id(need.Key,need.Value);
                    plan.KeepUnknown=true;
                }else plan.Outputs=true;
            }else if(tool=="festival.desert_challenge"||tool=="player.festival_visit") {
                if(AgentToolRegistry.Text(a,"activity") is "trout" or "squid" or "submarine"||AgentToolRegistry.Text(a,"challenge")=="willy")Tool<FishingRod>("鱼竿");
                if(AgentToolRegistry.Text(a,"challenge")=="marlon"){Tool<Pickaxe>("镐");required.Add(new("武器",1,i=>i is MeleeWeapon w&&!w.isScythe()));}
                plan.Outputs=true;plan.KeepUnknown=true;
            }else if(tool=="player.ship_items"&&a.TryGetProperty("items",out var shipping)&&shipping.ValueKind==JsonValueKind.Array) {
                plan.KeepUnknown=true;
                foreach(var line in shipping.EnumerateArray()) {
                    string id=AgentToolRegistry.Text(line,"item");int quantity=AgentToolRegistry.Number(line,"count",0),quality=AgentToolRegistry.Number(line,"quality",0);
                    if(id.Length>0&&quantity>0)plan.Needs.Add(new("出货:"+id,quantity,i=>i.QualifiedItemId==id&&i.Quality>=quality));
                }
            }else if(tool is "player.buy" or "player.procure") {
                plan.Outputs=true;plan.ExpectedOutput=AgentToolRegistry.Text(a,"item") is {Length:>0} id?ItemRegistry.Create(id,count):null;
                Id(AgentToolRegistry.Text(a,"trade_item"),AgentToolRegistry.Number(a,"trade_budget",0));
                if(AgentToolRegistry.Text(a,"shop")=="ClintUpgrade"&&plan.ExpectedOutput is Tool upgraded) {
                    // The upgrade consumes the previous tool as well as bars.
                    // Packing must not deposit that tool while fetching its fee.
                    plan.KeepUnknown=true;
                    plan.Needs.Add(new("待升级工具",1,i=>i is Tool previous&&previous.GetType()==upgraded.GetType()&&previous.UpgradeLevel+1==upgraded.UpgradeLevel));
                }
            }else if(tool is "player.stroll" or "player.move" or "player.travel" or "player.service" or "player.upgrade_backpack") {
                plan.Departure=tool=="player.travel";if(trip.Count==1)plan.KeepUnknown=true;
                if(tool=="player.service"&&AgentToolRegistry.Text(a,"service")=="claim_tool")plan.KeepUnknown=true;
                if(tool=="player.service"&&AgentToolRegistry.Text(a,"service")=="geodes") {
                    plan.KeepUnknown=true;
                    // Clint only offers Process when a real geode is carried.
                    plan.Needs.Add(new("打开晶球服务所需晶球",1,i=>Utility.IsGeode(i)));
                }
                if(tool=="player.service"&&AgentToolRegistry.Text(a,"service")=="upgrade_tools") {
                    plan.KeepUnknown=true;
                    if(AvailableTool<Axe>())Tool<Axe>("斧头");
                    if(AvailableTool<Pickaxe>())Tool<Pickaxe>("镐");
                }
                // 去木匠柜台下单也是建造，材料必须随身。否则同一趟行程里的
                // player.travel 会把刚取出的木材石头当成"无关货物"存回共享箱，
                // 角色空手到柜台，只能反复撞 construction_material_missing。
                if(tool=="player.service"&&AgentToolRegistry.Text(a,"service") is "build" or "upgrade_house"&&AgentToolRegistry.Text(a,"blueprint") is {Length:>0} blueprintId) {
                    plan.KeepUnknown=true;
                    try{foreach(var material in PlayerExecutor.ReadBuildNeeds(blueprintId).Materials)Id(material.Key,material.Value);}catch(InvalidOperationException){plan.KeepUnknown=true;}
                }
            }else if(tool is "player.sleep" or "player.read_mail" or "player.watch_tv" or "player.collect_home_gifts") { }
            else if(tool=="player.place_facility") {if(!a.TryGetProperty("from_x",out _))Id(AgentToolRegistry.Text(a,"item"),1);else plan.KeepUnknown=true;}
            else if(tool=="player.social"&&AgentToolRegistry.Text(a,"mode")=="deliver") {
                // Carried deliveries must not deposit surplus stacks or shift a
                // selected slot. Dependent actions bind only when dispatched,
                // after their earlier withdrawal/production has really finished.
                plan.KeepUnknown=true;
                if(ReferenceEquals(t,task)) {
                    // Declare cargo only. Quest/NPC acceptance belongs to the
                    // social executor, rather than repeating it in preparation.
                    var quest=NativeQuestIdentity.Find(AgentToolRegistry.Text(a,"quest_id"));int slot=AgentToolRegistry.Number(a,"slot",-1);
                    Item? carried=quest is StardewValley.Quests.ItemDeliveryQuest&&slot>=0&&slot<Game1.player.Items.Count?Game1.player.Items[slot]:
                        quest is StardewValley.Quests.LostItemQuest lost?Game1.player.Items.FirstOrDefault(i=>i?.QualifiedItemId==lost.ItemId.Value):null;
                    int quantity=quest is StardewValley.Quests.ItemDeliveryQuest delivery?delivery.number.Value:1;
                    if(carried!=null&&quantity>0)plan.Needs.Add(new("交付:"+carried.QualifiedItemId,quantity,i=>ReferenceEquals(i,carried)));
                }
            }else if(tool=="player.order_donate") {
                var order=Game1.player.team.specialOrders.FirstOrDefault(o=>o.questKey.Value==AgentToolRegistry.Text(a,"order")&&o.UsesDropBox(AgentToolRegistry.Text(a,"dropbox")))??throw new InvalidOperationException("active_order_dropbox_required");
                foreach(var i in Game1.player.Items.Where(i=>i!=null&&order.GetAcceptCount(i)>0))plan.Needs.Add(new("交付:"+i.QualifiedItemId,Math.Min(i.Stack,order.GetAcceptCount(i)),other=>ReferenceEquals(i,other)));
                plan.KeepUnknown=true;
            }else {plan.KeepUnknown=true;}
            foreach(var need in plan.Needs){int net=future.Require(need.Count,need.Accept);if(net>0)required.Add(need with{Count=net});}
            // Only dependencies earlier in this trip can supply later requirements.
            // Native execution will re-read stocks before each task starts.
            if(tool is "player.buy" or "player.procure") {
                string id=AgentToolRegistry.Text(a,"item");
                if(quoteEpoch==agentSaveEpoch&&observedProducts.TryGetValue(AgentToolRegistry.Text(a,"shop")+":"+id,out var q)&&q.Day==Game1.Date.TotalDays)future.Produce(q.Item,checked(count*q.Units));
            }else if(tool is "player.craft" or "player.cook") {
                var recipe=new CraftingRecipe(AgentToolRegistry.Text(a,"recipe"),tool=="player.cook");var output=recipe.createItem();future.Produce(output,checked(output.Stack*count));
            }
        }
        plan.Needs=required;
        // Do not require food to exist. Keep a bounded amount of an already
        // allowed food; never take a quest/bundle reservation as travel food.
        var food=Game1.player.Items.OfType<StardewValley.Object>().Where(i=>i.Edibility>0&&CanConsumeOne(i)&&!Facts.Bundles.Any(b=>!b.Complete&&b.Missing.Any(m=>m.Item==i.QualifiedItemId))).OrderByDescending(i=>i.staminaRecoveredOnConsumption()).FirstOrDefault();
        // Explicit cargo already owns this stock (e.g. an edible flower being
        // shipped). Do not require a second copy of it as optional travel food.
        if(food!=null&&!plan.Needs.Any(need=>need.Accept(food)))Id(food.QualifiedItemId,Math.Min(food.Stack,(int)Math.Ceiling((plan.Departure?80:40)/(double)Math.Max(1,food.staminaRecoveredOnConsumption()))));
        plan.Departure=plan.Departure||trip.Any(t=>AgentToolRegistry.Text(t.spec.args,"location") is {Length:>0} location&&location!=plan.Origin);
        return plan;
    }
    private Dictionary<Item,int> AllocateKit(KitPlan plan,IEnumerable<Item> sources,out List<string> missing) {
        var keep=new Dictionary<Item,int>(ReferenceEqualityComparer.Instance);missing=new();var items=sources.ToArray();
        foreach(var need in plan.Needs) {
            int left=need.Count;
            foreach(var i in items.Where(need.Accept)) {
                int take=Math.Min(left,Math.Max(0,i.Stack-keep.GetValueOrDefault(i)));if(take>0){keep[i]=keep.GetValueOrDefault(i)+take;left-=take;}if(left==0)break;
            }
            if(left>0)missing.Add(need.Label+" 缺 "+left);
        }
        return keep;
    }
    private static bool KitStorable(Item item)=>item is Tool||item is StardewValley.Object o&&!o.questItem.Value&&!o.IsRecipe;
    private bool KitProtected(Item item)=>ConsumptionRequirements(protectProgress:true).Any(r=>r.Quality<=item.Quality&&(r.Item==item.QualifiedItemId||r.Item==item.Category.ToString()));
    private (PackingResult Result,List<KitTransfer> Transfers) PackKit(KitPlan plan,Chest chest) {
        var bag=Game1.player.Items.Where(i=>i!=null).ToArray();var stored=chest.GetItemsForPlayer().Where(i=>i!=null).ToArray();
        var keep=AllocateKit(plan,bag.Concat(stored),out var missing);
        if(missing.Count>0&&!plan.MultipleStorage)return(new(false,Array.Empty<PackingMove>(),"loadout_missing:"+string.Join(";",missing)),new());
        var transfers=new List<KitTransfer>();
        foreach(var item in bag)if(!plan.KeepUnknown&&KitStorable(item)&&!KitProtected(item)&&!(item is MeleeWeapon weapon&&!weapon.isScythe()&&StoreCount(item)==0)&&item.Stack>keep.GetValueOrDefault(item))transfers.Add(new(item,item.Stack-keep.GetValueOrDefault(item),false));
        foreach(var item in stored)if(keep.GetValueOrDefault(item)>0)transfers.Add(new(item,keep[item],true));
        var a=new CapacityAdapter(Game1.player,stored);
        var other=new CapacitySnapshot(chest.GetActualCapacity(),stored.Select(i=>(a.Key(i),i.Stack,a.Limit(i),false)));
        // Deposits are optional. A nearly full chest should not reject a useful
        // subset that frees enough space; all required withdrawals remain mandatory.
        var deposits=transfers.Where(t=>!t.IntoBag).OrderByDescending(t=>t.Count==t.Item.Stack).ThenByDescending(t=>t.Count).ToArray();
        var withdrawals=transfers.Where(t=>t.IntoBag).ToArray();
        PackingResult result=new(false,Array.Empty<PackingMove>(),"loadout_intermediate_capacity_or_stock_blocked");
        for(int count=deposits.Length;count>=0;count--) {
            var chosen=deposits.Take(count).Concat(withdrawals).ToArray();
            var moves=chosen.Select((t,n)=>new PackingMove(n.ToString(),t.IntoBag,a.Key(t.Item),t.Count,a.Limit(t.Item))).ToArray();
            result=LoadoutPlan.Arrange(a.Snapshot,other,moves);
            if(result.Feasible)return(result,result.Moves.Select(m=>chosen[int.Parse(m.Id)]).ToList());
        }
        return(result,new());
    }
    private bool PrepareTaskKit(ScheduledAgentTask task) {
        if(task.spec.actor!="player"||preparedTasks.Contains(task.spec.id))return true;
        if(task.spec.tool=="player.discard")return true;
        if(task.spec.tool=="player.place_facility"&&task.spec.args.TryGetProperty("from_x",out _))return true;
        if(task.spec.tool=="work.run"&&AgentToolRegistry.Text(task.spec.args,"goal") is "store" or "withdraw" or "storage_expand")return true;
        if(task.spec.tool is "player.sleep" or "player.collect_home_gifts")return true;
        var trip=KitTrip(task);
        // An unsupported future task must not veto the current task. The
        // successor will validate its own kit when it becomes dispatchable.
        var unsupportedTail=trip.FindIndex(1,t=>LoadoutSafety.Unsupported(t.spec.tool,AgentToolRegistry.Text(t.spec.args,"mode"))!=null);
        if(unsupportedTail>=0)trip.RemoveRange(unsupportedTail,trip.Count-unsupportedTail);
        var bag=Game1.player.Items.Where(i=>i!=null).ToArray();
        var stores=SharedStorage().ToArray();
        var plan=DescribeKit(task,trip);
        AllocateKit(plan,bag,out var missing);
        bool Sufficient(IEnumerable<Item> items){AllocateKit(plan,items,out var absent);return absent.Count==0;}
        var stock=stores.Select(s=>s.Chest.GetItemsForPlayer().Where(i=>i!=null).ToArray()).ToArray();
        bool oneStorageSuffices=missing.Count==0||stock.Any(items=>Sufficient(bag.Concat(items)));
        if(trip.Count>1&&!oneStorageSuffices) {
            plan=DescribeKit(task,new List<ScheduledAgentTask>{task});
            AllocateKit(plan,bag,out missing);
            oneStorageSuffices=missing.Count==0||stock.Any(items=>Sufficient(bag.Concat(items)));
        }
        plan.MultipleStorage=!oneStorageSuffices&&Sufficient(bag.Concat(stock.SelectMany(items=>items)));
        if(Game1.activeClickableMenu!=null) {
            if(missing.Count>0&&plan.Trip.Any(t=>t.spec.tool=="player.build"))throw new InvalidOperationException("construction_material_missing");
            return true;
        }
        bool shortage=plan.Outputs&&(plan.ExpectedOutput==null?CapacityAdapter.Of(Game1.player).FreeSlots==0:!CapacityAdapter.CanReceive(Game1.player,plan.ExpectedOutput));
        // A consuming task may already fit with a full bag. Let its ordered
        // native capacity model decide; don't demand a cosmetic empty slot.
        if(task.spec.tool is "player.craft" or "player.cook"&&missing.Count==0)shortage=CapacityAdmission(task.spec.tool,task.spec.args) is {Feasible:false};
        // Proximity is not a reason to unload. Continue a fully equipped task
        // while its predicted output fits; ordinary work owns any later full-bag detour.
        var needed=AllocateKit(plan,bag,out _);
        bool unload=plan.Departure&&!plan.KeepUnknown&&bag.Any(i=>i is not Tool&&KitStorable(i)&&!KitProtected(i)&&i.Stack>needed.GetValueOrDefault(i));
        if(missing.Count==0&&!shortage&&!unload){preparedTasks.Add(task.spec.id);return true;}
        var candidates=KitStorageCandidates(plan,missing.Count>0,shortage,unload,out var excluded);
        if(candidates.Count==0) {
            Data.Autoplay.Record("loadout_checked",AgentJson.Encode(new{task.spec.id,missing,shortage,excluded,decision=missing.Count==0?"continue_native_capacity_or_relief":"blocked_missing_kit"}));
            if(missing.Count>0)throw new InvalidOperationException(plan.Trip.Any(t=>t.spec.tool=="player.build")?"construction_material_missing":"loadout_missing:"+string.Join(";",missing));
            preparedTasks.Add(task.spec.id);return true;
        }
        var best=candidates.OrderBy(c=>c.Cost).First();plan.StorageLocation=best.Location.NameOrUniqueName;plan.ChestTile=best.Tile.ToPoint();plan.Phase="to_storage";preparation=plan;
        preparationSummary="整备：去仓库存无关物资、取本次所需";
        Data.Autoplay.Record("loadout_started",AgentJson.Encode(new{task.spec.id,origin=plan.Origin,storage=plan.StorageLocation,tile=plan.ChestTile,needs=plan.Needs.Select(n=>new{n.Label,n.Count}),missing,shortage,unload,estimated_path=best.Cost,excluded,multiple_storage=plan.MultipleStorage}));
        return false;
    }
    private List<(GameLocation Location,Vector2 Tile,Chest Chest,int Cost)> KitStorageCandidates(KitPlan plan,bool missing,bool shortage,bool unload,out List<string> excluded) {
        var candidates=new List<(GameLocation Location,Vector2 Tile,Chest Chest,int Cost)>();excluded=new();
        foreach(var s in SharedStorage()) {
            if(plan.VisitedStorage.Contains((s.Location.NameOrUniqueName,s.Tile.ToPoint())))continue;
            if(unload&&!missing&&!shortage&&s.Location.NameOrUniqueName!=plan.Origin)continue;
            if(s.Chest.GetMutex().IsLocked()){excluded.Add("storage_busy");continue;}
            var pack=PackKit(plan,s.Chest);if(!pack.Result.Feasible){excluded.Add(pack.Result.Reason);continue;}
            if(pack.Transfers.Count==0)continue;
            // A partial visit must actually supply the outstanding kit. Deposits
            // alone cannot send the actor wandering through unrelated chests.
            if(missing&&plan.MultipleStorage&&!pack.Transfers.Any(t=>t.IntoBag))continue;
            int cost;
            if(s.Location==Game1.currentLocation){var stand=WorkStand(s.Location,s.Tile.ToPoint());if(!stand.HasValue){excluded.Add("storage_unreachable");continue;}var path=PlayerExecutor.PreviewPath(s.Location,stand.Value);if(path==null&&stand.Value!=Game1.player.TilePoint){excluded.Add("storage_unreachable");continue;}cost=path?.Count??0;}
            else {if(PlayerExecutor.NextExit(Game1.currentLocation,s.Location.NameOrUniqueName)==null){excluded.Add("storage_route_unavailable");continue;}cost=100;}
            if(!missing&&!shortage&&!plan.Departure&&cost>6)continue;
            candidates.Add((s.Location,s.Tile,s.Chest,cost));
        }
        return candidates;
    }
    private bool TickTaskPreparation() {
        var p=preparation;if(p==null)return false;
        Chest? transferChest=null;KitItem[]? transferBefore=null;bool transferring=false;
        try {
            if(p.Task.Terminal){if(p.Child.Length>0&&playerExecutor.Current?.command_id==p.Child)playerExecutor.Cancel();preparation=null;return true;}
            if(p.Task.spec.day!=Game1.Date.TotalDays||Game1.timeOfDay>p.Task.spec.deadline)throw new InvalidOperationException("loadout_parent_cancelled_or_expired");
            if((DateTime.UtcNow-p.Started).TotalSeconds>150)throw new InvalidOperationException("loadout_route_timeout");
            if(p.Child.Length>0) {
                var action=playerExecutor.Current;if(action?.command_id!=p.Child)throw new InvalidOperationException("loadout_child_replaced");
                if(action.status=="running")return true;if(action.status!="succeeded")throw new InvalidOperationException(action.error??"loadout_move_failed");p.Child="";
            }
            if(Game1.activeClickableMenu!=null||Game1.fadeToBlack||!Game1.player.CanMove)return true;
            void Move(string skill,object args){var r=JsonSerializer.SerializeToElement(playerExecutor.Start(skill,JsonSerializer.SerializeToElement(args)),AgentJson.Options);p.Child=r.GetProperty("command_id").GetString()!;}
            if(p.Phase=="return") {
                if(p.Departure){preparedTasks.Add(p.Task.spec.id);preparation=null;preparationSummary="出行整备完成，从仓库继续原行程";Data.Autoplay.Record("loadout_completed",AgentJson.Encode(new{p.Task.spec.id,departure=true}));return false;}
                if(Game1.currentLocation.NameOrUniqueName!=p.Origin){Move("player.travel",new{location=p.Origin});return true;}
                if(Game1.player.TilePoint!=p.OriginTile){Move("player.move",new{x=p.OriginTile.X,y=p.OriginTile.Y});return true;}
                preparedTasks.Add(p.Task.spec.id);preparation=null;preparationSummary="整备完成，继续原任务";Data.Autoplay.Record("loadout_completed",AgentJson.Encode(new{p.Task.spec.id}));return false;
            }
            if(Game1.currentLocation.NameOrUniqueName!=p.StorageLocation){Move("player.travel",new{location=p.StorageLocation});return true;}
            if(!Game1.currentLocation.objects.TryGetValue(p.ChestTile.ToVector2(),out var obj)||obj is not Chest chest||!OutputChest(chest))throw new InvalidOperationException("loadout_storage_changed");
            if(chest.GetMutex().IsLocked())throw new InvalidOperationException("loadout_storage_busy");
            if(Math.Abs(Game1.player.TilePoint.X-p.ChestTile.X)+Math.Abs(Game1.player.TilePoint.Y-p.ChestTile.Y)>1){var at=WorkStand(Game1.currentLocation,p.ChestTile)??throw new InvalidOperationException("loadout_storage_unreachable");Move("player.move",new{x=at.X,y=at.Y});return true;}
            // Revalidate before the first transfer: stock may have changed while walking.
            foreach(var t in p.Trip)if(LoadoutSafety.Unsupported(t.spec.tool,AgentToolRegistry.Text(t.spec.args,"mode")) is {} shape)RejectKitShape(p.Task,shape);
            var pack=PackKit(p,chest);if(!pack.Result.Feasible)throw new InvalidOperationException(pack.Result.Reason);
            var before=KitInventoryEvidence(chest);transferChest=chest;transferBefore=before;transferring=true;Data.Autoplay.Record("loadout_transfer_before",AgentJson.Encode(new{p.Task.spec.id,before}));var rows=new List<object>();
            foreach(var move in pack.Transfers) {
                var src=move.IntoBag?chest.GetItemsForPlayer():Game1.player.Items;
                int index=src.IndexOf(move.Item);if(index<0||src[index].Stack<move.Count)throw new InvalidOperationException("loadout_stock_changed");
                // Preserve identity for tools/attachments. Partial ordinary stacks
                // use a native clone. Only accepted units leave their source.
                bool whole=move.Count==move.Item.Stack;var item=whole?move.Item:move.Item.getOne();item.Stack=move.Count;
                if(whole)src[index]=null;else move.Item.Stack-=move.Count;
                var remainder=move.IntoBag?Game1.player.addItemToInventory(item):chest.addItem(item);
                int left=remainder?.Stack??0;
                if(left>0){if(whole)src[index]=remainder;else move.Item.Stack+=left;}
                rows.Add(new{item=item.QualifiedItemId,quality=item.Quality,count=move.Count-left,into_bag=move.IntoBag});
                if(left>0)throw new InvalidOperationException("loadout_native_capacity_changed");
                ProbeLoadoutInterruption(rows.Count);
            }
            var after=KitInventoryEvidence(chest);
            Data.Autoplay.Record("loadout_transferred",AgentJson.Encode(new{p.Task.spec.id,before,after,transfers=rows}));
            var expectedStock=KitTotals(before);var actualStock=KitTotals(after);
            if(!InventoryBalance.NoLoss(expectedStock,actualStock))throw new InvalidOperationException("loadout_conservation_failed");
            var extra=InventoryBalance.Gains(expectedStock,actualStock);
            if(extra.Count>0)Data.Autoplay.Record("loadout_additional_stock",AgentJson.Encode(new{p.Task.spec.id,items=extra,attribution="unassigned",resume_policy="continue_with_actual_stock"}));
            Data.Autoplay.Memory.Diary.Transfers(p.Task.spec.id+":loadout:"+p.StorageLocation+":"+p.ChestTile+":"+FailureKnowledge.Hash(AgentJson.Encode(before)),JsonSerializer.SerializeToElement(rows),Game1.Date.TotalDays,Game1.timeOfDay,p.StorageLocation+":"+p.ChestTile);
            transferring=false;p.VisitedStorage.Add((p.StorageLocation,p.ChestTile));
            AllocateKit(p,Game1.player.Items.Where(i=>i!=null),out var remaining);
            if(remaining.Count>0) {
                var next=KitStorageCandidates(p,true,false,false,out var excluded).OrderBy(c=>c.Cost).FirstOrDefault();
                if(next.Chest==null)throw new InvalidOperationException("loadout_missing:"+string.Join(";",remaining));
                p.StorageLocation=next.Location.NameOrUniqueName;p.ChestTile=next.Tile.ToPoint();p.Phase="to_storage";
                preparationSummary="材料分箱，继续取余下所需";
                Data.Autoplay.Record("loadout_next_storage",AgentJson.Encode(new{p.Task.spec.id,storage=p.StorageLocation,tile=p.ChestTile,remaining,excluded}));
            }else {p.Phase="return";preparationSummary="已完成真实存取，返回原任务";}
        }catch(Exception e){
            var task=p.Task;preparation=null;string reason=LoadoutSafety.Normalize(e.Message);preparationSummary="整备阻碍："+reason;
            KitItem[]? after=null;bool? conserved=null;string verificationError="";
            if(transferring) {
                try {
                    var location=Game1.getLocationFromName(p.StorageLocation);
                    if(transferBefore==null||transferChest==null||location==null||!location.objects.TryGetValue(p.ChestTile.ToVector2(),out var live)||!ReferenceEquals(live,transferChest))throw new InvalidOperationException("transfer_container_identity_unverifiable");
                    after=KitInventoryEvidence(transferChest);
                    conserved=InventoryBalance.NoLoss(KitTotals(transferBefore),KitTotals(after));
                }catch(Exception verify){verificationError=verify.Message;}
            }
            Data.Autoplay.Record("loadout_failed",AgentJson.Encode(new{task.spec.id,reason,phase=p.Phase,transferring,before=transferBefore,after,conserved,verification_error=verificationError,disposition=transferring&&LoadoutSafety.MustStop(reason,conserved)?"stop_conservation":"abandon_replan_actual_stock"}));
            if(transferring&&LoadoutSafety.MustStop(reason,conserved)){PauseAutoplay("loadout_conservation_failed:"+reason+":"+verificationError);return true;}
            // Accepted native transfers remain accepted. Never undo them to match
            // the plan: the next task reads actual stocks and plans from scratch.
            if(transferring)RefreshCapacityVersion();
            CompleteScheduled(task,JsonSerializer.SerializeToElement(new{status="failed",error=reason,conserved,inventory=after,resume_policy="replan_actual_stock"}));
        }
        return true;
    }
    private string labLoadoutFault="";
    private void ProbeLoadoutInterruption(int moved) {
        if(moved!=1||labLoadoutFault.Length==0)return;
        if(!Settings.EnableLab||!Context.IsWorldReady||Game1.player.Name!="AgentLab")throw new InvalidOperationException("lab_fault_gate_denied");
        string fault=labLoadoutFault;labLoadoutFault="";throw new InvalidOperationException(fault);
    }
    private sealed record KitItem(string Container,int Slot,string Id,int Quality,int Count);
    private static KitItem[] KitInventoryEvidence(Chest chest)=>Game1.player.Items.Select((i,n)=>(i,n)).Where(x=>x.i!=null).Select(x=>new KitItem("player",x.n,x.i.QualifiedItemId,x.i.Quality,x.i.Stack)).Concat(chest.GetItemsForPlayer().Select((i,n)=>(i,n)).Where(x=>x.i!=null).Select(x=>new KitItem("chest",x.n,x.i.QualifiedItemId,x.i.Quality,x.i.Stack))).ToArray();
    private static Dictionary<string,int> KitTotals(IEnumerable<KitItem> items)=>items.GroupBy(i=>i.Id+":"+i.Quality).ToDictionary(g=>g.Key,g=>g.Sum(i=>i.Count));
}
