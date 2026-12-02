using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using StardewValley;
using StardewValley.Minigames;
namespace Together;
internal sealed class DartsInput : InputState {
    private readonly MouseState mouse;
    private DartsInput(Point p,bool held) {float scale=Game1.uiMode?Game1.options.uiScale:Game1.options.zoomLevel;mouse=new((int)Math.Ceiling(p.X*scale),(int)Math.Ceiling(p.Y*scale),0,held?ButtonState.Pressed:ButtonState.Released,ButtonState.Released,ButtonState.Released,ButtonState.Released,ButtonState.Released);}
    public override MouseState GetMouseState()=>mouse;
    public override KeyboardState GetKeyboardState()=>default;
    public override GamePadState GetGamePadState()=>default;
    private static PlayerExecutor? owner;
    private sealed record Saved(InputState Input,MouseState Mouse,KeyboardState Keys,GamePadState Pad);
    internal static void Install(string id,PlayerExecutor executor) {owner=executor;new Harmony(id+".native-darts-input").Patch(AccessTools.Method(typeof(Darts),nameof(Darts.tick)),prefix:new HarmonyMethod(typeof(DartsInput),nameof(Before)),finalizer:new HarmonyMethod(typeof(DartsInput),nameof(Restore)));}
    private static void Before(Darts __instance,GameTime time,out Saved? __state) {
        __state=null;if(owner?.OwnsDarts!=true)return;var input=owner.DartsInput(__instance,time);
        __state=new(Game1.input,Game1.oldMouseState,Game1.oldKBState,Game1.oldPadState);Game1.input=new DartsInput(input.Aim,input.Held);Game1.oldMouseState=default;Game1.oldKBState=default;Game1.oldPadState=default;
    }
    private static void Restore(Saved? __state) {if(__state==null)return;Game1.input=__state.Input;Game1.oldMouseState=__state.Mouse;Game1.oldKBState=__state.Keys;Game1.oldPadState=__state.Pad;}
}
