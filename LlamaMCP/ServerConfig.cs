using System.Text.Json;

namespace LlamaMCP;

/// <summary>Raised when an explicitly requested configuration file is missing or unparseable.</summary>
public sealed class ServerConfigException : Exception
{
    public ServerConfigException(string message) : base(message)
    {
    }
}

/// <summary>
/// Runtime configuration for the MCP stdio server, loaded from a JSON configuration
/// file (<c>appsettings.json</c> next to the executable by default) with generic
/// llama-server defaults. No environment variables are read.
/// </summary>
public sealed class ServerConfig
{
    public const string DefaultBaseUrl = "http://localhost:8080";
    public const string DefaultModel = "default";

    public const string DefaultToolDescription =
        "Delegate a complex or time-consuming prompt to a secondary LLM server. Runs asynchronously in the background.";
    public const int DefaultWaitTimeoutSeconds = 900;
    public const int DefaultMaxJobs = 1;

    /// <summary>
    /// Default bound on the backend completion response stream (bytes). The SSE wire
    /// format multiplies token content ~5-10x (per-chunk JSON envelope), so 64 MiB
    /// covers a ~5-10M token generation — far beyond any realistic max_tokens; it
    /// bounds memory on a hostile/runaway backend without ever firing in normal use.
    /// </summary>
    public const long DefaultMaxResponseBufferSizeBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Default bound on a single inbound request line (UTF-8 bytes). The line cap is
    /// resource protection for the parse surface (docs/DESIGN.md § Security & input
    /// bounds): a runaway client cannot make <c>JsonNode.Parse</c> allocate without
    /// limit. 16 MiB covers a >10M-character prompt with envelope overhead; it fires
    /// only on a truly runaway client. Values below 1 fall back to this default
    /// (clamp convention).
    /// </summary>
    public const long DefaultMaxRequestLineBytes = 16L * 1024 * 1024;

    public ServerConfig(string baseUrl, string model, string logPath, string? toolDescription = null, int waitTimeoutSeconds = DefaultWaitTimeoutSeconds, int maxJobs = DefaultMaxJobs, long maxResponseBufferSizeBytes = DefaultMaxResponseBufferSizeBytes, long maxRequestLineBytes = DefaultMaxRequestLineBytes)
    {
        BaseUrl = baseUrl.TrimEnd('/');
        Model = model;
        LogPath = logPath;
        ToolDescription = string.IsNullOrWhiteSpace(toolDescription) ? DefaultToolDescription : toolDescription.Trim();
        WaitTimeoutSeconds = waitTimeoutSeconds < 1 ? 1 : waitTimeoutSeconds;
        MaxJobs = maxJobs < 1 ? 1 : maxJobs;
        MaxResponseBufferSizeBytes = maxResponseBufferSizeBytes < 1 ? DefaultMaxResponseBufferSizeBytes : maxResponseBufferSizeBytes;
        MaxRequestLineBytes = maxRequestLineBytes < 1 ? DefaultMaxRequestLineBytes : maxRequestLineBytes;
    }

    /// <summary>Root URL of the llama-server / OpenAI-compatible API (no trailing slash).</summary>
    public string BaseUrl { get; }

    /// <summary>Model name sent with every completion request.</summary>
    public string Model { get; }

    /// <summary>File path where timestamped progress lines are appended.</summary>
    public string LogPath { get; }

    /// <summary>Description advertised for the <c>start</c> tool in <c>tools/list</c>.</summary>
    public string ToolDescription { get; }

    /// <summary>
    /// Maximum seconds <c>result(wait=true)</c> blocks waiting for the running job.
    /// Always at least 1 (clamped in the constructor).
    /// </summary>
    public int WaitTimeoutSeconds { get; }

    /// <summary>
    /// Maximum number of concurrent (non-terminal) generations admitted at once.
    /// Always at least 1 (clamped in the constructor); the default 1 preserves the
    /// original single-in-flight behavior.
    /// </summary>
    public int MaxJobs { get; }

    /// <summary>
    /// Byte bound on the backend completion response stream. Values below 1 fall back
    /// to the 64 MiB default (clamped in the constructor) — a zero/negative bound would
    /// abort every completion, so it is treated as "not configured" rather than an error.
    /// </summary>
    public long MaxResponseBufferSizeBytes { get; }

