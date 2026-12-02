using System.Text.Json;
using StardewModdingAPI;
using StardewValley;

namespace Together;
public sealed partial class ModEntry {
    private string festivalActionId="";
    private bool TickFestivalAutoplay() {
        if(!Context.IsWorldReady||!AutoplayRunning)return false;
        if(Context.IsMultiplayer){PauseAutoplay("multiplayer_not_supported");return true;}
        if(festivalActionId.Length>0) {
            playerExecutor.Tick();
            var action=playerExecutor.Current;
            if(action?.command_id!=festivalActionId) {
                festivalActionId="";
                if(!TryHandoffFestival("festival_action_ownership_lost"))PauseAutoplay("节日行动控制已改变，请核对现场");
                return true;
            }
            if(action.status=="running")return true;
            festivalActionId="";
            Data.Autoplay.Record("festival_result",AgentJson.Encode(action));
            if(action.status!="succeeded") {
                if(!TryHandoffFestival(action.error??action.status))PauseAutoplay("节日行动已中断，请核对现场："+(action.error??action.status));
                return true;
            }
            Data.Autoplay.Detail="节日活动已结束，重新观察并安排工作";Notice=Data.Autoplay.Detail;
            WakeAgent("festival_finished_reobserve");agentNext=DateTime.UtcNow.AddMilliseconds(250);
            return true;
        }
        if(Game1.CurrentEvent is not {isFestival:true} festival||!FestivalRules.Supported(festival.id))return false;
        if(Game1.fadeToBlack||Game1.locationRequest!=null)return true;
        // Let the admitted travel report its native event interruption first.
        // No second controller may replace an unfinished native action.
        if(playerExecutor.Busy){
            playerExecutor.Tick();
            if(!AutoplayRunning)return true;
            if(playerExecutor.Busy){playerExecutor.Cancel();return true;}
        }
        ResetAgentRuntime();
        try {
            var action=(PlayerAction)playerExecutor.Start("player.festival",JsonSerializer.SerializeToElement(new{}));
            festivalActionId=action.command_id;
            Data.Autoplay.Detail="参加节日："+festival.FestivalName;Notice=Data.Autoplay.Detail;
            Data.Autoplay.Record("festival_started",AgentJson.Encode(new{festival=festival.id,action.command_id}));
        }catch(Exception e){TryHandoffFestival(e.Message);}
        return true;
    }
}
