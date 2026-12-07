using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Together;

// Immutable per-day ledger identity: a request crossing midnight charges the
// day it started. Failed/aborted requests retain their reservation until usage
// is known. Reading an older save never rolls back the external cost ledger.
public sealed class ModelRequestBudget {
    public sealed class Ledger {
        public long Charged {get;set;}
        public long Reported {get;set;}
        public long Unconfirmed {get;set;}
        public int Requests {get;set;}
        public long InputTokens {get;set;}
        public long CacheHitTokens {get;set;}
        public int CacheKnownCalls {get;set;}
        internal double? CacheHitRate=>CacheKnownCalls>0&&InputTokens>0?(double)CacheHitTokens/InputTokens:null;
    }
    private static readonly object Gate=new();
    private static ModelRequestBudget? current;
    private readonly string path;
    private readonly long limit;
    private readonly int bytesLimit;
    private readonly int requestsLimit,framing;
    private ModelRequestBudget(string path,long limit,int bytesLimit,int requestsLimit=int.MaxValue,int framing=8192){this.path=path;this.limit=limit;this.bytesLimit=bytesLimit;this.requestsLimit=requestsLimit;this.framing=framing;}
    internal static ModelRequestBudget ForFarmhand(string path,long limit,int calls)=>new(path,Math.Max(0,limit),24000,calls<=0?int.MaxValue:calls,512);
    internal (int Requests,int Limit,long Reported,long Remaining) ReadSnapshot() {
        lock(Gate) {
            try{var l=Read();return (l.Requests,requestsLimit,l.Reported,limit==0?-1:Math.Max(0,limit-l.Charged));}
            catch(Exception boundaryError) when(boundaryError is IOException or UnauthorizedAccessException or System.Text.Json.JsonException){BoundaryLog.Failure("Read model usage ledger",boundaryError);return (0,requestsLimit,0,-1);}
        }
    }
    public static void Configure(string path,long limit,int bytesLimit) {
        lock(Gate)current=new(path,limit==0?0:Math.Clamp(limit,10000,100000000),Math.Clamp(bytesLimit,16000,4000000));
    }
    public static string Display() {
        lock(Gate) {
            if(current==null)return "尚未调用模型";
            try {
                var l=current.Read();
                string cache=l.CacheHitRate is double rate?$" · 缓存命中 {rate:P1}":"";
                return $"今日 {l.Requests} 次 · 已用 {l.Reported:N0} Token · 待核销 {l.Unconfirmed:N0} · {(current.limit==0?"总量不限额":"预算余量 "+Math.Max(0,current.limit-l.Charged).ToString("N0"))}{cache}";
            }
            catch(Exception boundaryError) when(boundaryError is IOException or UnauthorizedAccessException or System.Text.Json.JsonException){BoundaryLog.Failure("Read model usage ledger",boundaryError);return "用量记录读取失败，已停止新请求";}
        }
    }
    public static object Status() {
        lock(Gate) {
            if(current==null)return new{configured=false};
            try {
                var l=current.Read();
                return new{configured=true,charged=l.Charged,reported_tokens=l.Reported,unconfirmed_reserved=l.Unconfirmed,requests=l.Requests,
                    input_tokens=l.InputTokens,cache_hit_tokens=l.CacheHitTokens,cache_known_calls=l.CacheKnownCalls,cache_hit_rate=l.CacheHitRate,
                    unlimited=current.limit==0,limit=current.limit,remaining=current.limit==0?(long?)null:Math.Max(0,current.limit-l.Charged),request_bytes_limit=current.bytesLimit};
            }
            catch(Exception boundaryError) when(boundaryError is IOException or UnauthorizedAccessException or System.Text.Json.JsonException){BoundaryLog.Failure("Read model usage ledger",boundaryError);return new{configured=true,error="usage_ledger_unreadable_requests_blocked"};}
        }
    }
    private Ledger Read()=>File.Exists(path)?JsonSerializer.Deserialize<Ledger>(File.ReadAllText(path))??throw new IOException("empty_usage_ledger"):new();
    private void Write(Ledger ledger) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path+".tmp",JsonSerializer.Serialize(ledger));File.Move(path+".tmp",path,true);
    }
    private void Reserve(long bound) {
        lock(Gate){var l=Read();if(l.Requests>=requestsLimit)throw new SidekickActionException("daily_model_call_budget_exceeded");if(limit>0&&bound>limit-l.Charged)throw new SidekickActionException("daily_model_token_reservation_budget_exceeded");l.Charged+=bound;l.Unconfirmed+=bound;l.Requests++;Write(l);}
    }
    private void Reconcile(long bound,long reported,int? inputTokens=null,int? cacheHitTokens=null) {
        lock(Gate) {
            var l=Read();
            l.Charged=Math.Max(0,l.Charged-bound)+reported;
            l.Unconfirmed=Math.Max(0,l.Unconfirmed-bound);
            l.Reported+=reported;
            l.InputTokens+=inputTokens??0;
            if(cacheHitTokens is int hit){l.CacheHitTokens+=hit;l.CacheKnownCalls++;}
            Write(l);
        }
    }
    public static async Task<HttpResponseMessage> SendAsync(HttpClient client,HttpRequestMessage request,CancellationToken cancellation=default,TimeSpan? timeout=null) {
        ModelRequestBudget budget;lock(Gate)budget=current??throw new InvalidOperationException("model_budget_not_initialized");
        return await budget.SendScopedAsync(client,request,cancellation,timeout);
    }
    internal async Task<HttpResponseMessage> SendScopedAsync(HttpClient client,HttpRequestMessage request,CancellationToken cancellation,TimeSpan? timeout=null) {
        string body=request.Content==null?"":await request.Content.ReadAsStringAsync(cancellation);
        int bytes=Encoding.UTF8.GetByteCount(body);if(bytes>bytesLimit)throw new InvalidOperationException("model_context_byte_budget_exceeded_use_smaller_queries");
        using var doc=JsonDocument.Parse(body);
        int output=(doc.RootElement.TryGetProperty("max_tokens",out var max)||doc.RootElement.TryGetProperty("max_output_tokens",out max))?max.GetInt32():0;
        if(output<=0)throw new InvalidOperationException("explicit_model_output_limit_required");
        // UTF-8 bytes plus output cap and framing allowance is a deliberately
        // conservative reservation, not an exact tokenizer or currency estimate.
        cancellation.ThrowIfCancellationRequested();
        long bound=(long)bytes+output+framing;Reserve(bound);
        HttpResponseMessage response;
        using(var deadline=timeout.HasValue?CancellationTokenSource.CreateLinkedTokenSource(cancellation):null) {
            if(timeout is {} duration)deadline!.CancelAfter(duration);
            response=await client.SendAsync(request,deadline?.Token??cancellation);
        }
        bool responseReady=false;
        try {
        string payload=await response.Content.ReadAsStringAsync(cancellation);
        try {
            using var parsed=JsonDocument.Parse(payload);
            var root=parsed.RootElement;
            if(root.TryGetProperty("data",out var data)&&data.ValueKind==JsonValueKind.Object)root=data;
            if(root.TryGetProperty("usage",out var usage)&&usage.TryGetProperty("total_tokens",out var total)&&total.TryGetInt64(out long tokens)&&tokens>=0) {
                var (input,hit)=FarmhandPlanner.ReadCache(root);
                Reconcile(bound,tokens,input,hit);
            }
        }catch(JsonException error){BoundaryLog.Failure("Parse model usage; retaining reservation",error);}
        responseReady=true;
        return response;
        }finally{if(!responseReady)response.Dispose();}
    }
}
