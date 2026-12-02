using System.Diagnostics;
namespace Together;

public sealed record ModelTiming(double PackMs,double HttpMs,double ParseMs,double TotalMs,string Purpose,int? ReasoningTokens,ModelRequestShape? Shape=null);
// Hashes identify changing cache inputs without recording credentials or state.
// They describe the outgoing request, not the provider's private cache key.
public sealed record ModelRequestShape(string SystemHash,string ToolsHash,int ToolCount,int SystemCharacters,int ToolCharacters) {
    public static ModelRequestShape Create(string system,object definitions) {
        var tools=System.Text.Json.JsonSerializer.SerializeToElement(definitions,AgentJson.Options);
        string json=tools.GetRawText();
        string Hash(string text)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        return new(Hash(system),Hash(json),tools.GetArrayLength(),system.Length,json.Length);
    }
}
// Only immutable numbers and a stage label cross from the HTTP worker to UI.
public sealed class ModelRequestProgress {
    private string stage="整理上下文";
    public string Stage=>Volatile.Read(ref stage);
    public void Set(string value)=>Volatile.Write(ref stage,value);
}
