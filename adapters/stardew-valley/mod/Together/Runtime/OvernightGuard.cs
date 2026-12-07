using HarmonyLib;
using StardewValley;

namespace Together;

// 兜底：明确禁止过夜时，原生换日（睡觉或 02:00 昏倒）一律拦下，
// 避免无人值守时把存档推到下一天。
internal static class OvernightGuard {
    private static Func<bool> enabled = () => false;
    private static Action<string>? observed;
    private static int blocked;

    internal static int Blocked => blocked;

    internal static void Install(string id, Func<bool> isDisabled, Action<string>? audit = null) {
        enabled = isDisabled;
        observed = audit;
        var harmony = new Harmony(id + ".overnight-guard");
        harmony.Patch(
            AccessTools.Method(typeof(Game1), nameof(Game1.NewDay)),
            prefix: new HarmonyMethod(typeof(OvernightGuard), nameof(NewDayPrefix)));
    }

    private static bool NewDayPrefix() {
        if (!enabled()) return true;
        blocked++;
        try { observed?.Invoke("overnight_blocked"); } catch(Exception boundaryError) when(boundaryError is IOException or UnauthorizedAccessException or InvalidOperationException){BoundaryLog.Failure("Record blocked overnight input",boundaryError); /* 审计失败不得放开拦截 */ }
        return false;
    }
}
