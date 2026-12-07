using System.Text.Encodings.Web;
using System.Text.Json;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.GameData.Buildings;
using StardewValley.GameData.Crops;
using StardewValley.GameData.Machines;
using StardewValley.Internal;
using StardewValley.Inventories;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject=StardewValley.Object;
using ToolKind=Together.CoopToolLoadout.ToolKind;

namespace Together;

internal sealed partial class CoopHostDirector {
    private void InstallChatHook() {
        recorder=this;
        var harmony=new Harmony(modId+".coop-recorder");
        harmony.Patch(AccessTools.Method(typeof(ChatBox),nameof(ChatBox.receiveChatMessage)),postfix:new HarmonyMethod(typeof(CoopHostDirector),nameof(RecordReceivedChat)));
        harmony.Patch(AccessTools.Method(typeof(ChatBox),nameof(ChatBox.addMessage)),postfix:new HarmonyMethod(typeof(CoopHostDirector),nameof(RecordLocalMessage)));
        harmony.Patch(AccessTools.Method(typeof(Multiplayer),nameof(Multiplayer.sendChatMessage)),postfix:new HarmonyMethod(typeof(CoopHostDirector),nameof(RecordSentChat)));
    }

    private void OnCoopChat(string speaker,string target,string kind,string text) {
        int separator=text.IndexOf(BanterFollowUp);
        string line=separator<0?text:text[..separator];
        if(RecordChat(speaker,target,kind,line)&&separator<0&&kind is "chat" or "private_chat"&&
            FarmhandHost.IsSister(speaker,host.Peers.Values)&&speaker!=Player.Name&&OwnsInput()&&config.CoopChat)
            sisterChat=(speaker,FarmhandPrompt.Short(line.Replace("*",""),140));
    }
    private bool RecordChat(string speaker,string target,string kind,string text) {
        if(!FarmhandHost.IsHost()||string.IsNullOrWhiteSpace(text))return false;
        long nowMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string trimmed=text.Trim();
        if(lastChat.TryGetValue(speaker,out var previous)&&previous.Text==trimmed&&nowMs-previous.At<2500)return false;
        lastChat[speaker]=(trimmed,nowMs);
        if(kind is "chat" or "private_chat") {
            if(FarmhandHost.IsSister(speaker,host.Peers.Values))lastAnyChatAt=DateTime.UtcNow;
            recentChat.Enqueue((speaker,FarmhandPrompt.Short(trimmed,140)));
            if(recentChat.Count>4)recentChat.Dequeue();
        }
        if(root==null)return true;
        int chatDay=Day;
        string folder=chatDay==day&&dayDir!=null?dayDir:Path.Combine(root,"days",$"day-{chatDay:D3}-{Season}-{Game1.dayOfMonth:D2}");
        string line=JsonSerializer.Serialize(new{day=chatDay,game_time=Time,unix_ms=nowMs,speaker,target,kind,text},LogJson)+"\n";
        WriteOptional(()=>{Directory.CreateDirectory(folder);File.AppendAllText(Path.Combine(folder,"chat.jsonl"),line);File.AppendAllText(Path.Combine(folder,"events.jsonl"),line);});
        return true;
    }
    private static string FarmerName(long id)=>Game1.GetPlayer(id)?.Name??id.ToString();
    private static void RecordReceivedChat(long sourceFarmer,int chatKind,string message) {
        if(recorder==null||!FarmhandHost.IsHost()||sourceFarmer==Player.UniqueMultiplayerID||CoopFarmBlueprint.IsAiChatEcho(sourceFarmer,message))return;
        recorder.OnCoopChat(sourceFarmer==0?"system":FarmerName(sourceFarmer),chatKind==3?Player.Name:"all",
            chatKind switch{1=>"alert",2=>"notice",3=>"private_chat",_=>"chat"},message);
    }
    private static void RecordSentChat(string __1,long __2) {
        if(recorder==null||!FarmhandHost.IsHost())return;
        recorder.RecordChat(Player.Name,__2==0?"all":FarmerName(__2),__2==0?"chat":"private_chat",__1);
    }
    private static void RecordLocalMessage(string message) {
        if(string.IsNullOrWhiteSpace(message)||CoopFarmBlueprint.IsAiChatEcho(0,message))return;
        recorder?.RecordChat("system","all","notice",message);
    }
}
