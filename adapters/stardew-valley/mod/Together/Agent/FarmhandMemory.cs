using System.Text.Json;

namespace Together;

internal sealed class FarmhandMemory : ISidekickMemory {
    internal sealed record Entry(int Day,string Kind,string Text,string? Entity=null,string? Status=null);
    private readonly string? path;
    private readonly List<Entry> entries;
    public string ProviderId=>"local_json";
    public bool Durable {get;private set;}

    internal FarmhandMemory(string? path) {
        this.path=path;
        try {
            var stored=path!=null&&File.Exists(path)?JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path)):null;
            entries=Retain((stored??new()).Where(e=>e is { Kind:"find" or "preference" or "promise" or "work_summary" or "milestone", Text.Length:>0 }));
            Durable=path!=null;
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException){entries=new();Durable=false;}
    }

    private static int Limit(string kind)=>kind switch {
        "preference"=>32,
        "promise"=>16,
        "work_summary"=>14,
        "milestone"=>24,
        _=>96
    };

    private static List<Entry> Retain(IEnumerable<Entry> notes)=>notes.GroupBy(e=>e.Kind).SelectMany(g=>g.TakeLast(Limit(g.Key))).OrderBy(e=>e.Day).ToList();

    public bool Note(int day,string kind,string text,string? entity=null,string? status=null) {
        text=FarmhandPrompt.Short(text,180).Trim();
        if(text.Length==0||kind is not("find" or "preference" or "promise" or "work_summary" or "milestone"))return false;
        if(kind=="work_summary") {
            entries.RemoveAll(e=>e.Kind=="work_summary"&&e.Day==day);
        } else if(entries.Any(e=>e.Kind==kind&&(kind=="milestone"&&entity!=null?e.Entity==entity:
            e.Text==text&&(kind is "preference" or "milestone"||e.Day==day))))return false;
        string? normalizedStatus=kind=="promise"?(string.IsNullOrEmpty(status)?"open":status):status;
        entries.Add(new(day,kind,text,FarmhandPrompt.Short(entity,48),normalizedStatus));
        if(entries.Count(e=>e.Kind==kind)>Limit(kind))entries.RemoveAt(entries.FindIndex(e=>e.Kind==kind));
        Save();
        return true;
    }

    public bool NotePromise(int day,string text,string? entity=null)=>Note(day,"promise",text,entity,"open");

    public bool ResolvePromise(string textOrPrefix,string newStatus="done") {
        if(string.IsNullOrWhiteSpace(textOrPrefix))return false;
        int idx=entries.FindIndex(e=>e.Kind=="promise"&&(e.Status??"open")=="open"&&e.Text.Equals(textOrPrefix,StringComparison.OrdinalIgnoreCase));
        if(idx<0)idx=entries.FindLastIndex(e=>e.Kind=="promise"&&(e.Status??"open")=="open"&&e.Text.Contains(textOrPrefix,StringComparison.OrdinalIgnoreCase));
        if(idx<0)return false;
        var before=entries[idx];entries[idx]=before with{Status=newStatus};
        Save();
        if(path!=null&&!Durable){entries[idx]=before;return false;}
        return true;
    }

    public bool TryResolveMatchingPromise(int day,params string[] keywords) {
        if(keywords.Length==0)return false;
        int idx=entries.FindLastIndex(e=>e.Kind=="promise"&&FarmhandPrompt.PromiseDue(ToSidekick(e),day)&&(e.Status??"open")=="open"&&
            keywords.Any(k=>k.Length>0&&e.Text.Contains(k,StringComparison.OrdinalIgnoreCase)));
        if(idx<0)return false;
        entries[idx]=entries[idx] with{Status="done"};
        Save();
        return true;
    }

    public bool Forget(string keyword) {
        if(string.IsNullOrWhiteSpace(keyword))return false;
        int removed=entries.RemoveAll(e=>e.Text.Contains(keyword.Trim(),StringComparison.OrdinalIgnoreCase)||(e.Entity!=null&&e.Entity.Contains(keyword.Trim(),StringComparison.OrdinalIgnoreCase)));
        if(removed>0)Save();
        return removed>0;
    }

    internal Entry[] OpenPromises(int day)=>entries.Where(e=>e.Kind=="promise"&&e.Day<=day&&(e.Status??"open")=="open").TakeLast(6).ToArray();
    SidekickMemoryEntry[] ISidekickMemory.OpenPromises(int day)=>OpenPromises(day).Select(ToSidekick).ToArray();

    internal Entry[] RecentSummaries(int day,int count=3)=>entries.Where(e=>e.Kind=="work_summary"&&e.Day<=day).OrderByDescending(e=>e.Day).Take(count).ToArray();
    SidekickMemoryEntry[] ISidekickMemory.RecentSummaries(int day,int count)=>RecentSummaries(day,count).Select(ToSidekick).ToArray();
    private static SidekickMemoryEntry ToSidekick(Entry e)=>new(e.Day,e.Kind,e.Text,e.Entity,e.Status);

    internal static string ChallengePath(string root,string name) {
        string safeName=string.Concat(name.Select(c=>Path.GetInvalidFileNameChars().Contains(c)||char.IsControl(c)?'_':c)).Trim(' ','.');
        return Path.Combine(root,"memory",$"{safeName}.json");
    }

    private void Save() {
        if(path==null)return;
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string next=path+".tmp";File.WriteAllText(next,JsonSerializer.Serialize(entries));File.Move(next,path,true);Durable=true;
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){Durable=false;}
    }

    private static readonly string[] TaskTerms={"浇水","采集","收获","摘菜","补水","农活","照料","作物","森林","水壶","钓鱼","海滩","矿洞","挖矿","箱子","出货","动物","鸡","牛","机器","温室","清障","播种"};
    private static readonly HashSet<string> ChatWords=new(StringComparer.OrdinalIgnoreCase){"今天","现在","什么","怎么","记得","一个","有没有","可以","我说","说过","一下"};

    private static string[] Search(string query)=>MemoryRecall.SearchTerms(query).Concat(TaskTerms.Where(term=>query.Contains(term,StringComparison.Ordinal)))
        .Where(t=>!ChatWords.Contains(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal Entry[] Recall(string query,int day,bool planning=false) {
        var terms=Search(query);
        string? broad=planning?null:
            query.Contains("什么发现",StringComparison.Ordinal)||query.Contains("什么见闻",StringComparison.Ordinal)?"find":
            query.Contains("什么偏好",StringComparison.Ordinal)||query.Contains("记得我说过什么",StringComparison.Ordinal)?"preference":
            query.Contains("干了什么",StringComparison.Ordinal)||query.Contains("忙得怎么样",StringComparison.Ordinal)||query.Contains("做了什么",StringComparison.Ordinal)?"work_summary":
            query.Contains("约定",StringComparison.Ordinal)||query.Contains("答应",StringComparison.Ordinal)||query.Contains("待办",StringComparison.Ordinal)?"promise":null;

        var eligible=entries.Where(e=>(e.Kind=="preference"||e.Day<=day)&&(!planning||e.Kind=="preference"||(e.Kind=="promise"&&(e.Status??"open")=="open")));
        return eligible
            .Select(e=>(entry:e,score:
                (e.Kind==broad&&(!query.Contains("昨天",StringComparison.Ordinal)||e.Day==day-1)?3:0)+
                (Entity(e) is {Length:>=2} name&&query.Contains(name,StringComparison.OrdinalIgnoreCase)?12:0)+
                terms.Count(t=>t.Length>=2&&(e.Text.Contains(t,StringComparison.OrdinalIgnoreCase)||e.Entity?.Contains(t,StringComparison.OrdinalIgnoreCase)==true))*3))
            .Where(e=>e.score>=3).OrderByDescending(e=>e.score).ThenByDescending(e=>e.entry.Day)
            .Take(3).Select(e=>e.entry with{Text=FarmhandPrompt.Short(e.entry.Text,144)}).ToArray();
    }
    SidekickMemoryEntry[] ISidekickMemory.Recall(string query,int day,bool planning)=>Recall(query,day,planning).Select(ToSidekick).ToArray();

    private static string? Entity(Entry entry) {
        if(!string.IsNullOrEmpty(entry.Entity)||entry.Kind!="find")return entry.Entity;
        // Older journals stored the name only inside the verified sentence.
        int marker=entry.Text.IndexOf("到了",StringComparison.Ordinal);
        if(marker<0)return null;
        string name=entry.Text[(marker+2)..].TrimEnd('。');
        return name.Length>5&&name[2..].StartsWith("品质的",StringComparison.Ordinal)?name[5..]:name;
    }
}
