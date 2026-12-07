using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Together;

public sealed record SidekickMemoryEntry(int Day,string Kind,string Text,string? Entity=null,string? Status=null) {
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceGame {get;init;}
}

/// <summary>
/// Pluggable memory contract for co-op AI sidekicks.
/// Implement this interface in C# or attach any external language/service via
/// <see cref="HttpSidekickMemory"/> / <see cref="HybridSidekickMemory"/> (memory-provider/v1).
/// </summary>
public interface ISidekickMemory {
    string ProviderId { get; }
    bool Durable { get; }
    bool Note(int day,string kind,string text,string? entity=null,string? status=null);
    bool NotePromise(int day,string text,string? entity=null);
    bool ResolvePromise(string textOrPrefix,string newStatus="done");
    bool TryResolveMatchingPromise(int day,params string[] keywords);
    SidekickMemoryEntry[] OpenPromises(int day);
    SidekickMemoryEntry[] RecentSummaries(int day,int count=3);
    SidekickMemoryEntry[] Recall(string query,int day,bool planning=false);
    bool Forget(string keyword);
}

public sealed class NullSidekickMemory : ISidekickMemory {
    public string ProviderId=>"none";
    public bool Durable=>false;
    public bool Note(int day,string kind,string text,string? entity=null,string? status=null)=>false;
    public bool NotePromise(int day,string text,string? entity=null)=>false;
    public bool ResolvePromise(string textOrPrefix,string newStatus="done")=>false;
    public bool TryResolveMatchingPromise(int day,params string[] keywords)=>false;
    public SidekickMemoryEntry[] OpenPromises(int day)=>Array.Empty<SidekickMemoryEntry>();
    public SidekickMemoryEntry[] RecentSummaries(int day,int count=3)=>Array.Empty<SidekickMemoryEntry>();
    public SidekickMemoryEntry[] Recall(string query,int day,bool planning=false)=>Array.Empty<SidekickMemoryEntry>();
    public bool Forget(string keyword)=>false;
}

/// <summary>
/// HTTP memory provider speaking the language-agnostic memory-provider/v1 protocol
/// (POST /memory/v1/note, /recall, /resolve, /forget). Safe for loopback external
/// memory services (SQLite, Mem0, Qdrant, AstrBot, etc.).
/// Never throws into the game tick loop; degrades gracefully on timeout or outage.
/// </summary>
public sealed class HttpSidekickMemory : ISidekickMemory {
    private static readonly HttpClient DefaultClient=new(){Timeout=TimeSpan.FromMilliseconds(600)};
    private static readonly JsonSerializerOptions JsonOpts=new(){PropertyNameCaseInsensitive=true};
    private readonly string baseUrl;
    private readonly string namespaceKey;
    private readonly string? token;
    private readonly string? companion;
    private readonly HttpClient client;
    private readonly Action<string>? warn;
    private readonly object recallGate=new();
    private readonly Dictionary<(string Query,int Day,bool Planning),RecallEntry> recalls=new();
    private readonly Queue<(string Query,int Day,bool Planning)> recallOrder=new();
    private readonly Queue<(string Path,object Body)> writes=new();
    private long cooldownUntilUtcTicks;

    private sealed class RecallEntry {
        internal SidekickMemoryEntry[] Notes=Array.Empty<SidekickMemoryEntry>();
        internal bool InFlight;
    }

    public string ProviderId=>"http";
    public bool Durable {get;}
    public bool InCooldown=>DateTime.UtcNow.Ticks<Interlocked.Read(ref cooldownUntilUtcTicks);

    public HttpSidekickMemory(string endpoint,string namespaceKey,string? token=null,Action<string>? warn=null,HttpClient? client=null,string? companion=null) {
        this.baseUrl=endpoint.Trim().TrimEnd('/');
        this.namespaceKey=namespaceKey;
        this.token=string.IsNullOrWhiteSpace(token)?null:token.Trim();
        this.companion=string.IsNullOrWhiteSpace(companion)?null:string.Concat(companion.Trim().EnumerateRunes().Take(80).Select(r=>r.ToString()));
        this.client=client??DefaultClient;
        this.warn=warn;
        Durable=Uri.TryCreate(baseUrl,UriKind.Absolute,out var u)&&u.Scheme is "http" or "https";
    }

    public bool Note(int day,string kind,string text,string? entity=null,string? status=null) {
        if(!Durable)return false;
        // The host keeps a separate local milestone bucket; v1 treats those events as finds.
        if(kind=="milestone")kind="find";
        return QueueWrite("/memory/v1/note",new{ns=namespaceKey,day,kind,text,entity,status});
    }

    public bool NotePromise(int day,string text,string? entity=null)=>Note(day,"promise",text,entity,"open");

    public bool ResolvePromise(string textOrPrefix,string newStatus="done") {
        if(!Durable||string.IsNullOrWhiteSpace(textOrPrefix))return false;
        return QueueWrite("/memory/v1/resolve",new{ns=namespaceKey,match=textOrPrefix,status=newStatus});
    }

