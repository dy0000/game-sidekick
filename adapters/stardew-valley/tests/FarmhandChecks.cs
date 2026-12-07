using System.Text;
using System.Text.Json;
using Together;

internal static class FarmhandChecks {
    internal static void Run(Action<bool,string> check) {
        CheckChallengeBlueprint(check);
        // 1. Session role routing
        check(CoopRoleRouter.Resolve(true,false,false,true,"auto",false)==CoopSessionRole.SinglePlayer,"coop role: single-player save routes to SinglePlayer");
        check(CoopRoleRouter.Resolve(true,true,false,true,"auto",false)==CoopSessionRole.CoopHost,"coop role: multiplayer host routes to CoopHost");
        check(CoopRoleRouter.Resolve(true,true,false,false,"auto",false)==CoopSessionRole.CoopFarmhand,"coop role: remote client routes to CoopFarmhand in auto mode");
        check(CoopRoleRouter.Resolve(true,true,true,false,"auto",true)==CoopSessionRole.Disabled,"coop role: split-screen is always rejected");
        check(CoopRoleRouter.Resolve(true,true,false,false,"host_only",true)==CoopSessionRole.Disabled,"coop role: host_only blocks farmhand even if legacy flag set");
        check(CoopRoleRouter.Resolve(true,true,false,true,"off",false)==CoopSessionRole.Disabled,"coop role: off disables coop roles");

        // 2. Protocol v2 pack/unpack, version guard & sanitization
        var perms=new CoopPermissions();
        check(perms.AllowWater&&perms.AllowHarvest&&perms.AllowStorage&&perms.AllowFishing&&!perms.AllowShipping&&!perms.AllowMining,"coop permissions: safe tier defaults match design");
        check(perms.ApplyKey("shipping",true)&&perms.AllowShipping&&perms.ApplyKey("mining",true)&&perms.AllowMining&&!perms.ApplyKey("nonexistent",true),"coop permissions: ApplyKey updates valid keys and rejects unknown keys");
        var env=CoopProtocol.Pack("hello","sess123",7,new CoopHello("小禾","0.8.2","钓鱼搭子",true,perms,CoopProtocol.CapabilitiesFor(perms)));
        check(CoopProtocol.TryUnpack<CoopHello>(env,"hello",out var hello)&&hello!=null&&hello.Name=="小禾"&&hello.Capabilities.Contains("fishing"),"coop protocol v2: hello round-trips with capabilities");
        var badVer=env with{Version=99};
        check(!CoopProtocol.TryUnpack<CoopHello>(badVer,"hello",out _),"coop protocol v2: mismatched version is rejected");
        check(CoopProtocol.Plain("  [你好]\t世界\n ")== "你好世界","coop protocol: Plain strips control chars and brackets");
        check(CoopProtocol.Plain("早呀喵～「防风草」小麦记牢啦〜")=="早呀喵~“防风草”小麦记牢啦~","coop protocol: Plain maps tildes and corner brackets to glyphs the zh-CN fonts have");
        check(CoopProtocol.ChatGlyphs("记牢啦～\n这就去〜「走」")=="记牢啦~\n这就去~“走”","coop protocol: ChatGlyphs keeps layout and maps unsupported glyphs for bubbles and panels");
        check(CoopProtocol.ChatGlyphs("好哒ー♥❤️『麦田』♪♫♬★☆⭐✨☀️😊见")=="好哒—♡♡“麦田”见","coop protocol: ChatGlyphs maps hearts/long dash and drops stars, notes, sparkles and emoji the zh-CN fonts lack");

        // 3. Multi-AI tile claim table (soft-lock)
        var claims=new CoopTileClaimTable();
        long now=100000;
        claims.Acquire(101,"Farm",new[]{(5,5),(5,6)},now+15000);
        check(claims.IsClaimedByOther(202,"Farm",5,5,now+1000),"coop claims: peer sees tile claimed by another AI");
        check(!claims.IsClaimedByOther(101,"Farm",5,5,now+1000),"coop claims: owner does not block itself");
        check(!claims.IsClaimedByOther(202,"Farm",5,5,now+16000),"coop claims: expired soft-lock releases automatically");
        claims.Acquire(101,"Farm",new[]{(8,8)},now+50000);
        claims.ReleasePlayer(101);
        check(!claims.IsClaimedByOther(202,"Farm",8,8,now+1000),"coop claims: ReleasePlayer clears all tiles on disconnect");

        // 4. Decision basis immunity to host noise
        var b1=new CoopDecisionBasis(10,"Farm",false,false,false,false,perms.Fingerprint(),"照料农场","","water,harvest");
        var b2=new CoopDecisionBasis(10,"Farm",false,false,false,false,perms.Fingerprint(),"照料农场","","water,harvest");
        var b3=b1 with{Directive="去海边钓鱼"};
        check(b1.Matches(b2),"coop decision basis: stable across unchanged semantic state (host noise excluded)");
        check(!b1.Matches(b3),"coop decision basis: invalidates immediately when host directive changes");

        // 5. Batch clustering
        var batch=CoopCluster.SelectBatch((0,0),new[]{(10,10),(1,0),(2,0),(1,1),(9,9)},3);
        check(batch.Count==3&&batch[0]==(1,0)&&(batch[1]==(2,0)||batch[1]==(1,1)),"coop cluster: greedy nearest-neighbor picks compact local batch");

        // 6. Overnight & curfew policy
        check(!CoopOvernightPolicy.ShouldStartReturning(2100,false,2200),"coop overnight: does not return early before curfew when host awake");
        check(CoopOvernightPolicy.ShouldStartReturning(2200,false,2200),"coop overnight: starts returning at configured curfew");
        check(CoopOvernightPolicy.ShouldStartReturning(1400,true,2200),"coop overnight: returns immediately when any human is sleeping");
        check(!CoopOvernightPolicy.ShouldCommitSleep(false,2300),"coop overnight: waits for host before safety bed time");
        check(CoopOvernightPolicy.ShouldCommitSleep(false,2520),"coop overnight: commits safety sleep at 01:20 AM to avoid 02:00 passout");
        check(CoopOvernightPolicy.ShouldAbortActivity("mine",2030,false,2200),"coop overnight: aborts mining at 20:30 safety threshold");
        check(!CoopOvernightPolicy.ShouldAbortActivity("volcano",2020,false,2200)&&CoopOvernightPolicy.ShouldAbortActivity("volcano",2030,false,2200),"coop overnight: stops volcano exploration at 20:30");
        check(!CoopOvernightPolicy.ShouldAbortActivity("volcano_leave",2300,true,2200)&&!CoopOvernightPolicy.ShouldAbortActivity("mine_leave",2300,true,2200),"coop overnight: dungeon exits continue past curfew while the host sleeps");
        check(CoopOvernightPolicy.ShouldAbortActivity("fish",2100,false,2200),"coop overnight: aborts fishing at 21:00 safety threshold");
        check(!CoopOvernightPolicy.ShouldAbortActivity("sleep",1400,true,2200),"coop overnight: never aborts active sleep when host is sleeping");
        check(!CoopOvernightPolicy.ShouldAbortActivity("travel_home",1400,true,2200),"coop overnight: never aborts active travel_home when host is sleeping");
        var profMap=new Dictionary<string,int>{["0:5"]=1};
        check(CoopOvernightPolicy.SelectProfession(0,5,new[]{0,1},profMap,false)==null,"coop overnight: profession auto-pick blocked when AllowAutoProfession=false");
        check(CoopOvernightPolicy.SelectProfession(0,5,new[]{0,1},profMap,true)==1,"coop overnight: profession auto-pick selects configured valid choice");

        // 7. Native tool catalog permission gating & argument validation
        var restricted=new CoopPermissions{AllowHarvest=false,AllowShipping=false,AllowFishing=false,AllowMining=false,AllowGreenhouse=false};
        var builtTools=JsonSerializer.SerializeToUtf8Bytes(CoopToolCatalog.BuildTools(restricted));
        check(builtTools.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(CoopToolCatalog.BuildTools(restricted))),
            "coop tools: repeated calls with the same permissions produce identical JSON");
        var builtJson=Encoding.UTF8.GetString(builtTools);
        check(!builtJson.Contains("coop.ship_items")&&!builtJson.Contains("coop.fish")&&!builtJson.Contains("coop.mine"),"coop tools: unauthorized tools are omitted from model schema");
        check(CoopHostDirector.AvailableHostTools(shipSurplus:true).SequenceEqual(new[]{"host.ship_surplus"})&&
            CoopHostDirector.AvailableHostTools(shipAndDonate:true).SequenceEqual(new[]{"host.ship_and_donate"})&&
            CoopHostDirector.AvailableHostTools(shipAndDonate:true,shipSurplus:true).ToHashSet().SetEquals(new[]{"host.ship_surplus","host.ship_and_donate"}),
            "host tools: surplus shipping and donation or processing are independently available");
        var storageOnly=new CoopPermissions{AllowStorage=true,AllowMining=false};
        var miningOnly=new CoopPermissions{AllowStorage=false,AllowMining=true};
        var noArgs=JsonSerializer.SerializeToElement(new{});
        foreach(string kind in new[]{"bundle_donate","order_donate","volcano"}) {
            var (allowed,blocked)=kind=="volcano"?(miningOnly,storageOnly):(storageOnly,miningOnly);
            check(CoopToolCatalog.ValidateCall("coop."+kind,noArgs,allowed).Ok&&!CoopToolCatalog.ValidateCall("coop."+kind,noArgs,blocked).Ok,$"coop tools: {kind} requires its permission");
            check(CoopPermissionGuard.AllowsJob(allowed,kind,null,null)&&!CoopPermissionGuard.AllowsJob(blocked,kind,null,null),$"coop perm guard: {kind} requires its permission");
        }
        check(CoopPermissionGuard.AllowsJob(storageOnly,"volcano_leave","VolcanoDungeon1",null),"coop perm guard: volcano exit stays permitted after mining revocation");
        check(!CoopToolCatalog.ValidateCall("coop.farm_work",JsonSerializer.SerializeToElement(new{skill="harvest"}),restricted).Ok,"coop tools: unauthorized harvest call is rejected even if hallucinated");
        check(!CoopToolCatalog.ValidateCall("coop.farm_work",JsonSerializer.SerializeToElement(new{skill="water",map="Greenhouse"}),restricted).Ok,"coop tools: Greenhouse call rejected when AllowGreenhouse=false");
        check(CoopToolCatalog.ValidateCall("coop.farm_work",JsonSerializer.SerializeToElement(new{skill="water",map="Farm",batch_size=8}),restricted).Ok,"coop tools: authorized batch water call passes validation");
        check(!CoopToolCatalog.ValidateCall("coop.farm_work",JsonSerializer.SerializeToElement(new{skill="water",batch_size=50}),restricted).Ok,"coop tools: excessive batch_size rejected");
        var desertPerms=new CoopPermissions{AllowFishing=true,AllowForage=true};
        check(CoopToolCatalog.ValidateCall("coop.fish",JsonSerializer.SerializeToElement(new{location="Desert"}),desertPerms).Ok,"coop tools: Desert fishing passes validation");
        check(CoopToolCatalog.ValidateCall("coop.farm_work",JsonSerializer.SerializeToElement(new{skill="forage",map="Desert"}),desertPerms).Ok,"coop tools: Desert forage passes validation");
        foreach(string location in new[]{"IslandSouth","IslandWest"})
            check(CoopToolCatalog.ValidateCall("coop.fish",JsonSerializer.SerializeToElement(new{location}),desertPerms).Ok,$"coop tools: {location} fishing passes validation");
        check(CoopToolCatalog.ValidateCall("coop.farm_work",JsonSerializer.SerializeToElement(new{skill="water",map="IslandWest"}),restricted).Ok,"coop tools: IslandWest watering passes validation");

