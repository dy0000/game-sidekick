using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Characters;
namespace Together;

public sealed partial class ModEntry {
    // RunLabScenario admits this only on an isolated AgentLab save.
    private object StallRegressionFixture(string mode) {
        if(playerExecutor.Busy)throw new InvalidOperationException("fixture_requires_released_action");
        if(mode=="target_setup") {
            PauseAutoplay("lab_stall_target");Settings.Autonomy=false;Game1.exitActiveMenu();
            Data.Maintenance=new(){Enabled=false};Data.Business=new();Data.FarmInvestment=new();Data.FarmPolicy=new();Data.Autoplay.Routine=new();
            var farm=Game1.getFarm();
            for(int x=59;x<=67;x++)for(int y=19;y<=25;y++){farm.objects.Remove(new(x,y));farm.terrainFeatures.Remove(new(x,y));}
            for(int i=0;i<Game1.player.Items.Count;i++)Game1.player.Items[i]=null;
            Game1.player.Items[0]=ItemRegistry.Create("(W)47");Game1.player.Stamina=Game1.player.MaxStamina;
            farm.objects[new(60,21)]=ItemRegistry.Create<StardewValley.Object>("(O)674");
            farm.objects[new(65,23)]=ItemRegistry.Create<StardewValley.Object>("(O)674");
            for(int x=64;x<=66;x++)for(int y=22;y<=24;y++)if(x!=65||y!=23)Data.FarmPolicy.Areas.Add(new(){Id=$"guard-{x}-{y}",Location="Farm",X=x,Y=y,Width=1,Height=1,Enabled=true});
            Game1.warpFarmer("Farm",59,21,false);return new{ready=true};
        }
        if(mode=="target_read") {
            var receipt=JsonSerializer.SerializeToElement(playerExecutor.Current,AgentJson.Options);
            var job=new SemanticJob{Target="60,21"};ExcludeFailedWorkTarget(job,receipt);
            if(playerExecutor.Current?.error!="protected_scythe_sweep_no_safe_stand"||playerExecutor.Current.completed!=1||!job.Excluded.Contains("65,23")||job.Excluded.Contains("60,21"))throw new InvalidOperationException("failed_batch_target_binding_regression");
            return new{first_completed=1,excluded=job.Excluded,receipt=playerExecutor.Current};
        }
        if(mode=="late_fishing") {
            Game1.timeOfDay=2210;var job=new SemanticJob{goal="fish",requested=1,Until=2400,FishBaseline=FishingRules.Caught(""),Started=DateTime.UtcNow};
            TickFishingTrip(job);
            if(job.status=="running"||job.Attempts!=0||playerExecutor.Busy)throw new InvalidOperationException("late_fishing_retry_regression");
            if(FailureKnowledge.Family("material_reserved_for_other_goal_or_quality_allocation")!="material_policy")throw new InvalidOperationException("material_policy_failure_classification");
            return new{job.status,job.stop_reason,job.Attempts,child_started=false,material_failure_is_recoverable=true};
        }
        if(mode=="shipment") {
            for(int i=0;i<Game1.player.Items.Count;i++)Game1.player.Items[i]=null;
            Game1.player.Items[0]=ItemRegistry.Create("(O)595",1);
            var task=new ScheduledAgentTask{spec=new(){id="one-flower",actor="player",tool="player.ship_items",day=Game1.Date.TotalDays,args=JsonSerializer.SerializeToElement(new{items=new[]{new{item="(O)595",count=1}}})}};
            var plan=DescribeKit(task);
            AllocateKit(plan,Game1.player.Items.Where(i=>i!=null),out var missing);
            return new{missing,needs=plan.Needs.Select(n=>new{n.Label,n.Count}),edibility=((StardewValley.Object)Game1.player.Items[0]).Edibility};
        }
        if(mode=="snapshot") {
            JsonElement snapshot=default;
            for(int i=0;i<8;i++)if(TryDecisionSnapshot(out snapshot))break;
            if(snapshot.ValueKind!=JsonValueKind.Object)throw new InvalidOperationException("snapshot_not_ready");
            var packed=ContextBudget.Pack(snapshot,64000);
            return new{snapshot,packed};
        }
        if(mode=="sleep") {
            var home=Utility.getHomeOfFarmer(Game1.player);var bed=home.GetPlayerBedSpot();
            Game1.timeOfDay=2300;Game1.warpFarmer(home.NameOrUniqueName,bed.X-1,bed.Y+1,false);
            return new{home=home.NameOrUniqueName};
        }
        if(mode=="sleep_blocker") {
            var home=Utility.getHomeOfFarmer(Game1.player);var bed=home.GetPlayerBedSpot();
            if(Game1.currentLocation!=home||Game1.fadeToBlack||Game1.locationRequest!=null)throw new InvalidOperationException("home_transition_not_ready");
            var pet=Game1.locations.SelectMany(l=>l.characters.OfType<Pet>()).First();
            pet.currentLocation.characters.Remove(pet);home.characters.Add(pet);pet.currentLocation=home;
            pet.Position=new Vector2((bed.X-1)*64,bed.Y*64);pet.isSleepingOnFarmerBed.Value=false;pet.UpdateSleepingOnBed();pet.CurrentBehavior="Sleep";
            Game1.player.Position=new Vector2((bed.X-2)*64,(bed.Y+1)*64);
            return new{bed=new[]{bed.X,bed.Y},pet_bounds=pet.GetBoundingBox().ToString(),player_tile=new[]{Game1.player.TilePoint.X,Game1.player.TilePoint.Y}};
        }
        return new{snapshot=AgentSnapshot(),action=playerExecutor.Current};
    }
}
