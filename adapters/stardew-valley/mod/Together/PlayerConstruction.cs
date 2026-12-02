using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Menus;

namespace Together;
public sealed partial class PlayerExecutor {
    public Func<GameLocation,IReadOnlyList<LayoutCell>,IReadOnlySet<FarmCell>>? ConstructionReservations {get;set;}
    public Func<bool,int>? DevelopmentKeepGold {get;set;}
    public Func<GameLocation,string,Point,int,int,bool>? ConstructionSiteAllowed {get;set;}
    internal Func<Point?>? ConstructionSitePreferred {get;set;}
    public Action<FarmAnimal>? AnimalAdmission {get;set;}
    internal static Dictionary<string,int> CarriedConstructionStock()=>Game1.player.Items.Where(i=>i!=null).GroupBy(i=>i.QualifiedItemId).ToDictionary(g=>g.Key,g=>g.Sum(i=>i.Stack));
    internal static Dictionary<string,int> BlueprintMaterials(CarpenterMenu.BlueprintEntry b)=>ConstructionBudget.Materials((b.BuildMaterials??new()).Select(m=>(ItemRegistry.QualifyItemId(m.ItemId)??m.ItemId,m.Amount)));
    internal static bool CanAffordConstruction(CarpenterMenu.BlueprintEntry b)=>ConstructionBudget.Refusal(b.BuildCost,int.MaxValue,0,Game1.player.Money,BlueprintMaterials(b),CarriedConstructionStock())==null;
    internal static Dictionary<string,int> MissingConstructionMaterials(CarpenterMenu.BlueprintEntry b)=>ConstructionBudget.Missing(BlueprintMaterials(b),CarriedConstructionStock());
    internal static (int Cost,Dictionary<string,int> Materials) ReadBuildNeeds(string id) {
        if(Game1.activeClickableMenu is CarpenterMenu menu&&menu.Blueprints.FirstOrDefault(b=>b.Id==id) is {} live)return(live.BuildCost,BlueprintMaterials(live));
        if(!DataLoader.Buildings(Game1.content).TryGetValue(id,out var data))throw new InvalidOperationException("observed_blueprint_required");
        return(data.BuildCost,ConstructionBudget.Materials((data.BuildMaterials??new()).Select(m=>(ItemRegistry.QualifyItemId(m.ItemId)??m.ItemId,m.Amount))));
    }
    private void CheckConstructionVisit(JsonElement args) {
        if(AgentToolRegistry.Text(args,"purpose")=="manage")return;
        string builder=destination=="WizardHouse"?"Wizard":"Robin",id=AgentToolRegistry.Text(args,"blueprint");
        var data=DataLoader.Buildings(Game1.content);var farm=Game1.getFarm();
        bool Available(string key)=>data.TryGetValue(key,out var b)&&b.Builder==builder&&GameStateQuery.CheckConditions(b.BuildCondition,farm,Game1.player,random:new Random(0))&&
            (string.IsNullOrEmpty(b.BuildingToUpgrade)||farm.buildings.Any(h=>h.buildingType.Value==b.BuildingToUpgrade&&!h.isUnderConstruction()&&h.daysUntilUpgrade.Value==0));
        if(builder=="Robin"&&farm.buildings.Any(b=>b.isUnderConstruction()||b.daysUntilUpgrade.Value>0))throw new InvalidOperationException("construction_builder_busy");
        var stock=CarriedConstructionStock();
        if(id.Length>0) {
            if(!Available(id))throw new InvalidOperationException("construction_blueprint_unavailable");
            var needs=ReadBuildNeeds(id);string? reason=ConstructionBudget.Refusal(needs.Cost,AgentToolRegistry.Number(args,"budget",int.MaxValue),Math.Max(AgentToolRegistry.Number(args,"keep_gold",0),DevelopmentKeepGold?.Invoke(true)??0),Game1.player.Money,needs.Materials,stock);
            if(reason!=null)throw new InvalidOperationException(reason);return;
        }
        // A separate menu-inspection visit still needs at least one real option.
        if(!data.Keys.Where(Available).Any(key=>{var need=ReadBuildNeeds(key);return ConstructionBudget.Refusal(need.Cost,int.MaxValue,DevelopmentKeepGold?.Invoke(true)??0,Game1.player.Money,need.Materials,stock)==null;}))throw new InvalidOperationException("construction_no_ready_blueprint");
    }
    private CarpenterMenu? rejectedConstructionMenu;
    private DateTime constructionCleanupUntil;
    internal void RejectConstructionMenu(CarpenterMenu menu) {
        if(Game1.activeClickableMenu!=menu)return;
        rejectedConstructionMenu=menu;constructionCleanupUntil=DateTime.UtcNow.AddSeconds(5);TickConstructionMenuCleanup();
    }
    internal bool TickConstructionMenuCleanup() {
        var menu=rejectedConstructionMenu;if(menu==null)return false;
        if(Game1.activeClickableMenu!=menu||DateTime.UtcNow>constructionCleanupUntil){rejectedConstructionMenu=null;return false;}
        // Preserve an in-flight native build, held output, and unrelated menus.
        if(menu.freeze||Game1.IsFading()||Game1.locationRequest!=null||NativeMenuTools.HeldItem()!=null)return false;
        if(menu.onFarm){menu.receiveKeyPress(Microsoft.Xna.Framework.Input.Keys.Escape);return true;}
        if(!menu.readyToClose())return false;
        menu.exitThisMenu();rejectedConstructionMenu=null;return true;
    }
    private CarpenterMenu? constructionMenu;
    private CarpenterMenu.BlueprintEntry? constructionBlueprint;
    private Point constructionSite;
    private int constructionBudget,constructionReserve,constructionMoney;
    private Dictionary<string,int> constructionStock=new();
    private HashSet<Building> constructionExisting=new();
    private bool constructionClickSent;
    private IReadOnlySet<FarmCell>? constructionReserved;
    internal object ReadConstruction(JsonElement args) {
        if(Game1.activeClickableMenu is not CarpenterMenu menu)throw new InvalidOperationException("native_carpenter_menu_required");
        if(menu.Blueprints.Count==0)throw new InvalidOperationException("native_carpenter_blueprints_empty_read_dialogue_state");
        string id=AgentToolRegistry.Text(args,"blueprint");
        var chosen=menu.Blueprints.FirstOrDefault(b=>b.Id==id);
        return new{menu.Builder,location=menu.TargetLocation.NameOrUniqueName,blueprints=menu.Blueprints.Select(b=>new{b.Id,b.DisplayName,b.BuildCost,b.BuildDays,b.IsUpgrade,b.UpgradeFrom,materials=b.BuildMaterials,size=new[]{b.TilesWide,b.TilesHigh},affordable=CanAffordConstruction(b),missing_materials=MissingConstructionMaterials(b)}),
            sites=chosen==null?null:BuildingPlanning.Sites(menu,chosen,ConstructionReservations,allowed:ConstructionSiteAllowed).Select(p=>new{x=p.X,y=p.Y}),note="选址保护现有作物/设备、已规划田区、院子道路和保留区，保留出入口与建筑门的连通；仍由原生建造流程做最终校验。"};
    }
    private void StartConstruction(JsonElement args) {
        if(Game1.activeClickableMenu is not CarpenterMenu {onFarm:false,readOnly:false} menu)throw new InvalidOperationException("native_carpenter_selection_menu_required");
        constructionMenu=menu;constructionBlueprint=null;constructionClickSent=false;
        constructionBlueprint=menu.Blueprints.FirstOrDefault(b=>b.Id==AgentToolRegistry.Text(args,"blueprint"))??throw new InvalidOperationException("observed_blueprint_required");
        constructionBudget=AgentToolRegistry.Number(args,"budget",0);constructionReserve=AgentToolRegistry.Number(args,"keep_gold",0);
        if(constructionBudget<0||constructionReserve<0)throw new InvalidOperationException("invalid_build_budget");
        constructionReserve=Math.Max(constructionReserve,DevelopmentKeepGold?.Invoke(true)??0);
        constructionMenu=menu;menu.SetNewActiveBlueprint(constructionBlueprint);
        CheckConstructionCost();
        constructionReserved=null;
        IReadOnlySet<FarmCell> Reserve(GameLocation location,IReadOnlyList<LayoutCell> grid)=>constructionReserved=ConstructionReservations?.Invoke(location,grid)??new HashSet<FarmCell>();
        var sites=BuildingPlanning.Sites(menu,constructionBlueprint,Reserve,allowed:ConstructionSiteAllowed,preferred:ConstructionSitePreferred?.Invoke());
        if(sites.Count==0)throw new InvalidOperationException("no_clear_accessible_building_site_or_upgrade_target");
        constructionSite=sites[0];constructionClickSent=false;
        constructionExisting=menu.TargetLocation.buildings.ToHashSet();constructionStock=Game1.player.Items.Where(i=>i!=null).GroupBy(i=>i.QualifiedItemId).ToDictionary(g=>g.Key,g=>g.Sum(i=>i.Stack));constructionMoney=Game1.player.Money;
        var button=menu.okButton.bounds;menu.receiveLeftClick(button.Center.X,button.Center.Y);Current!.phase="construction_view";
    }
    private void CheckConstructionCost() {
        var menu=constructionMenu!;var b=constructionBlueprint!;
        if(menu.Blueprint!=b)throw new InvalidOperationException("construction_menu_changed");
        var refusal=ConstructionBudget.Refusal(b.BuildCost,constructionBudget,constructionReserve,Game1.player.Money,BlueprintMaterials(b),CarriedConstructionStock());
        if(refusal!=null)throw new InvalidOperationException(refusal);
        if(!menu.CanBuildCurrentBlueprint())throw new InvalidOperationException("construction_conditions_or_budget_changed");
        var used=new Dictionary<Item,int>();
        foreach(var ingredient in menu.ingredients) {
            int remaining=ingredient.Stack;
            foreach(var item in Game1.player.Items.Where(i=>i?.QualifiedItemId==ingredient.QualifiedItemId)) {
                int take=Math.Min(item.Stack-used.GetValueOrDefault(item),remaining);if(take>0){used[item]=used.GetValueOrDefault(item)+take;remaining-=take;}
                if(remaining==0)break;
            }
            // 报缺口时把比对明细编码进消息：player_action.error 一定会带出来，
            // 便于区分"真的没有"与"id 形式不匹配导致的误判"。
            if(remaining>0) {
                var carried=Game1.player.Items.Where(i=>i!=null).GroupBy(i=>i.QualifiedItemId).ToDictionary(g=>g.Key,g=>g.Sum(i=>i.Stack));
                var keys=string.Join("|",carried.Select(p=>p.Key+"="+p.Value));
                var all=string.Join(";",menu.ingredients.Select(g=>g.QualifiedItemId+"x"+g.Stack));
                throw new InvalidOperationException("construction_material_missing:need="+ingredient.QualifiedItemId+"x"+ingredient.Stack+":remaining="+remaining+":bag="+keys+":ingredients="+all+":used="+string.Join(";",used.Select(u=>u.Key.QualifiedItemId+"x"+u.Value)));
            }        }
        ValidateConsumption?.Invoke(used,"","");
    }
    private void TickConstruction() {
        var menu=constructionMenu!;var b=constructionBlueprint!;
        if(Game1.IsFading()||Game1.locationRequest!=null)return;
        if(Current!.phase=="construction_result") {
            if(Game1.activeClickableMenu is DialogueBox {isQuestion:false} dialogue) {
                if(DateTime.UtcNow<nextInteraction)return;nextInteraction=DateTime.UtcNow.AddMilliseconds(400);dialogue.finishTyping();dialogue.receiveLeftClick(dialogue.xPositionOnScreen+16,dialogue.yPositionOnScreen+16);return;
            }
            if(Game1.activeClickableMenu==null){Finish("succeeded");return;}
            if(Game1.activeClickableMenu!=menu)throw new InvalidOperationException("construction_result_menu_requires_review");
            return;
        }
        if(Game1.activeClickableMenu!=menu)throw new InvalidOperationException("construction_menu_changed");
        var built=menu.TargetLocation.buildings.FirstOrDefault(x=>x.tileX.Value==constructionSite.X&&x.tileY.Value==constructionSite.Y&&
            (b.IsUpgrade?(x.upgradeName.Value==b.Id&&x.daysUntilUpgrade.Value>0||x.buildingType.Value==b.Id):!constructionExisting.Contains(x)&&x.buildingType.Value==b.Id));
        if(built!=null) {
            var spent=ConstructionBudget.Materials(menu.ingredients.Select(i=>(i.QualifiedItemId,i.Stack))).Select(i=>new{item=i.Key,expected=i.Value,actual=constructionStock.GetValueOrDefault(i.Key)-Game1.player.Items.Where(x=>x?.QualifiedItemId==i.Key).Sum(x=>x.Stack)}).ToArray();
            if(constructionMoney-Game1.player.Money!=b.BuildCost||spent.Any(s=>s.expected!=s.actual))throw new InvalidOperationException("native_construction_consumption_not_verified");
            Current.effects.Add(new{kind="native_construction_started",blueprint=b.Id,tile=new{x=constructionSite.X,y=constructionSite.Y},cost=b.BuildCost,spent,days=Math.Max(built.daysOfConstructionLeft.Value,built.daysUntilUpgrade.Value),note="真实开工，不把尚未结束的工期记作建成"});Current.completed=1;Current.phase="construction_result";return;
        }
        if(constructionClickSent)return;
        if(!menu.onFarm||menu.freeze||Game1.currentLocation!=menu.TargetLocation)return;
        int sx=constructionSite.X*64+32-Game1.viewport.X,sy=constructionSite.Y*64+32-Game1.viewport.Y;
        if(sx<128||sx>Game1.viewport.Width-192||sy<128||sy>Game1.viewport.Height-192) {
            Game1.panScreen(sx<128?-16:sx>Game1.viewport.Width-192?16:0,sy<128?-16:sy>Game1.viewport.Height-192?16:0);return;
        }
        CheckConstructionCost();
        if(!b.IsUpgrade&&!BuildingPlanning.Clear(menu.TargetLocation,b,constructionSite,constructionReserved))throw new InvalidOperationException("building_site_changed");
        string command=Current.command_id;constructionClickSent=true;
        // Acquire the native mutex first. The nested menu RequestLock then calls
        // its action synchronously inside our scoped mouse input, not on a later frame.
        Game1.player.team.buildLock.RequestLock(()=>{
            try {
                if(!Busy||Current?.command_id!=command||Game1.activeClickableMenu!=menu)return;
                CheckConstructionCost();NativeMenuInput.ClickWorld(menu,constructionSite);
                if(!menu.freeze)Finish("failed","native_construction_rejected");
            }catch(Exception e){if(Current?.command_id==command)Finish("failed",e.Message);}
            finally {if(Game1.player.team.buildLock.IsLockHeld())Game1.player.team.buildLock.ReleaseLock();}
        },()=>{if(Busy&&Current?.command_id==command)Finish("failed","native_construction_lock_busy");});
        if(Busy&&Current?.command_id==command)Current.phase="construction_wait";
    }
}
