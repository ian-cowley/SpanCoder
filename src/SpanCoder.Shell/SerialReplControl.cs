using System;
using System.IO.Ports;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SpanCoder.Contracts;

namespace SpanCoder.Shell
{
    public class SerialReplControl : Grid, IDisposable
    {
        private readonly ComboBox _portComboBox;
        private readonly ComboBox _baudComboBox;
        private readonly Button _connectBtn;
        private readonly Button _stopBtn;
        private readonly Button _rebootBtn;
        private readonly Button _flashBtn;
        private readonly TextBox _consoleTextBox;

        private readonly object _portLock = new();
        private SerialPort? _serialPort;
        private volatile bool _isConnected;
        private volatile bool _isDisposed;
        private CancellationTokenSource? _readCts;
        private CancellationTokenSource? _probeCts;

        public SerialReplControl()
        {
            RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Toolbar
            RowDefinitions.Add(new RowDefinition(GridLength.Star)); // Console

            Background = new SolidColorBrush(Color.Parse("#1A1A1A"));

            // Toolbar Panel
            var toolbarPanel = new Border
            {
                BorderBrush = new SolidColorBrush(Color.Parse("#2D2D2D")),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(8),
                Background = new SolidColorBrush(Color.Parse("#252526"))
            };

            var toolbarStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                VerticalAlignment = VerticalAlignment.Center
            };

