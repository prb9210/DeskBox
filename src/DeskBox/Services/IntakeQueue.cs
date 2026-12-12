using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// 待整理队列（本机）。
///
/// 为什么放本机而不是资料库：队列描述的是「这台机器的桌面上还躺着什么」，
/// 另一台机器既看不见也管不着；放进资料库会被坚果云同步过去，出现两条
/// 都指向 C:\Users\...\Desktop 的死记录。已归位的记录只留 7 天 / 50 条，
/// 够撤销与回看，不会越滚越大。
///
/// 全部用 <see cref="JsonNode"/> 读写：仓库有 JsonSerializer 调用点基线，
/// 多一个 reflection 调用点就红。
/// </summary>
public sealed class IntakeQueue
{
    private const int KeepDoneDays = 7;
    private const int KeepDoneMax = 50;
    private const string StoreName = "intake-queue.json";

    private readonly string _storePath;
    private readonly List<IntakeItem> _items = new();
    private readonly object _gate = new();

    public IntakeQueue(string? dataDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(dataDirectory)
            ? DeskBoxDataPathService.Current.DataDirectory
            : dataDirectory;
        _storePath = Path.Combine(dir, StoreName);
    }

    public string StorePath => _storePath;

    /// <summary>队列里的全部记录（含已完成），按检测时间倒序。</summary>
    public IReadOnlyList<IntakeItem> All
    {
        get
        {
            lock (_gate)
            {
                return _items.ToList();
            }
        }
    }

    /// <summary>还等着整理的，最新的在前。</summary>
    public IReadOnlyList<IntakeItem> Pending =>
        All.Where(i => string.Equals(i.State, "pending", StringComparison.Ordinal))
            .OrderByDescending(i => i.DetectedAt, StringComparer.Ordinal)
            .ToList();

    public int PendingCount => Pending.Count;

    public async Task LoadAsync()
    {
        List<IntakeItem> loaded = await ResilientJsonStore.LoadAsync(
            _storePath,
            Parse,
            () => new List<IntakeItem>(),
            "IntakeQueue");

        lock (_gate)
        {
            _items.Clear();
            _items.AddRange(Prune(loaded));
        }
    }

