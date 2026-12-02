namespace Together;

// Native calendar facts are available before entering an event. Unknown modded
// condition formats stay visible instead of becoming guessed routes or times.
public sealed record FestivalCalendarEntry(string id,string name,int day,string? location,int? opens,int? closes,bool conditions_known,string? entry_conditions);
public static class FestivalCalendar {
    public static FestivalCalendarEntry? Entry(string key,string name,string season,int today,string? conditions) {
        if(!key.StartsWith(season,StringComparison.Ordinal)||!int.TryParse(key[season.Length..],out int day)||day<today||day>28)return null;
        var parts=(conditions??"").Split('/');
        var times=parts.Length==2?parts[1].Split(' ',StringSplitOptions.RemoveEmptyEntries):Array.Empty<string>();
        bool valid=parts.Length==2&&!string.IsNullOrWhiteSpace(parts[0])&&times.Length==2;
        int opens=0,closes=0;
        valid=valid&&int.TryParse(times[0],out opens)&&int.TryParse(times[1],out closes)&&opens>=600&&closes<=2600&&opens<=closes&&opens%100<60&&closes%100<60;
        return new(key,name,day,valid?parts[0]:null,valid?opens:null,valid?closes:null,valid,conditions);
    }
    public static object View(IEnumerable<FestivalCalendarEntry> entries,int today) {
        var rows=entries.OrderBy(e=>e.day).ToArray();
        return new{today=rows.FirstOrDefault(e=>e.day==today),upcoming=rows.Where(e=>e.day>today).Take(2).ToArray(),
            source="native_festival_dates_and_conditions",note="传统节日按入场时段前往location，原生检查实际准入；player.festival_visit用于被动节日。无须先进入会场才能知道日期地点。"};
    }
}
