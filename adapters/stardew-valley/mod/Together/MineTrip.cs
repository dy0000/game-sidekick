using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Tools;

namespace Together;
public sealed partial class ModEntry {
    private static (int Start,int End)? MineMaterialBand(string item)=>item switch {
        "(O)80" or "(O)378"=>(20,30),"(O)380"=>(45,55),"(O)384"=>(80,95),_=>null
    };
    private static string MineCombatBlock(GameLocation mine)=>"combat:"+mine.NameOrUniqueName+":"+mine.objects.Count();
    private void TickMineTrip(SemanticJob job) {
        var p=Game1.player;
        if(job.Item.Length>0&&job.requested>0&&job.gained>=job.requested)job.MineReturnReason="mine_material_target_reached";
        if(job.OrderObjective!=null&&job.OrderObjective.GetCount()>=job.OrderObjective.GetMaxCount())job.MineReturnReason="native_order_objective_reached";
        if(job.NativeQuest!=null&&(job.NativeQuest.completed.Value||NativeQuestIdentity.Count(job.NativeQuest).Current>=NativeQuestIdentity.Count(job.NativeQuest).Required))job.MineReturnReason="native_quest_objective_reached";
        if((job.Attempts>=512||(DateTime.UtcNow-job.Started).TotalMinutes>25)&&job.MineReturnReason.Length==0)job.MineReturnReason="mine_execution_budget_return";
        if(Game1.timeOfDay>=job.Until&&job.MineReturnReason.Length==0)job.MineReturnReason="mine_time_reserve_return";
        if((p.health<45||p.Stamina<job.Reserve+6)&&job.MineReturnReason.Length==0) {
            if(TryWorkFood(job))return;job.MineReturnReason="mine_supply_reserve_return";
        }
        if(p.Items.Count(i=>i==null)<2&&job.MineReturnReason.Length==0)job.MineReturnReason="mine_inventory_return";
        if(Game1.currentLocation is MineShaft mine) {
            if((mine.mineLevel>120)!=(job.MineRegion=="skull")){job.MineReturnReason="mine_region_changed";WorkChild(job,"player.mine_access",new{mode="leave"},"mine_exit");return;}
            if(job.Item.Length>0&&job.MineReturnReason.Length==0&&(mine.mineLevel<job.MineStartLevel||mine.mineLevel>job.MineTarget)){WorkChild(job,"player.mine_access",new{mode="leave"},"mine_reposition");return;}
            if(job.MineFloor!=mine.mineLevel){job.MineFloor=mine.mineLevel;job.Excluded.Clear();}
            // An unreachable monster does not invalidate reachable rocks or a
            // revealed ladder. Reconsider combat after clearing a real obstacle
            // or changing floors, rather than retrying the same blocked chase.
            bool combatAvailable=!job.Excluded.Contains(MineCombatBlock(mine));
            int depth=mine.mineLevel-(job.MineRegion=="skull"?120:0);job.completed=job.Item.Length==0?Math.Max(job.completed,depth):job.gained;
            if(job.MineReturnReason.Length==0&&PlayerExecutor.TreasureChests(mine).Any()){WorkChild(job,"player.treasure",new{},"mine_treasure");return;}
            if(job.goal=="desert_trip"&&job.MineReturnReason.Length==0&&MineHasCalicoStatue(mine)){WorkChild(job,"player.festival_visit",new{activity="desert_statue"},"mine_statue");return;}
            if(combatAvailable&&job.MineReturnReason.Length==0&&job.OrderObjective is StardewValley.SpecialOrders.Objectives.SlayObjective slay&&mine.characters.OfType<Monster>().Any(m=>m.Health>0&&OrderRules.Matches(slay,m))) {
                WorkChild(job,"player.combat",new{count=1,order_id=job.order_id,objective=job.objective,min_health=40},"mine_combat");return;
            }
            if(combatAvailable&&job.MineReturnReason.Length==0&&job.NativeQuest is StardewValley.Quests.SlayMonsterQuest quest&&mine.characters.OfType<Monster>().Any(m=>m.Health>0&&quest.OnMonsterSlain(mine,m,false,false,true))) {
                WorkChild(job,"player.combat",new{count=1,quest_id=job.quest_id,min_health=40},"mine_combat");return;
            }
            if(job.MineReturnReason.Length==0&&(job.NativeQuest is StardewValley.Quests.ResourceCollectionQuest||job.goal=="desert_trip"&&job.OrderObjective is StardewValley.SpecialOrders.Objectives.CollectObjective)) {
                bool WantedOre(StardewValley.Object node) {
                    string? item=ResourceRules.Nodes.GetValueOrDefault(node.ItemId);
                    return item!=null&&(job.NativeQuest is StardewValley.Quests.ResourceCollectionQuest resource?item==resource.ItemId.Value:OrderRules.Accepts(job.OrderObjective!,ItemRegistry.Create(item)));
                }
                var ore=mine.objects.Pairs.Where(o=>!job.Excluded.Contains(o.Key.X+","+o.Key.Y)&&WantedOre(o.Value)).OrderBy(o=>Vector2.DistanceSquared(o.Key,p.Tile)).FirstOrDefault(o=>WorkStand(mine,o.Key.ToPoint())!=null);
                int pick=WorkSlot(i=>i is Pickaxe);
                if(ore.Value!=null&&pick>=0&&p.Stamina-Math.Max(4,ore.Value.MinutesUntilReady*2+2)>=job.Reserve){WorkChild(job,"player.work",new{skill="clear",slot=pick,tiles=new[]{new{x=(int)ore.Key.X,y=(int)ore.Key.Y}}},"mine_stone",ore.Key.X+","+ore.Key.Y);return;}
            }
            if(job.Item.Length>0&&job.MineReturnReason.Length==0) {
                var supply=mine.objects.Pairs.Where(o=>!job.Excluded.Contains(o.Key.X+","+o.Key.Y)&&
                    (job.Item=="(O)80"?o.Value.QualifiedItemId==job.Item&&o.Value.isForage():ResourceRules.Nodes.GetValueOrDefault(o.Value.ItemId)==job.Item))
                    .OrderBy(o=>Vector2.DistanceSquared(o.Key,p.Tile)).FirstOrDefault(o=>WorkStand(mine,o.Key.ToPoint())!=null);
                if(supply.Value!=null) {
                    bool forage=job.Item=="(O)80";int pick=forage?-1:WorkSlot(i=>i is Pickaxe);
                    if(forage||pick>=0&&p.Stamina-Math.Max(4,supply.Value.MinutesUntilReady*2+2)>=job.Reserve) {
                        WorkChild(job,"player.work",new{skill=forage?"forage":"clear",slot=pick,tiles=new[]{new{x=(int)supply.Key.X,y=(int)supply.Key.Y}}},forage?"mine_forage":"mine_stone",supply.Key.X+","+supply.Key.Y);return;
                    }
                }
            }
            if(depth>=job.MineTarget&&job.MineReturnReason.Length==0)job.MineReturnReason=job.Item.Length==0?"mine_target_depth_reached":"mine_material_batch_ended";
            if(job.MineReturnReason.Length>0){WorkChild(job,"player.mine_access",new{mode="leave"},"mine_exit");return;}
            var ladders=new List<Point>();
            for(int y=0;y<mine.Map.Layers[0].LayerHeight;y++)for(int x=0;x<mine.Map.Layers[0].LayerWidth;x++)if(mine.getTileIndexAt(x,y,"Buildings")==173)ladders.Add(new(x,y));
            if(ladders.Any(at=>WorkStand(mine,at).HasValue)){WorkChild(job,"player.mine_descend",new{},"mine_descend");return;}
            if(combatAvailable&&mine.characters.OfType<Monster>().Any(m=>m.Health>0&&Vector2.DistanceSquared(m.Position,p.Position)<320*320)) {
                WorkChild(job,"player.combat",new{count=1,min_health=40},"mine_combat");return;
            }
            int slot=WorkSlot(i=>i is Pickaxe);if(slot<0){job.MineReturnReason="mine_pickaxe_missing";return;}
            foreach(var pair in mine.objects.Pairs.Where(o=>o.Value.IsBreakableStone()).OrderBy(o=>Vector2.DistanceSquared(o.Key,p.Tile))) {
                string key=pair.Key.X+","+pair.Key.Y;if(job.Excluded.Contains(key)||AgentTileBusy(mine.NameOrUniqueName,(int)pair.Key.X,(int)pair.Key.Y))continue;
                if(WorkStand(mine,pair.Key.ToPoint())==null){job.Excluded.Add(key);continue;}
                if(p.Stamina-Math.Max(4,pair.Value.MinutesUntilReady*2+2)<job.Reserve){if(TryWorkFood(job))return;job.MineReturnReason="mine_energy_before_next_stone";return;}
                WorkChild(job,"player.work",new{skill="clear",slot,tiles=new[]{new{x=(int)pair.Key.X,y=(int)pair.Key.Y}}},"mine_stone",key);return;
            }
            if(combatAvailable&&mine.characters.OfType<Monster>().Any(m=>m.Health>0)){WorkChild(job,"player.combat",new{count=1,min_health=40},"mine_combat");return;}
            job.MineReturnReason="mine_no_reachable_progress_route";return;
        }
        if(job.MineReturnReason.Length>0){if(job.goal=="desert_trip"){job.DesertStage="rating";return;}StopSemanticWork(job,job.MineReturnReason,job.MineReturnReason is "mine_target_depth_reached" or "native_quest_objective_reached" or "native_order_objective_reached" or "mine_material_target_reached" ||job.MineReturnReason=="mine_material_batch_ended"&&job.gained>0);return;}
        if(job.MineRegion=="skull") {
            if(!p.hasSkullKey&&!Utility.IsPassiveFestivalDay("DesertFestival")){StopSemanticWork(job,"native_skull_key_required_collect_floor_120_chest");return;}
            if(Game1.currentLocation is not Desert&&Game1.currentLocation.NameOrUniqueName!="SkullCave") {
                if(job.MineTravelBudget<=0){StopSemanticWork(job,"desert_trip_requires_explicit_travel_budget_or_existing_arrival");return;}
                WorkChild(job,"player.transport",new{route="desert",budget=job.MineTravelBudget,keep_gold=job.MineKeepGold},"mine_bus");job.MineTravelBudget=0;return;
            }
            WorkChild(job,"player.mine_access",new{mode="skull"},"mine_enter");return;
        }
        int stop=job.MineStartLevel>=0?job.MineStartLevel:Math.Min(MineShaft.lowestLevelReached,job.MineTarget-1)/5*5;
        WorkChild(job,"player.mine_access",new{mode=stop>=5?"elevator":"enter",level=stop>=5?stop:1},"mine_enter");
    }
}
