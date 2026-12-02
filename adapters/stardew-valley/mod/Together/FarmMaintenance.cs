namespace Together;

public sealed class FarmZone {
    public string Id {get;set;}="";
    public string Kind {get;set;}="reserve";
    public int X {get;set;}
    public int Y {get;set;}
    public int Width {get;set;}
    public int Height {get;set;}
    public bool AllowTrees {get;set;}
    public bool Contains(FarmCell p)=>p.X>=X&&p.Y>=Y&&p.X<X+Width&&p.Y<Y+Height;
}

// Equipment rows share a single workshop, with two walking rows between
// equipment rows, a centre aisle, and access around the perimeter.
public static class FarmIndustrialLayout {
    public static int Cost(FarmZone zone,FarmCell home,FarmCell tile,bool storage) {
        int x=tile.X-zone.X,y=tile.Y-zone.Y,split=zone.Width/2;
        if(x<1||x>=zone.Width-1||y<1||y>=zone.Height-1||y%3!=1||x==split||(storage?x<split:x>split))return 100000;
        return Math.Abs(tile.Y-home.Y)*16+Math.Abs(tile.X-home.X);
    }
}
public sealed class FarmCleanupOrder {
    public string Id {get;set;}="";
    public List<string> Scopes {get;set;}=new(){"roads","courtyard","fields","general"};
    public bool RemoveTrees {get;set;}
    public bool Recurring {get;set;}
    public string Status {get;set;}="active";
    public string Reason {get;set;}="";
    public int ReserveStamina {get;set;}=0;
    public int Until {get;set;}=1800;
    public int DailyLimit {get;set;}=0;
    public int Day {get;set;}=-1;
    public int CompletedToday {get;set;}
    public int Completed {get;set;}
    public int RetryAt {get;set;}
    public string TaskId {get;set;}="";
    public FarmCell? Patch {get;set;}
    public FarmCleanupBounds? Bounds {get;set;}
    public List<FarmCell> PendingPickup {get;set;}=new();
    public Dictionary<string,string> ProtectedTargets {get;set;}=new();
}
public sealed record FarmCleanupBounds(int X,int Y,int Width,int Height) {
    public bool Contains(FarmCell tile)=>tile.X>=X&&tile.Y>=Y&&tile.X-X<Width&&tile.Y-Y<Height;
}
public sealed class FarmMaintenance {
    public int DevelopmentVersion {get;set;}
    public bool StagedDevelopment {get;set;}
    public int BudgetDay {get;set;}=-1;
    public int EnergyCommitted {get;set;}
    public int MinutesUsed {get;set;}
    public int LastMinute {get;set;}=-1;
    public bool WasWorking {get;set;}
    public bool Enabled {get;set;}=true;
    public List<FarmZone> Zones {get;set;}=new();
    public List<FarmCleanupOrder> Orders {get;set;}=new();
}
public static class FarmCleanupRules {
    public static bool ZoneKind(string kind)=>kind is "crop" or "production" or "woodland" or "pasture" or "reserve";
    public static bool Overlap(FarmZone a,FarmZone b)=>a.X<b.X+b.Width&&b.X<a.X+a.Width&&a.Y<b.Y+b.Height&&b.Y<a.Y+a.Height;
    public static bool Allowed(string kind,string zone,bool removeTrees,bool zoneAllowsTrees)=>kind=="grass"?zone is "crop" or "production" or "roads" or "courtyard":kind is "weed" or "twig" or "stone" or "large_wood" or "large_stone"
        ?zone is not ("woodland" or "pasture" or "reserve")
        :kind is "tree" or "seedling"&&removeTrees&&(zone is "courtyard" or "roads"||zoneAllowsTrees&&zone is "crop" or "production");
    public static int Priority(string scope)=>scope switch{"roads"=>0,"courtyard"=>1,"fields"=>2,_=>3};
    public static void NewDay(FarmCleanupOrder order,int day) {
        if(order.Day==day)return;
        if(order.Day>=0&&order.Status=="active"&&!order.Recurring){order.Status="paused";order.Reason="new_day_replan_remaining_cleanup";}
        order.Day=day;order.CompletedToday=0;order.RetryAt=0;order.Patch=null;
        if(order.Recurring&&order.Status=="complete")order.Status="active";
    }
    public static int RemainingBudget(FarmCleanupOrder order)=>order.DailyLimit<=0?999:Math.Max(0,order.DailyLimit-order.CompletedToday);
}

// Only committed care and a return reserve reduce optional cleanup. Historical
// spend is telemetry, not a second artificial stamina bar.
public sealed record CleanupAllowance(int FarmEnergy,int ProductionReserve,int Reserve,int Available,string Reason);
public static class CleanupBudget {
    public static CleanupAllowance Calculate(int stamina,int maximum,int safety,int dry,int newPlots,int committed,int minutes) {
        int farm=Math.Max(0,dry)*2+Math.Max(0,newPlots)*4;
        int reserve=Math.Max(0,safety);
        int available=Math.Max(0,stamina-reserve);
        return new(farm,0,reserve,available,available==0?"cleanup_committed_care_or_return_reserve":"available");
    }
}
