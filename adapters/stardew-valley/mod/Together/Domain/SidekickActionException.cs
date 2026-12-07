namespace Together;

public class SidekickActionException : InvalidOperationException {
    public string Code {get;}

    public SidekickActionException(string code) : base(code) {Code=code;}
    protected internal SidekickActionException(string code,string detail) : base(code+":"+detail) {Code=code;}
}
