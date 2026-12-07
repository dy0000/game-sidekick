using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace Together;

internal static class ModelGateway {
    private static readonly HttpClient Client=new(){Timeout=Timeout.InfiniteTimeSpan};

    internal static async Task<HttpResponseMessage> SendAsync(TimeSpan timeout,string endpoint,string? key,string payload,
        CancellationToken cancellation=default,ModelRequestBudget? budget=null) {
        using var request=new HttpRequestMessage(HttpMethod.Post,endpoint);
        if(!string.IsNullOrWhiteSpace(key))request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
        request.Content=new StringContent(payload,Encoding.UTF8,"application/json");
        return budget==null
            ?await ModelRequestBudget.SendAsync(Client,request,cancellation,timeout)
            :await budget.SendScopedAsync(Client,request,cancellation,timeout);
    }
}
