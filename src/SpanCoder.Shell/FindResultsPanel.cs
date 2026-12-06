using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Glacier.Grep;
using SpanCoder.Contracts;

namespace SpanCoder.Shell
{
    public class FindResultsPanel : Grid
    {
        private readonly ShellWindow _window;
        private readonly StackPanel _resultsPanel;
        private readonly TextBlock _summaryLabel;
        private Action? _pendingNavCleanup;

        public FindResultsPanel(ShellWindow window)
        {
            _window = window;

            // Row 0: Summary Header (Auto)
            // Row 1: ScrollViewer with Results (Star)
            RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            RowDefinitions.Add(new RowDefinition(GridLength.Star));

            // Summary Header
            var headerGrid = new Grid
            {
                Background = new SolidColorBrush(Color.Parse("#252526")),
                Height = 26
            };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            _summaryLabel = new TextBlock
            {
                Text = "No search results to display.",
                Foreground = Brushes.LightGray,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            };
            headerGrid.Children.Add(_summaryLabel);
            Grid.SetColumn(_summaryLabel, 0);

            Children.Add(headerGrid);
            Grid.SetRow(headerGrid, 0);

            // Results List
            _resultsPanel = new StackPanel { Margin = new Thickness(10) };
            var scrollViewer = new ScrollViewer
            {
                Content = _resultsPanel,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
            };
            Children.Add(scrollViewer);
            Grid.SetRow(scrollViewer, 1);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            CancelPendingNavigation();
        }

        protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromLogicalTree(e);
            CancelPendingNavigation();
        }

        internal void CancelPendingNavigation()
        {
            _pendingNavCleanup?.Invoke();
            _pendingNavCleanup = null;
        }

        private void NavigateToMatch(string fullPath, int lineNumber)
        {
            CancelPendingNavigation();
            int targetLine = Math.Max(0, lineNumber - 1);
            string normalizedTarget;
            try
            {
                normalizedTarget = Path.GetFullPath(fullPath);
            }
            catch
            {
                normalizedTarget = fullPath;
            }

            _window.LoadFile(fullPath);

            var canvas = _window.ActiveCanvas;
            if (canvas?.Document != null && !string.IsNullOrEmpty(canvas.Document.FilePath))
            {
                try
                {
                    if (Path.GetFullPath(canvas.Document.FilePath).Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        _window.MoveCaretToLine(targetLine);
                        _window.ReturnFocusToEditor();
                        return;
                    }
                }
                catch
                {
                    // Ignore path normalization failures on synthetic doc paths
                }
            }

            if (canvas == null)
            {
                return;
            }

            EventHandler<AvaloniaPropertyChangedEventArgs>? handler = null;
            DispatcherTimer? timeoutTimer = null;
            EventHandler? timeoutHandler = null;

            void Cleanup()
            {
                if (handler != null)
                {
                    canvas.PropertyChanged -= handler;
                    handler = null;
                }
                if (timeoutTimer != null)
                {
                    if (timeoutHandler != null)
                    {
                        timeoutTimer.Tick -= timeoutHandler;
                        timeoutHandler = null;
                    }
                    timeoutTimer.Stop();
                    timeoutTimer = null;
                }
                if (_pendingNavCleanup == Cleanup)
                {
                    _pendingNavCleanup = null;
                }
            }

            handler = (_, args) =>
            {
                if (args.Property == TextEditorCanvas.DocumentProperty &&
                    args.NewValue is IDocumentView loadedDoc &&
                    !string.IsNullOrEmpty(loadedDoc.FilePath))
                {
                    string loadedNorm;
                    try
                    {
                        loadedNorm = Path.GetFullPath(loadedDoc.FilePath);
                    }
                    catch
                    {
                        loadedNorm = loadedDoc.FilePath;
                    }

                    if (loadedNorm.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        Cleanup();
                        Dispatcher.UIThread.Post(() =>
                        {
                            _window.MoveCaretToLine(targetLine);
                            _window.ReturnFocusToEditor();
                        });
                    }
                }
            };

            _pendingNavCleanup = Cleanup;
            canvas.PropertyChanged += handler;
            timeoutTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            timeoutHandler = (_, _) => Cleanup();
            timeoutTimer.Tick += timeoutHandler;
            timeoutTimer.Start();
        }