    public bool TryResolveMatchingPromise(int day,params string[] keywords) {
        if(!Durable||keywords.Length==0)return false;
        return QueueWrite("/memory/v1/resolve",new{ns=namespaceKey,day,keywords,status="done"});
    }

    public SidekickMemoryEntry[] OpenPromises(int day)=>Recall("待办 约定",day,planning:true).Where(e=>e.Kind=="promise"&&(e.Status??"open")=="open").ToArray();

    public SidekickMemoryEntry[] RecentSummaries(int day,int count=3)=>Recall("昨天 干了什么",day,planning:false).Where(e=>e.Kind=="work_summary"&&e.SourceGame==null).Take(count).ToArray();

    public SidekickMemoryEntry[] Recall(string query,int day,bool planning=false) {
        if(!Durable)return Array.Empty<SidekickMemoryEntry>();
        lock(recallGate) {
            if(recallOrder.TryPeek(out var oldest)&&oldest.Day!=day) {
                recalls.Clear();recallOrder.Clear();
            }
            var key=(query,day,planning);
            if(!recalls.TryGetValue(key,out var entry)) {
                if(InCooldown)return Array.Empty<SidekickMemoryEntry>();
                if(recallOrder.Count==64)recalls.Remove(recallOrder.Dequeue());
                recalls[key]=entry=new();
                recallOrder.Enqueue(key);
            }
            if(!entry.InFlight&&!InCooldown) {
                entry.InFlight=true;
                _=Task.Run(()=>RefreshRecall(entry,query,day,planning));
            }
            return entry.Notes;
        }
    }

    private async Task RefreshRecall(RecallEntry entry,string query,int day,bool planning) {
        const string path="/memory/v1/recall";
        try {
            string raw=await PostRaw(path,new{ns=namespaceKey,query,day,planning,limit=planning?4:5}).ConfigureAwait(false);
            using var doc=JsonDocument.Parse(raw);
            if(doc.RootElement.ValueKind!=JsonValueKind.Object)throw new JsonException("expected recall object");
            if(!doc.RootElement.TryGetProperty("entries",out var arr)||arr.ValueKind==JsonValueKind.Null) {
                lock(recallGate)entry.Notes=Array.Empty<SidekickMemoryEntry>();
                return;
            }
            if(arr.ValueKind!=JsonValueKind.Array)throw new JsonException("expected entries array");
            var list=new List<SidekickMemoryEntry>();
            foreach(var item in arr.EnumerateArray()) {
                if(item.ValueKind!=JsonValueKind.Object)throw new JsonException("expected memory entry object");
                int d=item.TryGetProperty("day",out var dv)&&dv.ValueKind==JsonValueKind.Number&&dv.TryGetInt32(out int dn)?dn:day;
                string? Read(string key)=>item.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
                if(Read("text") is {Length:>0} text)list.Add(new(d,Read("kind")??"find",text,Read("entity"),Read("status")){SourceGame=Read("source_game")});
            }
            lock(recallGate)entry.Notes=list.ToArray();
        } catch(Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException) {
            RecordFailure(path,e.Message);
        } finally {
            lock(recallGate)entry.InFlight=false;
        }
    }

    public bool Forget(string keyword) {
        if(!Durable||string.IsNullOrWhiteSpace(keyword))return false;
        return QueueWrite("/memory/v1/forget",new{ns=namespaceKey,keyword});
    }

    // The bool reports dispatch; provider confirmation arrives off the game thread.
    private bool QueueWrite(string path,object body) {
        if(InCooldown)return false;
        lock(writes) {
            writes.Enqueue((path,body));
            if(writes.Count==1)_=Task.Run(DrainWrites);
        }
        return true;
    }

    private async Task DrainWrites() {
        while(true) {
            (string path,object body) write;
            lock(writes)write=writes.Peek();
            if(!InCooldown)await SendWrite(write.path,write.body).ConfigureAwait(false);
            lock(writes) {
                writes.Dequeue();
                if(writes.Count==0)return;
            }
        }
    }

    private async Task SendWrite(string path,object body) {
        try {
            string raw=await PostRaw(path,body).ConfigureAwait(false);
            using var doc=JsonDocument.Parse(raw);
            if(doc.RootElement.ValueKind!=JsonValueKind.Object||!doc.RootElement.TryGetProperty("ok",out var ok)||ok.ValueKind!=JsonValueKind.True)
                RecordFailure(path,"provider did not confirm write");
            else if(path=="/memory/v1/forget") {
                // Discard entries as well as pending refreshes' ownership of the cache.
                lock(recallGate){recalls.Clear();recallOrder.Clear();}
            }
        } catch(Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException) {
            RecordFailure(path,e.Message);
        }
    }

