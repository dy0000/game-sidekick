using HarmonyLib;
using Microsoft.Xna.Framework.Input;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Tools;

namespace Together;
// Only replace input during the original fishing update. Never change fish/bar
// position, catch progress, RNG, stamina, time, or the native reward callbacks.
internal sealed class FishingInput : InputState {
    private readonly bool pressed;
    private FishingInput(bool pressed){this.pressed=pressed;}
    public override MouseState GetMouseState()=>Mouse(pressed);
    public override KeyboardState GetKeyboardState()=>default;
    public override GamePadState GetGamePadState()=>default;
    private static MouseState Mouse(bool held)=>new(0,0,0,held?ButtonState.Pressed:ButtonState.Released,ButtonState.Released,ButtonState.Released,ButtonState.Released,ButtonState.Released);
    private static Func<PlayerExecutor?>? ownerResolver;
    private static PlayerExecutor? Owner=>ownerResolver?.Invoke();
    private static BobberBar? treasureBar;
    private static bool seekingTreasure;
    public static void Install(string id,PlayerExecutor executor)=>Install(id,()=>executor);
    public static void Install(string id,Func<PlayerExecutor?> resolver) {
        ownerResolver=resolver;var harmony=new Harmony(id+".native-fishing-input");
        harmony.Patch(AccessTools.Method(typeof(BobberBar),nameof(BobberBar.update)),prefix:new HarmonyMethod(typeof(FishingInput),nameof(BarPrefix)),finalizer:new HarmonyMethod(typeof(FishingInput),nameof(Restore)));
        harmony.Patch(AccessTools.Method(typeof(FishingRod),nameof(FishingRod.tickUpdate)),prefix:new HarmonyMethod(typeof(FishingInput),nameof(RodPrefix)),finalizer:new HarmonyMethod(typeof(FishingInput),nameof(Restore)));
    }
    private sealed record SavedInput(InputState Input,MouseState Mouse,KeyboardState Keyboard,GamePadState Pad);
    private static SavedInput Apply(bool pressed) {
        var saved=new SavedInput(Game1.input,Game1.oldMouseState,Game1.oldKBState,Game1.oldPadState);
        Game1.input=new FishingInput(pressed);Game1.oldMouseState=Mouse(pressed);Game1.oldKBState=default;Game1.oldPadState=default;return saved;
    }
    private static void BarPrefix(BobberBar __instance,out SavedInput? __state) {
        __state=null;if(Owner?.OwnsFishing!=true||Game1.activeClickableMenu!=__instance)return;
        float center=__instance.bobberBarPos+__instance.bobberBarHeight/2f;
        float fish=__instance.bobberPosition+16;
        bool goldenBobber=Game1.currentLocation is StardewValley.Locations.DesertFestival&&Utility.GetDayOfPassiveFestival("DesertFestival")==3&&
            Game1.player.questLog.Any(q=>q.id.Value==StardewValley.Locations.DesertFestival.FISHING_QUEST_ID&&!q.completed.Value)&&!Game1.player.Items.ContainsId("GoldenBobber");
        if(!ReferenceEquals(treasureBar,__instance)){treasureBar=__instance;seekingTreasure=false;}
        bool treasureAvailable=goldenBobber&&__instance.treasure&&!__instance.treasureCaught&&__instance.treasureScale>=1;
        if(!treasureAvailable||__instance.distanceFromCatching<.22f)seekingTreasure=false;
        else if(__instance.distanceFromCatching>.8f)seekingTreasure=true;
        if(seekingTreasure)fish=__instance.treasurePosition+32;
        // Predict bar momentum rather than toggling only on position, reducing
        // overshoot. This is normal button feedback, with no guaranteed catch.
        bool press=center+__instance.bobberBarSpeed*9>fish+(seekingTreasure?0:__instance.bobberSpeed*3);
        __state=Apply(press);
    }
    private static void RodPrefix(FishingRod __instance,Farmer who,out SavedInput? __state) {
        __state=null;if(Owner is not {OwnsFishing:true} active||who!=Game1.player||who.CurrentTool!=__instance)return;
        __state=Apply(__instance.isTimingCast&&__instance.castingPower<active.FishingCastPower);
    }
    private static void Restore(SavedInput? __state) {
        if(__state==null)return;
        Game1.input=__state.Input;Game1.oldMouseState=__state.Mouse;Game1.oldKBState=__state.Keyboard;Game1.oldPadState=__state.Pad;
    }
}
