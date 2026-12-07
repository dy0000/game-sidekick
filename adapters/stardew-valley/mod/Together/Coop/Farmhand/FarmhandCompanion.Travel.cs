using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Enchantments;
using StardewValley.GameData.Crops;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.SpecialOrders;
using StardewValley.SpecialOrders.Objectives;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using ToolKind=Together.CoopToolLoadout.ToolKind;

namespace Together;

internal sealed partial class FarmhandCompanion {
    private static bool IsDesertMap(string? map)=>map is "Desert" or "DesertFestival";
    private static bool IsIslandMap(string? map)=>map is "IslandSouth" or "IslandWest" or "IslandNorth" or "IslandEast" or "IslandSouthEast";
    private static bool IsVolcanoMap(string? map)=>!string.IsNullOrEmpty(map)&&(VolcanoDungeon.IsGeneratedLevel(map)||map=="Caldera");
    private static string MineLeaveTarget()=>Game1.currentLocation is MineShaft {mineLevel:>120}?"SkullCave":"Mine";
    private static int MineEvacuateHp()=>Game1.currentLocation is MineShaft {mineLevel:>120} or VolcanoDungeon
        ?Math.Max(45,Game1.player.maxHealth*50/100):Math.Max(30,Game1.player.maxHealth*40/100);
    private static string DesertTargetMap()=>Utility.IsPassiveFestivalOpen("DesertFestival")?"DesertFestival":"Desert";

    private bool CheckDesertBus(out int fare,out string code,out string message) {
        if(!Game1.MasterPlayer.mailReceived.Contains("ccVault")) {
            fare=0;code="desert_locked";message="通往沙漠的巴士还没修好呢，等金库修好巴士就能一起去沙漠啦。";return false;
        }
        fare=(Game1.getLocationFromName("BusStop") as BusStop)?.TicketPrice??500;
        var eval=CoopSpendPolicy.Evaluate(perms,dayGoldSpent,fare,Game1.player.Money,Game1.player.useSeparateWallets);
        if(!eval.Ok) {
            code="desert_spend_blocked";
            message=eval.Reason switch {
                "permission_denied:spending"=>"坐巴士去沙漠需要 500 金，目前 F8 里的“预算采购”权限还没开哦。",
                "daily_gold_limit_zero" or "daily_gold_limit_exceeded"=>$"去沙漠的车票要 {fare} 金，今天剩下的采购预算不太够啦。",
                _=>$"去沙漠的车票要 {fare} 金，现在钱包余额还不够呢。"
            };
            return false;
        }
        if(Game1.timeOfDay>=Math.Min(config.CoopCurfewTime-100,1930)) {
            code="desert_too_late";message="今天时间有点晚了，明天早点再坐巴士去沙漠吧。";return false;
        }
        if(!Game1.netWorldState.Value.canDriveYourselfToday.Value) {
            // Remote farmhands do not receive BusStop NPC sync while unoccupied;
            // gate by Pam's native 10:10-17:00 shift remotely and verify her tile once at BusStop.
            bool driver=Map()=="BusStop"
                ?Game1.currentLocation.characters.Any(n=>n.Name=="Pam"&&n.TilePoint==new Point(21,10))
                :Game1.timeOfDay is >=1010 and <1700;
            if(!driver) {
                code="desert_driver_away";message="潘姆现在还没在巴士站值班（一般是 10:10 到 17:00），等她到了就能坐车去沙漠啦。";return false;
            }
        }
        code="";message="";return true;
    }