    private async Task<string> PostRaw(string path,object body) {
        using var req=new HttpRequestMessage(HttpMethod.Post,baseUrl+path);
        if(token!=null)req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        string json;
        if(companion==null)json=JsonSerializer.Serialize(body,JsonOpts);
        else {
            var payload=JsonSerializer.SerializeToNode(body,JsonOpts)!.AsObject();
            payload["companion"]=companion;
            json=payload.ToJsonString(JsonOpts);
        }
        req.Content=new StringContent(json,Encoding.UTF8,"application/json");
        using var resp=await client.SendAsync(req).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    private void RecordFailure(string path,string reason) {
        Interlocked.Exchange(ref cooldownUntilUtcTicks,DateTime.UtcNow.AddSeconds(15).Ticks);
        ReportWarning(warn,$"Remote sidekick memory {path} failed; cooling down for 15 seconds: {reason}");
    }

    internal static void ReportWarning(Action<string>? warn,string message) {
        if(warn!=null)warn(message);
        else System.Diagnostics.Trace.TraceWarning(message);
    }
}

/// <summary>
/// Hybrid memory provider: local store guarantees instant offline durability and
/// zero-latency recall; external HTTP provider receives best-effort async mirrors
/// and contributes cross-game recall when reachable.
/// </summary>
public sealed class HybridSidekickMemory : ISidekickMemory {
    private readonly ISidekickMemory local;
    private readonly HttpSidekickMemory remote;

    public string ProviderId=>$"hybrid({local.ProviderId}+{remote.ProviderId})";
    public bool Durable=>local.Durable||remote.Durable;

    public HybridSidekickMemory(ISidekickMemory local,HttpSidekickMemory remote) {
        this.local=local;this.remote=remote;
    }

    public bool Note(int day,string kind,string text,string? entity=null,string? status=null) {
        bool ok=local.Note(day,kind,text,entity,status);
        remote.Note(day,kind,text,entity,status);
        return ok;
    }

    public bool NotePromise(int day,string text,string? entity=null)=>Note(day,"promise",text,entity,"open");

    public bool ResolvePromise(string textOrPrefix,string newStatus="done") {
        bool ok=local.ResolvePromise(textOrPrefix,newStatus);
        remote.ResolvePromise(textOrPrefix,newStatus);
        return ok;
    }

    public bool TryResolveMatchingPromise(int day,params string[] keywords) {
        bool ok=local.TryResolveMatchingPromise(day,keywords);
        remote.TryResolveMatchingPromise(day,keywords);
        return ok;
    }

    public SidekickMemoryEntry[] OpenPromises(int day)=>local.OpenPromises(day);
    public SidekickMemoryEntry[] RecentSummaries(int day,int count=3)=>local.RecentSummaries(day,count);

    public SidekickMemoryEntry[] Recall(string query,int day,bool planning=false) {
        var primary=local.Recall(query,day,planning);
        var extra=remote.Recall(query,day,planning);
        if(extra.Length==0)return primary;
        var seen=new HashSet<string>(primary.Select(e=>e.Kind+"|"+e.Text),StringComparer.Ordinal);
        var merged=new List<SidekickMemoryEntry>(primary);
        foreach(var e in extra) {
            if(seen.Add(e.Kind+"|"+e.Text))merged.Add(e);
            if(merged.Count>=(planning?5:6))break;
        }
        return merged.ToArray();
    }

    public bool Forget(string keyword) {
        bool ok=local.Forget(keyword);
        remote.Forget(keyword);
        return ok;
    }
}

public static class SidekickMemoryFactory {
    public static ISidekickMemory Create(string? provider,string? localPath,string namespaceKey,string? endpoint,string? tokenFile=null,Action<string>? warn=null,string? companion=null) {
        string mode=(provider??"local_json").Trim().ToLowerInvariant();
        if(mode=="none")return new NullSidekickMemory();
        string? token=ReadToken(tokenFile,warn);
        if(mode=="http"&&!string.IsNullOrWhiteSpace(endpoint))return new HttpSidekickMemory(endpoint,namespaceKey,token,warn,companion:companion);
        var local=new FarmhandMemory(localPath);
        if(mode=="hybrid"&&!string.IsNullOrWhiteSpace(endpoint))return new HybridSidekickMemory(local,new HttpSidekickMemory(endpoint,namespaceKey,token,warn,companion:companion));
        return local;
    }

    private static string? ReadToken(string? tokenFile,Action<string>? warn) {
        if(string.IsNullOrWhiteSpace(tokenFile))return null;
        if(tokenFile.StartsWith("~/",StringComparison.Ordinal))
            tokenFile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),tokenFile[2..]);
        if(!File.Exists(tokenFile))return null;
        try {
            string raw=File.ReadAllText(tokenFile).Trim();
            if(raw.StartsWith("{",StringComparison.Ordinal)) {
                using var doc=JsonDocument.Parse(raw);
                if(doc.RootElement.TryGetProperty("token",out var t)&&t.ValueKind==JsonValueKind.String)return t.GetString();
                return null;
            }
            return raw.Length>0?raw:null;
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException){
            HttpSidekickMemory.ReportWarning(warn,$"Could not read remote sidekick memory token file: {e.Message}");
            return null;
        }
    }
}
