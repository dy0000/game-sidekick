namespace Together;

public sealed partial class TogetherBridgeApi {
    private readonly ModEntry mod;
    public TogetherBridgeApi(ModEntry mod){this.mod=mod;}
    public string GetStudioStatus()=>mod.StudioStatus();
    public string ExecuteStudioCommand(string json)=>mod.StudioCommand(json);
    public string GetStudioReceipt(string id)=>mod.StudioReceipt(id);
    public string GetCoopCapabilities()=>mod.CoopBridgeCapabilities();
    public string GetCoopObserve(string sessionId)=>mod.CoopBridgeObserve(sessionId);
    public string GetCoopTools()=>mod.CoopBridgeTools();
    public string ExecuteCoopControl(string sessionId,string json)=>mod.CoopBridgeControl(sessionId,json);
    public string GetCoopReceipt(string sessionId,string id)=>mod.CoopBridgeReceipt(sessionId,id);
    public string ExecuteCoopChat(string sessionId,string json)=>mod.CoopBridgeChat(sessionId,json);
    public string GetCoopEvents(long afterSeq,int limit)=>mod.CoopBridgeEvents(afterSeq,limit);
}

public sealed partial class ModEntry {
    public override object GetApi()=>new TogetherBridgeApi(this);
}
