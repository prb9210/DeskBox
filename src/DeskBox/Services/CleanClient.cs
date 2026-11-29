using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DeskBox.Services;

/// <summary>扫描出来的一个可清理项（引擎 /api/clean/scan 的 items[]）。</summary>
public sealed class CleanItem
{
    public string ItemId { get; init; } = string.Empty;
    public string ItemName { get; init; } = string.Empty;
    public string Group { get; init; } = string.Empty;
    public int Risk { get; init; }
    public string RiskLabel { get; init; } = string.Empty;
    public long Bytes { get; init; }
    public int Files { get; init; }
    public int Paths { get; init; }
    public bool DefaultOn { get; init; }
    public bool AutoOk { get; init; }
    public bool NeedsAdmin { get; init; }
    public bool Deletable { get; init; }
    public int RetentionDays { get; init; }
    public string Note { get; init; } = string.Empty;

    public string SizeLabel => CleanClient.FormatBytes(Bytes);

    /// <summary>行内的补充说明：保留期 / 需要管理员 / 只读。</summary>
    public string Hint
    {
        get
        {
            var parts = new List<string>(3);
            if (RetentionDays > 0)
            {
                parts.Add($"只删 {RetentionDays} 天前的");
            }
            if (NeedsAdmin)
            {
                parts.Add("需要管理员");
            }
            if (!Deletable)
            {
                parts.Add("只读，不删除");
            }
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>磁盘用量（引擎算好的，界面不自己调 Win32）。</summary>
public sealed class CleanDisk
{
    public string Drive { get; init; } = string.Empty;
    public long Total { get; init; }
    public long Free { get; init; }
    public long Used { get; init; }
    public string FreeLabel { get; init; } = string.Empty;
    public bool LowSpace { get; init; }

    public double UsedPercent => Total <= 0 ? 0 : Math.Clamp(Used * 100.0 / Total, 0, 100);
    public string TotalLabel => CleanClient.FormatBytes(Total);
    public string UsedLabel => CleanClient.FormatBytes(Used);
}

public sealed class CleanScanResult
{
    public bool Reachable { get; init; }
    public string Error { get; init; } = string.Empty;
    public IReadOnlyList<CleanItem> Items { get; init; } = Array.Empty<CleanItem>();
    public CleanDisk Disk { get; init; } = new();
    public long TotalBytes { get; init; }
    public int TotalFiles { get; init; }
    public int PlanCount { get; init; }
    public long PlanBytes { get; init; }
    public int ProtectHit { get; init; }
    public int Inaccessible { get; init; }
    public string TotalLabel => CleanClient.FormatBytes(TotalBytes);
}

public sealed class CleanApplyResult
{
    public bool Reachable { get; init; }
    public string Error { get; init; } = string.Empty;
    public bool DryRun { get; init; }
    public int Deleted { get; init; }
    public long Freed { get; init; }
    public int Files { get; init; }
    public int Skipped { get; init; }
    public int PendingReboot { get; init; }
    public long PendingRebootBytes { get; init; }
    public int FailureCount { get; init; }
    public string FreedLabel => CleanClient.FormatBytes(Freed);
}

public sealed class CleanSlimKind
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Desc { get; init; } = string.Empty;
    public bool NeedsAdmin { get; init; }
    public bool Danger { get; init; }
    public string Confirm { get; init; } = string.Empty;
}

public sealed class CleanSlimStatus
{
    public string Id { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool Running { get; init; }
    public int Progress { get; init; }
    public string Stage { get; init; } = string.Empty;
    public IReadOnlyList<string> Output { get; init; } = Array.Empty<string>();
    public string Err { get; init; } = string.Empty;
    public bool NeedsAdmin { get; init; }

    public bool NeedsElevation => NeedsAdmin && !string.IsNullOrEmpty(Err);
}

/// <summary>
/// 系统盘清理的引擎客户端。
///
/// 和 CompanionClient 一样：全部走 JsonDocument（Native AOT 会裁掉反射式反序列化），
/// 所有调用失败软着陆——引擎没起来时界面显示「引擎未运行」，不抛异常给用户。
///
/// 一条硬规矩：**只传项目 ID，从不传路径**。删什么由引擎决定，界面被改坏也删不到系统目录。
/// </summary>
/// <summary>定时清理的策略（引擎那边落盘，界面只负责展示与修改）。</summary>
public sealed class CleanPolicy
{
    public bool Enabled { get; set; }
    public int Weekday { get; set; } = 1;
    public int Hour { get; set; } = 12;
    public int Minute { get; set; }
    public int MinFreeGB { get; set; } = 20;
    public int WindowMin { get; set; } = 360;
}

public sealed class CleanSchedule
{
    public bool Reachable { get; init; }
    public CleanPolicy Policy { get; init; } = new();
    public DateTimeOffset? LastRun { get; init; }
    public long LastFreed { get; init; }
    public string LastErr { get; init; } = string.Empty;
}

public static class CleanClient
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(180)
    };

    private static string BaseUrl => CompanionClient.BaseUrl;

    public static async Task<CleanScanResult> ScanAsync(
        bool autoOnly = false,
        CancellationToken cancellationToken = default)
    {
        string url = BaseUrl + "/api/clean/scan?report=0" + (autoOnly ? "&auto=1" : string.Empty);
        try
        {
            using HttpResponseMessage response = await Http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new CleanScanResult { Reachable = false, Error = $"引擎返回 {(int)response.StatusCode}" };
            }
            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            JsonElement report = root.TryGetProperty("report", out JsonElement r) ? r : default;

            var items = new List<CleanItem>();
            if (report.ValueKind == JsonValueKind.Object &&
                report.TryGetProperty("items", out JsonElement array) &&
                array.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement node in array.EnumerateArray())
                {
                    items.Add(ReadItem(node));
                }
            }

            return new CleanScanResult
            {
                Reachable = true,
                Items = items,
                Disk = ReadDisk(root),
                TotalBytes = GetLong(report, "totalBytes"),
                TotalFiles = GetInt(report, "totalFiles"),
                PlanCount = GetInt(root, "planCount"),
                PlanBytes = GetLong(root, "planBytes"),
                ProtectHit = GetInt(report, "protectHit"),
                Inaccessible = GetInt(report, "inaccessible")
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new CleanScanResult { Reachable = false, Error = ex.Message };
        }
    }

