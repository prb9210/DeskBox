using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>一条刚被收进队列的记录（给界面/角标刷新用）。</summary>
public sealed record IntakeQueuedItem(string Path, string Name, bool IsFolder);

/// <summary>
/// 桌面监听：发现新文件/文件夹就登记进待整理队列，**不动它**。
///
/// 为什么不复用 DesktopAutoOrganizationWatcher：那个类是「按规则把文件收进格子」
/// 的整条链路（规则解析、稳定探测、目标不可用退避），和这里的诉求完全不同。
/// 在这里另起一个只读监听，比往那条链路里塞分支安全 —— 那条线动一次就要重测
/// 十几条既有行为（铁律：只增不改）。
///
/// 稳定性判断：文件刚创建时 Size 会一直变，直接入队会把半截文件也收进来。
/// 这里用一个 600ms 的轮询表：大小与修改时间连续两次相同、且距首次发现超过
/// 1.2 秒，才算写完。
/// </summary>
public sealed class IntakeWatcher : IDisposable
{
    private const int TickMilliseconds = 600;
    private const int SettleMilliseconds = 1200;
    private const int WatcherBufferSize = 64 * 1024;

    private static readonly HashSet<string> IgnoredNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini", "thumbs.db",
    };

    private static readonly HashSet<string> IgnoredExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".temp", ".part", ".crdownload", ".partial", ".download",
    };

    private readonly IntakeQueue _queue;
    private readonly string _desktopPath;
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _timer;
    private readonly Dictionary<string, Probe> _probes = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private bool _disposed;
    private bool _saving;

    public IntakeWatcher(IntakeQueue queue, string? desktopPath = null)
    {
        _queue = queue;
        _desktopPath = string.IsNullOrWhiteSpace(desktopPath)
            ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            : desktopPath;

        Directory.CreateDirectory(_desktopPath);
        _watcher = new FileSystemWatcher(_desktopPath)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                           NotifyFilters.Size | NotifyFilters.LastWrite,
            InternalBufferSize = WatcherBufferSize,
            EnableRaisingEvents = false,
        };
        _watcher.Created += OnChanged;
        _watcher.Changed += OnChanged;
        _watcher.Renamed += OnRenamed;
        _watcher.Error += (_, _) => Recover();

        _timer = new Timer(OnTick, null, Timeout.Infinite, Timeout.Infinite);
    }

    public event EventHandler<IntakeQueuedItem>? ItemQueued;

    public void Start()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            App.Log($"[IntakeWatcher] Start failed: {ex}");
        }

        _timer.Change(TickMilliseconds, TickMilliseconds);
    }

    private void OnChanged(object sender, FileSystemEventArgs e) => Track(e.FullPath);

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        Track(e.FullPath);
        lock (_gate)
        {
            _probes.Remove(e.OldFullPath);
        }
    }

    /// <summary>只记「发现了」，真正入队等稳定性判定过了再走。</summary>
    private void Track(string path)
    {
        if (_disposed || ShouldIgnore(path))
        {
            return;
        }

        try
        {
            var info = new FileInfo(path);
            bool isDir = Directory.Exists(path);
            if (!info.Exists && !isDir)
            {
                return;
            }

            lock (_gate)
            {
                if (_probes.TryGetValue(path, out Probe? probe))
                {
                    probe.Size = isDir ? 0 : info.Length;
                    probe.LastWriteUtc = isDir ? DateTime.MinValue : info.LastWriteTimeUtc;
                    probe.LastSeenUtc = DateTime.UtcNow;
                    probe.IsFolder = isDir;
                }
                else
                {
                    _probes[path] = new Probe
                    {
                        FirstSeenUtc = DateTime.UtcNow,
                        LastSeenUtc = DateTime.UtcNow,
                        Size = isDir ? 0 : info.Length,
                        LastWriteUtc = isDir ? DateTime.MinValue : info.LastWriteTimeUtc,
                        IsFolder = isDir,
                    };
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[IntakeWatcher] Track failed for '{path}': {ex.Message}");
        }
    }

    private void OnTick(object? state)
    {
        if (_disposed)
        {
            return;
        }

        DateTime now = DateTime.UtcNow;
        List<(string Path, Probe Probe)> ready = new();
        lock (_gate)
        {
            foreach (KeyValuePair<string, Probe> pair in _probes.ToList())
            {
                Probe probe = pair.Value;
                bool settled = (now - probe.FirstSeenUtc).TotalMilliseconds >= SettleMilliseconds &&
                               (now - probe.LastSeenUtc).TotalMilliseconds >= TickMilliseconds;
                if (probe.LastSeenUtc == probe.LastConfirmedUtc)
                {
                    // 这一轮没有新变化，才算写完
                    if (settled)
                    {
                        ready.Add((pair.Key, probe));
                        _probes.Remove(pair.Key);
                    }

                    continue;
                }

                probe.LastConfirmedUtc = probe.LastSeenUtc;

                // 已经稳定很久却没等到下一轮变化的，也放行（有些写入不再触发事件）
                if ((now - probe.LastSeenUtc).TotalMilliseconds >= SettleMilliseconds)
                {
                    ready.Add((pair.Key, probe));
                    _probes.Remove(pair.Key);
                }
            }
        }

        foreach ((string path, Probe probe) in ready)
        {
            IntakeItem? item = _queue.Enqueue(path, probe.IsFolder, probe.Size);
            if (item is null)
            {
                continue;
            }

            ItemQueued?.Invoke(this, new IntakeQueuedItem(item.Path, item.Name, probe.IsFolder));
        }

        if (ready.Count > 0)
        {
            _ = SaveQueueAsync();
        }
    }

    private async Task SaveQueueAsync()
    {
        if (_saving)
        {
            return;
        }

        _saving = true;
        try
        {
            await _queue.SaveAsync();
        }
        catch (Exception ex)
        {
            App.Log($"[IntakeWatcher] Save failed: {ex}");
        }
        finally
        {
            _saving = false;
        }
    }

    private void Recover()
    {
        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            App.Log($"[IntakeWatcher] Recover failed: {ex}");
        }
    }

    /// <summary>临时文件、系统文件、隐藏文件不进队列：这些是别的程序的工作产物。</summary>
    private static bool ShouldIgnore(string path)
    {
        string name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name) ||
            name.StartsWith("~$", StringComparison.Ordinal) ||
            name.StartsWith('.'))
        {
            return true;
        }

        if (IgnoredNames.Contains(name))
        {
            return true;
        }

        string ext = Path.GetExtension(name);
        return !string.IsNullOrEmpty(ext) && IgnoredExtensions.Contains(ext);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Dispose();
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
    }

    private sealed class Probe
    {
        public DateTime FirstSeenUtc { get; init; }

        public DateTime LastSeenUtc { get; set; }

        public DateTime LastConfirmedUtc { get; set; } = DateTime.MinValue;

        public long Size { get; set; }

        public DateTime LastWriteUtc { get; set; }

        public bool IsFolder { get; set; }
    }
}
