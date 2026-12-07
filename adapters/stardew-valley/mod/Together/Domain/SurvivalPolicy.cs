namespace Together;

// Checkpointed controller state, never a substitute for native save/day evidence.
public sealed class SurvivalState {
    public string Mode {get;set;}="model";
    public string Reason {get;set;}="";
    public int Day {get;set;}=-1;
    public int ModelFailures {get;set;}
    public int SleepAttempts {get;set;}
    public int Resumes {get;set;}
    public bool AutoResume {get;set;}
    public bool NativePlayerOnly {get;set;}
    // 用户明确要求"不过夜"时置位：NightGuard 不再强制进入 sleep 模式，
    // 以免无人值守时自动睡觉并覆盖存档。
    public bool NoOvernight {get;set;}
    public int LastSavedDay {get;set;}=-1;
    public RoutinePolicy? RoutineBeforeFallback {get;set;}
    public HashSet<string> Abandoned {get;set;}=new();
    public bool NewDay(int day) {
        if(Day==day)return false;
        Day=day;Mode="model";Reason="";ModelFailures=0;SleepAttempts=0;Abandoned.Clear();return true;
    }
    public bool ModelFailed()=>++ModelFailures>=3;
    public static bool SleepRouteExhausted(string error)=>error is "no_path" or "path_stalled" or "route_map_chain_missing" or "route_exit_unreachable" or "route_door_unavailable" or "route_origin_inside_static_collision" or "native_mine_access_unreachable" or "native_transport_interaction_not_found"||error.StartsWith("sleep_route_blocked:");
    public static int GuardMinute(int returnMinutes)=>26*60-Math.Max(60,returnMinutes);
    public static bool NightGuard(int time,bool effectivePlan,int returnMinutes=60)=>DailyBudget.Minutes(time)>=GuardMinute(returnMinutes)&&!effectivePlan;
    public static bool Fatal(string code)=>code.Contains("conservation")||code.Contains("world_inconsistent")||code.Contains("day_transition_not_verified")||code.Contains("logging_failed")||code.Contains("save_failed")||code.Contains("actor_restore");
}

public static class ModelFailurePolicy {
    public static string HttpError(int status,string body) {
        if(status is 402 or 429)try {
            using var doc=System.Text.Json.JsonDocument.Parse(body);
            if(doc.RootElement.TryGetProperty("error",out var error)&&error.ValueKind==System.Text.Json.JsonValueKind.Object) {
                string code=error.TryGetProperty("code",out var c)?c.ToString():"",message=error.TryGetProperty("message",out var m)?m.ToString():"";
                if(code is "INFERENCE_CAP_ERROR" or "insufficient_quota"||message.Contains("monthly Clinepass limit",StringComparison.OrdinalIgnoreCase))return "model_quota_exhausted";
            }
        }catch(System.Text.Json.JsonException error){BoundaryLog.Failure("Read model HTTP error",error);}
        return "model_http_"+status;
    }
    public static string Classify(Exception e,bool applying=false)=>e is SidekickActionException {Code:"context_essential_state_exceeds_budget"}?"local_context_pack":applying?"decision_apply":e is System.Net.Http.HttpRequestException or TaskCanceledException||e is SidekickActionException action&&(action.Code.StartsWith("model_http_",StringComparison.Ordinal)||action.Code is "model_service_failure" or "model_service_error" or "model_quota_exhausted")?"transport":"response_schema";
    // Keep the existing six-attempt owner and admitted work. Short service
    // outages need a brief retry, while explicit throttling keeps its backoff.
    public static double RetrySeconds(int attempt,string error)=>error=="model_http_429"?Math.Min(60,2*Math.Pow(2,Math.Clamp(attempt,1,6))):Math.Min(15,Math.Pow(2,Math.Clamp(attempt,1,6)));
}