        public void ClearResults()
        {
            CancelPendingNavigation();
            _resultsPanel.Children.Clear();
            _summaryLabel.Text = "No search results to display.";
        }

        public void DisplayResults(string query, List<SearchResult>? results, string scanRoot)
        {
            CancelPendingNavigation();
            _resultsPanel.Children.Clear();

            string safeQuery = query ?? string.Empty;
            string safeRoot = scanRoot ?? string.Empty;
            var safeResults = results ?? new List<SearchResult>();

            int totalMatches = safeResults.Count;
            var fileGroups = safeResults.GroupBy(r => r.FilePath ?? string.Empty).ToList();
            int totalFiles = fileGroups.Count;

            _summaryLabel.Text = $"Find all \"{safeQuery}\", Subfolders, Find Results, Entire solution: {totalMatches} occurrence(s) found in {totalFiles} file(s)";

            if (totalMatches == 0)
            {
                _resultsPanel.Children.Add(new TextBlock
                {
                    Text = "Matching lines: 0. Matches found: 0. Total files searched: 0.",
                    Foreground = Brushes.Gray,
                    FontSize = 11,
                    FontStyle = FontStyle.Italic
                });
                return;
            }

            foreach (var group in fileGroups)
            {
                string relPath = group.Key;
                string fullPath = string.IsNullOrEmpty(safeRoot) ? relPath : Path.Combine(safeRoot, relPath);
                string fileName = Path.GetFileName(relPath);

                // File Header
                var fileHeader = new Border
                {
                    Background = new SolidColorBrush(Color.Parse("#2D2D2D")),
                    Padding = new Thickness(6, 4),
                    Margin = new Thickness(0, 6, 0, 2),
                    CornerRadius = new CornerRadius(2),
                    Cursor = new Cursor(StandardCursorType.Hand)
                };
                var headerText = new TextBlock
                {
                    Text = $"{fileName} ({group.Count()} matches) - {Path.GetDirectoryName(relPath)}",
                    Foreground = Brushes.LightGray,
                    FontSize = 11,
                    FontWeight = FontWeight.Bold,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                fileHeader.Child = headerText;
                fileHeader.PointerPressed += (s, e) =>
                {
                    if (e.GetCurrentPoint(fileHeader).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed)
                    {
                        _window.LoadFile(fullPath);
                        e.Handled = true;
                    }
                };
                _resultsPanel.Children.Add(fileHeader);

                // Matching Lines
                foreach (var res in group)
                {
                    var matchRow = new Grid
                    {
                        Margin = new Thickness(12, 1, 0, 1),
                        Cursor = new Cursor(StandardCursorType.Hand)
                    };
                    matchRow.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // Line number
                    matchRow.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star)); // Match content

                    var lineLabel = new TextBlock
                    {
                        Text = $"{res.LineNumber}: ",
                        Foreground = new SolidColorBrush(Color.Parse("#D19A66")),
                        FontSize = 11,
                        Margin = new Thickness(0, 0, 6, 0)
                    };
                    matchRow.Children.Add(lineLabel);
                    Grid.SetColumn(lineLabel, 0);

                    var contentLabel = new TextBlock
                    {
                        Text = (res.MatchContent ?? string.Empty).Trim(),
                        Foreground = Brushes.LightGray,
                        FontSize = 11,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    matchRow.Children.Add(contentLabel);
                    Grid.SetColumn(contentLabel, 1);

                    matchRow.PointerEntered += (s, e) => contentLabel.Foreground = Brushes.White;
                    matchRow.PointerExited += (s, e) => contentLabel.Foreground = Brushes.LightGray;

                    int lineNumber = res.LineNumber;
                    matchRow.PointerPressed += (s, e) =>
                    {
                        if (e.GetCurrentPoint(matchRow).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed)
                        {
                            NavigateToMatch(fullPath, lineNumber);
                            e.Handled = true;
                        }
                    };

                    _resultsPanel.Children.Add(matchRow);
                }
            }
        }
    }
}
