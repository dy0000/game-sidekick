using System.Text.Json;

namespace Together;

// The planning contract is independent of the game runtime.
internal sealed partial class CoopHostDirector {
    private static readonly string[] HostWaterMaps={"ForestRiver","ForestLake","Mountain","Beach","Town"};

    internal static string? NormalizeHostFishLocation(string? location)=>location!=null&&HostWaterMaps.Contains(location)?location:null;
    internal static (string Map,string Area)? ResolveHostFishSpot(string? location)=>
        NormalizeHostFishLocation(location) is {} spot?CoopToolCatalog.FishingSpot(spot):null;

    internal static (string Map,string Area,string Item,int Casts)? ResolveHostFishCall(JsonElement args,
        CoopLegendaryFish[] eligible,string[]? locations=null)=>CoopToolCatalog.ResolveFishingCall(args,locations??HostWaterMaps,eligible,2,6);

    private static object HostTool(string name,string description,object? properties=null,params string[] required)=>
        new{type="function",function=new{name,description,parameters=new{type="object",properties=properties??new{},required}}};

    private static readonly object[] HostTools={
        HostTool("host.crops","给旱地浇水、收获成熟作物、清理枯死作物或播种背包里已有种子。"),
        HostTool("host.buy_seeds","从 seed_shop 选择当季种子和购买数量（按空地 open_tiles、预算与 max_affordable 自由决定，换季初期可一次买齐）。",new{
            item=new{type="string"},count=new{type="integer",minimum=1}
        },"item","count"),
        HostTool("host.fish","自己挑合适的水域去钓鱼。",
            CoopToolCatalog.FishingProperties(2,6),"location"),
        HostTool("host.mine","进矿洞采矿、打怪、下楼。"),
        HostTool("host.clear_farm","清理作物区或庄园蓝图区的树木、碎石和杂草。",new{
            scope=new{type="string",@enum=new[]{"crops","blueprint"}}
        },"scope"),
        HostTool("host.forage","去附近地图采集野生物品，不消耗体力。"),
        HostTool("host.build","选择蓝图建筑，清理地块、准备材料或请罗宾建造。",new{
            building_id=new{type="string"}
        },"building_id"),
        HostTool("host.ship_surplus","把背包和箱子里可出货的余鱼、农产品或垃圾放进出货箱换钱（是否卖鱼及何时出货由你自行结合现金、背包、节日与箱内库存判断）。"),
        HostTool("host.ship_and_donate","熔炼矿锭、交社区中心收集包、砸晶洞、捐博物馆或加工农副产品；花费见 ship_and_donate_gold_cost。"),
        HostTool("host.shop_upgrades","看旅行商车、买背包或工具升级、食谱、住房升级或牲畜，摆放庄园设施。"),
        HostTool("host.eat","吃一份不影响收集包或种植计划的食物来恢复体力。"),
        HostTool("host.ask_help","喊在线伙伴回农场一起浇水或收获。",new{task=new{type="string",@enum=new[]{"water","harvest"}}},"task")
    };
    internal static object[] StableHostTools()=>HostTools;

    internal static string[] AvailableHostTools(bool crops=false,bool buySeeds=false,bool fish=false,bool mine=false,
        bool clearFarm=false,bool forage=false,bool build=false,bool shipSurplus=false,bool shipAndDonate=false,
        bool shopUpgrades=false,bool eat=false,bool askHelp=false) {
        var tools=new List<string>();
        if(crops)tools.Add("host.crops");
        if(buySeeds)tools.Add("host.buy_seeds");
        if(fish)tools.Add("host.fish");
        if(mine)tools.Add("host.mine");
        if(clearFarm)tools.Add("host.clear_farm");
        if(forage)tools.Add("host.forage");
        if(build)tools.Add("host.build");
        if(shipSurplus)tools.Add("host.ship_surplus");
        if(shipAndDonate)tools.Add("host.ship_and_donate");
        if(shopUpgrades)tools.Add("host.shop_upgrades");
        if(eat)tools.Add("host.eat");
        if(askHelp)tools.Add("host.ask_help");
        return tools.ToArray();
    }

    internal static string? LocalHostTool(string[] availableTools,string[] clearFarmScopes)=>
        availableTools.Length==1&&(availableTools[0] is "host.crops" or "host.mine" or "host.forage" or "host.eat"||
            availableTools[0]=="host.clear_farm"&&clearFarmScopes.Length==1)?availableTools[0]:null;

    internal static bool ValidHostCall(FarmhandPlanner.ToolCall call,string[] availableTools,string[] clearFarmScopes,
        string[] askHelpTasks,string[] seedItems,string[] buildableIds) {
        var args=call.Args;
        if(!availableTools.Contains(call.Name)||args.ValueKind!=JsonValueKind.Object)return false;
        string Text(string key)=>args.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString()??"":"";
        return call.Name switch {
            "host.clear_farm"=>clearFarmScopes.Contains(Text("scope")),
            "host.ask_help"=>askHelpTasks.Contains(Text("task")),
            "host.buy_seeds"=>seedItems.Contains(Text("item"))&&args.TryGetProperty("count",out var count)&&
                count.ValueKind==JsonValueKind.Number&&count.TryGetInt32(out int quantity)&&quantity>0,
            "host.build"=>buildableIds.Contains(Text("building_id")),
            _=>true
        };
    }
}
