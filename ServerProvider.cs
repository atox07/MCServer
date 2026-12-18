using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace MCLauncher;

public enum ServerType { Vanilla, Paper, Purpur, Fabric, Forge, Spigot }

public static class ServerProvider
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("MCLauncher/1.0");
        return c;
    }

    private const string MojangManifest = "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json";
    private const string ForgePromos = "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json";

    // =====================================================================
    //  VERSION LISTS
    // =====================================================================

    public static Task<List<string>> GetVersionsAsync(ServerType type) => type switch
    {
        ServerType.Vanilla or ServerType.Spigot => VanillaVersions(),
        ServerType.Paper => PaperVersions(),
        ServerType.Purpur => PurpurVersions(),
        ServerType.Fabric => FabricVersions(),
        ServerType.Forge => ForgeVersions(),
        _ => throw new NotSupportedException()
    };

    private static async Task<List<string>> VanillaVersions()
    {
        using var d = await GetJson(MojangManifest);
        return d.RootElement.GetProperty("versions").EnumerateArray()
            .Where(v => v.GetProperty("type").GetString() == "release")
            .Select(v => v.GetProperty("id").GetString()!)
            .ToList();
    }

    private static async Task<List<string>> PaperVersions()
    {
        using var d = await GetJson("https://api.papermc.io/v2/projects/paper");
        return d.RootElement.GetProperty("versions").EnumerateArray()
            .Select(v => v.GetString()!).Reverse().ToList();
    }

    private static async Task<List<string>> PurpurVersions()
    {
        using var d = await GetJson("https://api.purpurmc.org/v2/purpur");
        return d.RootElement.GetProperty("versions").EnumerateArray()
            .Select(v => v.GetString()!).Reverse().ToList();
    }

    private static async Task<List<string>> FabricVersions()
    {
        using var d = await GetJson("https://meta.fabricmc.net/v2/versions/game");
        return d.RootElement.EnumerateArray()
            .Where(v => v.GetProperty("stable").GetBoolean())
            .Select(v => v.GetProperty("version").GetString()!)
            .ToList();
    }

    private static async Task<List<string>> ForgeVersions()
    {
        using var d = await GetJson(ForgePromos);
        return d.RootElement.GetProperty("promos").EnumerateObject()
            .Select(p => p.Name[..p.Name.LastIndexOf('-')])
            .Distinct()
            .Where(v => Version.TryParse(v, out var ver) && ver >= new Version(1, 12, 2))
            .OrderByDescending(v => Version.Parse(v))
            .ToList();
    }

    // =====================================================================
    //  PREPARE: download / install, returns the java launch arguments
    //  (everything after the -Xms/-Xmx flags)
    // =====================================================================

    public static Task<string> PrepareAsync(ServerType type, string version, string dir, string java, IProgress<string> log) => type switch
    {
        ServerType.Vanilla => PrepareVanilla(version, dir, log),
        ServerType.Paper => PreparePaper(version, dir, log),
        ServerType.Purpur => PreparePurpur(version, dir, log),
        ServerType.Fabric => PrepareFabric(version, dir, log),
        ServerType.Forge => PrepareForge(version, dir, java, log),
        ServerType.Spigot => PrepareSpigot(version, dir, java, log),
        _ => throw new NotSupportedException()
    };

    private static string JarArgs(string jarName) => $"-jar \"{jarName}\" nogui";

    // ---- Vanilla ----
    private static async Task<string> PrepareVanilla(string version, string dir, IProgress<string> log)
    {
        string jar = $"vanilla-{version}.jar";
        string path = Path.Combine(dir, jar);
        if (File.Exists(path)) { log.Report($"{jar} already present, skipping download."); return JarArgs(jar); }

        string? versionUrl;
        using (var m = await GetJson(MojangManifest))
        {
            versionUrl = m.RootElement.GetProperty("versions").EnumerateArray()
                .First(v => v.GetProperty("id").GetString() == version)
                .GetProperty("url").GetString();
        }
        using var vj = await GetJson(versionUrl!);
        string serverUrl = vj.RootElement.GetProperty("downloads").GetProperty("server").GetProperty("url").GetString()!;

        if (vj.RootElement.TryGetProperty("javaVersion", out var jv))
            log.Report($"This version requires Java {jv.GetProperty("majorVersion").GetInt32()} or newer.");

        await Download(serverUrl, path, log);
        return JarArgs(jar);
    }

    // ---- Paper ----
    private static async Task<string> PreparePaper(string version, string dir, IProgress<string> log)
    {
        string jar = $"paper-{version}.jar";
        string path = Path.Combine(dir, jar);
        if (File.Exists(path)) { log.Report($"{jar} already present, skipping download."); return JarArgs(jar); }

        using var d = await GetJson($"https://api.papermc.io/v2/projects/paper/versions/{version}/builds");
        var build = d.RootElement.GetProperty("builds").EnumerateArray().Last();
        int number = build.GetProperty("build").GetInt32();
        string name = build.GetProperty("downloads").GetProperty("application").GetProperty("name").GetString()!;

        await Download($"https://api.papermc.io/v2/projects/paper/versions/{version}/builds/{number}/downloads/{name}", path, log);
        return JarArgs(jar);
    }

    // ---- Purpur ----
    private static async Task<string> PreparePurpur(string version, string dir, IProgress<string> log)
    {
        string jar = $"purpur-{version}.jar";
        string path = Path.Combine(dir, jar);
        if (File.Exists(path)) { log.Report($"{jar} already present, skipping download."); return JarArgs(jar); }

        await Download($"https://api.purpurmc.org/v2/purpur/{version}/latest/download", path, log);
        return JarArgs(jar);
    }

    // ---- Fabric ----
    private static async Task<string> PrepareFabric(string version, string dir, IProgress<string> log)
    {
        string jar = $"fabric-{version}.jar";
        string path = Path.Combine(dir, jar);
        if (File.Exists(path)) { log.Report($"{jar} already present, skipping download."); return JarArgs(jar); }

        string loader, installer;
        using (var l = await GetJson("https://meta.fabricmc.net/v2/versions/loader"))
            loader = l.RootElement.EnumerateArray().First(x => x.GetProperty("stable").GetBoolean())
                .GetProperty("version").GetString()!;
        using (var i = await GetJson("https://meta.fabricmc.net/v2/versions/installer"))
            installer = i.RootElement.EnumerateArray().First(x => x.GetProperty("stable").GetBoolean())
                .GetProperty("version").GetString()!;

        await Download($"https://meta.fabricmc.net/v2/versions/loader/{version}/{loader}/{installer}/server/jar", path, log);
        return JarArgs(jar);
    }

    // ---- Forge (runs the official installer) ----
    private static async Task<string> PrepareForge(string mc, string dir, string java, IProgress<string> log)
    {
        string forgeVer;
        using (var d = await GetJson(ForgePromos))
        {
            var promos = d.RootElement.GetProperty("promos");
            if (promos.TryGetProperty($"{mc}-recommended", out var rec)) forgeVer = rec.GetString()!;
            else if (promos.TryGetProperty($"{mc}-latest", out var lat)) forgeVer = lat.GetString()!;
            else throw new Exception($"No Forge build found for Minecraft {mc}.");
        }
        string full = $"{mc}-{forgeVer}";

        var existing = FindForgeLaunch(dir, full);
        if (existing != null) { log.Report($"Forge {full} already installed."); return existing; }

        string installer = Path.Combine(dir, $"forge-{full}-installer.jar");
        await Download($"https://maven.minecraftforge.net/net/minecraftforge/forge/{full}/forge-{full}-installer.jar", installer, log);

        log.Report("Running the Forge installer (this can take a few minutes)...");
        await RunJava(java, dir, $"-jar \"{Path.GetFileName(installer)}\" --installServer", log);

        return FindForgeLaunch(dir, full)
               ?? throw new Exception("Forge installed, but the launch files were not found.");
    }

    private static string? FindForgeLaunch(string dir, string full)
    {
        // Modern Forge (1.17+): uses an args file
        var args = Directory.GetFiles(dir, "win_args.txt", SearchOption.AllDirectories)
            .FirstOrDefault(f => f.Contains(full, StringComparison.OrdinalIgnoreCase));
        if (args != null)
            return $"@{Path.GetRelativePath(dir, args).Replace('\\', '/')} nogui";

        // Older Forge: a regular jar
        var jar = Directory.GetFiles(dir, "forge-*.jar")
            .FirstOrDefault(f => f.Contains(full, StringComparison.OrdinalIgnoreCase)
                                 && !f.Contains("installer", StringComparison.OrdinalIgnoreCase));
        return jar == null ? null : JarArgs(Path.GetFileName(jar));
    }

    // ---- Spigot (compiled locally with BuildTools) ----
    private static async Task<string> PrepareSpigot(string version, string dir, string java, IProgress<string> log)
    {
        string jar = $"spigot-{version}.jar";
        string path = Path.Combine(dir, jar);
        if (File.Exists(path)) { log.Report($"{jar} already present, skipping build."); return JarArgs(jar); }

        string work = Path.Combine(dir, "_buildtools");
        Directory.CreateDirectory(work);
        string tools = Path.Combine(work, "BuildTools.jar");

        await Download("https://hub.spigotmc.org/jenkins/job/BuildTools/lastSuccessfulBuild/artifact/target/BuildTools.jar", tools, log);

        log.Report("Running BuildTools. Spigot is compiled on your PC: this takes 3-10 minutes, please wait...");
        await RunJava(java, work, $"-jar BuildTools.jar --rev {version}", log);

        string built = Path.Combine(work, jar);
        if (!File.Exists(built))
            throw new Exception($"BuildTools finished but {jar} was not produced. Check the log above.");

        File.Copy(built, path, true);
        return JarArgs(jar);
    }

    // =====================================================================
    //  HELPERS
    // =====================================================================

    /// <summary>Java major version Mojang says this Minecraft version needs (8 if not specified).</summary>
    public static async Task<int> GetMojangJavaMajorAsync(string version)
    {
        string? url;
        using (var m = await GetJson(MojangManifest))
        {
            url = m.RootElement.GetProperty("versions").EnumerateArray()
                .First(v => v.GetProperty("id").GetString() == version)
                .GetProperty("url").GetString();
        }
        using var vj = await GetJson(url!);
        return vj.RootElement.TryGetProperty("javaVersion", out var jv)
            ? jv.GetProperty("majorVersion").GetInt32()
            : 8;
    }

    private static async Task<JsonDocument> GetJson(string url)
    {
        await using var s = await Http.GetStreamAsync(url);
        return await JsonDocument.ParseAsync(s);
    }

    private static async Task Download(string url, string path, IProgress<string> log)
    {
        log.Report($"Downloading {url}");
        using var r = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        r.EnsureSuccessStatusCode();

        string tmp = path + ".part";
        await using (var fs = File.Create(tmp))
            await r.Content.CopyToAsync(fs);

        File.Move(tmp, path, true);
        log.Report($"Saved {Path.GetFileName(path)}");
    }

    private static async Task RunJava(string java, string dir, string args, IProgress<string> log)
    {
        var psi = new ProcessStartInfo(java, args)
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (e.Data != null) log.Report(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) log.Report(e.Data); };

        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        await p.WaitForExitAsync();

        if (p.ExitCode != 0)
            throw new Exception($"java {args} exited with code {p.ExitCode}");
    }
}
