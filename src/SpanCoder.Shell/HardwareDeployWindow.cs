using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using SpanCoder.Contracts;

namespace SpanCoder.Shell
{
    public class HardwareDeployWindow : Window
    {
        private readonly ShellWindow _shellWindow;
        private readonly ComboBox _targetBoardComboBox;
        private readonly ComboBox _probeComboBox;
        private readonly TextBox _gdbPathTextBox;
        private readonly TextBox _programTextBox;
        private readonly TextBox _targetConnTextBox;
        private readonly TextBox _deployCmdTextBox;
        private readonly TextBlock _statusText;
        private readonly Button _saveBtn;
        private readonly Button _deployBtn;
        private bool _isCommandCustomEdited;
        private bool _suppressCmdChange;
        private string _lastPresetCommand = "";

        public HardwareDeployWindow(ShellWindow shellWindow)
        {
            _shellWindow = shellWindow;

            Title = "Hardware Deploy & Debug Configuration";
            AutomationProperties.SetAutomationId(this, "HardwareDeploy.Window");
            Width = 580;
            Height = 460;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.Parse("#1E1E1E"));
            Foreground = Brushes.LightGray;

            var mainLayout = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 12
            };

            var headerLabel = new TextBlock
            {
                Text = "Configure microcontroller hardware targets and deploy/flash settings.",
                Foreground = Brushes.White,
                FontSize = 14,
                FontWeight = FontWeight.Bold,
                Margin = new Thickness(0, 0, 0, 8)
            };
            mainLayout.Children.Add(headerLabel);