    private bool CheckIslandBoat(out int fare,out string code,out string message) {
        if(!Game1.MasterPlayer.mailReceived.Contains("willyBoatFixed")) {
            fare=0;code="island_locked";message="威利的船还没修好呢，等船修好就能一起坐船去姜岛啦。";return false;
        }
        if(!Game1.player.mailReceived.Contains("willyBackRoomInvitation")) {
            fare=0;code="island_invite_needed";message="我还没拆威利的后屋邀请信，鱼店后门现在锁着呢，帮我收下小屋信箱就能坐船去姜岛啦。";return false;
        }
        fare=(Game1.getLocationFromName("BoatTunnel") as BoatTunnel)?.TicketPrice??1000;
        var eval=CoopSpendPolicy.Evaluate(perms,dayGoldSpent,fare,Game1.player.Money,Game1.player.useSeparateWallets);
        if(!eval.Ok) {
            code="island_spend_blocked";
            message=eval.Reason switch {
                "permission_denied:spending"=>$"坐船去姜岛需要 {fare} 金，目前 F8 里的“预算采购”权限还没开哦。",
                "daily_gold_limit_zero" or "daily_gold_limit_exceeded"=>$"去姜岛的船票要 {fare} 金，今天剩下的采购预算不太够啦。",
                _=>$"去姜岛的船票要 {fare} 金，现在钱包余额还不够呢。"
            };
            return false;
        }
        if(Game1.timeOfDay>=Math.Min(config.CoopCurfewTime-100,1930)) {
            code="island_too_late";message="今天时间有点晚了，明天早点再坐船去姜岛吧。";return false;
        }
        if(Map() is not ("FishShop" or "BoatTunnel")&&Game1.timeOfDay is <800 or >=1700) {
            code="island_boat_closed";message="威利的鱼店目前没开门（08:00 到 17:00 可以买船票去姜岛），营业时间再一起出海吧。";return false;
        }
        code="";message="";return true;
    }

    private bool LocationAllowed(string name) {
        if(string.IsNullOrEmpty(name))return false;
        if(name=="FarmHouse")return BirthdayActive||Map()=="FarmHouse";
        if(name==Home()||BaseOutdoorMaps.Contains(name)||name=="FarmCave"&&perms.AllowForage)return true;
        if(name=="Sewer"&&(Map()=="Sewer"||perms.AllowFishing&&FishingRules.SewerUnlocked()))return true;
        if(name=="Desert"&&Game1.MasterPlayer.mailReceived.Contains("ccVault"))return true;
        if(name=="DesertFestival"&&perms.AllowFestival&&Utility.IsPassiveFestivalOpen("DesertFestival"))return true;
        if(name=="SkullCave"&&(perms.AllowMining&&(Game1.MasterPlayer.mailReceived.Contains("ccVault")||Game1.currentLocation is MineShaft {mineLevel:>120})||Map()=="SkullCave"))return true;
        if((IsIslandMap(name)||name is "FishShop" or "BoatTunnel")&&Game1.MasterPlayer.mailReceived.Contains("willyBoatFixed"))return true;
        if(name=="Greenhouse"&&perms.AllowGreenhouse)return true;
        if(name=="Mine"&&(perms.AllowMining||Map()=="Mine"))return true;
        if(MineShaft.IsGeneratedLevel(name)&&perms.AllowMining)return true;
        if(perms.AllowFestival&&(name is "BeachNightMarket" or "MermaidHouse"||name==TodayFestivalLocation()))return true;
        if(perms.AllowSpending&&CoopSpendPolicy.AllowedShops.Contains(name))return true;
        if(perms.AllowAnimalCare&&IsFarmAnimalBuilding(name))return true;
        if(perms.AllowStorage&&(name=="CommunityCenter"&&!Game1.MasterPlayer.mailReceived.Contains("JojaMember")&&Game1.MasterPlayer.mailReceived.Contains("ccDoorUnlock")&&Game1.MasterPlayer.mailReceived.Contains("canReadJunimoText")
            ||ActiveOrderDropboxMap(name)||IsHostSharedChestIndoor(name)))return true;
        // A completed donation or a permission change can close access while we're inside.
        if(name==Map()&&(name=="CommunityCenter"||ActiveOrderDropboxMap(name,leaving:true)))return true;
        if(IsVolcanoMap(name)&&(perms.AllowMining&&Game1.MasterPlayer.mailReceived.Contains("willyBoatFixed")||IsVolcanoMap(Map())))return true;
        return false;
    }

    private static string? TodayFestivalLocation()=>OpenFestivalLocation(CoopHostDirector.TodaySupportedFestival());
    private static string? OpenFestivalLocation((string Id,string Name,string Location,int Opens,int Closes)? festival)=>festival is {} fest&&
        Game1.timeOfDay>=fest.Opens&&Game1.timeOfDay<fest.Closes?fest.Location:null;

    private static bool IsFarmAnimalBuilding(string name)=>Game1.getFarm().buildings.Any(b=>b.GetIndoors()?.NameOrUniqueName==name&&(b.buildingType.Value.Contains("Coop",StringComparison.OrdinalIgnoreCase)||b.buildingType.Value.Contains("Barn",StringComparison.OrdinalIgnoreCase)));
    private bool IsHostSharedChestIndoor(string name)=>hostSharedChests.Any(c=>c.Location==name)||Game1.getFarm().buildings.Any(b=>b.GetIndoors() is {} inside&&inside.NameOrUniqueName==name&&inside.objects.Values.OfType<Chest>().Any(IsSharedChest));

