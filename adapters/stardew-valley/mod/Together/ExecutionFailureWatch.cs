namespace Together;
// Mirrors the audit counter at the point of execution, before another invocation.
public sealed class ExecutionFailureWatch {
    private static string RootCause(string reason) {
        const string prefix="known_failure_conditions_unchanged:";
        if(reason.StartsWith(prefix)){reason=reason[prefix.Length..];int end=reason.IndexOf(":evidence=",StringComparison.Ordinal);if(end>=0)reason=reason[..end];}
        return reason;
    }
    public static bool PurchaseInput(string reason)=>CorrectableInput(reason)&&RootCause(reason).StartsWith("seed_");
    public static bool CorrectableInput(string cause){string reason=RootCause(cause);return reason.StartsWith("seed_selection_")||reason.StartsWith("seed_reselection_")||reason.StartsWith("seed_quote_")||reason.StartsWith("seed_purchase_")||reason.StartsWith("material_quantity_conflict_")||reason.StartsWith("farm_plan_")||reason.StartsWith("decision_review:")||reason.StartsWith("parameter_")||reason.StartsWith("invalid_")||reason.StartsWith("plan_query_")||reason.StartsWith("active_plan_requires_")||reason is "recipe_not_known" or "chest_recipe_not_known" or "placed_goal_requires_supported_facility" or "crafted_goal_requires_native_crafting_recipe" or "explicit_trade_budget_or_stock_missing" or "explicit_purchase_limits_required" or "explicit_matching_purchase_currency_required" or "purchase_budget_or_price_changed" or "shop_changed_read_again" or "shop_menu_changed" or "shop_item_unavailable" or "shop_stock_or_condition_changed" or "shop_purchase_condition_changed" or "open_native_shop_first" or "unlock_or_upgrade_requires_single_purchase" or "another_tool_upgrade_active" or "recipe_already_known" or "combined_currency_and_trade_budget_insufficient";}
    public static string Repair(string cause){string reason=RootCause(cause);return reason is "shop_item_unavailable" or "shop_stock_or_condition_changed" or "shop_purchase_condition_changed"?"按当前 shop.read 的 stock 核对真实商品；player.buy.item 必须逐字复制报价的 item（升级目标），不能改成背包中旧工具的ID或猜另一档。条件或库存未变化时不重试相同购买；报价已失效才重新读取，没有合适商品就改做其他工作。":reason is "shop_changed_read_again" or "shop_menu_changed" or "open_native_shop_first"?"购买必须绑定当前原生商店；菜单改变或关闭时先用 player.service 打开目标服务，再读取实际报价，不重放旧购买。":reason=="explicit_trade_budget_or_stock_missing"?"兑换或工具升级按 shop.read 的实际报价准备随身材料，并在 player.buy 显式传入报价 trade_item 与不少于本次所需 trade_count 的 trade_budget；item 仍用报价中的升级目标ID，不能改成旧工具ID。缺料时先整备或改做其他事，条件未变不重试；不得省略材料或猜材料编号。":reason is "recipe_not_known" or "chest_recipe_not_known"?"配方名无效或尚未解锁：先用 knowledge.get / craftingRecipes 核对精确英文配方名与已解锁列表，不要传中文译名或未解锁配方。":reason is "placed_goal_requires_supported_facility" or "crafted_goal_requires_native_crafting_recipe"?"goal.create 仅支持受支持的设施/已知配方；请核对配方解锁与工具能力后再提交。":reason.StartsWith("farm_plan_requires_owned")?"farm.plan只处理已持有未种种子；未购买时根据已有quote_token调用farm.select_seeds，采购与播种由同一流程执行。":reason.StartsWith("building_site_no_clear_candidate")?"农场没有可建地块（why= 里是占位物统计）。正确顺序：① 调 farm.cleanup 下达整理目标（scopes 用 general 或 fields，remove_trees 视需要），它会持续派发清理批次；② 等清理任务跑完、占位物下降；③ 重新 construction.read 确认 sites 有坐标，再 player.build。只提交 player.build 或只把计划说成\"回去清地\"都不会真的清地，会变成农场↔山上反复往返。":reason.StartsWith("decision_review:")?"当前动作参数未通过检查；仅修正此动作。收工使用reason和defer候选ID数组；不需重复证明时间和体力。":reason.StartsWith("seed_selection_unaffordable")?"当前现金买不起所选种子；items=[]明确不买，随后处理现有种子或其他工作，不再为相同报价往返。":reason.StartsWith("seed_quote_")?"报价过期或已使用：从当前商店重新shop.read取得quote_token，再选种；不猜token。":reason.StartsWith("seed_selection_not_pending")?"原采购/播种链仍在执行，等待原任务结果；不要重复选种。":reason.StartsWith("seed_selection_not_feasible")?"items中的商品ID、数量和生长窗口不符合当前报价；按shop.read中的候选修改，或items=[]明确不买。":reason.StartsWith("seed_purchase_")?"核对purchase_status剩余量；确需追加可重新选种并在reason说明用途，直接buy/procure超额须additional_reason。":reason.StartsWith("material_quantity_conflict_")?"数量二选一：count表示新增份数；stock_target表示最终库存总数。删除另一个参数后提交。":reason.StartsWith("invalid_plan_task")?PlanTaskRepair(reason):"选种仅填quote_token、items、reason；不采购用items=[]，追加数量和用途统一写reason，不需第二个理由字段。";}
    // plan.submit 的结构错误按字段给具体修法，避免模型拿选种提示去改建造计划。
    private static string PlanTaskRepair(string reason) {
        string field=reason.StartsWith("invalid_plan_task:")?reason["invalid_plan_task:".Length..].Split(':')[0]:"";
        return field switch {
            "id" or "duplicate_id"=>"任务id只能含字母数字和 _ - : .，且不能与未结束任务重复；换个新id重提交。",
            "actor"=>"actor必须是已观察到的角色；单人存档只填 player。",
            "tool_not_queueable"=>"该工具是查询类，不能进计划队列；先直接调用它读取结果，再用执行类工具提交。",
            "args"=>"args必须是JSON对象；没有参数就填 {}。",
            "after" or "sequence_after"=>"依赖数组最多16个，且每项必须是合法任务id；真实前置用after，仅排序用sequence_after。",
            "location"=>"location留空或填当前/目标地点名，最长120字符。",
            "purpose"=>"purpose最多200字符；写清这一步要做什么。",
            "not_before" or "deadline"=>"时间必须是600到2600之间、分钟小于60的游戏时间，如 900、1330。",
            "not_before_after_deadline"=>"not_before 不能晚于 deadline。",
            "day" or "day_in_past"=>"day只能是今天、-1（表示今天）或未来7天内。",
            "intent_id" or "source" or "goal_id" or "priority"=>"intent_id/source/goal_id 是可选元数据，留空即可；priority 取 0 到 100。",
            _=>"计划结构不合法：逐项核对 id、actor、tool、args、after、day、not_before、deadline。",
        };
    }
    private string run="";
    private readonly HashSet<string> seen=new();
    private readonly Dictionary<(string Actor,string Root,long Version),int> counts=new();
    public int Observe(string runId,string attempt,string actor,string root,long version) {
        if(run!=runId){run=runId;seen.Clear();counts.Clear();}
        if(string.IsNullOrEmpty(root)||string.IsNullOrEmpty(attempt)||!seen.Add(attempt))return 0;
        root=RootCause(root);
        if(root.StartsWith("capacity:")||root.StartsWith("capacity_relief:"))root="capacity_all_candidates_infeasible";
        var key=(actor,root,version);return counts[key]=counts.GetValueOrDefault(key)+1;
    }
}
