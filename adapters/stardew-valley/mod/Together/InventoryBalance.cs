namespace Together;

// Extra stock is an observation, never a reason to stop. Missing expected stock
// still indicates a possible irreversible loss and must not be replayed.
public static class InventoryBalance {
    public static bool NoLoss(IReadOnlyDictionary<string,int> expected,IReadOnlyDictionary<string,int> actual)=>expected.All(p=>actual.GetValueOrDefault(p.Key)>=p.Value);
    public static Dictionary<string,int> Gains(IReadOnlyDictionary<string,int> expected,IReadOnlyDictionary<string,int> actual)=>actual.Where(p=>p.Value>expected.GetValueOrDefault(p.Key)).ToDictionary(p=>p.Key,p=>p.Value-expected.GetValueOrDefault(p.Key));
    public static bool TransferNoLoss(int expected,int removed,int received)=>expected>=0&&removed<=expected&&received>=expected;
}
