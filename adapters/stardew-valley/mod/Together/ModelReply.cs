namespace Together;
public sealed record ModelReply(string Json,int Tokens,int InputTokens=0,int OutputTokens=0,int? CacheHitTokens=null,string Model="",string NativeMessage="",ModelTiming? Timing=null);
