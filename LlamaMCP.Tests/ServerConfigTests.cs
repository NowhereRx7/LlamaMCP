namespace LlamaMCP.Tests;

/// <summary>
/// Offline unit tests for <see cref="ServerConfig"/>: the constructor normalization
/// rules and the <see cref="ServerConfig.Load(string[], string?)"/> command-line/config-file
/// handling. Each test that touches disk uses a temp file it owns and cleans up.
/// </summary>
public sealed class ServerConfigTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup; a leftover temp file is harmless.
            }
        }
    }

    /// <summary>Writes <paramref name="contents"/> to a unique temp file and returns its path.</summary>
    private string WriteTempConfig(string contents)
    {
        var path = Path.Combine(Path.GetTempPath(), $"llamamcp-tests-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, contents);
        _tempFiles.Add(path);
        return path;
    }

    // ---------- Constructor ----------

    [Fact]
    [Trait("Category", "Unit")]
    public void Ctor_TrimsTrailingSlashFromBaseUrl()
    {
        var cfg = new ServerConfig("http://localhost:8080/", "m", "status.log");

        Assert.Equal("http://localhost:8080", cfg.BaseUrl);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Ctor_TrimsMultipleTrailingSlashes()
    {
        var cfg = new ServerConfig("http://localhost:8080///", "m", "status.log");

        Assert.Equal("http://localhost:8080", cfg.BaseUrl);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Ctor_PreservesModelAndLogPath()
    {
        var cfg = new ServerConfig("http://localhost:8080", "my-model", "my-status.log");

        Assert.Equal("my-model", cfg.Model);
        Assert.Equal("my-status.log", cfg.LogPath);
    }

    // ---------- Load: argument parsing ----------

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_NoArgs_UsesDefaults_WhenNoConfigFileInBaseDirectory()
    {
        // A base directory that does not exist guarantees the appsettings.json
        // lookup misses, so the built-in generic defaults apply — isolated from
        // the real appsettings.json copied next to the test executable.
        var missingBase = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

        var cfg = ServerConfig.Load([], missingBase);

        Assert.Equal(ServerConfig.DefaultBaseUrl, cfg.BaseUrl);
        Assert.Equal(ServerConfig.DefaultModel, cfg.Model);
        Assert.Equal(ServerConfig.DefaultLogPath, cfg.LogPath);
        Assert.Equal(ServerConfig.DefaultToolDescription, cfg.ToolDescription);
        Assert.Equal(ServerConfig.DefaultWaitTimeoutSeconds, cfg.WaitTimeoutSeconds);
        Assert.Equal(ServerConfig.DefaultMaxJobs, cfg.MaxJobs);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_ExplicitConfigFile_AppliesValues()
    {
        var path = WriteTempConfig("""{"baseUrl": "http://remote:9090/", "model": "big", "logPath": "custom.log"}""");

        var cfg = ServerConfig.Load(["--config", path]);

        Assert.Equal("http://remote:9090", cfg.BaseUrl);
        Assert.Equal("big", cfg.Model);
        // Relative log paths resolve against the executable's directory (not the config file's).
        // AppContext.BaseDirectory ends with a trailing separator; GetDirectoryName strips it,
        // so both sides collapse to the same directory here.
        Assert.Equal(Path.GetDirectoryName(AppContext.BaseDirectory), Path.GetDirectoryName(cfg.LogPath));
        Assert.Equal("custom.log", Path.GetFileName(cfg.LogPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_ConfigEqualsSyntax_Works()
    {
        var path = WriteTempConfig("""{"baseUrl": "http://remote:1", "model": "m1"}""");

        var cfg = ServerConfig.Load([$"--config={path}"]);

        Assert.Equal("http://remote:1", cfg.BaseUrl);
        Assert.Equal("m1", cfg.Model);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_PositionalSyntax_Works()
    {
        var path = WriteTempConfig("""{"baseUrl": "http://remote:2", "model": "m2"}""");

        var cfg = ServerConfig.Load([path]);

        Assert.Equal("http://remote:2", cfg.BaseUrl);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_MissingExplicitConfigFile_Throws()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"llamamcp-missing-{Guid.NewGuid():N}.json");

        var ex = Assert.Throws<ServerConfigException>(() => ServerConfig.Load(["--config", missing]));
        Assert.Contains(missing, ex.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_ConfigFlagWithoutValue_Throws()
    {
        Assert.Throws<ServerConfigException>(() => ServerConfig.Load(["--config"]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_InvalidJsonConfigFile_Throws()
    {
        var path = WriteTempConfig("this is not json {{{");

        var ex = Assert.Throws<ServerConfigException>(() => ServerConfig.Load(["--config", path]));
        Assert.Contains(path, ex.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_MissingOptionalKeys_FallsBackToDefaults()
    {
        var path = WriteTempConfig("""{"model": "only-model-set"}""");

        var cfg = ServerConfig.Load(["--config", path]);

        Assert.Equal("only-model-set", cfg.Model);
        Assert.Equal(ServerConfig.DefaultBaseUrl, cfg.BaseUrl);
        Assert.Equal(ServerConfig.DefaultLogPath, cfg.LogPath);
        Assert.Equal(ServerConfig.DefaultToolDescription, cfg.ToolDescription);
        Assert.Equal(ServerConfig.DefaultWaitTimeoutSeconds, cfg.WaitTimeoutSeconds);
        Assert.Equal(ServerConfig.DefaultMaxJobs, cfg.MaxJobs);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_EmptyStringValues_FallBackToDefaults()
    {
        var path = WriteTempConfig("""{"baseUrl": "", "model": "  "}""");

        var cfg = ServerConfig.Load(["--config", path]);

        Assert.Equal(ServerConfig.DefaultBaseUrl, cfg.BaseUrl);
        Assert.Equal(ServerConfig.DefaultModel, cfg.Model);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_IgnoresUnrelatedArguments()
    {
        var path = WriteTempConfig("""{"baseUrl": "http://remote:3", "model": "m3"}""");

        var cfg = ServerConfig.Load(["--verbose", "--unknown-flag", path, "trailing"]);

        Assert.Equal("http://remote:3", cfg.BaseUrl);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_RelativeLogPath_ResolvesAgainstExecutableDirectory()
    {
        var path = WriteTempConfig("""{"logPath": "relative/status.log"}""");

        var cfg = ServerConfig.Load(["--config", path]);

        // Relative log paths resolve against the executable's directory, not the config file's.
        // AppContext.BaseDirectory carries a trailing separator; the resolved path is rooted there.
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "relative", "status.log"), cfg.LogPath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_AbsoluteLogPath_IsKeptAsIs()
    {
        var logPath = Path.Combine(Path.GetTempPath(), $"llamamcp-abs-{Guid.NewGuid():N}.log");
        try
        {
            var escaped = logPath.Replace("\\", "\\\\");
            var path = WriteTempConfig($$"""{"logPath": "{{escaped}}"}""");

            var cfg = ServerConfig.Load(["--config", path]);

            Assert.Equal(logPath, cfg.LogPath);
        }
        finally
        {
            if (File.Exists(logPath))
            {
                File.Delete(logPath);
            }
        }
    }

    // ---------- Async-contract settings: ToolDescription / WaitTimeoutSeconds ----------

    [Fact]
    [Trait("Category", "Unit")]
    public void Ctor_NewSettings_ApplyBuiltInDefaults()
    {
        var cfg = new ServerConfig("http://localhost:8080", "m", "status.log");

        Assert.Equal(ServerConfig.DefaultToolDescription, cfg.ToolDescription);
        Assert.Equal(ServerConfig.DefaultWaitTimeoutSeconds, cfg.WaitTimeoutSeconds);
        Assert.Equal(ServerConfig.DefaultMaxJobs, cfg.MaxJobs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [Trait("Category", "Unit")]
    public void Ctor_WaitTimeoutBelowOne_ClampsToOne(int waitTimeoutSeconds)
    {
        var cfg = new ServerConfig("http://localhost:8080", "m", "status.log", waitTimeoutSeconds: waitTimeoutSeconds);

        Assert.Equal(1, cfg.WaitTimeoutSeconds);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(42, 42)]
    [InlineData(900, 900)]
    [Trait("Category", "Unit")]
    public void Ctor_WaitTimeoutAtOrAboveOne_IsKept(int given, int expected)
    {
        var cfg = new ServerConfig("http://localhost:8080", "m", "status.log", waitTimeoutSeconds: given);

        Assert.Equal(expected, cfg.WaitTimeoutSeconds);
    }

    [Theory]
    [InlineData("  custom description  ", "custom description")] // trimmed
    [InlineData("", null)] // blank falls back to the default
    [InlineData(null, null)]
    [Trait("Category", "Unit")]
    public void Ctor_ToolDescription_IsTrimmedAndBlankFallsBackToDefault(string? given, string? expected)
    {
        var cfg = new ServerConfig("http://localhost:8080", "m", "status.log", toolDescription: given);

        Assert.Equal(expected ?? ServerConfig.DefaultToolDescription, cfg.ToolDescription);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_ConfigFile_AppliesAndNormalizesNewSettings()
    {
        var path = WriteTempConfig("""{"toolDescription": "  custom desc  ", "waitTimeoutSeconds": 42}""");

        var cfg = ServerConfig.Load(["--config", path]);

        Assert.Equal("custom desc", cfg.ToolDescription); // trimmed, like every other string setting
        Assert.Equal(42, cfg.WaitTimeoutSeconds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_ConfigFile_WaitTimeoutBelowOne_ClampsToOne()
    {
        var path = WriteTempConfig("""{"waitTimeoutSeconds": 0}""");

        var cfg = ServerConfig.Load(["--config", path]);

        Assert.Equal(1, cfg.WaitTimeoutSeconds);
    }

    // ---------- Concurrency setting: MaxJobs ----------

    [Fact]
    [Trait("Category", "Unit")]
    public void Ctor_MaxJobs_DefaultsToOne()
    {
        var cfg = new ServerConfig("http://localhost:8080", "m", "status.log");

        Assert.Equal(ServerConfig.DefaultMaxJobs, cfg.MaxJobs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [Trait("Category", "Unit")]
    public void Ctor_MaxJobsBelowOne_ClampsToOne(int maxJobs)
    {
        var cfg = new ServerConfig("http://localhost:8080", "m", "status.log", maxJobs: maxJobs);

        Assert.Equal(1, cfg.MaxJobs);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(900, 900)]
    [Trait("Category", "Unit")]
    public void Ctor_MaxJobsAtOrAboveOne_IsKept(int given, int expected)
    {
        var cfg = new ServerConfig("http://localhost:8080", "m", "status.log", maxJobs: given);

        Assert.Equal(expected, cfg.MaxJobs);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_ConfigFile_MaxJobs_AppliesAndNormalizes()
    {
        var path = WriteTempConfig("""{"maxjobs": 4}""");

        var cfg = ServerConfig.Load(["--config", path]);

        Assert.Equal(4, cfg.MaxJobs); // binding is case-insensitive, like every other key
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_ConfigFile_MaxJobsBelowOne_ClampsToOne()
    {
        var path = WriteTempConfig("""{"MaxJobs": 0}""");

        var cfg = ServerConfig.Load(["--config", path]);

        Assert.Equal(1, cfg.MaxJobs);
    }

    // ---------- Response-buffer setting: MaxResponseBufferSizeBytes ----------

    [Fact]
    [Trait("Category", "Unit")]
    public void Ctor_MaxResponseBufferSizeBytes_DefaultsTo64MiB()
    {
        var cfg = new ServerConfig("http://localhost:8080", "m", "status.log");

        Assert.Equal(64L * 1024 * 1024, cfg.MaxResponseBufferSizeBytes);
        Assert.Equal(ServerConfig.DefaultMaxResponseBufferSizeBytes, cfg.MaxResponseBufferSizeBytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(long.MinValue)]
    [Trait("Category", "Unit")]
    public void Ctor_MaxResponseBufferSizeBytesBelowOne_ClampsToDefault(long maxResponseBufferSizeBytes)
    {
        var cfg = new ServerConfig("http://localhost:8080", "m", "status.log", maxResponseBufferSizeBytes: maxResponseBufferSizeBytes);

        Assert.Equal(ServerConfig.DefaultMaxResponseBufferSizeBytes, cfg.MaxResponseBufferSizeBytes);
    }

    [Theory]
    [InlineData(1024, 1024)]
    [InlineData(64L * 1024 * 1024, 64L * 1024 * 1024)]
    [InlineData(1L * 1024 * 1024 * 1024, 1L * 1024 * 1024 * 1024)]
    [Trait("Category", "Unit")]
    public void Ctor_MaxResponseBufferSizeBytesAtOrAboveOne_IsKept(long given, long expected)
    {
        var cfg = new ServerConfig("http://localhost:8080", "m", "status.log", maxResponseBufferSizeBytes: given);

        Assert.Equal(expected, cfg.MaxResponseBufferSizeBytes);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_ConfigFile_MaxResponseBufferSizeBytes_AppliesAndNormalizes()
    {
        var path = WriteTempConfig("""{"maxresponsebuffersizebytes": 4096}""");

        var cfg = ServerConfig.Load(["--config", path]);

        Assert.Equal(4096, cfg.MaxResponseBufferSizeBytes); // binding is case-insensitive, like every other key
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_ConfigFile_MaxResponseBufferSizeBytesBelowOne_ClampsToDefault()
    {
        var path = WriteTempConfig("""{"MaxResponseBufferSizeBytes": 0}""");

        var cfg = ServerConfig.Load(["--config", path]);

        Assert.Equal(ServerConfig.DefaultMaxResponseBufferSizeBytes, cfg.MaxResponseBufferSizeBytes);
    }
}