using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace MCLauncher;

public record JavaInfo(string Path, int Major);

public static class JavaManager
{
    private static readonly int[] Lts = { 8, 11, 17, 21, 25 };

    /// <summary>Nearest LTS release that satisfies the requirement (used for the download link).</summary>
    public static int NearestLts(int required) => Lts.FirstOrDefault(v => v >= required, required);

    // ---------- Which Java does this Minecraft version need? ----------

    public static async Task<int> GetRequiredMajorAsync(string mcVersion)
    {
        try { return await ServerProvider.GetMojangJavaMajorAsync(mcVersion); }
        catch { return FallbackMajor(mcVersion); }
    }

    private static int FallbackMajor(string mc)
    {
        if (!Version.TryParse(mc, out var v)) return 21;
        if (v < new Version(1, 17)) return 8;
        if (v < new Version(1, 18)) return 16;
        if (v < new Version(1, 20, 5)) return 17;
        return 21;
    }

    // ---------- Matching ----------

    /// <summary>Old versions (Java 8) must run on exactly Java 8; newer ones on the required version or higher.</summary>
    public static bool IsSuitable(int installedMajor, int required) =>
        required <= 8 ? installedMajor == 8 : installedMajor >= required;

    public static JavaInfo? Pick(List<JavaInfo> all, int required)
    {
        if (required <= 8) return all.FirstOrDefault(j => j.Major == 8);

        var exact = all.FirstOrDefault(j => j.Major == required);
        if (exact != null) return exact;

        return all.Where(j => j.Major > required).OrderBy(j => j.Major).FirstOrDefault();
    }

    // ---------- Scanning the PC ----------

    public static Task<List<JavaInfo>> ScanAsync() => Task.Run(async () =>
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddHome(string home)
        {
            try
            {
                string exe = System.IO.Path.Combine(home, "bin", "java.exe");
                if (File.Exists(exe)) candidates.Add(exe);
            }
            catch { }
        }

        void AddChildren(string root)
        {
            try
            {
                if (!Directory.Exists(root)) return;
                foreach (var d in Directory.EnumerateDirectories(root)) AddHome(d);
            }
            catch { }
        }

        // Standard install locations
        string[] bases =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };
        string[] vendors =
        {
            "Eclipse Adoptium", "Java", "Microsoft", "Zulu", "Amazon Corretto", "BellSoft",
            "Semeru", "Eclipse Foundation", "AdoptOpenJDK", "OpenJDK"
        };
        foreach (var b in bases)
            foreach (var v in vendors)
                AddChildren(System.IO.Path.Combine(b, v));

        // IntelliJ-downloaded JDKs
        AddChildren(System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".jdks"));

        // Java bundled with the official Minecraft launcher
        try
        {
            string rt = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft", "runtime");
            if (Directory.Exists(rt))
                foreach (var f in Directory.EnumerateFiles(rt, "java.exe", SearchOption.AllDirectories))
                    candidates.Add(f);
        }
        catch { }

        // JAVA_HOME and PATH
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome)) AddHome(javaHome);

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string exe = System.IO.Path.Combine(dir.Trim().Trim('"'), "java.exe");
                if (File.Exists(exe)) candidates.Add(exe);
            }
            catch { }
        }

        var tasks = candidates.Select(async p =>
        {
            int major = await DetectMajorAsync(p);
            return major > 0 ? new JavaInfo(p, major) : null;
        });

        var found = (await Task.WhenAll(tasks)).Where(x => x != null).Select(x => x!).ToList();
        return found.OrderBy(j => j.Major).ToList();
    });

    public static async Task<int> DetectMajorAsync(string javaExe)
    {
        try
        {
            var psi = new ProcessStartInfo(javaExe, "-version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            using var p = Process.Start(psi);
            if (p == null) return 0;

            string err = await p.StandardError.ReadToEndAsync();
            string outp = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();

            var m = Regex.Match(err + outp, "version \"(\\d+)(?:\\.(\\d+))?");
            if (!m.Success) return 0;

            int first = int.Parse(m.Groups[1].Value);
            // Old style: "1.8.0_xxx" means Java 8
            return first == 1 && m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : first;
        }
        catch { return 0; }
    }
}
