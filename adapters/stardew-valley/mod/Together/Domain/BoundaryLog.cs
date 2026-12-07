namespace Together;

internal static class BoundaryLog {
    internal static Action<string>? Warn {get;set;}

    internal static void Failure(string operation,Exception error) =>
        Warn?.Invoke($"{operation}: {error.GetType().Name}: {error.Message}");
}
