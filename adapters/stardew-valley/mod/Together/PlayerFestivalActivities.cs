// Festival activity structure adapted from anqinou-art/NagiBridge (MIT).
// Copyright (c) 2026 anqinou-art. See third-party/NagiBridge-MIT.txt.
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Objects;
using StardewValley.Tools;

namespace Together;
public sealed partial class PlayerExecutor {
    private Point? festivalEntrance,festivalActivityTile;
    private string festivalActivity="",festivalActivityStage="";
    private bool festivalTileOpened,festivalSoupDone,festivalGiftDone,festivalMazeDone,festivalIceSeen;
    private string festivalRecipient="";
    private int festivalFairTokens,festivalFairScore,festivalIceScore;
    private Item? festivalGiftItem;
    private ConfirmationDialog? festivalLeaveMenu;
    private IClickableMenu? festivalActivityMenu;
    private readonly HashSet<string> festivalDisplayChosen=new();
    private readonly HashSet<int> festivalDisplayCategories=new();
    private FishingRules.Site? festivalIceSite;
    private Chest? festivalMazeChest;
    private bool festivalFairClearStarted,festivalFairCleared;
    private Point festivalJudgeTile;
    private double festivalJudgeProgress;
    private sealed record MazeLoot(string Id,int Quality,int SourceBefore,int BagBefore);
    private readonly List<MazeLoot> festivalMazeLoot=new();
    private bool festivalEntering;
    internal bool OwnsFestivalFishing=>Current?.skill=="player.festival"&&festivalEvent==Game1.CurrentEvent&&
        festivalEvent is {id:"festival_winter8",isFestival:true,playerControlSequence:true,playerControlSequenceID:"iceFishing",festivalTimer:>0};

    private void ResetFestivalActivities() {
        festivalEntrance=festivalActivityTile=null;festivalActivity=festivalActivityStage="";
        festivalTileOpened=festivalSoupDone=festivalGiftDone=festivalMazeDone=festivalIceSeen=false;
        festivalRecipient="";festivalGiftItem=null;festivalLeaveMenu=null;festivalActivityMenu=null;festivalIceSite=null;festivalMazeChest=null;
        festivalFairTokens=festivalIceScore=0;festivalFairScore=-100;festivalDisplayChosen.Clear();festivalDisplayCategories.Clear();
        festivalFairClearStarted=festivalFairCleared=festivalEntering=false;festivalJudgeProgress=0;festivalMazeLoot.Clear();
        // A resumed controller observes committed native work instead of
        // offering the same ingredient or re-running an already judged display.
        festivalSoupDone=festivalEvent?.id=="festival_summer11"&&festivalEvent.specialEventVariable2;
    }
    private string? FestivalSummary(Event e) {
        switch(e.id) {
            case "festival_spring13": {
                int score=Math.Max(Current!.completed,Game1.player.festivalScore);
                return score>=9||!festivalHadStrawHat&&HasStrawHat()
                    ?$"复活节寻蛋比赛拿了第一名（捡到 {score} 个彩蛋），太开心啦！"
                    :$"复活节寻蛋比赛捡了 {score} 个彩蛋，差一点没抢过冠军，明年再战！";
            }
            case "festival_spring24":
                return (Game1.player.dancePartner.Value?.displayName??festivalDancePartner) is {} partner
                    ?$"花舞节和 {partner} 一起跳了舞！"
                    :"今年花舞节没约到舞伴，在旁边鼓掌当气氛组啦！";
            case "festival_summer11":
                return festivalSoupDone&&festivalGiftItem is {} ingredient
                    ?$"夏威夷宴会往大锅汤里放了{ingredient.DisplayName}，不知道州长喝完什么表情！"
                    :"夏威夷宴会包里没带够格的食材，只好空手围观大家煮大锅汤啦！";
            case "festival_summer28":
                return "在海边码头看完了月光水母舞会，海面亮晶晶的好浪漫！";
            case "festival_fall16":
                if(!Game1.IsMasterGame)return "在星露谷展览会逛了一圈，和镇上大家聊得好热闹！";
                return festivalFairScore switch {
                    >=90=>$"星露谷展览会农庄展示拿了第一名（{festivalFairScore} 分），赢了好多星之代币！",
                    >=0=>$"星露谷展览会农庄展示评了 {festivalFairScore} 分，离第一名还差一点点，下次准备更厉害的货！",
                    _=>null
                };
            case "festival_fall27":
                return festivalMazeDone&&festivalMazeLoot.Count>0
                    ?"万灵节闯过迷宫开出宝箱拿到好东西啦！"
                    :"万灵节迷宫转了一圈没抢到宝箱，下次一定要摸进去！";
            case "festival_winter8": {
                int score=Math.Max(festivalIceScore,Game1.player.festivalScore);
                return score>=5
                    ?$"冰雪节冰钓比赛钓了 {score} 条鱼赢下冠军啦！"
                    :$"冰雪节冰钓比赛只钓上 {score} 条鱼没能夺冠，冰窟窿太滑手啦！";
            }
            case "festival_winter25":
                return festivalGiftDone&&festivalGiftItem is {} gift
                    ?$"冬日星盛宴把{gift.DisplayName}送给{festivalRecipient}啦！"
                    :"冬日星盛宴没带够合适的礼物，只好跟大家打招呼凑个热闹！";
            default:return null;
        }
    }

