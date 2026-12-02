using System.Text.Json;

namespace Together;

public sealed partial class Config {
    public bool CoopHostAutoplay {get;set;}=false;
    public string CoopChallengeDir {get;set;}="";
}

public sealed record CoopFarmTile(int X,int Y);
public sealed record CoopCropZone(int X,int Y,int Width,int Height) {
    public IEnumerable<CoopFarmTile> Tiles() =>
        from y in Enumerable.Range(Y,Height) from x in Enumerable.Range(X,Width) select new CoopFarmTile(x,y);
}
public sealed record CoopBuildingPlan(string Id,int X,int Y,int EarliestDay=1);
public sealed record CoopPlacementPlan(string Item,int X,int Y,string Recipe="");
public sealed record CoopAnimalPlan(string Type,int Count=1);
public sealed record CoopSeedPlan(string Item,int Price,int DaysToHarvest);

public sealed class CoopFarmBlueprint {
    public CoopFarmTile? SharedChest {get;init;}
    public CoopCropZone[] CropZones {get;init;}=Array.Empty<CoopCropZone>();
    public CoopBuildingPlan[] Buildings {get;init;}=Array.Empty<CoopBuildingPlan>();
    public CoopPlacementPlan[] Facilities {get;init;}=Array.Empty<CoopPlacementPlan>();
    public CoopPlacementPlan[] FruitTrees {get;init;}=Array.Empty<CoopPlacementPlan>();
    public CoopAnimalPlan[] Animals {get;init;}=Array.Empty<CoopAnimalPlan>();
    public CoopCropZone[] ClearZones {get;init;}=Array.Empty<CoopCropZone>();

    private static readonly JsonSerializerOptions JsonOptions=new() {
        PropertyNameCaseInsensitive=true,ReadCommentHandling=JsonCommentHandling.Skip,AllowTrailingCommas=true
    };

    public static CoopFarmBlueprint Load(string challengeDir) {
        using var stream=File.OpenRead(Path.Combine(challengeDir,"farm_blueprint_y1.json"));
        var plan=JsonSerializer.Deserialize<CoopFarmBlueprint>(stream,JsonOptions)??throw new JsonException("Blueprint must be an object.");
        static bool OnMap(int x,int y)=>x is >=0 and <512&&y is >=0 and <512;
        if(plan.CropZones==null||plan.ClearZones==null||plan.Buildings==null||plan.Facilities==null||plan.FruitTrees==null||plan.Animals==null||
            plan.SharedChest is {} chest&&!OnMap(chest.X,chest.Y)||
            plan.CropZones.Concat(plan.ClearZones).Any(z=>z==null||!OnMap(z.X,z.Y)||z.Width<=0||z.Height<=0||z.Width>512-z.X||z.Height>512-z.Y)||
            plan.Buildings.Any(b=>b==null||string.IsNullOrWhiteSpace(b.Id)||!OnMap(b.X,b.Y)||b.EarliestDay<1)||
            plan.Facilities.Concat(plan.FruitTrees).Any(p=>p==null||string.IsNullOrWhiteSpace(p.Item)||!OnMap(p.X,p.Y))||
                plan.Animals.Any(a=>a==null||string.IsNullOrWhiteSpace(a.Type)||a.Count is <1 or >100))
            throw new JsonException("Blueprint contains an invalid tile, zone, building, placement or animal count.");
        return plan;
    }

    // Assign exact sites first so one finished cabin cannot satisfy two nearby goals.
    public List<CoopBuildingPlan> PendingBuildings(IEnumerable<CoopBuildingPlan> buildings) {
        var observed=buildings.ToList();
        var shifted=new List<CoopBuildingPlan>();
        foreach(var target in Buildings) {
            int i=observed.FindIndex(b=>b.Id==target.Id&&b.X==target.X&&b.Y==target.Y);
            if(i>=0)observed.RemoveAt(i);
            else shifted.Add(target);
        }
        return shifted.Where(target=>{
            int i=observed.FindIndex(b=>b.Id==target.Id&&Math.Abs(b.X-target.X)+Math.Abs(b.Y-target.Y)<=2);
            if(i<0)return true;
            observed.RemoveAt(i);return false;
        }).ToList();
    }

