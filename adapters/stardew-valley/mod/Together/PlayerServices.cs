using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Menus;

namespace Together;
public sealed partial class PlayerExecutor {
    public Action? ShopOpened {get;set;}
    private string service="",serviceShop="",serviceAction="";
    private Point? serviceTile;
    private bool serviceSelected;
    private int servicePages;
    private static string? ShopFromAction(GameLocation location,string[] action)=>action.FirstOrDefault() switch {
        "OpenShop"=>action.Length>1?action[1]:null,
        "Buy"=>action.Length>1&&action[1]=="Fish"?"FishShop":location.Name=="SeedShop"?"SeedShop":location.Name=="SandyHouse"?"Sandy":null,
        "Carpenter"=>"Carpenter","Blacksmith"=>"Blacksmith","AnimalShop"=>"AnimalShop","Saloon"=>"Saloon",
        "JojaShop"=>"Joja","HospitalShop"=>"Hospital","AdventureShop"=>"AdventureShop","ClubShop"=>"Casino","QiGemShop"=>"QiGemShop",_=>null
    };
    private void StartService(JsonElement args) {
        service=AgentToolRegistry.Text(args,"service","shop");serviceShop=AgentToolRegistry.Text(args,"shop","");destination=AgentToolRegistry.Text(args,"location",origin);
        if(Game1.getLocationFromName(destination)==null)throw new InvalidOperationException("unknown_service_location");
        if(service is not ("shop" or "tailor" or "dye" or "build" or "upgrade_house" or "upgrade_tools" or "animals" or "geodes" or "claim_tool" or "museum_donate" or "museum_reward" or "daily_quests" or "special_orders" or "qi_orders"))throw new InvalidOperationException("unknown_native_service");
        if(service=="shop"&&serviceShop.Length==0)throw new InvalidOperationException("observed_shop_id_required");
        if(service=="build")CheckConstructionVisit(args);
        serviceTile=null;serviceSelected=false;servicePages=0;Current!.phase="service_travel";
    }
    private void TickService() {
        if(Current!.phase=="service_menu") {
            var menu=Game1.activeClickableMenu;
            bool ready=service switch {
                "shop"=>menu is ShopMenu shop&&shop.ShopId==serviceShop,
                "daily_quests"=>menu is Billboard,"special_orders"=>menu is SpecialOrdersBoard {boardType:""},"qi_orders"=>menu is SpecialOrdersBoard {boardType:"Qi"},
                "museum_donate"=>menu is MuseumMenu,"museum_reward"=>menu is ItemGrabMenu,
                "tailor"=>menu is TailoringMenu,"dye"=>menu is DyeMenu,
                "build"=>menu is CarpenterMenu,"upgrade_tools"=>menu is ShopMenu toolShop&&toolShop.ShopId=="ClintUpgrade",
                "animals"=>menu is PurchaseAnimalsMenu,"geodes"=>menu is GeodeMenu,
                "upgrade_house"=>serviceSelected&&menu is DialogueBox {isQuestion:true},
                "claim_tool"=>Game1.player.toolBeingUpgraded.Value==null&&Game1.player.Items.OfType<Tool>().Any(t=>t.QualifiedItemId==serviceAction),_=>false
            };
            if(ready&&menu is ShopMenu)ShopOpened?.Invoke();
            if(ready&&Current.skill=="player.upgrade_house"){Current.phase="house_confirm";return;}
            if(ready&&Current.skill=="player.acquire_animal"){StartLivestockPurchase(procurementArgs);return;}
            if(ready&&Current.skill=="player.procure"){StartPurchase(procurementArgs);return;}
            if(ready){Current.effects.Add(new{kind="native_service_opened",service,shop=(menu as ShopMenu)?.ShopId,menu=menu?.GetType().Name,note="服务已打开；购买/建造/升级决策仍需执行并核验"});Finish("succeeded");return;}
            if(DateTime.UtcNow<nextInteraction)return;nextInteraction=DateTime.UtcNow.AddMilliseconds(400);
            if(menu is DialogueBox dialogue) {
                dialogue.finishTyping();
                if(dialogue.transitioning||dialogue.safetyTimer>0)return;
                if(!dialogue.isQuestion){if(++servicePages>20)throw new InvalidOperationException("service_dialogue_limit");dialogue.receiveLeftClick(dialogue.xPositionOnScreen+16,dialogue.yPositionOnScreen+16);return;}
                if(service=="build"&&Game1.currentLocation.lastQuestionKey=="pagedResponse") {
                    int farm=Array.FindIndex(dialogue.responses,r=>r.responseKey=="Farm");
                    if(farm<0)farm=Array.FindIndex(dialogue.responses,r=>r.responseKey=="nextPage");
                    if(farm<0)throw new InvalidOperationException("farm_build_location_choice_missing");
                    if(dialogue.responseCC==null||farm>=dialogue.responseCC.Count)return;
                    NativeMenuInput.ChooseResponse(dialogue,farm);return;
                }
                string key=service switch{"shop"=>serviceShop=="AnimalShop"?"Supplies":"Shop","museum_donate"=>"Donate","museum_reward"=>"Collect","build"=>"Construct","upgrade_house" or "upgrade_tools"=>"Upgrade","animals"=>"Purchase","geodes"=>"Process",_=>""};
                int index=Array.FindIndex(dialogue.responses,r=>r.responseKey==key);
                if(serviceSelected||index<0)throw new InvalidOperationException("service_branch_unavailable_read_menu");
                if(dialogue.responseCC==null||dialogue.responseCC.Count<=index)return;
                NativeMenuInput.ChooseResponse(dialogue,index);serviceSelected=true;return;
            }
            if(!Game1.player.CanMove)return;
            Current.effects.Add(new{kind="service_open_failed",service,expected_shop=serviceShop,actual_menu=menu?.GetType().Name,actual_shop=(menu as ShopMenu)?.ShopId,time=Game1.timeOfDay,characters=Game1.currentLocation.characters.Select(n=>new{n.Name,tile=new[]{n.TilePoint.X,n.TilePoint.Y}})});
            throw new InvalidOperationException("native_service_did_not_open_or_wrong_shop");
        }
        if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("service_route_menu_requires_review");
        if(Game1.locationRequest!=null||Game1.fadeToBlack||!Game1.player.CanMove)return;
        if(Game1.currentLocation.NameOrUniqueName!=destination){Travel();return;}
        var l=Game1.currentLocation;
        if(serviceTile==null) {
            var candidates=service=="shop"&&serviceShop=="Traveler"&&l is StardewValley.Locations.Forest {travelingMerchantDay:true} forest
                ?new List<Point>{forest.GetTravelingMerchantCartTile()+new Point(4,1)}:ServiceCounters(l,service,serviceShop);
            Current.effects.Add(new{kind="service_counter_candidates",location=l.NameOrUniqueName,service,shop=serviceShop,counters=candidates.Select(p=>new{x=p.X,y=p.Y,action=l.GetTilePropertySplitBySpaces("Action","Buildings",p.X,p.Y)})});
            foreach(var at in candidates.OrderBy(p=>Vector2.DistanceSquared(p.ToVector2(),Game1.player.Tile))) {
                // Legacy counters require approaching from below. Explicit OpenShop
                // direction is left to the native action's own condition validation.
                foreach(var stand in new[]{new Point(at.X,at.Y+1),new Point(at.X-1,at.Y),new Point(at.X+1,at.Y),new Point(at.X,at.Y-1)}) {
                    if(!Passable(l,stand))continue;
                    try{Walk(stand);serviceTile=at;Current.effects.Add(new{kind="service_counter_stand",counter=new{x=at.X,y=at.Y},stand=new{x=stand.X,y=stand.Y},location=l.NameOrUniqueName});Current.phase="service_walk";break;}catch(InvalidOperationException){ }
                }
                if(serviceTile.HasValue)break;
            }
            if(!serviceTile.HasValue){Current.effects.Add(new{kind="service_counter_failure",category=candidates.Count==0?"parameter_or_map_changed":"physical_stand_unreachable",location=l.NameOrUniqueName,service,shop=serviceShop,counters=candidates.Select(p=>new{x=p.X,y=p.Y,action=l.GetTilePropertySplitBySpaces("Action","Buildings",p.X,p.Y)}),player=new[]{Game1.player.TilePoint.X,Game1.player.TilePoint.Y}});throw new InvalidOperationException("no_reachable_native_service_counter");}
        }
        if(!AtWalkTarget){MonitorWalk();return;}StopWalk();var counter=serviceTile.Value;Adjacent(counter);Face(counter);
        if(service=="claim_tool") {
            var tool=Game1.player.toolBeingUpgraded.Value;if(tool==null||Game1.player.daysLeftForToolUpgrade.Value>0)throw new InvalidOperationException("no_finished_tool_upgrade");
            serviceAction=tool.QualifiedItemId;
        }
        var nativeAction=l.GetTilePropertySplitBySpaces("Action","Buildings",counter.X,counter.Y);
        bool traveler=service=="shop"&&serviceShop=="Traveler"&&l is StardewValley.Locations.Forest;
        if(!traveler&&nativeAction.Length==0)throw new InvalidOperationException("native_service_counter_changed");
        if(!(traveler?Game1.tryToCheckAt(counter.ToVector2(),Game1.player):l.performAction(nativeAction,Game1.player,new xTile.Dimensions.Location(counter.X,counter.Y)))) {
            // tryToCheckAt 只说"不行"，不说是为什么。关门后反复试柜台会白耗整个下午，
            // 所以这里按原生门禁营业窗口判定原因，再回落到原来的通用码。
            var hours=NativeServiceHours(l.NameOrUniqueName);
            string reason=hours.ClosedToday?"service_closed_today:"+hours.Reason
                :hours.Open>0&&Game1.timeOfDay<hours.Open?"service_opens_later:"+hours.Open
                :hours.Close>0&&Game1.timeOfDay>=hours.Close?"service_closed_for_today:"+hours.Close
                :"native_service_unavailable_check_hours_and_owner";
            Current.effects.Add(new{kind="service_counter_unavailable",location=l.NameOrUniqueName,service,shop=serviceShop,counter=new{x=counter.X,y=counter.Y},hours,time=Game1.timeOfDay,reason});
            throw new InvalidOperationException(reason);
        }
        Current.phase="service_menu";nextInteraction=DateTime.UtcNow.AddMilliseconds(400);
    }

    // 与 ModEntry.ServiceWindow 同源：读地图 LockedDoorWarp 的开门/关门时间。
    // 这里只需要"现在是否已关门"，不复制节日/周休等业务判定。
    private static (int Open,int Close,bool ClosedToday,string Reason) NativeServiceHours(string subject) {
        int open=600,close=2600;bool closedToday=false;string reason="available";
        var door=Game1.locations.SelectMany(x=>x.doors.Pairs.Select(p=>(Location:x,Action:x.GetTilePropertySplitBySpaces("Action","Buildings",p.Key.X,p.Key.Y))))
            .FirstOrDefault(d=>d.Action.Length>=6&&d.Action[0]=="LockedDoorWarp"&&d.Action[3]==subject);
        if(door.Action!=null) {
            int.TryParse(door.Action[4],out open);int.TryParse(door.Action[5],out close);
            if(Game1.player.HasTownKey&&door.Location.InValleyContext()){open=600;close=2600;}
            if(GameLocation.AreStoresClosedForFestival()&&door.Location.InValleyContext()){closedToday=true;reason="festival_closed";}
        }
        return (open,close,closedToday,reason);
    }
}
