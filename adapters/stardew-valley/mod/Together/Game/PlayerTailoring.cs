using System.Text.Json;
using StardewValley;
using StardewValley.Menus;
namespace Together;
public sealed partial class PlayerExecutor {
    private TailoringMenu? tailoringMenu;
    private Item? tailoringLeft,tailoringRight;
    private int tailoringLeftSlot,tailoringRightSlot,tailoringLeftBefore,tailoringRightBefore;
    private string tailoringLeftId="",tailoringRightId="";
    private bool tailoringSpendsRight;
    internal static object ReadTailoring(JsonElement args) {
        if(Game1.activeClickableMenu is not TailoringMenu m)return new{opened=false};
        int a=AgentToolRegistry.Number(args,"left_slot",-1),b=AgentToolRegistry.Number(args,"right_slot",-1);
        Item? Slot(int i)=>i>=0&&i<Game1.player.Items.Count?Game1.player.Items[i]:null;
        return new{opened=true,busy=m.IsBusy(),left=AgentToolRegistry.ItemInfo(m.leftIngredientSpot.item),right=AgentToolRegistry.ItemInfo(m.rightIngredientSpot.item),held=AgentToolRegistry.ItemInfo(m.heldItem),valid=a>=0&&b>=0?m.IsValidCraft(Slot(a),Slot(b)):m.IsValidCraft(m.leftIngredientSpot.item,m.rightIngredientSpot.item),recipes=m._tailoringRecipes,note="配方是原生条件/可能产物；不预言随机结果"};
    }
    private void StartTailoring(JsonElement args) {
        tailoringMenu=Game1.activeClickableMenu as TailoringMenu??throw new InvalidOperationException("native_tailoring_menu_required");var m=tailoringMenu;
        if(m.IsBusy()||m.heldItem!=null||m.leftIngredientSpot.item!=null||m.rightIngredientSpot.item!=null)throw new InvalidOperationException("native_tailoring_has_unclaimed_items");
        tailoringLeftSlot=AgentToolRegistry.Number(args,"left_slot",-1);tailoringRightSlot=AgentToolRegistry.Number(args,"right_slot",-1);
        if(tailoringLeftSlot<0||tailoringRightSlot<0||tailoringLeftSlot>=Game1.player.Items.Count||tailoringRightSlot>=Game1.player.Items.Count||tailoringLeftSlot==tailoringRightSlot)throw new InvalidOperationException("distinct_tailoring_slots_required");
        tailoringLeft=Game1.player.Items[tailoringLeftSlot];tailoringRight=Game1.player.Items[tailoringRightSlot];
        if(tailoringLeft==null||tailoringRight==null||tailoringLeft.QualifiedItemId==tailoringRight.QualifiedItemId||!m.IsValidCraft(tailoringLeft,tailoringRight))throw new InvalidOperationException("native_tailoring_recipe_invalid");
        // Prismatic custom dye continues into a different native menu; use the dedicated dye-pot workflow.
        if(tailoringRight.QualifiedItemId is "(O)74" or "(O)PrismaticShard"&&tailoringLeft is StardewValley.Objects.Clothing)throw new InvalidOperationException("use_dye_pots_for_custom_clothing_color");
        CapacityAdapter.RequireSlots(Game1.player,2);
        tailoringLeftId=tailoringLeft.QualifiedItemId;tailoringRightId=tailoringRight.QualifiedItemId;
        tailoringLeftBefore=TailoringTotal(tailoringLeftId,m);tailoringRightBefore=TailoringTotal(tailoringRightId,m);
        tailoringSpendsRight=m.GetRecipeForItems(tailoringLeft,tailoringRight)?.SpendRightItem??true;
        ValidateConsumption?.Invoke(new Dictionary<Item,int>{{tailoringLeft,1},{tailoringRight,tailoringSpendsRight?1:0}},"","tailoring");
        NativeMenuInput.ClickMenu(m,m.inventory.inventory[tailoringLeftSlot].bounds);NativeMenuInput.ClickMenu(m,m.leftIngredientSpot.bounds);
        NativeMenuInput.ClickMenu(m,m.inventory.inventory[tailoringRightSlot].bounds);NativeMenuInput.ClickMenu(m,m.rightIngredientSpot.bounds);
        if(m.heldItem!=null||!ReferenceEquals(m.leftIngredientSpot.item,tailoringLeft)||!ReferenceEquals(m.rightIngredientSpot.item,tailoringRight))throw new InvalidOperationException("native_tailoring_transfer_failed");
        NativeMenuInput.ClickMenu(m,m.startTailoringButton.bounds);if(!m.IsBusy())throw new InvalidOperationException("native_tailoring_did_not_start");Current!.phase="tailoring_animation";
    }
    private static int TailoringTotal(string id,TailoringMenu m)=>Game1.player.Items.Concat(new[]{m.leftIngredientSpot.item,m.rightIngredientSpot.item,m.heldItem}).Where(i=>i?.QualifiedItemId==id).Sum(i=>i!.Stack);
    private void TickTailoring() {
        var m=tailoringMenu!;if(Game1.activeClickableMenu!=m)throw new InvalidOperationException("native_tailoring_menu_changed_do_not_replay");if(m.IsBusy())return;
        if(Current!.phase=="tailoring_animation") {
            var result=m.heldItem??throw new InvalidOperationException("native_tailoring_result_missing");
            int leftSpent=tailoringLeftBefore-TailoringTotal(tailoringLeftId,m),rightSpent=tailoringRightBefore-TailoringTotal(tailoringRightId,m);
            if(rightSpent!=(tailoringSpendsRight?1:0)||leftSpent!=(ReferenceEquals(result,tailoringLeft)?0:1))throw new InvalidOperationException("native_tailoring_consumption_not_verified");
            Current.effects.Add(new{kind="native_tailored",result=AgentToolRegistry.ItemInfo(result),left_consumed=leftSpent,right_consumed=rightSpent});Current.completed=1;Current.phase="tailoring_return";
        }
        ReturnTailoringHeld(m);
        foreach(var component in new[]{m.leftIngredientSpot,m.rightIngredientSpot})if(component.item!=null){NativeMenuInput.ClickMenu(m,component.bounds);ReturnTailoringHeld(m);}
        if(!m.readyToClose())throw new InvalidOperationException("tailoring_unclaimed_input_or_output");m.exitThisMenu();Finish("succeeded");
    }
    private static void ReturnTailoringHeld(TailoringMenu m) {
        if(m.heldItem==null)return;
        int free=Enumerable.Range(0,Game1.player.Items.Count).FirstOrDefault(i=>Game1.player.Items[i]==null,-1);if(free<0)throw new InvalidOperationException("tailoring_output_capacity_required");
        NativeMenuInput.ClickMenu(m,m.inventory.inventory[free].bounds);if(m.heldItem!=null)throw new InvalidOperationException("tailoring_output_not_returned");
    }
}