    public double ComputeProgress(bool sharedChest,IReadOnlySet<CoopFarmTile> tilled,
        IEnumerable<CoopBuildingPlan> buildings,IReadOnlySet<CoopPlacementPlan> placements,
        IReadOnlyDictionary<string,int> animals,IReadOnlySet<CoopFarmTile> cleared) {
        var crops=CropZones.SelectMany(z=>z.Tiles()).ToHashSet();
        var clear=ClearZones.SelectMany(z=>z.Tiles()).ToHashSet();
        var goals=Facilities.Concat(FruitTrees).DistinctBy(p=>(p.Item,p.X,p.Y)).ToArray();
        var livestock=Animals.GroupBy(a=>a.Type).ToDictionary(g=>g.Key,g=>g.Sum(a=>a.Count));
        long total=(SharedChest!=null?1:0)+crops.Count+clear.Count+Buildings.Length+goals.Length+livestock.Values.Sum(v=>(long)v);
        long done=(SharedChest!=null&&sharedChest?1:0)+crops.Count(tilled.Contains)+clear.Count(cleared.Contains)+Buildings.Length-PendingBuildings(buildings).Count+
            goals.Count(p=>placements.Contains(p with{Recipe=""}))+livestock.Sum(a=>(long)Math.Min(a.Value,animals.GetValueOrDefault(a.Key)));
        return total==0?0:Math.Round(100d*done/total,2);
    }

    public static IReadOnlyList<CoopSeedPlan> SeasonSeedPlan(string season,int dayOfMonth)=>
        IsStrawberrySavingsWindow(season.ToLowerInvariant(),dayOfMonth)?Array.Empty<CoopSeedPlan>():PlantableSeasonSeeds(season,dayOfMonth);

    internal static IReadOnlyList<CoopSeedPlan> PlantableSeasonSeeds(string season,int dayOfMonth) {
        CoopSeedPlan[] choices=season.ToLowerInvariant() switch {
            "spring"=>new CoopSeedPlan[]{new("(O)472",20,4),new("(O)475",50,6),new("(O)474",80,12),new("(O)473",60,10)},
            "summer"=>new CoopSeedPlan[]{new("(O)481",80,13),new("(O)479",80,12),new("(O)302",60,11),new("(O)482",40,5),
                new("(O)480",50,11),new("(O)484",40,6),new("(O)483",10,4)},
            "fall"=>new CoopSeedPlan[]{new("(O)493",240,7),new("(O)490",100,13),new("(O)491",50,4),new("(O)492",60,10),new("(O)488",20,5)},
            _=>Array.Empty<CoopSeedPlan>()
        };
        return choices.Where(s=>s.DaysToHarvest<=28-dayOfMonth).ToArray();
    }

    public static bool IsStrawberrySavingsWindow(string season,int dayOfMonth)=>season=="spring"&&dayOfMonth is >=10 and <=12;

    internal static bool IsAiChatEcho(long sourceFarmer,string message)=>sourceFarmer==0&&
        (message.Contains("· AI]",StringComparison.Ordinal)||message.StartsWith('[')&&message.IndexOf("] ",StringComparison.Ordinal)>1);

    private static string? CoreBuilding(string id)=>id switch {
        "Silo"=>"Silo", "Coop" or "Big Coop" or "Deluxe Coop"=>"Coop",
        "Barn" or "Big Barn" or "Deluxe Barn"=>"Barn", _=>null
    };

    internal bool CoreFarmReady(int backpackSlots,IEnumerable<string> finishedBuildings)=>backpackSlots>=24&&
        !Buildings.Select(b=>CoreBuilding(b.Id)).OfType<string>().Except(finishedBuildings.Select(CoreBuilding)).Any();

    internal static bool IsDecorativeFacility(string id)=>(id is
        "(O)297" or "(O)298" or "(O)322" or "(O)323" or "(O)324" or "(O)325" or
        "(BC)152" or "(BC)153" or "(O)328" or "(O)329" or "(O)331" or "(O)333" or
        "(O)401" or "(O)405" or "(O)407" or "(O)409" or "(O)411" or "(O)415" or "(O)840" or "(O)841" or "(O)BlueGrassStarter")||
        DecorativeFlowerSeed(id)!=null||DecorativeTreeType(id)!=null;

