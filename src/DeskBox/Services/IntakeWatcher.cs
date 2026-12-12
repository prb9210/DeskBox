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
/// 1.11.3 起「按规则自动把文件收进格子」那条链路已整体移除：程序不再自己判定落点，
/// 桌面上的东西只有用户在待整理区点了目录才会动。这里只做只读登记，永远不搬。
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

    // 事件监听可能在被同步/重定向的桌面上"悄悄死掉"（缓冲区溢出、瞬时报错、
    // Recover 也失败），此后桌面再丢文件就永远进不来，只能重启程序才恢复。
    // 这个周期补扫是兜底：不管监听活着没活着，每分钟把桌面重新枚举一遍，
    // 新文件最多晚 60 秒进队列，不再依赖重启。
    private const int RescanMilliseconds = 60 * 1000;

    private readonly IntakeQueue _queue;
    private readonly string _desktopPath;
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _timer;
    private readonly Timer _rescanTimer;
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
        _rescanTimer = new Timer(OnRescan, null, Timeout.Infinite, Timeout.Infinite);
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
        _rescanTimer.Change(RescanMilliseconds, RescanMilliseconds);

        // 启动先补扫一次：程序先装/监听没起来时，桌面已有的文件也要进队列。
        _ = Task.Run(Rescan);
    }

    /// <summary>
    /// 周期全量补扫：枚举桌面、把队列里还没有的文件登记进去。
    ///
    /// 这是事件监听失效时的唯一兜底。它同时顺手把死掉的 FileSystemWatcher
    /// 重新打开一次（Recover 失败后 EnableRaisingEvents 可能一直是 false），
    /// 所以既保证「文件一定会进来」，又在条件恢复时让实时监听自己活过来。
    /// </summary>
    private void OnRescan(object? state) => _ = Task.Run(Rescan);

    private void Rescan()
    {
        if (_disposed)
        {
            return;
        }

        // 自愈：监听被关掉（上一次 Recover 抛异常）就再试一次。
        try
        {
            if (!_watcher.EnableRaisingEvents)
            {
                _watcher.EnableRaisingEvents = true;
                App.Log("[IntakeWatcher] event watcher re-armed by periodic rescan");
            }
        }
        catch (Exception ex)
        {
            App.Log($"[IntakeWatcher] re-arm failed (rescan still covers it): {ex.Message}");
        }

        bool added = false;
        try
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(_desktopPath))
            {
                if (ShouldIgnore(path))
                {
                    continue;
                }

                try
                {
                    bool isFolder = Directory.Exists(path);
                    var info = new FileInfo(path);
                    if (!info.Exists && !isFolder)
                    {
                        continue;
                    }

                    long size = isFolder ? 0 : info.Length;
                    IntakeItem? item = _queue.Enqueue(path, isFolder, size);
                    if (item is null)
                    {
                        continue;
                    }

                    added = true;
                    ItemQueued?.Invoke(this, new IntakeQueuedItem(item.Path, item.Name, isFolder));
                }
                catch (Exception ex)
                {
                    App.Log($"[IntakeWatcher] rescan item '{path}' failed: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[IntakeWatcher] rescan failed for '{_desktopPath}': {ex.Message}");
        }

        if (added)
        {
            _ = SaveQueueAsync();
        }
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

    /// <summary>
    /// 临时文件、系统文件、隐藏文件、快捷方式不进队列。
    /// 口径统一在 <see cref="IntakeQueue.ShouldIgnore"/>，别在这里另立一套。
    /// </summary>
    private static bool ShouldIgnore(string path) =>
        IntakeQueue.ShouldIgnore(Path.GetFileName(path));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Dispose();
        _rescanTimer.Dispose();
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
