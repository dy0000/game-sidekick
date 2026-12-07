using HarmonyLib;
using StardewValley;

namespace Together;

// Read-only diagnosis, enabled solely through the existing AgentLab gate.
internal static class EnergyProbe {
    private static bool installed;
    private static Func<object>? action;
    private static readonly List<object> events=new();
    internal static void Start(string id,Func<object> current) {
        if(!installed){var harmony=new Harmony(id+".energy-probe");harmony.Patch(AccessTools.PropertySetter(typeof(Farmer),nameof(Farmer.Stamina)),prefix:new HarmonyMethod(typeof(EnergyProbe),nameof(Before)));
            harmony.Patch(AccessTools.Method(typeof(Farmer),nameof(Farmer.BeginUsingTool)),prefix:new HarmonyMethod(typeof(EnergyProbe),nameof(BeginTool)));installed=true;}
        action=current;events.Clear();
    }
    private static object Input()=>new{focused=Game1.game1.IsActiveNoOverlay,input_type=Game1.input.GetType().FullName,
        mouse_left=Game1.input.GetMouseState().LeftButton.ToString(),mouse_right=Game1.input.GetMouseState().RightButton.ToString(),old_mouse_left=Game1.oldMouseState.LeftButton.ToString(),
        tool_key_down=Game1.isOneOfTheseKeysDown(Game1.input.GetKeyboardState(),Game1.options.useToolButton),input_simulator=AccessTools.Field(typeof(Game1),"inputSimulator")?.GetValue(null)?.GetType().FullName};
    private static void BeginTool(Farmer __instance) {
        if(action==null||__instance!=Game1.player||__instance.Name!="AgentLab"||events.Count>=512)return;
        events.Add(new{kind="tool_begin",at=DateTime.UtcNow,tool=__instance.CurrentTool?.QualifiedItemId,slot=__instance.CurrentToolIndex,action=action(),input=Input(),stack=new System.Diagnostics.StackTrace(false).ToString()});
    }
    private static void Before(Farmer __instance,float value) {
        if(action==null||__instance!=Game1.player||__instance.Name!="AgentLab"||value>=__instance.Stamina||events.Count>=512)return;
        events.Add(new{kind="stamina_cost",at=DateTime.UtcNow,before=__instance.Stamina,after=value,tool=__instance.CurrentTool?.QualifiedItemId,
            __instance.UsingTool,__instance.CanMove,location=__instance.currentLocation?.NameOrUniqueName,
            frame=__instance.FarmerSprite.CurrentFrame,action=action(),input=Input(),stack=new System.Diagnostics.StackTrace(false).ToString()});
    }
    internal static object Read()=>new{events=events.ToArray(),stamina=Game1.player.Stamina,tool=Game1.player.CurrentTool?.QualifiedItemId,
        Game1.player.UsingTool,Game1.player.CanMove,location=Game1.player.currentLocation?.NameOrUniqueName,menu=Game1.activeClickableMenu?.GetType().Name,
        transitioning=Game1.fadeToBlack||Game1.locationRequest!=null,event_active=Game1.eventUp,
        tile=new[]{Game1.player.TilePoint.X,Game1.player.TilePoint.Y},frame=Game1.player.FarmerSprite.CurrentFrame};
}