    internal static string? DecorativeTreeType(string id)=>id switch {
        "(O)309"=>"1", "(O)310"=>"2", "(O)311"=>"3", _=>null
    };

    internal static string? DecorativeFlowerSeed(string id)=>id switch {
        "(O)453"=>"(O)453", "(O)593"=>"(O)455", "(O)431"=>"(O)431", _=>null
    };

    private static string? WildSeedSeason(string id)=>id switch {
        "(O)495"=>"spring", "(O)496"=>"summer", "(O)497"=>"fall", "(O)498"=>"winter", _=>null
    };

    internal static bool PlantableForageSeed(string id,string season)=>id=="(O)770"?season is "spring" or "summer" or "fall":
        WildSeedSeason(id)==season;

    internal static bool ShouldStashLooseItem(bool prepared,bool neededForBuild,bool plantableSeed,bool keptFood)=>
        !prepared&&!neededForBuild&&!plantableSeed&&!keptFood;

    // Stardew categories: metal, building resources, fertilizer, syrup, seeds.
    // Sap, Hay, Quartz and Fire Quartz are outside those categories.
    internal static bool ProtectedFromShipping(string id,int category)=>
        category is -15 or -16 or -19 or -27 or -74||id is "(O)92" or "(O)178" or "(O)80" or "(O)82";

    internal static bool EligibleSurplus(string id,int category,bool forage,bool keepForProcessing)=>
        !keepForProcessing&&!ProtectedFromShipping(id,category)&&
        (category is -4 or -75 or -79 or -5 or -6 or -18 or -26 or -20||forage);

    internal static bool IsBirthdayGiftCandidate(string id,int category)=>category is not (-74 or -7 or -20)&&
        id is not ("(O)388" or "(O)390" or "(O)771" or "(O)330" or "(O)382" or "(O)92" or "(O)709");

    internal static bool MatchesBundle(string requirement,string id,int category)=>requirement==id||
        id.StartsWith("(O)",StringComparison.Ordinal)&&requirement.AsSpan().SequenceEqual(id.AsSpan(3))||
        int.TryParse(requirement,out int requiredCategory)&&requiredCategory<0&&category==requiredCategory;

    // The shipping menu takes lower qualities first. Reserve the required
    // quantity at each quality threshold before selling from that same order.
    internal static int BundleSurplus(IEnumerable<(int Quality,int Count)> stock,IEnumerable<(int Quality,int Count)> requirements) {
        var stacks=stock.OrderBy(s=>s.Quality).ToArray();
        int total=stacks.Sum(s=>s.Count),surplus=total;
        foreach(var need in requirements) {
            int below=stacks.Where(s=>s.Quality<need.Quality).Sum(s=>s.Count);
            surplus=Math.Min(surplus,Math.Max(below,total-need.Count));
        }
        return surplus;
    }

    public static string MorningDirective(string season,bool raining,string sister,bool? mines=null) {
        string seasonName=season.ToLowerInvariant() switch {"spring"=>"春天","summer"=>"夏天","fall"=>"秋天","winter"=>"冬天",_=>"今天"};
        string weather=raining?"下雨啦，露天田不用浇水哦。":"今天没下雨，记得先看看哪块田还干着哦。";
        bool minesFlag=mines??false;
        string job=minesFlag
            ?$"{sister}，今天去矿洞多敲点铜铁金矿石和石英，有空再帮我清下农场和照料机器小动物呀。"
            :(raining&&season.ToLowerInvariant() is "spring" or "fall"
                ?$"{sister}，今天下雨正好去河边钓社区中心要的雨天鱼，顺便再多赚点钱呀！"
                :$"{sister}，今天帮我照看田里熟了的菜，有空再去海边河边钓几条鱼吧。");
        return $"早呀，{seasonName}的农场醒啦！{weather}{job} 收好的东西可以放进共享箱，晚上记得回来一起睡呀！";
    }
}