    /// <summary>
    /// 执行清理。dryRun=true 时只预演（引擎不会碰磁盘），界面用它先算给用户看。
    /// </summary>
    public static async Task<CleanApplyResult> ApplyAsync(
        IReadOnlyList<string> itemIds,
        bool dryRun,
        CancellationToken cancellationToken = default)
    {
        var payload = new StringBuilder();
        payload.Append("{\"itemIds\":[");
        for (int i = 0; i < itemIds.Count; i++)
        {
            if (i > 0)
            {
                payload.Append(',');
            }
            payload.Append(Quote(itemIds[i]));
        }
        payload.Append("],\"dryRun\":").Append(dryRun ? "true" : "false").Append('}');

        try
        {
            using var content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json");
            using HttpResponseMessage response =
                await Http.PostAsync(BaseUrl + "/api/clean/apply", content, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new CleanApplyResult { Reachable = false, Error = $"引擎返回 {(int)response.StatusCode}" };
            }
            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            JsonElement result = root.TryGetProperty("result", out JsonElement r) ? r : default;

            int failures = 0;
            if (result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("failures", out JsonElement fa) &&
                fa.ValueKind == JsonValueKind.Array)
            {
                failures = fa.GetArrayLength();
            }

            return new CleanApplyResult
            {
                Reachable = true,
                DryRun = GetBool(result, "dryRun"),
                Deleted = GetInt(result, "deleted"),
                Freed = GetLong(result, "freed"),
                Files = GetInt(result, "files"),
                Skipped = GetInt(result, "skipped"),
                PendingReboot = GetInt(result, "pendingReboot"),
                PendingRebootBytes = GetLong(result, "pendingRebootBytes"),
                FailureCount = failures
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new CleanApplyResult { Reachable = false, Error = ex.Message };
        }
    }

    /// <summary>瘦身按钮清单（分析 / 清理更新残留 / 深度清理 / 休眠 / 还原点）。</summary>
    public static async Task<IReadOnlyList<CleanSlimKind>> GetSlimKindsAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            using HttpResponseMessage response =
                await Http.GetAsync(BaseUrl + "/api/clean/meta", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Array.Empty<CleanSlimKind>();
            }
            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(json);
            var list = new List<CleanSlimKind>();
            if (document.RootElement.TryGetProperty("kinds", out JsonElement kinds) &&
                kinds.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement node in kinds.EnumerateArray())
                {
                    list.Add(new CleanSlimKind
                    {
                        Id = GetString(node, "id"),
                        Name = GetString(node, "name"),
                        Desc = GetString(node, "desc"),
                        NeedsAdmin = GetBool(node, "needsAdmin"),
                        Danger = GetBool(node, "danger"),
                        Confirm = GetString(node, "confirm")
                    });
                }
            }
            return list;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return Array.Empty<CleanSlimKind>();
        }
    }

    public static async Task<CleanSlimStatus> StartSlimAsync(
        string kind,
        CancellationToken cancellationToken = default)
    {
        try
        {
            string body = "{\"kind\":" + Quote(kind) + "}";
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using HttpResponseMessage response =
                await Http.PostAsync(BaseUrl + "/api/clean/slim", content, cancellationToken).ConfigureAwait(false);
            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new CleanSlimStatus { Err = json, Kind = kind };
            }
            return ReadSlimStatus(json);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new CleanSlimStatus { Err = ex.Message, Kind = kind };
        }
    }

    public static async Task<CleanSlimStatus> SlimStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using HttpResponseMessage response =
                await Http.GetAsync(BaseUrl + "/api/clean/slim/status", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new CleanSlimStatus();
            }
            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ReadSlimStatus(json);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new CleanSlimStatus { Err = ex.Message };
        }
    }

    public static async Task<bool> CancelSlimAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await Http
                .PostAsync(BaseUrl + "/api/clean/slim/cancel", content, cancellationToken)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }


    public static async Task<CleanSchedule> GetScheduleAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using HttpResponseMessage response =
                await Http.GetAsync(BaseUrl + "/api/clean/schedule", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new CleanSchedule { Reachable = false };
            }
            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            JsonElement policyNode = root.TryGetProperty("policy", out JsonElement p) ? p : default;
            JsonElement stateNode = root.TryGetProperty("state", out JsonElement st) ? st : default;

            DateTimeOffset? lastRun = null;
            string raw = GetString(stateNode, "lastRun");
            if (!string.IsNullOrEmpty(raw) &&
                DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed))
            {
                lastRun = parsed.ToLocalTime();
            }

            return new CleanSchedule
            {
                Reachable = true,
                Policy = new CleanPolicy
                {
                    Enabled = GetBool(policyNode, "enabled"),
                    Weekday = GetInt(policyNode, "weekday"),
                    Hour = GetInt(policyNode, "hour"),
                    Minute = GetInt(policyNode, "minute"),
                    MinFreeGB = GetInt(policyNode, "minFreeGb"),
                    WindowMin = GetInt(policyNode, "windowMin")
                },
                LastRun = lastRun,
                LastFreed = GetLong(stateNode, "lastFreed"),
                LastErr = GetString(stateNode, "lastErr")
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new CleanSchedule { Reachable = false };
        }
    }

    public static async Task<bool> SaveScheduleAsync(
        CleanPolicy policy,
        CancellationToken cancellationToken = default)
    {
        string body =
            "{\"enabled\":" + (policy.Enabled ? "true" : "false") +
            ",\"weekday\":" + policy.Weekday.ToString(CultureInfo.InvariantCulture) +
            ",\"hour\":" + policy.Hour.ToString(CultureInfo.InvariantCulture) +
            ",\"minute\":" + policy.Minute.ToString(CultureInfo.InvariantCulture) +
            ",\"minFreeGb\":" + policy.MinFreeGB.ToString(CultureInfo.InvariantCulture) +
            ",\"windowMin\":" + policy.WindowMin.ToString(CultureInfo.InvariantCulture) + "}";
        try
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await Http
                .PutAsync(BaseUrl + "/api/clean/schedule", content, cancellationToken)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>立刻按已存策略判断一次（dryRun 只算不做），给界面做「今天会不会清」。</summary>
    public static async Task<string> EvaluateAutoAsync(
        bool dryRun,
        CancellationToken cancellationToken = default)
    {
        try
        {
            string body = dryRun ? "{\"dryRun\":true}" : "{\"dryRun\":false}";
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await Http
                .PostAsync(BaseUrl + "/api/clean/auto", content, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return string.Empty;
            }
            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("outcome", out JsonElement outcome)
                ? GetString(outcome, "reason")
                : string.Empty;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return string.Empty;
        }
    }

    /// <summary>1024 进制，和引擎的 HumanBytes 完全一致，界面不要出现两种口径。</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        }
        double value = bytes;
        string[] units = { "KB", "MB", "GB", "TB", "PB" };
        int unit = 0;
        value /= 1024;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value >= 100
            ? value.ToString("F0", CultureInfo.InvariantCulture) + " " + units[unit]
            : value.ToString("F1", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    /// <summary>
    /// 手工拼 JSON 字符串。这里不引 System.Text.Json 的序列化器：仓库里有若干
    /// AOT 契约测试冻结了「哪些文件调用 JsonSerializer」的清单，清理功能只是把
    /// 几个项目 ID 编码进请求体，没必要为它改那份清单。项目 ID 由引擎定义，
    /// 这里仍按 JSON 规则转义一遍，不做任何假设。
    /// </summary>
    private static string Quote(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (c < 0x20)
                    {
                        builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(c);
                    }
                    break;
            }
        }
        builder.Append('"');
        return builder.ToString();
    }

    private static CleanItem ReadItem(JsonElement node) => new()
    {
        ItemId = GetString(node, "itemId"),
        ItemName = GetString(node, "itemName"),
        Group = GetString(node, "group"),
        Risk = GetInt(node, "risk"),
        RiskLabel = GetString(node, "riskLabel"),
        Bytes = GetLong(node, "bytes"),
        Files = GetInt(node, "files"),
        Paths = GetInt(node, "paths"),
        DefaultOn = GetBool(node, "defaultOn"),
        AutoOk = GetBool(node, "autoOk"),
        NeedsAdmin = GetBool(node, "needsAdmin"),
        Deletable = GetBool(node, "deletable"),
        RetentionDays = GetInt(node, "retentionDays"),
        Note = GetString(node, "note")
    };

    private static CleanDisk ReadDisk(JsonElement root)
    {
        if (!root.TryGetProperty("disk", out JsonElement disk) || disk.ValueKind != JsonValueKind.Object)
        {
            return new CleanDisk();
        }
        return new CleanDisk
        {
            Drive = GetString(disk, "drive"),
            Total = GetLong(disk, "total"),
            Free = GetLong(disk, "free"),
            Used = GetLong(disk, "used"),
            FreeLabel = GetString(disk, "freeLabel"),
            LowSpace = GetBool(disk, "lowSpace")
        };
    }

    private static CleanSlimStatus ReadSlimStatus(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        var output = new List<string>();
        if (root.TryGetProperty("output", out JsonElement lines) && lines.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement line in lines.EnumerateArray())
            {
                if (line.ValueKind == JsonValueKind.String)
                {
                    output.Add(line.GetString() ?? string.Empty);
                }
            }
        }
        return new CleanSlimStatus
        {
            Id = GetString(root, "id"),
            Kind = GetString(root, "kind"),
            Name = GetString(root, "name"),
            Running = GetBool(root, "running"),
            Progress = GetInt(root, "progress"),
            Stage = GetString(root, "stage"),
            Output = output,
            Err = GetString(root, "err"),
            NeedsAdmin = GetBool(root, "needsAdmin")
        };
    }

    private static string GetString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(name, out JsonElement v) &&
        v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    private static long GetLong(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(name, out JsonElement v) &&
        v.ValueKind == JsonValueKind.Number &&
        v.TryGetInt64(out long n)
            ? n
            : 0;

    private static int GetInt(JsonElement el, string name) => (int)GetLong(el, name);

    private static bool GetBool(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(name, out JsonElement v) &&
        v.ValueKind is JsonValueKind.True or JsonValueKind.False &&
        v.GetBoolean();
}
