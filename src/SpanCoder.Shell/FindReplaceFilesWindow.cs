using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Glacier.Grep;
using SpanCoder.Contracts;

namespace SpanCoder.Shell
{
    public class FindReplaceFilesWindow : Window
    {
        private readonly ShellWindow _owner;
        private readonly TextBox _findBox;
        private readonly TextBox _replaceBox;
        private readonly Grid _replaceRow;

        private readonly TextBlock _findTabHeader;
        private readonly Border _findTabUnderline;
        private readonly TextBlock _replaceTabHeader;
        private readonly Border _replaceTabUnderline;

        private readonly CheckBox _caseSensitiveCheck;
        private readonly CheckBox _wholeWordCheck;
        private readonly CheckBox _regexCheck;

        private readonly ComboBox _lookInCombo;
        private readonly TextBox _fileTypesCombo;
        private readonly TextBlock _statusText;

        private readonly Button _findPrevBtn;
        private readonly Button _findNextBtn;
        private readonly Button _skipFileBtn;
        private readonly Button _findAllBtn;
        private readonly Button _replaceAllBtn;
        private readonly Button _closeBtn;

        private bool _isReplaceMode;
        private List<SearchResult> _searchResults = new();
        private int _currentResultIndex = -1;
        private string _lastSearchQuery = "";
        private readonly CancellationTokenSource _dialogCts = new();
        private bool _dialogCtsDisposed;
        private volatile bool _isClosed;

        private CancellationTokenSource? CreateOperationCts()
        {
            if (_isClosed || _dialogCtsDisposed || _owner.IsWindowClosed)
            {
                return null;
            }

            try
            {
                return CancellationTokenSource.CreateLinkedTokenSource(_dialogCts.Token, _owner.WindowClosingToken);
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _isClosed = true;
            try
            {
                if (!_dialogCtsDisposed && !_dialogCts.IsCancellationRequested)
                {
                    _dialogCts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                if (!_dialogCtsDisposed)
                {
                    _dialogCtsDisposed = true;
                    _dialogCts.Dispose();
                }
            }

            base.OnClosed(e);
        }

        public FindReplaceFilesWindow(ShellWindow owner, bool showReplace)
        {
            _owner = owner;
            Title = "Find and Replace";
            AutomationProperties.SetAutomationId(this, "FindFiles.Window");
            Width = 520;
            Height = showReplace ? 530 : 500;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.Parse("#252526"));
            Foreground = Brushes.White;
            FontFamily = new FontFamily("Segoe UI");

            // Main Layout Container
            var mainGrid = new Grid { Margin = new Thickness(15) };
            mainGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Custom Tabs Header
            mainGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star)); // Content area
            mainGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Bottom buttons row

            // --- Row 0: Custom Tabs Header ---
            var tabsHeaderGrid = new Grid { Height = 35 };
            tabsHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            tabsHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            tabsHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            tabsHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

