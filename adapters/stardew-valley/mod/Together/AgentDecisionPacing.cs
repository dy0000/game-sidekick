namespace Together;

// Bound deliberation without hiding failures or using paid polling as a timer.
public sealed class AgentDecisionPacing {
    public int QueriesWithoutProgress {get;private set;}
    private int observedProgress=-1;
    public int Observe(int verifiedActions,bool admittedAction) {
        if(verifiedActions!=observedProgress||admittedAction){QueriesWithoutProgress=0;observedProgress=verifiedActions;}
        else QueriesWithoutProgress++;
        // The caller already applies its configured decision interval. Only a
        // continuing no-progress query/error loop needs additional waiting.
        // Model roundtrip time is subtracted by the caller. Keep a bound on
        // rapid query loops without adding twenty-second stationary holds.
        return QueriesWithoutProgress<3?0:QueriesWithoutProgress<6?3:8;
    }
    public static bool ReleaseWindowBarrier(IEnumerable<(string State,bool Future,bool Waiting)> pending) {var rows=pending.ToArray();return rows.Length>0&&rows.All(t=>t.State=="queued"&&(t.Future||t.Waiting));}
    public static bool CanDefer(bool workCovered,bool needsMenuChoice)=>workCovered&&!needsMenuChoice;
    // Completed executors no longer own their open menus. Every remaining menu
    // needs observation, including boards and menus supplied by other mods.
    public static bool MenuNeedsReview(bool executorBusy,bool executorNeedsChoice,bool menuOpen)=>executorNeedsChoice||!executorBusy&&menuOpen;
    public void Reset(){QueriesWithoutProgress=0;observedProgress=-1;}
    public static bool RoutineWake(string reason)=>reason.StartsWith("actor_ready:")||reason.StartsWith("idle_actors:")||reason=="player_needs_next_plan"||reason=="farm_investment_complete"||reason=="environment_changed";
}
