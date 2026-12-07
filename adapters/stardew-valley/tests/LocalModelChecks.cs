using System.Text.Json;
using Together;
internal static class LocalModelChecks {
    public static void Run(Action<bool,string> check) {
        using var direct=JsonDocument.Parse("{\"choices\":[{\"finish_reason\":\"tool_calls\"}]}");
        check(LocalModelEndpoint.Response(direct.RootElement).GetProperty("choices").GetArrayLength()==1,"standard model tool response remains supported");
        using var wrapped=JsonDocument.Parse("{\"success\":true,\"data\":{\"choices\":[{\"finish_reason\":\"tool_calls\"}]}}");
        check(LocalModelEndpoint.Response(wrapped.RootElement).GetProperty("choices")[0].GetProperty("finish_reason").GetString()=="tool_calls","studio gateway unwraps native tool replies without converting them to chat text");
        foreach(var json in new[]{"{\"success\":false,\"data\":{\"choices\":[]}}","{\"data\":{\"error\":{}}}"}) {
            using var failed=JsonDocument.Parse(json);bool rejected=false;try{LocalModelEndpoint.Response(failed.RootElement);}catch(InvalidOperationException){rejected=true;}
            check(rejected,"gateway failure cannot masquerade as a successful tool reply");
        }
        check(LocalModelEndpoint.SupportsThinkingParam("https://api.deepseek.com/chat/completions","deepseek-chat"),"DeepSeek official endpoint enables thinking parameter");
        check(!LocalModelEndpoint.SupportsThinkingParam("https://api.openai.com/v1/chat/completions","gpt-4o-mini"),"OpenAI endpoint omits DeepSeek-only thinking parameter");
        check(!LocalModelEndpoint.SupportsThinkingParam("http://127.0.0.1:11434/v1/chat/completions","qwen3:14b"),"Local Ollama endpoint omits DeepSeek-only thinking parameter");
        string tmpEnv=Path.Combine(Path.GetTempPath(),$"sidekick-endpoint-check-{Guid.NewGuid():N}.env");
        try {
            File.WriteAllText(tmpEnv,"DEEPSEEK_BASE_URL=http://127.0.0.1:11434/v1\n");
            check(LocalModelEndpoint.Completions(tmpEnv)=="http://127.0.0.1:11434/v1/chat/completions","Ollama loopback base URL resolves cleanly to /v1/chat/completions");
            check(LocalModelEndpoint.IsLoopbackEndpoint(tmpEnv),"Ollama loopback endpoint is recognized for keyless local inference");
            File.WriteAllText(tmpEnv,"OPENAI_BASE_URL=https://api.openai.com/v1/chat/completions\n");
            check(LocalModelEndpoint.Completions(tmpEnv)=="https://api.openai.com/v1/chat/completions","endpoint already ending in /chat/completions is not double-appended");
            check(LocalModelEndpoint.EndpointUrl(tmpEnv,"responses")=="https://api.openai.com/v1/responses","switching to responses mode cleanly rewrites /chat/completions to /responses");
            File.WriteAllText(tmpEnv,"OPENAI_BASE_URL=https://api.openai.com/v1/responses\n");
            check(LocalModelEndpoint.EndpointUrl(tmpEnv,"chat_completions")=="https://api.openai.com/v1/chat/completions","switching to chat_completions cleanly rewrites /responses to /chat/completions");
        } finally { if(File.Exists(tmpEnv))File.Delete(tmpEnv); }
        var convertedTools=FarmhandPlanner.ConvertToolsForResponses(new object[]{new{type="function",function=new{name="coop.water",description="浇水",parameters=new{type="object"}}}});
        using(var td=JsonDocument.Parse(JsonSerializer.Serialize(convertedTools[0]))) {
            check(td.RootElement.GetProperty("type").GetString()=="function"&&td.RootElement.GetProperty("name").GetString()=="coop.water","Responses tool converter flattens function schema cleanly");
        }
        var respReq=FarmhandPlanner.BuildResponsesPayload("gpt-4o-mini","规则文本","{\"name\":\"测试\"}",new{day=1},convertedTools,220);
        using(var rdoc=JsonDocument.Parse(JsonSerializer.Serialize(respReq))) {
            string instr=rdoc.RootElement.GetProperty("instructions").GetString()??"";
            var inp=rdoc.RootElement.GetProperty("input");
            check(instr.Contains("规则文本")&&instr.Contains("人格：{\"name\":\"测试\"}")&&inp.GetArrayLength()==1&&inp[0].GetProperty("role").GetString()=="user","Responses payload folds persona prefix into instructions with single user message");
        }
        using(var respPlan=JsonDocument.Parse("{\"output\":[{\"type\":\"function_call\",\"name\":\"coop.say\",\"arguments\":\"{\\\"text\\\":\\\"我去浇水啦\\\"}\"},{\"type\":\"function_call\",\"name\":\"coop.water\",\"arguments\":\"{\\\"batch_size\\\":6}\"}],\"usage\":{\"input_tokens\":800,\"input_tokens_details\":{\"cached_tokens\":640}}}")) {
            var parsed=FarmhandPlanner.ParseResponsesPlan(respPlan.RootElement);
            var cache=FarmhandPlanner.ReadCache(respPlan.RootElement);
            check(parsed.Calls.Length==1&&parsed.Calls[0].Name=="coop.water"&&parsed.Speech=="我去浇水啦","Responses plan parser extracts function_call and coop.say");
            check(cache.Input==800&&cache.Hit==640,"ReadCache parses Responses API input_tokens and cached_tokens");
        }
        using(var respChat=JsonDocument.Parse("{\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"{\\\"reply\\\":\\\"好的，马上去！\\\"}\"}]}]}")) {
            check(FarmhandPlanner.ParseResponsesText(respChat.RootElement).Contains("马上去"),"Responses text parser extracts output_text from message content");
        }
        using var handler=new DelayedMemoryHandler();
        using var client=new HttpClient(handler);
        var memory=new HttpSidekickMemory("http://memory.invalid","ns:test",client:client);
        var first=Task.Run(()=>memory.Recall("valley",1));
        try {
            check(first.Wait(TimeSpan.FromSeconds(2))&&first.Result.Length==0,
                "HTTP memory recall returns before the HTTP handler releases its response");
            check(handler.Started.Task.Wait(TimeSpan.FromSeconds(2)),"HTTP memory starts the background recall");
            var local=new FarmhandMemory(null);
            var hybrid=new HybridSidekickMemory(local,memory);
            local.Note(1,"find","valley local note");
            check(hybrid.Recall("valley",1).SingleOrDefault()?.Text=="valley local note"&&handler.Calls==1,
                "hybrid recall returns local notes immediately and shares one in-flight remote read");
        } finally {
            handler.Release.TrySetResult(true);
        }
        check(SpinWait.SpinUntil(()=>memory.Recall("valley",1).Any(e=>e.Text=="valley remote note"),TimeSpan.FromSeconds(2)),
            "HTTP memory returns the cached remote note after the background response");

        using var sharedClient=new HttpClient(new SharedMemoryHandler());
        var sharedMemory=new HttpSidekickMemory("http://memory.invalid","stardew-valley:farm:host:guest",client:sharedClient,companion:" 小鲸 ");
        var coldPromises=sharedMemory.RecallAsync("待办 约定",4,planning:true);
        var coldSummary=sharedMemory.RecallAsync("昨天 干了什么",3);
        check(Task.WaitAll(new Task[]{coldPromises,coldSummary},TimeSpan.FromSeconds(2))&&
            coldPromises.Result.Any(e=>e.Text=="温室待办")&&
            coldSummary.Result.Any(e=>e is {Day:3,Kind:"work_summary",Text:"给作物浇了水"}),
            "cold HTTP RecallAsync returns promises and the previous day's summary");
        check(sharedMemory.OpenPromises(4).Select(e=>e.Text).SequenceEqual(new[]{"温室待办"})&&
            sharedMemory.RecentSummaries(3,1).SingleOrDefault()?.Text=="给作物浇了水",
            "adjacent days stay cached, and OpenPromises ignores memories with a source game");

        using var offlineClient=new HttpClient(new UnavailableMemoryHandler());
        var warning=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var offlineMem=new HttpSidekickMemory("http://memory.invalid","ns:test",warn:message=>warning.TrySetResult(message),client:offlineClient);
        check(!offlineMem.InCooldown,"HTTP memory starts outside cooldown");
        bool queued=offlineMem.Note(1,"find","test");
        check(queued&&warning.Task.Wait(TimeSpan.FromSeconds(2))&&offlineMem.InCooldown&&
            warning.Task.Result.Contains("15 seconds",StringComparison.Ordinal)&&!offlineMem.Note(1,"find","during cooldown"),
            "HTTP memory logs a failed background write and enters a 15-second cooldown");
    }

    private sealed class DelayedMemoryHandler : HttpMessageHandler {
        internal readonly TaskCompletionSource<bool> Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;
        internal int Calls=>Volatile.Read(ref calls);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken) {
            Interlocked.Increment(ref calls);
            Started.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
            return new(System.Net.HttpStatusCode.OK){Content=new StringContent("{\"entries\":[{\"day\":1,\"kind\":\"find\",\"text\":\"valley remote note\"}]}")};
        }
    }

