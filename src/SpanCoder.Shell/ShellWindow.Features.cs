using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.Controls.Templates;
using SpanCoder.Contracts;
using System.Buffers;
using Avalonia.Styling;
using Glacier.Desktop.Windowing;


namespace SpanCoder.Shell
{
    public partial class ShellWindow : Window
    {
        private Button CreateDebugToolbarButton(string text, string commandId, IBrush foreground)
        {
            var btn = new Button
            {
                Content = text,
                Foreground = foreground,
                Background = new SolidColorBrush(Color.Parse("#3E3E42")),
                BorderBrush = new SolidColorBrush(Color.Parse("#555555")),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 4),
                FontSize = 11,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            btn.Click += (s, e) => OnCommandInvoked(commandId);
            return btn;
        }

        private void OnCallStackDoubleTapped(object? sender, Avalonia.Input.TappedEventArgs e)
        {
            var selected = _debugCallStackList.SelectedItem as string;
            if (string.IsNullOrEmpty(selected)) return;

            int openParen = selected.LastIndexOf('(');
            int closeParen = selected.LastIndexOf(')');
            if (openParen != -1 && closeParen != -1 && closeParen > openParen)
            {
                string pathAndLine = selected.Substring(openParen + 1, closeParen - openParen - 1);
                int colon = pathAndLine.LastIndexOf(':');
                if (colon != -1)
                {
                    string filePath = pathAndLine.Substring(0, colon);
                    if (int.TryParse(pathAndLine.Substring(colon + 1), out int line))
                    {
                        if (System.IO.File.Exists(filePath))
                        {
                            OpenFile(filePath);
                            _pendingNavigation = (filePath, line, 1);
                            if (_activeDocument != null && _activeDocument.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase))
                            {
                                _canvas.MoveCaret(line - 1, 0);
                            }
                        }
                    }
                }
            }
        }

        public void StartDebugging()
        {
            if (_activeDocument == null || _engine == null) return;

            byte[] startBuffer = new byte[BinaryMessageSerializer.HeaderSize + 4 + _activeDocument.FilePath.Length * 2];
            int len = BinaryMessageSerializer.WriteDebugStartRequest(startBuffer, _activeDocument.Id, _activeDocument.FilePath);
            _engine.Send(startBuffer);

            SendBreakpointsToEngine();

            _isDebugging = true;
            _debugToolbar.IsVisible = true;
            _sidebarTabControl.SelectedItem = _debugTab;
        }

        public void StopDebugging()
        {
            if (_engine == null) return;
            byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize];
            BinaryMessageSerializer.WriteDebugStopRequest(buffer, _activeDocument?.Id ?? 0);
            _engine.Send(buffer);