            // Find in Files Tab Header
            var findTabPanel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 0, 20, 0), Cursor = new Cursor(StandardCursorType.Hand) };
            _findTabHeader = new TextBlock { Text = "Find in Files", FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, Margin = new Thickness(0, 5) };
            _findTabUnderline = new Border { Height = 2, Background = new SolidColorBrush(Color.Parse("#7C7AF8")), HorizontalAlignment = HorizontalAlignment.Stretch };
            findTabPanel.Children.Add(_findTabHeader);
            findTabPanel.Children.Add(_findTabUnderline);
            findTabPanel.PointerPressed += (s, e) => SwitchTab(false);
            tabsHeaderGrid.Children.Add(findTabPanel);
            Grid.SetColumn(findTabPanel, 0);

            // Replace in Files Tab Header
            var replaceTabPanel = new StackPanel { Orientation = Orientation.Vertical, Cursor = new Cursor(StandardCursorType.Hand) };
            _replaceTabHeader = new TextBlock { Text = "Replace in Files", FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Brushes.Gray, Margin = new Thickness(0, 5) };
            _replaceTabUnderline = new Border { Height = 2, Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Stretch };
            replaceTabPanel.Children.Add(_replaceTabHeader);
            replaceTabPanel.Children.Add(_replaceTabUnderline);
            replaceTabPanel.PointerPressed += (s, e) => SwitchTab(true);
            tabsHeaderGrid.Children.Add(replaceTabPanel);
            Grid.SetColumn(replaceTabPanel, 1);

            var helpButton = new Button
            {
                Content = "?",
                Width = 26,
                Height = 26,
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
            AutomationProperties.SetAutomationId(helpButton, "FindFiles.HelpButton");
            AutomationProperties.SetName(helpButton, "Find and Replace Help");
            ToolTip.SetTip(helpButton, "Help (F1)");
            helpButton.Click += (_, _) => HelpWindow.ShowTopic(this, "find-replace", null, "Find & Replace");
            tabsHeaderGrid.Children.Add(helpButton);
            Grid.SetColumn(helpButton, 3);

            mainGrid.Children.Add(tabsHeaderGrid);
            Grid.SetRow(tabsHeaderGrid, 0);

            // --- Row 1: Content Area ---
            var contentStack = new StackPanel { Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };

            // Find input
            _findBox = new TextBox
            {
                Watermark = "Find what",
                Background = new SolidColorBrush(Color.Parse("#333337")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#3F3F46")),
                BorderThickness = new Thickness(1),
                Height = 24,
                FontSize = 12,
                Padding = new Thickness(6, 0, 6, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                CaretBrush = Brushes.White
            };
            AutomationProperties.SetAutomationId(_findBox, "FindFiles.FindBox");
            _findBox.KeyDown += OnInputKeyDown;
            _findBox.TextChanged += (s, e) => ClearSearchCache();
            contentStack.Children.Add(_findBox);

            // Replace input (grouped in grid to show/hide)
            _replaceRow = new Grid { IsVisible = showReplace };
            _replaceBox = new TextBox
            {
                Watermark = "Replace with",
                Background = new SolidColorBrush(Color.Parse("#333337")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#3F3F46")),
                BorderThickness = new Thickness(1),
                Height = 24,
                FontSize = 12,
                Padding = new Thickness(6, 0, 6, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                CaretBrush = Brushes.White
            };
            AutomationProperties.SetAutomationId(_replaceBox, "FindFiles.ReplaceBox");
            _replaceBox.KeyDown += OnInputKeyDown;
            _replaceRow.Children.Add(_replaceBox);
            contentStack.Children.Add(_replaceRow);

            // Search Criteria CheckBoxes
            _caseSensitiveCheck = new CheckBox { Content = "Match case", FontSize = 12, Margin = new Thickness(0, 0, 0, 0) };
            _wholeWordCheck = new CheckBox { Content = "Match whole word", FontSize = 12, Margin = new Thickness(0, 0, 0, 0) };
            _regexCheck = new CheckBox { Content = "Use regular expressions", FontSize = 12, Margin = new Thickness(0, 0, 0, 0) };
            
            _caseSensitiveCheck.IsCheckedChanged += (s, e) => ClearSearchCache();
            _wholeWordCheck.IsCheckedChanged += (s, e) => ClearSearchCache();
            _regexCheck.IsCheckedChanged += (s, e) => ClearSearchCache();

            contentStack.Children.Add(_caseSensitiveCheck);
            contentStack.Children.Add(_wholeWordCheck);
            contentStack.Children.Add(_regexCheck);

            // Look in Row
            var lookInRow = new Grid { Margin = new Thickness(0, 5, 0, 0) };
            lookInRow.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(90))); // Label width
            lookInRow.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));    // Dropdown
            lookInRow.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));    // Browse button

            var lookInLabel = new TextBlock { Text = "Look in", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = Brushes.LightGray };
            lookInRow.Children.Add(lookInLabel);
            Grid.SetColumn(lookInLabel, 0);

            _lookInCombo = new ComboBox
            {
                Background = new SolidColorBrush(Color.Parse("#333337")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#3F3F46")),
                BorderThickness = new Thickness(1),
                Height = 24,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            _lookInCombo.Items.Add("Entire solution");
            _lookInCombo.SelectedIndex = 0;
            _lookInCombo.SelectionChanged += (s, e) => ClearSearchCache();
            lookInRow.Children.Add(_lookInCombo);
            Grid.SetColumn(_lookInCombo, 1);

            var browseBtn = new Button
            {
                Content = new Avalonia.Controls.Shapes.Path
                {
                    Width = 14,
                    Height = 14,
                    Stretch = Stretch.Uniform,
                    Fill = Brushes.LightGray,
                    Data = StreamGeometry.Parse("M10,4 H4 C2.9,4 2,4.9 2,6 V18 C2,19.1 2.9,20 4,20 H20 C21.1,20 22,19.1 22,18 V8 C22,6.9 21.1,6 20,6 H12 L10,4 Z")
                },
                Background = new SolidColorBrush(Color.Parse("#2D2D30")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#3F3F46")),
                BorderThickness = new Thickness(1),
                Width = 28,
                Height = 24,
                Padding = new Thickness(0),
                Margin = new Thickness(4, 0, 0, 0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            ToolTip.SetTip(browseBtn, "Browse folder...");
            AutomationProperties.SetAutomationId(browseBtn, "FindFiles.BrowseButton");
            AutomationProperties.SetName(browseBtn, "Browse Folder");
            browseBtn.Click += (s, e) => SpanCoderDiagnostics.FireAndForget(BrowseLookInFolderAsync(), nameof(BrowseLookInFolderAsync));
            lookInRow.Children.Add(browseBtn);
            Grid.SetColumn(browseBtn, 2);
            contentStack.Children.Add(lookInRow);

            // File types Row
            var fileTypesRow = new Grid { Margin = new Thickness(0, 5, 0, 0) };
            fileTypesRow.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(90)));
            fileTypesRow.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var fileTypesLabel = new TextBlock { Text = "File types", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = Brushes.LightGray };
            fileTypesRow.Children.Add(fileTypesLabel);
            Grid.SetColumn(fileTypesLabel, 0);

            _fileTypesCombo = new TextBox
            {
                Background = new SolidColorBrush(Color.Parse("#333337")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#3F3F46")),
                BorderThickness = new Thickness(1),
                Height = 24,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Text = "!*\\bin\\*;!*\\obj\\*;!*.*\\*"
            };
            _fileTypesCombo.TextChanged += (s, e) => ClearSearchCache();
            fileTypesRow.Children.Add(_fileTypesCombo);
            Grid.SetColumn(_fileTypesCombo, 1);
            contentStack.Children.Add(fileTypesRow);

            _statusText = new TextBlock
            {
                Text = "",
                Foreground = Brushes.IndianRed,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                IsVisible = false,
                Margin = new Thickness(0, 4, 0, 0)
            };
            contentStack.Children.Add(_statusText);

            mainGrid.Children.Add(contentStack);
            Grid.SetRow(contentStack, 1);

            // --- Row 2: Bottom Buttons Row ---
            var bottomButtonsGrid = new Grid { Margin = new Thickness(0, 15, 0, 0) };
            bottomButtonsGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // Left horizontal stack
            bottomButtonsGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star)); // spacer
            bottomButtonsGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // Right Find/Replace All button

            var leftButtonsStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

            _findPrevBtn = CreateStandardButton("Find Previous", () => SpanCoderDiagnostics.FireAndForget(FindPreviousAsync(), nameof(FindPreviousAsync)));
            _findNextBtn = CreateStandardButton("Find Next", () => SpanCoderDiagnostics.FireAndForget(FindNextAsync(), nameof(FindNextAsync)));
            _skipFileBtn = CreateStandardButton("Skip File", () => SpanCoderDiagnostics.FireAndForget(SkipFileAsync(), nameof(SkipFileAsync)));

            leftButtonsStack.Children.Add(_findPrevBtn);
            leftButtonsStack.Children.Add(_findNextBtn);
            leftButtonsStack.Children.Add(_skipFileBtn);
            bottomButtonsGrid.Children.Add(leftButtonsStack);
            Grid.SetColumn(leftButtonsStack, 0);

            var rightButtonsStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

            // Find All / Replace All (purple highlight accent)
            _findAllBtn = new Button
            {
                Content = "Find All",
                Background = new SolidColorBrush(Color.Parse("#7C7AF8")),
                Foreground = Brushes.White,
                BorderBrush = Brushes.Transparent,
                Height = 26,
                FontSize = 12,
                Padding = new Thickness(16, 0, 16, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                IsVisible = !showReplace
            };
            AutomationProperties.SetAutomationId(_findAllBtn, "FindFiles.SearchButton");
            _findAllBtn.Click += (s, e) => SpanCoderDiagnostics.FireAndForget(TriggerSearchAllAsync(), nameof(TriggerSearchAllAsync));
            rightButtonsStack.Children.Add(_findAllBtn);

            _replaceAllBtn = new Button
            {
                Content = "Replace All",
                Background = new SolidColorBrush(Color.Parse("#7C7AF8")),
                Foreground = Brushes.White,
                BorderBrush = Brushes.Transparent,
                Height = 26,
                FontSize = 12,
                Padding = new Thickness(16, 0, 16, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                IsVisible = showReplace
            };
            AutomationProperties.SetAutomationId(_replaceAllBtn, "FindFiles.ReplaceAllButton");
            _replaceAllBtn.Click += (s, e) => SpanCoderDiagnostics.FireAndForget(ExecuteReplaceAllAsync(), nameof(ExecuteReplaceAllAsync));
            rightButtonsStack.Children.Add(_replaceAllBtn);

            _closeBtn = CreateStandardButton("Close", () => Close());
            AutomationProperties.SetAutomationId(_closeBtn, "FindFiles.CloseButton");
            rightButtonsStack.Children.Add(_closeBtn);

            bottomButtonsGrid.Children.Add(rightButtonsStack);
            Grid.SetColumn(rightButtonsStack, 2);

            mainGrid.Children.Add(bottomButtonsGrid);
            Grid.SetRow(bottomButtonsGrid, 2);

            Content = mainGrid;

            // Handle Escape at Window level regardless of focused child control
            KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    Close();
                    e.Handled = true;
                }
                else if (e.Key == Key.F1)
                {
                    HelpWindow.ShowTopic(this, "find-replace", null, "Find & Replace");
                    e.Handled = true;
                }
            };

            // Set mode initially
            _isReplaceMode = showReplace;

            // Auto-focus search text and select all when opened/focused
            var selected = selectedText(owner);
            FocusSearch(selected, showReplace);
            Opened += (s, e) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _findBox.Focus();
                _findBox.SelectAll();
            });
        }

        public void FocusSearch(string? initialText, bool showReplace)
        {
            SwitchTab(showReplace);
            if (initialText != null)
            {
                _findBox.Text = initialText;
            }
            _findBox.Focus();
            _findBox.SelectAll();
        }

        private Button CreateStandardButton(string text, Action action)
        {
            var btn = new Button
            {
                Content = text,
                Background = new SolidColorBrush(Color.Parse("#2D2D30")),
                Foreground = Brushes.LightGray,
                BorderBrush = new SolidColorBrush(Color.Parse("#3F3F46")),
                BorderThickness = new Thickness(1),
                Height = 26,
                FontSize = 11,
                Padding = new Thickness(12, 0, 12, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            btn.Click += (s, e) => action();
            return btn;
        }

        private void SwitchTab(bool replace)
        {
            _isReplaceMode = replace;
            _findTabHeader.Foreground = replace ? Brushes.Gray : Brushes.White;
            _findTabUnderline.Background = replace ? Brushes.Transparent : new SolidColorBrush(Color.Parse("#7C7AF8"));
            _replaceTabHeader.Foreground = replace ? Brushes.White : Brushes.Gray;
            _replaceTabUnderline.Background = replace ? new SolidColorBrush(Color.Parse("#7C7AF8")) : Brushes.Transparent;

            _replaceRow.IsVisible = replace;
            _replaceAllBtn.IsVisible = replace;
            _findAllBtn.IsVisible = !replace;

            Height = replace ? 530 : 500;
            ClearSearchCache();
        }

        private static string? selectedText(ShellWindow window)
        {
            string sel = window.ActiveCanvas.GetSelectedText(out _, out _);
            return (string.IsNullOrEmpty(sel) || sel.Contains('\n') || sel.Contains('\r')) ? null : sel;
        }

        private void OnInputKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                if (_isReplaceMode)
                {
                    SpanCoderDiagnostics.FireAndForget(ExecuteReplaceAllAsync(), nameof(ExecuteReplaceAllAsync));
                }
                else
                {
                    SpanCoderDiagnostics.FireAndForget(TriggerSearchAllAsync(), nameof(TriggerSearchAllAsync));
                }
                e.Handled = true;
            }
        }

        private async Task BrowseLookInFolderAsync()
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Folder to Search",
                AllowMultiple = false
            });

            if (folders != null && folders.Count > 0)
            {
                string path = folders[0].Path.LocalPath;
                if (!_lookInCombo.Items.Contains(path))
                {
                    _lookInCombo.Items.Add(path);
                }
                _lookInCombo.SelectedItem = path;
                ClearSearchCache();
            }
        }

        private string? ResolveScanRoot()
        {
            if (_lookInCombo.SelectedItem is string selected &&
                !string.Equals(selected, "Entire solution", StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(selected))
            {
                return selected;
            }

            string? wsPath = _owner.WorkspaceRootPath;
            if (string.IsNullOrEmpty(wsPath)) return null;
            return File.Exists(wsPath) ? (Path.GetDirectoryName(wsPath) ?? wsPath) : wsPath;
        }

        private void ClearSearchCache()
        {
            _searchResults.Clear();
            _currentResultIndex = -1;
            _lastSearchQuery = "";
        }

        private async Task<bool> RunSearchIfNeeded(CancellationToken ct = default)
        {
            if (_isClosed || _owner.IsWindowClosed || ct.IsCancellationRequested) return false;
            string query = _findBox.Text ?? "";
            if (string.IsNullOrEmpty(query)) return false;

            if (_searchResults.Count == 0 || _lastSearchQuery != query)
            {
                await SearchWorkspaceInternal(ct);
            }

            return !_isClosed && !_owner.IsWindowClosed && !ct.IsCancellationRequested && _searchResults.Count > 0;
        }

        private async Task FindNextAsync()
        {
            using var opCts = CreateOperationCts();
            if (opCts == null) return;

            try
            {
                bool hasResults = await RunSearchIfNeeded(opCts.Token);
                if (!hasResults) return;

                _currentResultIndex = (_currentResultIndex + 1) % _searchResults.Count;
                NavigateToResult(_searchResults[_currentResultIndex]);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task FindPreviousAsync()
        {
            using var opCts = CreateOperationCts();
            if (opCts == null) return;

            try
            {
                bool hasResults = await RunSearchIfNeeded(opCts.Token);
                if (!hasResults) return;

                _currentResultIndex = (_currentResultIndex - 1 + _searchResults.Count) % _searchResults.Count;
                NavigateToResult(_searchResults[_currentResultIndex]);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task SkipFileAsync()
        {
            using var opCts = CreateOperationCts();
            if (opCts == null) return;

            try
            {
                bool hasResults = await RunSearchIfNeeded(opCts.Token);
                if (!hasResults) return;

                if (_currentResultIndex < 0 || _currentResultIndex >= _searchResults.Count)
                {
                    _currentResultIndex = 0;
                    NavigateToResult(_searchResults[0]);
                    return;
                }

                string currentFile = _searchResults[_currentResultIndex].FilePath;
                for (int offset = 1; offset <= _searchResults.Count; offset++)
                {
                    int idx = (_currentResultIndex + offset) % _searchResults.Count;
                    if (!string.Equals(_searchResults[idx].FilePath, currentFile, StringComparison.OrdinalIgnoreCase))
                    {
                        _currentResultIndex = idx;
                        NavigateToResult(_searchResults[idx]);
                        return;
                    }
                }

                _currentResultIndex = (_currentResultIndex + 1) % _searchResults.Count;
                NavigateToResult(_searchResults[_currentResultIndex]);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void NavigateToResult(SearchResult res)
        {
            string? scanRoot = ResolveScanRoot();
            if (string.IsNullOrEmpty(scanRoot)) return;
            string fullPath = Path.Combine(scanRoot, res.FilePath);

            _owner.LoadFile(fullPath);
            _owner.MoveCaretToLine(res.LineNumber - 1);
            _owner.ReturnFocusToEditor();
        }

        private async Task SearchWorkspaceInternal(CancellationToken ct = default)
        {
            if (_isClosed || _owner.IsWindowClosed || ct.IsCancellationRequested) return;
            _statusText.IsVisible = false;
            _statusText.Text = "";

            string query = _findBox.Text ?? "";
            if (string.IsNullOrEmpty(query)) return;

            string? scanRoot = ResolveScanRoot();
            if (string.IsNullOrEmpty(scanRoot)) return;

            bool isRegex = _regexCheck.IsChecked == true;
            bool matchWholeWord = _wholeWordCheck.IsChecked == true;
            bool caseSensitive = _caseSensitiveCheck.IsChecked == true;

            if (isRegex)
            {
                try
                {
                    _ = new Regex(query);
                }
                catch (ArgumentException ex)
                {
                    _searchResults.Clear();
                    _statusText.Text = $"Invalid regular expression: {ex.Message}";
                    _statusText.IsVisible = true;
                    return;
                }
            }

            if (matchWholeWord)
            {
                string escapedQuery = isRegex ? query : Regex.Escape(query);
                query = $"\\b(?:{escapedQuery})\\b";
                isRegex = true;
            }

            // Parse file filters
            string fileTypesText = _fileTypesCombo.Text ?? "";
            string[] fileFilters = fileTypesText.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var inclusions = fileFilters.Where(t => !t.StartsWith("!")).ToList();
            var exclusions = fileFilters.Where(t => t.StartsWith("!")).Select(t => t.Substring(1)).ToList();

            try
            {
                ct.ThrowIfCancellationRequested();
                var searchEngine = new SearchEngine(scanRoot);
                var results = await searchEngine.SearchAsync(query, isRegex: isRegex, caseSensitive: caseSensitive);
                ct.ThrowIfCancellationRequested();
                if (_isClosed || _owner.IsWindowClosed) return;

                // Post-filter by inclusions/exclusions
                if (fileFilters.Length > 0)
                {
                    results = results.Where(r =>
                    {
                        string fileName = Path.GetFileName(r.FilePath);
                        if (inclusions.Count > 0)
                        {
                            bool matchesIn = false;
                            foreach (var inc in inclusions)
                            {
                                if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(inc, fileName, ignoreCase: true))
                                {
                                    matchesIn = true;
                                    break;
                                }
                            }
                            if (!matchesIn) return false;
                        }
                        if (exclusions.Count > 0)
                        {
                            foreach (var exc in exclusions)
                            {
                                if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(exc, fileName, ignoreCase: true) ||
                                    r.FilePath.Contains(exc.Replace("*", "").Replace("\\", "/"), StringComparison.OrdinalIgnoreCase))
                                {
                                    return false;
                                }
                            }
                        }
                        return true;
                    }).ToList();
                }

                _searchResults = results;
                _lastSearchQuery = _findBox.Text ?? "";
                _currentResultIndex = -1;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[FindReplaceFilesWindow] Search error: {ex.Message}");
            }
        }

        private async Task TriggerSearchAllAsync()
        {
            using var opCts = CreateOperationCts();
            if (opCts == null) return;

            try
            {
                await SearchWorkspaceInternal(opCts.Token);
                if (_isClosed || _owner.IsWindowClosed || opCts.Token.IsCancellationRequested) return;
                _owner.DisplayWorkspaceSearchResults(_findBox.Text ?? "", _searchResults);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task ExecuteReplaceAllAsync()
        {
            if (_isClosed || _owner.IsWindowClosed) return;
            _statusText.IsVisible = false;
            _statusText.Text = "";

            string find = _findBox.Text ?? "";
            string replace = _replaceBox.Text ?? "";

            if (string.IsNullOrEmpty(find)) return;

            bool isRegex = _regexCheck.IsChecked == true;
            bool matchWholeWord = _wholeWordCheck.IsChecked == true;
            bool caseSensitive = _caseSensitiveCheck.IsChecked == true;
            string? fileFilter = _fileTypesCombo.Text;

            if (isRegex)
            {
                try
                {
                    _ = new Regex(find);
                }
                catch (ArgumentException ex)
                {
                    _statusText.Text = $"Invalid regular expression: {ex.Message}";
                    _statusText.IsVisible = true;
                    return;
                }
            }

            using var opCts = CreateOperationCts();
            if (opCts == null) return;

            try
            {
                await _owner.ReplaceWorkspaceMatchesAsync(find, replace, caseSensitive, matchWholeWord, isRegex, fileFilter, opCts.Token);
                if (_isClosed || _owner.IsWindowClosed || opCts.Token.IsCancellationRequested) return;
                await TriggerSearchAllAsync();
            }
            catch (OperationCanceledException)
            {
            }
        }
    }
}
