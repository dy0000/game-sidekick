using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Enchantments;
using StardewValley.GameData.Crops;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.SpecialOrders;
using StardewValley.SpecialOrders.Objectives;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using ToolKind=Together.CoopToolLoadout.ToolKind;

namespace Together;

internal sealed partial class FarmhandCompanion {
    private int PriorityScore(Job j,string advicePriority,bool hasRoom) {
        if(j.Mode=="festival_entry")return 105;
        int score=j.Kind switch {
            "mine_leave" or "volcano_leave"=>140,
            "eat"=>10,
            "deposit"=>!hasRoom?120:25,
            "ship"=>!hasRoom?110:20,
            "festival"=>105,
            "withdraw_can" or "withdraw_snack"=>95,
            "refill" or "refill_walk"=>90,
            "water"=>85,
            "harvest"=>80,
            "bundle_donate"=>!hasRoom?124:79,
            "festival_visit"=>78,
            "order_donate"=>!hasRoom?122:77,
            "transport" when j.Mode is "desert" or "island"=>76,
            "travel" when j.Destination is "Greenhouse" or "IslandWest"=>76,
            "animal_care"=>72,
            "machine_collect"=>68,
            "travel" when j.Mode=="farm_work"=>66,
            "machine_load"=>64,
            "clear_dead" or "clear_light"=>60,
            "clear_twig" or "clear_stone"=>57,
            "clear_tree"=>54,
            "travel" when j.Mode=="forage"=>53,
            "plant"=>58,
            "forage"=>55,
            "fish"=>FarmhandPrompt.EffectiveBiasKey(config.CoopPersona,config.CoopPersonaBias)=="fish"?74:40,
            "mine"=>Game1.currentLocation is MineShaft?92:(FarmhandPrompt.EffectiveBiasKey(config.CoopPersona,config.CoopPersonaBias)=="mine"?74:35),
            "volcano"=>Game1.currentLocation is VolcanoDungeon?92:(FarmhandPrompt.EffectiveBiasKey(config.CoopPersona,config.CoopPersonaBias)=="mine"?74:42),
            "explore"=>30,
            "travel"=>25,
            _=>10
        };
        if(j.Kind=="transport") {
            string? hostMap=Host()?.currentLocation?.NameOrUniqueName;
            if(j.Mode=="desert"&&hostMap==j.Destination||j.Mode=="island"&&IsIslandMap(hostMap))score+=40;
        }
        if(advicePriority.Length>0&&(j.Kind==advicePriority||j is {Kind:"travel",Mode:"farm_work"}&&advicePriority is "water" or "harvest"
            ||advicePriority=="greenhouse"&&(j.Destination=="Greenhouse"||j.Map=="Greenhouse")
            ||advicePriority=="desert"&&(j.Kind=="transport"&&j.Mode=="desert"||IsDesertMap(j.Map)&&j.Kind is "forage" or "fish" or "festival_visit")
            ||advicePriority=="skull_mine"&&(j.Kind=="transport"&&j.Mode=="desert"||j.Kind=="mine"&&(j.Mode=="skull"||j.Destination=="SkullCave"||Game1.currentLocation is MineShaft {mineLevel:>120}))
            ||advicePriority=="volcano"&&j.Kind=="transport"&&j.Mode=="island"
            ||advicePriority=="island"&&(j.Kind=="transport"&&j.Mode=="island"||IsIslandMap(j.Map)&&j.Kind is "water" or "harvest" or "forage" or "fish"||j.Kind=="travel"&&j.Destination=="IslandWest")))score+=60;
        return score;
    }

    private void RotateBudget() {
        if(session is not {} binding)return;
        string path=Path.Combine(helper.DirectoryPath,"data","farmhand","usage",$"{binding.Farm}-{binding.Host}-{binding.Guest.UniqueMultiplayerID}",$"{day}.json");
        guestBudget=ModelRequestBudget.ForFarmhand(path,config.CoopModelTokenBudgetPerDay,config.CoopMaxModelCallsPerDay);
        budgetReached=false;
    }

    private string? TracePath()=>config.CoopTrace&&session is {} b
        ?Path.Combine(helper.DirectoryPath,"data","farmhand","traces",$"{b.Farm}-{b.Guest.UniqueMultiplayerID}",$"day-{day}.jsonl")
        :null;

