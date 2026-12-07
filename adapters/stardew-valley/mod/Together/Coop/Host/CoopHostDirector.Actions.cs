using System.Text.Encodings.Web;
using System.Text.Json;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.GameData.Buildings;
using StardewValley.GameData.Crops;
using StardewValley.GameData.Machines;
using StardewValley.Internal;
using StardewValley.Inventories;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject=StardewValley.Object;
using ToolKind=Together.CoopToolLoadout.ToolKind;

namespace Together;

internal sealed partial class CoopHostDirector {
    private bool HandleMenu() {
        if(DateTime.UtcNow<nextMenu)return false;
        nextMenu=DateTime.UtcNow.AddMilliseconds(250);
        switch(Game1.activeClickableMenu) {
            case ShippingMenu: NativeShippingConfirmation.Tick();return true;
            case LevelUpMenu {isProfessionChooser:true} chooser: ChooseProfession(chooser);return true;
            case LevelUpMenu {isActive:true} level when level.CanReceiveInput():level.okButtonClicked();return true;
            case ItemListMenu {okButton:{}} items:
                var at=items.okButton.bounds.Center;items.receiveLeftClick(at.X,at.Y);return true;
            case ItemGrabMenu grab when grab.readyToClose():
                if(grab.okButton is {} ok)grab.receiveLeftClick(ok.bounds.Center.X,ok.bounds.Center.Y);
                else grab.exitThisMenu();
                return true;
            case DialogueBox {isQuestion:false,transitioning:false,safetyTimer:<=0} dialogue:
                dialogue.finishTyping();dialogue.receiveLeftClick(dialogue.xPositionOnScreen+16,dialogue.yPositionOnScreen+16);return true;
            case DialogueBox {isQuestion:true,transitioning:false,safetyTimer:<=0,responses.Length:>0} question: {
                question.finishTyping();
                int pick=Array.FindIndex(question.responses,r=>r.responseKey is "Bats" or "Yes");
                if(pick>=0&&question.responseCC!=null&&pick<question.responseCC.Count)
                    NativeMenuInput.ClickMenu(question,question.responseCC[pick].bounds);
                return true;
            }
            case NamingMenu {doneNamingButton:{} done} naming:
                naming.receiveLeftClick(done.bounds.Center.X,done.bounds.Center.Y);return true;
            case JunimoNoteMenu {scrambledText:true} note when note.readyToClose():
                note.exitThisMenu();return true;
            case null when Game1.eventUp&&Game1.CurrentEvent is {isFestival:false}:
                cutsceneAdvance.Tick(DateTime.UtcNow);return true;
            default:return Game1.activeClickableMenu!=null;
        }
    }

    private bool ChooseProfession(LevelUpMenu menu) {
        if(!menu.isActive||!menu.CanReceiveInput()||!menu.readyToClose())return false;
        var (skill,level,choices)=NativeMenuInput.ProfessionState(menu);
        if(choices.Count==0)return false;
        int wanted=CoopOvernightPolicy.SelectProfession(skill,level,choices,config.CoopProfessions,true)??choices[0];
        int index=choices.IndexOf(wanted);
        NativeMenuInput.ChooseProfession(menu,(index==0?menu.leftProfession:menu.rightProfession).bounds);
        return true;
    }

    private bool Approach(Point tile,string key,string skill,int slot,bool execute=true) {
        if(Distance(tile,Player.TilePoint)<=1)
            return Start(key+":"+tile,skill,slot>=0?(object)new{x=tile.X,y=tile.Y,slot}:new{x=tile.X,y=tile.Y},execute);
        return WalkAdjacent(tile,key,execute);
    }

    private bool WalkAdjacent(Point tile,string key,bool execute=true) {
        var map=Game1.currentLocation;
        foreach(var stand in new[]{new Point(tile.X,tile.Y+1),new(tile.X-1,tile.Y),new(tile.X+1,tile.Y),new(tile.X,tile.Y-1)}.OrderBy(p=>Distance(p,Player.TilePoint)))
            if(PlayerExecutor.Passable(map,stand)&&PlayerExecutor.PreviewPath(map,stand)?.Count>0&&Start(key+"_walk:"+tile,"player.move",new{x=stand.X,y=stand.Y},execute))return true;
        return false;
    }

    private bool Work(string skill,int slot,IEnumerable<Point> candidates,int count=24,bool execute=true,Func<Tool,bool>? needed=null) {
        if(slot<0&&skill!="harvest"&&needed==null||Player.Stamina<32&&skill is "water" or "till")return false;
        var farm=Game1.getFarm();
        var tiles=candidates.OrderBy(p=>Distance(p,Player.TilePoint)).Where(p=>Ready(skill+":"+p)&&
            (PlayerExecutor.Passable(farm,new(p.X,p.Y-1))||PlayerExecutor.Passable(farm,new(p.X,p.Y+1))||
             PlayerExecutor.Passable(farm,new(p.X-1,p.Y))||PlayerExecutor.Passable(farm,new(p.X+1,p.Y)))).Take(Math.Min(24,count)).ToArray();
        if(tiles.Length==0)return false;
        if(slot<0&&needed!=null)return RetrieveFarmTools(farm,needed,execute);
        if(Map!="Farm")return Travel("Farm",execute);
        if(!execute)return true;
        workBatch=tiles.Select(p=>skill+":"+p).ToArray();
        if(Start(workBatch[0],"player.work",new{skill,slot,reserve_stamina=25,tiles=tiles.Select(p=>new{x=p.X,y=p.Y})}))return true;
        workBatch=Array.Empty<string>();return false;
    }

