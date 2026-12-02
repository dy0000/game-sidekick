using StardewValley;
using StardewValley.Quests;

namespace Together;

internal sealed record DeliveryInspection(bool Verified,string? Error,IReadOnlyDictionary<string,int>? Before,IReadOnlyDictionary<string,int> After,IReadOnlyDictionary<string,int>? AdditionalStock=null,bool ConsumptionMatched=false,bool NativeTicket=false);

// Bind a carried native delivery, not an inventory-space request. Preparation
// keeps these slots intact; the executor rechecks after travelling to the NPC.
internal sealed class QuestDelivery {
    internal Quest Quest {get;}
    internal Item? Item {get;}
    internal int Count {get;}
    private readonly NPC npc;
    private readonly int slot;
    private Dictionary<string,int>? before;
    private uint billboardBefore;
    private string deliveredKey="";
    private QuestDelivery(Quest quest,NPC npc,int slot,Item? item,int count){Quest=quest;this.npc=npc;this.slot=slot;Item=item;Count=count;}

    internal static QuestDelivery Bind(Farmer player,Quest quest,NPC npc,int slot,string expected="") {
        if(!player.questLog.Contains(quest)||quest.completed.Value)throw new InvalidOperationException("active_quest_id_required");
        Item? item=null;int count=0;
        if(quest is ItemDeliveryQuest delivery) {
            if(slot<0||slot>=player.Items.Count||player.Items[slot] is not StardewValley.Object carried)throw new InvalidOperationException("delivery_requires_carried_item_slot");
            item=carried;count=delivery.number.Value;
            if(expected.Length>0&&item.QualifiedItemId!=expected)throw new InvalidOperationException("planned_social_item_slot_changed");
            if(count<=0||item.Stack<count||!quest.OnItemOfferedToNpc(npc,item,true))throw new InvalidOperationException("quest_does_not_accept_this_item_or_npc");
            // Native special-order callbacks run before ordinary item quests.
            if(player.team.specialOrders.Any(o=>o.onItemDelivered?.GetInvocationList().Cast<Func<Farmer,NPC,Item,bool,int>>().Any(f=>f(player,npc,item,true)>0)==true)||
                player.questLog.Any(q=>q!=quest&&!q.completed.Value&&q.OnItemOfferedToNpc(npc,item,true)))
                throw new InvalidOperationException("delivery_matches_other_quest_resolve_priority_first");
        } else if(quest is ResourceCollectionQuest or FishingQuest or SlayMonsterQuest or LostItemQuest) {
            if(!quest.OnNpcSocialized(npc,true))throw new InvalidOperationException("quest_progress_or_recipient_not_ready");
            if(quest is LostItemQuest lost) {
                item=player.Items.FirstOrDefault(i=>i?.QualifiedItemId==lost.ItemId.Value)??throw new InvalidOperationException("found_quest_item_must_be_carried");count=1;
            }
        } else throw new InvalidOperationException("quest_delivery_type_unsupported");
        // A lost-item return runs in checkAction before held-item delivery and
        // removes the first matching inventory item. Never let it steal this call.
        if(player.questLog.OfType<LostItemQuest>().Any(q=>q!=quest&&!q.completed.Value&&q.OnNpcSocialized(npc,true)))
            throw new InvalidOperationException("delivery_matches_other_quest_resolve_priority_first");
        return new(quest,npc,slot,item,count);
    }
    internal void BeforeInteraction(Farmer player) {
        var fresh=Bind(player,Quest,npc,slot,Item?.QualifiedItemId??"");
        if(!ReferenceEquals(fresh.Item,Item)||fresh.Count!=Count)throw new InvalidOperationException("social_delivery_item_or_quantity_changed");
        before=Stock(player);
        billboardBefore=Game1.stats.Get("BillboardQuestsDone");
        deliveredKey=Item==null?"":Key(Item);
    }
    internal DeliveryInspection Inspect(Farmer player) {
        var after=Stock(player);
        if(before==null)return new(false,"native_social_goal_not_verified",before,after);
        var expected=new Dictionary<string,int>(before);
        if(Item!=null){expected[deliveredKey]-=Count;if(expected[deliveredKey]==0)expected.Remove(deliveredKey);}
        // Vanilla questComplete awards one ticket on every third daily quest.
        // Bind its counter for attribution only; all additional stock may stay.
        const string ticket="(O)PrizeTicket:0";
        bool nativeTicket=Quest.dailyQuest.Value&&Quest.completed.Value&&
            Game1.stats.Get("BillboardQuestsDone")==billboardBefore+1&&(billboardBefore+1)%3==0;
        nativeTicket=nativeTicket&&after.GetValueOrDefault(ticket)-expected.GetValueOrDefault(ticket)>=1;
        var gains=InventoryBalance.Gains(before,after);
        bool verified=Quest.completed.Value&&InventoryBalance.NoLoss(expected,after);
        bool lost=!InventoryBalance.NoLoss(Quest.completed.Value?expected:before,after);
        // An unexpected deduction is an unresolved native side effect, not a
        // harmless refusal that the planner may try again. Use the existing
        // fatal conservation boundary and retain both inventories in the receipt.
        string? error=verified?null:lost?"delivery_inventory_conservation_unverified":"native_social_goal_not_verified";
        bool matched=Item==null||before.GetValueOrDefault(deliveredKey)-after.GetValueOrDefault(deliveredKey)==Count;
        return new(verified,error,before,after,gains,matched,nativeTicket);
    }
    private static string Key(Item item)=>item.QualifiedItemId+":"+item.Quality;
    private static Dictionary<string,int> Stock(Farmer player)=>player.Items.Where(i=>i!=null).GroupBy(Key).ToDictionary(g=>g.Key,g=>g.Sum(i=>i.Stack));
}