    private static readonly HashSet<string> IgnoredNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini", "thumbs.db",
    };

    private static readonly HashSet<string> IgnoredExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".temp", ".part", ".crdownload", ".partial", ".download",
        // 快捷方式/网址是桌面常驻物，不是待归档资料；列进队列只会把它撑长，
        // 用户也从来不会把「某某 - 快捷方式.lnk」归进资料库。
        ".lnk", ".url", ".website", ".ink",
    };

    /// <summary>
    /// 队列唯一的忽略口径：watcher、SyncDesktop、界面刷新三处都走这里，
    /// 免得一边过滤一边漏（曾经出现过 watcher 送进来的 .lnk 一直留在列表里）。
    /// </summary>
    public static bool ShouldIgnore(string name)
    {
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

    /// <summary>
    /// 把桌面「此刻已有的」文件补进队列。
    ///
    /// 只等 watcher 是不够的：程序后装、或者用户先把文件丢到桌面再打开窗口，
    /// 队列里就只有打开之后新来的那几个 —— 用户看到空窗口会以为整理没生效
    /// （这正是「点了整理桌面却什么都没进待整理区」的观感来源之一）。
    /// 已在队列里的同一路径会 Enqueue 去重，重复调用安全。
    /// </summary>
    public int SyncDesktop(string desktopPath)
    {
        if (string.IsNullOrWhiteSpace(desktopPath) || !Directory.Exists(desktopPath))
        {
            return 0;
        }

        int added = 0;
        try
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(desktopPath))
            {
                string name = Path.GetFileName(path);
                if (ShouldIgnore(name))
                {
                    continue;
                }

                bool isFolder = Directory.Exists(path);
                long size = 0;
                if (!isFolder)
                {
                    try
                    {
                        size = new FileInfo(path).Length;
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }

                if (Enqueue(path, isFolder, size) is not null)
                {
                    added++;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return added;
    }

    /// <summary>
    /// 把桌面上新出现的文件/文件夹收进队列。已在队列里的同一路径直接跳过
    /// （桌面 watcher 对同一文件会重复报 Created/Changed）。
    /// </summary>
    public IntakeItem? Enqueue(string path, bool isFolder, long size)
    {
        string full = Path.GetFullPath(path);
        if (ShouldIgnore(Path.GetFileName(full)))
        {
            return null;
        }

        lock (_gate)
        {
            IntakeItem? existing = _items.FirstOrDefault(
                i => string.Equals(i.Path, full, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                // 已经整理过（done）的文件又回到桌面：必须重新排进队列，否则它
                // 被那条 old 记录挡住，永远进不来（撤销/重新保存都会踩到）。
                // skipped 是用户明确说「先不整理」，保持跳过，不去打扰他。
                if (string.Equals(existing.State, "done", StringComparison.Ordinal))
                {
                    existing.State = "pending";
                    existing.Kind = isFolder ? "folder" : "file";
                    existing.Size = size;
                    existing.DetectedAt = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
                    existing.Suggest = string.Empty;
                    existing.SuggestReason = string.Empty;
                    return existing;
                }

                // 同名的还在排队 / 已被跳过：去重，不再重复登记。
                return null;
            }

            var item = new IntakeItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Path = full,
                Name = Path.GetFileName(full),
                Kind = isFolder ? "folder" : "file",
                Size = size,
                DetectedAt = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                State = "pending",
            };
            _items.Add(item);
            return item;
        }
    }

    public void MarkState(string id, string state)
    {
        lock (_gate)
        {
            IntakeItem? item = _items.FirstOrDefault(i => i.Id == id);
            if (item is not null)
            {
                item.State = state;
            }
        }
    }

    public void Remove(string id)
    {
        lock (_gate)
        {
            _items.RemoveAll(i => i.Id == id);
        }
    }

    /// <summary>把队列里已经没有对应文件的条目清掉（用户直接在桌面删了）。</summary>
    public int DropMissing()
    {
        lock (_gate)
        {
            int removed = _items.RemoveAll(i =>
                string.Equals(i.State, "pending", StringComparison.Ordinal) &&
                !File.Exists(i.Path) && !Directory.Exists(i.Path));
            return removed;
        }
    }

    public async Task SaveAsync()
    {
        string json;
        lock (_gate)
        {
            var array = new JsonArray();
            // 走 ICollection<JsonNode?> 的显式实现：JsonArray.Add<T>(T) 带
            // RequiresUnreferencedCode/RequiresDynamicCode，AOT 零售发布会红（IL2026/IL3050）。
            ICollection<JsonNode?> sink = array;
            foreach (IntakeItem item in _items)
            {
                sink.Add(new JsonObject
                {
                    ["id"] = item.Id,
                    ["path"] = item.Path,
                    ["name"] = item.Name,
                    ["kind"] = item.Kind,
                    ["size"] = item.Size,
                    ["detected_at"] = item.DetectedAt,
                    ["state"] = item.State,
                    ["suggest"] = item.Suggest,
                    ["suggest_reason"] = item.SuggestReason,
                });
            }

            var root = new JsonObject
            {
                ["version"] = 1,
                ["items"] = array,
            };
            json = root.ToJsonString();
        }

        await ResilientJsonStore.SaveAsync(_storePath, json);
    }

    /// <summary>解析失败一律当空队列：队列丢了最多重扫一遍桌面，不该让程序起不来。</summary>
    private static List<IntakeItem> Parse(string json)
    {
        var list = new List<IntakeItem>();
        JsonNode? root = JsonNode.Parse(json);
        if (root?["items"] is not JsonArray array)
        {
            return list;
        }

        foreach (JsonNode? node in array)
        {
            if (node is not JsonObject obj)
            {
                continue;
            }

            string path = Str(obj, "path");
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            list.Add(new IntakeItem
            {
                Id = Str(obj, "id"),
                Path = path,
                Name = Str(obj, "name"),
                Kind = Str(obj, "kind") is { Length: > 0 } k ? k : "file",
                Size = Long(obj, "size"),
                DetectedAt = Str(obj, "detected_at"),
                State = Str(obj, "state") is { Length: > 0 } s ? s : "pending",
                Suggest = Str(obj, "suggest"),
                SuggestReason = Str(obj, "suggest_reason"),
            });
        }

        return list;
    }

    /// <summary>已完成/已跳过的记录只留最近 7 天与 50 条。</summary>
    private static List<IntakeItem> Prune(List<IntakeItem> items)
    {
        DateTimeOffset cutoff = DateTimeOffset.Now.AddDays(-KeepDoneDays);
        var done = items
            .Where(i => !string.Equals(i.State, "pending", StringComparison.Ordinal))
            .Where(i => DateTimeOffset.TryParse(i.DetectedAt, out DateTimeOffset at) && at >= cutoff)
            .OrderByDescending(i => i.DetectedAt, StringComparer.Ordinal)
            .Take(KeepDoneMax)
            .ToList();

        var keep = new HashSet<string>(done.Select(i => i.Id), StringComparer.Ordinal);
        return items
            .Where(i => string.Equals(i.State, "pending", StringComparison.Ordinal) || keep.Contains(i.Id))
            .ToList();
    }

    private static string Str(JsonObject obj, string key)
    {
        try
        {
            return obj[key]?.GetValue<string>() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static long Long(JsonObject obj, string key)
    {
        try
        {
            return obj[key]?.GetValue<long>() ?? 0;
        }
        catch
        {
            return 0;
        }
    }
}
