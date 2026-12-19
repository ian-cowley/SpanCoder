using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Avalonia;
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
        public IWindow? NativeWindow { get; private set; }

        public void AttachNativeWindow(IWindow window)
        {
            NativeWindow = window ?? throw new ArgumentNullException(nameof(window));
            _canvas?.AttachNativeWindow(window);
            NativeWindow.Resized += (w, h) =>
            {
                Width = w;
                Height = h;
            };
        }

        public void PollEvents()
        {
            NativeWindow?.PollEvents();
            _canvas?.PollEvents();
        }
        internal EditorPane _activePane = null!;
        private readonly List<EditorPane> _editorPanes = new();
        private readonly List<TextEditorCanvas.ContextMenuItem> _extensionContextMenuItems = new();
        private Grid _editorSplitContainer = null!;

        private TextEditorCanvas _canvas => _activePane.Canvas;
        private ScrollBar _vScroll => _activePane.VScroll;
        private ScrollBar _hScroll => _activePane.HScroll;
        private StackPanel _tabsContainer => _activePane.TabsContainer;
        private List<OpenDocument> _openDocuments => _activePane.OpenDocuments;
        internal OpenDocument? _activeDocument
        {
            get => _activePane.ActiveDocument;
            set => _activePane.ActiveDocument = value;
        }

        public TextEditorCanvas ActiveCanvas => _canvas;
        internal int EditorPanesCount => _editorPanes.Count;
        internal CommandPalette CommandPalette => _commandPalette;
        internal Border GitBranchStatusBlock => _gitBranchStatusBlock;
        internal Button? BtnGitRefresh;
        internal Button? BtnGitPull;
        internal Button? BtnGitStageAll;
        internal Button? BtnGitUnstageAll;

        private TextBlock _statusBar = null!;
        internal TextBlock _encodingStatusText = null!;
        internal TextBlock _languageStatusText = null!;
        private StackPanel _statusBarExtensionPanel = null!;
        private Border _gitBranchStatusBlock = null!;
        private TextBlock _gitBranchStatusText = null!;
        private StackPanel _leftStatusBarPanel = null!;
        
        internal Border _debugToolbar = null!;
        private ListBox _debugVariablesList = null!;
        private ListBox _debugCallStackList = null!;
        private ListBox _debugBreakpointsList = null!;
        private TabItem _debugTab = null!;
        private bool _isDebugging = false;

        private ListBox _gitChangesList = null!;
        private TextBox _commitMessageInput = null!;
        private GitVersionProvider _gitProvider = null!;
        private DispatcherTimer? _gitTimer;
        private PtyHost? _terminalPty;
        private TerminalControl? _terminalControl;
        private OutputControl? _outputControl;

        private IEngineConnection? _engine;
        private CollabServer? _collabServer;
        private CollabClient? _collabClient;
        private string _currentFilePath = "Untitled";
        private System.Diagnostics.Stopwatch? _startupStopwatch;

        private IExtensionManager? _extensionManager;
        internal TabControl _sidebarTabControl = null!;
        private StackPanel _activityBarPanel = null!;
        private readonly List<Button> _activityBarButtons = new();
        private readonly List<Border> _activityBarIndicators = new();
        private AiChatPanel _aiChatPanel = null!;
        private FindReplaceFilesWindow? _findReplaceFilesWindow;
        internal TabControl _bottomTabControl = null!;
        private TabItem _findResultsTab = null!;
        private FindResultsPanel _findResultsPanel = null!;
        internal Menu _mainMenu = null!;
        private StackPanel _toolbarPanel = null!;
        internal Border _toolbarBorder = null!;
        internal ColumnDefinition _sidebarCol = null!;
        internal GridSplitter _sidebarSplitter = null!;
        internal GridSplitter _bottomSplitter = null!;
        internal Grid _editorPaneGrid = null!;
        internal Grid _statusBarGrid = null!;
        internal bool _zenMode = false;
        private readonly Dictionary<string, TextBlock> _pluginPanels = new();
        private readonly Dictionary<string, string> _commandToExtensionMap = new();
        private readonly List<CommandDescriptor> _extensionCommands = new();
        private readonly Dictionary<string, Border> _extensionStatusBarItems = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _statusBarItemsWithPointerHandlers = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<MenuItem> _pluginMenuItemsWithClickHandler = new();
        private Action? _keybindingsChangedHandler;
        private Action<string>? _settingChangedHandler;
        private volatile bool _isWindowClosed;
        private readonly CancellationTokenSource _windowCts = new();
        private bool _windowCtsDisposed;

        internal bool IsWindowClosed => _isWindowClosed;

        internal CancellationToken WindowClosingToken
        {
            get
            {
                try
                {
                    return _windowCtsDisposed ? new CancellationToken(canceled: true) : _windowCts.Token;
                }
                catch (ObjectDisposedException)
                {
                    return new CancellationToken(canceled: true);
                }
            }
        }

        private void CancelWindowWork()
        {
            try
            {
                if (!_windowCtsDisposed && !_windowCts.IsCancellationRequested)
                {
                    _windowCts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }
        private CommandPalette _commandPalette = null!;
        
        private SidebarFileTree _fileTree = null!;

        internal Border _autocompleteBorder = null!;
        private ListBox _autocompleteList = null!;
        private List<AutocompleteItem> _autocompleteItems = new();
        internal Border _hoverBorder = null!;
        private TextBlock _hoverText = null!;
        private double _lastHoverMouseX;
        private double _lastHoverMouseY;
        private (string FilePath, int Line, int Character)? _pendingNavigation;
        private DispatcherTimer? _ghostTextTimer;
        private static readonly System.Net.Http.SocketsHttpHandler _socketsHandler = new()
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(1)
        };

        private readonly Dictionary<string, List<Control>> _extensionUiElements = new();
        private readonly Dictionary<string, List<KeyBinding>> _extensionKeyBindings = new();
        private readonly Dictionary<string, List<string>> _extensionPanelIds = new();
        private readonly Dictionary<string, List<string>> _extensionLanguageExts = new();
        private readonly Dictionary<string, (System.Net.Sockets.TcpClient Client, System.Threading.CancellationTokenSource Cts)> _mockExtensionConnections = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _formattersByFileExtension = new(StringComparer.OrdinalIgnoreCase);
        private List<MarketplaceExtension> _marketplaceExtensions = new();
        private Action? _refreshExtensionsListAction;

        public ShellWindow()
        {
            Title = "SpanCoder IDE";
            Width = 1280;
            Height = 800;
            Background = Brushes.Black;

            // Set App Icon dynamically
            try
            {
                using (var rt = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(64, 64), new Vector(96, 96)))
                {
                    using (var ctx = rt.CreateDrawingContext())
                    {
                        // Draw dark background with rounded corners
                        ctx.DrawRectangle(
                            new SolidColorBrush(Color.Parse("#1E1E1E")),
                            null,
                            new Rect(0, 0, 64, 64),
                            10, 10);

                        // Draw logo code-cube shape
                        var brush = new LinearGradientBrush
                        {
                            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                            GradientStops =
                            {
                                new GradientStop(Color.Parse("#007ACC"), 0),
                                new GradientStop(Color.Parse("#0098FF"), 1)
                            }
                        };

                        ctx.DrawGeometry(brush, null, StreamGeometry.Parse("M16,16 L32,8 L48,16 L48,48 L32,56 L16,48 Z M24,24 L24,40 L32,44 L40,40 L40,24 L32,20 Z"));
                    }
                    this.Icon = new WindowIcon(rt);
                }
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[ShellWindow] Failed to create dynamic icon: {ex.Message}");
            }

            // Intercept Alt key down/up to defend TextEditorCanvas focus from menu mnemonics activation
            AddHandler(InputElement.KeyDownEvent, (s, e) =>
            {
                if (e.Key == Key.LeftAlt || e.Key == Key.RightAlt)
                {
                    var focused = FocusManager?.GetFocusedElement();
                    if (focused is TextEditorCanvas)
                    {
                        LogHelper.Log("[ShellWindow] Tunneling KeyDown: Intercepted Alt key on TextEditorCanvas, marking Handled=true");
                        e.Handled = true;
                    }
                }
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

            AddHandler(InputElement.KeyUpEvent, (s, e) =>
            {
                if (e.Key == Key.LeftAlt || e.Key == Key.RightAlt)
                {
                    var focused = FocusManager?.GetFocusedElement();
                    if (focused is TextEditorCanvas)
                    {
                        LogHelper.Log("[ShellWindow] Tunneling KeyUp: Intercepted Alt key on TextEditorCanvas, marking Handled=true");
                        e.Handled = true;
                    }
                }
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }

        public ShellWindow(System.Diagnostics.Stopwatch startupStopwatch) : this()
        {
            _startupStopwatch = startupStopwatch;
        }


        public void ExecuteCommand(string commandId)
        {
            OnCommandInvoked(commandId);
        }

        // --- Commands ---

        [Command("View.CommandPalette", "Command Palette...", "View", "Ctrl+Shift+P")]
        [MenuItem("View.CommandPalette", "View/Command Palette", 20)]
        public static void CommandPaletteCommand(ShellWindow window)
        {
            window.ShowCommandPalette();
        }

        public void ShowCommandPalette()
        {
            var list = new List<CommandDescriptor>();
            list.AddRange(GeneratedCommandRegistry.Commands);
            list.AddRange(_extensionCommands);
            _commandPalette.Show(list);
        }

        public void ReturnFocusToEditor()
        {
            _canvas.Focus();
        }

        public IDocumentView? ActiveDocumentView => _activeDocument?.Document;
        public string? WorkspaceRootPath
        {
            get
            {
                string? root = _fileTree.RootPath;
                if (string.IsNullOrEmpty(root)) return null;
                if (System.IO.File.Exists(root))
                {
                    return System.IO.Path.GetDirectoryName(root);
                }
                return root;
            }
        }

        public void MoveCaretToLine(int line)
        {
            _canvas.MoveCaret(line, 0);
        }

        [Command("File.Open", "Open File", "File", "Ctrl+O")]
        [MenuItem("File.Open", "File/Open", 10)]
        public static void OpenFileCommand(ShellWindow window)
        {
            SpanCoderDiagnostics.FireAndForget(window.TriggerOpenFileAsync(), nameof(OpenFileCommand));
        }

        [Command("File.Save", "Save File", "File", "Ctrl+S")]
        [MenuItem("File.Save", "File/Save", 20)]
        public static void SaveFileCommand(ShellWindow window)
        {
            SpanCoderDiagnostics.FireAndForget(window.SaveFileAsync(), nameof(SaveFileCommand));
        }

        [Command("Edit.FormatDocument", "Format Document", "Edit", "Alt+Shift+F")]
        [MenuItem("Edit.FormatDocument", "Edit/Format Document", 75)]
        public static void FormatDocumentCommand(ShellWindow window)
        {
            SpanCoderDiagnostics.FireAndForget(window.FormatActiveDocumentAsync(), nameof(FormatDocumentCommand));
        }

        [Command("Edit.ToggleVim", "Toggle Vim Emulation", "Edit", "Ctrl+Alt+V")]
        [MenuItem("Edit.ToggleVim", "Tools/Toggle Vim Emulation", 80)]
        public static void ToggleVimCommand(ShellWindow window)
        {
            window.ToggleVim();
        }

        public void ToggleVim()
        {
            bool current = SettingsManager.Get<bool>("editor.vimEnabled", false);
            SettingsManager.Set("editor.vimEnabled", (!current).ToString().ToLower());
        }

        [Command("File.Settings", "Options/Settings...", "File", "Ctrl+,")]
        [MenuItem("File.Settings", "Tools/Options", 90)]
        public static void SettingsCommand(ShellWindow window)
        {
            window.ShowSettings();
        }

        public void ShowSettings()
        {
            var settingsWin = new SettingsWindow(this);
            settingsWin.ShowDialog(this);
        }

        public IReadOnlyList<CommandDescriptor> ExtensionCommands => _extensionCommands;

        public void RebuildKeyBindings()
        {
            this.KeyBindings.Clear();
            _extensionKeyBindings.Clear();

            // 1. Core commands
            foreach (var cmd in GeneratedCommandRegistry.Commands)
            {
                string shortcut = KeybindingsManager.GetShortcut(cmd.Id, cmd.DefaultShortcut);
                if (!string.IsNullOrEmpty(shortcut))
                {
                    try
                    {
                        var gesture = KeyGesture.Parse(KeybindingsManager.NormalizeShortcut(shortcut));
                        var binding = new KeyBinding
                        {
                            Gesture = gesture,
                            Command = new ActionCommand(() => OnCommandInvoked(cmd.Id))
                        };
                        this.KeyBindings.Add(binding);
                    }
                    catch (Exception ex)
                    {
                        SpanCoderDiagnostics.LogWarning($"[ShellWindow] Failed to parse custom/default shortcut '{shortcut}' for command '{cmd.Id}': {ex.Message}");
                    }
                }
            }

            // 2. Extension commands
            foreach (var cmd in _extensionCommands)
            {
                string shortcut = KeybindingsManager.GetShortcut(cmd.Id, cmd.DefaultShortcut);
                if (!string.IsNullOrEmpty(shortcut))
                {
                    try
                    {
                        var gesture = KeyGesture.Parse(KeybindingsManager.NormalizeShortcut(shortcut));
                        var binding = new KeyBinding
                        {
                            Gesture = gesture,
                            Command = new ActionCommand(() => OnCommandInvoked(cmd.Id))
                        };
                        this.KeyBindings.Add(binding);
                        if (_commandToExtensionMap.TryGetValue(cmd.Id, out var extId))
                        {
                            TrackExtensionKeyBinding(extId, binding);
                        }
                    }
                    catch (Exception ex)
                    {
                        SpanCoderDiagnostics.LogWarning($"[ShellWindow] Failed to parse custom/default shortcut '{shortcut}' for command '{cmd.Id}': {ex.Message}");
                    }
                }
            }
        }

        [Command("File.Exit", "Exit", "File", "Alt+F4")]
        [MenuItem("File.Exit", "File/Exit", 100)]
        public static void ExitCommand(ShellWindow window)
        {
            window.Close();
        }


        private void UpdateStatusBarText(string text)
        {
            if (_isWindowClosed) return;
            if (Dispatcher.UIThread.CheckAccess())
            {
                _statusBar.Text = text;
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_isWindowClosed)
                    {
                        _statusBar.Text = text;
                    }
                });
            }
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);
            if (!_isWindowClosed && _gitTimer != null && !_gitTimer.IsEnabled)
            {
                _gitTimer.Start();
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _isWindowClosed = true;
            CancelWindowWork();
            var engineDisposable = _engine as IDisposable;
            DisconnectEngine();
            try
            {
                engineDisposable?.Dispose();
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[Shell] Error disposing engine connection: {ex.Message}");
            }
            base.OnClosed(e);
            DisposeUiResources();
            _terminalPty?.Dispose();
            foreach (var extId in _mockExtensionConnections.Keys.ToList())
            {
                StopMockExtension(extId);
            }
        }


        private bool _bypassClosingCheck = false;

        internal List<OpenDocument> GetDeduplicatedDirtyDocuments()
        {
            return _editorPanes
                .SelectMany(p => p.OpenDocuments)
                .Where(d => d.IsDirty)
                .GroupBy(d => d.Id)
                .Select(g => g.First())
                .ToList();
        }

        protected override void OnClosing(WindowClosingEventArgs e)
        {
            if (_bypassClosingCheck)
            {
                base.OnClosing(e);
                return;
            }

            if (!_isWindowClosed)
            {
                var dirtyDocs = GetDeduplicatedDirtyDocuments();
                if (dirtyDocs.Count > 0)
                {
                    e.Cancel = true; // Abort immediate close
                    SpanCoderDiagnostics.FireAndForget(PromptAndSaveOnCloseAsync(dirtyDocs), nameof(OnClosing));
                    return;
                }
            }

            DisconnectCollabSession();

            base.OnClosing(e);

            CleanupOnWindowClosing(e);
        }

        private async Task PromptAndSaveOnCloseAsync(List<OpenDocument> dirtyDocs)
        {
            var fileNames = dirtyDocs.Select(d => System.IO.Path.GetFileName(d.FilePath)).ToList();
            var dialog = new SaveChangesDialog(fileNames);
            await dialog.ShowDialog(this);
            if (_isWindowClosed) return;

            if (dialog.Result == SaveChangesDialog.DialogResult.Save)
            {
                var failedPaths = new List<string>();
                foreach (var doc in dirtyDocs)
                {
                    try
                    {
                        string text = GetDocumentText(doc.Document);
                        await AtomicFileWriter.WriteAllTextAsync(doc.FilePath, text, WindowClosingToken);
                        if (_isWindowClosed) return;
                        doc.IsDirty = false;
                        if (_engine != null)
                        {
                            byte[] saveMsg = new byte[BinaryMessageSerializer.HeaderSize];
                            BinaryMessageSerializer.WriteSaveFile(saveMsg, doc.Id);
                            _engine.Send(saveMsg);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        failedPaths.Add(doc.FilePath);
                        SpanCoderDiagnostics.LogError($"[Shell] Error saving {doc.FilePath} on window close: {ex.Message}");
                    }
                }

                if (failedPaths.Count > 0)
                {
                    UpdateStatus($"Close aborted: failed to save {string.Join(", ", failedPaths)}");
                    return;
                }

                _bypassClosingCheck = true;
                Close();
            }
            else if (dialog.Result == SaveChangesDialog.DialogResult.DontSave)
            {
                _bypassClosingCheck = true;
                Close();
            }
        }

        private void CleanupOnWindowClosing(WindowClosingEventArgs e)
        {
            _isWindowClosed = true;
            CancelWindowWork();

            SpanCoderDiagnostics.LogInformation("[Shell] Window closing. Cleaning up background processes...");

            // 1. Dispose Terminal/PTY
            try
            {
                _terminalPty?.Dispose();
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[Shell] Error disposing PTY: {ex.Message}");
            }

            // 2. Stop all mock extensions
            foreach (var extId in _mockExtensionConnections.Keys.ToList())
            {
                try
                {
                    StopMockExtension(extId);
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[Shell] Error stopping mock extension {extId}: {ex.Message}");
                }
            }

            // 3. Unsubscribe engine events and dispose the Engine Connection (which kills the subprocess)
            var engineToDispose = _engine as IDisposable;
            DisconnectEngine();
            if (engineToDispose != null)
            {
                try
                {
                    engineToDispose.Dispose();
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[Shell] Error disposing engine connection: {ex.Message}");
                }
            }

            // 4. Stop UI timers and release canvas/graph resources across all panes
            DisposeUiResources();
        }

        internal void DisposeUiResources()
        {
            _isWindowClosed = true;
            CancelWindowWork();

            _gitTimer?.Stop();
            _ghostTextTimer?.Stop();

            if (_keybindingsChangedHandler != null)
            {
                KeybindingsManager.KeybindingsChanged -= _keybindingsChangedHandler;
                _keybindingsChangedHandler = null;
            }
            if (_settingChangedHandler != null)
            {
                SettingsManager.SettingChanged -= _settingChangedHandler;
                _settingChangedHandler = null;
            }

            foreach (var pane in _editorPanes)
            {
                try
                {
                    pane.Canvas?.DisposeResources();
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[Shell] Error disposing editor pane canvas: {ex.Message}");
                }
            }

            if (_activePane != null)
            {
                try
                {
                    _canvas?.DisposeResources();
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[Shell] Error disposing active editor canvas: {ex.Message}");
                }
            }

            if (_bottomTabControl != null)
            {
                foreach (var item in _bottomTabControl.Items)
                {
                    if (item is TabItem tab && tab.Content is PerformanceGraphsControl perfGraphs)
                    {
                        try
                        {
                            perfGraphs.DisposeResources();
                        }
                        catch (Exception ex)
                        {
                            SpanCoderDiagnostics.LogError($"[Shell] Error disposing performance graphs control: {ex.Message}");
                        }
                    }
                }
            }

            if (!_windowCtsDisposed)
            {
                _windowCtsDisposed = true;
                _windowCts.Dispose();
            }
        }

    }
}
