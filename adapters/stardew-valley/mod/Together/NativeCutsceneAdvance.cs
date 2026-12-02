using System.Reflection;
using Microsoft.Xna.Framework;
using StardewValley;
namespace Together;

// Use the very same button bounds and handler as the native skip button.
// A progressing scene keeps playing; only a stalled, skippable scene advances.
internal sealed class NativeCutsceneAdvance {
    private readonly TimeSpan wait;
    private readonly bool onlyWhenStalled;
    private Event? observed;
    private int command;
    private DateTime progressAt;
    private bool attempted;
    private static readonly MethodInfo? SkipBounds=typeof(Event).GetMethod("skipBounds",BindingFlags.Instance|BindingFlags.NonPublic);
    internal NativeCutsceneAdvance(double waitSeconds=5,bool onlyWhenStalled=true) {
        wait=TimeSpan.FromSeconds(waitSeconds);
        this.onlyWhenStalled=onlyWhenStalled;
    }
    internal bool Tick(DateTime now) {
        var scene=Game1.CurrentEvent;
        if(!Game1.eventUp||scene==null||scene.isFestival||scene.isWedding||scene.playerControlSequence||!scene.skippable||scene.skipped||
            Game1.options.SnappyMenus||Game1.activeClickableMenu!=null||Game1.fadeToBlack||Game1.IsFading()||Game1.locationRequest!=null) {
            observed=null;return false;
        }
        if(!ReferenceEquals(scene,observed)){observed=scene;command=scene.CurrentCommand;progressAt=now;attempted=false;return false;}
        if(onlyWhenStalled&&scene.CurrentCommand!=command){command=scene.CurrentCommand;progressAt=now;}
        if(attempted||now-progressAt<wait||SkipBounds?.Invoke(scene,null) is not Rectangle bounds||bounds.Width<=0||bounds.Height<=0)return false;
        attempted=true;
        scene.receiveMouseClick(bounds.Center.X,bounds.Center.Y);
        return true;
    }
}
