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

    public ServerConfig(string baseUrl, string model, string logPath)
    {
        BaseUrl = baseUrl.TrimEnd('/');
        Model = model;
        LogPath = logPath;
    }

    /// <summary>Root URL of the llama-server / OpenAI-compatible API (no trailing slash).</summary>
    public string BaseUrl { get; }

    /// <summary>Model name sent with every completion request.</summary>
    public string Model { get; }

    /// <summary>File path where timestamped progress lines are appended.</summary>
    public string LogPath { get; }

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
            ResolveLogPath(Pick(file.LogPath, DefaultLogPath), baseDir));
    }

    private sealed class ConfigFile
    {
        public string? BaseUrl { get; set; }
        public string? Model { get; set; }
        public string? LogPath { get; set; }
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