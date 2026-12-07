using System.Text.Json;
using StardewModdingAPI;
using StardewValley;

namespace Together;
public sealed partial class ModEntry {
    private readonly StudioPlanFeed studioPlanFeed=new();
    private string studioOwner="";
    private DateTime studioLease;
    private bool studioPlayerLocked;
    private bool studioReleasing;
    private string studioGuidance="";
    private bool? studioPauseWhenUnfocused;
    private readonly Dictionary<string,string> studioRequests=new();
    private readonly Dictionary<string,string> studioReceipts=new();
    private readonly List<(DateTime Until,JsonElement Value)> studioSuggestions=new();
    private void SetupStudio() {
        Helper.Events.GameLoop.UpdateTicked+=(_,_)=>{
            if(studioReleasing&&(!Context.IsWorldReady||(!playerExecutor.Busy&&!Game1.player.UsingTool&&Game1.player.controller==null)))FinishStudioRelease();
            if(studioOwner.Length>0&&!studioReleasing&&DateTime.UtcNow>studioLease) {
                if(Context.IsWorldReady)PauseAutoplay("工作室连接已断开，交回控制");
                studioReleasing=true;ClearStudioContext();
            }
        };
        Helper.Events.GameLoop.ReturnedToTitle+=(_,_)=>ResetStudio();
        Helper.Events.GameLoop.SaveLoaded+=(_,_)=>ResetStudio();
    }
    private void ClearStudioContext(){studioGuidance="";studioSuggestions.Clear();}
    private void FinishStudioRelease(){if(studioPauseWhenUnfocused.HasValue)Game1.options.pauseWhenOutOfFocus=studioPauseWhenUnfocused.Value;studioPauseWhenUnfocused=null;studioOwner="";studioReleasing=false;ClearStudioContext();}
    private void ResetStudio(){studioPlanFeed.Clear();FinishStudioRelease();studioSuggestions.Clear();studioReceipts.Clear();studioRequests.Clear();studioPlayerLocked=false;studioGuidance="";}
    // Only a local player action may re-enable studio control. This never starts AI.
    private bool AllowStudioControl() {
        if(!Context.IsWorldReady||AutoplayRunning||studioReleasing||studioOwner.Length>0||playerExecutor.Busy||Game1.player.UsingTool||Game1.player.controller!=null){Notice="先等待当前控制和原生动作交还，再按 F10 允许工作室接管。";return false;}
        studioPlayerLocked=false;ClearStudioContext();Notice="已允许工作室接管，请回工作室开始经营。";return true;
    }
    internal string StudioStatus()=>JsonSerializer.Serialize(new {
        game="stardew-valley",protocol=2,ready=Context.IsWorldReady,
        capabilities=new{quest_delivery="carried-native-v1"},
        storage=new{game_path=Constants.GamePath,saves_path=Constants.SavesPath},
        owner=studioOwner,lease_active=studioOwner.Length>0&&studioLease>DateTime.UtcNow,
        running=Context.IsWorldReady&&AutoplayRunning,player_locked=studioPlayerLocked,
        no_overnight=Data.Autoplay.Survival.NoOvernight,survival_mode=Data.Autoplay.Survival.Mode,
        released=!Context.IsWorldReady||(!AutoplayRunning&&!playerExecutor.Busy&&!Game1.player.UsingTool&&Game1.player.controller==null),
        run_id=Context.IsWorldReady?Data.Autoplay.RunId:"",
        goal=Context.IsWorldReady?Data.Autoplay.Goal:"",
        detail=Context.IsWorldReady?Data.Autoplay.Detail:"等待进入单人存档",
        facts=Context.IsWorldReady?AgentSnapshot():null,
        activity=Context.IsWorldReady?AgentHud():"标题画面",
        plan=Context.IsWorldReady?Data.Autoplay.Plan:"",
        plan_feed=Context.IsWorldReady?studioPlanFeed.Read(Data.Autoplay.RunId):Array.Empty<StudioPlanEntry>()
    });
    internal string StudioCommand(string json) {
        using var doc=JsonDocument.Parse(json);var root=doc.RootElement;
        string op=root.GetProperty("op").GetString()??"",owner=root.GetProperty("owner").GetString()??"";
        if(owner.Length is <24 or >80)throw new InvalidOperationException("invalid_studio_owner");
        if(op=="acquire") {
            if(!Context.IsWorldReady||Context.IsMultiplayer)throw new InvalidOperationException("single_player_world_required");
            if(studioReleasing||studioOwner.Length>0&&studioOwner!=owner||studioOwner.Length==0&&AutoplayRunning)throw new InvalidOperationException("controller_already_owned");
            if(studioOwner.Length==0)ClearStudioContext();
            studioPauseWhenUnfocused??=Game1.options.pauseWhenOutOfFocus;Game1.options.pauseWhenOutOfFocus=false;
            studioOwner=owner;studioLease=DateTime.UtcNow.AddSeconds(10);return StudioStatus();
        }
        if(op=="heartbeat"){
            if(studioOwner!=owner||studioLease<DateTime.UtcNow||studioReleasing)throw new InvalidOperationException("studio_lease_required");
            studioLease=DateTime.UtcNow.AddSeconds(10);return StudioStatus();
        }
        string id=root.GetProperty("command_id").GetString()??"";
        if(id.Length is <16 or >80)throw new InvalidOperationException("invalid_command_id");
        if(studioReceipts.TryGetValue(id,out var receipt)){if(studioRequests[id]!=json)throw new InvalidOperationException("command_id_conflict");return receipt;}
        if(studioReceipts.Count>=10000)throw new InvalidOperationException("studio_command_limit");
        string Complete(string status,string? error=null) {
            var result=JsonSerializer.Deserialize<Dictionary<string,object?>>(StudioStatus())!;
            result["command_id"]=id;result["command_status"]=status;
            if(error!=null)result["rejection_code"]=error;
            string response=JsonSerializer.Serialize(result);studioReceipts[id]=response;studioRequests[id]=json;return response;
        }
        // Only explicit precondition refusals are terminal rejections. Exceptions
        // after execution begins still propagate as unknown; never claim no-op.
        string Reject(string code)=>Complete("rejected",code);
        if(studioOwner!=owner||studioLease<DateTime.UtcNow||studioReleasing)return Reject("studio_lease_required");
        switch(op) {
            case "start":
                if(studioPlayerLocked)return Reject("player_locked_resume_locally");
                string goal=root.GetProperty("goal").GetString()??"";
                if(string.IsNullOrWhiteSpace(goal)||goal.Length>2000||AutoplayRunning)return Reject("invalid_goal_or_already_running");
                // 允许调用方声明是否禁止过夜；未声明时沿用上次设置。
                if(root.TryGetProperty("no_overnight",out var noNight)&&noNight.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    Data.Autoplay.Survival.NoOvernight=noNight.ValueKind==JsonValueKind.True;
                ClearStudioContext();
                StartAutoplay(goal);if(!AutoplayRunning)return Reject("native_start_refused");break;
            // 玩家点一下游戏就把控制权永久锁死、只能人工按 F10，无人值守时会卡到直播结束。
            // 工作室是明确的接管方，允许它自己声明"重新接管"，无需外部按键。
            case "resume":
                if(!AutoplayRunning&&studioPlayerLocked) {
                    studioPlayerLocked=false;
                    string resumeGoal=root.TryGetProperty("goal",out var rg)?rg.GetString()??"":Data.Autoplay.Goal;
                    if(!string.IsNullOrWhiteSpace(resumeGoal))StartAutoplay(resumeGoal);
                    Notice=AutoplayRunning?"工作室已重新接管":"重新接管失败，请检查当前动作";
                    if(!AutoplayRunning)return Reject("native_resume_refused");
                    break;
                }
                if(!AutoplayRunning)return Reject("nothing_to_resume");
                break;
            case "release":
                PauseAutoplay("工作室停止，交回控制");ClearStudioContext();
                studioReleasing=true;
                if(!playerExecutor.Busy&&!Game1.player.UsingTool&&Game1.player.controller==null)FinishStudioRelease();break;
            case "guidance":
                if(!AutoplayRunning||studioPlayerLocked)return Reject("guidance_not_accepted");
                string guidance=root.GetProperty("text").GetString()??"";
                if(guidance.Length>300)return Reject("guidance_too_long");
                studioGuidance=guidance;
                WakeAgent("studio_commander");break;
            case "suggestion":
                if(!AutoplayRunning||studioPlayerLocked)return Reject("suggestion_not_accepted");
                var value=root.GetProperty("suggestion");
                string text=value.GetProperty("text").GetString()??"";
                long at=value.GetProperty("receivedAt").GetInt64();long age=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-at;
                studioSuggestions.RemoveAll(s=>s.Until<DateTime.UtcNow);
                if(text.Length is <1 or >500||age is < -1000 or >=30000||studioSuggestions.Count>=3)return Reject("invalid_or_expired_suggestion");
                studioSuggestions.Add((DateTime.UtcNow.AddMilliseconds(30000-age),value.Clone()));WakeAgent("viewer_suggestion");break;
            default:return Reject("unknown_studio_operation");
        }
        return Complete("committed");
    }
    private object[] StudioSuggestions() {
        studioSuggestions.RemoveAll(s=>s.Until<DateTime.UtcNow);
        return studioSuggestions.Select(s=>(object)s.Value).ToArray();
    }
    internal string StudioReceipt(string id)=>studioReceipts.TryGetValue(id,out var receipt)?receipt:"{\"unknown\":true}";
}
