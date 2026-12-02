namespace Together;
public static class LocalModelEndpoint {
    public static System.Text.Json.JsonElement Response(System.Text.Json.JsonElement root) {
        if(root.TryGetProperty("success",out var success)&&success.ValueKind==System.Text.Json.JsonValueKind.False)throw new InvalidOperationException("model_service_failure");
        var body=root.TryGetProperty("data",out var data)&&data.ValueKind==System.Text.Json.JsonValueKind.Object?data:root;
        if(body.TryGetProperty("error",out _))throw new InvalidOperationException("model_service_error");
        return body;
    }
    public static string NormalizeApiMode(string? mode) {
        string m=(mode??"").Trim().ToLowerInvariant();
        return m is "responses" or "response"?"responses":"chat_completions";
    }
    // Explicit local credential configuration owns both the endpoint and its key.
    public static string Completions(string file)=>EndpointUrl(file,"chat_completions");
    public static string EndpointUrl(string file,string? apiMode=null) {
        string address=ReadBaseUrl(file);
        if(!Uri.TryCreate(address,UriKind.Absolute,out var uri)||uri.UserInfo.Length>0||uri.Query.Length>0||uri.Fragment.Length>0||!(uri.Scheme=="https"||uri.Scheme=="http"&&uri.IsLoopback))throw new InvalidOperationException("invalid_local_model_endpoint");
        string trimmed=address.TrimEnd('/');
        if(trimmed.EndsWith("/chat/completions",StringComparison.OrdinalIgnoreCase))trimmed=trimmed[..^"/chat/completions".Length];
        else if(trimmed.EndsWith("/responses",StringComparison.OrdinalIgnoreCase))trimmed=trimmed[..^"/responses".Length];
        string suffix=NormalizeApiMode(apiMode)=="responses"?"/responses":"/chat/completions";
        return trimmed+suffix;
    }
    public static bool IsLoopbackEndpoint(string file,string? apiMode=null) {
        string url=EndpointUrl(file,apiMode);
        return Uri.TryCreate(url,UriKind.Absolute,out var uri)&&uri.IsLoopback;
    }
    public static bool SupportsThinkingParam(string endpointUrl,string model) {
        if(Uri.TryCreate(endpointUrl,UriKind.Absolute,out var uri)&&(uri.Host.Equals("api.deepseek.com",StringComparison.OrdinalIgnoreCase)||uri.Host.EndsWith(".deepseek.com",StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }
    private static string ReadBaseUrl(string file) {
        if(!File.Exists(file))return "https://api.deepseek.com";
        var lines=File.ReadLines(file).ToArray();
        return lines.Where(s=>s.StartsWith("DEEPSEEK_BASE_URL=",StringComparison.Ordinal)).Select(s=>s.Split('=',2)[1].Trim().Trim('"','\'')).FirstOrDefault(s=>s.Length>0)
            ??lines.Where(s=>s.StartsWith("OPENAI_BASE_URL=",StringComparison.Ordinal)).Select(s=>s.Split('=',2)[1].Trim().Trim('"','\'')).FirstOrDefault(s=>s.Length>0)
            ??"https://api.deepseek.com";
    }
}
