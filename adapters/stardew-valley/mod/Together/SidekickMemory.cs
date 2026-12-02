using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Together;

public sealed record SidekickMemoryEntry(int Day,string Kind,string Text,string? Entity=null,string? Status=null);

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
    private static readonly HttpClient Client=new(){Timeout=TimeSpan.FromMilliseconds(600)};
    private static readonly JsonSerializerOptions JsonOpts=new(){PropertyNameCaseInsensitive=true};
    private readonly string baseUrl;
    private readonly string namespaceKey;
    private readonly string? token;
    private int consecutiveFailures;
    private DateTime cooldownUntilUtc;

    public string ProviderId=>"http";
    public bool Durable { get; private set; }
    public bool InCooldown=>DateTime.UtcNow<cooldownUntilUtc;

    public HttpSidekickMemory(string endpoint,string namespaceKey,string? token=null) {
        this.baseUrl=endpoint.Trim().TrimEnd('/');
        this.namespaceKey=namespaceKey;
        this.token=string.IsNullOrWhiteSpace(token)?null:token.Trim();
        Durable=Uri.TryCreate(baseUrl,UriKind.Absolute,out var u)&&u.Scheme is "http" or "https";
    }

    public bool Note(int day,string kind,string text,string? entity=null,string? status=null) {
        if(!Durable)return false;
        return PostBool("/memory/v1/note",new{ns=namespaceKey,day,kind,text,entity,status});
    }

    public bool NotePromise(int day,string text,string? entity=null)=>Note(day,"promise",text,entity,"open");

    public bool ResolvePromise(string textOrPrefix,string newStatus="done") {
        if(!Durable||string.IsNullOrWhiteSpace(textOrPrefix))return false;
        return PostBool("/memory/v1/resolve",new{ns=namespaceKey,match=textOrPrefix,status=newStatus});
    }

    public bool TryResolveMatchingPromise(int day,params string[] keywords) {
        if(!Durable||keywords.Length==0)return false;
        return PostBool("/memory/v1/resolve",new{ns=namespaceKey,day,keywords,status="done"});
    }

    public SidekickMemoryEntry[] OpenPromises(int day)=>Recall("待办 约定",day,planning:true).Where(e=>e.Kind=="promise"&&(e.Status??"open")=="open").ToArray();

    public SidekickMemoryEntry[] RecentSummaries(int day,int count=3)=>Recall("昨天 干了什么",day,planning:false).Where(e=>e.Kind=="work_summary").Take(count).ToArray();

    public SidekickMemoryEntry[] Recall(string query,int day,bool planning=false) {
        if(!Durable)return Array.Empty<SidekickMemoryEntry>();
        try {
            string? raw=PostRaw("/memory/v1/recall",new{ns=namespaceKey,query,day,planning,limit=planning?4:5});
            if(string.IsNullOrWhiteSpace(raw))return Array.Empty<SidekickMemoryEntry>();
            using var doc=JsonDocument.Parse(raw);
            if(!doc.RootElement.TryGetProperty("entries",out var arr)||arr.ValueKind!=JsonValueKind.Array)return Array.Empty<SidekickMemoryEntry>();
            var list=new List<SidekickMemoryEntry>();
            foreach(var item in arr.EnumerateArray()) {
                int d=item.TryGetProperty("day",out var dv)&&dv.TryGetInt32(out int dn)?dn:day;
                string k=item.TryGetProperty("kind",out var kv)&&kv.ValueKind==JsonValueKind.String?kv.GetString()??"find":"find";
                string t=item.TryGetProperty("text",out var tv)&&tv.ValueKind==JsonValueKind.String?tv.GetString()??"":"";
                string? ent=item.TryGetProperty("entity",out var ev)&&ev.ValueKind==JsonValueKind.String?ev.GetString():null;
                string? st=item.TryGetProperty("status",out var sv)&&sv.ValueKind==JsonValueKind.String?sv.GetString():null;
                if(t.Length>0)list.Add(new(d,k,t,ent,st));
            }
            return list.ToArray();
        }catch{return Array.Empty<SidekickMemoryEntry>();}
    }

    public bool Forget(string keyword) {
        if(!Durable||string.IsNullOrWhiteSpace(keyword))return false;
        return PostBool("/memory/v1/forget",new{ns=namespaceKey,keyword});
    }

    private bool PostBool(string path,object body) {
        string? raw=PostRaw(path,body);
        if(string.IsNullOrWhiteSpace(raw))return false;
        try {
            using var doc=JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("ok",out var ok)&&ok.ValueKind==JsonValueKind.True;
        }catch{return false;}
    }

    private string? PostRaw(string path,object body) {
        if(DateTime.UtcNow<cooldownUntilUtc)return null;
        try {
            using var req=new HttpRequestMessage(HttpMethod.Post,baseUrl+path);
            if(token!=null)req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
            req.Content=new StringContent(JsonSerializer.Serialize(body,JsonOpts),Encoding.UTF8,"application/json");
            using var resp=Client.SendAsync(req).GetAwaiter().GetResult();
            if(resp.IsSuccessStatusCode) {
                consecutiveFailures=0;
                cooldownUntilUtc=default;
                return resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            }
            RecordFailure();
            return null;
        }catch{RecordFailure();return null;}
    }

    private void RecordFailure() {
        consecutiveFailures++;
        if(consecutiveFailures>=2)cooldownUntilUtc=DateTime.UtcNow.AddSeconds(30);
    }
}

