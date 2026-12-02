using System.Text.Json;

namespace Together;

public static class ModelPromptLayout {
    // Keep the current goal/control scope before changing tool receipts. Re-read
    // these fields for every request; this layout never caches game state locally.
    public static object[] Messages(string system,string context,IReadOnlyList<JsonElement> history) {
        using var document=JsonDocument.Parse(context);
        var prefix=new Dictionary<string,JsonElement>();
        var state=document.RootElement.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.Clone());
        foreach(string name in new[]{"view_contract","goal","active_actors"})
            if(state.Remove(name,out var value))prefix[name]=value;
        var messages=new List<object>{new{role="system",content=system}};
        if(prefix.Count>0)messages.Add(new{role="user",content=JsonSerializer.Serialize(prefix,AgentJson.Options)});
        messages.AddRange(history.Cast<object>());
        messages.Add(new{role="user",content=prefix.Count>0?JsonSerializer.Serialize(state,AgentJson.Options):context});
        return messages.ToArray();
    }
}
