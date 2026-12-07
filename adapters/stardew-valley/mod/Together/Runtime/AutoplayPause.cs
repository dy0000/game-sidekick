using StardewModdingAPI;
using StardewValley;

namespace Together;
public sealed partial class ModEntry {
    public void PauseAutoplay(string reason) {
        if(reason.StartsWith("玩家"))studioPlayerLocked=true;
        bool wasRunning=AutoplayRunning;
        ResetAgentRuntime();Data.Autoplay.Status="paused";Data.Autoplay.Survival.AutoResume=false;Data.Autoplay.Detail=reason;Notice=reason;
        try{SetResumeConsent(false);}catch(Exception e){Monitor.Log("无法保存自动恢复撤销："+e.GetType().Name,LogLevel.Error);}
        // A festival owns native time and event callbacks. Manual participation
        // must remain possible after either a handoff or another pause reason.
#if SIDEKICK_LAB
        bool labPause=reason.StartsWith("lab_",StringComparison.Ordinal);
#else
        const bool labPause=false;
#endif
        if(Context.IsWorldReady&&Game1.CurrentEvent is {isFestival:true})AutoplayPauseClock.Release();
        else if(wasRunning&&!labPause&&!reason.StartsWith("玩家")) {
            AutoplayPauseClock.Hold();Data.Autoplay.Record("fault_clock_held",AgentJson.Encode(new{reason,day=Game1.Date.TotalDays,time=Game1.timeOfDay,note="暂停游戏时钟；恢复AI或方向键接管解除"}));
        }
        if(wasRunning && !labPause){agentToast="自主游玩已暂停："+FriendlyAgentReason(reason);agentToastUntil=DateTime.UtcNow.AddSeconds(8);}
    }

    private bool TryHandoffFestival(string? failure=null) {
        if(!Context.IsWorldReady||!AutoplayRunning||Game1.CurrentEvent is not {isFestival:true} festival)return false;
        if(failure==null&&FestivalRules.Supported(festival.id))return false;
        string detail=failure switch {
            "festival_host_unreachable"=>"走不到主持人身旁",
            "festival_question_requires_player" or "festival_expected_response_missing"=>"遇到需要你选择的对话",
            "festival_activity_timeout"=>"活动长时间未能推进",
            "winter_star_no_suitable_unreserved_gift"=>"没有适合赠送且未被任务预留的普通礼物",
            "fair_exhibits_backpack_full" or "festival_held_item_backpack_full" or "maze_reward_backpack_full" or "capacity_no_stackable_room"=>"背包空间不足，请先整理物品",
            "fair_judge_path_stalled"=>"刘易斯的评审路线受阻",
            "festival_ice_cast_site_missing"=>"找不到可达的冰钓位置",
            _=>"活动执行受阻，请核对现场"
        };
        string reason=failure==null?$"节日「{festival.FestivalName}」尚未适配自动参与，已交回手动控制。活动结束后可在 F8 继续 AI。":$"节日「{festival.FestivalName}」需要手动接管：{detail}。活动结束后可在 F8 继续 AI。";
        Data.Autoplay.Record("festival_handoff",AgentJson.Encode(new{festival=festival.FestivalName,snapshot=AgentSnapshot(),reason,failure}));
        // Revoke unattended restart as well as the current model/action work.
        // Studio's existing release loop waits for native input ownership to end.
        studioPlayerLocked=true;
        PauseAutoplay(reason);
        if(studioOwner.Length>0){studioReleasing=true;ClearStudioContext();}
        return true;
    }
}
