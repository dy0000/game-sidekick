using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Monsters;
using StardewValley.Tools;

namespace Together;
public sealed partial class PlayerExecutor {
    private int combatRequested,combatMinHealth,combatWeaponSlot,combatSwings;
    private uint combatBaseline;
    private StardewValley.Quests.SlayMonsterQuest? combatQuest;
    private int combatQuestBefore;
    private StardewValley.SpecialOrders.Objectives.SlayObjective? combatOrder;
    private int combatOrderBefore;
    private Monster? combatTarget;
    private int combatTargetHealth;
    private Vector2 combatPlannedCenter;
    private DateTime combatProgressAt;
    private readonly HashSet<Point> combatMissedStands=new();
    private DateTime combatUnreachableSince;
    private static bool CombatReaches(Rectangle enemy,int score)=>score>=Math.Max(1,enemy.Width*enemy.Height)*2;
    internal static (int Facing,int Score) CombatHit(Rectangle body,Rectangle enemy,MeleeWeapon weapon) {
        int bestFacing=-1,bestScore=0;
        for(int facing=0;facing<4;facing++) {
            int x=facing==1?body.Right+48:facing==3?body.Left-48:body.Center.X;
            int y=facing==0?body.Top-48:facing==2?body.Bottom+48:body.Center.Y;
            int score=0;
            // This is the same native melee geometry already used for collateral
            // checks. Its read-only copy avoids consuming native combat RNG.
            for(int frame=0;frame<6;frame++) {
                var hit=Rectangle.Intersect(NativeScytheGeometry.Area(x,y,facing,body,frame,weapon.addedAreaOfEffect.Value,weapon.type.Value),enemy);
                score+=hit.Width*hit.Height*(frame is 1 or 2 or 3?2:1);
            }
            if(score>bestScore){bestFacing=facing;bestScore=score;}
        }
        return(bestFacing,bestScore);
    }
    private Point CombatStand(Monster enemy,MeleeWeapon weapon) {
        var at=enemy.GetBoundingBox().Center;var tile=new Point(at.X/64,at.Y/64);
        var candidates=Enumerable.Range(-1,3).SelectMany(x=>Enumerable.Range(-1,3).Select(y=>new Point(tile.X+x,tile.Y+y)))
            .Where(s=>s!=Game1.player.TilePoint&&!combatMissedStands.Contains(s)&&Passable(Game1.currentLocation,s))
            .Select(s=>new{Tile=s,Hit=CombatHit(StandingBox(s),enemy.GetBoundingBox(),weapon)})
            .Where(s=>CombatReaches(enemy.GetBoundingBox(),s.Hit.Score)).OrderBy(s=>Math.Abs(s.Tile.X-Game1.player.TilePoint.X)+Math.Abs(s.Tile.Y-Game1.player.TilePoint.Y)).ThenByDescending(s=>s.Hit.Score);
        foreach(var candidate in candidates) {
            var path=MeasuredPath(candidate.Tile);if(path==null||path.Count==0)continue;
            approachPath=path;approachStart=Game1.player.TilePoint;approachEnd=candidate.Tile;approachLocation=Game1.currentLocation;return candidate.Tile;
        }
        throw new InvalidOperationException("no_path");
    }
    private void StartCombat(JsonElement args) {
        string questId=AgentToolRegistry.Text(args,"quest_id");combatQuest=null;
        if(questId.Length>0){combatQuest=NativeQuestIdentity.Find(questId) as StardewValley.Quests.SlayMonsterQuest??throw new InvalidOperationException("active_slay_quest_required");combatQuestBefore=combatQuest.numberKilled.Value;}
        string orderId=AgentToolRegistry.Text(args,"order_id");combatOrder=null;
        if(orderId.Length>0) {
            var order=OrderRules.Find(orderId)??throw new InvalidOperationException("active_combat_order_required");int index=AgentToolRegistry.Number(args,"objective",-1);
            if(questId.Length>0||index<0||index>=order.objectives.Count||order.objectives[index] is not StardewValley.SpecialOrders.Objectives.SlayObjective slay||slay.failOnCompletion.Value)throw new InvalidOperationException("valid_slay_order_index_required");
            combatOrder=slay;combatOrderBefore=slay.GetCount();
        }
        combatRequested=AgentToolRegistry.Number(args,"count",0);combatMinHealth=AgentToolRegistry.Number(args,"min_health",35);
        if(combatRequested is <0 or >50||combatMinHealth is <20 or >200)throw new InvalidOperationException("invalid_combat_limits");
        bool mummyOrder=combatOrder?.targetNames.Any(n=>n.Contains("Mummy"))==true;
        bool armoredBugs=Game1.currentLocation.characters.Any(c=>c is Bug {isArmoredBug.Value:true,Health:>0,IsInvisible:false});
        combatWeaponSlot=Enumerable.Range(0,Game1.player.Items.Count).Where(i=>Game1.player.Items[i] is MeleeWeapon w&&!w.isScythe())
            .OrderByDescending(i=>mummyOrder&&((MeleeWeapon)Game1.player.Items[i]).hasEnchantmentOfType<CrusaderEnchantment>())
            .ThenByDescending(i=>armoredBugs&&((MeleeWeapon)Game1.player.Items[i]).hasEnchantmentOfType<BugKillerEnchantment>())
            .ThenByDescending(i=>((MeleeWeapon)Game1.player.Items[i]).maxDamage.Value).FirstOrDefault(-1);
        if(combatWeaponSlot<0)throw new InvalidOperationException("melee_weapon_required");
        PlayerSelection.Set(Game1.player,combatWeaponSlot);combatBaseline=Game1.player.stats.MonstersKilled;combatTarget=null;combatSwings=0;combatMissedStands.Clear();combatProgressAt=DateTime.UtcNow;combatUnreachableSince=DateTime.MinValue;Current!.phase="combat_select";
    }
    private void TickCombat() {
        if(Game1.currentLocation.NameOrUniqueName!=origin)throw new InvalidOperationException("combat_location_changed");
        if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("combat_interrupted_by_menu");
        var p=Game1.player;
        Current!.completed=combatOrder!=null?Math.Max(0,combatOrder.GetCount()-combatOrderBefore):combatQuest!=null?Math.Max(0,combatQuest.numberKilled.Value-combatQuestBefore):(int)Math.Max(0,(long)p.stats.MonstersKilled-combatBaseline);
        if(combatQuest?.completed.Value==true){Current.effects.Add(new{kind="native_quest_completed",quest=NativeQuestIdentity.Id(combatQuest)});Finish("succeeded");return;}
        if(p.health<combatMinHealth||Game1.timeOfDay>=2300)throw new InvalidOperationException("combat_health_or_time_reserve_retreat_required");
        if(p.UsingTool||!p.CanMove)return;
        if(Current.phase=="combat_swing") {
            int after=combatTarget?.Health??0;
            Current.effects.Add(new{kind="native_melee",target=combatTarget?.Name,health_before=combatTargetHealth,health_after=after,farmer_kills=p.stats.MonstersKilled});
            if(Current.effects.Count>160)Current.effects.RemoveAt(0);
            if(combatTarget!=null&&after>=combatTargetHealth&&++combatSwings>=12)throw new InvalidOperationException("combat_no_damage_change_tactics");
            if(after<combatTargetHealth){combatSwings=0;combatMissedStands.Clear();combatProgressAt=DateTime.UtcNow;}
            else if(combatSwings>=2){combatMissedStands.Add(p.TilePoint);StopWalk();}
            Current.phase="combat_select";
        }
        if(combatRequested>0&&Current.completed>=combatRequested){Finish("succeeded");return;}
        PlayerSelection.Set(p,combatWeaponSlot);
        if(p.CurrentTool is not MeleeWeapon weapon||weapon.isScythe())throw new InvalidOperationException("combat_weapon_changed");
        var monsters=Game1.currentLocation.characters.OfType<Monster>()
            .Where(m=>m.Health>0&&(m is not Bug {isArmoredBug.Value:true}||weapon.hasEnchantmentOfType<BugKillerEnchantment>()))
            .OrderBy(m=>Vector2.DistanceSquared(m.Position,p.Position)<128*128?0:(combatQuest?.OnMonsterSlain(Game1.currentLocation,m,false,false,true)==true||combatOrder!=null&&OrderRules.Matches(combatOrder,m))?1:2).ThenBy(m=>Vector2.DistanceSquared(m.Position,p.Position)).ToArray();
        if(monsters.Length==0){Finish(combatRequested==0?"succeeded":"failed",combatRequested==0?null:"current_area_clear_before_requested_kills");return;}
        if(combatTarget==null||!monsters.Contains(combatTarget)){combatTarget=monsters[0];combatSwings=0;combatMissedStands.Clear();combatProgressAt=DateTime.UtcNow;combatUnreachableSince=DateTime.MinValue;StopWalk();}
        if((DateTime.UtcNow-combatProgressAt).TotalSeconds>15)throw new InvalidOperationException("combat_no_damage_change_tactics");
        var enemyBox=combatTarget.GetBoundingBox();var hit=CombatHit(p.GetBoundingBox(),enemyBox,weapon);
        // A grazing edge in one animation frame isn't a stable strike against
        // a small moving target. Close in until several frames cover its body.
        if(!CombatReaches(enemyBox,hit.Score)||combatMissedStands.Contains(p.TilePoint)) {
            try {
                if(DateTime.UtcNow<nextInteraction){if(ownedController!=null)MonitorWalk();return;}
                nextInteraction=DateTime.UtcNow.AddMilliseconds(250);
                var center=enemyBox.Center.ToVector2();
                if(ownedController==null||ownedController.pathToEndPoint?.Count==0||Vector2.DistanceSquared(combatPlannedCenter,center)>48*48) {
                    var stand=CombatStand(combatTarget,weapon);combatPlannedCenter=center;Walk(stand);
                }
                else MonitorWalk();Current.phase="combat_approach";return;
            }catch(InvalidOperationException e)when(e.Message is "exit_unreachable" or "no_path" or "path_stalled") {
                // A moving flyer can invalidate an approach during either the
                // initial path search or its subsequent native walking updates.
                StopWalk();if(combatUnreachableSince==DateTime.MinValue){combatUnreachableSince=DateTime.UtcNow;Current.effects.Add(new{kind="native_combat_wait_for_target",target=combatTarget.Name,reason=e.Message});}
                if((DateTime.UtcNow-combatUnreachableSince).TotalSeconds>12)throw new InvalidOperationException("combat_no_reachable_target");
                Current.phase="combat_wait_reachable_target";return;
            }
        }
        StopWalk();combatUnreachableSince=DateTime.MinValue;
        if(combatTarget.isInvincible()){Current.phase="combat_wait_invulnerability";return;}
        p.faceDirection(hit.Facing);p.lastClick=Vector2.Zero;
        Current.effects.Add(new{kind="native_melee_aim",target=combatTarget.Name,facing=hit.Facing,coverage=hit.Score,farmer_box=p.GetBoundingBox().ToString(),target_box=enemyBox.ToString()});
        combatTargetHealth=combatTarget.Health;p.BeginUsingTool();
        if(!p.UsingTool)throw new InvalidOperationException("native_melee_did_not_start");
        Current.phase="combat_swing";
    }
}