            // Form grid
            var formGrid = new Grid();
            formGrid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(140)));
            formGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            formGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Target Board
            formGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Probe
            formGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // GDB Path
            formGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Program (.elf)
            formGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Target Connection
            formGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Deploy Command

            // 1. Target Board
            var lblBoard = new TextBlock { Text = "Target Board/Chip:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4) };
            _targetBoardComboBox = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Background = new SolidColorBrush(Color.Parse("#2A2A2A")),
                Foreground = Brushes.White,
                Margin = new Thickness(0, 4)
            };
            _targetBoardComboBox.ItemsSource = new List<string> { "Raspberry Pi Pico (RP2040)", "Raspberry Pi Pico 2 (RP2350)", "STM32F4 Discovery", "ESP32 DevKit", "Custom Target" };
            _targetBoardComboBox.SelectedIndex = 0;
            _targetBoardComboBox.SelectionChanged += (s, e) => UpdateCommandPresets();

            formGrid.Children.Add(lblBoard);
            Grid.SetRow(lblBoard, 0); Grid.SetColumn(lblBoard, 0);
            formGrid.Children.Add(_targetBoardComboBox);
            Grid.SetRow(_targetBoardComboBox, 0); Grid.SetColumn(_targetBoardComboBox, 1);

            // 2. Debug Probe
            var lblProbe = new TextBlock { Text = "Debug Probe:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4) };
            _probeComboBox = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Background = new SolidColorBrush(Color.Parse("#2A2A2A")),
                Foreground = Brushes.White,
                Margin = new Thickness(0, 4)
            };
            _probeComboBox.ItemsSource = new List<string> { "Raspberry Pi Debug Probe (CMSIS-DAP)", "Segger J-Link", "ST-Link v2 / v3", "ESP-Prog", "Custom Probe" };
            _probeComboBox.SelectedIndex = 0;
            _probeComboBox.SelectionChanged += (s, e) => UpdateCommandPresets();

            formGrid.Children.Add(lblProbe);
            Grid.SetRow(lblProbe, 1); Grid.SetColumn(lblProbe, 0);
            formGrid.Children.Add(_probeComboBox);
            Grid.SetRow(_probeComboBox, 1); Grid.SetColumn(_probeComboBox, 1);

            // 3. GDB Path
            var lblGdb = new TextBlock { Text = "GDB Path:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4) };
            _gdbPathTextBox = new TextBox
            {
                Text = "gdb-multiarch",
                Background = new SolidColorBrush(Color.Parse("#2A2A2A")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#3E3E42")),
                Margin = new Thickness(0, 4)
            };
            formGrid.Children.Add(lblGdb);
            Grid.SetRow(lblGdb, 2); Grid.SetColumn(lblGdb, 0);
            formGrid.Children.Add(_gdbPathTextBox);
            Grid.SetRow(_gdbPathTextBox, 2); Grid.SetColumn(_gdbPathTextBox, 1);

            // 4. Program (.elf)
            var lblProg = new TextBlock { Text = "Target Program (.elf):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4) };
            var progGrid = new Grid();
            progGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            progGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

            _programTextBox = new TextBox
            {
                Text = "build/firmware.elf",
                Background = new SolidColorBrush(Color.Parse("#2A2A2A")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#3E3E42")),
                Margin = new Thickness(0, 4, 4, 4)
            };
            var browseBtn = new Button
            {
                Content = "Browse...",
                Background = new SolidColorBrush(Color.Parse("#3E3E42")),
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 4, 0, 4)
            };
            browseBtn.Click += (s, e) => SpanCoderDiagnostics.FireAndForget(async () =>
            {
                var files = await this.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Select ELF Executable File",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("ELF Files (*.elf)")
                        {
                            Patterns = new[] { "*.elf" }
                        }
                    }
                });

                if (files != null && files.Count > 0)
                {
                    string path = files[0].Path.LocalPath;
                    string? ws = _shellWindow.WorkspaceRootPath;
                    if (ws != null && path.StartsWith(ws, StringComparison.OrdinalIgnoreCase))
                    {
                        path = path.Substring(ws.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    }
                    _programTextBox.Text = path;
                }
            }, "HardwareBrowseElf");
            progGrid.Children.Add(_programTextBox); Grid.SetColumn(_programTextBox, 0);
            progGrid.Children.Add(browseBtn); Grid.SetColumn(browseBtn, 1);

            formGrid.Children.Add(lblProg);
            Grid.SetRow(lblProg, 3); Grid.SetColumn(lblProg, 0);
            formGrid.Children.Add(progGrid);
            Grid.SetRow(progGrid, 3); Grid.SetColumn(progGrid, 1);

            // 5. Target Connection
            var lblConn = new TextBlock { Text = "GDB Target Port:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4) };
            _targetConnTextBox = new TextBox
            {
                Text = "localhost:3333",
                Background = new SolidColorBrush(Color.Parse("#2A2A2A")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#3E3E42")),
                Margin = new Thickness(0, 4)
            };
            formGrid.Children.Add(lblConn);
            Grid.SetRow(lblConn, 4); Grid.SetColumn(lblConn, 0);
            formGrid.Children.Add(_targetConnTextBox);
            Grid.SetRow(_targetConnTextBox, 4); Grid.SetColumn(_targetConnTextBox, 1);

            // 6. Deploy Command
            var lblCmd = new TextBlock { Text = "Deploy/Flash Command:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4) };
            _deployCmdTextBox = new TextBox
            {
                Text = "",
                Background = new SolidColorBrush(Color.Parse("#2A2A2A")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#3E3E42")),
                Margin = new Thickness(0, 4)
            };
            _deployCmdTextBox.TextChanged += (s, e) =>
            {
                if (!_suppressCmdChange)
                {
                    _isCommandCustomEdited = !string.Equals(_deployCmdTextBox.Text ?? "", _lastPresetCommand, StringComparison.Ordinal);
                }
            };
            formGrid.Children.Add(lblCmd);
            Grid.SetRow(lblCmd, 5); Grid.SetColumn(lblCmd, 0);
            formGrid.Children.Add(_deployCmdTextBox);
            Grid.SetRow(_deployCmdTextBox, 5); Grid.SetColumn(_deployCmdTextBox, 1);

            mainLayout.Children.Add(formGrid);

            // Status message
            _statusText = new TextBlock
            {
                Text = "",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11,
                Margin = new Thickness(0, 8, 0, 8)
            };
            mainLayout.Children.Add(_statusText);

            // Buttons Bar
            var buttonsLayout = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 12,
                Margin = new Thickness(0, 16, 0, 0)
            };

            _saveBtn = new Button
            {
                Content = "Save Config",
                Width = 110,
                Height = 28,
                Background = new SolidColorBrush(Color.Parse("#007ACC")),
                Foreground = Brushes.White
            };
            _saveBtn.Click += (s, e) => SaveConfiguration();

            _deployBtn = new Button
            {
                Content = "Deploy Now",
                Width = 110,
                Height = 28,
                Background = new SolidColorBrush(Color.Parse("#3E3E42")),
                Foreground = Brushes.White
            };
            _deployBtn.Click += (s, e) => TriggerFlashDeploy();

            var cancelBtn = new Button
            {
                Content = "Close",
                Width = 80,
                Height = 28,
                Background = new SolidColorBrush(Color.Parse("#3E3E42")),
                Foreground = Brushes.White
            };
            cancelBtn.Click += (s, e) => Close();

            var helpBtn = new Button
            {
                Content = "?",
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Color.Parse("#2D2D30")),
                Foreground = new SolidColorBrush(Color.Parse("#9CDCFE")),
                BorderBrush = new SolidColorBrush(Color.Parse("#3E3E42")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            AutomationProperties.SetAutomationId(helpBtn, "HardwareDeploy.HelpButton");
            AutomationProperties.SetName(helpBtn, "Hardware Deploy Help");
            ToolTip.SetTip(helpBtn, "Help (F1)");
            helpBtn.Click += (_, _) => HelpWindow.ShowTopic(this, "hardware-micropython", null, "Hardware Deploy");

            buttonsLayout.Children.Add(helpBtn);
            buttonsLayout.Children.Add(_saveBtn);
            buttonsLayout.Children.Add(_deployBtn);
            buttonsLayout.Children.Add(cancelBtn);
            mainLayout.Children.Add(buttonsLayout);

            Content = mainLayout;

            KeyDown += (_, e) =>
            {
                if (e.Key == Key.F1)
                {
                    HelpWindow.ShowTopic(this, "hardware-micropython", null, "Hardware Deploy");
                    e.Handled = true;
                }
            };

            // Load presets initially
            UpdateCommandPresets();
            LoadExistingConfig();
        }

        private static readonly char[] DisallowedTclChars = ['"', '{', '}', '[', ']', ';', '$', '\n', '\r', '\0'];

        internal static string BuildOpenOcdProgramCommand(string interfaceFile, string targetFile, string prog)
        {
            if (string.IsNullOrWhiteSpace(prog))
                prog = "build/firmware.elf";

            if (prog.IndexOfAny(DisallowedTclChars) >= 0)
                throw new ArgumentException("Program path contains disallowed Tcl metacharacters.", nameof(prog));

            return $"openocd -f interface/{interfaceFile} -f target/{targetFile} -c \"program {prog} verify reset exit\"";
        }

        private string BuildPresetCommand()
        {
            string board = _targetBoardComboBox.SelectedItem as string ?? "";
            string probe = _probeComboBox.SelectedItem as string ?? "";

            string interfaceFile = "cmsis-dap.cfg";
            if (probe.Contains("J-Link")) interfaceFile = "jlink.cfg";
            else if (probe.Contains("ST-Link")) interfaceFile = "stlink.cfg";

            string targetFile = "rp2040.cfg";
            if (board.Contains("Pico 2") || board.Contains("RP2350")) targetFile = "rp2350.cfg";
            else if (board.Contains("STM32")) targetFile = "stm32f4x.cfg";
            else if (board.Contains("ESP32")) targetFile = "esp32.cfg";

            string prog = _programTextBox?.Text ?? "build/firmware.elf";
            if (prog.IndexOfAny(DisallowedTclChars) >= 0)
            {
                return $"openocd -f interface/{interfaceFile} -f target/{targetFile} -c \"program build/firmware.elf verify reset exit\"";
            }
            return BuildOpenOcdProgramCommand(interfaceFile, targetFile, prog);
        }

        private void UpdateCommandPresets()
        {
            if (_deployCmdTextBox == null) return;

            bool matchesPrevPreset = string.IsNullOrWhiteSpace(_deployCmdTextBox.Text) ||
                                     string.Equals(_deployCmdTextBox.Text, _lastPresetCommand, StringComparison.Ordinal);

            string preset = BuildPresetCommand();
            _lastPresetCommand = preset;

            if (!matchesPrevPreset || (_isCommandCustomEdited && !string.IsNullOrWhiteSpace(_deployCmdTextBox.Text)))
            {
                _isCommandCustomEdited = true;
                return;
            }

            _suppressCmdChange = true;
            _deployCmdTextBox.Text = preset;
            _isCommandCustomEdited = false;
            _suppressCmdChange = false;
        }

        private void LoadExistingConfig()
        {
            string? ws = _shellWindow.WorkspaceRootPath;
            if (string.IsNullOrEmpty(ws))
            {
                _statusText.Text = "No active workspace/folder opened. Configuration cannot be saved.";
                _statusText.Foreground = Brushes.Orange;
                _saveBtn.IsEnabled = false;
                return;
            }

            string configPath = Path.Combine(ws, "spancoder_debug.json");
            if (File.Exists(configPath))
            {
                try
                {
                    string json = File.ReadAllText(configPath);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    _suppressCmdChange = true;
                    try
                    {
                        if (root.TryGetProperty("board", out var boardProp) && boardProp.GetString() is string boardVal)
                        {
                            var boards = _targetBoardComboBox.ItemsSource as IList<string>;
                            if (boards != null)
                            {
                                int idx = boards.IndexOf(boardVal);
                                if (idx >= 0) _targetBoardComboBox.SelectedIndex = idx;
                            }
                        }
                        if (root.TryGetProperty("probe", out var probeProp) && probeProp.GetString() is string probeVal)
                        {
                            var probes = _probeComboBox.ItemsSource as IList<string>;
                            if (probes != null)
                            {
                                int idx = probes.IndexOf(probeVal);
                                if (idx >= 0) _probeComboBox.SelectedIndex = idx;
                            }
                        }

                        if (root.TryGetProperty("gdbPath", out var gdbProp)) _gdbPathTextBox.Text = gdbProp.GetString();
                        if (root.TryGetProperty("program", out var progProp)) _programTextBox.Text = progProp.GetString();
                        if (root.TryGetProperty("target", out var targetProp)) _targetConnTextBox.Text = targetProp.GetString();
                        _lastPresetCommand = BuildPresetCommand();
                        if (root.TryGetProperty("deployCmd", out var deployProp)) _deployCmdTextBox.Text = deployProp.GetString();
                        _isCommandCustomEdited = !string.Equals(_deployCmdTextBox.Text ?? "", _lastPresetCommand, StringComparison.Ordinal);
                    }
                    finally
                    {
                        _suppressCmdChange = false;
                    }

                    _statusText.Text = "Configuration loaded from spancoder_debug.json.";
                    _statusText.Foreground = Brushes.LightGreen;
                }
                catch (Exception ex)
                {
                    _statusText.Text = $"Error reading spancoder_debug.json: {ex.Message}";
                    _statusText.Foreground = Brushes.Red;
                }
            }
        }

        private void SaveConfiguration()
        {
            string? ws = _shellWindow.WorkspaceRootPath;
            if (string.IsNullOrEmpty(ws))
            {
                _statusText.Text = "No active workspace/folder opened. Configuration cannot be saved.";
                _statusText.Foreground = Brushes.Red;
                return;
            }

            string gdbPath = _gdbPathTextBox.Text?.Trim() ?? "";
            string program = _programTextBox.Text?.Trim() ?? "";
            string target = _targetConnTextBox.Text?.Trim() ?? "";
            string deployCmd = _deployCmdTextBox.Text?.Trim() ?? "";

            if (string.IsNullOrWhiteSpace(gdbPath) ||
                string.IsNullOrWhiteSpace(program) ||
                string.IsNullOrWhiteSpace(target) ||
                string.IsNullOrWhiteSpace(deployCmd))
            {
                _statusText.Text = "Validation failed: GDB Path, Target Program, GDB Target Port, and Deploy Command are all required.";
                _statusText.Foreground = Brushes.OrangeRed;
                return;
            }

            string configPath = Path.Combine(ws, "spancoder_debug.json");

            try
            {
                using var stream = new MemoryStream();
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    writer.WriteString("type", "silicon");
                    writer.WriteString("board", _targetBoardComboBox.SelectedItem as string ?? "");
                    writer.WriteString("probe", _probeComboBox.SelectedItem as string ?? "");
                    writer.WriteString("gdbPath", gdbPath);
                    writer.WriteString("program", program);
                    writer.WriteString("target", target);
                    writer.WriteString("deployCmd", deployCmd);
                    
                    writer.WriteStartArray("autorun");
                    writer.WriteStringValue($"target remote {target}");
                    writer.WriteStringValue("load");
                    writer.WriteStringValue("monitor reset halt");
                    writer.WriteEndArray();

                    writer.WriteEndObject();
                }

                File.WriteAllText(configPath, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
                _statusText.Text = "Configuration saved successfully to spancoder_debug.json.";
                _statusText.Foreground = Brushes.Green;
            }
            catch (Exception ex)
            {
                _statusText.Text = $"Failed to save configuration: {ex.Message}";
                _statusText.Foreground = Brushes.Red;
            }
        }

        private void TriggerFlashDeploy()
        {
            if (string.IsNullOrWhiteSpace(_shellWindow.WorkspaceRootPath))
            {
                _statusText.Text = "No active workspace/folder opened. Open a workspace before deploying.";
                _statusText.Foreground = Brushes.Red;
                return;
            }

            string cmd = _deployCmdTextBox.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(cmd))
            {
                _statusText.Text = "Deploy/Flash command cannot be empty.";
                _statusText.Foreground = Brushes.Red;
                return;
            }

            _statusText.Text = "Starting deployment command...";
            _statusText.Foreground = Brushes.SkyBlue;

            _shellWindow.RunHardwareDeploymentCommand(cmd);
        }
    }
}
