using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace DeskBox.Screenshot;

/// <summary>
/// Screenshot settings, stored next to drawer.json as a flat key=value file.
///
/// Deliberately not part of <c>AppSettings</c>: the settings schema is frozen by
/// four contract tests (passthrough counts, slice order, serialized member order,
/// facade reachability), and a brand-new feature has no business widening it.
/// Deliberately not JSON either: the serialization baseline test counts every
/// JsonSerializer call site, and key=value needs neither a source-generated
/// context nor an AOT exemption.
/// </summary>
internal sealed class ScreenshotSettings
{
    /// <summary>Always place the result on the clipboard.</summary>
    public bool CopyToClipboard { get; set; } = true;

    /// <summary>Optional: also drop a PNG into 资料库\_暂存\yyyyMMdd. Off by default (user decision).</summary>
    public bool SaveToStaging { get; set; }

    public string HotkeyScreenshot { get; set; } = "F1";

    public string HotkeyPin { get; set; } = "F3";

    public string LastColor { get; set; } = "#E5484D";

    /// <summary>Stroke width in physical pixels.</summary>
    public double LastStrokeWidth { get; set; } = 3;

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskBox",
        "screenshot.ini");

    public static ScreenshotSettings Load()
    {
        var settings = new ScreenshotSettings();
        try
        {
            if (!File.Exists(FilePath))
            {
                return settings;
            }

            foreach (string raw in File.ReadAllLines(FilePath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                int split = line.IndexOf('=');
                if (split <= 0)
                {
                    continue;
                }

                string key = line[..split].Trim();
                string value = line[(split + 1)..].Trim();
                switch (key)
                {
                    case "copy":
                        settings.CopyToClipboard = value != "0";
                        break;
                    case "save_staging":
                        settings.SaveToStaging = value == "1";
                        break;
                    case "hotkey_screenshot":
                        if (value.Length > 0)
                        {
                            settings.HotkeyScreenshot = value;
                        }

                        break;
                    case "hotkey_pin":
                        if (value.Length > 0)
                        {
                            settings.HotkeyPin = value;
                        }

                        break;
                    case "last_color":
                        if (value.Length > 0)
                        {
                            settings.LastColor = value;
                        }

                        break;
                    case "last_stroke":
                        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double stroke) && stroke >= 1 && stroke <= 24)
                        {
                            settings.LastStrokeWidth = stroke;
                        }

                        break;
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] settings load failed: {ex.Message}");
        }

        return settings;
    }

    public void Save()
    {
        try
        {
            string? directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var lines = new List<string>
            {
                "# DeskBox screenshot settings",
                "copy=" + (CopyToClipboard ? "1" : "0"),
                "save_staging=" + (SaveToStaging ? "1" : "0"),
                "hotkey_screenshot=" + HotkeyScreenshot,
                "hotkey_pin=" + HotkeyPin,
                "last_color=" + LastColor,
                "last_stroke=" + LastStrokeWidth.ToString("0.##", CultureInfo.InvariantCulture)
            };
            File.WriteAllLines(FilePath, lines);
        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] settings save failed: {ex.Message}");
        }
    }
}
