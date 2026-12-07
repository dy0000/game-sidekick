namespace Together;

// Display intentions once per accepted response, never infer completion from prose.
public sealed record StudioPlanEntry(string id,string text,string date,int time,string location);
public sealed class StudioPlanFeed {
    private string run="";
    private readonly List<StudioPlanEntry> entries=new();
    public void Add(string runId,int decision,string text,string date,int time,string location) {
        if(run!=runId){entries.Clear();run=runId;}
        entries.Add(new($"{runId}:{decision}",text[..Math.Min(1200,text.Length)],date,time,location));
        if(entries.Count>50)entries.RemoveRange(0,entries.Count-50);
    }
    public StudioPlanEntry[] Read(string runId)=>run==runId?entries.ToArray():Array.Empty<StudioPlanEntry>();
    public void Clear(){run="";entries.Clear();}
}
