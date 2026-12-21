using Microsoft.Win32;
using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Forms = System.Windows.Forms;
using MessageBox = System.Windows.MessageBox;

namespace UnityBuild
{
    public partial class MainWindow : Window
    {
        private const string DefaultVersion = "1.0.0";
        private static readonly string CatsPublisher = Path.Combine(AppContext.BaseDirectory, "CatsPublisher.exe");
        private readonly string _lastOutputFile;
        private readonly string _lastBuildFile;
        private sealed record BuildSettings(string? UnityVersion, string? ProjectPath, string? BuildName, string? BuildType);
        private string _scannedOutput = "";
        private string _suggestion = DefaultVersion;
        private Task _scan = Task.CompletedTask;
        private int _scanId;

        public MainWindow() : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UnityBuild", "last-output.txt"))
        {
            Loaded += ImportPublisherSettings;
        }

        private async void ImportPublisherSettings(object sender, RoutedEventArgs e)
        {
            Loaded -= ImportPublisherSettings;
            var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TheLastOfCats", "Delivery", "publisher.json");
            if (File.Exists(local) || !File.Exists(Path.Combine(AppContext.BaseDirectory, "publisher.json")))
                return;

            // The publisher owns validation and storage. Never pass a code on the command line.
            PublishCatsCheck.IsEnabled = false;
            try
            {
                using var import = Process.Start(new ProcessStartInfo(CatsPublisher, "--import-settings")
                    { UseShellExecute = false, CreateNoWindow = true });
                if (import != null)
                {
                    await import.WaitForExitAsync();
                    if (import.ExitCode == 0) return;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Debug.WriteLine(ex.Message);
            }
            finally { PublishCatsCheck.IsEnabled = true; }
            MessageBox.Show("Could not import publisher.json. Check the Build PC package or open CatsPublisher.exe to set up uploads manually.");
        }

        private static bool IsCatsProject(string? project)
        {
            if (string.IsNullOrWhiteSpace(project)) return false;
            var file = Path.Combine(project, "ProjectSettings", "ProjectSettings.asset");
            try
            {
                return File.Exists(file) && File.ReadLines(file).Any(line =>
                    line.Trim() == "productGUID: e716f43654dc510409fb122b840b0161");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        internal MainWindow(string lastOutputFile)
        {
            InitializeComponent();
            _lastOutputFile = lastOutputFile;
            _lastBuildFile = Path.Combine(Path.GetDirectoryName(lastOutputFile)!, "last-build.json");

            UnityVersionCombo.ItemsSource = GetUnityVersions();

            RestoreBuildSettings();
            Closed += (_, _) => SaveBuildSettings();

            VersionBox.Text = DefaultVersion;
            BuildOutputBox.LostFocus += (_, _) => ScanOutput();
            BuildOutputBox.KeyDown += (_, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter) ScanOutput(force: true);
            };
            try
            {
                if (File.Exists(_lastOutputFile))
                {
                    BuildOutputBox.Text = File.ReadAllText(_lastOutputFile).Trim();
                    ScanOutput();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine(ex.Message);
            }
        }

        private string SelectedBuildType =>
            (BuildTypeCombo.SelectedItem as ComboBoxItem)?.Content as string ?? "release";

        private void RestoreBuildSettings()
        {
            BuildSettings? settings = null;
            try
            {
                if (File.Exists(_lastBuildFile))
                    settings = JsonSerializer.Deserialize<BuildSettings>(File.ReadAllText(_lastBuildFile));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Debug.WriteLine(ex.Message);
            }

            if (settings?.UnityVersion is string editor && UnityVersionCombo.Items.Contains(editor))
                UnityVersionCombo.SelectedItem = editor;
            else if (UnityVersionCombo.Items.Count > 0)
                UnityVersionCombo.SelectedIndex = 0;

            ProjectPathBox.Text = settings?.ProjectPath ?? "";
            BuildNameBox.Text = settings?.BuildName ?? "The Last Of Cats";
            var type = BuildTypeCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Content, settings?.BuildType));
            if (type != null) BuildTypeCombo.SelectedItem = type;
        }

        private void SaveBuildSettings()
        {
            // Only remember the reusable inputs. Version is scanned and maintenance is opt-in.
            var settings = new BuildSettings(UnityVersionCombo.SelectedItem as string,
                ProjectPathBox.Text, BuildNameBox.Text, SelectedBuildType);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_lastBuildFile)!);
                File.WriteAllText(_lastBuildFile, JsonSerializer.Serialize(settings));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine(ex.Message);
            }
        }

        private ObservableCollection<string> GetUnityVersions()
        {
            var unityHubPath = @"C:\Program Files\Unity\Hub\Editor";
            if (!Directory.Exists(unityHubPath))
                return new ObservableCollection<string>();

            return new ObservableCollection<string>(
                Directory.GetDirectories(unityHubPath)
                         .Select(Path.GetFileName)
                         .OrderByDescending(v => v)
            );
        }

        private void BrowseProject_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Forms.FolderBrowserDialog();
            if (dlg.ShowDialog() == Forms.DialogResult.OK)
                ProjectPathBox.Text = dlg.SelectedPath;
        }

        private void BrowseOutput_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Forms.FolderBrowserDialog();
            if (dlg.ShowDialog() == Forms.DialogResult.OK)
            {
                BuildOutputBox.Text = dlg.SelectedPath;
                ScanOutput(force: true);
            }
        }

        private void ScanOutput(bool force = false)
        {
            string folder = BuildOutputBox.Text.Trim();
            if (!force && folder == _scannedOutput) return;
            _scannedOutput = folder;
            _scan = SuggestVersionAsync(folder, ++_scanId);
        }

        private async Task SuggestVersionAsync(string folder, int id)
        {
            string before = VersionBox.Text;
            string? next = null;
            try
            {
                if (folder.Length != 0)
                    next = await Task.Run(() => BuildVersionScanner.NextVersion(folder));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Debug.WriteLine(ex.Message);
            }

            // A later folder selection or a manual edit wins over a slow scan.
            if (id != _scanId || BuildOutputBox.Text.Trim() != folder) return;
            if (VersionBox.Text == before && (next != null || before == _suggestion))
                VersionBox.Text = _suggestion = next ?? DefaultVersion;

            try
            {
                if (folder.Length == 0 || !Directory.Exists(folder)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(_lastOutputFile)!);
                File.WriteAllText(_lastOutputFile, folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine(ex.Message);
            }
        }

        private async void Build_Click(object sender, RoutedEventArgs e)
        {
            string unityVersion = UnityVersionCombo.SelectedItem as string;
            string projectPath = ProjectPathBox.Text?.Trim();
            string outputPath = BuildOutputBox.Text.Trim();
            string buildName = BuildNameBox.Text?.Trim();
            string buildType = SelectedBuildType;

            bool doDeleteSaves = DeleteSavesCheck.IsChecked == true;
            bool doResetScriptables = ResetScriptablesCheck.IsChecked == true;
            bool publish = PublishCatsCheck.IsChecked == true;
            if (publish && (!File.Exists(CatsPublisher) || !IsCatsProject(projectPath)))
            {
                MessageBox.Show("Select The Last of Cats project and put CatsPublisher.exe beside UnityBuild.exe, or uncheck Upload.");
                return;
            }
            if (publish && buildType == "development" &&
                MessageBox.Show("Replace the build for ALL testers with a Development build? This includes debug controls.",
                    "Publish development build", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                    != MessageBoxResult.Yes) return;

            if (string.IsNullOrWhiteSpace(unityVersion) || string.IsNullOrWhiteSpace(projectPath))
            {
                MessageBox.Show("Please select a Unity version and project path.");
                return;
            }

            if (!Directory.Exists(projectPath))
            {
                MessageBox.Show("Project path does not exist.");
                return;
            }

            if (string.IsNullOrWhiteSpace(outputPath))
            {
                outputPath = Path.Combine(projectPath, "Builds");
                Directory.CreateDirectory(outputPath);
                BuildOutputBox.Text = outputPath;
            }

            SaveBuildSettings();
            // Wait for a pending paste/Browse scan, but don't rescan over a manual override.
            ScanOutput();
            await _scan;
            if (BuildOutputBox.Text.Trim() != outputPath || !BuildButton.IsEnabled) return;
            string version = RequestedVersion();

            if (string.IsNullOrWhiteSpace(buildName))
                buildName = "MyGame";

            // Keep build names filesystem-safe
            buildName = string.Concat(buildName.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
            buildName = buildName.Replace(' ', '_');

            string unityExe = $@"C:\Program Files\Unity\Hub\Editor\{unityVersion}\Editor\Unity.exe";
            if (!File.Exists(unityExe))
            {
                MessageBox.Show($"Unity executable not found:\n{unityExe}");
                return;
            }

            // IMPORTANT:
            // - projectPath stays quoted
            // - use -key=value with NO spaces around '='
            // - quote values that may contain spaces (like outputPath)
            string arguments =
                $"-batchmode -quit " +
                $"-projectPath \"{projectPath}\" " +
                $"-executeMethod BuildAutomation.RunFromCli " +
                $"-buildPath=\"{outputPath}\" " +
                $"-buildName={buildName} " +
                $"-version={version} " +
                $"-buildType={buildType} " +
                $"-doDeleteSaves={(doDeleteSaves ? "true" : "false")} " +
                $"-doResetScriptables={(doResetScriptables ? "true" : "false")}";

            BuildButton.IsEnabled = false;
            BuildProgressBar.Visibility = Visibility.Visible;

            int exitCode = -1;

            await Task.Run(() =>
            {
                try
                {
                    var process = new Process
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            FileName = unityExe,
                            Arguments = arguments,
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            CreateNoWindow = true
                        }
                    };

                    process.OutputDataReceived += (s, ev) =>
                    {
                        if (!string.IsNullOrEmpty(ev.Data))
                            Console.WriteLine("UNITY: " + ev.Data);
                    };

                    process.ErrorDataReceived += (s, ev) =>
                    {
                        if (!string.IsNullOrEmpty(ev.Data))
                            Console.WriteLine("UNITY ERROR: " + ev.Data);
                    };

                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    process.WaitForExit();
                    exitCode = process.ExitCode;
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() => MessageBox.Show($"Build failed:\n{ex.Message}"));
                }
            });

            string uploadStatus = "";
            if (publish && exitCode == 0)
            {
                var folder = Path.Combine(outputPath, $"v{version}" + (buildType == "development" ? "-development" : ""));
                BuildButton.Content = "Uploading...";
                try
                {
                    var start = new ProcessStartInfo(CatsPublisher) { UseShellExecute = false };
                    start.ArgumentList.Add(Path.GetFullPath(folder));
                    using var upload = Process.Start(start) ?? throw new InvalidOperationException("Cannot start CatsPublisher.");
                    await upload.WaitForExitAsync();
                    uploadStatus = upload.ExitCode == 0 ? "\nCloudflare upload verified." :
                        "\nCloudflare upload cancelled or not verified. Retry with CatsPublisher.exe.";
                }
                catch (Exception ex)
                {
                    uploadStatus = "\nCloudflare upload failed: " + ex.Message;
                }
                finally { BuildButton.Content = "Build Game"; }
            }
            await RefreshAfterBuildAsync(exitCode, outputPath, version);
            BuildButton.IsEnabled = true;
            BuildProgressBar.Visibility = Visibility.Collapsed;

            if (exitCode == 0)
                MessageBox.Show($"Build completed!\nOutput folder:\n{outputPath}{uploadStatus}");
            else
                MessageBox.Show($"⚠ Build finished with exit code {exitCode}.\nCheck Unity Editor.log for details.");
        }

        private string RequestedVersion() =>
            string.IsNullOrWhiteSpace(VersionBox.Text) ? DefaultVersion : VersionBox.Text.Trim();

        private Task RefreshAfterBuildAsync(int exitCode, string outputPath, string version)
        {
            if (exitCode != 0 || BuildOutputBox.Text.Trim() != outputPath || RequestedVersion() != version)
                return Task.CompletedTask;

            ScanOutput(force: true);
            return _scan;
        }

        private void BrowseIconSource_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog();
            dlg.Filter = "Image Files|*.png;*.jpg;*.jpeg";
            if (dlg.ShowDialog() == true)
                IconSourcePath.Text = dlg.FileName;
        }

        private void BrowseIconOutput_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Forms.FolderBrowserDialog();
            if (dlg.ShowDialog() == Forms.DialogResult.OK)
                IconOutputPath.Text = dlg.SelectedPath;
        }

        private void GenerateIcons_Click(object sender, RoutedEventArgs e)
        {
            // (unchanged from your existing code)
            // ... keep your implementation here ...
        }

        // (unchanged helper methods below)
        // GenerateUnityIconSet, SaveResizedImage, GenerateWindowsICO, GenerateMacICNS, GenerateAndroidMipmaps...
        // Keep your existing implementations exactly as you have them.

        private async void ApplyIconsToUnity_Click(object sender, RoutedEventArgs e)
        {
            string unityVersion = UnityVersionCombo.SelectedItem as string;
            string projectPath = ProjectPathBox.Text?.Trim();

            if (string.IsNullOrWhiteSpace(unityVersion))
            {
                MessageBox.Show("Please select a Unity version.");
                return;
            }

            if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
            {
                MessageBox.Show("Please select a valid Unity project path.");
                return;
            }

            string iconsRoot = Path.Combine(projectPath, "Assets/Editor/GeneratedIcons");
            if (!Directory.Exists(iconsRoot))
            {
                MessageBox.Show("No generated icons found.\nPlease click 'Generate Icons' first.");
                return;
            }

            string unityExe = $@"C:\Program Files\Unity\Hub\Editor\{unityVersion}\Editor\Unity.exe";
            if (!File.Exists(unityExe))
            {
                MessageBox.Show($"Unity executable not found:\n{unityExe}");
                return;
            }

            // Use the same stable -key=value pattern
            string arguments =
                $"-batchmode -quit " +
                $"-projectPath \"{projectPath}\" " +
                $"-executeMethod IconAutomation.ApplyIcons " +
                $"-iconsRootPath=\"{iconsRoot}\"";

            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = unityExe,
                    Arguments = arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };

            process.OutputDataReceived += (s, ev) =>
            {
                if (!string.IsNullOrEmpty(ev.Data))
                    Console.WriteLine("UNITY: " + ev.Data);
            };

            process.ErrorDataReceived += (s, ev) =>
            {
                if (!string.IsNullOrEmpty(ev.Data))
                    Console.WriteLine("UNITY ERROR: " + ev.Data);
            };

            await Task.Run(() =>
            {
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                process.WaitForExit();
            });

            MessageBox.Show("Finished applying icons!\nCheck Editor.log.");
        }
    }
}
