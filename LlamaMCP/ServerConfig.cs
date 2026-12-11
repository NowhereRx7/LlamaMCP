namespace LlamaMCP;

/// <summary>
/// Runtime configuration for the MCP stdio server, loaded from environment variables
/// with sensible defaults.
/// </summary>
public sealed class ServerConfig
{
    public const string DefaultBaseUrl = "http://s-r815.otfs:11434";
    public const string DefaultModel = "deepseek-v4.1-flash";
    public const string DefaultLogPath = @"E:\LlamaMCP\publish\status.log";

    public ServerConfig(string baseUrl, string model, string logPath)
    {
        BaseUrl = baseUrl.TrimEnd('/');
        Model = model;
        LogPath = logPath;
    }

    /// <summary>Root URL of the llama-server / Ollama-compatible API (no trailing slash).</summary>
    public string BaseUrl { get; }

    /// <summary>Model name sent with every completion request.</summary>
    public string Model { get; }

    /// <summary>File path where timestamped progress lines are appended.</summary>
    public string LogPath { get; }

    /// <summary>Builds the configuration from environment variables, falling back to defaults.</summary>
    public static ServerConfig FromEnvironment() => new(
        GetEnv("LLAMA_BASE_URL", DefaultBaseUrl),
        GetEnv("LLAMA_MODEL", DefaultModel),
        GetEnv("LLAMA_LOG_PATH", DefaultLogPath));

    private static string GetEnv(string name, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }
}