        // 7b. M4.2 festival & M4.3 budget-capped spending policies
        check(!CoopToolCatalog.ValidateCall("coop.festival",JsonSerializer.SerializeToElement(new{mode="traditional"}),restricted).Ok,"coop festival: blocked when AllowFestival=false");
        check(!CoopToolCatalog.ValidateCall("coop.procure",JsonSerializer.SerializeToElement(new{shop="SeedShop",item="(O)472",count=5,max_unit_price=20}),restricted).Ok,"coop spend: blocked when AllowSpending=false");
        var spendPerms=new CoopPermissions{AllowFestival=true,AllowSpending=true,DailyGoldLimit=500};
        var spendTools=JsonSerializer.Serialize(CoopToolCatalog.BuildTools(spendPerms));
        check(!JsonSerializer.Serialize(CoopToolCatalog.BuildTools(new(){AllowSpending=true,DailyGoldLimit=0})).Contains("coop.procure")&&
            spendTools.Contains("coop.procure")&&spendTools==JsonSerializer.Serialize(CoopToolCatalog.BuildTools(new(){
                AllowFestival=true,AllowSpending=true,DailyGoldLimit=937
            })),"coop tools: procurement requires a positive budget and its schema does not include the current limit");
        check(CoopToolCatalog.ValidateCall("coop.festival",JsonSerializer.SerializeToElement(new{mode="night_market"}),spendPerms).Ok,"coop festival: night_market allowed when AllowFestival=true");
        foreach(string mode in new[]{"desert","desert_willy"})
            check(CoopToolCatalog.ValidateCall("coop.festival",JsonSerializer.SerializeToElement(new{mode}),spendPerms).Ok,$"coop festival: {mode} allowed when AllowFestival=true");
        check(CoopToolCatalog.ValidateCall("coop.procure",JsonSerializer.SerializeToElement(new{shop="SeedShop",item="(O)472",count=10,max_unit_price=20}),spendPerms).Ok,"coop spend: procurement within DailyGoldLimit passes validation");
        check(!CoopToolCatalog.ValidateCall("coop.procure",JsonSerializer.SerializeToElement(new{shop="SeedShop",item="(O)472",count=20,max_unit_price=50}),spendPerms).Ok,"coop spend: procurement exceeding DailyGoldLimit rejected");
        var sOk=CoopSpendPolicy.Evaluate(spendPerms,200,250,1000,false);
        check(sOk.Ok&&sOk.Budget==250&&sOk.KeepGold==750,"coop spend policy: shared wallet preserves keep_gold above approved budget");
        var sOver=CoopSpendPolicy.Evaluate(spendPerms,400,200,5000,false);
        check(!sOver.Ok&&sOver.Reason=="daily_gold_limit_exceeded","coop spend policy: rejects when spentToday+cost exceeds DailyGoldLimit");
        var sLow=CoopSpendPolicy.Evaluate(spendPerms,0,300,150,true);
        check(!sLow.Ok&&sLow.Reason=="farmhand_wallet_insufficient","coop spend policy: separate wallet reports farmhand_wallet_insufficient");