    private bool EnterFestivalInterior() {
        if(festivalEntrance==null) {
            var at=Game1.player.TilePoint;var layer=Game1.currentLocation.Map.Layers[0];
            var inside=new Point(Math.Clamp(at.X,1,layer.LayerWidth-2),Math.Clamp(at.Y,1,layer.LayerHeight-2));
            festivalEntrance=inside;
            if(at!=inside){Walk(inside);festivalEntering=true;Current!.phase="festival_entering";return true;}
        }
        if(!festivalEntering)return false;
        if(ownedController!=null&&!AtWalkTarget){MonitorWalk();return true;}
        StopWalk();festivalEntering=false;return false;
    }
    private bool TickFestivalActivityInput(Event e) {
        if(OwnsFestivalFishing&&Game1.activeClickableMenu is not DialogueBox) {
            festivalIceSeen=true;festivalMainRequested=true;TickFestivalIce(e);return true;
        }
        if(festivalIceSeen) {
            festivalIceSeen=false;StopWalk();
            Current!.completed=festivalIceScore=Math.Max(festivalIceScore,Game1.player.festivalScore);
            Current.effects.Add(new{kind="native_ice_contest_ended",score=festivalIceScore});
        }
        if(Game1.activeClickableMenu is ConfirmationDialog leave&&ReferenceEquals(leave,festivalLeaveMenu)) {
            if(DateTime.UtcNow>=nextInteraction){nextInteraction=DateTime.UtcNow.AddMilliseconds(500);NativeMenuInput.ClickMenu(leave,leave.okButton.bounds);}
            return true;
        }
        if(Game1.activeClickableMenu is StorageContainer display&&e.id=="festival_fall16"&&festivalActivity=="display"&&festivalTileOpened) {
            // Vanilla opens this menu asynchronously after acquiring grangeMutex.
            // Bind that delayed result by its native callback to the exact event.
            if(festivalActivityMenu==null) {
                var callback=typeof(StorageContainer).GetField("itemChangeBehavior",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)?.GetValue(display) as Delegate;
                if(callback?.Target!=e||callback.Method.Name!="onGrangeChange")throw new InvalidOperationException("fair_display_callback_not_owned");
                festivalActivityMenu=display;
            }
            if(!ReferenceEquals(display,festivalActivityMenu))throw new InvalidOperationException("fair_display_menu_replaced");
            TickFestivalDisplay(display);return true;
        }
        if(Game1.activeClickableMenu is ItemGrabMenu items) {
            if(items.context==e&&festivalActivity is "soup" or "gift") {TickFestivalContribution(items,e);return true;}
            if(NativeRewards.IsReward(items)||festivalActivity=="maze"&&items.context==festivalMazeChest) {
                if(DateTime.UtcNow<nextInteraction)return true;nextInteraction=DateTime.UtcNow.AddMilliseconds(180);
                // Event prize menus advance the native event in receiveKeyPress;
                // exitThisMenu alone leaves the script waiting after awarding prizes.
                if(items.context==e&&NativeRewards.IsReward(items)&&items.heldItem==null&&
                    items.ItemsToGrabMenu.actualInventory.All(i=>i==null)&&items.readyToClose()) {
                    var close=Game1.options.menuButton.FirstOrDefault(b=>b.key!=Microsoft.Xna.Framework.Input.Keys.None);
                    if(close.key==Microsoft.Xna.Framework.Input.Keys.None)throw new InvalidOperationException("festival_reward_close_key_missing");
                    items.receiveKeyPress(close.key);
                    Current!.effects.Add(new{kind="native_festival_reward_closed"});return true;
                }
                var step=NativeRewards.IsReward(items)?NativeRewards.Step(items):ReceiveFestivalChest(items);
                Current!.effects.Add(step.Evidence);
                if(step.Finished&&festivalActivity=="maze"){festivalMazeDone=true;festivalActivity="";festivalActivityTile=null;}
                return true;
            }
        }
        return false;
    }
    private bool StartFestivalActivity(Event e) {
        switch(e.id) {
            case "festival_summer11" when !festivalSoupDone:
                var soup=FestivalFood(null,true);
                if(soup==null){festivalSoupDone=true;Current!.effects.Add(new{kind="luau_no_suitable_unreserved_ingredient",contributed=false});return false;}
                festivalGiftItem=soup;BeginFestivalTile(FindFestivalAction("LuauSoup"),"soup");return true;
            case "festival_fall16":
                if(festivalActivityStage.Length==0) {
                    if(e.grangeJudged){festivalActivityStage="judging";return true;}
                    festivalActivityStage="fill";BeginFestivalTile(FindGrangeTile(),"display");
                }
                return festivalActivityStage!="judge";
            case "festival_fall27":
                if(festivalMazeDone){BeginFestivalLeave();return true;}
                var chest=Game1.currentLocation.objects.Pairs.Where(p=>p.Value is Chest c&&c.GetItemsForPlayer().Any(i=>i!=null))
                    .OrderBy(p=>Vector2.DistanceSquared(p.Key,Game1.player.Tile)).FirstOrDefault();
                if(chest.Value==null){festivalMazeDone=true;Current!.effects.Add(new{kind="maze_no_unclaimed_chest",new_reward=false});BeginFestivalLeave();return true;}
                festivalMazeChest=(Chest)chest.Value;CapacityAdapter.RequireSlots(Game1.player,1);BeginFestivalTile(chest.Key.ToPoint(),"maze");return true;
            case "festival_winter25":
                if(festivalGiftDone||e.secretSantaRecipient==null){BeginFestivalLeave();return true;}
                festivalRecipient=e.secretSantaRecipient.Name;
                var npc=e.actors.FirstOrDefault(n=>n.Name==festivalRecipient)??throw new InvalidOperationException("winter_star_recipient_missing");
                festivalGiftItem=FestivalFood(npc,false);
                if(festivalGiftItem==null) {
                    // No eligible gift: leave via the native prompt. Do not
                    // consume reserved supplies or hand off a frozen festival.
                    Current!.effects.Add(new{kind="winter_star_gift_skipped",reason="no_suitable_unreserved_gift",recipient=festivalRecipient});
                    BeginFestivalLeave();return true;
                }
                if(!TryFestivalApproach(npc,"gift"))throw new InvalidOperationException("winter_star_recipient_unreachable");
                return true;
        }
        return false;
    }
    private bool TickFestivalActivity(Event e) {
        if(festivalActivity=="leave") {TickFestivalLeave();return true;}
        if(festivalActivityTile!=null) {TickFestivalTile();return true;}
        if(e.id=="festival_fall16"&&festivalActivityStage.Length>0) {
            if(festivalActivityStage=="judge")return false;
            if(festivalActivityStage=="judging") {
                if(!festivalFairClearStarted) {
                    var entrance=festivalEntrance??throw new InvalidOperationException("festival_entrance_missing");
                    if(Game1.player.TilePoint!=entrance)Walk(entrance);
                    festivalFairClearStarted=true;return true;
                }
                if(!festivalFairCleared) {
                    if(ownedController!=null&&!AtWalkTarget){MonitorWalk();return true;}
                    StopWalk();festivalFairCleared=true;festivalJudgeProgress=activeSeconds;
                    festivalJudgeTile=e.actors.First(n=>n.Name=="Lewis").TilePoint;
                    Current!.effects.Add(new{kind="fair_judge_route_cleared",tile=new[]{Game1.player.TilePoint.X,Game1.player.TilePoint.Y}});
                }
                if(!e.grangeJudged) {
                    var now=e.actors.First(n=>n.Name=="Lewis").TilePoint;
                    if(now!=festivalJudgeTile){festivalJudgeTile=now;festivalJudgeProgress=activeSeconds;}
                    if(activeSeconds-festivalJudgeProgress>45)throw new InvalidOperationException("fair_judge_path_stalled");
                    festivalLastProgress=activeSeconds;return true;
                }
                festivalFairScore=e.grangeScore;festivalFairTokens=Game1.player.festivalScore;
                if(!TryFestivalApproach(e.actors.First(n=>n.Name=="Lewis"),"fair_claim"))throw new InvalidOperationException("festival_host_unreachable");
                festivalActivityStage="claiming";festivalMainRequested=false;return false;
            }
            if(festivalActivityStage=="claiming") {
                if(festivalFocus!=null&&!festivalInteractionPending)return false;
                festivalFocus=null;festivalInteractionPending=false;
                if(e.grangeScore!=-100)throw new InvalidOperationException("fair_prize_not_observed");
                Current!.effects.Add(new{kind="native_grange_prize",tokens_added=Game1.player.festivalScore-festivalFairTokens});
                festivalActivityStage="recover";BeginFestivalTile(FindGrangeTile(),"display");return true;
            }
            if(festivalActivityStage=="done"){BeginFestivalLeave();return true;}
        }
        if(e.id=="festival_winter25"&&festivalGiftDone) {BeginFestivalLeave();return true;}
        if(e.id=="festival_fall27"&&festivalMazeDone){BeginFestivalLeave();return true;}
        return false;
    }
    private void BeginFestivalTile(Point tile,string purpose) {
        festivalActivity=purpose;festivalActivityTile=tile;festivalTileOpened=false;festivalActivityMenu=null;
        if(purpose=="maze"&&festivalMazeChest!=null) {
            festivalMazeLoot.Clear();
            foreach(var group in festivalMazeChest.GetItemsForPlayer().Where(i=>i!=null).GroupBy(i=>(i.QualifiedItemId,i.Quality)))
                festivalMazeLoot.Add(new(group.Key.QualifiedItemId,group.Key.Quality,group.Sum(i=>i.Stack),
                    Game1.player.Items.Where(i=>i?.QualifiedItemId==group.Key.QualifiedItemId&&i.Quality==group.Key.Quality).Sum(i=>i.Stack)));
        }
        var stand=Approach(tile,true);if(stand!=Game1.player.TilePoint)Walk(stand);
        festivalLastProgress=activeSeconds;Current!.phase="festival_"+purpose;
    }
    private void TickFestivalTile() {
        if(festivalTileOpened) {
            if(festivalActivity=="maze"&&ObserveDirectMazeReward())return;
            if(activeSeconds-festivalLastProgress>5)throw new InvalidOperationException("festival_activity_menu_did_not_open:"+festivalActivity);
            return;
        }
        if(ownedController!=null&&!AtWalkTarget){MonitorWalk();return;}
        StopWalk();var tile=festivalActivityTile!.Value;Adjacent(tile);Face(tile);
        festivalTileOpened=true;festivalLastProgress=activeSeconds;
        festivalEvent!.checkAction(new xTile.Dimensions.Location(tile.X,tile.Y),Game1.viewport,Game1.player);
        festivalActivityMenu=Game1.activeClickableMenu;
    }
    private bool ObserveDirectMazeReward() {
        // Vanilla gift chests may grant directly and show a hold-up dialogue,
        // without ever opening an ItemGrabMenu. Verify source and bag together.
        if(festivalMazeChest==null||festivalMazeLoot.Count==0)return false;
        var remaining=festivalMazeChest.GetItemsForPlayer();
        foreach(var loot in festivalMazeLoot) {
            int source=remaining.Where(i=>i?.QualifiedItemId==loot.Id&&i.Quality==loot.Quality).Sum(i=>i.Stack);
            int bag=Game1.player.Items.Where(i=>i?.QualifiedItemId==loot.Id&&i.Quality==loot.Quality).Sum(i=>i.Stack);
            if(source>0||bag-loot.BagBefore<loot.SourceBefore)return false;
        }
        foreach(var loot in festivalMazeLoot)Current!.effects.Add(new{kind="native_maze_reward_received",item=loot.Id,count=loot.SourceBefore,direct=true});
        festivalMazeDone=true;festivalActivity="";festivalActivityTile=null;festivalLastProgress=activeSeconds;return true;
    }
    private static Point FindFestivalAction(string action) {
        var l=Game1.currentLocation;var layer=l.Map.Layers[0];
        for(int y=0;y<layer.LayerHeight;y++)for(int x=0;x<layer.LayerWidth;x++)
            if(l.GetTilePropertySplitBySpaces("Action","Buildings",x,y).FirstOrDefault()==action)return new(x,y);
        throw new InvalidOperationException("festival_native_action_missing:"+action);
    }
    private static Point FindGrangeTile() {
        var l=Game1.currentLocation;var layer=l.Map.Layers[0];
        for(int y=0;y<layer.LayerHeight;y++)for(int x=0;x<layer.LayerWidth;x++)
            if(l.getTileIndexAt(x,y,"Buildings","untitled tile sheet") is 349 or 350 or 351)return new(x,y);
        throw new InvalidOperationException("fair_display_tile_missing");
    }
    private Item? FestivalFood(NPC? recipient,bool soup) {
        var candidates=Game1.player.Items.OfType<StardewValley.Object>().Where(i=>!i.questItem.Value&&!i.bigCraftable.Value&&!i.IsRecipe&&
            !Event.IsItemMayorShorts(i)&&i.QualifiedItemId is not ("(O)434" or "(O)74" or "(O)279" or "(O)797")&&
            (soup?Utility.highlightLuauSoupItems(i)&&i.Edibility>=0&&FestivalRules.SoupTaste(i.Price,i.Quality,i.Edibility)>=2:
                Utility.highlightSantaObjects(i)&&i.sellToStorePrice()<=500&&recipient!.getGiftTasteForThisItem(i) is 0 or 2 or 8))
            .OrderByDescending(i=>soup?FestivalRules.SoupTaste(i.Price,i.Quality,i.Edibility):recipient!.getGiftTasteForThisItem(i) switch{0=>3,2=>2,_=>1})
            .ThenBy(i=>i.sellToStorePrice());
        foreach(var item in candidates) {
            try{ValidateConsumption?.Invoke(new Dictionary<Item,int>{{item,1}},"",soup?"festival_luau":"festival_winter_star");return item;}
            catch(InvalidOperationException){} // protected stock stays in the backpack.
        }
        return null;
    }
    private void TickFestivalContribution(ItemGrabMenu menu,Event e) {
        if(DateTime.UtcNow<nextInteraction)return;nextInteraction=DateTime.UtcNow.AddMilliseconds(250);
        var item=festivalGiftItem??throw new InvalidOperationException("festival_contribution_not_selected");
        int slot=Game1.player.Items.IndexOf(item);
        if(slot<0||slot>=menu.inventory.inventory.Count||menu.heldItem!=null)throw new InvalidOperationException("festival_contribution_inventory_changed");
        ValidateConsumption?.Invoke(new Dictionary<Item,int>{{item,1}},"",festivalActivity=="soup"?"festival_luau":"festival_winter_star");
        string id=item.QualifiedItemId;int quality=item.Quality;
        int before=Game1.player.Items.Where(i=>i?.QualifiedItemId==id&&i.Quality==quality).Sum(i=>i.Stack);
        bool soup=festivalActivity=="soup";int soupBefore=Game1.player.team.luauIngredients.Count;
        NativeMenuInput.ClickMenu(menu,menu.inventory.inventory[slot].bounds);
        int after=Game1.player.Items.Where(i=>i?.QualifiedItemId==id&&i.Quality==quality).Sum(i=>i.Stack);
        bool nativeEffect=soup?e.specialEventVariable2&&Game1.player.team.luauIngredients.Count==soupBefore+1:e.secretSantaRecipient==null;
        if(before-after!=1||!nativeEffect)throw new InvalidOperationException("festival_contribution_not_verified");
        Current!.effects.Add(new{kind=soup?"native_luau_contribution":"native_winter_star_gift",item=id,quality,consumed=before-after,recipient=soup?null:festivalRecipient});
        festivalSoupDone|=soup;festivalGiftDone|=!soup;festivalActivity="";festivalActivityTile=null;festivalFocus=null;festivalInteractionPending=false;
        if(!soup)festivalMainRequested=true;
    }
    private bool AnswerFestivalActivityQuestion(DialogueBox dialogue) {
        if(festivalPurpose!="gift")return false;
        if(festivalEvent!.id!="festival_winter25"||festivalEvent.secretSantaRecipient?.Name!=festivalRecipient||
            Game1.currentLocation.lastQuestionKey!="secretSanta"||dialogue.characterDialogue!=null)
            throw new InvalidOperationException("winter_star_unexpected_question");
        int index=Array.FindIndex(dialogue.responses,r=>r.responseKey.Equals("Yes",StringComparison.OrdinalIgnoreCase));
        if(index<0)throw new InvalidOperationException("winter_star_confirmation_missing");
        if(dialogue.responseCC==null||index>=dialogue.responseCC.Count)return true;
        festivalActivity="gift";NativeMenuInput.ClickMenu(dialogue,dialogue.responseCC[index].bounds);festivalLastProgress=activeSeconds;return true;
    }
    private void TickFestivalDisplay(StorageContainer menu) {
        if(DateTime.UtcNow<nextInteraction)return;nextInteraction=DateTime.UtcNow.AddMilliseconds(180);
        if(menu.heldItem!=null)throw new InvalidOperationException("fair_held_item_requires_player");
        var display=menu.ItemsToGrabMenu.actualInventory;
        if(festivalActivityStage=="recover") {
            int slot=Enumerable.Range(0,display.Count).FirstOrDefault(i=>display[i]!=null,-1);
            if(slot>=0) {
                var item=display[slot];if(!CapacityAdapter.CanReceive(Game1.player,item))throw new InvalidOperationException("fair_exhibits_backpack_full");
                int before=item.Stack;string id=item.QualifiedItemId;
                NativeMenuInput.ClickMenu(menu,menu.ItemsToGrabMenu.inventory[slot].bounds);ReturnFestivalHeld(menu);
                if(display[slot]!=null||menu.heldItem!=null)throw new InvalidOperationException("fair_exhibit_return_not_verified");
                Current!.effects.Add(new{kind="native_grange_item_returned",item=id,count=before});return;
            }
            CloseFestivalDisplay(menu);festivalActivityStage="done";return;
        }
        int empty=Enumerable.Range(0,display.Count).FirstOrDefault(i=>display[i]==null,-1);
        var selected=Game1.player.Items.OfType<StardewValley.Object>().Where(i=>!i.questItem.Value&&!i.bigCraftable.Value&&!i.IsRecipe&&!Event.IsItemMayorShorts(i)&&
            !festivalDisplayChosen.Contains(i.QualifiedItemId+":"+i.Quality))
            .OrderByDescending(i=>(FestivalRules.DisplayCategory(i.Category)>0&&!festivalDisplayCategories.Contains(FestivalRules.DisplayCategory(i.Category))?30:0)+i.Quality*3+
                (i.sellToStorePrice()>=400?6:i.sellToStorePrice()>=200?4:i.sellToStorePrice()>=90?3:i.sellToStorePrice()>=20?2:1)).FirstOrDefault();
        if(empty<0||selected==null){CloseFestivalDisplay(menu);festivalActivityStage="judge";return;}
        string selectedId=selected.QualifiedItemId;int selectedQuality=selected.Quality;
        int totalBefore=Game1.player.Items.Where(i=>i?.QualifiedItemId==selectedId&&i.Quality==selectedQuality).Sum(i=>i.Stack)+display.Where(i=>i?.QualifiedItemId==selectedId&&i.Quality==selectedQuality).Sum(i=>i.Stack);
        int bagSlot=Game1.player.Items.IndexOf(selected);
        NativeMenuInput.ClickMenu(menu,menu.inventory.inventory[bagSlot].bounds);
        if(menu.heldItem!=selected)throw new InvalidOperationException("fair_native_inventory_pickup_failed");
        NativeMenuInput.ClickMenu(menu,menu.ItemsToGrabMenu.inventory[empty].bounds);ReturnFestivalHeld(menu);
        var placed=display[empty];
        int totalAfter=Game1.player.Items.Where(i=>i?.QualifiedItemId==selectedId&&i.Quality==selectedQuality).Sum(i=>i.Stack)+display.Where(i=>i?.QualifiedItemId==selectedId&&i.Quality==selectedQuality).Sum(i=>i.Stack);
        if(placed?.QualifiedItemId!=selected.QualifiedItemId||placed.Quality!=selected.Quality||placed.Stack!=1||menu.heldItem!=null)
            throw new InvalidOperationException("fair_exhibit_deposit_not_verified");
        if(totalBefore!=totalAfter)throw new InvalidOperationException("fair_exhibit_stock_not_conserved");
        festivalDisplayChosen.Add(placed.QualifiedItemId+":"+placed.Quality);festivalDisplayCategories.Add(FestivalRules.DisplayCategory(placed.Category));
        Current!.effects.Add(new{kind="native_grange_item_placed",item=placed.QualifiedItemId,quality=placed.Quality,count=1});
    }
    private static void ReturnFestivalHeld(MenuWithInventory menu) {
        if(menu.heldItem==null)return;
        var held=menu.heldItem;
        int slot=Enumerable.Range(0,Math.Min(Game1.player.Items.Count,menu.inventory.inventory.Count)).FirstOrDefault(i=>
            Game1.player.Items[i]==null||Game1.player.Items[i].canStackWith(held)&&Game1.player.Items[i].Stack+held.Stack<=Game1.player.Items[i].maximumStackSize(),-1);
        if(slot<0)throw new InvalidOperationException("festival_held_item_backpack_full");
        NativeMenuInput.ClickMenu(menu,menu.inventory.inventory[slot].bounds);
        if(menu.heldItem!=null)throw new InvalidOperationException("festival_held_item_not_returned");
    }
    private void CloseFestivalDisplay(StorageContainer menu) {
        if(menu.heldItem!=null||!menu.readyToClose())throw new InvalidOperationException("fair_display_not_ready_to_close");
        NativeMenuInput.ClickMenu(menu,menu.okButton.bounds);festivalActivity="";festivalActivityTile=null;festivalLastProgress=activeSeconds;
    }
    private static (bool Finished,object Evidence) ReceiveFestivalChest(ItemGrabMenu menu) {
        // Exact maze chest menu, never a shop or arbitrary storage.
        if(menu.heldItem!=null){ReturnFestivalHeld(menu);return(false,new{kind="native_maze_held_reward_received"});}
        var list=menu.ItemsToGrabMenu.actualInventory;
        int slot=Enumerable.Range(0,Math.Min(list.Count,menu.ItemsToGrabMenu.inventory.Count)).FirstOrDefault(i=>list[i]!=null,-1);
        if(slot<0){if(!menu.readyToClose())return(false,new{kind="maze_reward_waiting"});menu.exitThisMenu();return(true,new{kind="native_maze_reward_collected"});}
        var item=list[slot];if(!CapacityAdapter.CanReceive(Game1.player,item))throw new InvalidOperationException("maze_reward_backpack_full");
        string id=item.QualifiedItemId;int before=list.Where(i=>i?.QualifiedItemId==id).Sum(i=>i.Stack);
        NativeMenuInput.ClickMenu(menu,menu.ItemsToGrabMenu.inventory[slot].bounds);if(menu.heldItem!=null)ReturnFestivalHeld(menu);
        int after=list.Where(i=>i?.QualifiedItemId==id).Sum(i=>i.Stack);
        if(before-after<=0)throw new InvalidOperationException("maze_reward_not_received");
        return(false,new{kind="native_maze_reward_received",item=id,count=before-after});
    }
    private void BeginFestivalLeave() {
        festivalActivity="leave";festivalActivityTile=null;festivalMainRequested=true;
        var entrance=festivalEntrance??throw new InvalidOperationException("festival_entrance_missing");
        if(Game1.player.TilePoint!=entrance)Walk(entrance);
        festivalLastProgress=activeSeconds;Current!.phase="festival_leaving";
    }
    private void TickFestivalLeave() {
        if(ownedController!=null&&!AtWalkTarget){MonitorWalk();return;}
        StopWalk();
        if(festivalLeaveMenu!=null)return;
        if(!festivalEvent!.TryStartEndFestivalDialogue(Game1.player))
            throw new InvalidOperationException("festival_leave_confirmation_missing");
        if(Game1.activeClickableMenu is ReadyCheckDialog)return;
        if(Game1.activeClickableMenu is not ConfirmationDialog leave)
            throw new InvalidOperationException("festival_leave_confirmation_missing");
        festivalLeaveMenu=leave;festivalLastProgress=activeSeconds;
    }
    private void TickFestivalIce(Event e) {
        Current!.phase="festival_ice_fishing";
        if(Game1.player.CurrentTool is not FishingRod rod)throw new InvalidOperationException("festival_ice_rod_missing");
        if(e.festivalTimer<=0)return;
        if(Game1.activeClickableMenu is BobberBar)return;
        if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("festival_ice_unexpected_menu");
        if(rod.fishCaught){rod.doneHoldingFish(Game1.player);return;}
        if(rod.isNibbling&&!rod.hit&&!rod.isReeling&&!rod.pullingOutOfWater&&!rod.showingTreasure){rod.DoFunction(Game1.currentLocation,(int)rod.bobber.X,(int)rod.bobber.Y,1,Game1.player);return;}
        if(rod.isFishing||rod.isTimingCast||rod.isCasting||rod.isReeling||rod.pullingOutOfWater||rod.castedButBobberStillInAir||Game1.player.UsingTool||!Game1.player.CanMove)return;
        if(Game1.player.festivalScore>festivalIceScore){festivalIceScore=Game1.player.festivalScore;Current.completed=festivalIceScore;Current.effects.Add(new{kind="native_ice_fish_caught",score=festivalIceScore});}
        if(festivalIceSite==null) {
            foreach(var site in FishingRules.Sites(Game1.currentLocation,rod,"").OrderBy(s=>Vector2.DistanceSquared(s.Stand.ToVector2(),Game1.player.Tile)).Take(100)) {
                if(site.Stand!=Game1.player.TilePoint&&PreviewPath(Game1.currentLocation,site.Stand)?.Count is not >0)continue;
                festivalIceSite=site;FishingCastPower=site.Power;
                if(site.Stand!=Game1.player.TilePoint)Walk(site.Stand);break;
            }
            if(festivalIceSite==null)throw new InvalidOperationException("festival_ice_cast_site_missing");
        }
        if(ownedController!=null&&!AtWalkTarget){MonitorWalk();return;}
        StopWalk();Game1.player.faceDirection(festivalIceSite.Direction);Game1.player.BeginUsingTool();
        if(!Game1.player.UsingTool)throw new InvalidOperationException("festival_ice_cast_not_started");
    }
}
