using StardewValley;
using StardewValley.Menus;

namespace Together;

internal static class NativeShippingConfirmation {
    // Shipping also follows exhaustion/passout, without a player.sleep action.
    // Keep the native intro/outro/save gates and trigger its real save callback.
    internal static bool Tick() {
        if(Game1.activeClickableMenu is not ShippingMenu shipping)return false;
        if(!shipping.CanReceiveInput())return true;
        var button=shipping.currentPage==-1?shipping.okButton:shipping.backButton;
        var point=button.bounds.Center;
        shipping.receiveLeftClick(point.X,point.Y);
        return true;
    }
}