    private static bool TownVenue(string? map)=>map is "Saloon" or "ArchaeologyHouse";
    private bool VisitingWithHost(string? map)=>TownVenue(map)&&WantsCompany&&!companyFishFrom.HasValue&&Host()?.currentLocation?.NameOrUniqueName==map;
    private (string Map,int Day,int Time)? closedVenue;
    private bool WaitForVenueDoor(string map) {
        // These two buildings have one public entrance from Town. With it closed the
        // general route search otherwise exhausts its budget trying other approaches.
        var now=(map,day,Game1.timeOfDay);
        if(closedVenue==now&&waitingOutside==map)return true;
        var town=Game1.getLocationFromName("Town");
        var door=PlayerExecutor.Exits(town).FirstOrDefault(e=>e.TargetName==map);
        var reason=door==null?null:PlayerExecutor.DoorAccess?.Invoke(town,door);
        if(reason==null){closedVenue=null;return false;}
        closedVenue=now;
        if(waitingOutside!=map) {
            string opening=reason.StartsWith("door_closed:")&&int.TryParse(reason[12..].Split('-')[0],out int opens)&&Game1.timeOfDay<opens
                ?$"门要到 {opens/100}:{opens%100:00} 才开。":"这会儿进不去。";
            RespondToHost($"我还没进{LocationLabel(map)}，{opening}你先逛，能进了我再来。");waitingOutside=map;
        }
        return true;
    }
    private bool TravelAllowed(GameLocation from,Warp edge,string destination)=>
        (LocationAllowed(from.NameOrUniqueName)||TownVenue(from.NameOrUniqueName)&&edge.TargetName=="Town")
        &&(LocationAllowed(edge.TargetName)||from.NameOrUniqueName=="Town"&&edge.TargetName==destination&&VisitingWithHost(destination));

    private void WalkWithHost(Farmer host,string map,bool silentOutside=false) {
        string? destination=host.currentLocation?.NameOrUniqueName;
        executor.AllowRouteClearance=false;
        bool visit=VisitingWithHost(destination);
        if(destination==null||!((BaseOutdoorMaps.Contains(destination)||IsDesertMap(destination)||IsIslandMap(destination))&&LocationAllowed(destination)||visit)) {
            if(!silentOutside&&waitingOutside!=destination){RespondToHost("那里我暂时进不去，你出来以后我再去找你呀。");waitingOutside=destination;announcedArrival=false;}
            return;
        }
        if(waitingOutside!=destination||map==destination)waitingOutside=null;
        blockedReason="";
        if(map!=destination) {
            announcedArrival=false;
            if(!IsDesertMap(map)&&IsDesertMap(destination)&&map!="SkullCave") {
                if(CheckDesertBus(out int fare,out string code,out string msg)) {
                    Dispatch(new("transport",map,Destination:destination,Mode:"desert",Param:fare));return;
                }
                if(!silentOutside&&waitingOutside!=destination)SendAlert(code,msg);
                waitingOutside=destination;
                return;
            }
            if(!IsIslandMap(map)&&IsIslandMap(destination)) {
                if(CheckIslandBoat(out int fare,out string code,out string msg)) {
                    Dispatch(new("transport",map,Destination:"IslandSouth",Mode:"island",Param:fare));return;
                }
                if(!silentOutside&&waitingOutside!=destination)SendAlert(code,msg);
                waitingOutside=destination;announcedArrival=false;
                return;
            }
            if(visit&&WaitForVenueDoor(destination))return;
            Dispatch(new("travel",map,Destination:destination,Mode:"company"));return;
        }
        float dist=Vector2.DistanceSquared(Game1.player.Tile,host.Tile);
        bool byDoor(Point p)=>visit&&Game1.currentLocation.warps.Any(w=>Math.Abs(w.X-p.X)+Math.Abs(w.Y-p.Y)<=1);
        if(dist is >=4 and <=36&&!byDoor(Game1.player.TilePoint)) {
            if(EveningFishActive) {
                if(CompanyFishingBlock() is {} reason){companyFishFrom=null;walkingTogether=false;RespondToHost(reason);return;}
                Dispatch(new("fish",map,host.TilePoint,Destination:map,Mode:"company",Count:1));return;
            }
            if(!announcedArrival){announcedArrival=true;if(!silentOutside)RespondToHost(visit?$"我也到{LocationLabel(map)}啦，你慢慢逛，我就在旁边。":"我到啦，就在你旁边。");journal?.Note(day,"find",$"我们在{LocationLabel(map)}碰了面，我就在你旁边。","同行会合");}
            return;
        }
        var center=host.TilePoint;
        var spots=from x in Enumerable.Range(-4,9) from y in Enumerable.Range(-4,9)
                  where x*x+y*y>=(visit?5:10)&&x*x+y*y<=16
                  let p=new Point(center.X+x,center.Y+y)
                  where Game1.currentLocation.isTileOnMap(p.ToVector2())&&PlayerExecutor.Passable(Game1.currentLocation,p)
                      &&!TileClaimedOrCrowded(map,p)&&!byDoor(p)&&!Game1.currentLocation.warps.Any(w=>w.X==p.X&&w.Y==p.Y)
                  let candidate=new Job("company_walk",map,p,Mode:"company")
                  where Available(candidate) orderby Distance(p) select candidate;
        if(spots.FirstOrDefault() is {} next)Dispatch(next);
    }

