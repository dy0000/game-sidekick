using System.Text.Json;
using System.Text.Json.Nodes;
namespace Together;

// One explicit contract for observation capture, stale-read handling and discovery.
public static class ObservationContract {
    public static readonly HashSet<string> ReadTools=new(StringComparer.Ordinal){"tools.lookup","farm.tools","beach.read","family.read","agent.status","usage.read","farm.business_status","shop.sources","services.read","progress.dependencies","capabilities.read","memory.search","memory.evidence","map.scan","shop.read","crab_pots.read","fishing.options","transport.read","orchard.read","mastery.read","island.walnuts","volcano.read","island.upgrades","forge.read","arcade.read","joja.read","inventory.read","inventory.capacity","world.read","map.read","farm.economy_status","perfection.read","progress.catalog","plan.read","day.read","progress.read","progress.roadmap","knowledge.search","knowledge.get","goal.requirements","menu.read","action.status","query.read","context.read","quest_board.read","order_donations.read","equipment.read","animals.read","animal_shop.read","construction.read","orders.read"};
    public static bool IsRead(string tool)=>tool is "festival.read" or "machines.read" or "buildings.read" or "gates.read" or "furniture.read" or "tailoring.read" or "appearance.read" or "shrines.read" or "island.puzzles"||ReadTools.Contains(tool);
    public static bool IsRead(string tool,JsonElement args)=>IsRead(tool)||tool=="farm.business"&&args.ValueKind==JsonValueKind.Object&&!args.EnumerateObject().Any()||tool=="farm.production"&&(!args.TryGetProperty("action",out var action)||action.GetString() is "read" or "uses" or "coverage");
    internal static bool IsBundleCatalog(JsonElement value)=>value.ValueKind==JsonValueKind.Object&&value.TryGetProperty("goals",out var rows)&&rows.ValueKind==JsonValueKind.Array&&rows.GetArrayLength()>0&&rows.EnumerateArray().All(r=>r.TryGetProperty("kind",out var kind)&&kind.GetString()=="bundle");
    public static object BundleCollectionRequirements(int required,int completed,IEnumerable<Requirement> needs) {
        var candidates=needs.ToArray();int remaining=Math.Max(0,required-completed);
        int ready=Math.Min(remaining,candidates.Count(n=>n.Missing==0));
        int collect=Math.Max(0,remaining-ready);
        return new{RequiredSlots=required,CompletedSlots=completed,ReadySlots=ready,SlotsToCollect=collect,
            Missing=collect==0?Array.Empty<Requirement>():candidates.Where(n=>n.Missing>0).ToArray()};
    }
    private static JsonElement BundleCatalogObservation(JsonElement value) {
        var view=new JsonObject();
        foreach(string key in new[]{"schema_version","day","save_id","total","offset","missing_only"})if(value.TryGetProperty(key,out var field))view[key]=JsonNode.Parse(field.GetRawText());
        var rows=new JsonArray();view["goals"]=rows;
        foreach(var source in value.GetProperty("goals").EnumerateArray()) {
            var row=new JsonObject();
            foreach(string key in new[]{"id","title","kind","completed","dependencies","detail"})if(source.TryGetProperty(key,out var field))row[key]=JsonNode.Parse(field.GetRawText());
            if(source.TryGetProperty("requirements",out var needs)) {
                var requirements=new JsonObject();
                foreach(string key in new[]{"RequiredSlots","CompletedSlots","ReadySlots","SlotsToCollect"})if(needs.TryGetProperty(key,out var field))requirements[key]=JsonNode.Parse(field.GetRawText());
                if(needs.TryGetProperty("Missing",out var missing))requirements["Missing"]=JsonSerializer.SerializeToNode(missing.EnumerateArray().Select(item=>item.EnumerateObject().Where(p=>p.Name is "Name" or "Item" or "Count" or "Quality" or "Owned" or "Missing").ToDictionary(p=>p.Name,p=>p.Value.Clone())));
                row["requirements"]=requirements;
            }
            if(ContextBudget.Estimate(row.ToJsonString(AgentJson.Options))>1200) {
                row.Remove("requirements");row["requires_detail"]=true;
                row["read"]=JsonSerializer.SerializeToNode(new{tool="progress.dependencies",args=new{id=source.GetProperty("id").GetString()}});
            }
            rows.Add(row);
            if(rows.Count>1&&ContextBudget.Estimate(view.ToJsonString(AgentJson.Options))>1500){rows.RemoveAt(rows.Count-1);break;}
        }
        int offset=value.TryGetProperty("offset",out var start)?start.GetInt32():0,total=value.TryGetProperty("total",out var count)?count.GetInt32():value.GetProperty("goals").GetArrayLength();
        view["next_offset"]=offset+rows.Count<total?JsonValue.Create(offset+rows.Count):null;
        view["full_receipt_available"]=true;
        view["note"]="默认只看未完成包和库存不足项。ReadySlots已备齐只待集中提交，不再采集；SlotsToCollect是还需补的种类数，Missing含可选项，不要求全部收齐。Count/Quality一起读取；已备齐不等于已献祭。仅首次规划/换季集中看，勿因拾取、收获或换日重查；整理物资/出发献祭时才核对相关包。next_offset仅用于必要续页。";
        return JsonSerializer.SerializeToElement(view);
    }
    public static JsonElement Observation(JsonElement value,string kind,string tool="") {
        if(value.ValueKind!=JsonValueKind.Object)return Summary(value);
        // query.read has already applied its row/token budget. Summarizing it
        // again would hide the very quantities and qualities being requested.
        if(tool=="query.read")return value.Clone();
        if(tool=="progress.catalog"&&IsBundleCatalog(value))return BundleCatalogObservation(value);
        // These small native records answer the next equipment/upgrade action.
        // The generic depth-limited summary hides their attributes and makes the
        // model page individual scalar leaves instead of acting on whole records.
        if(tool=="farm.tools")return value.Clone();
        if(tool=="machines.read"&&value.TryGetProperty("machines",out var machines)) {
            JsonElement View(int take,int rules)=>JsonSerializer.SerializeToElement(new{location=value.GetProperty("location"),machines=machines.EnumerateArray().Take(take).Select(m=>new{
                x=m.GetProperty("x"),y=m.GetProperty("y"),item=m.GetProperty("item"),ready=m.GetProperty("ready"),minutes=m.GetProperty("minutes"),held=m.TryGetProperty("held",out var held)?held:(JsonElement?)null,
                additional_consumed=m.GetProperty("additional_consumed"),output_rules=m.GetProperty("output_rules").EnumerateArray().Take(rules).ToArray(),rules_total=m.GetProperty("output_rules").GetArrayLength()
            }).ToArray(),total=machines.GetArrayLength(),full_receipt_available=true,read_via="query.read with result_id for omitted machines/rules"},AgentJson.Options);
            // Prefer complete rules for a machine over duplicating the first
            // rule across many identical machines. All coordinates stay paged.
            for(int rules=8;rules>=1;rules/=2)for(int take=8;take>=1;take/=2) {
                var view=View(take,rules);if(ContextBudget.Estimate(view.GetRawText())<=1800)return view;
            }
            return View(1,0);
        }
        if(tool=="equipment.read") {
            var equipment=new JsonObject();
            foreach(string key in new[]{"slots","wearable_inventory"})if(value.TryGetProperty(key,out var field))equipment[key]=JsonNode.Parse(field.GetRawText());
            equipment["other_inventory_available"]="inventory.read; full receipt via query.read";
            return JsonSerializer.SerializeToElement(equipment);
        }
        if(value.TryGetProperty("Facts",out var facts)&&facts.ValueKind==JsonValueKind.Array)return KnowledgeObservation(value,facts);
        var core=new JsonObject();
        if(value.TryGetProperty("festival_calendar",out var calendar)) {
            core["festival_calendar"]=JsonNode.Parse(calendar.GetRawText());
            if(value.TryGetProperty("traditional",out var traditional))core["traditional"]=JsonNode.Parse(traditional.GetRawText());
            if(value.TryGetProperty("passive",out var passive)&&passive.ValueKind==JsonValueKind.Array)
                core["passive_today"]=JsonSerializer.SerializeToNode(passive.EnumerateArray().Where(p=>p.TryGetProperty("today",out var today)&&today.ValueKind==JsonValueKind.True).ToArray());
            return JsonSerializer.SerializeToElement(core);
        }
        if(kind=="outcome") {
            foreach(string key in new[]{"status","task_id","command_id","intent_id","actor","executed","requested","completed","remaining","gained","deposited","refills","stop_reason","resume_policy","error","reason","subject","opens","closes","deadline","cancellation_requested_by"})
                if(value.TryGetProperty(key,out var v))core[key]=JsonNode.Parse(Summary(v,160).GetRawText());
            core["full_receipt_available"]=true;
            return JsonSerializer.SerializeToElement(core);
        }
        if((kind=="quote"||tool=="shop.read")&&value.TryGetProperty("seed_decision",out var decision)&&decision.TryGetProperty("candidates",out var seedRows)&&seedRows.GetArrayLength()>0) {
            foreach(string key in new[]{"shop","location","currency"})if(value.TryGetProperty(key,out var v))core[key]=JsonNode.Parse(v.GetRawText());
            var seeds=new JsonObject();
            foreach(string key in new[]{"quote_token","budget","keep_gold","fastest_available","algorithm_recommendation","next"})if(decision.TryGetProperty(key,out var v))seeds[key]=JsonNode.Parse(v.GetRawText());
            if(decision.TryGetProperty("candidates",out var rows)){seeds["candidates"]=JsonSerializer.SerializeToNode(rows.EnumerateArray().Take(3).ToArray());seeds["candidate_total"]=rows.GetArrayLength();}
            core["seed_decision"]=seeds;core["validity"]="observed_at_receipt_time; recheck_before_purchase";
            return Summary(JsonSerializer.SerializeToElement(core),1300);
        }
        if((kind=="quote"||tool=="shop.read")&&value.TryGetProperty("stock",out var stock)&&stock.ValueKind==JsonValueKind.Array) {
            foreach(string key in new[]{"shop","location","currency","money","balance","held","offset","total","note"})if(value.TryGetProperty(key,out var v))core[key]=JsonNode.Parse(v.GetRawText());
            core["stock"]=JsonSerializer.SerializeToNode(stock.EnumerateArray().Take(8).ToArray());
            int offset=value.TryGetProperty("offset",out var from)?from.GetInt32():0;
            int total=value.TryGetProperty("total",out var all)?all.GetInt32():stock.GetArrayLength();
            core["next_offset"]=offset+Math.Min(8,stock.GetArrayLength())<total?JsonValue.Create(offset+Math.Min(8,stock.GetArrayLength())):null;
            return JsonSerializer.SerializeToElement(core);
        }
        return Summary(value);
    }
    private static JsonElement KnowledgeObservation(JsonElement packet,JsonElement facts) {
        var view=new JsonObject();
        foreach(string key in new[]{"Query","Observed","Status"})if(packet.TryGetProperty(key,out var field))view[key]=JsonNode.Parse(field.GetRawText());
        var rows=new JsonArray();view["Facts"]=rows;
        // Dates and native entry conditions answer the calendar question first;
        // descriptions, birthdays and crop estimates must not bury those facts.
        int Rank(JsonElement f) {
            string text=f.TryGetProperty("Value",out var v)?v.GetString()??"":"";
            return text.StartsWith("节日：")||text.StartsWith("活动：")?0:text.StartsWith("今天：")?1:2;
        }
        foreach(var fact in facts.EnumerateArray().OrderBy(Rank)) {
            var row=JsonNode.Parse(fact.GetRawText())!;rows.Add(row);
            if(ContextBudget.Estimate(view.ToJsonString(AgentJson.Options))>570){rows.RemoveAt(rows.Count-1);continue;}
        }
        view["facts_total"]=facts.GetArrayLength();view["facts_omitted"]=facts.GetArrayLength()-rows.Count;
        if(rows.Count<facts.GetArrayLength())view["read_via"]="query.read with result_id; complete fact rows";
        return JsonSerializer.SerializeToElement(view);
    }
    private static readonly string[] Important={"status","state","error","stop_reason","reason","disposition","resume_policy","executed","completed","requested","remaining","gained","deposited","refills","task_id","command_id","intent_id","id","result_id","tool","actor","day","time","observed_day","observed_time","quote_token","cash","budget","keep_gold","seed_decision","items","options","recent_results","tasks","today_day","previous_day","daily_activity"};
    public static JsonElement Summary(JsonElement value,int budget=700) {
        if(value.ValueKind is JsonValueKind.Undefined)return JsonSerializer.SerializeToElement(new{});
        if(ContextBudget.Estimate(value.GetRawText())<=budget)return value.Clone();
        JsonNode? Copy(JsonElement v,int depth,int take) {
            if(v.ValueKind==JsonValueKind.Object) {
                var o=new JsonObject();var properties=v.EnumerateObject().OrderBy(p=>{int n=Array.IndexOf(Important,p.Name);return n<0?100:n;}).ToArray();
                foreach(var p in properties.Take(take))o[p.Name]=depth>0?Copy(p.Value,depth-1,take):p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array?JsonSerializer.SerializeToNode(new{omitted=true}):Copy(p.Value,0,take);
                if(properties.Length>take)o["fields_omitted"]=properties.Length-take;return o;
            }
            if(v.ValueKind==JsonValueKind.Array){var a=new JsonArray();foreach(var item in v.EnumerateArray().Take(take))a.Add(Copy(item,Math.Max(0,depth-1),take));return new JsonObject{["items"]=a,["total"]=v.GetArrayLength(),["summary"]=true};}
            if(v.ValueKind==JsonValueKind.String&&v.GetString() is {} text&&text.Length>160)return JsonSerializer.SerializeToNode(new{preview=text[..(char.IsHighSurrogate(text[159])?159:160)],characters=text.Length,omitted=true});
            return JsonNode.Parse(v.GetRawText());
        }
        for(int take=8;take>=1;take/=2) {
            var summary=Copy(value,2,take);string json=summary!.ToJsonString(AgentJson.Options);
            if(ContextBudget.Estimate(json)<=budget)return JsonSerializer.Deserialize<JsonElement>(json);
        }
        return JsonSerializer.SerializeToElement(new{omitted=true,note="内容已归档；按result_id或context.read补读，省略不代表不存在"});
    }
}
