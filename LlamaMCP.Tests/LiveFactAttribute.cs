namespace LlamaMCP.Tests;

/// <summary>
/// Marks a test as a live integration test that requires a real llama-server backend.
/// The test is skipped unless the environment variable <c>RUN_LIVE_TESTS</c> is set
/// to <c>true</c> or <c>1</c> (case-insensitive). Offline unit tests are unaffected.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        var value = Environment.GetEnvironmentVariable("RUN_LIVE_TESTS");
        if (!string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(value, "1", StringComparison.OrdinalIgnoreCase))
        {
            Skip = "Live tests are disabled. Set RUN_LIVE_TESTS=true (or 1) to run them.";
        }
    }
}