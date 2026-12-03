using System.Net;
using System.Text;
using System.Text.Json;
using Together;
public static class ModelBudgetChecks {
    private sealed class FakeUsage:HttpMessageHandler {
        private readonly string payload;
        internal FakeUsage(string payload="{\"usage\":{\"total_tokens\":25000}}"){this.payload=payload;}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)=>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(payload)});
    }
    internal static void CheckUnlimitedFarmhand(string path,Action<bool,string> check) {
        File.WriteAllText(path,JsonSerializer.Serialize(new ModelRequestBudget.Ledger{Requests=120,Charged=1_000_000,Reported=1_000_000}));
        var guest=ModelRequestBudget.ForFarmhand(path,0,0);
        using var client=new HttpClient(new FakeUsage());
        using var req=new HttpRequestMessage(HttpMethod.Post,"https://invalid.local"){Content=new StringContent("{\"max_tokens\":32}")};
        using var reply=guest.SendScopedAsync(client,req,default).GetAwaiter().GetResult();
        check(guest.ReadSnapshot()==(121,int.MaxValue,1_025_000L,-1L),"coop budget: zero limits allow requests beyond the old daily call and token caps");
    }
    private static void CheckCacheUsage(string path,Action<bool,string> check) {
        File.WriteAllText(path,"{\"Charged\":250,\"Reported\":250,\"Unconfirmed\":0,\"Requests\":1}");
        ModelRequestBudget.Configure(path,0,16000);
        var oldStatus=JsonSerializer.SerializeToElement(ModelRequestBudget.Status());
        check(oldStatus.GetProperty("reported_tokens").GetInt64()==250&&oldStatus.GetProperty("cache_hit_rate").ValueKind==JsonValueKind.Null&&
            !ModelRequestBudget.Display().Contains("缓存命中"),"old usage ledgers retain token counts without showing a cache rate");

        var budget=ModelRequestBudget.ForFarmhand(path,0,0);
        foreach(var (provider,requestBody,usage,input,hit,calls) in new[]{
            ("DeepSeek","{\"max_tokens\":32}","{\"usage\":{\"total_tokens\":120,\"prompt_tokens\":100,\"prompt_cache_hit_tokens\":40}}",100,40,1),
            ("OpenAI","{\"max_output_tokens\":32}","{\"usage\":{\"total_tokens\":220,\"prompt_tokens\":200,\"prompt_tokens_details\":{\"cached_tokens\":110}}}",300,150,2)
        }) {
            using var client=new HttpClient(new FakeUsage(usage));
            using var request=new HttpRequestMessage(HttpMethod.Post,"https://invalid.local"){Content=new StringContent(requestBody)};
            using var reply=budget.SendScopedAsync(client,request,default).GetAwaiter().GetResult();
            var ledger=JsonSerializer.Deserialize<ModelRequestBudget.Ledger>(File.ReadAllText(path))!;
            check((ledger.InputTokens,ledger.CacheHitTokens,ledger.CacheKnownCalls)==(input,hit,calls),
                $"{provider} cache usage accumulates on disk with its scoped request output limit");
        }
        var status=JsonSerializer.SerializeToElement(ModelRequestBudget.Status());
        check(status.GetProperty("input_tokens").GetInt64()==300&&status.GetProperty("cache_hit_tokens").GetInt64()==150&&
            status.GetProperty("cache_known_calls").GetInt32()==2&&status.GetProperty("cache_hit_rate").GetDouble()==0.5&&
            ModelRequestBudget.Display().Contains($"缓存命中 {0.5:P1}"),"usage status and display expose the reported cache hit rate");
    }
    public static void Run(Action<bool,string> check) {
        string folder=Path.Combine(Path.GetTempPath(),"together-budget-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        try {
            ModelRequestBudget.Configure(Path.Combine(folder,"usage.json"),0,16000);using var client=new HttpClient(new FakeUsage());
            for(int n=0;n<2;n++){using var req=new HttpRequestMessage(HttpMethod.Post,"https://invalid.local"){Content=new StringContent("{\"max_tokens\":32}",Encoding.UTF8,"application/json")};using var reply=ModelRequestBudget.SendAsync(client,req).GetAwaiter().GetResult();}
            var status=JsonSerializer.SerializeToElement(ModelRequestBudget.Status());
            check(status.GetProperty("unlimited").GetBoolean()&&status.GetProperty("reported_tokens").GetInt64()==50000&&status.GetProperty("requests").GetInt32()==2,"explicit unlimited token budget preserves real usage accounting");
            CheckCacheUsage(Path.Combine(folder,"cache.json"),check);
            ModelRequestBudget.Configure(Path.Combine(folder,"bounded.json"),10000,16000);bool rejected=false;
            using var large=new HttpRequestMessage(HttpMethod.Post,"https://invalid.local"){Content=new StringContent("{\"max_tokens\":3000}")};
            try{using var reply=ModelRequestBudget.SendAsync(client,large).GetAwaiter().GetResult();}catch(InvalidOperationException e){rejected=e.Message=="daily_model_token_reservation_budget_exceeded";}
            check(rejected,"configured finite budget still rejects excessive reservations");
        }finally{Directory.Delete(folder,true);}
    }
}