            // Interpreter settings
            var lblPort = new TextBlock { Text = "Port:", Foreground = Brushes.LightGray, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
            _portComboBox = new ComboBox
            {
                Width = 240,
                Background = new SolidColorBrush(Color.Parse("#1E1E1E")),
                Foreground = Brushes.White,
                FontSize = 12
            };
            _portComboBox.DropDownOpened += (s, e) => RefreshPortNames();

            var refreshBtn = new Button
            {
                Content = "↻",
                Background = new SolidColorBrush(Color.Parse("#3E3E42")),
                Foreground = Brushes.White,
                FontSize = 12,
                Padding = new Thickness(8, 4),
                VerticalAlignment = VerticalAlignment.Center
            };
            refreshBtn.Click += (s, e) => RefreshPortNames();
            
            var lblBaud = new TextBlock { Text = "Baud:", Foreground = Brushes.LightGray, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
            _baudComboBox = new ComboBox
            {
                Width = 100,
                Background = new SolidColorBrush(Color.Parse("#1E1E1E")),
                Foreground = Brushes.White,
                FontSize = 12
            };

            _connectBtn = new Button
            {
                Content = "Connect",
                Background = new SolidColorBrush(Color.Parse("#3E3E42")),
                Foreground = Brushes.White,
                FontSize = 12,
                Padding = new Thickness(12, 4)
            };
            _connectBtn.Click += (s, e) => SpanCoderDiagnostics.FireAndForget(ToggleConnectionAsync(), nameof(ToggleConnectionAsync));

            // Interruption buttons
            _stopBtn = new Button
            {
                Content = "Stop (Ctrl+C)",
                Background = new SolidColorBrush(Color.Parse("#CC2929")),
                Foreground = Brushes.White,
                FontSize = 12,
                Padding = new Thickness(12, 4),
                IsEnabled = false
            };
            _stopBtn.Click += (s, e) => SendStopSignal();

            _rebootBtn = new Button
            {
                Content = "Reboot (Ctrl+D)",
                Background = new SolidColorBrush(Color.Parse("#297ACC")),
                Foreground = Brushes.White,
                FontSize = 12,
                Padding = new Thickness(12, 4),
                IsEnabled = false
            };
            _rebootBtn.Click += (s, e) => SendRebootSignal();

            _flashBtn = new Button
            {
                Content = "Flash UF2 Firmware",
                Background = new SolidColorBrush(Color.Parse("#3E3E42")),
                Foreground = Brushes.White,
                FontSize = 12,
                Padding = new Thickness(12, 4)
            };
            _flashBtn.Click += (s, e) => ShowFlasherDialog();

            toolbarStack.Children.Add(lblPort);
            toolbarStack.Children.Add(_portComboBox);
            toolbarStack.Children.Add(refreshBtn);
            toolbarStack.Children.Add(lblBaud);
            toolbarStack.Children.Add(_baudComboBox);
            toolbarStack.Children.Add(_connectBtn);
            toolbarStack.Children.Add(_stopBtn);
            toolbarStack.Children.Add(_rebootBtn);
            toolbarStack.Children.Add(_flashBtn);
            toolbarPanel.Child = toolbarStack;

            Children.Add(toolbarPanel);
            Grid.SetRow(toolbarPanel, 0);

            // Console TextBox (styled like a terminal)
            _consoleTextBox = new TextBox
            {
                FontFamily = new FontFamily("Consolas, Courier New, monospace"),
                FontSize = 13,
                Background = new SolidColorBrush(Color.Parse("#1E1E1E")),
                Foreground = new SolidColorBrush(Color.Parse("#CCCCCC")),
                BorderThickness = new Thickness(0),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                IsReadOnly = true, // Intercept keys to pipe to SerialPort
                Padding = new Thickness(12)
            };

            // Hook input events
            _consoleTextBox.KeyDown += OnConsoleKeyDown;
            _consoleTextBox.TextInput += OnConsoleTextInput;

            Children.Add(_consoleTextBox);
            Grid.SetRow(_consoleTextBox, 1);

            // Populate data
            RefreshPortNames();
            _baudComboBox.ItemsSource = new List<string> { "115200", "9600", "57600", "38400" };
            _baudComboBox.SelectedIndex = 0;

            AppendStatusText("SpanCoder Microcontroller Serial & REPL Console.\nChoose a port and click Connect, or select '< Try to detect port automatically >' to search.\n\n");
        }

        public void RefreshPortNames()
        {
            string? selected = _portComboBox.SelectedItem as string;
            var ports = new List<string> { "< Try to detect port automatically >" };
            try
            {
                ports.AddRange(SerialPort.GetPortNames());
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
            {
                SpanCoderDiagnostics.LogWarning($"[SerialRepl] Failed enumerating serial ports: {ex.Message}");
            }
            _portComboBox.ItemsSource = ports;
            if (selected != null && ports.Contains(selected))
            {
                _portComboBox.SelectedItem = selected;
            }
            else
            {
                _portComboBox.SelectedIndex = 0;
            }
        }

        private void AppendStatusText(string text)
        {
            _consoleTextBox.Text += text;
            _consoleTextBox.CaretIndex = _consoleTextBox.Text.Length;
        }

        private void AppendDeviceText(string text)
        {
            // Clean up cursor backspace markers if any
            _consoleTextBox.Text += text;
            _consoleTextBox.CaretIndex = _consoleTextBox.Text.Length;
        }

        private void ShowFlasherDialog()
        {
            var window = new InstallMicroPythonWindow();
            var parent = this.VisualRoot as Window;
            if (parent != null)
            {
                window.ShowDialog(parent);
            }
            else
            {
                window.Show();
            }
        }

        private async Task ToggleConnectionAsync()
        {
            if (_isConnected)
            {
                Disconnect();
            }
            else
            {
                await ConnectAsync();
            }
        }

        private async Task ConnectAsync()
        {
            string selectedPort = _portComboBox.SelectedItem as string ?? "";
            string selectedBaudStr = _baudComboBox.SelectedItem as string ?? "115200";
            int.TryParse(selectedBaudStr, out int baudRate);

            _connectBtn.IsEnabled = false;
            _portComboBox.IsEnabled = false;
            _baudComboBox.IsEnabled = false;
            _flashBtn.IsEnabled = false;

            if (selectedPort == "< Try to detect port automatically >")
            {
                AppendStatusText("Auto-detecting MicroPython board...\n");
                _probeCts?.Cancel();
                _probeCts?.Dispose();
                _probeCts = new CancellationTokenSource();
                string? detected = await AutoDetectPortAsync(baudRate, _probeCts.Token);
                if (_isDisposed) return;
                if (detected == null)
                {
                    AppendStatusText("Couldn't find the device automatically.\nCheck the connection (making sure the device is not in bootloader mode) or choose a specific port.\n\n");
                    _connectBtn.IsEnabled = true;
                    _portComboBox.IsEnabled = true;
                    _baudComboBox.IsEnabled = true;
                    _flashBtn.IsEnabled = true;
                    return;
                }
                selectedPort = detected;
            }

            try
            {
                var openedPort = new SerialPort(selectedPort, baudRate)
                {
                    ReadTimeout = 500,
                    WriteTimeout = 500,
                    Encoding = Encoding.UTF8,
                    DtrEnable = true,
                    RtsEnable = true
                };

                openedPort.Open();

                lock (_portLock)
                {
                    if (_isDisposed)
                    {
                        try
                        {
                            if (openedPort.IsOpen) openedPort.Close();
                            openedPort.Dispose();
                        }
                        catch
                        {
                            // Best effort cleanup if disposed during open
                        }
                        return;
                    }

                    if (_serialPort != null)
                    {
                        try
                        {
                            if (_serialPort.IsOpen) _serialPort.Close();
                            _serialPort.Dispose();
                        }
                        catch
                        {
                            // Best effort cleanup of prior port
                        }
                    }

                    _serialPort = openedPort;
                    _isConnected = true;
                }

                _connectBtn.Content = "Disconnect";
                _connectBtn.Background = new SolidColorBrush(Color.Parse("#CC7A00"));
                _connectBtn.IsEnabled = true;
                _stopBtn.IsEnabled = true;
                _rebootBtn.IsEnabled = true;

                _readCts?.Cancel();
                _readCts?.Dispose();
                _readCts = new CancellationTokenSource();
                var readToken = _readCts.Token;
                _ = Task.Run(() => ReadSerialLoop(readToken));

                AppendStatusText($"Connected successfully to {selectedPort} @ {baudRate} baud.\n");
                
                // Send an initial return to prompt REPL
                SendString("\r\n");
            }
            catch (Exception ex)
            {
                lock (_portLock)
                {
                    try
                    {
                        _serialPort?.Dispose();
                    }
                    catch
                    {
                        // Ignore dispose errors after failed open
                    }
                    _serialPort = null;
                    _isConnected = false;
                }
                AppendStatusText($"Failed to open port {selectedPort}: {ex.Message}\n\n");
                _connectBtn.IsEnabled = true;
                _portComboBox.IsEnabled = true;
                _baudComboBox.IsEnabled = true;
                _flashBtn.IsEnabled = true;
            }
        }

        private void Disconnect()
        {
            SerialPort? portToClose;
            CancellationTokenSource? probeCts;
            CancellationTokenSource? readCts;

            lock (_portLock)
            {
                _isConnected = false;
                probeCts = _probeCts;
                _probeCts = null;
                readCts = _readCts;
                _readCts = null;
                portToClose = _serialPort;
                _serialPort = null;
            }

            probeCts?.Cancel();
            probeCts?.Dispose();
            readCts?.Cancel();
            readCts?.Dispose();

            if (portToClose != null)
            {
                lock (_portLock)
                {
                    try
                    {
                        if (portToClose.IsOpen)
                        {
                            portToClose.Close();
                        }
                    }
                    catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException)
                    {
                        SpanCoderDiagnostics.LogDebug($"[SerialRepl] Port close during disconnect: {ex.Message}");
                    }
                    finally
                    {
                        portToClose.Dispose();
                    }
                }
            }

            void ResetDisconnectedUi()
            {
                if (_isDisposed) return;

                _connectBtn.Content = "Connect";
                _connectBtn.Background = new SolidColorBrush(Color.Parse("#3E3E42"));
                _stopBtn.IsEnabled = false;
                _rebootBtn.IsEnabled = false;
                _portComboBox.IsEnabled = true;
                _baudComboBox.IsEnabled = true;
                _flashBtn.IsEnabled = true;

                AppendStatusText("\nDisconnected from port.\n\n");
            }

            if (_isDisposed) return;
            if (Dispatcher.UIThread.CheckAccess())
            {
                ResetDisconnectedUi();
            }
            else
            {
                Dispatcher.UIThread.Post(ResetDisconnectedUi);
            }
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            Dispose();
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            Disconnect();
        }

        private Task<string?> AutoDetectPortAsync(int baudRate, CancellationToken token)
        {
            return Task.Run(async () =>
            {
                string[] ports;
                try
                {
                    ports = SerialPort.GetPortNames();
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
                {
                    SpanCoderDiagnostics.LogWarning($"[SerialRepl] Failed enumerating serial ports during auto-detect: {ex.Message}");
                    return null;
                }

                foreach (var port in ports)
                {
                    if (token.IsCancellationRequested) return null;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_isDisposed) AppendStatusText($"Probing {port}...\n");
                    });
                    using var probePort = new SerialPort(port, baudRate)
                    {
                        ReadTimeout = 300,
                        WriteTimeout = 300,
                        DtrEnable = true,
                        RtsEnable = true
                    };

                    try
                    {
                        probePort.Open();
                        probePort.DiscardInBuffer();
                        probePort.DiscardOutBuffer();

                        // Send Stop (Ctrl+C) followed by Newline to enter REPL mode
                        probePort.Write(new byte[] { 3 }, 0, 1);
                        await Task.Delay(100, token);
                        probePort.Write("\r\n");

                        var startTime = DateTime.UtcNow;
                        var sb = new StringBuilder();
                        while ((DateTime.UtcNow - startTime).TotalMilliseconds < 800)
                        {
                            token.ThrowIfCancellationRequested();
                            if (probePort.BytesToRead > 0)
                            {
                                string chunk = probePort.ReadExisting();
                                sb.Append(chunk);
                                string currentText = sb.ToString();
                                if (currentText.Contains(">>>") ||
                                    currentText.Contains("MicroPython", StringComparison.OrdinalIgnoreCase) ||
                                    currentText.Contains("CircuitPython", StringComparison.OrdinalIgnoreCase))
                                {
                                    Dispatcher.UIThread.Post(() =>
                                    {
                                        if (!_isDisposed) AppendStatusText($"Found MicroPython board on {port}!\n");
                                    });
                                    return port;
                                }
                            }
                            await Task.Delay(50, token);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return null;
                    }
                    catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException or TimeoutException)
                    {
                        SpanCoderDiagnostics.LogDebug($"[SerialRepl] Probe on '{port}' failed: {ex.Message}");
                    }
                    finally
                    {
                        try
                        {
                            if (probePort.IsOpen) probePort.Close();
                        }
                        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or ObjectDisposedException)
                        {
                            SpanCoderDiagnostics.LogDebug($"[SerialRepl] Probe port close: {ex.Message}");
                        }
                    }
                }
                return null;
            }, token);
        }

        internal static string DecodeUtf8Chunk(Decoder decoder, ReadOnlySpan<byte> bytes, bool flush = false)
        {
            if (bytes.IsEmpty && !flush) return string.Empty;
            int maxChars = decoder.GetCharCount(bytes, flush);
            if (maxChars == 0)
            {
                // Advance decoder state so incomplete trailing UTF-8 bytes are buffered for the next chunk.
                decoder.GetChars(bytes, Span<char>.Empty, flush);
                return string.Empty;
            }
            char[] chars = new char[maxChars];
            int written = decoder.GetChars(bytes, chars, flush);
            return written > 0 ? new string(chars, 0, written) : string.Empty;
        }

        private async Task ReadSerialLoop(CancellationToken token)
        {
            byte[] buffer = new byte[1024];
            Decoder utf8Decoder = Encoding.UTF8.GetDecoder();

            while (!token.IsCancellationRequested)
            {
                try
                {
                    int count = 0;
                    lock (_portLock)
                    {
                        if (!_isConnected || _isDisposed || _serialPort == null || !_serialPort.IsOpen)
                        {
                            break;
                        }

                        int available = _serialPort.BytesToRead;
                        if (available > 0)
                        {
                            int toRead = Math.Min(available, buffer.Length);
                            count = _serialPort.Read(buffer, 0, toRead);
                        }
                    }

                    if (count > 0)
                    {
                        string text = DecodeUtf8Chunk(utf8Decoder, buffer.AsSpan(0, count), flush: false);
                        if (text.Length > 0)
                        {
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (!_isDisposed) AppendDeviceText(text);
                            });
                        }
                    }
                    await Task.Delay(20, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (TimeoutException)
                {
                    SpanCoderDiagnostics.LogTrace("[SerialRepl] Serial read poll timed out.");
                }
                catch (Exception ex)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_isDisposed) return;
                        AppendStatusText($"\nError reading serial port: {ex.Message}\n");
                        Disconnect();
                    });
                    break;
                }
            }
        }

        private void SendString(string text)
        {
            lock (_portLock)
            {
                if (_serialPort != null && _serialPort.IsOpen && !_isDisposed)
                {
                    try
                    {
                        _serialPort.Write(text);
                    }
                    catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException or TimeoutException)
                    {
                        SpanCoderDiagnostics.LogWarning($"[SerialRepl] Failed writing text to serial port: {ex.Message}");
                    }
                }
            }
        }

        private void SendBytes(byte[] bytes)
        {
            lock (_portLock)
            {
                if (_serialPort != null && _serialPort.IsOpen && !_isDisposed)
                {
                    try
                    {
                        _serialPort.Write(bytes, 0, bytes.Length);
                    }
                    catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException or TimeoutException)
                    {
                        SpanCoderDiagnostics.LogWarning($"[SerialRepl] Failed writing bytes to serial port: {ex.Message}");
                    }
                }
            }
        }

        private void SendStopSignal()
        {
            AppendStatusText("\n[KeyboardInterrupt / Stop sent]\n");
            SendBytes(new byte[] { 3 }); // Ctrl+C
        }

        private void SendRebootSignal()
        {
            AppendStatusText("\n[Soft Reboot sent]\n");
            SendBytes(new byte[] { 4 }); // Ctrl+D
        }

        private void OnConsoleTextInput(object? sender, TextInputEventArgs e)
        {
            if (!_isConnected) return;
            e.Handled = true;

            if (!string.IsNullOrEmpty(e.Text))
            {
                SendString(e.Text);
            }
        }

        private void OnConsoleKeyDown(object? sender, KeyEventArgs e)
        {
            if (!_isConnected) return;

            // Handle control keys that do not trigger TextInput
            if (e.Key == Key.Back)
            {
                e.Handled = true;
                SendBytes(new byte[] { 8 }); // Backspace character
            }
            else if (e.Key == Key.Delete)
            {
                e.Handled = true;
                SendBytes(new byte[] { 127 }); // Delete character
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                SendString("\r\n");
            }
            else if (e.Key == Key.Tab)
            {
                e.Handled = true;
                SendString("\t");
            }
            else if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control)
            {
                e.Handled = true;
                SendStopSignal();
            }
            else if (e.Key == Key.D && e.KeyModifiers == KeyModifiers.Control)
            {
                e.Handled = true;
                SendRebootSignal();
            }
        }
    }
}
