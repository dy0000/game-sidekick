using System.Text.Json;
namespace Together;

// One future batch per executing queue tail. Its response stays buffered until
// the captured predecessors succeed; native execution keeps owning the actor.
public static class AgentPlanLookahead {
    public static ScheduledAgentTask[] Frontier(AgentSchedule schedule,int day)=>schedule.Tasks.Where(t=>!t.Terminal&&t.spec.day==day).ToArray();
    public static bool CanStart(ScheduledAgentTask[] tasks,string requestedTail,bool currentDayObserved=true)=>currentDayObserved&&tasks.Length>0&&tasks[^1].spec.id!=requestedTail&&tasks.Any(t=>t.state=="running")&&
        tasks.All(t=>t.spec.actor=="player"&&(t.state is "queued" or "running")&&t.spec.tool is "player.travel" or "player.move");
    public static string State(AgentSchedule schedule,IEnumerable<string> ids,bool enabled=true)=>enabled?DecisionBarrier.State(ids.Select(id=>schedule.Tasks.FirstOrDefault(t=>t.spec.id==id)?.state)):"failed";
    public static bool HasPlan(IEnumerable<AgentCall> calls)=>calls.Any(c=>c.depends_on_query.Length==0&&!QueryResult.IsRead(c.tool,c.args)&&c.tool!="agent.pause"&&
        (c.tool!="agent.wait"||c.args.TryGetProperty("leisure",out var leisure)&&leisure.ValueKind==JsonValueKind.True));
    public static bool QueueOnly(IEnumerable<AgentCall> calls)=>calls.All(c=>AgentSchedule.Queueable(c.tool)||QueryResult.IsRead(c.tool,c.args)||c.tool is "plan.submit" or "agent.wait");
    public static string StableBasis(JsonElement basis)=>ContextRevisions.Version(basis);
    // Counts of wood/fish are yields, not tool swings. Expose an honest range
    // for variable work, not a fabricated exact energy cost or future inventory.
    public static object Resources(float stamina,int pendingCare,int money,int committedCash,IEnumerable<(string Id,int Reserve)> variableWork) {
        var variable=variableWork.ToArray();float upper=Math.Max(0,stamina-Math.Max(0,pendingCare));
        float lower=variable.Length==0?upper:Math.Min(upper,Math.Max(0,variable.Min(t=>t.Reserve)-Math.Max(0,pendingCare)));
        return new{cash_now=money,cash_committed=Math.Max(0,committedCash),cash_after_commitments=Math.Max(0,money-Math.Max(0,committedCash)),
            stamina_now=stamina,pending_care_energy=pendingCare,stamina_after=new{min=lower,max=upper,estimated=true},variable_cost_tasks=variable.Select(t=>t.Id),
            note="现金扣未付承诺，不加预计出货款；体力区间按当前剩余照料与任务保留线估算。产出、恢复和库存只取真实回执；不确定消耗不是已经疲劳，给后续活动留体力。"};
    }
}
