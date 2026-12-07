using StardewValley;

namespace Together;

internal static class FarmerCapabilities {
    // The native event precondition evaluates against the current local farmer.
    internal static bool WillyPoleEventAvailable(GameLocation? beach)=>beach!=null&&
        beach.TryGetLocationEvents(out _,out var events)&&events.Keys.FirstOrDefault(key=>key.StartsWith("739330/",StringComparison.Ordinal)) is {} entry&&
        beach.checkEventPrecondition(entry)!="-1";
}
