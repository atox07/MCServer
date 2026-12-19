using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;

namespace MCLauncher;

public partial class MainWindow : Window
{
    private Process? _proc;
    private Process? _tunnel;
    private long _totalMb;
    private string? _lastLaunchArgs; // e.g. -jar paper-1.21.jar nogui
    private string? _lastJava;       // java.exe used for the last start
    private int _versionLoadId;
    private int _javaCheckId;

    private List<JavaInfo> _javas = new();
    private JavaInfo? _selectedJava;
    private JavaInfo? _manualJava;
    private int _requiredJava; // 0 = not known yet

    public MainWindow()
    {
        InitializeComponent();

        TypeBox.ItemsSource = Enum.GetValues<ServerType>();
        TypeBox.SelectedIndex = 0;

        FolderBox.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "MinecraftServer");

        InitRam();
        RamSlider.ValueChanged += (_, _) => UpdateRamInfo();
        UpdateRamInfo();
    }

    // ---------- RAM ----------

    private void InitRam()
    {
        _totalMb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024;
        if (_totalMb < 2048) _totalMb = 2048;

        // Leave at least 1 GB to the system, in 512 MB steps.
        double max = Math.Max(1536, (_totalMb - 1024) / 512 * 512);
        RamSlider.Minimum = 1024;
        RamSlider.Maximum = max;

        // Default: 4 GB, or half of the RAM if the PC has less than 8 GB.
        double def = Math.Min(4096, _totalMb / 2 / 512 * 512);
        RamSlider.Value = Math.Clamp(def, 1024, max);
    }

    private void UpdateRamInfo()
    {
        if (RamLabel == null || RamWarn == null) return;

        double mb = RamSlider.Value;
        double ratio = mb / _totalMb;
        RamLabel.Text = $"{mb / 1024:0.0} GB of {_totalMb / 1024.0:0.0} GB installed";

        if (ratio > 0.75)
        {
            RamWarn.Foreground = Brushes.Firebrick;
            RamWarn.Text = "Too much! Windows and your other programs will starve, and the whole PC may " +
                           "slow down or freeze. Giving Java far more than it needs can also cause longer " +
                           "lag spikes (garbage collection).";
        }
        else if (ratio > 0.5)
        {
            RamWarn.Foreground = Brushes.DarkOrange;
            RamWarn.Text = "High. Fine if the PC is only running the server, but if you play Minecraft " +
                           "on the same machine, keep this lower.";
        }
        else
        {
            RamWarn.Foreground = Brushes.SeaGreen;
            RamWarn.Text = "Good range. Tip: 2-4 GB is enough for vanilla/Paper with a few friends, " +
                           "modded servers (Forge/Fabric) usually want 6-8 GB.";
        }
    }

    // ---------- Startup ----------

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await ScanJavasAsync();
        await LoadVersionsAsync();
    }

    // ---------- Java ----------

    private async Task ScanJavasAsync()
    {
        JavaStatus.Foreground = Brushes.Gray;
        JavaStatus.Text = "Scanning this PC for Java installations...";
        JavaHelp.Visibility = Visibility.Collapsed;

        _javas = await JavaManager.ScanAsync();

        AppendLog($"Found {_javas.Count} Java installation(s):");
        foreach (var j in _javas) AppendLog($"  Java {j.Major}: {j.Path}");

        UpdateJavaStatus();
    }

    private async Task RefreshRequiredJavaAsync()
    {
        if (VersionBox.SelectedItem is not string mc)
        {
            _requiredJava = 0;
            UpdateJavaStatus();
            return;
        }

        int id = ++_javaCheckId;
        JavaStatus.Foreground = Brushes.Gray;
        JavaStatus.Text = "Checking which Java this version needs...";
        JavaHelp.Visibility = Visibility.Collapsed;

        int req = await JavaManager.GetRequiredMajorAsync(mc);
        if (id != _javaCheckId) return; // version changed meanwhile

        _requiredJava = req;
        UpdateJavaStatus();
    }

    private static string Need(int req) => req <= 8 ? "Java 8" : $"Java {req} or newer";

    private void UpdateJavaStatus()
    {
        JavaHelp.Visibility = Visibility.Collapsed;

        if (_requiredJava == 0)
        {
            _selectedJava = null;
            JavaStatus.Foreground = Brushes.Gray;
            JavaStatus.Text = "Select a version to check which Java it needs.";
            return;
        }

        // Manual choice wins over automatic detection
        if (_manualJava != null)
        {
            _selectedJava = _manualJava;
            bool ok = JavaManager.IsSuitable(_manualJava.Major, _requiredJava);
            JavaStatus.Foreground = ok ? Brushes.SeaGreen : Brushes.DarkOrange;
            JavaStatus.Text = ok
                ? $"Using your chosen Java {_manualJava.Major}: {_manualJava.Path}"
                : $"Warning: you chose Java {_manualJava.Major}, but this version needs {Need(_requiredJava)}. " +
                  $"It may fail to start. ({_manualJava.Path})";
            return;
        }

        _selectedJava = JavaManager.Pick(_javas, _requiredJava);

        if (_selectedJava != null)
        {
            JavaStatus.Foreground = Brushes.SeaGreen;
            JavaStatus.Text = $"Java {_selectedJava.Major} found (this version needs {Need(_requiredJava)}): {_selectedJava.Path}";
            return;
        }

        int lts = JavaManager.NearestLts(_requiredJava);
        JavaStatus.Foreground = Brushes.Firebrick;
        JavaStatus.Text = $"This version needs {Need(_requiredJava)}, but it was not found on this PC." +
                          (_requiredJava <= 8 && _javas.Count > 0
                              ? " (Newer Java versions cannot run it.)"
                              : "");
        JavaLinkRun.Text = $"Download Java {lts} (Temurin)";
        JavaLink.NavigateUri = new Uri($"https://adoptium.net/temurin/releases/?version={lts}");
        JavaHelp.Visibility = Visibility.Visible;
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e)
    {
        _manualJava = null;
        await ScanJavasAsync();
    }

    private async void ChooseJava_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select java.exe",
            Filter = "java.exe|java.exe"
        };
        if (dlg.ShowDialog() != true) return;

        int major = await JavaManager.DetectMajorAsync(dlg.FileName);
        if (major == 0)
        {
            MessageBox.Show("That file does not look like a working Java.", "Java",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _manualJava = new JavaInfo(dlg.FileName, major);
        UpdateJavaStatus();
    }

    // ---------- Versions ----------

    private async void TypeBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (IsLoaded) await LoadVersionsAsync();
    }

    private async void VersionBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (IsLoaded) await RefreshRequiredJavaAsync();
    }

    private async Task LoadVersionsAsync()
    {
        if (TypeBox.SelectedItem is not ServerType type) return;
        int id = ++_versionLoadId;

        VersionBox.ItemsSource = null;
        LoadingText.Text = "Loading versions...";
        try
        {
            var versions = await ServerProvider.GetVersionsAsync(type);
            if (id != _versionLoadId) return; // user changed type meanwhile
            VersionBox.ItemsSource = versions;
            VersionBox.SelectedIndex = versions.Count > 0 ? 0 : -1;
            LoadingText.Text = "";
        }
        catch (Exception ex)
        {
            if (id != _versionLoadId) return;
            LoadingText.Text = "Could not load versions.";
            AppendLog("ERROR loading versions: " + ex.Message);
        }
    }

    // ---------- Start / Stop ----------

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (EulaCheck.IsChecked != true)
        {
            MessageBox.Show("You must accept the Minecraft EULA before starting the server.",
                "EULA", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (TypeBox.SelectedItem is not ServerType type || VersionBox.SelectedItem is not string version)
        {
            MessageBox.Show("Select a server type and a version first.");
            return;
        }
        if (_requiredJava == 0)
        {
            MessageBox.Show("Still checking which Java this version needs. Try again in a moment.");
            return;
        }
        if (_selectedJava == null)
        {
            int lts = JavaManager.NearestLts(_requiredJava);
            MessageBox.Show(
                $"This version needs {Need(_requiredJava)}, but it was not found on this PC.\n\n" +
                $"Download it from:\nhttps://adoptium.net/temurin/releases/?version={lts}\n\n" +
                "Install it (you can untick \"Modify PATH variable\"), then click Re-scan in the launcher.",
                "Java missing", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string dir = FolderBox.Text.Trim();
        if (string.IsNullOrEmpty(dir)) return;

        string java = _selectedJava.Path;
        SetRunning(true);
        var log = new Progress<string>(AppendLog);

        try
        {
            Directory.CreateDirectory(dir);
            AppendLog($"=== Preparing {type} {version} in {dir} ===");
            AppendLog($"Using Java {_selectedJava.Major}: {java}");
            string launch = await ServerProvider.PrepareAsync(type, version, dir, java, log);
            _lastLaunchArgs = launch;
            _lastJava = java;

            File.WriteAllText(Path.Combine(dir, "eula.txt"), "eula=true\n");
            LaunchServer(dir, java, launch);

            if (TunnelCheck.IsChecked == true) await StartTunnelAsync(log);
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: " + ex.Message);
            SetRunning(false);
        }
    }

    private string RamArgs()
    {
        int mb = (int)RamSlider.Value;
        return $"-Xms1024M -Xmx{mb}M";
    }

    private void LaunchServer(string dir, string java, string launchArgs)
    {
        var psi = new ProcessStartInfo(java, $"{RamArgs()} {launchArgs}")
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _proc.OutputDataReceived += (_, a) => { if (a.Data != null) Dispatcher.BeginInvoke(() => AppendLog(a.Data)); };
        _proc.ErrorDataReceived += (_, a) => { if (a.Data != null) Dispatcher.BeginInvoke(() => AppendLog(a.Data)); };
        _proc.Exited += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            AppendLog("=== Server stopped ===");
            StopTunnel();
            SetRunning(false);
        });

        AppendLog($"=== Starting: \"{java}\" {psi.Arguments} ===");
        _proc.Start();
        _proc.BeginOutputReadLine();
        _proc.BeginErrorReadLine();
        CommandBox.Focus();
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => SendCommand("stop");

    private void Send_Click(object sender, RoutedEventArgs e) => SubmitCommandBox();

    private void CommandBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SubmitCommandBox();
    }

    private void SubmitCommandBox()
    {
        string text = CommandBox.Text.Trim();
        if (text.Length == 0) return;
        SendCommand(text);
        CommandBox.Clear();
    }

    private void SendCommand(string cmd)
    {
        try
        {
            if (_proc is { HasExited: false })
            {
                AppendLog("> " + cmd);
                _proc.StandardInput.WriteLine(cmd);
                _proc.StandardInput.Flush();
            }
        }
        catch (Exception ex) { AppendLog("Could not send command: " + ex.Message); }
    }

    private void SetRunning(bool running)
    {
        StartBtn.IsEnabled = !running;
        StopBtn.IsEnabled = running;
        SendBtn.IsEnabled = running;
        CommandBox.IsEnabled = running;
        TypeBox.IsEnabled = !running;
        VersionBox.IsEnabled = !running;
        FolderBox.IsEnabled = !running;
        RamSlider.IsEnabled = !running;
        RescanBtn.IsEnabled = !running;
        ChooseJavaBtn.IsEnabled = !running;
        TunnelCheck.IsEnabled = !running;
    }

    // ---------- Tunnel (playit.gg) ----------

    private async Task StartTunnelAsync(IProgress<string> log)
    {
        try
        {
            AppendLog("=== Setting up the playit.gg tunnel ===");
            await TunnelManager.EnsureInstalledAsync(log);
            _tunnel = TunnelManager.Start(log);

            if (_tunnel != null)
            {
                AppendLog("playit agent started in its own window. If this is your first time, follow the link it shows to connect your account.");
                AppendLog("Your public address is shown in the playit window and in the Tunnel dashboard.");
            }

            // The server may have crashed while the agent was downloading
            if (_proc is { HasExited: true }) StopTunnel();
        }
        catch (Exception ex)
        {
            AppendLog("Tunnel error (the server keeps running): " + ex.Message);
        }
    }

    private void StopTunnel()
    {
        if (_tunnel == null) return;
        AppendLog("Closing the playit agent...");
        TunnelManager.Stop(_tunnel);
        _tunnel = null;
    }

    // ---------- Misc buttons ----------

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Select the server folder" };
        if (dlg.ShowDialog() == true) FolderBox.Text = dlg.FolderName;
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        string dir = FolderBox.Text.Trim();
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void CreateBat_Click(object sender, RoutedEventArgs e)
    {
        if (_lastLaunchArgs == null || _lastJava == null)
        {
            MessageBox.Show("Start the server once first, so the launcher knows which files and Java to use.",
                "start.bat", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string dir = FolderBox.Text.Trim();
        Directory.CreateDirectory(dir);
        string bat = $"@echo off\r\n\"{_lastJava}\" {RamArgs()} {_lastLaunchArgs}\r\npause\r\n";
        File.WriteAllText(Path.Combine(dir, "start.bat"), bat);
        AppendLog($"start.bat created in {dir}");
    }

    private void Link_Navigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    // ---------- Helpers ----------

    private void AppendLog(string line)
    {
        ConsoleBox.AppendText(line + Environment.NewLine);
        if (ConsoleBox.Text.Length > 300_000)
            ConsoleBox.Text = ConsoleBox.Text[^150_000..];
        ConsoleBox.ScrollToEnd();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_proc is { HasExited: false })
        {
            var r = MessageBox.Show("The server is still running. Stop it and exit?",
                "Exit", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) { e.Cancel = true; return; }

            try
            {
                _proc.StandardInput.WriteLine("stop");
                if (!_proc.WaitForExit(20000)) _proc.Kill(true);
            }
            catch { }
        }

        StopTunnel();
    }
}