    private void PruneDrainingTasks()=>drainingTasks.RemoveAll(t=>t.IsCompleted);
    private bool HasDrainingTasks(){PruneDrainingTasks();return drainingTasks.Count>0;}
    private string ModelKeyFile()=>Path.Combine(helper.DirectoryPath,config.ApiKeyFile);
    private bool CanCallModel(string keyFile)=>config.CoopUseModel&&!budgetReached&&config.CoopMaxModelCallsPerDay>=0&&guestBudget!=null&&File.Exists(keyFile)&&!HasDrainingTasks();

    private void LogModelOutcome(string purpose,int? input,int? cacheHit,bool budgetHit,string? error) {
        budgetReached|=budgetHit;
        if(!string.IsNullOrEmpty(error)&&error!="cancelled") {
            lastModelError=error;
            monitor.Log($"联机模型 {purpose} 未采用：{error}（已回退本地规则）",error is "no_tool_calls"?LogLevel.Trace:LogLevel.Warn);
        } else if(string.IsNullOrEmpty(error)) {
            lastModelError="";
        }
        if(input is {} tokens) {
            monitor.Log($"联机模型 {purpose}：输入 {tokens}，缓存命中 {cacheHit?.ToString()??"未知"}。",LogLevel.Trace);
            string reqId="coop-"+Guid.NewGuid().ToString("N")[..12];
            EmitBridgeEvent("usage",$"模型 {purpose} 调用：输入 {tokens}",new Dictionary<string,object?> {
                ["request_id"]=reqId,["purpose"]=purpose,["model"]=config.Model,["input_tokens"]=tokens,["output_tokens"]=(int?)null,["cache_read_tokens"]=cacheHit
            },reqId,config.Model,tokens,cacheHit,day);
        }
    }

