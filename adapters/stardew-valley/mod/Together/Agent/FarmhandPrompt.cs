using System.Text.Json;

namespace Together;

internal static class FarmhandPrompt {
    internal static string ChatPhrase(string text)=>text.Trim().TrimEnd('。','！','!','～','~').TrimEnd();
    internal static int? FishingInvitation(string text) {
        var m=System.Text.RegularExpressions.Regex.Match(ChatPhrase(text).TrimEnd('？','?','吧','吗','呀'),
            @"^(今晚|今天晚上|现在|今天)?(我们|咱们)?(要不要|可以|来)?(一起|陪我|跟我)?(去)?(河边|水边|湖边|海边)?(一起|陪我)?钓(鱼|一会儿鱼|一会鱼)?$");
        if(!m.Success||!(m.Groups[4].Success||m.Groups[7].Success||m.Groups[2].Success))return null;
        return m.Groups[1].Value is "今晚" or "今天晚上"?1800:0;
    }
    internal static string? CompanyRequest(string text)=>ChatPhrase(text).TrimEnd('？','?') switch {
        "一起玩" or "陪我玩" or "我们一起玩吧"=>"play",
        "陪我走走" or "陪我逛逛" or "跟我来" or "陪着我" or "陪我散步" or "陪我逛镇子" or "一起逛博物馆" or "陪我去酒吧"=>"walk",
        "自由活动" or "你去忙吧" or "不用跟着我" or "别跟着我" or "别跟了" or "今天我想自己逛" or "今天先分开走"=>"solo",
        _=>null
    };
    internal static bool PromiseDue(SidekickMemoryEntry p,int today)=>
        today>=p.Day+(p.Text.Contains("明天")?1:0);
    internal const int ConversationTurns=6;
    private static readonly HashSet<string> BuiltInPresets=new(StringComparer.Ordinal){"农场伙伴","钓鱼伙伴","冒险伙伴","农场搭子","钓鱼搭子","冒险搭子","慢热朋友","贴心恋人"};
    internal static string Short(string? value,int max) {
        if(string.IsNullOrEmpty(value))return "";
        if(value.Length<=max)return value;
        int end=char.IsHighSurrogate(value[max-1])?max-1:max;
        return value[..end];
    }

    internal static bool HasCustomPersona(string? personaName,string? customRole,string? customStyle,string? customPrompt,string? biasOverride) {
        string name=(personaName??"").Trim();
        return (name.Length>0&&!BuiltInPresets.Contains(name))
            ||!string.IsNullOrWhiteSpace(customRole)
            ||!string.IsNullOrWhiteSpace(customStyle)
            ||!string.IsNullOrWhiteSpace(customPrompt)
            ||!string.IsNullOrWhiteSpace(biasOverride);
    }

    // Persona and rules are independent of movement, chat history and receipts.
    // Keep their serialized prefix byte-for-byte stable across requests.
    internal static Profile ResolveProfile(string? personaName,string? customRole=null,string? customStyle=null,string? customPrompt=null) {
        string name=(personaName??"").Trim();
        bool isBuiltIn=name.Length==0||BuiltInPresets.Contains(name);
        var p=isBuiltIn
            ?Profile.Preset(name.Length==0?"农场伙伴":name)
            :new Profile{Role="共同经营农场的朋友",Traits="",Likes="",Dislikes="",Style="简短自然，像熟悉的朋友"};
        if(!string.IsNullOrWhiteSpace(customRole))p.Role=Short(customRole.Trim(),70);
        if(!string.IsNullOrWhiteSpace(customStyle))p.Style=Short(customStyle.Trim(),100);
        return p;
    }

    internal static string ProfilePrefix(Profile profile,string? personaName=null,string? customPrompt=null)=>JsonSerializer.Serialize(new {
        name=Short(string.IsNullOrWhiteSpace(personaName)?"农场伙伴":personaName.Trim(),32),
        role=Short(profile.Role,70),traits=Short(profile.Traits,80),likes=Short(profile.Likes,80),
        dislikes=Short(profile.Dislikes,80),style=Short(profile.Style,100),sociability=profile.Temperament.Sociability,
        custom=Short(customPrompt?.Trim(),400)
    },AgentJson.Options);

    internal static string EffectiveBiasKey(string? personaName,string? biasOverride=null) {
        string ov=(biasOverride??"").Trim().ToLowerInvariant();
        if(ov is "farm" or "fish" or "mine" or "forage")return ov;
        return personaName switch {
            "钓鱼伙伴" or "钓鱼搭子"=>"fish",
            "冒险伙伴" or "冒险搭子"=>"mine",
            "贴心恋人" or "慢热朋友"=>"forage",
            _=>"farm"
        };
    }

    internal static string PersonaBias(string? personaName,string? biasOverride=null)=>EffectiveBiasKey(personaName,biasOverride) switch {
        "fish"=>"基础农活照料妥当后，优先安排合法水域钓鱼。",
        "mine"=>"基础农活完成后，若已获授权则优先下矿采集与战斗。",
        "forage"=>"优先顾好共同农场与约定，空闲时采集或照料动物并分享小发现。",
        _=>"优先把浇水、收获、温室与动物等日常农务打理妥当，空闲再采集或钓鱼。"
    };

    internal static object[] Messages(string rules,string profilePrefix,object live)=>new object[]{
        new{role="system",content=rules+"\n人格："+profilePrefix},
        new{role="user",content=JsonSerializer.Serialize(live,AgentJson.Options)}
    };
}