    private bool Procure(string location,string shop,string item,int count,int maxPrice,bool execute=true,int keepGold=0,string? key=null)=>Start(key??"buy:"+shop+":"+item,"player.procure",
        new{location,shop,item,count,max_unit_price=maxPrice,budget=(int)Math.Min(Player.Money,(long)maxPrice*count),keep_gold=keepGold},execute);
    private bool Travel(string map,bool execute=true)=>Map!=map&&Start("travel:"+map,"player.travel",new{location=map},execute);
    private bool Ready(string key)=>!retryAfter.TryGetValue(key,out var until)||DateTime.UtcNow>=until;
    private static bool IsBirthdayPreparation(string key)=>key=="birthday:buy"||key.StartsWith("birthday:cook:",StringComparison.Ordinal);
    private bool Start(string key,string skill,object args,bool execute=true) {
        if(!Ready(key))return false;
        // Tool availability uses the same candidate selection as execution, without starting native work.
        if(!execute)return true;
        actionKey=key;executor.ClearStopped();
        bool mining=key is "mine:clear" or "mine:descend" or "mine:leave";
        if(skill is "player.fish" or "player.treasure" or "player.geodes" or "player.craft" or "player.cook"||
            mining||key.StartsWith("harvest:",StringComparison.Ordinal)||IsBirthdayPreparation(key))
            priorBag=FarmhandCompanion.SnapshotBag();
        if(skill=="player.fish")priorFishCount=FarmhandCompanion.NativeFishCount();
        if(mining)priorMineLevel=MineShaft.lowestLevelReached;
        try{executor.Start(skill,JsonSerializer.SerializeToElement(args));}
        catch(InvalidOperationException e){retryAfter[key]=DateTime.UtcNow.AddSeconds(20);monitor.Log($"{key}: {e.Message}",LogLevel.Trace);return false;}
        return executor.Busy||executor.Current!.status is "succeeded" or "submitted";
    }
    private void Finished(PlayerAction action) {
        if(action.skill=="player.build"||actionKey.StartsWith("robin:",StringComparison.Ordinal)&&action.status!="succeeded")build=null;
        bool preparingBirthday=IsBirthdayPreparation(actionKey);
        if(preparingBirthday||action.status=="succeeded"&&action.skill is "player.craft" or "player.cook")
            foreach(var (item,count) in FarmhandCompanion.BagGains(priorBag)) {
                preparedChestStock[item.QualifiedItemId]=Stock(item.QualifiedItemId);
                if(preparingBirthday&&IsBirthdayDish(item))birthdayDishesPrepared+=count;
            }
        if(actionKey=="birthday:eat"&&BirthdayHonoree(Game1.getFarm()) is {} honoree)
            FinishBirthdayMeal(honoree.Name,action.status=="succeeded"?birthdayDishName:null);
        if(hostTrip is {} trip&&actionKey=="travel:"+trip.Map&&
            (trip.Kind=="fish"?!FishingRules.FishingApproachSucceeded(trip.Map,action):action.status!="succeeded")) {
            hostTrip=null;
            if(action.status=="succeeded")retryAfter[actionKey]=DateTime.UtcNow.AddSeconds(20);
        }
        if(action.status=="succeeded"&&actionKey=="mine:leave")retryAfter["mine:enter"]=DateTime.UtcNow.AddSeconds(20);
        if(action.status is "failed" or "partial") {
            var now=DateTime.UtcNow;
            if(action.skill=="player.build") {
                var until=now.AddMinutes(3);
                retryAfter[actionKey]=until;
                if(actionKey.StartsWith("build:",StringComparison.Ordinal))retryAfter["robin:"+actionKey["build:".Length..]]=until;
            } else retryAfter[actionKey]=now.AddSeconds(action.skill=="player.bundle"&&action.error is "bundle_note_not_visible_unlock_or_claim_rewards" or "bundle_note_unreachable"
                ?300:action.skill=="player.combat"&&action.error is "combat_no_damage_change_tactics" or "combat_no_reachable_target"
                ?90:action.error=="energy_reserve_reached"?30:20);
            if(action.status=="failed"&&action.error!="energy_reserve_reached") {
                var until=now.AddMinutes(5);
                foreach(string key in clearBatch)retryAfter[key]=until;
                if(action.error is "exit_unreachable" or "protected_scythe_sweep_no_safe_stand" or "work_target_not_eligible") {
                    var workUntil=action.error=="protected_scythe_sweep_no_safe_stand"?now.AddMinutes(15):until;
                    foreach(string key in workBatch)retryAfter[key]=workUntil;
                }
            }
            if(action.status=="failed"&&action.error!="energy_reserve_reached"&&dayDir is {} failDir) {
                string failLine=JsonSerializer.Serialize(new{day=Day,game_time=Time,unix_ms=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    speaker=Player.Name,target="system",kind="action_failed",skill=action.skill,key=actionKey,map=Map,
                    tile=new[]{Player.TilePoint.X,Player.TilePoint.Y},error=action.error??"",text=$"{action.skill} {actionKey} @ {Map}: {action.error}"},LogJson)+"\n";
                WriteOptional(()=>{Directory.CreateDirectory(failDir);File.AppendAllText(Path.Combine(failDir,"events.jsonl"),failLine);});
            }
            monitor.Log($"{actionKey}: {action.error}",LogLevel.Trace);
        }
        clearBatch=workBatch=Array.Empty<string>();
        if(action.status=="succeeded"&&actionKey.StartsWith("make_snack:",StringComparison.Ordinal))
            snackToShare=actionKey["make_snack:".Length..];
        RecordHighlight(action);
    }

    private static int Stock(string item)=>Player.Items.Where(i=>i?.QualifiedItemId==item).Sum(i=>i.Stack);
    private static string ClearKey(Point p)=>"clear:"+p;
}