    private bool TickOvernightMenus() {
        var menu=Game1.activeClickableMenu;
        if(menu==null)return false;
        if(menu is ShippingMenu) {
            if(NativeShippingConfirmation.Tick())return true;
            return false;
        }
        if(menu is LevelUpMenu level) {
            if(!level.isActive||!level.CanReceiveInput())return true;
            if(!level.isProfessionChooser) {
                level.okButtonClicked();dayLevels++;
                journal?.Note(day,"find","今天有一项技能升级啦！","升级");
                monitor.Log("联机帮手已原生确认无分支技能升级。",LogLevel.Info);
                return true;
            }
            if(!level.readyToClose())return true;
            var state=NativeMenuInput.ProfessionState(level);
            int? wanted=CoopOvernightPolicy.SelectProfession(state.Skill,state.Level,state.Choices,config.CoopProfessions,perms.AllowAutoProfession)
                ??(perms.AllowAutoProfession&&state.Choices.Count>0?state.Choices[0]:(int?)null);
            if(wanted is int profId) {
                int idx=state.Choices.IndexOf(profId);
                if(idx is 0 or 1) {
                    NativeMenuInput.ChooseProfession(level,(idx==0?level.leftProfession:level.rightProfession).bounds);
                    dayLevels++;professionAlerted=false;
                    monitor.Log($"联机帮手已按预设选择职业 {profId}。",LogLevel.Info);
                    return true;
                }
            }
            if(!professionAlerted) {
                professionAlerted=true;
                SendAlert("profession_choice",$"我升级到了 {state.Level} 级需要选职业（技能 {state.Skill}），麻烦切到我这边选一下，或在配置里预设职业。");
            }
            return true;
        }
        if(menu is ItemListMenu itemList) {
            if(itemList.okButton!=null&&DateTime.UtcNow>=nextOvernightClick) {
                nextOvernightClick=DateTime.UtcNow.AddMilliseconds(400);
                itemList.receiveLeftClick(itemList.okButton.bounds.Center.X,itemList.okButton.bounds.Center.Y);
            }
            return true;
        }
        if(!executor.Busy&&!Game1.eventUp&&menu is ItemGrabMenu grab) {
            if(DateTime.UtcNow>=nextOvernightClick&&grab.readyToClose()) {
                nextOvernightClick=DateTime.UtcNow.AddMilliseconds(400);
                if(grab.okButton!=null)grab.receiveLeftClick(grab.okButton.bounds.Center.X,grab.okButton.bounds.Center.Y);
                else grab.exitThisMenu();
            }
            return true;
        }
        if((Game1.player.isInBed.Value||sleepSubmitted||(!Game1.eventUp&&!executor.Busy))&&menu is DialogueBox {isQuestion:false} notice&&DateTime.UtcNow>=nextOvernightClick) {
            nextOvernightClick=DateTime.UtcNow.AddMilliseconds(400);
            notice.finishTyping();
            notice.receiveLeftClick(notice.xPositionOnScreen+16,notice.yPositionOnScreen+16);
            return true;
        }
        return false;
    }
}