        // 7c. Mine floor policy & host work zones & promise auto-resolution
        check(CoopMinePolicy.ChooseFloorStep(30,100,1400,6,true,false,true,true,true)=="leave","coop mine policy: leaves immediately on low health");
        check(CoopMinePolicy.ChooseFloorStep(90,100,2030,6,false,true,true,true,true)=="leave","coop mine policy: leaves at 20:30 safety threshold");
        check(CoopMinePolicy.ChooseFloorStep(90,100,1400,1,false,false,true,true,true)=="leave","coop mine policy: leaves when bag nearly full");
        check(CoopMinePolicy.ChooseFloorStep(90,100,1400,6,true,true,true,true,true)=="combat","coop mine policy: prioritizes combat over descend/nodes");
        check(CoopMinePolicy.ChooseFloorStep(90,100,1400,6,false,true,true,true,true)=="descend","coop mine policy: descends uncovered ladder when safe");
        check(CoopMinePolicy.ChooseFloorStep(90,100,1400,6,false,false,true,true,true)=="mine_nodes","coop mine policy: mines ore/stone nodes when no ladder yet");
        var zones=new[]{new CoopZone("Farm",10,10,13,13)};
        check(CoopZonePolicy.AllowedInZones(zones,"Farm",15,15)&&!CoopZonePolicy.AllowedInZones(zones,"Farm",30,30),"coop zone: restricts Farm tiles to host-assigned zone");
        check(CoopZonePolicy.AllowedInZones(zones,"Greenhouse",5,5),"coop zone: Farm zone does not block Greenhouse");
        check(CoopZonePolicy.AllowedInZones(Array.Empty<CoopZone>(),"Farm",30,30),"coop zone: empty zone list allows entire Farm");
        var ackEnv=CoopProtocol.Pack("hello_ack","host",1,new CoopHelloAck("房主","0.8.2",spendPerms,Array.Empty<CoopChestRef>(),"",false,zones));
        check(CoopProtocol.TryUnpack<CoopHelloAck>(ackEnv,"hello_ack",out var ackOut)&&ackOut?.WorkZones?.Length==1&&ackOut.WorkZones[0].X==10,"coop protocol v2: hello_ack round-trips WorkZones");

