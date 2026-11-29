using System;
using System.IO;

namespace DeskBox.Platform;

/// <summary>
/// File side of the screenshot feature. Lives in <c>DeskBox.Platform</c> because
/// module-boundary tests only allow <c>File.Delete</c>/Move/Copy here; the service
/// decides *what* to write, this decides *how*.
/// </summary>
internal static class ScreenshotStorage
{
    public static void WriteBytes(string path, byte[] bytes) => File.WriteAllBytes(path, bytes);

    /// <summary>Best-effort pruning of old screenshots so _暂存 does not grow forever.</summary>
    public static void DeleteOlderThan(string folder, string pattern, DateTime cutoff)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(folder, pattern))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] prune failed: {ex.Message}");
        }
    }
}
