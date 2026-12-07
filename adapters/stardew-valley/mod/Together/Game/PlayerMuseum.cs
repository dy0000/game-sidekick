using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Menus;

namespace Together;
public sealed partial class PlayerExecutor {
    private MuseumMenu? museumMenu;
    private string museumItem="",museumHeld="";
    private int museumLimit,museumBeforeCount,museumBagCount;
    private readonly HashSet<string> museumProtected=new();
    private void StartMuseumDonation(JsonElement args) {
        if(Game1.activeClickableMenu is not MuseumMenu {reOrganizing:false,heldItem:null} menu)throw new InvalidOperationException("native_museum_donation_menu_required");
        museumItem=AgentToolRegistry.Text(args,"item");museumLimit=AgentToolRegistry.Number(args,"count");
        if(museumLimit is <0 or >100)throw new InvalidOperationException("invalid_donation_count");
        museumMenu=menu;museumProtected.Clear();museumHeld="";Current!.phase="museum_select";
    }
    private void TickMuseumDonation() {
        if(Current!.phase=="museum_close") {
            if(Game1.activeClickableMenu==null){Finish("succeeded");return;}
            if(Game1.activeClickableMenu!=museumMenu)throw new InvalidOperationException("museum_close_menu_changed");
            return;
        }
        if(Game1.activeClickableMenu is not MuseumMenu menu||menu!=museumMenu)throw new InvalidOperationException("museum_menu_changed");
        if(menu.fadeTimer>0||menu.state!=MuseumMenu.placingInMuseumState)return;
        bool completed=false;
        try{TickMuseumDonation(menu);completed=true;}
        finally{if(!completed&&Game1.activeClickableMenu==menu)ReturnTransactionItem(menu);}
    }
    private void TickMuseumDonation(MuseumMenu menu) {
        var action=Current!;
        var now=DateTime.UtcNow;
        if(museumHeld.Length>0) {
            if(menu.heldItem==null||menu.heldItem.QualifiedItemId!=museumHeld)throw new InvalidOperationException("museum_held_item_changed");
            // menuMovingDown stays true in placement mode after the slide reaches height / 3.
            if(menu.menuPositionOffset<menu.height/3)return;
            Vector2 at=menu.Museum.getFreeDonationSpot();
            if(!menu.Museum.isTileSuitableForMuseumPiece((int)at.X,(int)at.Y))throw new InvalidOperationException("museum_no_free_exhibit");
            // MuseumMenu inverts this UI scaling before adding the world viewport origin.
            int screenX=(int)Utility.ModifyCoordinateForUIScale(at.X*64+32-Game1.viewport.X);
            int screenY=(int)Utility.ModifyCoordinateForUIScale(at.Y*64+32-Game1.viewport.Y);
            var ui=Game1.uiViewport;
            // MenuWithInventory draws only the lower tray here; its frame starts above the slots.
            var tray=new Rectangle(menu.xPositionOnScreen-IClickableMenu.borderWidth/2,menu.inventory.yPositionOnScreen-112,
                menu.width,menu.height-IClickableMenu.borderWidth-IClickableMenu.spaceToClearTopBorder-192);
            // A visible, unobstructed tile can be clicked even at the edge of the map.
            if(screenX<0||screenX>=ui.Width||screenY<0||screenY>=ui.Height||
                tray.Contains(screenX,screenY)||menu.okButton.containsPoint(screenX,screenY)) {
                int bottom=Math.Min(ui.Height-64,tray.Top-1);
                int dx=screenX<0?-64:screenX>=ui.Width?64:0;
                int dy=screenY<0?-64:screenY>bottom?64:0;
                if(dx==0&&dy==0)dy=64;
                var before=Game1.viewport.Location;
                Game1.panScreen(dx,dy);
                if(Game1.viewport.Location!=before)return;
                throw new InvalidOperationException("museum_exhibit_offscreen_or_obstructed_at_camera_edge");
            }
            if(now<nextInteraction)return;
            nextInteraction=now.AddMilliseconds(120);
            menu.receiveLeftClick(screenX,screenY);
            int bag=Game1.player.Items.Where(i=>i?.QualifiedItemId==museumHeld).Sum(i=>i.Stack);
            if(menu.heldItem!=null||menu.Museum.museumPieces.Length!=museumBeforeCount+1||!menu.Museum.museumPieces.TryGetValue(at,out string? donated)||"(O)"+donated!=museumHeld||museumBagCount-bag!=1)throw new InvalidOperationException("native_museum_donation_not_verified");
            action.effects.Add(new{kind="native_museum_donation",item=museumHeld,tile=at,consumed=1,museum_count=menu.Museum.museumPieces.Length});
            action.completed++;museumHeld="";return;
        }
        if(menu.menuMovingDown||menu.menuPositionOffset>0||now<nextInteraction)return;
        int slot=Enumerable.Range(0,Game1.player.Items.Count).FirstOrDefault(i=>Game1.player.Items[i] is {} item&&(museumItem.Length==0||item.QualifiedItemId==museumItem)&&!museumProtected.Contains(item.QualifiedItemId)&&menu.Museum.isItemSuitableForDonation(item),-1);
        if(slot<0||museumLimit>0&&action.completed>=museumLimit) {
            if(action.completed==0&&museumItem.Length>0)throw new InvalidOperationException("requested_museum_item_absent_already_donated_or_reserved");
            if(!menu.readyToClose())return;
            var close=menu.okButton.bounds;menu.receiveLeftClick(close.Center.X,close.Center.Y);action.phase="museum_close";return;
        }
        var selected=Game1.player.Items[slot];
        try{ValidateConsumption?.Invoke(new Dictionary<Item,int>{{selected,1}},"","");}
        catch(InvalidOperationException e){museumProtected.Add(selected.QualifiedItemId);action.effects.Add(new{kind="museum_item_reserved",item=selected.QualifiedItemId,reason=e.Message});return;}
        museumBeforeCount=menu.Museum.museumPieces.Length;museumBagCount=Game1.player.Items.Where(i=>i?.QualifiedItemId==selected.QualifiedItemId).Sum(i=>i.Stack);
        if(slot>=menu.inventory.inventory.Count)throw new InvalidOperationException("museum_inventory_slot_not_visible");
        string itemId=selected.QualifiedItemId;var bounds=menu.inventory.inventory[slot].bounds;
        nextInteraction=now.AddMilliseconds(120);menu.receiveLeftClick(bounds.Center.X,bounds.Center.Y);
        if(menu.heldItem?.QualifiedItemId!=itemId)throw new InvalidOperationException("museum_native_pickup_rejected");
        museumHeld=itemId;
    }
    internal static void ReturnTransactionItem(MenuWithInventory menu) {
        if(menu.heldItem is {} held) {
            Utility.CollectOrDrop(held);
            menu.heldItem=null;
        }
        if(menu is MuseumMenu {menuMovingDown:true} museum)museum.ReturnToDonatableItems();
    }
}