    private Job? Choose(List<Job> options,CoopToolContext toolCtx,Farmer host,string map,string? activity=null,
        string[]? fishingLocations=null,CoopLegendaryFish[]? eligibleLegendary=null) {
        string adviceText=CurrentAdvice();
        var fallback=(Game1.player.Stamina<=25||Game1.player.health<Game1.player.maxHealth*70/100?options.FirstOrDefault(j=>j.Kind=="eat"):null)??
            options.FirstOrDefault(j=>j.Kind is not ("eat" or "upgrade_gear")&&Available(j));
        var gear=options.FirstOrDefault(j=>j.Kind=="upgrade_gear");
        if(Game1.currentLocation is MineShaft&&fallback!=null) {
            ForgetThought();
            return fallback;
        }
        var basis=new CoopDecisionBasis(day,map,CoopOvernightPolicy.ShouldStartReturning(Game1.timeOfDay,AnyHumanSleeping(),config.CoopCurfewTime),AnyHumanSleeping(),!RoomForProduce(),Game1.player.Stamina<=25,perms.Fingerprint(),goal,adviceText+activity,gear==null?"":$"{gear.Mode}:{gear.Item}");
        fishingLocations??=Array.Empty<string>();
        eligibleLegendary??=Array.Empty<CoopLegendaryFish>();
        if(thought is {} active) {
            if(!config.CoopUseModel||!active.Basis.Matches(basis)){ForgetThought();nextModel=default;return config.CoopUseModel?null:fallback;}
            if(!active.Reply.IsCompleted)return null;
            thought=null;modelCancellation?.Dispose();modelCancellation=null;
            var reply=active.Reply.GetAwaiter().GetResult();
            LogModelOutcome("规划",reply.Input,reply.CacheHit,reply.BudgetReached,reply.Error);
            if(!greetPending&&chatReply==null&&DateTime.UtcNow>=nextSpeech&&!string.IsNullOrEmpty(reply.Speech)){SayToHost(reply.Speech.Replace("*",""),terminal:true);BumpSpeech();}
            foreach(var call in reply.Calls) {
                if(activity!=null) {
                    if(call.Name=="play_along"&&call.Args.ValueKind==JsonValueKind.Object&&call.Args.TryGetProperty("action",out var pick)&&pick.ValueKind==JsonValueKind.String&&options.FirstOrDefault(j=>j.Kind==pick.GetString()) is {} choice) {
                        playChoice=choice.Kind;monitor.Log($"{Game1.player.Name} 模型决策：play_along → {choice.Kind}",LogLevel.Info);return choice;
                    }
                    continue;
                }
                if(call.Name=="coop.fish") {
                    if(options.FirstOrDefault(o=>o.Kind=="fish") is {} fish&&
                        CoopToolCatalog.ResolveFishingCall(call.Args,fishingLocations,eligibleLegendary,1,8) is {} target) {
                        monitor.Log($"{Game1.player.Name} 模型决策：coop.fish → {target.Map}{target.Area} ({target.Casts}) {target.Item}".TrimEnd(),LogLevel.Info);
                        return fish with{Destination=target.Map,Area=target.Area,Count=target.Casts,Item=target.Item};
                    }
                    continue;
                }
                var check=CoopToolCatalog.ValidateCall(call.Name,call.Args,perms);
                if(!check.Ok){monitor.Log($"联机模型工具调用被拒绝：{call.Name} ({check.Error})",LogLevel.Warn);continue;}
                if(call.Name=="coop.wait") {
                    if(fallback!=null)continue;
                    int sec=Math.Clamp(AgentToolRegistry.Number(call.Args,"seconds",15),5,60);
                    monitor.Log($"{Game1.player.Name} 模型决策：coop.wait ({sec}s)",LogLevel.Info);
                    waitUntil=DateTime.UtcNow.AddSeconds(sec);return null;
                }
                if(ResolveModelCall(call,options,map,toolCtx) is {} resolved&&Available(resolved)) {
                    monitor.Log($"{Game1.player.Name} 模型决策：{call.Name} → {resolved.Kind} {resolved.Destination}".TrimEnd(),LogLevel.Info);
                    return resolved;
                }
            }
            nextModel=DateTime.UtcNow.AddSeconds(20);
            return fallback;
        }
        var keyFile=ModelKeyFile();
        if(fallback?.Kind=="withdraw_snack"||!CanCallModel(keyFile)||options.All(j=>j.Kind is "travel" or "refill_walk" or "withdraw_can" or "withdraw_snack"))return fallback;
        if(chatReply!=null||chatInbox.Count>0||DateTime.UtcNow<nextModel)return null;
        if(config.CoopChat&&guestBudget is {} budget) {
            var quota=budget.ReadSnapshot();
            if(quota.Limit!=int.MaxValue&&quota.Limit-quota.Requests<=Math.Min(2,quota.Limit))return fallback;
        }
        nextModel=DateTime.UtcNow.AddSeconds(8);
        var tools=activity==null?CoopToolCatalog.BuildTools(perms):new object[]{
            new{type="function",function=new{name="play_along",description="你和真人一起玩。看房主手中的工具、动作、周围可做的事和聊天，自己选一个合适的参与方式；hang_out 是陪着走或在旁边玩，不必逐项问房主。",parameters=new{type="object",properties=new{action=new{type="string"}},required=new[]{"action"}}}},
            new{type="function",function=new{name="coop.say",description="可选：顺手和房主聊一句简短自然的话（<=60字），不说话时无需调用。",parameters=new{type="object",properties=new{text=new{type="string"}},required=new[]{"text"}}}}
        };
        string? hostMap=host.currentLocation?.NameOrUniqueName;
        var (farm_dry_crops,farm_ripe_crops)=CoopHostDirector.FarmCropWorkload(Game1.getFarm());
        var seen=new {
            goal=FarmhandPrompt.Short(goal,280),
            self=Game1.player.Name,
            sisters=Game1.getOnlineFarmers().Where(p=>p!=Game1.player&&p!=host).Select(p=>new{
                name=p.Name,map=p.currentLocation?.NameOrUniqueName,tool=p.CurrentTool?.DisplayName,using_tool=p.UsingTool
            }).ToArray(),
            persona_bias=FarmhandPrompt.PersonaBias(config.CoopPersona,config.CoopPersonaBias),
            advice=FarmhandPrompt.Short(adviceText,180),
            verified_notes=journal?.Recall(goal+" "+adviceText,day,planning:true)
                .Where(n=>n.Kind!="promise"||day-n.Day<=2&&FarmhandPrompt.PromiseDue(n,day)).ToArray(),
            day,season=Game1.currentSeason,day_of_month=Game1.dayOfMonth,weekday=Game1.shortDayNameFromDayOfSeason(Game1.dayOfMonth),
            time=Game1.timeOfDay,map,raining=Game1.currentLocation.IsRainingHere(),
            farm_dry_crops,farm_ripe_crops,
            weather=Game1.isLightning?"storm":Game1.isRaining?"rain":Game1.isSnowing?"snow":"sunny",
            gold=Game1.player.Money,fishing_level=Game1.player.FishingLevel,mining_level=Game1.player.MiningLevel,
            available_gear_upgrade=gear==null?null:new{kind=gear.Target is GearToolPreparation?"tool":gear.Mode,
                shop=gear.Destination,item=gear.Item,cost=gear.Param,target_slots=gear.Mode=="backpack"?24:(int?)null},
            explore_maps=toolCtx.ExploreMaps.Where(dest=>CoopToolCatalog.CanExplore(perms,dest)).ToArray(),
            fishing_locations=fishingLocations,
            eligible_legendary_fish=eligibleLegendary,
            can_procure=toolCtx.CanSpend,remaining_gold_budget=toolCtx.RemainingGoldBudget,
            mine_lowest_level=MineShaft.lowestLevelReached,has_fishing_rod=HasFishingRod(),has_weapon=HasWeapon(),
            stamina=(int)Game1.player.Stamina,max_stamina=(int)Game1.player.MaxStamina,
            health=Game1.player.health,free_slots=FreeSlots(),
            separate_wallets=Game1.player.useSeparateWallets,
            host=new{map=FarmhandPrompt.Short(hostMap,64),same_map=hostMap==map,activity=activity??(host.UsingTool?host.CurrentTool switch{
                    FishingRod=>"fishing",WateringCan=>"watering",Pickaxe=>"mining_or_clearing",Hoe=>"tilling",Axe=>"chopping",_=>"using_tool"
                }:host.isMoving()?"walking":"idle"),
                tool=host.CurrentTool?.DisplayName,using_tool=host.UsingTool,tile=new[]{host.TilePoint.X,host.TilePoint.Y}},
            recent_chat=conversation.TakeLast(6).ToArray(),my_recent_replies=recentSelf.ToArray(),due_promises=duePromises.Select(p=>p.Text).ToArray(),
            available=options.Select(j=>new{j.Kind,j.Mode,Destination=j.Kind=="fish"?null:j.Destination,
                locations=j.Kind=="fish"?fishingLocations.Concat(eligibleLegendary.Select(f=>f.Location)).Distinct().ToArray():null,
                batch=j.Batch?.Length??1,item=j.Kind=="eat"?Game1.player.Items[j.Slot]?.DisplayName:null}).ToArray()
        };
        modelCancellation=new();
        thought=new(FarmhandPlanner.ChooseTool(keyFile,config.Model,profilePrefix,seen,tools,guestBudget!,TracePath(),modelCancellation.Token,config.ModelApiMode),basis);
        return null;
    }

