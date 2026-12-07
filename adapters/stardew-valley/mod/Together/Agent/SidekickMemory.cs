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
    Task<SidekickMemoryEntry[]> RecallAsync(string query,int day,bool planning=false)=>Task.FromResult(Recall(query,day,planning));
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
    private static readonly HttpClient DefaultClient=new();
    private static readonly JsonSerializerOptions JsonOpts=new(){PropertyNameCaseInsensitive=true};
    private readonly string baseUrl;
    private readonly string namespaceKey;
    private readonly string? token;
    private readonly string? tokenFile;
    private readonly string? companion;
    private readonly HttpClient client;
    private readonly Action<string>? warn;
    private readonly object recallGate=new();
    private readonly Dictionary<(string Query,int Day,bool Planning),RecallEntry> recalls=new();
    private readonly LinkedList<(string Query,int Day,bool Planning)> recallOrder=new();
    private readonly Queue<(string Path,object Body)> writes=new();
    private Task? writeDrain;
    private long cooldownUntilUtcTicks;

    private sealed class RecallEntry {
        internal SidekickMemoryEntry[] Notes=Array.Empty<SidekickMemoryEntry>();
        internal Task? Refresh;
    }

    public string ProviderId=>"http";
    public bool Durable {get;}
    public bool InCooldown=>DateTime.UtcNow.Ticks<Interlocked.Read(ref cooldownUntilUtcTicks);

    public HttpSidekickMemory(string endpoint,string namespaceKey,string? token=null,Action<string>? warn=null,HttpClient? client=null,string? companion=null,string? tokenFile=null) {
        this.baseUrl=endpoint.Trim().TrimEnd('/');
        this.namespaceKey=namespaceKey;
        this.token=string.IsNullOrWhiteSpace(token)?null:token.Trim();
        this.tokenFile=tokenFile?.StartsWith("~/",StringComparison.Ordinal)==true
            ?Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),tokenFile[2..]):tokenFile;
        this.companion=string.IsNullOrWhiteSpace(companion)?null:string.Concat(companion.Trim().EnumerateRunes().Take(80).Select(r=>r.ToString()));
        this.client=client??DefaultClient;
        this.warn=warn;
        Durable=Uri.TryCreate(baseUrl,UriKind.Absolute,out var u)&&u.Scheme is "http" or "https";
    }

    public bool Note(int day,string kind,string text,string? entity=null,string? status=null) {
        if(!Durable)return false;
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

    private static SidekickMemoryEntry[] LocalOpenPromises(SidekickMemoryEntry[] notes)=>notes.Where(e=>e.SourceGame==null&&e.Kind=="promise"&&(e.Status??"open")=="open").ToArray();
    public SidekickMemoryEntry[] OpenPromises(int day)=>LocalOpenPromises(Recall("待办 约定",day,planning:true));
    internal async Task<SidekickMemoryEntry[]> OpenPromisesAsync(int day)=>LocalOpenPromises(await RecallAsync("待办 约定",day,planning:true).ConfigureAwait(false));

    private static SidekickMemoryEntry[] LocalSummaries(SidekickMemoryEntry[] notes,int count)=>notes.Where(e=>e.Kind=="work_summary"&&e.SourceGame==null).Take(count).ToArray();
    public SidekickMemoryEntry[] RecentSummaries(int day,int count=3)=>LocalSummaries(Recall("昨天 干了什么",day),count);
    internal async Task<SidekickMemoryEntry[]> RecentSummariesAsync(int day,int count)=>LocalSummaries(await RecallAsync("昨天 干了什么",day).ConfigureAwait(false),count);

    public SidekickMemoryEntry[] Recall(string query,int day,bool planning=false) {
        if(!Durable)return Array.Empty<SidekickMemoryEntry>();
        lock(recallGate)return StartRecall(query,day,planning)?.Notes??Array.Empty<SidekickMemoryEntry>();
    }

    public async Task<SidekickMemoryEntry[]> RecallAsync(string query,int day,bool planning=false) {
        if(!Durable)return Array.Empty<SidekickMemoryEntry>();
        RecallEntry? entry;
        Task? refresh;
        lock(recallGate) {
            entry=StartRecall(query,day,planning);
            refresh=entry?.Refresh;
        }
        if(refresh!=null)await refresh.ConfigureAwait(false);
        lock(recallGate)return entry?.Notes??Array.Empty<SidekickMemoryEntry>();
    }

    internal Task PendingWrites() {
        lock(writes)return writeDrain??Task.CompletedTask;
    }

    // The caller holds recallGate.
    private RecallEntry? StartRecall(string query,int day,bool planning) {
        for(var node=recallOrder.First;node!=null;) {
            var next=node.Next;
            if(node.Value.Day<day-1) {
                recalls.Remove(node.Value);
                recallOrder.Remove(node);
            }
            node=next;
        }
        var key=(query,day,planning);
        if(!recalls.TryGetValue(key,out var entry)) {
            if(InCooldown)return null;
            if(recallOrder.Count==64) {
                recalls.Remove(recallOrder.First!.Value);
                recallOrder.RemoveFirst();
            }
            recalls[key]=entry=new();
            recallOrder.AddLast(key);
        }
        if(entry.Refresh?.IsCompleted!=false&&!InCooldown)entry.Refresh=Task.Run(()=>RefreshRecall(entry,query,day,planning));
        return entry;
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
        } catch(Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or IOException or UnauthorizedAccessException or FormatException) {
            RecordFailure(path,e.Message);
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
            if(writes.Count==1)writeDrain=Task.Run(DrainWrites);
        }
        return true;
    }

    private async Task DrainWrites() {
        while(true) {
            (string path,object body) write;
            lock(writes)write=writes.Peek();
            bool more;
            try {
                if(!InCooldown)await SendWrite(write.path,write.body).ConfigureAwait(false);
            } catch(Exception e) {
                RecordFailure(write.path,e.Message);
            } finally {
                lock(writes) {
                    writes.Dequeue();
                    more=writes.Count>0;
                    if(!more)writeDrain=null;
                }
            }
            if(!more)return;
        }
    }

    private async Task SendWrite(string path,object body) {
        string raw=await PostRaw(path,body).ConfigureAwait(false);
        using var doc=JsonDocument.Parse(raw);
        if(doc.RootElement.ValueKind!=JsonValueKind.Object||!doc.RootElement.TryGetProperty("ok",out var ok)||ok.ValueKind!=JsonValueKind.True)
            RecordFailure(path,"provider did not confirm write");
        else if(path=="/memory/v1/forget") {
            // Discard entries as well as pending refreshes' ownership of the cache.
            lock(recallGate){recalls.Clear();recallOrder.Clear();}
        }
    }

    private async Task<string> PostRaw(string path,object body) {
        using var req=new HttpRequestMessage(HttpMethod.Post,baseUrl+path);
        string? bearer=string.IsNullOrWhiteSpace(tokenFile)?token:ReadToken(tokenFile);
        if(bearer!=null)req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",bearer);
        string json;
        if(companion==null)json=JsonSerializer.Serialize(body,JsonOpts);
        else {
            var payload=JsonSerializer.SerializeToNode(body,JsonOpts)!.AsObject();
            payload["companion"]=companion;
            json=payload.ToJsonString(JsonOpts);
        }
        req.Content=new StringContent(json,Encoding.UTF8,"application/json");
        using var timeout=new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
        using var resp=await client.SendAsync(req,timeout.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
    }

    private void RecordFailure(string path,string reason) {
        Interlocked.Exchange(ref cooldownUntilUtcTicks,DateTime.UtcNow.AddSeconds(15).Ticks);
        warn?.Invoke($"Remote sidekick memory {path} failed; cooling down for 15 seconds: {reason}");
    }

    private static string ReadToken(string path) {
        string raw=File.ReadAllText(path).Trim();
        if(raw.StartsWith("{",StringComparison.Ordinal)) {
            using var doc=JsonDocument.Parse(raw);
            raw=doc.RootElement.ValueKind==JsonValueKind.Object&&doc.RootElement.TryGetProperty("token",out var t)&&t.ValueKind==JsonValueKind.String
                ?t.GetString()!.Trim():"";
        }
        return raw.Length>0?raw:throw new FormatException("empty memory provider token");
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

    public SidekickMemoryEntry[] Recall(string query,int day,bool planning=false)=>
        Merge(local.Recall(query,day,planning),remote.Recall(query,day,planning),planning);

    public async Task<SidekickMemoryEntry[]> RecallAsync(string query,int day,bool planning=false)=>
        Merge(await local.RecallAsync(query,day,planning).ConfigureAwait(false),
            await remote.RecallAsync(query,day,planning).ConfigureAwait(false),planning);

    private static SidekickMemoryEntry[] Merge(SidekickMemoryEntry[] primary,SidekickMemoryEntry[] extra,bool planning) {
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
        if(mode=="http"&&!string.IsNullOrWhiteSpace(endpoint))return new HttpSidekickMemory(endpoint,namespaceKey,warn:warn,companion:companion,tokenFile:tokenFile);
        var local=new FarmhandMemory(localPath);
        if(mode=="hybrid"&&!string.IsNullOrWhiteSpace(endpoint))return new HybridSidekickMemory(local,new HttpSidekickMemory(endpoint,namespaceKey,warn:warn,companion:companion,tokenFile:tokenFile));
        return local;
    }
}
