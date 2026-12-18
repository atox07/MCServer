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
    private long _totalMb;
    private string? _lastLaunchArgs; // e.g. -jar paper-1.21.jar nogui
    private int _versionLoadId;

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

    // ---------- Versions ----------

    private async void Window_Loaded(object sender, RoutedEventArgs e) => await LoadVersionsAsync();

    private async void TypeBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (IsLoaded) await LoadVersionsAsync();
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
        if (!await JavaAvailableAsync())
        {
            MessageBox.Show(
                "Java was not found on this PC.\n\n" +
                "Install a JDK from https://adoptium.net\n" +
                "  - Minecraft 1.20.5 and newer: Java 21\n" +
                "  - Minecraft 1.18 - 1.20.4: Java 17\n" +
                "  - Older versions: Java 8 (1.16 and below)",
                "Java missing", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string dir = FolderBox.Text.Trim();
        if (string.IsNullOrEmpty(dir)) return;

        SetRunning(true);
        var log = new Progress<string>(AppendLog);

        try
        {
            Directory.CreateDirectory(dir);
            AppendLog($"=== Preparing {type} {version} in {dir} ===");
            string launch = await ServerProvider.PrepareAsync(type, version, dir, log);
            _lastLaunchArgs = launch;

            File.WriteAllText(Path.Combine(dir, "eula.txt"), "eula=true\n");
            LaunchServer(dir, launch);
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

    private void LaunchServer(string dir, string launchArgs)
    {
        var psi = new ProcessStartInfo("java", $"{RamArgs()} {launchArgs}")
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
            SetRunning(false);
        });

        AppendLog($"=== Starting: java {psi.Arguments} ===");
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
        StopBtn.IsEnabled = running && _proc != null;
        SendBtn.IsEnabled = running;
        CommandBox.IsEnabled = running;
        TypeBox.IsEnabled = !running;
        VersionBox.IsEnabled = !running;
        FolderBox.IsEnabled = !running;
        RamSlider.IsEnabled = !running;
        if (running) StopBtn.IsEnabled = true;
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
        if (_lastLaunchArgs == null)
        {
            MessageBox.Show("Start the server once first, so the launcher knows which files to use.",
                "start.bat", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string dir = FolderBox.Text.Trim();
        Directory.CreateDirectory(dir);
        string bat = $"@echo off\r\njava {RamArgs()} {_lastLaunchArgs}\r\npause\r\n";
        File.WriteAllText(Path.Combine(dir, "start.bat"), bat);
        AppendLog($"start.bat created in {dir}");
    }

    private void Eula_Navigate(object sender, RequestNavigateEventArgs e)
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

    private static async Task<bool> JavaAvailableAsync()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("java", "-version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            });
            if (p == null) return false;
            await p.WaitForExitAsync();
            return p.ExitCode == 0;
        }
        catch { return false; }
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
    }
}