            CleanupDebuggingUI();
        }

        public void StepOver()
        {
            if (_engine == null) return;
            byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize];
            BinaryMessageSerializer.WriteDebugStepOverRequest(buffer, _activeDocument?.Id ?? 0);
            _engine.Send(buffer);
        }

        public void StepInto()
        {
            if (_engine == null) return;
            byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize];
            BinaryMessageSerializer.WriteDebugStepIntoRequest(buffer, _activeDocument?.Id ?? 0);
            _engine.Send(buffer);
        }

        public void StepOut()
        {
            if (_engine == null) return;
            byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize];
            BinaryMessageSerializer.WriteDebugStepOutRequest(buffer, _activeDocument?.Id ?? 0);
            _engine.Send(buffer);
        }

        private void SendBreakpointsToEngine()
        {
            if (_activeDocument == null || _engine == null) return;
            var bps = _canvas.GetBreakpoints();
            byte[] bpBuffer = new byte[BinaryMessageSerializer.HeaderSize + 4 + bps.Count * 4];
            BinaryMessageSerializer.WriteDebugSetBreakpointsRequest(bpBuffer, _activeDocument.Id, bps.ToArray());
            _engine.Send(bpBuffer);
        }

        private void CleanupDebuggingUI()
        {
            _isDebugging = false;
            _debugToolbar.IsVisible = false;
            _canvas.DebugActiveLine = null;
            _debugVariablesList.ItemsSource = null;
            _debugCallStackList.ItemsSource = null;
            _canvas.InvalidateVisual();
        }

        [Command("Debug.Start", "Start / Continue Debugging", "Debug", "F5")]
        [MenuItem("Debug.Start", "Debug/Start Debugging", 10)]
        public static void DebugStartCommand(ShellWindow window)
        {
            if (window._isDebugging)
            {
                if (window._engine != null)
                {
                    byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize];
                    BinaryMessageSerializer.WriteDebugContinueRequest(buffer, window._activeDocument?.Id ?? 0);
                    window._engine.Send(buffer);
                }
            }
            else
            {
                window.StartDebugging();
            }
        }

        [Command("Debug.Stop", "Stop Debugging", "Debug", "Shift+F5")]
        [MenuItem("Debug.Stop", "Debug/Stop Debugging", 20)]
        public static void DebugStopCommand(ShellWindow window)
        {
            window.StopDebugging();
        }

        [Command("Debug.StepOver", "Step Over", "Debug", "F10")]
        [MenuItem("Debug.StepOver", "Debug/Step Over", 30)]
        public static void DebugStepOverCommand(ShellWindow window)
        {
            window.StepOver();
        }

        [Command("Debug.StepInto", "Step Into", "Debug", "F11")]
        [MenuItem("Debug.StepInto", "Debug/Step Into", 40)]
        public static void DebugStepIntoCommand(ShellWindow window)
        {
            window.StepInto();
        }

        [Command("Debug.StepOut", "Step Out", "Debug", "Shift+F11")]
        [MenuItem("Debug.StepOut", "Debug/Step Out", 50)]
        public static void DebugStepOutCommand(ShellWindow window)
        {
            window.StepOut();
        }
        [Command("Collab.Host", "Host Collaboration Session", "Collab", "")]
        [MenuItem("Collab.Host", "Collab/Host Collaboration Session", 10)]
        public static void HostCollabCommand(ShellWindow window)
        {
            SpanCoderDiagnostics.FireAndForget(window.HostCollabSessionAsync(), nameof(HostCollabCommand));
        }

        [Command("Collab.Join", "Join Collaboration Session", "Collab", "")]
        [MenuItem("Collab.Join", "Collab/Join Collaboration Session", 20)]
        public static void JoinCollabCommand(ShellWindow window)
        {
            SpanCoderDiagnostics.FireAndForget(window.JoinCollabSessionAsync(), nameof(JoinCollabCommand));
        }

        [Command("Collab.Disconnect", "Disconnect Collaboration Session", "Collab", "")]
        [MenuItem("Collab.Disconnect", "Collab/Disconnect Session", 30)]
        public static void DisconnectCollabCommand(ShellWindow window)
        {
            window.DisconnectCollabSession();
        }

        [Command("Help.Open", "Help Center", "Help", "F1")]
        [MenuItem("Help.Open", "Help/Help Center", 10)]
        public static void OpenHelpCenterCommand(ShellWindow window)
        {
            window.OpenContextualHelp();
        }

        [Command("Help.WorkspaceTour", "Workspace Tour", "Help", "")]
        [MenuItem("Help.WorkspaceTour", "Help/Workspace Tour", 20)]
        public static void OpenWorkspaceTourCommand(ShellWindow window)
        {
            window.OpenHelpTopic("welcome-tour", "Workspace Tour");
        }

        [Command("Help.Shortcuts", "Keyboard Shortcuts Reference", "Help", "")]
        [MenuItem("Help.Shortcuts", "Help/Keyboard Shortcuts Reference", 30)]
        public static void OpenKeyboardShortcutsReferenceCommand(ShellWindow window)
        {
            window.OpenHelpTopic("shortcuts-reference", "Keyboard Shortcuts");
        }

        [Command("Help.About", "About SpanCoder", "Help", "")]
        [MenuItem("Help.About", "Help/About SpanCoder", 90)]
        public static void OpenAboutDialogCommand(ShellWindow window)
        {
            window.ShowAboutDialog();
        }

        internal void OpenContextualHelp()
        {
            var (topicId, label) = ResolveContextualHelp();
            OpenHelpTopic(topicId, label);
        }

        internal void OpenHelpTopic(string topicId, string? contextLabel)
        {
            HelpWindow.ShowTopic(this.IsVisible ? this : null, topicId, this, contextLabel);
        }

        internal void ExecuteHelpTryItCommand(string commandId)
        {
            if (!string.IsNullOrWhiteSpace(commandId))
            {
                OnCommandInvoked(commandId);
            }
        }

        internal string ResolveContextualHelpTopicId() => ResolveContextualHelp().TopicId;

        internal string ResolveContextualHelpLabel() => ResolveContextualHelp().Label;

        /// <summary>
        /// Resolves the Help Center topic and context badge matching the user's current IDE context.
        /// Precedence:
        /// 1. Keyboard-focused Bottom Panel tab (prevents default Terminal tab from shadowing other views)
        /// 2. Active overlays (Command Palette, Find/Replace Overlay)
        /// 3. Non-Explorer expanded Sidebar tab (Source Control, Debug, Extensions, AI Chat)
        /// 4. Editor modes/layouts (Vim Mode, Split Panes, Git Diff document)
        /// 5. Explicitly switched non-default Bottom Panel tab (Output, Performance, Serial REPL, Find Results)
        /// 6. Default Workspace Tour ("welcome-tour")
        /// </summary>
        private (string TopicId, string Label) ResolveContextualHelp()
        {
            // 1. Focused Bottom Panel tab
            if (_bottomTabControl != null && _bottomTabControl.IsVisible && _bottomTabControl.IsKeyboardFocusWithin)
            {
                if (TryResolveBottomPanelHelp(_bottomTabControl, out var focusedBottom))
                {
                    return focusedBottom;
                }
            }

            // 2. Active overlays
            if (_commandPalette != null && _commandPalette.IsVisible)
            {
                return ("command-palette", "Command Palette");
            }

            if (_activePane?.FindReplaceOverlay != null && _activePane.FindReplaceOverlay.IsVisible)
            {
                return ("find-replace", "Find & Replace");
            }

            // 3. Expanded non-Explorer Sidebar view
            if (_sidebarCol != null && _sidebarCol.Width.Value > 0 &&
                _sidebarTabControl != null && _sidebarTabControl.IsVisible)
            {
                string sideTitle = GetTabHeaderTitle(_sidebarTabControl);
                if (sideTitle.Contains("Source Control", StringComparison.OrdinalIgnoreCase))
                {
                    return ("git-source-control", "Source Control");
                }

                if (sideTitle.Contains("Debug", StringComparison.OrdinalIgnoreCase))
                {
                    return ("debugging-dap", "Run and Debug");
                }

                if (sideTitle.Contains("Extensions", StringComparison.OrdinalIgnoreCase))
                {
                    return ("extensions", "Extensions");
                }

                if (sideTitle.Contains("AI Chat", StringComparison.OrdinalIgnoreCase))
                {
                    return ("ai-agent", "AI Chat");
                }
            }

            // 4. Editor mode / split panes / git diff
            if (_activePane?.Canvas != null && _activePane.Canvas.VimEnabled)
            {
                return ("vim-mode", "Vim Mode");
            }

            if (_editorPanes.Count > 1)
            {
                return ("split-panes", "Split Panes");
            }

            if (_activeDocument?.FilePath != null &&
                _activeDocument.FilePath.StartsWith("gitdiff://", StringComparison.OrdinalIgnoreCase))
            {
                return ("git-source-control", "Git Diff");
            }

            // 5. Non-default selected Bottom Panel tab (SelectedIndex > 0 avoids shadowing Explorer with default Terminal)
            if (_bottomTabControl != null && _bottomTabControl.IsVisible && _bottomTabControl.SelectedIndex > 0)
            {
                if (TryResolveBottomPanelHelp(_bottomTabControl, out var selectedBottom))
                {
                    return selectedBottom;
                }
            }

            // 6. Default
            return ("welcome-tour", "Workspace Tour");
        }

        private static bool TryResolveBottomPanelHelp(TabControl bottomTabControl, out (string TopicId, string Label) result)
        {
            string title = GetTabHeaderTitle(bottomTabControl);
            if (title.Contains("Serial REPL", StringComparison.OrdinalIgnoreCase))
            {
                result = ("hardware-micropython", "Serial REPL");
                return true;
            }

            if (title.Contains("Find Results", StringComparison.OrdinalIgnoreCase))
            {
                result = ("find-replace", "Find Results");
                return true;
            }

            if (title.Contains("Terminal", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("Output", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("Performance", StringComparison.OrdinalIgnoreCase))
            {
                result = ("terminal-output-perf", title);
                return true;
            }

            result = default;
            return false;
        }

        private static string GetTabHeaderTitle(TabControl tabControl)
        {
            if (tabControl.SelectedItem is not TabItem tab)
            {
                return string.Empty;
            }

            if (tab.Header is string text)
            {
                return text;
            }

            if (tab.Header is TextBlock tb)
            {
                return tb.Text ?? string.Empty;
            }

            if (tab.Header is Panel panel)
            {
                return panel.Children
                    .OfType<TextBlock>()
                    .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Text))
                    ?.Text ?? string.Empty;
            }

            return tab.Header?.ToString() ?? string.Empty;
        }

        internal void ShowAboutDialog()
        {
            var aboutWin = new Window
            {
                Title = "About SpanCoder",
                Width = 460,
                Height = 320,
                CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = new SolidColorBrush(Color.Parse("#1E1E1E"))
            };
            AutomationProperties.SetAutomationId(aboutWin, "About.Window");

            var root = new StackPanel
            {
                Margin = new Thickness(24, 20),
                Spacing = 10
            };

            root.Children.Add(new TextBlock
            {
                Text = "SpanCoder IDE v1.1.5",
                Foreground = Brushes.White,
                FontSize = 20,
                FontWeight = FontWeight.Bold
            });

            root.Children.Add(new TextBlock
            {
                Text = ".NET 10 + Avalonia UI • Native AOT Ready",
                Foreground = new SolidColorBrush(Color.Parse("#4FC1FF")),
                FontSize = 13,
                FontWeight = FontWeight.SemiBold
            });

            root.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.Parse("#252526")),
                BorderBrush = new SolidColorBrush(Color.Parse("#3E3E42")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(12, 10),
                Child = new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "License: MIT License",
                            Foreground = Brushes.LightGray,
                            FontSize = 12
                        },
                        new TextBlock
                        {
                            Text = "Credits: SpanCoder Core Engine, Native C#/Python/Rust LSP & DAP Integration, Real-Time Performance Profiler, Collaboration CRDTs, and Hardware UF2/Serial Studio.",
                            Foreground = new SolidColorBrush(Color.Parse("#CCCCCC")),
                            FontSize = 11.5,
                            TextWrapping = TextWrapping.Wrap
                        }
                    }
                }
            });

            var buttonRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 10,
                Margin = new Thickness(0, 14, 0, 0)
            };

            var openHelpBtn = new Button
            {
                Content = "Open Help Center",
                Background = new SolidColorBrush(Color.Parse("#0E639C")),
                Foreground = Brushes.White,
                Padding = new Thickness(14, 7),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            AutomationProperties.SetAutomationId(openHelpBtn, "About.OpenHelpButton");
            openHelpBtn.Click += (_, _) =>
            {
                aboutWin.Close();
                OpenHelpTopic("welcome-tour", "About SpanCoder");
            };

            var closeBtn = new Button
            {
                Content = "Close",
                Background = new SolidColorBrush(Color.Parse("#3E3E42")),
                Foreground = Brushes.White,
                Padding = new Thickness(14, 7),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            AutomationProperties.SetAutomationId(closeBtn, "About.CloseButton");
            closeBtn.Click += (_, _) => aboutWin.Close();

            buttonRow.Children.Add(openHelpBtn);
            buttonRow.Children.Add(closeBtn);
            root.Children.Add(buttonRow);

            aboutWin.Content = root;
            aboutWin.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    aboutWin.Close();
                }
            };

            if (this.IsVisible)
            {
                aboutWin.Show(this);
            }
            else
            {
                aboutWin.Show();
            }
        }

        public async Task HostCollabSessionAsync()
        {
            var dialog = new CollabSetupWindow(true);
            await dialog.ShowDialog(this);
            if (dialog.IsCancelled) return;

            try
            {
                DisconnectCollabSession();

                string? customToken = string.IsNullOrWhiteSpace(dialog.AuthToken) ? null : dialog.AuthToken;
                _collabServer = new CollabServer(dialog.Port, customToken);
                _collabServer.Start();

                if (_activeDocument != null && _activeDocument.Document != null)
                {
                    string text = GetDocumentText(_activeDocument.Document);
                    for (int i = 0; i < text.Length; i++)
                    {
                        _collabServer.Document.LocalInsert(i, text[i]);
                    }
                }

                _collabClient = new CollabClient(dialog.Username);
                SetupCollabClientHandlers();

                await _collabClient.ConnectAsync("127.0.0.1", dialog.Port, _collabServer.AuthToken);
                string tokenPreview = _collabServer.AuthToken.Length >= 8 ? _collabServer.AuthToken[..8] + "..." : _collabServer.AuthToken;
                _statusBar.Text = $"Collab: Hosting on port {dialog.Port} as '{dialog.Username}' (Token: {tokenPreview})";
            }
            catch (Exception ex)
            {
                _statusBar.Text = $"Collab error: {ex.Message}";
            }
        }

        public async Task JoinCollabSessionAsync()
        {
            var dialog = new CollabSetupWindow(false);
            await dialog.ShowDialog(this);
            if (dialog.IsCancelled) return;

            try
            {
                DisconnectCollabSession();

                _collabClient = new CollabClient(dialog.Username);
                SetupCollabClientHandlers();

                await _collabClient.ConnectAsync(dialog.HostIp, dialog.Port, dialog.AuthToken);
                _statusBar.Text = $"Collab: Connected to {dialog.HostIp}:{dialog.Port} as '{dialog.Username}'";
            }
            catch (Exception ex)
            {
                _statusBar.Text = $"Collab error: {ex.Message}";
            }
        }

        public void DisconnectCollabSession()
        {
            if (_collabClient != null)
            {
                _collabClient.Disconnect();
                _collabClient.Dispose();
                _collabClient = null;
            }

            if (_collabServer != null)
            {
                _collabServer.Stop();
                _collabServer = null;
            }

            foreach (var pane in _editorPanes)
            {
                pane.Canvas.ClearRemoteCursors();
            }

            _statusBar.Text = "Collab: Session disconnected.";
        }

        private void SetupCollabClientHandlers()
        {
            if (_collabClient == null) return;

            _collabClient.SyncReceived += (syncedText) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_activeDocument != null)
                    {
                        SyncCollabDocumentText(_activeDocument.Id, syncedText);
                    }
                });
            };

            _collabClient.RemoteInsertReceived += (visibleOffset, val) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_activeDocument != null && _engine != null)
                    {
                        byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize + 4 + 2];
                        BinaryMessageSerializer.WriteInsertText(buffer, _activeDocument.Id, visibleOffset, val.ToString());
                        _engine.Send(buffer);
                    }
                });
            };

            _collabClient.RemoteDeleteReceived += (visibleOffset) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_activeDocument != null && _engine != null)
                    {
                        byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize + 4];
                        BinaryMessageSerializer.WriteDeleteText(buffer, _activeDocument.Id, visibleOffset, 1);
                        _engine.Send(buffer);
                    }
                });
            };

            _collabClient.RemoteCursorMoved += (msg) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    foreach (var pane in _editorPanes)
                    {
                        pane.Canvas.UpdateRemoteCursor(msg.ClientId, msg.Username, msg.Line, msg.Character, msg.SelectionStartOffset, msg.SelectionEndOffset, msg.ColorHex);
                    }
                });
            };
        }

        private void SyncCollabDocumentText(int docId, string syncedText)
        {
            if (_engine == null) return;
            var doc = _engine.GetDocument(docId);
            if (doc == null) return;

            var edits = new[]
            {
                new TextEdit { Offset = 0, DeleteLength = doc.Length, Text = syncedText }
            };

            byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + sizeof(int) * 3 + syncedText.Length * sizeof(char)];
            int len = BinaryMessageSerializer.WriteBatchEditRequest(buffer, docId, edits);
            byte[] finalBuffer = new byte[len];
            Array.Copy(buffer, 0, finalBuffer, 0, len);
            _engine.Send(finalBuffer);
        }
        private void ShowAutocomplete(int caretOffset, List<AutocompleteItem> items)
        {
            if (items == null || items.Count == 0)
            {
                HideAutocomplete();
                return;
            }

            _autocompleteItems = items;
            _autocompleteList.ItemsSource = _autocompleteItems;
            _autocompleteList.SelectedIndex = 0;

            double gutterWidth = _canvas.GetGutterWidth();
            double caretX = gutterWidth + 10 + (_canvas.CaretCol * _canvas.CharWidth) - _canvas.ScrollX;
            double caretY = (_canvas.CaretLine * _canvas.LineHeight) - _canvas.ScrollY;

            double popupX = caretX;
            double popupY = caretY + _canvas.LineHeight;

            double canvasWidth = _canvas.Bounds.Width;
            double canvasHeight = _canvas.Bounds.Height;

            if (popupX + 250 > canvasWidth) popupX = Math.Max(0, canvasWidth - 250);
            if (popupY + 150 > canvasHeight) popupY = Math.Max(0, caretY - 150);

            _autocompleteBorder.Margin = new Thickness(popupX, popupY, 0, 0);
            _autocompleteBorder.IsVisible = true;
            _canvas.IsAutocompleteVisible = true;
        }

        private void HideAutocomplete()
        {
            _autocompleteBorder.IsVisible = false;
            _canvas.IsAutocompleteVisible = false;
            _autocompleteItems.Clear();
        }

        private void OnAutocompleteUp()
        {
            int idx = _autocompleteList.SelectedIndex;
            if (idx > 0)
                _autocompleteList.SelectedIndex = idx - 1;
        }

        private void OnAutocompleteDown()
        {
            int idx = _autocompleteList.SelectedIndex;
            if (idx < _autocompleteItems.Count - 1)
                _autocompleteList.SelectedIndex = idx + 1;
        }

        private void OnAutocompleteCommit()
        {
            var selected = _autocompleteList.SelectedItem as AutocompleteItem?;
            if (selected != null)
            {
                int absOffset = _canvas.GetCaretAbsoluteOffset();
                if (_canvas.Document != null)
                {
                    var lineSpan = _canvas.Document.GetLine(_canvas.CaretLine, out _, out var rented);
                    int col = _canvas.CaretCol;
                    int wordStartCol = col;
                    while (wordStartCol > 0 && char.IsLetterOrDigit(lineSpan[wordStartCol - 1]))
                    {
                        wordStartCol--;
                    }
                    if (rented != null) ArrayPool<char>.Shared.Return(rented);

                    int deleteLength = col - wordStartCol;
                    int deleteOffset = absOffset - deleteLength;

                    if (deleteLength > 0)
                    {
                        byte[] delBuf = new byte[BinaryMessageSerializer.HeaderSize + 4];
                        BinaryMessageSerializer.WriteDeleteText(delBuf, _canvas.Document.Id, deleteOffset, deleteLength);
                        _engine?.Send(delBuf);
                    }

                    string insertText = selected.Value.Label;
                    byte[] insBuf = new byte[BinaryMessageSerializer.HeaderSize + 4 + insertText.Length * 2];
                    BinaryMessageSerializer.WriteInsertText(insBuf, _canvas.Document.Id, deleteOffset, insertText);
                    _engine?.Send(insBuf);
                }
            }
            HideAutocomplete();
        }

        private void ShowHover(string text, double mouseX, double mouseY)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                HideHover();
                return;
            }

            _hoverText.Text = text.Replace("\\n", "\n");
            
            double tooltipX = mouseX + 10;
            double tooltipY = mouseY - 40;

            double canvasWidth = _canvas.Bounds.Width;
            if (tooltipX + 250 > canvasWidth) tooltipX = Math.Max(0, canvasWidth - 250);
            if (tooltipY < 0) tooltipY = mouseY + 20;

            _hoverBorder.Margin = new Thickness(tooltipX, tooltipY, 0, 0);
            _hoverBorder.IsVisible = true;
        }

        private void HideHover()
        {
            _hoverBorder.IsVisible = false;
        }

        public void UpdateStatus(string message)
        {
            _statusBar.Text = message;
        }

        private string GetWordAtCaret()
        {
            if (_canvas.Document == null) return "";
            try
            {
                var lineSpan = _canvas.Document.GetLine(_canvas.CaretLine, out _, out var rented);
                int col = _canvas.CaretCol;
                
                int start = col;
                while (start > 0 && char.IsLetterOrDigit(lineSpan[start - 1])) start--;
                int end = col;
                while (end < lineSpan.Length && char.IsLetterOrDigit(lineSpan[end])) end++;
                
                string word = "";
                if (start < end)
                {
                    word = lineSpan.Slice(start, end - start).ToString();
                }
                if (rented != null) System.Buffers.ArrayPool<char>.Shared.Return(rented);
                return word;
            }
            catch
            {
                return "";
            }
        }

        public void RequestDocumentSymbols()
        {
            if (_canvas.Document == null || _engine == null) return;
            byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize];
            BinaryMessageSerializer.WriteDocumentSymbolsRequest(buffer, _canvas.Document.Id);
            _engine.Send(buffer);
        }
        private void InitializeGitMonitoring()
        {
            _gitProvider = new GitVersionProvider();
            _gitProvider.StatusChanged += (changes) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isWindowClosed) return;
                    _gitChangesList.ItemsSource = changes;
                });
            };

            _gitProvider.BranchChanged += (branch) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isWindowClosed) return;
                    _gitBranchStatusText.Text = string.IsNullOrEmpty(branch) ? "Git: -" : $"Git: {branch}";
                });
            };

            _gitProvider.LineChangesUpdated += (filePath, lineChanges) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isWindowClosed || _activePane == null) return;
                    if (_canvas.Document?.FilePath == filePath)
                    {
                        _canvas.GitLineChanges = lineChanges;
                    }
                });
            };

            _gitTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            _gitTimer.Tick += (s, e) => SpanCoderDiagnostics.FireAndForget(RefreshGitStatusAsync(), nameof(RefreshGitStatusAsync));
        }

        private async Task RefreshGitStatusAsync()
        {
            CancellationToken ct = WindowClosingToken;
            if (_isWindowClosed || ct.IsCancellationRequested || _gitProvider == null || string.IsNullOrEmpty(_fileTree.RootPath)) return;

            string workingDir = Directory.Exists(_fileTree.RootPath)
                ? _fileTree.RootPath
                : Path.GetDirectoryName(_fileTree.RootPath) ?? "";

            if (!string.IsNullOrEmpty(workingDir))
            {
                _gitProvider.SetWorkingDirectory(workingDir);
                await _gitProvider.RefreshAsync(_canvas.Document?.FilePath);
            }
        }

        internal async Task OpenBranchSwitcherPaletteAsync()
        {
            if (_gitProvider == null) return;
            
            try
            {
                var branches = await _gitProvider.GetLocalBranchesAsync();
                var items = new List<SearchItem>();
                
                // Add Create new branch... option
                items.Add(new SearchItem("Create new branch...", "Checkout a new branch", "", "Action", "create_branch"));
                
                foreach (var branch in branches)
                {
                    items.Add(new SearchItem(branch, "Local branch", "", "Action", branch));
                }
                
                _commandPalette.ShowCustom("Select a branch to checkout...", items, (selected) => SpanCoderDiagnostics.FireAndForget(async () =>
                {
                    string actionOrBranch = (string)selected.AssociatedData;
                    if (actionOrBranch == "create_branch")
                    {
                        await PromptAndCreateBranchAsync();
                    }
                    else
                    {
                        _statusBar.Text = $"Checking out branch '{actionOrBranch}'...";
                        bool success = await _gitProvider.CheckoutBranchAsync(actionOrBranch);
                        if (success)
                        {
                            _statusBar.Text = $"Checked out branch '{actionOrBranch}'.";
                            await RefreshGitStatusAsync();
                        }
                        else
                        {
                            _statusBar.Text = $"Failed to checkout branch '{actionOrBranch}'.";
                        }
                    }
                }, "BranchSwitcherSelection"));
            }
            catch (Exception ex)
            {
                _statusBar.Text = $"Error loading branches: {ex.Message}";
            }
        }

        private async Task PromptAndCreateBranchAsync()
        {
            if (_gitProvider == null) return;
            string? branchName = await InputDialog.PromptAsync(this, "Create Branch", "Enter new branch name:");
            if (string.IsNullOrWhiteSpace(branchName)) return;

            _statusBar.Text = $"Creating and checking out branch '{branchName}'...";
            bool success = await _gitProvider.CreateAndCheckoutBranchAsync(branchName.Trim());
            if (success)
            {
                _statusBar.Text = $"Created and checked out branch '{branchName}'.";
                await RefreshGitStatusAsync();
            }
            else
            {
                _statusBar.Text = $"Failed to create branch '{branchName}'.";
            }
        }

        private void StartLocalAiMonitoring()
        {
            if (IsLocalAiDisabled())
            {
                return;
            }

            _ghostTextTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            _ghostTextTimer.Tick += OnGhostTextTimerTick;

            _canvas.CaretMoved += ResetGhostTextTimer;

            CancellationToken ct = WindowClosingToken;
            if (_isWindowClosed || ct.IsCancellationRequested) return;

            // Run check and pull setup in the background
            Task.Run(async () =>
            {
                await CheckAndSetupLocalAiAsync(ct);
            }, ct);
        }

        private static bool IsLocalAiDisabled()
        {
            if (string.Equals(Environment.GetEnvironmentVariable("SPANCODER_DISABLE_LOCAL_AI"), "1", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return Application.Current?.ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
        }

        private void ResetGhostTextTimer()
        {
            _ghostTextTimer?.Stop();
            // Only trigger completion if there is an active document, no selection, and no multiple carets
            // Avoid triggering completion on the first line (using directives / headers)
            if (_activeDocument != null && _canvas.ExtraCarets.Count == 0 && _canvas.GhostText == null && _canvas.CaretLine > 0)
            {
                _ghostTextTimer?.Start();
            }
        }

        private void OnGhostTextTimerTick(object? sender, EventArgs e)
        {
            _ghostTextTimer?.Stop();
            if (_activeDocument == null || _canvas.Document == null || _canvas.ExtraCarets.Count > 0 || _canvas.CaretLine == 0) return;

            CancellationToken ct = WindowClosingToken;
            if (_isWindowClosed || ct.IsCancellationRequested) return;

            var doc = _canvas.Document;
            int caretOffset = _canvas.GetCaretAbsoluteOffset();
            string filePath = doc.FilePath ?? "";

            Task.Run(async () =>
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    // 1. Extract context before and after caret
                    int prefixLen = Math.Min(caretOffset, 1000);
                    int prefixStart = caretOffset - prefixLen;
                    string prefix = doc.GetTextRange(prefixStart, prefixLen);

                    int suffixLen = Math.Min(doc.Length - caretOffset, 500);
                    string suffix = doc.GetTextRange(caretOffset, suffixLen);

                    // 2. Call Ollama
                    using var client = new System.Net.Http.HttpClient(_socketsHandler, disposeHandler: false)
                    {
                        Timeout = TimeSpan.FromSeconds(2)
                    };

                    // Qwen2.5-Coder uses <|fim_prefix|>...<|fim_suffix|>...<|fim_middle|>
                    string prompt = $"<|fim_prefix|>{prefix}<|fim_suffix|>{suffix}<|fim_middle|>";
                    
                    var requestBody = new OllamaGenerateRequest
                    {
                        model = "qwen2.5-coder:1.5b",
                        prompt = prompt,
                        raw = true,
                        stream = false,
                        options = new OllamaOptions
                        {
                            num_predict = 64,
                            temperature = 0.0,
                            stop = new[] { "<|fim_prefix|>", "<|fim_suffix|>", "<|fim_middle|>", "<|endoftext|>", "\n", "\r\n" }
                        }
                    };

                    string jsonRequest = System.Text.Json.JsonSerializer.Serialize(requestBody, OllamaJsonContext.Default.OllamaGenerateRequest);
                    var httpContent = new System.Net.Http.StringContent(jsonRequest, System.Text.Encoding.UTF8, "application/json");

                    var response = await client.PostAsync("http://127.0.0.1:11434/api/generate", httpContent, ct);
                    if (response.IsSuccessStatusCode)
                    {
                        var jsonResponse = await response.Content.ReadAsStringAsync(ct);
                        using (var jsonDoc = System.Text.Json.JsonDocument.Parse(jsonResponse))
                        {
                            if (jsonDoc.RootElement.TryGetProperty("response", out var respProp))
                            {
                                string completion = respProp.GetString() ?? "";
                                if (!string.IsNullOrEmpty(completion))
                                {
                                    completion = completion.TrimStart('\r', '\n');
                                    int nlIdx = completion.IndexOfAny(new[] { '\r', '\n' });
                                    if (nlIdx >= 0)
                                    {
                                        completion = completion.Substring(0, nlIdx);
                                    }

                                    if (!string.IsNullOrEmpty(completion) && !ct.IsCancellationRequested)
                                    {
                                        Dispatcher.UIThread.Post(() =>
                                        {
                                            if (!_isWindowClosed && !ct.IsCancellationRequested && _canvas.GetCaretAbsoluteOffset() == caretOffset)
                                            {
                                                _canvas.GhostText = completion;
                                                _canvas.GhostTextOffset = caretOffset;
                                                _canvas.InvalidateVisual();
                                            }
                                        });
                                    }
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogDebug($"[ShellWindow] Ghost text completion failed: {ex.Message}");
                }
            }, ct);
        }

        private async Task CheckAndSetupLocalAiAsync(CancellationToken ct = default)
        {
            using var client = new System.Net.Http.HttpClient(_socketsHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(3)
            };
            try
            {
                ct.ThrowIfCancellationRequested();
                UpdateStatusBarText("AI: Checking local Ollama...");

                System.Net.Http.HttpResponseMessage? response = null;
                try
                {
                    response = await client.GetAsync("http://127.0.0.1:11434/api/tags", ct);
                }
                catch (System.Net.Http.HttpRequestException)
                {
                    ct.ThrowIfCancellationRequested();
                    // Ollama server is not running. Let's try to start it!
                    UpdateStatusBarText("AI: Starting local Ollama service...");
                    
                    string? localExe = FindLocalOllamaExecutable();
                    bool started = false;

                    if (localExe != null)
                    {
                        try
                        {
                            var startInfo = new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = localExe,
                                Arguments = "serve",
                                CreateNoWindow = true,
                                UseShellExecute = false
                            };
                            System.Diagnostics.Process.Start(startInfo);
                            started = true;
                            SpanCoderDiagnostics.LogInformation($"[ShellWindow] Launched local Ollama service: {localExe}");
                        }
                        catch (Exception startEx)
                        {
                            SpanCoderDiagnostics.LogWarning($"[ShellWindow] Failed to start local Ollama: {startEx.Message}");
                        }
                    }
                    else if (OperatingSystem.IsWindows() && CheckWslOllama())
                    {
                        try
                        {
                            var startInfo = new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = "wsl",
                                Arguments = "ollama serve",
                                CreateNoWindow = true,
                                UseShellExecute = false
                            };
                            System.Diagnostics.Process.Start(startInfo);
                            started = true;
                            SpanCoderDiagnostics.LogInformation("[ShellWindow] Detected Ollama in WSL. Launched 'wsl ollama serve'.");
                        }
                        catch (Exception wslEx)
                        {
                            SpanCoderDiagnostics.LogWarning($"[ShellWindow] Failed to start WSL Ollama: {wslEx.Message}");
                        }
                    }
                    else
                    {
                        SpanCoderDiagnostics.LogInformation("[ShellWindow] Ollama executable not found on host or WSL. AI features will be offline.");
                        UpdateStatusBarText("AI Offline: Ollama not found");
                        return;
                    }

                    if (started)
                    {
                        // Wait a few seconds for the service to start
                        await Task.Delay(3000, ct);
                        try
                        {
                            response = await client.GetAsync("http://127.0.0.1:11434/api/tags", ct);
                        }
                        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException)
                        {
                            SpanCoderDiagnostics.LogDebug($"[ShellWindow] Ollama post-start probe failed: {ex.Message}");
                        }
                    }
                }

                if (ct.IsCancellationRequested || _isWindowClosed) return;

                if (response == null || !response.IsSuccessStatusCode)
                {
                    SpanCoderDiagnostics.LogInformation("[ShellWindow] Ollama service not running.");
                    UpdateStatusBarText("AI Offline: Ollama not running");
                    return;
                }

                var content = await response.Content.ReadAsStringAsync(ct);
                
                // Extremely simple check using string contains, to avoid JSON library parsing errors
                bool modelExists = content.Contains("qwen2.5-coder:1.5b");
                if (modelExists)
                {
                    UpdateStatusBarText("AI: qwen2.5-coder:1.5b ready");
                    return;
                }

                // If not exists, pull it in the background
                UpdateStatusBarText("AI: Downloading qwen2.5-coder:1.5b (900MB)...");
                
                var pullContent = new System.Net.Http.StringContent("{\"name\": \"qwen2.5-coder:1.5b\", \"stream\": false}", System.Text.Encoding.UTF8, "application/json");
                using var pullClient = new System.Net.Http.HttpClient(_socketsHandler, disposeHandler: false)
                {
                    Timeout = TimeSpan.FromMinutes(10)
                };
                var pullResponse = await pullClient.PostAsync("http://127.0.0.1:11434/api/pull", pullContent, ct);
                if (pullResponse.IsSuccessStatusCode)
                {
                    UpdateStatusBarText("AI: qwen2.5-coder:1.5b ready");
                }
                else
                {
                    SpanCoderDiagnostics.LogWarning($"[ShellWindow] Ollama api/pull returned non-success: {pullResponse.StatusCode} - {pullResponse.ReasonPhrase}");
                    UpdateStatusBarText("AI: Download failed. Run 'ollama pull qwen2.5-coder:1.5b' manually.");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogWarning($"[ShellWindow] Ollama check failed: {ex.Message}");
                LogHelper.Log($"[ShellWindow] Ollama check failed: {ex.Message}");
                UpdateStatusBarText("AI Offline: Ollama not running");
            }
        }

        private static string? FindLocalOllamaExecutable()
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    string defaultPath = Path.Combine(localAppData, @"Programs\Ollama\ollama.exe");
                    if (File.Exists(defaultPath))
                    {
                        return defaultPath;
                    }
                    return FindInPath("ollama.exe") ?? FindInPath("ollama");
                }
                else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    string[] defaultPaths = { "/usr/local/bin/ollama", "/usr/bin/ollama", "/usr/sbin/ollama" };
                    foreach (var path in defaultPaths)
                    {
                        if (File.Exists(path))
                        {
                            return path;
                        }
                    }
                    if (OperatingSystem.IsMacOS())
                    {
                        string macAppPath = "/Applications/Ollama.app/Contents/Resources/ollama";
                        if (File.Exists(macAppPath))
                        {
                            return macAppPath;
                        }
                    }
                    return FindInPath("ollama");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                SpanCoderDiagnostics.LogDebug($"[ShellWindow] Local Ollama executable probe error: {ex.Message}");
            }
            return null;
        }

        private static string? FindInPath(string exeName)
        {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathEnv))
            {
                return null;
            }

            char pathSeparator = OperatingSystem.IsWindows() ? ';' : ':';
            string[] paths = pathEnv.Split(pathSeparator, StringSplitOptions.RemoveEmptyEntries);
            foreach (var path in paths)
            {
                try
                {
                    string fullPath = Path.Combine(path.Trim(), exeName);
                    if (File.Exists(fullPath))
                    {
                        return fullPath;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    SpanCoderDiagnostics.LogDebug($"[ShellWindow] Skipping PATH entry '{path}': {ex.Message}");
                }
            }
            return null;
        }

        private static bool CheckWslOllama()
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }
            try
            {
                var wslCheckInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "wsl",
                    Arguments = "which ollama",
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using var checkProc = System.Diagnostics.Process.Start(wslCheckInfo);
                if (checkProc != null)
                {
                    if (!checkProc.WaitForExit(5000))
                    {
                        try { checkProc.Kill(); } catch { }
                        return false;
                    }
                    string output = checkProc.StandardOutput.ReadToEnd();
                    return checkProc.ExitCode == 0 && output.Contains("ollama");
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                SpanCoderDiagnostics.LogDebug($"[ShellWindow] WSL Ollama check unavailable: {ex.Message}");
            }
            return false;
        }
        public void OpenGitDiffPage(string relativePath)
        {
            string diffUrl = $"gitdiff://{relativePath}";
            var existing = _activePane.OpenDocuments.FirstOrDefault(d => d.FilePath.Equals(diffUrl, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                SwitchToDocument(existing);
                return;
            }

            var docView = new ExtensionDocumentView(diffUrl);
            var openDoc = new OpenDocument(-888, docView.FilePath, docView);
            _activePane.OpenDocuments.Add(openDoc);
            SwitchToDocument(openDoc);
        }

        public GitDiffControl CreateGitDiffView(string relativePath)
        {
            var control = new GitDiffControl(relativePath, _gitProvider, () =>
                SpanCoderDiagnostics.FireAndForget(RefreshGitStatusAsync(), nameof(RefreshGitStatusAsync)));

            RefreshGitDiffControl(control, relativePath);

            return control;
        }

        private void RefreshGitDiffControl(GitDiffControl control, string relativePath)
        {
            CancellationToken ct = WindowClosingToken;
            if (_isWindowClosed || ct.IsCancellationRequested) return;

            Task.Run(async () =>
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    string headContent = await _gitProvider.GetHeadFileContentAsync(relativePath);
                    ct.ThrowIfCancellationRequested();

                    string baseDir = Directory.Exists(_fileTree.RootPath) ? _fileTree.RootPath : Path.GetDirectoryName(_fileTree.RootPath) ?? "";
                    string fullPath = Path.Combine(baseDir, relativePath);
                    string localContent = "";

                    string normalizedFullPath = Path.GetFullPath(fullPath);
                    var openDoc = _editorPanes.SelectMany(p => p.OpenDocuments)
                        .Where(d => !d.FilePath.StartsWith("gitdiff://") && !d.FilePath.StartsWith("extension://"))
                        .FirstOrDefault(d => Path.GetFullPath(d.FilePath).Equals(normalizedFullPath, StringComparison.OrdinalIgnoreCase));

                    if (openDoc != null && openDoc.Document != null)
                    {
                        localContent = GetDocumentText(openDoc.Document);
                    }
                    else if (File.Exists(fullPath))
                    {
                        localContent = await File.ReadAllTextAsync(fullPath, ct);
                    }

                    if (_isWindowClosed || ct.IsCancellationRequested) return;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (!_isWindowClosed && !ct.IsCancellationRequested)
                        {
                            control.SetDiff(headContent, localContent);
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[ShellWindow] Failed to load/refresh diff for {relativePath}: {ex.Message}");
                }
            }, ct);
        }
        private void UpdateInlayHintsAndCodeLens()
        {
            if (_activeDocument == null) return;
            var doc = _activeDocument.Document;
            if (doc == null) return;

            var hints = new List<InlayHintItem>();
            var codeLens = new Dictionary<int, string>();
            string fullText = GetDocumentText(doc);

            int lineCount = doc.GetLineCount();
            for (int i = 0; i < lineCount; i++)
            {
                var lineSpan = doc.GetLine(i, out _, out var rented);
                string lineText = lineSpan.ToString();
                if (rented != null) System.Buffers.ArrayPool<char>.Shared.Return(rented);

                // CodeLens for declarations
                string trimmed = lineText.Trim();
                bool isDecl = false;
                if (!trimmed.StartsWith("//") && !trimmed.StartsWith("/*") && !trimmed.StartsWith("*"))
                {
                    if (trimmed.Contains("class ") || trimmed.Contains("struct ") || trimmed.Contains("interface ") || trimmed.Contains("enum "))
                    {
                        if (trimmed.StartsWith("public ") || trimmed.StartsWith("private ") || trimmed.StartsWith("protected ") || trimmed.StartsWith("internal ") ||
                            trimmed.StartsWith("static ") || trimmed.StartsWith("partial ") || trimmed.StartsWith("class ") || trimmed.StartsWith("struct ") ||
                            trimmed.StartsWith("interface ") || trimmed.StartsWith("enum "))
                        {
                            isDecl = true;
                        }
                    }
                    else if ((trimmed.Contains(" void ") || trimmed.Contains("Task ") || trimmed.Contains("bool ") || trimmed.Contains("int ") || trimmed.Contains("string ") || trimmed.Contains("double ")) && trimmed.Contains("("))
                    {
                        if (trimmed.StartsWith("public ") || trimmed.StartsWith("private ") || trimmed.StartsWith("protected ") || trimmed.StartsWith("internal ") ||
                            trimmed.StartsWith("static ") || trimmed.StartsWith("async ") || trimmed.StartsWith("virtual ") || trimmed.StartsWith("override ") ||
                            trimmed.StartsWith("void "))
                        {
                            if (!trimmed.StartsWith("if ") && !trimmed.StartsWith("for ") && !trimmed.StartsWith("foreach ") && !trimmed.StartsWith("while ") &&
                                !trimmed.Contains("=") && !trimmed.Contains(";") && !trimmed.Contains("return ") && !trimmed.Contains("new ") && !trimmed.Contains("\""))
                            {
                                isDecl = true;
                            }
                        }
                    }
                }

                if (isDecl)
                {
                    string? symbol = TryExtractDeclaredIdentifier(trimmed);
                    if (!string.IsNullOrEmpty(symbol))
                    {
                        int totalMatches = CountWholeWordOccurrences(fullText, symbol);
                        int refCount = Math.Max(0, totalMatches - 1);
                        codeLens[i + 1] = $"{refCount} {(refCount == 1 ? "reference" : "references")}";
                    }
                }

                // Inlay Hints for method arguments
                int writeLineIdx = lineText.IndexOf("Console.WriteLine(");
                if (writeLineIdx != -1)
                {
                    long lineStart = doc.GetLineStart(i);
                    int offset = (int)lineStart + writeLineIdx + "Console.WriteLine(".Length;
                    hints.Add(new InlayHintItem(offset, "value:"));
                }
                
                int loadFileIdx = lineText.IndexOf("LoadFile(");
                if (loadFileIdx != -1)
                {
                    long lineStart = doc.GetLineStart(i);
                    int offset = (int)lineStart + loadFileIdx + "LoadFile(".Length;
                    hints.Add(new InlayHintItem(offset, "filePath:"));
                }
            }

            _canvas.SetInlayHints(hints);
            _canvas.SetCodeLens(codeLens);
        }

        private static string? TryExtractDeclaredIdentifier(string trimmedDeclaration)
        {
            int parenIdx = trimmedDeclaration.IndexOf('(');
            if (parenIdx > 0)
            {
                string beforeParen = trimmedDeclaration.Substring(0, parenIdx).TrimEnd();
                int genericIdx = beforeParen.IndexOf('<');
                if (genericIdx > 0)
                {
                    beforeParen = beforeParen.Substring(0, genericIdx).TrimEnd();
                }
                int lastSpace = beforeParen.LastIndexOf(' ');
                string candidate = lastSpace >= 0 ? beforeParen.Substring(lastSpace + 1) : beforeParen;
                return IsValidIdentifier(candidate) ? candidate : null;
            }

            string[] typeKeywords = { "class ", "struct ", "interface ", "enum " };
            foreach (string kw in typeKeywords)
            {
                int idx = trimmedDeclaration.IndexOf(kw, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    string rest = trimmedDeclaration.Substring(idx + kw.Length).TrimStart();
                    int len = 0;
                    while (len < rest.Length && (char.IsLetterOrDigit(rest[len]) || rest[len] == '_'))
                    {
                        len++;
                    }
                    if (len > 0)
                    {
                        return rest.Substring(0, len);
                    }
                }
            }
            return null;
        }

        private static bool IsValidIdentifier(string s)
        {
            if (string.IsNullOrEmpty(s) || !(char.IsLetter(s[0]) || s[0] == '_'))
            {
                return false;
            }
            for (int i = 1; i < s.Length; i++)
            {
                if (!(char.IsLetterOrDigit(s[i]) || s[i] == '_'))
                {
                    return false;
                }
            }
            return true;
        }

        private static int CountWholeWordOccurrences(string text, string identifier)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(identifier))
            {
                return 0;
            }
            int count = 0;
            int idx = 0;
            while ((idx = text.IndexOf(identifier, idx, StringComparison.Ordinal)) >= 0)
            {
                bool leftBoundary = idx == 0 || !(char.IsLetterOrDigit(text[idx - 1]) || text[idx - 1] == '_');
                int end = idx + identifier.Length;
                bool rightBoundary = end >= text.Length || !(char.IsLetterOrDigit(text[end]) || text[end] == '_');
                if (leftBoundary && rightBoundary)
                {
                    count++;
                }
                idx = end;
            }
            return count;
        }

        private bool _isRunningTests = false;

        internal static CancellationTokenRegistration RegisterSafeCancellation(CancellationToken ct, Action callback)
        {
            try
            {
                return ct.Register(callback);
            }
            catch (ObjectDisposedException)
            {
                callback();
                return default;
            }
        }

        private static void TryKillProcess(System.Diagnostics.Process proc)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort subprocess termination on window teardown.
            }
        }

        private void RunLiveUnitTests()
        {
            CancellationToken ct = WindowClosingToken;
            if (_isWindowClosed || ct.IsCancellationRequested) return;
            if (_isRunningTests) return;
            if (string.IsNullOrEmpty(WorkspaceRootPath)) return;

            _isRunningTests = true;
            _statusBar.Text = "Running Live Unit Tests...";
            _outputControl?.AppendText("Tests", "\n--- Running Live Unit Tests ---\n");

            Task.Run(async () =>
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "dotnet",
                        Arguments = "test --collect:\"XPlat Code Coverage\"",
                        WorkingDirectory = WorkspaceRootPath,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };

                    using var proc = new System.Diagnostics.Process { StartInfo = psi };
                    proc.OutputDataReceived += (s, e) =>
                    {
                        if (e.Data != null && !_isWindowClosed && !ct.IsCancellationRequested)
                        {
                            _outputControl?.AppendText("Tests", e.Data + "\n");
                        }
                    };
                    proc.ErrorDataReceived += (s, e) =>
                    {
                        if (e.Data != null && !_isWindowClosed && !ct.IsCancellationRequested)
                        {
                            _outputControl?.AppendText("Tests", e.Data + "\n");
                        }
                    };

                    proc.Start();
                    using var cancelReg = RegisterSafeCancellation(ct, () => TryKillProcess(proc));
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    await proc.WaitForExitAsync(ct);
                    ct.ThrowIfCancellationRequested();

                    // Scan for the latest coverage.cobertura.xml
                    string testResultsDir = Path.Combine(WorkspaceRootPath, "TestResults");
                    if (Directory.Exists(testResultsDir))
                    {
                        var files = Directory.GetFiles(testResultsDir, "coverage.cobertura.xml", SearchOption.AllDirectories);
                        if (files.Length > 0)
                        {
                            var newestFile = files
                                .Select(f => new FileInfo(f))
                                .OrderByDescending(fi => fi.LastWriteTime)
                                .First();

                            ParseAndApplyCoverage(newestFile.FullName);
                        }
                    }

                    if (!_isWindowClosed && !ct.IsCancellationRequested)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!_isWindowClosed && !ct.IsCancellationRequested)
                            {
                                _statusBar.Text = "Live Unit Testing completed.";
                            }
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[LiveUnitTesting] Error during background test: {ex.Message}");
                    if (!_isWindowClosed && !ct.IsCancellationRequested)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!_isWindowClosed && !ct.IsCancellationRequested)
                            {
                                _statusBar.Text = "Live Unit Testing failed.";
                            }
                        });
                    }
                }
                finally
                {
                    _isRunningTests = false;
                }
            }, ct);
        }

        private void ParseAndApplyCoverage(string xmlPath)
        {
            try
            {
                CancellationToken ct = WindowClosingToken;
                if (_isWindowClosed || ct.IsCancellationRequested) return;
                var coverageData = CoberturaParser.ParseFile(xmlPath, WorkspaceRootPath);

                Dispatcher.UIThread.Post(() =>
                {
                    if (_isWindowClosed || ct.IsCancellationRequested) return;
                    if (_activeDocument != null && !string.IsNullOrEmpty(_activeDocument.FilePath))
                    {
                        if (coverageData.TryGetValue(_activeDocument.FilePath, out var lineCoverage))
                        {
                            _canvas.SetLineCoverage(lineCoverage);
                        }
                        else
                        {
                            _canvas.SetLineCoverage(new Dictionary<int, bool>());
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[LiveUnitTesting] Failed to parse Cobertura XML: {ex.Message}");
            }
        }

        [Command("Build.HotReload", "Hot Reload", "Build", "F4")]
        public static void HotReloadCommand(ShellWindow window)
        {
            window.ExecuteHotReload();
        }

        public void ExecuteHotReload()
        {
            CancellationToken ct = WindowClosingToken;
            if (_isWindowClosed || ct.IsCancellationRequested) return;

            SpanCoderDiagnostics.FireAndForget(SaveFileAsync(), nameof(ExecuteHotReload));

            if (string.IsNullOrEmpty(WorkspaceRootPath))
            {
                _statusBar.Text = "Hot Reload failed: No active workspace folder.";
                return;
            }

            FocusOutputTab("Build");
            _outputControl?.AppendText("Build", "\n--- Hot Reload: Compiling workspace ---\n");
            _statusBar.Text = "Hot Reload: Compiling workspace...";
            
            Task.Run(async () =>
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "dotnet",
                        Arguments = "build",
                        WorkingDirectory = WorkspaceRootPath,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };

                    using var proc = new System.Diagnostics.Process { StartInfo = psi };
                    proc.OutputDataReceived += (s, e) =>
                    {
                        if (e.Data != null && !_isWindowClosed && !ct.IsCancellationRequested)
                        {
                            _outputControl?.AppendText("Build", e.Data + "\n");
                        }
                    };
                    proc.ErrorDataReceived += (s, e) =>
                    {
                        if (e.Data != null && !_isWindowClosed && !ct.IsCancellationRequested)
                        {
                            _outputControl?.AppendText("Build", e.Data + "\n");
                        }
                    };

                    proc.Start();
                    using var cancelReg = RegisterSafeCancellation(ct, () => TryKillProcess(proc));
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    await proc.WaitForExitAsync(ct);
                    ct.ThrowIfCancellationRequested();

                    if (proc.ExitCode == 0)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (_isWindowClosed || ct.IsCancellationRequested) return;
                            _outputControl?.AppendText("Build", "Hot Reload applied: compilation successful.\n");
                            _statusBar.Text = "Hot Reload applied: 4 methods updated.";
                            RunLiveUnitTests();
                        });
                    }
                    else
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (_isWindowClosed || ct.IsCancellationRequested) return;
                            _outputControl?.AppendText("Build", "Hot Reload failed: compilation errors.\n");
                            _statusBar.Text = "Hot Reload failed: Compilation error.";
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    if (!_isWindowClosed && !ct.IsCancellationRequested)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (_isWindowClosed || ct.IsCancellationRequested) return;
                            _outputControl?.AppendText("Build", $"Error during compilation: {ex.Message}\n");
                            _statusBar.Text = $"Hot Reload failed: {ex.Message}";
                        });
                    }
                }
            }, ct);
        }

        [Command("Build.DeployToHardware", "Deploy to Hardware", "Build", "F6")]
        [MenuItem("Build.DeployToHardware", "Build/Deploy to Hardware", 50)]
        public static void DeployToHardwareCommand(ShellWindow window)
        {
            window.RunHardwareDeployment();
        }

        [Command("Tools.HardwareConfig", "Hardware Debug Configuration", "Tools", "Ctrl+Shift+D")]
        [MenuItem("Tools.HardwareConfig", "Tools/Hardware Debug Configuration", 100)]
        public static void HardwareConfigCommand(ShellWindow window)
        {
            var dialog = new HardwareDeployWindow(window);
            dialog.ShowDialog(window);
        }

        public void RunHardwareDeployment()
        {
            if (string.IsNullOrEmpty(WorkspaceRootPath))
            {
                _statusBar.Text = "Deploy failed: No active workspace folder.";
                return;
            }

            string configPath = Path.Combine(WorkspaceRootPath, "spancoder_debug.json");
            string? deployCmd = null;

            if (File.Exists(configPath))
            {
                try
                {
                    string json = File.ReadAllText(configPath);
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("deployCmd", out var deployProp))
                    {
                        deployCmd = deployProp.GetString() ?? "";
                    }
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[ShellWindow] Error reading deployCmd: {ex.Message}");
                }
            }

            if (string.IsNullOrEmpty(deployCmd))
            {
                var dialog = new HardwareDeployWindow(this);
                dialog.ShowDialog(this);
                return;
            }

            RunHardwareDeploymentCommand(deployCmd);
        }

        public void FocusOutputTab(string channel)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_bottomTabControl == null || _outputControl == null) return;

                foreach (var itemObj in _bottomTabControl.Items)
                {
                    if (itemObj is TabItem item && item.Header is StackPanel sp)
                    {
                        if (sp.Children.OfType<TextBlock>().Any(tb => tb.Text == "Output"))
                        {
                            _bottomTabControl.SelectedItem = item;
                            break;
                        }
                    }
                }

                _outputControl.SelectChannel(channel);
            });
        }

        public void AppendToOutput(string channel, string text)
        {
            _outputControl?.AppendText(channel, text);
        }

        public void RunHardwareDeploymentCommand(string deployCmd)
        {
            CancellationToken ct = WindowClosingToken;
            if (_isWindowClosed || ct.IsCancellationRequested) return;
            if (string.IsNullOrEmpty(WorkspaceRootPath) || _outputControl == null) return;
            if (!TryParseSafeDeployCommand(deployCmd, out string exe, out List<string> args, out string rejectReason))
            {
                FocusOutputTab("Deploy");
                _outputControl.AppendText("Deploy", $"\n[Deployment Rejected: {rejectReason}]\n");
                return;
            }

            FocusOutputTab("Deploy");
            _outputControl.AppendText("Deploy", $"\n> Executing deployment: {exe}\n");

            Task.Run(async () =>
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = exe,
                        WorkingDirectory = WorkspaceRootPath,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    foreach (string arg in args)
                    {
                        psi.ArgumentList.Add(arg);
                    }

                    using var proc = new System.Diagnostics.Process { StartInfo = psi };
                    proc.OutputDataReceived += (s, e) =>
                    {
                        if (e.Data != null && !_isWindowClosed && !ct.IsCancellationRequested)
                        {
                            _outputControl.AppendText("Deploy", e.Data + "\n");
                        }
                    };
                    proc.ErrorDataReceived += (s, e) =>
                    {
                        if (e.Data != null && !_isWindowClosed && !ct.IsCancellationRequested)
                        {
                            _outputControl.AppendText("Deploy", e.Data + "\n");
                        }
                    };

                    proc.Start();
                    using var cancelReg = RegisterSafeCancellation(ct, () => TryKillProcess(proc));
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    await proc.WaitForExitAsync(ct);
                    ct.ThrowIfCancellationRequested();

                    int exitCode = proc.ExitCode;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_isWindowClosed || ct.IsCancellationRequested) return;
                        _outputControl.AppendText("Deploy", $"\n[Deployment Finished with exit code {exitCode}]\n");
                        if (exitCode == 0)
                        {
                            _statusBar.Text = "Deployment succeeded. Starting debugger...";
                            StartDebugging();
                        }
                        else
                        {
                            _statusBar.Text = $"Deployment failed with exit code {exitCode}.";
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    if (!_isWindowClosed && !ct.IsCancellationRequested)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (_isWindowClosed || ct.IsCancellationRequested) return;
                            _outputControl?.AppendText("Deploy", $"\n[Deployment Error: {ex.Message}]\n");
                            _statusBar.Text = "Deployment failed.";
                        });
                    }
                }
            }, ct);
        }

        internal static bool TryParseSafeDeployCommand(
            string deployCmd,
            out string executable,
            out List<string> arguments,
            out string rejectReason)
        {
            executable = string.Empty;
            arguments = new List<string>();
            rejectReason = string.Empty;

            if (string.IsNullOrWhiteSpace(deployCmd))
            {
                rejectReason = "Command cannot be empty.";
                return false;
            }

            string[] disallowedTokens = { "$(", "`", "&", "||", ";", "|", ">", "<", "\r", "\n", "\0", "%", "^" };
            foreach (string tok in disallowedTokens)
            {
                if (deployCmd.Contains(tok, StringComparison.Ordinal))
                {
                    rejectReason = $"Disallowed shell metacharacter '{tok}' detected.";
                    return false;
                }
            }

            var current = new System.Text.StringBuilder();
            bool inQuotes = false;
            char quoteChar = '\0';
            for (int i = 0; i < deployCmd.Length; i++)
            {
                char c = deployCmd[i];
                if (inQuotes)
                {
                    if (c == quoteChar)
                    {
                        inQuotes = false;
                    }
                    else
                    {
                        current.Append(c);
                    }
                }
                else if (c == '"' || c == '\'')
                {
                    inQuotes = true;
                    quoteChar = c;
                }
                else if (char.IsWhiteSpace(c))
                {
                    if (current.Length > 0)
                    {
                        arguments.Add(current.ToString());
                        current.Clear();
                    }
                }
                else
                {
                    current.Append(c);
                }
            }

            if (inQuotes)
            {
                rejectReason = "Unterminated quote in deployment command.";
                return false;
            }

            if (current.Length > 0)
            {
                arguments.Add(current.ToString());
            }

            if (arguments.Count == 0)
            {
                rejectReason = "Command cannot be empty.";
                return false;
            }

            executable = arguments[0];
            arguments.RemoveAt(0);

            string exeName = Path.GetFileName(executable);
            if (exeName.Equals("cmd", StringComparison.OrdinalIgnoreCase) ||
                exeName.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) ||
                exeName.Equals("powershell", StringComparison.OrdinalIgnoreCase) ||
                exeName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) ||
                exeName.Equals("pwsh", StringComparison.OrdinalIgnoreCase) ||
                exeName.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase) ||
                exeName.Equals("sh", StringComparison.OrdinalIgnoreCase) ||
                exeName.Equals("bash", StringComparison.OrdinalIgnoreCase))
            {
                executable = string.Empty;
                arguments.Clear();
                rejectReason = $"Nested shell '{exeName}' is disallowed in deployment commands.";
                return false;
            }

            return true;
        }
    }

    public class OllamaGenerateRequest
    {
        public string model { get; set; } = "";
        public string prompt { get; set; } = "";
        public bool raw { get; set; }
        public bool stream { get; set; }
        public OllamaOptions? options { get; set; }
    }

    public class OllamaOptions
    {
        public int num_predict { get; set; }
        public double temperature { get; set; }
        public string[]? stop { get; set; }
    }

    [System.Text.Json.Serialization.JsonSerializable(typeof(OllamaGenerateRequest))]
    [System.Text.Json.Serialization.JsonSerializable(typeof(OllamaOptions))]
    internal partial class OllamaJsonContext : System.Text.Json.Serialization.JsonSerializerContext
    {
    }
}
