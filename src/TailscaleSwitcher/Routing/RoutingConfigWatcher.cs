using System.Security.Cryptography;

namespace TailscaleSwitcher.Routing;

/// <summary>Снимок содержимого файла на диске: позволяет надёжно отличить внешнюю правку от собственного сохранения.</summary>
public readonly record struct FileStamp(bool Exists, string ContentHash)
{
    public static FileStamp Read(string path)
    {
        if (!File.Exists(path)) return new(false, "");
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                return new(true, Convert.ToHexString(SHA256.HashData(bytes)));
            }
            catch (FileNotFoundException)
            {
                return new(false, "");
            }
            catch (DirectoryNotFoundException)
            {
                return new(false, "");
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(25);
            }
            catch
            {
                return new(false, "");
            }
        }
        return new(false, "");
    }
}

/// <summary>
/// Следит за routing.json на диске (включая атомарную замену через File.Move).
/// Фильтрует собственные сохранения через FileStamp и схлопывает серии событий (debounce).
/// </summary>
public sealed class RoutingConfigWatcher : IDisposable
{
    private readonly string _path;
    private readonly string _fileName;
    private readonly int _debounceMs;
    private readonly object _gate = new();
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _debounce;

    private FileStamp _knownStamp;
    private bool _disposed;

    public event Action? ExternalChangeDetected;

    public RoutingConfigWatcher(string path, int debounceMs = 150)
    {
        _path = Path.GetFullPath(path);
        _fileName = Path.GetFileName(_path);
        _debounceMs = Math.Max(20, debounceMs);
        _knownStamp = FileStamp.Read(_path);

        var dir = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(dir);

        _debounce = new Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);
        _watcher = new FileSystemWatcher(dir)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true
        };
        _watcher.Changed += OnFsEvent;
        _watcher.Created += OnFsEvent;
        _watcher.Renamed += OnRenamed;
        _watcher.Deleted += OnFsEvent;
    }

    /// <summary>Фиксирует текущее состояние файла как известное (после Load/Save этого процесса).</summary>
    public void MarkSynced()
    {
        var stamp = FileStamp.Read(_path);
        lock (_gate) _knownStamp = stamp;
    }

    /// <summary>Возвращает true, если файл на диске изменился с момента последнего MarkSynced().</summary>
    public bool HasExternalChange()
    {
        var current = FileStamp.Read(_path);
        lock (_gate) return current != _knownStamp;
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e)
    {
        if (!string.Equals(e.Name, _fileName, StringComparison.OrdinalIgnoreCase)) return;
        ScheduleDebounce();
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        if (!string.Equals(e.Name, _fileName, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(e.OldName, _fileName, StringComparison.OrdinalIgnoreCase))
            return;
        ScheduleDebounce();
    }

    private void ScheduleDebounce()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _debounce.Change(_debounceMs, Timeout.Infinite);
        }
    }

    private void OnDebounceElapsed(object? _)
    {
        bool changed;
        var current = FileStamp.Read(_path);
        lock (_gate)
        {
            if (_disposed) return;
            changed = current != _knownStamp;
            if (changed) _knownStamp = current;
        }
        if (changed) ExternalChangeDetected?.Invoke();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _debounce.Dispose();
        }
    }
}
