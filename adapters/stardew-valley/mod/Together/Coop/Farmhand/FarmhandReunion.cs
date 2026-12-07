using StardewValley;

namespace Together;

internal sealed partial class FarmhandCompanion {
    private const string MetHostKey="StardewAgent.Together/MetHost";
    private (ulong Farm,long Host,long Guest)? greeted;
    private bool greetPending;
    private DateTime greetAfter;

    private string? LastWork(int beforeDay) {
        if(beforeDay<=0||!config.CoopRemember||journal==null)return null;
        var entry=journal is HttpSidekickMemory?previousSummary:journal.RecentSummaries(beforeDay-1,1).FirstOrDefault();
        if(entry==null||entry.Day>=beforeDay)return null;
        string body=HumanizeSummary(entry.Text);
        if(body.Length==0)return null;
        return (entry.Day==beforeDay-1?"昨天":"前两天")+body;
    }

    private void GreetOnJoining() {
        if(!greetPending||journalLoad is {Remind:true}||DateTime.UtcNow<greetAfter||!ChatPeerAvailable()||session is not {} s)return;
        greetPending=false;greeted=(s.Farm,s.Host,s.Guest.UniqueMultiplayerID);
        bool returning=config.CoopRemember&&Game1.player.modData.TryGetValue(MetHostKey,out var prior)&&prior==s.Host.ToString();
        if(config.CoopRemember)Game1.player.modData[MetHostKey]=s.Host.ToString();
        string hi=Game1.timeOfDay<1000?"早呀":Game1.timeOfDay>=1800?"晚上好":"嗨";
        string me=Game1.player.Name;
        string line;
        if(duePromises.LastOrDefault(p=>p.Day<day) is {} promise) {
            string p=FarmhandPrompt.Short(promise.Text,36);
            line=Tone(
                $"{hi}，我来啦！还记得你说的“{p}”，这就安排上。",
                $"{hi}~我来啦！记着你说的“{p}”，这就去办喵~",
                $"{hi}，我上线啦。你托我的“{p}”我可没忘，这就开工。",
                $"{hi}。记得你说的“{p}”，我去办。",
                $"{hi}，我回来啦~你说的“{p}”我都记在心上呢，这就去忙。");
            morningReminder=false;
        } else if(LastWork(day) is {} work) {
            line=Tone(
                $"{hi}，我回来啦！{work}今天也继续一起加油吧。",
                $"{hi}~我又回来啦！{work}今天也元气满满喵~",
                $"{hi}，又上线了！{work}今天咱俩怎么安排？",
                $"{hi}。{work}今天继续。",
                $"{hi}，回来陪你啦~{work}今天慢慢来就好。");
        } else if(returning) {
            line=Tone(
                $"{hi}，我回来啦！先去照料农场，有事随时叫我~",
                $"{hi}~我回来啦！先去把农场照顾好，随时叫我喵~",
                $"{hi}，我又来了！先帮你把地看住，忙完我可要去摸鱼啦。",
                $"{hi}。我先去农场看看。",
                $"{hi}，我回来啦~农场这边有我照看，你安心玩就好。");
        } else if(PlayTogether) {
            line=Tone(
                $"{hi}，我是{me}！你照常玩就行，我来帮你搭把手。",
                $"{hi}~我是{me}！你照常玩就好，我跟在附近帮忙喵~",
                $"{hi}，我是{me}！今天跟着你混，有活我搭把手。",
                $"{hi}，我是{me}。你先走，我在旁边搭手。",
                $"{hi}，我是{me}~今天陪在你身边一起玩呀。");
        } else {
            line=Tone(
                $"{hi}，我是{me}，先去照料农场啦，有事随时叫我！",
                $"{hi}~我是{me}，先去把菜地照顾好，想聊天随时喊我喵~",
                $"{hi}，我是{me}，先去把农活收拾利索，等会儿有空去摸鱼！",
                $"{hi}，我是{me}。我先去照看农场，有需要再叫我。",
                $"{hi}，我是{me}~农场我先帮着打理，你随时来找我聊天呀。");
        }
        SayToHost(line);nextSpeech=DateTime.UtcNow.AddSeconds(12);
    }
}
