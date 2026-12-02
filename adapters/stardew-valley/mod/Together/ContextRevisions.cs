using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Together;

public static class ContextRevisions {
    public static string Canonical(JsonElement value) {
        JsonNode? Sort(JsonElement e)=>e.ValueKind switch {
            JsonValueKind.Object=>new JsonObject(e.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal).Select(p=>new KeyValuePair<string,JsonNode?>(p.Name,Sort(p.Value)))),
            JsonValueKind.Array=>new JsonArray(e.EnumerateArray().Select(Sort).ToArray()),_=>JsonNode.Parse(e.GetRawText())
        };
        return Sort(value)?.ToJsonString(AgentJson.Options)??"null";
    }
    public static string Version(JsonElement value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(value))))[..16];
    public static Dictionary<string,string> Fields(JsonElement source)=>source.EnumerateObject().ToDictionary(p=>p.Name,p=>Version(p.Value));
}

// A content-versioned memo, not a claim that an old observation is still current.
// Callers first re-read the relevant native domain. Every hit still returns the full fact.
public sealed class QueryFactMemo {
    private readonly Dictionary<string,(string Version,JsonElement Fact)> facts=new();
    public static string FactVersion(string tool,JsonElement fresh) {
        var comparison=JsonNode.Parse(fresh.GetRawText());
        if(comparison is JsonObject observed)foreach(string field in new[]{"Observed","observed_day","observed_time","purpose"})observed.Remove(field);
        if(tool=="progress.catalog"&&ObservationContract.IsBundleCatalog(fresh)&&comparison is JsonObject catalog)catalog.Remove("day");
        return ContextRevisions.Version(JsonSerializer.SerializeToElement(comparison));
    }
    public static string RequestKey(string tool,JsonElement args) {
        var semanticArgs=args.ValueKind==JsonValueKind.Undefined?new JsonObject():JsonNode.Parse(args.GetRawText());
        if(semanticArgs is JsonObject query)query.Remove("purpose");
        return tool+":"+ContextRevisions.Canonical(JsonSerializer.SerializeToElement(semanticArgs));
    }
    public (JsonElement Fact,string Revision,bool Repeated) Observe(string tool,JsonElement args,JsonElement fresh) {
        string key=RequestKey(tool,args),version=FactVersion(tool,fresh);
        // A later observation timestamp alone is not a new fact. Still deliver
        // the fresh timestamp; never substitute a historical observation here.
        if(facts.TryGetValue(key,out var old)&&old.Version==version)return(fresh.Clone(),version,true);
        if(facts.Count>=64&&!facts.ContainsKey(key))facts.Remove(facts.Keys.First());
        facts[key]=(version,fresh.Clone());return(fresh.Clone(),version,false);
    }
}
