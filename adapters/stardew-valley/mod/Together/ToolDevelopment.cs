using System.Text.Json;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Tools;

namespace Together;
public sealed partial class ModEntry {
    private IEnumerable<(string Tool,int Level,string Output)> FarmToolRequirements()=>Game1.getFarm().resourceClumps
        .Where(c=>!Enumerable.Range(0,c.width.Value).Any(x=>Enumerable.Range(0,c.height.Value).Any(y=>MaintenanceProtects(Game1.getFarm(),new((int)c.Tile.X+x,(int)c.Tile.Y+y)))))
        .Select(c=>ResourceRules.Clump(c.parentSheetIndex.Value)).Where(r=>r.HasValue).Select(r=>r!.Value);
    private int RequiredFarmToolLevel(string kind)=>FarmToolRequirements().Where(r=>r.Tool==kind).Select(r=>r.Level).DefaultIfEmpty(0).Max();
    internal object ReadToolDevelopment()=>new {
        tools=AvailableTools<Tool>().Where(t=>t is Axe or Pickaxe or WateringCan or Hoe).Select(t=>new{item=t.QualifiedItemId,name=t.DisplayName,level=t.UpgradeLevel,carried=Game1.player.Items.Contains(t),
            required_farm_level=t is Axe?RequiredFarmToolLevel("axe"):t is Pickaxe?RequiredFarmToolLevel("pickaxe"):0}),
        blockers=FarmToolRequirements().GroupBy(r=>new{r.Tool,r.Level}).Select(g=>new{tool=g.Key.Tool,required_level=g.Key.Level,count=g.Count()}),
        upgrading=Game1.player.toolBeingUpgraded.Value is {} tool?new{item=tool.QualifiedItemId,name=tool.DisplayName,level=tool.UpgradeLevel,days_remaining=Game1.player.daysLeftForToolUpgrade.Value,ready=Game1.player.daysLeftForToolUpgrade.Value<=0}:null,
        next="先核对升级报价。若材料不在身上，关菜单后用player.procure(location=Blacksmith,shop=ClintUpgrade,item=stock.item,trade_item=stock.trade_item,trade_budget=stock.trade_count,count=1,max_unit_price=报价,budget=报价,keep_gold=现金底线)，同一任务自动取料→到店→交工具；材料已齐且商店仍开则player.buy。item是报价升级目标而非旧工具ID；缺料不重复尝试，排队不算交付。工期完成后player.service(service=claim_tool)，期间做不依赖该工具的事。",
        note="普通杂草/树枝/小石头不需要升级；大树桩需铜斧、大倒木需钢斧、大石块需钢镐。工具等级不能解除保护区或修复寻路。水壶升级必须安排作物照料。"
    };
    private int toolQuoteCheckedDay=-1;
    private string toolQuoteCheckedKey="";
    private void AddToolAndEquipmentOpportunities(List<OperatingOpportunity> rows) {
        var p=Game1.player;
        var wearable=p.Items.Select((item,slot)=>(item,slot)).Where(v=>v.item!=null&&PlayerExecutor.WearTargets(v.item).Length>0).ToArray();
        foreach(var candidate in wearable) {
            string? target=PlayerExecutor.WearTargets(candidate.item).FirstOrDefault(t=>PlayerExecutor.Equipped(t)==null&&(t!="trinket"||p.stats.Get("trinketSlots")>0));
            if(target!=null) {rows.Add(new("equipment:wear","穿上已有装备，空装备栏无需继续空着","player.equip",new{target,slot=candidate.slot},"native_empty_slot;item="+candidate.item.QualifiedItemId+";description="+candidate.item.getDescription(),0,1));break;}
        }
        if(wearable.Length>0)rows.Add(new("equipment:review","比较背包装备和已穿装备的原生属性；穿合适的，多余装备存共享箱，不卖不丢","equipment.read",new{},"carried_wearables="+wearable.Length,0,1));
        if(p.toolBeingUpgraded.Value is {} upgrading) {
            if(p.daysLeftForToolUpgrade.Value<=0)rows.Add(new("tools:claim","已升级工具应先到Clint领取，再继续相应清理","player.service",new{location="Blacksmith",service="claim_tool"},"native_tool_ready="+upgrading.QualifiedItemId,0,30));
            return;
        }
        var needs=new[]{("axe",AvailableTools<Axe>().OrderByDescending(t=>t.UpgradeLevel).FirstOrDefault() as Tool),("pickaxe",AvailableTools<Pickaxe>().OrderByDescending(t=>t.UpgradeLevel).FirstOrDefault() as Tool)}
            .Where(t=>t.Item2!=null&&t.Item2.UpgradeLevel<RequiredFarmToolLevel(t.Item1)).ToArray();
        if(needs.Length>0)rows.Add(new("tools:requirements","农场大障碍受工具等级限制，读取升级需求、当前等级和在建状态","farm.tools",new{},"required="+string.Join(",",needs.Select(t=>t.Item1+":"+t.Item2!.UpgradeLevel+"→"+RequiredFarmToolLevel(t.Item1))),0,1));
        var needsKey=string.Join(",",needs.Select(t=>t.Item1+":"+t.Item2!.UpgradeLevel+"->"+RequiredFarmToolLevel(t.Item1)));
        if(Game1.activeClickableMenu is ShopMenu {ShopId:"ClintUpgrade"}){toolQuoteCheckedDay=Game1.Date.TotalDays;toolQuoteCheckedKey=needsKey;}
        if(needs.Length>0&&Game1.activeClickableMenu==null&&(toolQuoteCheckedDay!=Game1.Date.TotalDays||toolQuoteCheckedKey!=needsKey))rows.Add(new("tools:quote","到铁匠核对下一档工具升级的实际价格与金属锭需求，读报价后再决定预算","player.service",new{location="Blacksmith",service="upgrade_tools"},"native_farm_clumps_require_upgrade;quote_only;no_purchase_authorized",0,40));
        if(Game1.activeClickableMenu is ShopMenu {ShopId:"ClintUpgrade"})rows.Add(new("tools:shop","工具升级报价已打开；按真实报价准备材料并选择一档升级","shop.read",new{},"native_ClintUpgrade",0,1));
    }
}
