using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace MCLauncher;

/// <summary>
/// Downloads the official playit.gg agent from its GitHub releases and starts/stops it.
/// The agent is opened in its own window, so the launcher does not depend on its output format.
/// </summary>
public static class TunnelManager
{
    private const string LatestApi = "https://api.github.com/repos/playit-cloud/playit-agent/releases/latest";

    // Preferred assets, in order. The CLI build comes first, the GUI build is the fallback.
    private static readonly string[] Preferred =
    {
        "playit-windows-x86_64-signed.exe",
        "playit-windows-x86_64.exe",
        "playit-gui-windows-x86_64-signed.exe",
        "playit-gui-windows-x86_64.exe"
    };

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("MCLauncher/1.0");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    private static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MCLauncher", "playit");

    private static string ExePath => Path.Combine(Dir, "playit.exe");
    private static string VersionFile => Path.Combine(Dir, "playit.version");

    public static async Task EnsureInstalledAsync(IProgress<string> log)
    {
        Directory.CreateDirectory(Dir);

        string? tag = null, url = null, digest = null, assetName = null;
        try
        {
            using var s = await Http.GetStreamAsync(LatestApi);
            using var doc = await JsonDocument.ParseAsync(s);
            tag = doc.RootElement.GetProperty("tag_name").GetString();

            var assets = doc.RootElement.GetProperty("assets").EnumerateArray().ToList();
            foreach (var want in Preferred)
            {
                var a = assets.FirstOrDefault(x => x.GetProperty("name").GetString() == want);
                if (a.ValueKind != JsonValueKind.Object) continue;

                assetName = want;
                url = a.GetProperty("browser_download_url").GetString();
                if (a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String)
                    digest = d.GetString();
                break;
            }
        }
        catch (Exception ex)
        {
            log.Report("Could not check the latest playit release: " + ex.Message);
        }

        bool installed = File.Exists(ExePath);

        if (url == null)
        {
            if (installed) { log.Report("Using the playit agent already downloaded."); return; }
            throw new Exception("Could not find a Windows download of the playit agent. " +
                                "Get it manually from https://playit.gg/download");
        }

        string installedInfo = File.Exists(VersionFile) ? File.ReadAllText(VersionFile).Trim() : "";
        string wantedInfo = $"{tag}|{assetName}";
        if (installed && installedInfo == wantedInfo)
        {
            log.Report($"playit agent {tag} already downloaded.");
            return;
        }

        if (installed && Process.GetProcessesByName("playit").Length > 0)
        {
            log.Report("playit is running, so it cannot be updated now. Using the current copy.");
            return;
        }

        log.Report($"Downloading the official playit agent {tag} ({assetName})...");
        string tmp = ExePath + ".part";

        using (var r = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
        {
            r.EnsureSuccessStatusCode();
            await using var fs = File.Create(tmp);
            await r.Content.CopyToAsync(fs);
        }

        if (digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            string expected = digest[7..];
            await using var fs = File.OpenRead(tmp);
            string actual = Convert.ToHexString(await SHA256.HashDataAsync(fs));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                fs.Close();
                File.Delete(tmp);
                throw new Exception("The downloaded playit file does not match the published checksum. It was deleted.");
            }
            log.Report("Checksum verified (SHA256).");
        }
        else
        {
            log.Report("No checksum was published for this file; it comes over HTTPS from the official repository.");
        }

        File.Move(tmp, ExePath, true);
        File.WriteAllText(VersionFile, wantedInfo);
        log.Report("playit agent ready.");
    }

    /// <summary>Starts the agent in its own window. Returns null if one is already running.</summary>
    public static Process? Start(IProgress<string> log)
    {
        if (Process.GetProcessesByName("playit").Length > 0)
        {
            log.Report("playit is already running, not starting a second copy.");
            return null;
        }

        return Process.Start(new ProcessStartInfo(ExePath)
        {
            WorkingDirectory = Dir,
            UseShellExecute = true   // opens its own console/GUI window
        });
    }

    public static void Stop(Process? p)
    {
        try
        {
            if (p is { HasExited: false })
            {
                p.CloseMainWindow();
                if (!p.WaitForExit(2000)) p.Kill(true);
            }
        }
        catch { }
    }
}
