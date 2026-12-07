using HarmonyLib;
using StardewValley;

namespace Together;

// Native executor calls BeginUsingTool directly. UI polling must not create a
// second tool action while that executor or the model owns the player.
internal static partial class OwnedPlayerInput {
    private static Func<bool> ownsPlayer=()=>false;
    private static Action<object>? audit;
    private static int auditCount;
    private static bool Owned=>ownsPlayer()
#if SIDEKICK_LAB
        &&!(legacyLab&&Game1.player?.Name=="AgentLab")
#endif
        ;
    internal static void Install(string id,Func<bool> owns,Action<object>? observed=null) {
        ownsPlayer=owns;audit=observed;auditCount=0;var harmony=new Harmony(id+".player-input-owner");
        harmony.Patch(AccessTools.Method(typeof(Game1),nameof(Game1.pressUseToolButton)),prefix:new HarmonyMethod(typeof(OwnedPlayerInput),nameof(UsePrefix)));
        harmony.Patch(AccessTools.Method(typeof(Game1),nameof(Game1.pressActionButton)),prefix:new HarmonyMethod(typeof(OwnedPlayerInput),nameof(ActionPrefix)));
    }
    private static bool UsePrefix(ref bool __result) {
        if(!Owned)return true;
#if SIDEKICK_LAB
        BlockedUses++;
#endif
        __result=true;Observe("tool");return false;
    }
    private static bool ActionPrefix(ref bool __result) {
        if(!Owned||Game1.input is NativeMenuInput)return true;
#if SIDEKICK_LAB
        BlockedActions++;
#endif
        __result=true;Observe("action");return false;
    }
    private static void Observe(string kind) {
        // Keep the first competing-input evidence, not a per-frame key log.
        if(audit==null||auditCount>=12)return;auditCount++;
        try{audit(new{kind,blocked=true,tool=Game1.player.CurrentTool?.QualifiedItemId,slot=Game1.player.CurrentToolIndex,
            focused=Game1.game1.IsActiveNoOverlay,input_type=Game1.input.GetType().FullName,
            mouse_left=Game1.input.GetMouseState().LeftButton.ToString(),mouse_right=Game1.input.GetMouseState().RightButton.ToString(),
            tool_key_down=Game1.isOneOfTheseKeysDown(Game1.input.GetKeyboardState(),Game1.options.useToolButton),
            stack=new System.Diagnostics.StackTrace(false).ToString()});}catch(Exception boundaryError) when(boundaryError is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException){BoundaryLog.Failure("Record blocked owned input",boundaryError);/* Evidence failure must not reopen the blocked input path. */}
    }
}