    /// <summary>
    /// Byte bound on a single inbound request line. Values below 1 fall back to the
    /// 16 MiB default (clamped in the constructor) — a zero/negative bound would drop
    /// every request, so it is treated as "not configured" rather than an error.
    /// </summary>
    public long MaxRequestLineBytes { get; }

    /// <summary>Default configuration file location: <c>appsettings.json</c> beside the executable.</summary>
    public static string DefaultConfigPath => Path.Combine(AppContext.BaseDirectory, "appsettings.json");

    /// <summary>Default progress log location: <c>status.log</c> beside the executable.</summary>
    public static string DefaultLogPath => Path.Combine(AppContext.BaseDirectory, "status.log");

    /// <summary>
    /// Loads configuration from the file selected by <paramref name="args">command-line arguments</paramref>:
    /// <c>--config &lt;path&gt;</c>, <c>-c &lt;path&gt;</c>, <c>--config=&lt;path&gt;</c>, or a single positional
    /// file path. Without arguments, <c>appsettings.json</c> in <paramref name="baseDirectory"/>
    /// (defaults to <see cref="AppContext.BaseDirectory"/>) is used; if that file
    /// does not exist, built-in generic defaults are used. A missing explicitly requested config throws.
    /// </summary>
    public static ServerConfig Load(string[] args, string? baseDirectory = null)
    {
        var baseDir = baseDirectory ?? AppContext.BaseDirectory;
        string? configPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--config" or "-c")
            {
                if (++i >= args.Length)
                {
                    throw new ServerConfigException("--config requires a file path argument.");
                }

                configPath = args[i];
            }
            else if (arg.StartsWith("--config=", StringComparison.Ordinal))
            {
                configPath = arg["--config=".Length..];
            }
            else if (!arg.StartsWith("-", StringComparison.Ordinal))
            {
                configPath = arg;
                break; // first positional argument wins
            }
            // Any other argument is ignored rather than breaking the stdio channel.
        }

        if (configPath is null)
        {
            configPath = Path.Combine(baseDir, "appsettings.json");
            if (!File.Exists(configPath))
            {
                return new ServerConfig(DefaultBaseUrl, DefaultModel, DefaultLogPath);
            }
        }
        else if (!File.Exists(configPath))
        {
            throw new ServerConfigException($"Configuration file not found: {configPath}");
        }

        var file = ReadFile(configPath);
        return new ServerConfig(
            Pick(file.BaseUrl, DefaultBaseUrl),
            Pick(file.Model, DefaultModel),
            ResolveLogPath(Pick(file.LogPath, DefaultLogPath), baseDir),
            Pick(file.ToolDescription, DefaultToolDescription),
            file.WaitTimeoutSeconds ?? DefaultWaitTimeoutSeconds,
            file.MaxJobs ?? DefaultMaxJobs,
            file.MaxResponseBufferSizeBytes ?? DefaultMaxResponseBufferSizeBytes,
            file.MaxRequestLineBytes ?? DefaultMaxRequestLineBytes);
    }

    private sealed class ConfigFile
    {
        public string? BaseUrl { get; set; }
        public string? Model { get; set; }
        public string? LogPath { get; set; }
        public string? ToolDescription { get; set; }
        public int? WaitTimeoutSeconds { get; set; }
        public int? MaxJobs { get; set; }
        public long? MaxResponseBufferSizeBytes { get; set; }
        public long? MaxRequestLineBytes { get; set; }
    }

    private static ConfigFile ReadFile(string path)
    {
        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<ConfigFile>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            }) ?? new ConfigFile();
        }
        catch (JsonException ex)
        {
            throw new ServerConfigException($"Configuration file '{path}' is not valid JSON: {ex.Message}");
        }
        catch (IOException ex)
        {
            throw new ServerConfigException($"Could not read configuration file '{path}': {ex.Message}");
        }
    }

    private static string Pick(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    /// <summary>Relative log paths are resolved against the base directory.</summary>
    private static string ResolveLogPath(string logPath, string baseDirectory)
    {
        if (Path.IsPathRooted(logPath))
        {
            return logPath;
        }

        // Config files may use forward slashes (e.g. "relative/status.log"); Path.Combine
        // preserves them verbatim, yielding mixed-separator paths. Normalize to the
        // platform separator so the resolved LogPath is consistent.
        var normalized = logPath.Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(baseDirectory, normalized);
    }
}