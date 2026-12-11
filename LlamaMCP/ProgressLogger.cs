namespace LlamaMCP;

/// <summary>
/// Sink for timestamped progress lines emitted while a completion is running.
/// Kept as an interface so unit tests can capture progress without touching disk.
/// </summary>
public interface IProgressLogger
{
    Task LogAsync(string message);
}

/// <summary>Appends timestamped lines to the configured log file (<see cref="ServerConfig.LogPath"/>).</summary>
public sealed class FileProgressLogger : IProgressLogger
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileProgressLogger(string path)
    {
        _path = path;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    public async Task LogAsync(string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}";
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await File.AppendAllTextAsync(_path, line).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>Collects progress lines in memory; used by unit tests.</summary>
public sealed class InMemoryProgressLogger : IProgressLogger
{
    private readonly List<string> _entries = new();
    private readonly object _lock = new();

    public IReadOnlyList<string> Entries
    {
        get
        {
            lock (_lock)
            {
                return _entries.ToList();
            }
        }
    }

    public Task LogAsync(string message)
    {
        lock (_lock)
        {
            _entries.Add(message);
        }

        return Task.CompletedTask;
    }
}