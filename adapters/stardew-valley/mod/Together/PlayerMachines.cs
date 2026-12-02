using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.GameData.Machines;

namespace Together;

public sealed partial class PlayerExecutor {
    internal static object ReadMachines(JsonElement args) {
        string name=AgentToolRegistry.Text(args,"location",Game1.currentLocation.NameOrUniqueName);var l=Game1.getLocationFromName(name)??throw new InvalidOperationException("observed_machine_location_required");
        int x=AgentToolRegistry.Number(args,"x",-1),y=AgentToolRegistry.Number(args,"y",-1);
        return new{location=name,machines=l.objects.Pairs.Where(p=>(x<0||p.Key.X==x&&p.Key.Y==y)&&p.Value.GetMachineData()!=null).Select(p=>new{x=(int)p.Key.X,y=(int)p.Key.Y,item=p.Value.QualifiedItemId,ready=p.Value.readyForHarvest.Value,minutes=p.Value.MinutesUntilReady,held=AgentToolRegistry.ItemInfo(p.Value.heldObject.Value),last_rule=p.Value.lastOutputRuleId.Value,
            additional_consumed=(p.Value.GetMachineData().AdditionalConsumedItems??new()).Select(e=>new{e.ItemId,e.RequiredCount,e.InvalidCountMessage}),
            output_rules=(p.Value.GetMachineData().OutputRules??new()).Select(r=>new{r.Id,r.Triggers,r.MinutesUntilReady,r.DaysUntilReady,r.UseFirstValidOutput,r.RecalculateOnCollect,
                output_items=r.OutputItem?.Select(o=>new{o.ItemId,o.RandomItemId,o.Condition,o.MinStack,o.MaxStack,o.OutputMethod,o.CopyColor,o.CopyPrice,o.CopyQuality,o.PreserveType,o.PreserveId,o.CustomData})})
        }),note="count是处理机器台数上限，0处理全部符合条件机器；使用item字段中的设备ID。原生规则和燃料明确列出，不预言随机产物。"};
    }
    internal static void ValidateMachineKind(string kind) {
        if(kind.Length>0&&(!kind.StartsWith("(BC)",StringComparison.Ordinal)||!DataLoader.Machines(Game1.content).ContainsKey(kind)))
            throw new InvalidOperationException("qualified_machine_id_required:use_machines.read_item");
    }
    internal static Dictionary<string,int> MachinePreparationNeeds(JsonElement args,IEnumerable<Item>? sources=null,Func<string,int>? stock=null) {
        string kind=AgentToolRegistry.Text(args,"machine"),id=AgentToolRegistry.Text(args,"item");ValidateMachineKind(kind);
        int limit=AgentToolRegistry.Number(args,"count",0);if(limit is <0 or >100)throw new InvalidOperationException("invalid_machine_work");
        if(id.Length==0||ItemRegistry.GetDataOrErrorItem(id).IsErrorItem)throw new InvalidOperationException("machine_input_id_required");
        var location=Game1.getLocationFromName(AgentToolRegistry.Text(args,"location",Game1.currentLocation.NameOrUniqueName))??throw new InvalidOperationException("unknown_machine_location");
        var items=(sources??Game1.player.Items.Where(i=>i!=null)).ToArray();
        var input=items.FirstOrDefault(i=>i.QualifiedItemId==id)?.getOne()??ItemRegistry.Create(id);input.Stack=999;
        var available=items.GroupBy(i=>i.QualifiedItemId).ToDictionary(g=>g.Key,g=>g.Sum(i=>i.Stack));
        int Owned(string item)=>stock?.Invoke(item)??available.GetValueOrDefault(item);
        var needs=new Dictionary<string,int>();int selected=0;bool compatible=false;
        foreach(var pair in location.objects.Pairs.OrderBy(p=>Vector2.DistanceSquared(p.Key,Game1.player.Tile))) {
            var machine=pair.Value;var data=machine.GetMachineData();
            if(data==null||machine.heldObject.Value!=null||kind.Length>0&&machine.QualifiedItemId!=kind)continue;
            if(!MachineDataUtility.TryGetMachineOutputRule(machine,data,MachineOutputTrigger.ItemPlacedInMachine,input,Game1.player,location,out _,out var trigger,out _,out _))continue;
            compatible=true;var batch=new Dictionary<string,int>{{id,Math.Max(0,trigger.RequiredCount)}};
            foreach(var extra in data.AdditionalConsumedItems??new()) {
                string fuel=ItemRegistry.QualifyItemId(extra.ItemId)??extra.ItemId;batch[fuel]=batch.GetValueOrDefault(fuel)+extra.RequiredCount;
            }
            if(batch.Any(n=>Owned(n.Key)-needs.GetValueOrDefault(n.Key)<n.Value))continue;
            foreach(var need in batch)needs[need.Key]=needs.GetValueOrDefault(need.Key)+need.Value;
            if(++selected==limit)break;
        }
        if(compatible&&selected==0)throw new InvalidOperationException("loadout_missing:machine_materials_for_one_load");
        return needs;
    }
    private string machineMode="",machineKind="",machineInput="",machineGoal="",machineOutput="";
    private int machineCount;
    private bool machineUnreachable;
    private Point? machineTile;
    private readonly HashSet<Point> machinesVisited=new();
    private static bool MachineSupplyFailure(string error)=>error is "machine_input_missing" or "machine_input_rule_or_count_unavailable" or "machine_fuel_or_additional_ingredients_missing" or "machine_material_requirements_overlap";
    private void FinishMachineSupply(string reason) {
        Current!.stop_reason="machine_supply_exhausted:"+reason;
        Current!.effects.Add(new{kind="machine_supply_exhausted",reason,completed=Current.completed,requested_upper_bound=machineCount,unreachable=machineUnreachable});
        if(Current.completed==0)throw new InvalidOperationException(reason);
        Finish("succeeded");
    }
    internal static Dictionary<Item,int> MachineConsumption(Farmer p,StardewValley.Object machine,Item input) {
        var data=machine.GetMachineData()??throw new InvalidOperationException("not_a_machine");
        if(!MachineDataUtility.TryGetMachineOutputRule(machine,data,MachineOutputTrigger.ItemPlacedInMachine,input,p,Game1.currentLocation,out var rule,out var trigger,out _,out _))throw new InvalidOperationException("machine_input_rule_or_count_unavailable");
        if(!MachineDataUtility.HasAdditionalRequirements(p.Items,data.AdditionalConsumedItems,out _))throw new InvalidOperationException("machine_fuel_or_additional_ingredients_missing");
        var consumption=new Dictionary<Item,int>();
        if(trigger.RequiredCount>0)consumption[input]=trigger.RequiredCount;
        foreach(var extra in data.AdditionalConsumedItems??new()) {
            int need=extra.RequiredCount;
            foreach(var item in p.Items.Where(i=>i!=null&&(i.ItemId==extra.ItemId||i.QualifiedItemId==extra.ItemId))) {
                int take=Math.Min(need,item.Stack-consumption.GetValueOrDefault(item));if(take<=0)continue;consumption[item]=consumption.GetValueOrDefault(item)+take;need-=take;if(need==0)break;
            }
            if(need>0)throw new InvalidOperationException("machine_material_requirements_overlap");
        }
        return consumption;
    }
    private void StartMachines(JsonElement args) {
        machineMode=AgentToolRegistry.Text(args,"mode","collect");machineKind=AgentToolRegistry.Text(args,"machine","");machineInput=AgentToolRegistry.Text(args,"item","");
        machineGoal=AgentToolRegistry.Text(args,"goal_id","");machineOutput=AgentToolRegistry.Text(args,"output","");machineCount=AgentToolRegistry.Number(args,"count",0);
        if(machineMode is not ("collect" or "load")||machineCount is <0 or >100||machineMode=="load"&&machineInput.Length==0)throw new InvalidOperationException("invalid_machine_work");
        ValidateMachineKind(machineKind);
        destination=AgentToolRegistry.Text(args,"location",origin);if(Game1.getLocationFromName(destination)==null)throw new InvalidOperationException("unknown_machine_location");
        machinesVisited.Clear();machineTile=null;machineUnreachable=false;Current!.phase="machine_select";
    }
    private void TickMachines() {
        var p=Game1.player;
        if(Game1.activeClickableMenu!=null)throw new InvalidOperationException("machine_menu_requires_review");
        if(Game1.locationRequest!=null||Game1.fadeToBlack||!p.CanMove||p.UsingTool)return;
        if(Game1.currentLocation.NameOrUniqueName!=destination){Current!.phase="machine_travel";Travel();return;}
        if(machineCount>0&&Current!.completed>=machineCount){Finish("succeeded");return;}
        if(machineTile==null) {
            string shortage="";
            var candidates=Game1.currentLocation.objects.Pairs.Where(pair=>!machinesVisited.Contains(pair.Key.ToPoint())&&pair.Value.GetMachineData()!=null&&(machineKind.Length==0||pair.Value.QualifiedItemId==machineKind)&&
                (machineMode=="collect"?pair.Value.readyForHarvest.Value&&pair.Value.heldObject.Value!=null:pair.Value.heldObject.Value==null)).OrderBy(pair=>Vector2.DistanceSquared(pair.Key,p.Tile));
            foreach(var pair in candidates) {
                if(machineMode=="load") {
                    var input=p.Items.FirstOrDefault(i=>i?.QualifiedItemId==machineInput);
                    if(input==null){shortage="machine_input_missing";break;}
                    var probe=input.getOne();probe.Stack=999;
                    if(!MachineDataUtility.TryGetMachineOutputRule(pair.Value,pair.Value.GetMachineData(),MachineOutputTrigger.ItemPlacedInMachine,probe,p,Game1.currentLocation,out _,out _,out _,out _)) {machinesVisited.Add(pair.Key.ToPoint());continue;}
                    // Select an affordable machine before walking. Recheck at
                    // the native commit after travel in case its inputs changed.
                    try{MachineConsumption(p,pair.Value,input);}catch(InvalidOperationException e)when(MachineSupplyFailure(e.Message)){shortage=e.Message;machinesVisited.Add(pair.Key.ToPoint());continue;}
                }
                try{var stand=Approach(pair.Key.ToPoint(),true);machineTile=pair.Key.ToPoint();Walk(stand);Current!.phase="machine_walk";break;}catch(InvalidOperationException){machineUnreachable=true;machinesVisited.Add(pair.Key.ToPoint());}
            }
            if(machineTile==null){if(shortage.Length>0){FinishMachineSupply(shortage);return;}Current!.effects.Add(new{kind="machine_targets_exhausted",completed=Current.completed,requested_upper_bound=machineCount,unreachable=machineUnreachable});bool complete=!machineUnreachable;Finish(complete?"succeeded":"failed",complete?null:"some_machine_targets_unreachable");return;}
        }
        if(!AtWalkTarget){MonitorWalk();return;}StopWalk();var tile=machineTile.Value;Adjacent(tile);Face(tile);
        if(!Game1.currentLocation.objects.TryGetValue(tile.ToVector2(),out var machine)||machine.GetMachineData() is not {} data)throw new InvalidOperationException("machine_changed");
        if(machineMode=="collect") {
            var output=machine.heldObject.Value;
            if(output==null||!machine.readyForHarvest.Value)throw new InvalidOperationException("machine_output_changed");
            CapacityAdapter.RequireReceive(p,output);
            string id=output.QualifiedItemId;int before=p.Items.Where(i=>i?.QualifiedItemId==id).Sum(i=>i.Stack);
            machine.checkForAction(p);int gained=p.Items.Where(i=>i?.QualifiedItemId==id).Sum(i=>i.Stack)-before;
            Current!.effects.Add(new{kind="native_machine_collection",location=destination,tile,item=id,gained});
            if(gained<=0)throw new InvalidOperationException("machine_collection_not_verified");
        } else {
            var input=p.Items.FirstOrDefault(i=>i?.QualifiedItemId==machineInput);
            if(input==null){FinishMachineSupply("machine_input_missing");return;}
            Dictionary<Item,int> consumption;
            try{consumption=MachineConsumption(p,machine,input);}catch(InvalidOperationException e)when(MachineSupplyFailure(e.Message)){FinishMachineSupply(e.Message);return;}
            ValidateConsumption?.Invoke(consumption,machineGoal,machineOutput);
            var before=consumption.ToDictionary(x=>x.Key,x=>x.Key.Stack);
            // The native machine method consumes its own inputs/fuel and starts its
            // real timer. No remote chest injection and no predicted output grant.
            if(!machine.performObjectDropInAction(input,false,p))throw new InvalidOperationException("native_machine_load_rejected");
            // Native inventory removal can detach a fully consumed stack without
            // zeroing the old Item reference. Count only items still in the bag.
            bool paid=consumption.All(x=>before[x.Key]-(p.Items.Contains(x.Key)?Math.Max(0,x.Key.Stack):0)>=x.Value);
            Current!.effects.Add(new{kind="native_machine_loaded",location=destination,tile,input=machineInput,rule=machine.lastOutputRuleId.Value,minutes=machine.MinutesUntilReady,output=machine.heldObject.Value?.QualifiedItemId,consumption_verified=paid,product_ready=machine.readyForHarvest.Value});
            if(!paid||machine.heldObject.Value==null)throw new InvalidOperationException("machine_start_not_verified");
        }
        machinesVisited.Add(tile);machineTile=null;Current!.completed++;Current.phase="machine_select";
    }
}
