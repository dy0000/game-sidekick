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
    private void RecordHighlight(PlayerAction action) {
        if(action.status=="succeeded"&&action.skill is "player.build" or "player.buy_animal" or "player.acquire_animal") {
            bool built=action.skill=="player.build";
            ShareHighlight(built?"我把新的建筑安排好啦！":"农场又多了一位毛茸茸的新朋友啦！");
            if(!config.CoopUseModel)
                RecordChat(Player.Name,"all","progress",built?"我把新的建筑安排好啦！":"农场又多了一位毛茸茸的新朋友啦！");
            return;
        }
        if(!config.CoopChat)return;
        if(action.skill=="player.fish"&&(action.status=="succeeded"||action.completed>0)) {
            int caught=Math.Max(0,FarmhandCompanion.NativeFishCount()-priorFishCount);
            ShareHighlight(string.Concat(FarmhandCompanion.FishingFinds(priorBag,actionKey["fish:".Length..],caught,action,includeOrdinary:false)
                .Select(f=>f.Fact)));
        } else if(action.skill=="player.treasure"&&action.status=="succeeded"&&Game1.currentLocation is MineShaft shaft) {
            ShareHighlight(FarmhandCompanion.MineTreasureFind(shaft.mineLevel,priorBag));
        } else if(action.skill=="player.geodes"&&action.completed>0) {
            string names=string.Join("、",FarmhandCompanion.BagGains(priorBag).Select(g=>g.Item).OfType<SObject>()
                .Where(o=>o.Category==SObject.GemCategory||o.Category==-12||o.Type=="Arch").Select(o=>o.DisplayName).Distinct());
            if(names.Length>0)ShareHighlight($"去铁匠铺砸晶洞开盲盒，开出了{names}！");
        } else if(action.skill=="player.donate_museum"&&action.status=="succeeded"&&action.completed>0) {
            ShareHighlight("顺路把新发现的古物/矿物捐给博物馆啦！");
        } else if(actionKey is "mine:clear" or "mine:descend" or "mine:leave") {
            string loot=string.Join("、",FarmhandCompanion.BagGains(priorBag).Select(g=>g.Item)
                .Where(FarmhandCompanion.RareMineLoot).Select(i=>i.DisplayName).Distinct());
            int floor=FarmhandCompanion.NewMineElevator(priorMineLevel);
            bool retreat=actionKey=="mine:leave"&&action.status=="succeeded"&&Player.health<=MineHealthFloor();
            ShareHighlight((loot.Length>0?$"在矿洞挖到了{loot}！":"")+
                (floor>0?$"矿洞打到了第 {floor} 层，开了新的电梯层！":"")+
                (retreat?"矿洞里被怪物追得血量见底，先溜回地面喘口气啦！":""));
        } else if(actionKey.StartsWith("harvest:",StringComparison.Ordinal)&&action.completed>0) {
            if(FarmhandCompanion.BagGains(priorBag).Select(g=>g.Item).OfType<SObject>().Where(o=>o.Quality>=2)
                .OrderByDescending(o=>o.Quality).FirstOrDefault() is {} crop)
                ShareHighlight($"刚在农场收到了{FarmhandCompanion.QualityLabel(crop.Quality)}{crop.DisplayName}！");
        } else if(action.status=="succeeded") {
            if(action.skill=="player.festival"&&executor.LastFestivalSummary is {Length:>0} summary)ShareHighlight(summary);
            else if(action.skill=="player.bundle"&&action.completed>0&&BundleCompleted(int.Parse(actionKey["bundle:".Length..])))
                ShareHighlight("社区中心又交齐一个收集包啦！");
        }
    }

    private static bool ShopHours()=>Time is >=900 and <1630&&!GameLocation.AreStoresClosedForFestival();
    private static bool PierreOpenToday()=>Game1.shortDayNameFromDayOfSeason(Game1.dayOfMonth)!="Wed"||Player.HasTownKey||Utility.HasAnyPlayerSeenEvent("191393");
    internal static bool PierreShopOpen()=>ShopHours()&&PierreOpenToday();
    private static Point At(CoopFarmTile p)=>new(p.X,p.Y);
    private static int Distance(Point a,Point b)=>Math.Abs(a.X-b.X)+Math.Abs(a.Y-b.Y);
    private static int Slot(Func<Item,bool> match)=>Enumerable.Range(0,Player.Items.Count).FirstOrDefault(i=>Player.Items[i] is {} item&&match(item),-1);
    internal double BlueprintProgress(Farm farm) {
        var types=DataLoader.Buildings(Game1.content);
        var tilled=farm.terrainFeatures.Pairs.Where(p=>p.Value is HoeDirt).Select(p=>new CoopFarmTile((int)p.Key.X,(int)p.Key.Y)).ToHashSet();
        var buildings=ObservedBuildings(farm,types);
        var facilities=plan.Facilities.Where(p=>Placed(farm,p));
        var trees=plan.FruitTrees.Where(p=>farm.terrainFeatures.GetValueOrDefault(new Vector2(p.X,p.Y)) is FruitTree tree&&
            ItemRegistry.QualifyItemId(tree.treeId.Value)==p.Item);
        var animals=farm.getAllFarmAnimals().GroupBy(a=>a.type.Value).ToDictionary(g=>g.Key,g=>g.Count());
        var cleared=plan.ClearZones.SelectMany(z=>z.Tiles()).Where(p=>Open(farm,At(p))).ToHashSet();
        bool chest=plan.SharedChest is {} tile&&farm.objects.GetValueOrDefault(At(tile).ToVector2()) is Chest c&&c.modData.GetValueOrDefault(FarmhandHost.SharedChestKey)=="output";
        return plan.ComputeProgress(chest,tilled,buildings,facilities.Concat(trees).Select(p=>p with{Recipe=""}).ToHashSet(),animals,cleared);
    }

    internal static (int Bundles,int Rooms) CommunityCenterProgress()=>Game1.getLocationFromName("CommunityCenter") is CommunityCenter cc
        ?(cc.bundles.Keys.Count(id=>cc.isBundleComplete(id)),cc.areasComplete.Count(done=>done)):(0,0);
    internal static bool BundleCompleted(int bundle)=>Game1.getLocationFromName("CommunityCenter") is CommunityCenter cc&&cc.isBundleComplete(bundle);

    private void ObserveMilestones(Farm farm) {
        if(journal==null)return;
        int cabin=0;
        foreach(var b in farm.buildings.Where(b=>!b.isUnderConstruction(ignoreUpgrades:false))) {
            string type=b.buildingType.Value;
            if(type=="Cabin") {
                cabin++;
                if(b.GetIndoors() is Cabin {owner:{isUnclaimedFarmhand:false} resident})
                    Milestone($"move-in:{b.id.Value}",$"{resident.Name}搬进了{cabin}号小屋。",share:Day!=1||cabin!=1);
            } else if(type is not ("Farmhouse" or "Greenhouse" or "Shipping Bin" or "Pet Bowl"))
                Milestone($"building:{b.id.Value}:{type}",$"农场的{BuildingLabel(type)}竣工了。");
        }
        if(farm.greenhouseUnlocked.Value)Milestone("greenhouse","温室修好了，可以全年种植啦。");
        if(Player.HouseUpgradeLevel>=1)Milestone("kitchen",$"{Player.Name}的农舍升级完成，厨房可以开火做饭了。");
        if(Game1.getLocationFromName("CommunityCenter") is CommunityCenter cc) {
            string[] rooms={"茶水间","鱼缸","工艺室","锅炉房","金库","布告栏"};
            for(int i=0;i<rooms.Length;i++)
                if(cc.areasComplete[i])Milestone($"room:{i}",$"社区中心的{rooms[i]}收集包全部完成了。");
        }
    }

    private static string BuildingLabel(string type)=>type switch {
        "Coop"=>"鸡舍","Big Coop"=>"大鸡舍","Deluxe Coop"=>"豪华鸡舍","Barn"=>"畜棚","Big Barn"=>"大畜棚",
        "Deluxe Barn"=>"豪华畜棚","Well"=>"水井","Silo"=>"筒仓","Shed"=>"棚屋","Big Shed"=>"大棚屋",_=>"建筑 "+type
    };

    private void Milestone(string key,string line,bool share=true) {
        if(journal!=null&&seenMilestones.Add(key)&&journal.Note(Day,"milestone",line,FarmhandPrompt.Short(key,48))) {
            RecordChat(Player.Name,"all","milestone",line);
            if(share)ShareHighlight(line);
        }
    }

    private void CaptureMap(string folder)=>WriteOptional(()=>{
        Directory.CreateDirectory(folder);
        foreach(string file in new[]{"chat.jsonl","events.jsonl"})File.AppendAllText(Path.Combine(folder,file),"");
        string target=Path.Combine(folder,"farm-map");
        if(File.Exists(target+".png"))return;
        string appData=Environment.GetEnvironmentVariable("APPDATA")??Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Directory.CreateDirectory(Path.Combine(appData,"StardewValley","Screenshots"));
        // Native screenshot drawing uses this field. Swap only for the synchronous draw, without firing a warp.
        var game=Game1.game1;var location=game.instanceGameLocation;
        try {
            game.instanceGameLocation=Game1.getFarm();
            if(game.takeMapScreenshot(0.5f,target,null)==null)monitor.Log($"Stardew could not capture the day {day} farm map.",LogLevel.Warn);
        }finally{game.instanceGameLocation=location;}
    });

    private void SaveSummary() {
        if(!FarmhandHost.IsHost()||day==savedDay||dayDir==null&&journal==null)return;
        var farm=Game1.getFarm();var (bundles,rooms)=CommunityCenterProgress();
        double blueprint=BlueprintProgress(farm);
        ObserveMilestones(farm);
        journal?.Note(day,"work_summary",$"昨天收工时蓝图完成了{blueprint:0.##}%，手头有{Player.Money}金；社区中心共完成{bundles}个收集包、{rooms}个房间。");
        savedDay=day;
        if(dayDir==null||root==null)return;
        var summary=new{day,game_time=Time,unix_ms=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),gold=Player.Money,Player.totalMoneyEarned,
            bundles_completed=bundles,rooms_completed=rooms,blueprint_pct=blueprint,
            buildings=farm.buildings.Select(b=>new{id=b.buildingType.Value,x=b.tileX.Value,y=b.tileY.Value,construction_days=b.daysOfConstructionLeft.Value,upgrade_days=b.daysUntilUpgrade.Value}),
            peers=host.Peers.Values.Select(p=>new{p.PlayerId,p.Name,p.Running,p.Phase,p.Map,p.Stamina,p.Health,p.FreeSlots,p.CurrentJob,p.CallsUsed,p.Money,p.BlockedReason})};
        WriteOptional(()=>{
            Directory.CreateDirectory(dayDir);
            string line=JsonSerializer.Serialize(summary,LogJson);
            File.WriteAllText(Path.Combine(dayDir,"summary.json"),line);
            File.AppendAllText(Path.Combine(root,"index-ledger.jsonl"),line+"\n");
        });
    }

    private void RecordHostDecision(FarmhandPlanner.ToolCall call,bool started,DateTime startedAt) {
        string text=call.Name switch {
            "host.fish"=>$"{call.Name} {AgentToolRegistry.Text(call.Args,"location")} ({AgentToolRegistry.Number(call.Args,"casts",4)}) {AgentToolRegistry.Text(call.Args,"target_fish")}".TrimEnd(),
            "host.clear_farm"=>call.Name+" "+AgentToolRegistry.Text(call.Args,"scope"),
            "host.buy_seeds"=>$"{call.Name} {AgentToolRegistry.Text(call.Args,"item")} x {call.Args.GetProperty("count").GetInt32()}",
            "host.build"=>call.Name+" "+AgentToolRegistry.Text(call.Args,"building_id"),
            _=>call.Name
        };
        monitor.Log($"{Player.Name}模型决策：{text} ({(started?"已启动":"启动失败")})",LogLevel.Info);
        if(dayDir is not {} folder)return;
        string line=JsonSerializer.Serialize(new{day=Day,game_time=Time,unix_ms=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            speaker=Player.Name,target="system",kind="decision",text,started,latency_ms=(int)(DateTime.UtcNow-startedAt).TotalMilliseconds},LogJson)+"\n";
        WriteOptional(()=>{Directory.CreateDirectory(folder);File.AppendAllText(Path.Combine(folder,"events.jsonl"),line);});
    }
    private void WriteOptional(Action write) {
        try{write();}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){monitor.Log($"Co-op challenge recording: {e.Message}",LogLevel.Warn);}
    }
}
