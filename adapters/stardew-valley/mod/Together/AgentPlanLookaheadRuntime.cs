using System.Text.Json;
using StardewValley;
namespace Together;
public sealed partial class ModEntry {
    private string[] agentRequestPredecessors=Array.Empty<string>();
    private string agentLookaheadTail="";
    private string agentRequestGuidance="";
    private string agentRequestStableBasis="";
    private int agentLastDecisionDay=-1;
    private bool CanPlanAhead()=>Settings.AutoplayPlanLookahead&&!InvestmentOwnsPlayer&&Game1.timeOfDay<2100&&!NeedsAgentMenuDecision&&Game1.activeClickableMenu==null&&!Game1.eventUp&&
        AgentPlanLookahead.CanStart(AgentPlanLookahead.Frontier(Data.Autoplay.Schedule,Game1.Date.TotalDays),agentLookaheadTail,agentLastDecisionDay==Game1.Date.TotalDays);
    private JsonElement LookaheadDecisionBasis()=>JsonSerializer.SerializeToElement(new {
        business=OperatingDecisionBasis(),time=Game1.timeOfDay,goal=Data.Autoplay.Goal,health=Game1.player.health,stamina=Game1.player.Stamina,
        raining=Game1.IsRainingHere(),
        inventory=Game1.player.Items.Select(i=>new{id=i?.QualifiedItemId,count=i?.Stack,quality=i?.Quality}),
        equipment=PlayerExecutor.ReadEquipment(compact:true),upgrading=ReadToolDevelopment()
    },AgentJson.Options);
    private object NextPlanContext() {
        if(!Settings.AutoplayPlanLookahead)return new{mode="current_decision",note="完成当前任务后再依据真实结果规划下一批，不提前猜测产出或库存；已知且不依赖新结果的连续步骤仍可一次排好。"};
        var pending=AgentPlanLookahead.Frontier(Data.Autoplay.Schedule,Game1.Date.TotalDays);
        var variable=pending.Where(t=>t.spec.actor=="player"&&
            !(t.spec.tool is "player.travel" or "player.move" or "player.stroll" or "player.service" or "player.sleep")&&
            !(t.spec.tool=="work.run"&&AgentToolRegistry.Text(t.spec.args,"goal") is "water" or "plant" or "refill" or "harvest" or "pet" or "feed" or "store" or "forage" or "clear_dead"))
            .Select(t=>(t.spec.id,semanticJobs.GetValueOrDefault(t.command_id??"")?.Reserve??AgentToolRegistry.Number(t.spec.args,"reserve_stamina",0)));
        return new{mode=CanPlanAhead()?"prepare_next_batch_while_executing":"current_decision",predecessors=pending.Select(t=>t.spec.id),
            resources=AgentPlanLookahead.Resources(Game1.player.Stamina,PendingFarmEnergy(),Game1.player.Money,OtherCommittedCash(""),variable),
            note="只有整批均为纯赶路时才可能预取下一批；收获、清理、加工、采购、菜单、过夜等先完成再依据真实回执规划。预案须等赶路整批成功，资源、装备、时段或指令变化即丢弃。已知的同批连续步骤仍可一次排好；不续排相同活动。"};
    }
}
