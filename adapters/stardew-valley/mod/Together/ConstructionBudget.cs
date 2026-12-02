namespace Together;

// Counts describe carried stock. Storage or promised withdrawals are not payment.
public static class ConstructionBudget {
    public static Dictionary<string,int> Materials(IEnumerable<(string Item,int Count)> materials)=>materials
        .Where(m=>m.Count>0).GroupBy(m=>m.Item,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>checked(g.Sum(m=>m.Count)),StringComparer.Ordinal);
    public static string? Funds(int cost,int budget,int reserve,int money)=>cost<0||budget<0||reserve<0?"invalid_build_budget":
        cost>budget?"construction_budget_exceeded":money<cost||(long)money-cost<reserve?"construction_money_missing":null;
    public static Dictionary<string,int> Missing(IReadOnlyDictionary<string,int> materials,IReadOnlyDictionary<string,int> carried)=>materials
        .Where(m=>m.Value>carried.GetValueOrDefault(m.Key)).ToDictionary(m=>m.Key,m=>m.Value-Math.Max(0,carried.GetValueOrDefault(m.Key)),StringComparer.Ordinal);
    public static string? Refusal(int cost,int budget,int reserve,int money,IReadOnlyDictionary<string,int> materials,IReadOnlyDictionary<string,int> carried)=>
        Funds(cost,budget,reserve,money)??(Missing(materials,carried).Count>0?"construction_material_missing":null);
}