        // 8. FarmhandMemory (tiered retention, promises, persistence & corrupted recovery)
        string dir=Path.Combine(Path.GetTempPath(),"together-farmhand-check-"+Guid.NewGuid().ToString("N"));
        try {
            string memPath=Path.Combine(dir,"mem.json");
            var mem=new FarmhandMemory(memPath);
            check(mem.Durable,"coop memory: durable file-backed journal initializes");
            for(int i=0;i<105;i++)mem.Note(1,"find",$"在森林采到了野生浆果{i}。","野生浆果");
            mem.Note(1,"preference","上午先照料作物再出门钓鱼");
            mem.NotePromise(1,"明天帮我先浇温室里的草莓","温室");
            mem.Note(1,"work_summary","第1天完成了：浇水18格、钓鱼3条。");
            var reloaded=new FarmhandMemory(memPath);
            check(reloaded.Recall("有什么偏好",2).Any(e=>e.Kind=="preference"&&e.Text.Contains("照料作物")),"coop memory: 105 finds never evict preferences");
            check(reloaded.OpenPromises(2).Length==1,"coop memory: open promise persists across reload");
            check(reloaded.Recall("昨天干了什么",2).Any(e=>e.Kind=="work_summary"&&e.Text.Contains("浇水18格")),"coop memory: work_summary recalled when host asks about yesterday");
            check(reloaded.ResolvePromise("温室")&&reloaded.OpenPromises(2).Length==0,"coop memory: resolving promise removes it from open list");
            reloaded.NotePromise(2,"明天帮我去海边钓鱼","钓鱼");
            check(!reloaded.TryResolveMatchingPromise(2,"钓鱼","海边")&&reloaded.TryResolveMatchingPromise(3,"钓鱼","海边"),"coop memory: tomorrow's task cannot be completed today");
            reloaded.Note(13,"milestone","复活节买到了草莓种子。","egg-festival:1");
            for(int d=99;d<=112;d++)reloaded.Note(d,"work_summary","收工前完成浇水。");
            var yearEnd=new FarmhandMemory(memPath);
            check(yearEnd.RecentSummaries(112,30).Length==14&&yearEnd.Recall("今年草莓种得怎么样？",112).Any(e=>e.Kind=="milestone")&&
                yearEnd.Recall("彩虹真好看",112).Length==0&&yearEnd.Recall("浇水",112).Length==3,
                "coop memory: milestones survive summary turnover and recall stays relevant and small");
            // Corrupt JSON recovery
            string badPath=Path.Combine(dir,"bad.json");
            File.WriteAllText(badPath,"{not valid json");
            var recovered=new FarmhandMemory(badPath);
            check(!recovered.Durable&&recovered.Recall("什么偏好",2).Length==0,"coop memory: corrupted file degrades cleanly without throwing");

            // 9. Prompt prefix stability & markdown fence stripping & cache telemetry
            var p1=FarmhandPrompt.ProfilePrefix(Profile.Preset("钓鱼搭子"));
            var p2=FarmhandPrompt.ProfilePrefix(Profile.Preset("钓鱼搭子"));
            check(p1==p2&&p1.Length>20,"coop prompt: ProfilePrefix is byte-for-byte stable for prompt caching");
            check(FarmhandPlanner.StripFences("```json\n{\"reply\":\"好呀\"}\n```")=="{\"reply\":\"好呀\"}","coop planner: StripFences extracts JSON inside markdown code blocks");
            using var usageDoc=JsonDocument.Parse("{\"usage\":{\"prompt_tokens\":600,\"prompt_tokens_details\":{\"cached_tokens\":420}}}");
            var (inp,hit)=FarmhandPlanner.ReadCache(usageDoc.RootElement);
            check(inp==600&&hit==420,"coop planner: ReadCache parses OpenAI cached_tokens field");

            // 10. Farmhand budget snapshot
            string budgetPath=Path.Combine(dir,"usage.json");
            var budget=ModelRequestBudget.ForFarmhand(budgetPath,40000,24);
            var snap=budget.ReadSnapshot();
            check(snap.Requests==0&&snap.Limit==24&&snap.Remaining==40000,"coop budget: ForFarmhand snapshot reports initial call and token limits");
            ModelBudgetChecks.CheckUnlimitedFarmhand(Path.Combine(dir,"unlimited-usage.json"),check);

            // 11. CoopBridge/v1 EventRing cursor & bounded capacity
            var ring=new CoopEventRing(capacity:16);
            for(int i=1;i<=20;i++)ring.Push("milestone","100","CoopHelper",$"day-{i}",new Dictionary<string,object?>{["day"]=i});
            var (cur1,evs1)=ring.ReadAfter(0,50);
            check(evs1.Length==16&&evs1[0].Seq==5&&cur1==20,"coop bridge v1: EventRing bounds capacity and preserves monotonic seq");
            var (cur2,evs2)=ring.ReadAfter(18,50);
            check(evs2.Length==2&&evs2[0].Seq==19&&cur2==20,"coop bridge v1: EventRing incremental cursor returns only newer events");
            var (cur3,evs3)=ring.ReadAfter(20,50);
            check(evs3.Length==0&&cur3==20,"coop bridge v1: EventRing empty tail preserves cursor");

            // 12. CoopBridge/v1 contract and session receipt history
            var book=new CoopReceiptBook();
            var rFirst=book.Record(new CoopCommandReceipt("coop-bridge/v1","cmd-1","sess-a","committed",null,"pause","100","ord-1","pause_sent",1000));
            var rDup=book.Record(new CoopCommandReceipt("coop-bridge/v1","cmd-1","sess-a","rejected","dup","pause","100",null,"should_not_overwrite",2000));
            check(rDup.CommandStatus=="committed"&&rDup.OrderId=="ord-1","coop bridge v1: ReceiptBook preserves first receipt idempotently");
            check(book.TryGet("sess-a","cmd-1",out var got)&&got!.Detail=="pause_sent","coop bridge v1: ReceiptBook TryGet retrieves stored receipt");
            check(!book.TryGet("sess-b","cmd-1",out _),"coop bridge v1: new session cannot see old receipts");
            var rNewSession=book.Record(rFirst with{SessionId="sess-b",CommandStatus="accepted",OrderId="ord-b-1"});
            check(rNewSession.SessionId=="sess-b"&&rNewSession.CommandStatus=="accepted","coop bridge v1: command IDs can be reused in new sessions");
            book.ApplyOrderAck("ord-b-1",false,"guest_not_ready","paused",2100);
            check(book.TryGet("sess-b","cmd-1",out var after)&&after!.RejectionCode=="guest_not_ready"&&
                book.TryGet("sess-a","cmd-1",out var old)&&old!.CommandStatus=="committed","coop bridge v1: order ACK only updates its own session");

            check(CoopBridgeContract.ControlOps.OrderBy(op=>op,StringComparer.Ordinal).SequenceEqual(new[]{
                "advise","pause","resume","set_auto_summon","set_budget","set_goal","set_perms","set_play_along","summon"
            }),"coop bridge v1: capabilities advertise exactly the implemented ops");
            using(var doc=JsonDocument.Parse(CoopBridgeContract.EncodeReceipt(rFirst with{PeerId=null,OrderId=null,Detail=""}))) {
                var receipt=doc.RootElement;
                check(!receipt.TryGetProperty("rejection_code",out _)&&!receipt.TryGetProperty("peer_id",out _)&&
                    !receipt.TryGetProperty("order_id",out _)&&!receipt.TryGetProperty("detail",out _)&&
                    receipt.GetProperty("command_id").GetString()=="cmd-1","coop bridge v1: receipt omits absent optional strings");
            }
            using(var doc=JsonDocument.Parse(CoopBridgeContract.EncodeUnknownReceipt("missing"))) {
                var receipt=doc.RootElement;
                check(receipt.EnumerateObject().Count()==3&&receipt.GetProperty("protocol").GetString()=="coop-bridge/v1"&&
                    receipt.GetProperty("command_id").GetString()=="missing"&&receipt.GetProperty("unknown").GetBoolean(),
                    "coop bridge v1: unknown receipt keeps the Studio response shape");
            }
            foreach(string json in new[]{"{}","{\"command_id\":\"\"}","{\"command_id\":null}","{\"command_id\":17}"}) {
                using var request=JsonDocument.Parse(json);
                bool rejected=false;
                try{CoopBridgeContract.RequireCommandId(request.RootElement);}
                catch(SidekickActionException e) when(e.Code=="command_id_required"){rejected=true;}
                check(rejected,"coop bridge v1: missing or invalid command_id rejected: "+json);
            }
            using(var request=JsonDocument.Parse("{\"command_id\":\"cmd-ok\"}"))
                check(CoopBridgeContract.RequireCommandId(request.RootElement)=="cmd-ok","coop bridge v1: explicit command_id is retained");

            // 13. CoopEventNotice preserves null CacheReadTokens (never fabricated as 0)
            var noticeEnv=CoopProtocol.Pack("event_notice","s1",9,new CoopEventNotice("usage","call","req-1","deepseek",500,null,1));
            check(CoopProtocol.TryUnpack<CoopEventNotice>(noticeEnv,"event_notice",out var unpackedNotice)&&unpackedNotice!.InputTokens==500&&unpackedNotice.CacheReadTokens==null,"coop bridge v1: usage event notice preserves null cache_read_tokens");

            // 14. Pluggable ISidekickMemory providers (none, local_json + Forget, hybrid offline fallback)
            ISidekickMemory nullMem=SidekickMemoryFactory.Create("none",null,"stardew:0:0:0",null);
            check(nullMem.ProviderId=="none"&&!nullMem.Durable&&!nullMem.Note(1,"preference","测试"),"coop memory plugin: none provider is stateless no-op");
            ISidekickMemory localMem=SidekickMemoryFactory.Create("local_json",Path.Combine(dir,"plug-local.json"),"stardew:1:2:3",null);
            localMem.Note(1,"preference","不要乱砍果树");
            check(localMem.ProviderId=="local_json"&&localMem.Recall("果树",1).Length==1,"coop memory plugin: local_json implements ISidekickMemory");
            check(localMem.Forget("果树")&&localMem.Recall("果树",1).Length==0,"coop memory plugin: Forget deletes matching entries cleanly");
            ISidekickMemory hybridMem=SidekickMemoryFactory.Create("hybrid",Path.Combine(dir,"plug-hybrid.json"),"stardew:1:2:3","http://127.0.0.1:1");
            check(hybridMem.ProviderId=="hybrid(local_json+http)"&&hybridMem.Durable,"coop memory plugin: hybrid factory composes local + http");
            hybridMem.Note(2,"preference","优先照料温室作物");
            check(hybridMem.Recall("温室",2).Length==1,"coop memory plugin: hybrid degrades gracefully to local when external HTTP endpoint is offline");

            // 15. Strict CoopPeerResolver (no silent fallback to wrong peer when ID/name missing or ambiguous)
            var twoPeers=new Dictionary<long,string>{{101,"小鲸A"},{202,"小鲸B"}};
            var resOkId=CoopPeerResolver.Resolve(twoPeers,"202","");
            check(resOkId.PeerId==202&&resOkId.RejectionCode==null,"coop peer resolver: matches exact peer_id");
            var resOkName=CoopPeerResolver.Resolve(twoPeers,"","小鲸A");
            check(resOkName.PeerId==101&&resOkName.RejectionCode==null,"coop peer resolver: matches exact peer_name");
            var sameNamePeers=new Dictionary<long,string>{{101,"Helper"},{202,"helper"}};
            check(CoopPeerResolver.Resolve(sameNamePeers,"","Helper")== (0L,"ambiguous_peer")&&
                CoopPeerResolver.Resolve(sameNamePeers,"202","Helper")== (202L,null),"coop peer resolver: duplicate names require an explicit peer_id");
            var resMissing=CoopPeerResolver.Resolve(twoPeers,"999","");
            check(resMissing.PeerId==0&&resMissing.RejectionCode=="peer_not_found","coop peer resolver: offline/wrong peer_id rejects with peer_not_found instead of falling back");
            var resBadName=CoopPeerResolver.Resolve(twoPeers,"","不存在的帮手");
            check(resBadName.PeerId==0&&resBadName.RejectionCode=="peer_not_found","coop peer resolver: wrong peer_name rejects with peer_not_found");
            var resAmbig=CoopPeerResolver.Resolve(twoPeers,"","");
            check(resAmbig.PeerId==0&&resAmbig.RejectionCode=="ambiguous_peer","coop peer resolver: unspecified target with multiple peers rejects with ambiguous_peer");
            var onePeer=new Dictionary<long,string>{{101,"小鲸A"}};
            var resSingle=CoopPeerResolver.Resolve(onePeer,"","");
            check(resSingle.PeerId==101&&resSingle.RejectionCode==null,"coop peer resolver: single online peer auto-selects when target omitted");

            // 16. Three-state receipt lifecycle: accepted -> committed / rejected via peer order_ack
            var rAcc=book.Record(new CoopCommandReceipt("coop-bridge/v1","cmd-acc-1","sess-a","accepted",null,"pause","101","ord-acc-1","pause_dispatched",3000));
            check(rAcc.CommandStatus=="accepted","coop bridge v1: host-forwarded command starts in accepted state");
            var rConf=book.ApplyOrderAck("ord-acc-1",true,"ok","paused",3100);
            check(rConf!=null&&rConf.CommandStatus=="committed"&&book.TryGet("sess-a","cmd-acc-1",out var gotConf)&&gotConf!.CommandStatus=="committed","coop bridge v1: peer order_ack promotes accepted receipt to committed");
            book.Record(new CoopCommandReceipt("coop-bridge/v1","cmd-acc-2","sess-a","accepted",null,"set_goal","101","ord-acc-2","goal_dispatched",3200));
            var rRej=book.ApplyOrderAck("ord-acc-2",false,"invalid_goal","running",3300);
            check(rRej!=null&&rRej.CommandStatus=="rejected"&&rRej.RejectionCode=="invalid_goal","coop bridge v1: negative peer order_ack transitions receipt to rejected with reason");

            check(book.Record(rAcc)==rConf,"coop bridge v1: replay returns the current receipt after ACK");
            for(int n=0;n<199;n++)book.Record(rFirst with{CommandId=$"later-{n}",OrderId=null});
            check(!book.TryGet("sess-a","cmd-acc-1",out _)&&book.ApplyOrderAck("ord-acc-1",true,null,null,3400)==null&&
                book.TryGet("sess-a","cmd-acc-2",out var retained)&&retained==rRej&&book.TryGet("sess-a","later-198",out _),
                "coop bridge v1: keeps the most recent 200 receipts and evicts old ACK bindings");
            book.BeginSession("sess-c");
            check(!book.TryGet("sess-a","cmd-acc-2",out _)&&book.ApplyOrderAck("ord-acc-2",true,null,null,3400)==null,
                "coop bridge v1: rotating the session drops receipts and their ACK bindings");

            // 17. Live permission revocation guard (active jobs & chest lock callbacks)
            var revPerms=new CoopPermissions{AllowStorage=false,AllowSpending=false,AllowMining=false,AllowHarvest=false,DailyGoldLimit=0};
            check(!CoopPermissionGuard.AllowsJob(revPerms,"deposit","Farm",null),"coop perm guard: revoking AllowStorage cancels active deposit job");
            check(!CoopPermissionGuard.AllowsJob(revPerms,"procure","SeedShop",null),"coop perm guard: revoking AllowSpending cancels active procure job");
            check(!CoopPermissionGuard.AllowsJob(revPerms,"mine_nodes","UndergroundMine1",null),"coop perm guard: revoking AllowMining cancels active mining job");
            check(CoopPermissionGuard.AllowsJob(revPerms,"mine_leave","UndergroundMine1",null),"coop perm guard: mine_leave stays permitted for safe exit after mining revocation");
            check(!CoopPermissionGuard.AllowsChest(revPerms,"Farm",10,10,new[]{new CoopChestRef("Farm",10,10)},true),"coop perm guard: chest transfer callback blocked when AllowStorage revoked");
            var tightPerms=new CoopPermissions{AllowSpending=true,DailyGoldLimit=100};
            check(!CoopPermissionGuard.AllowsJob(tightPerms,"procure","SeedShop",null,spentToday:100),"coop perm guard: tightening budget to <= spentToday blocks procure");
            var busPerms=new CoopPermissions{AllowSpending=true,DailyGoldLimit=500};
            check(CoopPermissionGuard.AllowsJob(busPerms,"transport","BusStop",null)&&
                !CoopPermissionGuard.AllowsJob(busPerms,"transport","BusStop",null,spentToday:500),"coop perm guard: paid transport needs remaining daily budget");
            busPerms.AllowSpending=false;
            check(!CoopPermissionGuard.AllowsJob(busPerms,"transport","BusStop",null)&&
                CoopPermissionGuard.AllowsJob(busPerms,"sleep","Desert",null)&&
                CoopPermissionGuard.AllowsJob(busPerms,"travel_home","Desert",null),"coop perm guard: spending revocation blocks outbound transport but allows return and sleep");
            var zoneGuard=new[]{new CoopZone("Farm",10,10,5,5)};
            check(!CoopPermissionGuard.AllowsJob(new CoopPermissions{AllowWater=true},"water","Farm",zoneGuard,tileX:30,tileY:30),"coop perm guard: updating work zone cancels out-of-zone active Farm job");

            // 18. Verified native purchase spend ledger (shared-wallet safe & persists same-day across restarts)
            var mockEffects=new object[]{
                new{kind="native_purchase",currency=0,cost=40},
                new{kind="native_purchase",currency=0,cost=60},
                new{kind="native_purchase",currency=4,cost=25}, // Qi gems, not gold
                new{kind="other_event",cost=999},
            };
            check(CoopDailySpendLedger.SumVerifiedGoldCost(mockEffects)==100,"coop spend ledger: sums only verified currency=0 purchase costs unaffected by other players");
            var busEffects=new object[]{
                new{kind="native_transport_departure",route="desert",cost=500},
                new{kind="native_transport_departure",route="from_desert",cost=0}
            };
            check(CoopDailySpendLedger.SumVerifiedGoldCost(busEffects)==500,"coop spend ledger: counts outbound Desert fare and ignores free return");
            var boatEffects=new object[]{
                new{kind="native_transport_departure",route="island",cost=1000},
                new{kind="native_transport_departure",route="from_island",cost=0}
            };
            check(CoopDailySpendLedger.SumVerifiedGoldCost(boatEffects)==1000,"coop spend ledger: counts outbound Ginger Island fare and ignores free return");
            string spendFile=Path.Combine(dir,"spend-123-1-2.json");
            CoopDailySpendLedger.Save(spendFile,day:5,spent:100);
            check(CoopDailySpendLedger.LoadForDay(spendFile,day:5)==100,"coop spend ledger: restores same-day spend after client reconnect/restart");
            check(CoopDailySpendLedger.LoadForDay(spendFile,day:6)==0,"coop spend ledger: resets cleanly on the next in-game day");

            // 19. Custom persona profile resolution, prompt caching prefix stability, and idle bias override
            var customProf=FarmhandPrompt.ResolveProfile("海风钓手","合租农场的损友","简短俏皮、爱开玩笑","喜欢海边发呆和钓鱼，干活麻利");
            string customPrefix=FarmhandPrompt.ProfilePrefix(customProf,"海风钓手","喜欢海边发呆和钓鱼，干活麻利");
            check(customPrefix.Contains("海风钓手")&&customPrefix.Contains("合租农场的损友")&&customPrefix.Contains("简短俏皮"),"coop custom persona: custom name, role, style, and prompt serialize into stable prefix");
            check(!customPrefix.Contains("浇水，收获，整理农场")&&customProf.Traits=="","coop custom persona: non-preset persona avoids default likes bleed and prompt duplication");
            check(FarmhandPrompt.HasCustomPersona("农场搭子","毒舌损友","","","")&&FarmhandPrompt.HasCustomPersona("农场搭子","","","","mine")&&!FarmhandPrompt.HasCustomPersona("农场搭子","","","",""),"coop custom persona: HasCustomPersona detects role and bias overrides cleanly");
            check(!FarmhandPrompt.HasCustomPersona("农场伙伴","","","","")&&FarmhandPrompt.EffectiveBiasKey("钓鱼伙伴","")=="fish"&&FarmhandPrompt.EffectiveBiasKey("冒险伙伴","")=="mine","coop partner presets: 农场伙伴/钓鱼伙伴/冒险伙伴 resolve as built-in presets");
            check(FarmhandPrompt.EffectiveBiasKey("海风钓手","fish")=="fish"&&FarmhandPrompt.PersonaBias("海风钓手","fish").Contains("钓鱼"),"coop custom persona: explicit idle bias override drives offline/LLM preference");

            // 20. Auto dual-launch & auto-summon guard policy
            string AutoSummon(bool enabled,bool child,int cabins,int peers=0,int processes=0)=>
                CoopAutoSummonPolicy.ShouldAutoSummonOnHostLoad(true,enabled,child,
#if SIDEKICK_LAB
                    false,
#endif
                    cabins,peers,processes);
            check(AutoSummon(true,false,1)=="summon","coop auto-summon: host with >=1 cabin and 0 peers triggers automatic summon");
            check(AutoSummon(true,true,1)=="skip_child_process","coop auto-summon: auto-summoned child never recursively summons");
#if SIDEKICK_LAB
            check(CoopAutoSummonPolicy.ShouldAutoSummonOnHostLoad(true,true,false,true,1,0,0)=="skip_lab","coop auto-summon: EnableLab skips automatic spawning");
#endif
            check(AutoSummon(true,false,0)=="need_cabin","coop auto-summon: 0 cabins asks player to build a cabin first");
            check(AutoSummon(true,false,2,1,1)=="already_present","coop auto-summon: skips when a partner is already online or launching");
            check(AutoSummon(false,false,1)=="skip_disabled","coop auto-summon: respects CoopAutoSummon=false");
            var can1=CoopAutoSummonPolicy.CanSummonAnother(true,false,2,1,0);
            var full=CoopAutoSummonPolicy.CanSummonAnother(true,false,2,1,1);
            check(can1.Ok&&!full.Ok&&full.Code=="cabins_full","coop auto-summon: manual summon allows up to cabinCount and blocks when full");
            check(CoopAutoSummonPolicy.DefaultPartnerName(0)=="小麦"&&CoopAutoSummonPolicy.DefaultPartnerName(1)=="阿渔","coop auto-summon: cycles distinct Chinese partner names");
            var app0=CoopAutoSummonPolicy.DefaultPartnerAppearance(0,"小麦");
            var app1=CoopAutoSummonPolicy.DefaultPartnerAppearance(1,"阿渔");
            var app2=CoopAutoSummonPolicy.DefaultPartnerAppearance(2,"小石");
            var app3=CoopAutoSummonPolicy.DefaultPartnerAppearance(3,"小禾");
            var roster=Enumerable.Range(0,6).Select(i=>{
                string name=CoopAutoSummonPolicy.DefaultPartnerName(i);
                return CoopAutoSummonPolicy.DefaultPartnerAppearance(i,name);
            }).ToArray();
            check(roster.Select(p=>p.Key).Distinct().Count()==6&&roster.Select(p=>p.Name).Distinct().Count()==6,
                "coop auto-summon: the fifth and sixth partners have their own names and appearance");
            check(new[]{app0.HairStyle,app1.HairStyle,app2.HairStyle,app3.HairStyle}.Distinct().Count()==4
                &&new[]{(app0.HairR,app0.HairG,app0.HairB),(app1.HairR,app1.HairG,app1.HairB),(app2.HairR,app2.HairG,app2.HairB),(app3.HairR,app3.HairG,app3.HairB)}.Distinct().Count()==4
                &&app0.IsMale==false&&app2.IsMale==true,
                "coop auto-summon: default partners receive distinct hairstyles, hair colors, and outfits");
            var girls=new[]{"小鲸","柚柚","团子"}.Select(n=>CoopAutoSummonPolicy.DefaultPartnerAppearance(-1,n)).ToArray();
            check(girls.All(g=>!g.IsMale&&!string.IsNullOrEmpty(g.HatId))&&girls.Select(g=>g.HairStyle).Distinct().Count()==3&&girls.Select(g=>g.HatId).Distinct().Count()==3,
                "coop auto-summon: named female trio presets have distinct hairstyles and hats");
            check(CoopAutoSummonPolicy.ResolveSmapiLauncher(@"D:\Stardew",true,p=>p.EndsWith("StardewModdingAPI.exe")).EndsWith("StardewModdingAPI.exe"),"coop auto-summon: resolves Windows SMAPI launcher");
            check(CoopAutoSummonPolicy.ResolveSmapiLauncher("/games/Stardew",false,p=>p.EndsWith("StardewModdingAPI")).EndsWith("StardewModdingAPI"),"coop auto-summon: resolves Unix SMAPI launcher");
        } finally {
            try{if(Directory.Exists(dir))Directory.Delete(dir,true);}catch{}
        }
    }

    private static void CheckChallengeBlueprint(Action<bool,string> check) {
        var options=new Config();
        check(!options.CoopHostAutoplay&&options.CoopChallengeDir=="","coop challenge: host autoplay and recording are opt-in");
        string dir=Path.Combine(Path.GetTempPath(),"together-challenge-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path=Path.Combine(dir,"farm_blueprint_y1.json");
        try {
            File.WriteAllText(path,@"{
                  ""sharedChest"": {""x"": 10, ""y"": 11},
                  ""cropZones"": [{""x"": 12, ""y"": 11, ""width"": 2, ""height"": 1}],
                  ""buildings"": [{""id"": ""Cabin"", ""x"": 20, ""y"": 20, ""earliestDay"": 14}, {""id"": ""Cabin"", ""x"": 22, ""y"": 20}],
                  ""facilities"": [{""item"": ""(O)322"", ""recipe"": ""Wood Fence"", ""x"": 14, ""y"": 11}],
                  ""fruitTrees"": [{""item"": ""(O)628"", ""x"": 16, ""y"": 11}],
                  ""animals"": [{""type"": ""White Chicken"", ""count"": 2}],
                  ""clearZones"": [{""x"": 25, ""y"": 20, ""width"": 1, ""height"": 1}]
                }");
            var plan=CoopFarmBlueprint.Load(dir);
            check(plan.SharedChest==new CoopFarmTile(10,11)&&plan.Buildings[0].EarliestDay==14&&plan.Buildings[1].EarliestDay==1,
                "coop challenge: loads named blueprint with tile coordinates and optional start days");
            var tilled=new HashSet<CoopFarmTile>{new(12,11)};
            var built=new[]{new CoopBuildingPlan("Cabin",22,20)};
            var placements=new HashSet<CoopPlacementPlan>{new("(O)322",14,11)};
            var animals=new Dictionary<string,int>{{"White Chicken",1}};
            var cleared=new HashSet<CoopFarmTile>{new(25,20)};
            check(plan.ComputeProgress(true,tilled,built,placements,animals,cleared)==60,
                "coop challenge: counts observed layout progress without double-crediting nearby cabins");
            check(plan.ComputeProgress(true,tilled,new[]{new CoopBuildingPlan("Cabin",19,20),built[0]},placements,animals,cleared)==70,
                "coop challenge: credits an independently observed shifted cabin within the tolerance");
            File.WriteAllText(path,"{\"cropZones\":[{\"x\":0,\"y\":0,\"width\":-1,\"height\":1}]}");
            bool rejected=false;
            try{CoopFarmBlueprint.Load(dir);}catch(JsonException){rejected=true;}
            check(rejected,"coop challenge: rejects invalid zone geometry at load");
        } finally {File.Delete(path);Directory.Delete(dir);}
        check(CoopFarmBlueprint.SeasonSeedPlan("spring",1).Any(s=>s.Item=="(O)472")&&
            CoopFarmBlueprint.SeasonSeedPlan("spring",24).Select(s=>s.Item).SequenceEqual(new[]{"(O)472"})&&
            CoopFarmBlueprint.SeasonSeedPlan("spring",25).Count==0&&CoopFarmBlueprint.SeasonSeedPlan("winter",1).Count==0,
            "coop challenge: buys only crops that can mature by the end of their outdoor season");
        check(Enumerable.Range(9,5).Where(d=>CoopFarmBlueprint.IsStrawberrySavingsWindow("spring",d)).SequenceEqual(new[]{10,11,12})&&
            Enumerable.Range(10,3).All(d=>CoopFarmBlueprint.SeasonSeedPlan("spring",d).Count==0)&&
            !CoopFarmBlueprint.IsStrawberrySavingsWindow("summer",11)&&CoopFarmBlueprint.SeasonSeedPlan("spring",13).Count==4,
            "coop challenge: spring 10–12 reserve gold and regular seeds return after the savings window");
        check(CoopFarmBlueprint.SeasonSeedPlan("summer",1).SequenceEqual(new CoopSeedPlan[]{
            new("(O)481",80,13),new("(O)479",80,12),new("(O)302",60,11),new("(O)482",40,5),
            new("(O)480",50,11),new("(O)484",40,6),new("(O)483",10,4)})&&
            CoopFarmBlueprint.SeasonSeedPlan("summer",16)[0].Item=="(O)479",
            "coop challenge: blueberries lead until their growing window closes, then melons lead");
        check(CoopFarmBlueprint.SeasonSeedPlan("fall",1).SequenceEqual(new CoopSeedPlan[]{
            new("(O)493",240,7),new("(O)490",100,13),new("(O)491",50,4),new("(O)492",60,10),new("(O)488",20,5)})&&
            CoopFarmBlueprint.SeasonSeedPlan("fall",24).Select(s=>s.Item).SequenceEqual(new[]{"(O)491"}),
            "coop challenge: cranberry and pumpkin priority with native late fall harvest dates");
        check(CoopFarmBlueprint.MatchesBundle("145","(O)145",-4)&&CoopFarmBlueprint.MatchesBundle("-4","(O)145",-4)&&
            !CoopFarmBlueprint.MatchesBundle("-4","(O)388",-16)&&
            CoopFarmBlueprint.BundleSurplus(new[]{(0,3),(2,4)},new[]{(2,5)})==3&&
            CoopFarmBlueprint.BundleSurplus(new[]{(0,3),(2,6)},new[]{(2,5)})==4&&
            CoopFarmBlueprint.BundleSurplus(new[]{(0,1)},new[]{(0,1)})==0,
            "coop challenge: shipping reserves matching bundle quantities and quality while selling surplus");
        check(CoopFarmBlueprint.EligibleSurplus("(O)145",-4,false,false)&&CoopFarmBlueprint.EligibleSurplus("(O)16",-81,true,false)&&
            CoopFarmBlueprint.EligibleSurplus("(O)340",-26,false,false)&&CoopFarmBlueprint.EligibleSurplus("(O)254",-79,false,false)&&
            CoopFarmBlueprint.EligibleSurplus("(O)254",-79,false,true)==false&&
            !CoopFarmBlueprint.EligibleSurplus("(O)388",-16,true,false)&&!CoopFarmBlueprint.EligibleSurplus("(O)725",-27,true,false)&&
            !CoopFarmBlueprint.EligibleSurplus("(O)745",-74,true,false),
            "coop challenge: sell fish, forage and artisan goods; protect raw inputs for idle processors and never ship materials or seeds");
        check(new[]{"(O)168","(O)170","(O)171","(O)172"}.All(id=>CoopFarmBlueprint.EligibleSurplus(id,-20,false,false)),
            "coop challenge: ship eligible fishing trash");
        check(new[]{-15,-16,-19,-27,-74}.All(category=>CoopFarmBlueprint.ProtectedFromShipping("(O)CustomMaterial",category))&&
            new[]{("(O)92",-81),("(O)178",0),("(O)80",-2),("(O)82",-2)}
                .All(item=>CoopFarmBlueprint.ProtectedFromShipping(item.Item1,item.Item2))&&
            !CoopFarmBlueprint.ProtectedFromShipping("(O)72",-2)&&!CoopFarmBlueprint.ProtectedFromShipping("(O)16",-81),
            "coop shipping: protect native material categories and their exceptions without blocking other minerals or forage");
        check(CoopFarmBlueprint.ShouldStashLooseItem(prepared:false,neededForBuild:false,plantableSeed:false,keptFood:false),
             "coop challenge: stash any loose item without an active reason to carry it");
        check(!CoopFarmBlueprint.ShouldStashLooseItem(prepared:true,neededForBuild:false,plantableSeed:false,keptFood:false)&&
             !CoopFarmBlueprint.ShouldStashLooseItem(prepared:false,neededForBuild:true,plantableSeed:false,keptFood:false)&&
             !CoopFarmBlueprint.ShouldStashLooseItem(prepared:false,neededForBuild:false,plantableSeed:true,keptFood:false)&&
             !CoopFarmBlueprint.ShouldStashLooseItem(prepared:false,neededForBuild:false,plantableSeed:false,keptFood:true),
             "coop challenge: keep prepared stock, queued build inputs, seeds for open crop tiles and the selected snack");
        string[] treeSeeds={"(O)309","(O)310","(O)311"};
        var coreFarm=new CoopFarmBlueprint{Buildings=new CoopBuildingPlan[]{new("Silo",1,1),new("Coop",4,1),new("Barn",8,1),new("Stable",12,1)}};
        string[] finished={"Silo","Big Coop","Deluxe Barn"};
        check(!coreFarm.CoreFarmReady(12,finished)&&!coreFarm.CoreFarmReady(24,finished.Take(2))&&
            coreFarm.CoreFarmReady(24,finished)&&new CoopFarmBlueprint{Buildings=new[]{new CoopBuildingPlan("Silo",1,1)}}.CoreFarmReady(24,finished.Take(1)),
            "coop challenge: decor waits for a 24-slot backpack and every planned core building family, accepting upgraded buildings");
        check(new[]{"(O)329","(O)328","(O)411","(O)297","(O)298","(O)324","(BC)152","(O)453","(O)593","(O)431"}
            .Concat(treeSeeds).All(CoopFarmBlueprint.IsDecorativeFacility)&&
            new[]{"(BC)130","(BC)13","(BC)8","(O)621","(O)645","(O)599","(BC)24","(BC)16","(BC)9","(BC)15","(BC)12","(BC)10","(BC)105"}
            .All(id=>!CoopFarmBlueprint.IsDecorativeFacility(id)),
            "coop challenge: decor is distinct from shared chests, irrigation and production facilities");
        string[] seasons={"spring","summer","fall","winter"};
        check(seasons.Select((season,i)=>(Season:season,Id:$"(O){495+i}")).All(seed=>
             seasons.All(season=>CoopFarmBlueprint.PlantableForageSeed(seed.Id,season)==(season==seed.Season)))&&
             seasons.All(season=>CoopFarmBlueprint.PlantableForageSeed("(O)770",season)==(season!="winter")),
             "coop challenge: seasonal wild seeds and outdoor mixed seeds respect their planting seasons");
        check(new[]{"(O)388","(O)390","(O)771","(O)330","(O)382","(O)92","(O)709"}
                .All(id=>!CoopFarmBlueprint.IsBirthdayGiftCandidate(id,-16))&&
            !CoopFarmBlueprint.IsBirthdayGiftCandidate("(O)168",-20)&&
            new[]{("(O)72",-2),("(O)145",-4),("(O)306",-26),("(O)16",-81)}
                .All(gift=>CoopFarmBlueprint.IsBirthdayGiftCandidate(gift.Item1,gift.Item2)),
            "coop challenge: birthday gifts skip plain resources and trash but allow gems, fish, artisan goods and forage");
        check(CoopFarmBlueprint.IsAiChatEcho(0,"[柚柚 · AI] 上钩啦！")&&CoopFarmBlueprint.IsAiChatEcho(0,"[团子 · AI] 找到铜啦！")&&
            !CoopFarmBlueprint.IsAiChatEcho(42,"[柚柚 · AI] 上钩啦！")&&!CoopFarmBlueprint.IsAiChatEcho(0,"柚柚加入了农场"),
            "coop challenge: skip only the system AI echo, preserving guest speech and native notices");
        string rainy=CoopFarmBlueprint.MorningDirective("summer",true,"团子"),sunny=CoopFarmBlueprint.MorningDirective("spring",false,"柚柚");
        check(rainy.Contains("夏天")&&rainy.Contains("不用浇水")&&rainy.Contains("团子")&&sunny.Contains("春天")&&
            sunny.Contains("柚柚")&&sunny.Contains("共享箱")&&!rainy.Contains('*')&&!sunny.Contains('*'),
            "coop challenge: morning advice follows weather, season and sister");
    }
}