    private sealed class UnavailableMemoryHandler : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)=>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
    }

    private sealed class SharedMemoryHandler : HttpMessageHandler {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken) {
            using var body=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            if(body.RootElement.GetProperty("companion").GetString()!="小鲸")
                return new(System.Net.HttpStatusCode.BadRequest);
            if(!body.RootElement.GetProperty("planning").GetBoolean())
                return new(System.Net.HttpStatusCode.OK){Content=new StringContent(
                    "{\"entries\":[{\"day\":3,\"kind\":\"work_summary\",\"text\":\"给作物浇了水\"}]}")};
            return new(System.Net.HttpStatusCode.OK){Content=new StringContent(
                "{\"protocol\":\"memory-provider/v1\",\"entries\":["+
                "{\"id\":\"1\",\"day\":4,\"kind\":\"promise\",\"text\":\"温室待办\",\"entity\":null,\"status\":\"open\"},"+
                "{\"id\":\"3\",\"day\":4,\"kind\":\"promise\",\"text\":\"异世界待办\",\"status\":\"open\",\"source_game\":\"minecraft\"},"+
                "{\"id\":\"2\",\"day\":4,\"kind\":\"find\",\"text\":\"【饥荒联机版·还没兑现的约定·刚才】收集木材\",\"entity\":null,\"status\":null,\"source_game\":\"dont-starve-together\"}]}")};
        }
    }
}