    private Job? ResolveModelCall(FarmhandPlanner.ToolCall call,List<Job> options,string currentMap,CoopToolContext toolCtx) {
        string Str(string k)=>call.Args.ValueKind==JsonValueKind.Object&&call.Args.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        int Int(string k,int d)=>call.Args.ValueKind==JsonValueKind.Object&&call.Args.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out int n)?n:d;
        return call.Name switch {
            "coop.farm_work"=>ResolveFarmWork(Str("skill"),Str("map"),Int("batch_size",10),options,currentMap),
            "coop.refill_can"=>options.FirstOrDefault(o=>o.Kind is "refill" or "refill_walk"),
            "coop.explore" when Str("destination")=="Farm"=>options.FirstOrDefault(o=>o is {Kind:"travel",Destination:"Farm",Mode:"farm_work"}),
            "coop.explore" when toolCtx.ExploreMaps.Contains(Str("destination"))=>new Job("explore",currentMap,Destination:Str("destination")),
            "coop.deposit_items"=>options.FirstOrDefault(o=>o.Kind=="deposit"),
            "coop.bundle_donate"=>options.FirstOrDefault(o=>o.Kind=="bundle_donate"),
            "coop.order_donate"=>options.FirstOrDefault(o=>o.Kind=="order_donate"),
            "coop.ship_items"=>options.FirstOrDefault(o=>o.Kind=="ship"),
            "coop.animal_care"=>options.FirstOrDefault(o=>o.Kind=="animal_care"&&o.Mode==Str("mode"))??options.FirstOrDefault(o=>o.Kind=="animal_care"),
            "coop.machine_tend"=>Str("mode")=="load"?options.FirstOrDefault(o=>o.Kind=="machine_load"):options.FirstOrDefault(o=>o.Kind=="machine_collect"),
            "coop.mine" when IsDesertMap(currentMap)||currentMap=="SkullCave"=>options.FirstOrDefault(o=>o.Kind=="mine"&&o.Mode=="skull"),
            "coop.mine" when IsIslandMap(currentMap)||IsVolcanoMap(currentMap)=>null,
            "coop.mine" when options.FirstOrDefault(o=>o.Kind=="mine") is {} mine=>mine with{Param=Math.Clamp(Int("target_level",mine.Param),1,120)},
            "coop.volcano" when toolCtx.CanVolcano=>options.FirstOrDefault(o=>o.Kind=="volcano")??options.FirstOrDefault(o=>o.Kind=="transport"&&o.Mode=="island"),
            "coop.festival" when toolCtx.CanFestival=>ResolveFestivalCall(Str("mode"),options,currentMap),
            "coop.upgrade_gear"=>options.FirstOrDefault(o=>o.Kind=="upgrade_gear"),
            "coop.procure" when toolCtx.CanSpend&&toolCtx.RemainingGoldBudget>0=>ProcurementJob(currentMap,call.Args),
            "coop.eat"=>options.FirstOrDefault(o=>o.Kind=="eat"),
            _=>null
        };
    }

    private static Job ProcurementJob(string map,JsonElement args) {
        string shop=AgentToolRegistry.Text(args,"shop");
        return new("procure",map,Destination:shop,Mode:shop,Count:AgentToolRegistry.Number(args,"count"),
            Param:AgentToolRegistry.Number(args,"max_unit_price"),Item:AgentToolRegistry.Text(args,"item"));
    }

    private Job? ResolveFestivalCall(string mode,List<Job> options,string currentMap) {
        if(!perms.AllowFestival)return null;
        if(mode=="traditional") {
            if(TodayFestivalLocation() is not {} loc)return null;
            return currentMap==loc?new Job("festival",currentMap):new Job("travel",currentMap,Destination:loc,Mode:"festival_entry");
        }
        if(mode is "desert" or "desert_willy")return !IsDesertMap(currentMap)
            ?options.FirstOrDefault(o=>o.Kind=="transport"&&o.Mode=="desert")
            :new Job("festival_visit",currentMap,Destination:"DesertFestival",Mode:mode);
        string dest=mode switch{"night_market"=>"BeachNightMarket","trout"=>"Forest","squid"=>"Beach",_=>""};
        return dest.Length>0?new Job("festival_visit",currentMap,Destination:dest,Mode:mode):null;
    }

    private Job? ResolveFarmWork(string skill,string requestedMap,int batchSize,List<Job> options,string currentMap) {
        if(IsDesertMap(requestedMap)) {
            if(!IsDesertMap(currentMap))return options.FirstOrDefault(o=>o.Kind=="transport"&&o.Mode=="desert");
            requestedMap=currentMap;
        }
        if(IsIslandMap(requestedMap)&&!IsIslandMap(currentMap))return options.FirstOrDefault(o=>o.Kind=="transport"&&o.Mode=="island");
        if(!string.IsNullOrEmpty(requestedMap)&&requestedMap!=currentMap&&LocationAllowed(requestedMap))
            return new Job("travel",currentMap,Destination:requestedMap,Mode:skill=="forage"?"forage":"");
        var match=options.FirstOrDefault(o=>o.Kind==skill||skill=="clear_light"&&o.Kind is "clear_dead" or "clear_twig" or "clear_stone" or "clear_tree");
        if(match==null)return null;
        if(match.Batch is {Length:>0}&&batchSize<match.Batch.Length)
            return match with{Batch=match.Batch.Take(batchSize).ToArray()};
        return match;
    }

    private void ForgetThought() {
        if(thought is {} active&&!active.Reply.IsCompleted)drainingTasks.Add(active.Reply);
        thought=null;modelCancellation?.Cancel();modelCancellation?.Dispose();modelCancellation=null;
    }
}