/// <summary>
/// Hybrid memory provider: local store guarantees instant offline durability and
/// zero-latency recall; external HTTP provider receives best-effort async mirrors
/// and contributes cross-game recall when reachable.
/// </summary>
public sealed class HybridSidekickMemory : ISidekickMemory {
    private readonly ISidekickMemory local;
    private readonly ISidekickMemory remote;

    public string ProviderId=>$"hybrid({local.ProviderId}+{remote.ProviderId})";
    public bool Durable=>local.Durable||remote.Durable;

    public HybridSidekickMemory(ISidekickMemory local,ISidekickMemory remote) {
        this.local=local;this.remote=remote;
    }

    public bool Note(int day,string kind,string text,string? entity=null,string? status=null) {
        bool ok=local.Note(day,kind,text,entity,status);
        _ = Task.Run(()=>{try{remote.Note(day,kind,text,entity,status);}catch{}});
        return ok;
    }

    public bool NotePromise(int day,string text,string? entity=null)=>Note(day,"promise",text,entity,"open");

    public bool ResolvePromise(string textOrPrefix,string newStatus="done") {
        bool ok=local.ResolvePromise(textOrPrefix,newStatus);
        _ = Task.Run(()=>{try{remote.ResolvePromise(textOrPrefix,newStatus);}catch{}});
        return ok;
    }

    public bool TryResolveMatchingPromise(int day,params string[] keywords) {
        bool ok=local.TryResolveMatchingPromise(day,keywords);
        _ = Task.Run(()=>{try{remote.TryResolveMatchingPromise(day,keywords);}catch{}});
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
        _ = Task.Run(()=>{try{remote.Forget(keyword);}catch{}});
        return ok;
    }
}

public static class SidekickMemoryFactory {
    public static ISidekickMemory Create(string? provider,string? localPath,string namespaceKey,string? endpoint,string? tokenFile=null) {
        string mode=(provider??"local_json").Trim().ToLowerInvariant();
        if(mode=="none")return new NullSidekickMemory();
        string? token=ReadToken(tokenFile);
        if(mode=="http"&&!string.IsNullOrWhiteSpace(endpoint))return new HttpSidekickMemory(endpoint,namespaceKey,token);
        var local=new FarmhandMemory(localPath);
        if(mode=="hybrid"&&!string.IsNullOrWhiteSpace(endpoint))return new HybridSidekickMemory(local,new HttpSidekickMemory(endpoint,namespaceKey,token));
        return local;
    }

    private static string? ReadToken(string? tokenFile) {
        if(string.IsNullOrWhiteSpace(tokenFile)||!File.Exists(tokenFile))return null;
        try {
            string raw=File.ReadAllText(tokenFile).Trim();
            if(raw.StartsWith("{",StringComparison.Ordinal)) {
                using var doc=JsonDocument.Parse(raw);
                if(doc.RootElement.TryGetProperty("token",out var t)&&t.ValueKind==JsonValueKind.String)return t.GetString();
            }
            return raw.Length>0?raw:null;
        }catch{return null;}
    }
}
