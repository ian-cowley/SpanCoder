using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace SpanCoder.Shell
{
    public class FindReplaceOverlay : Border
    {
        private readonly EditorPane _pane;
        private readonly TextEditorCanvas _canvas;
        private readonly TextBox _findInput;
        private readonly TextBox _replaceInput;
        private readonly TextBlock _statusLabel;
        private readonly Grid _replaceRow;
        private readonly Button _toggleReplaceBtn;
        private readonly ToggleButton _matchCaseBtn;
        private readonly ToggleButton _wholeWordBtn;
        private readonly ToggleButton _regexBtn;
        private bool _isReplaceVisible;

        public FindReplaceOverlay(EditorPane pane)
        {
            _pane = pane;
            _canvas = pane.Canvas;
            _canvas.SearchMatchesUpdated += OnCanvasSearchMatchesUpdated;

            // Premium Styling
            Width = 390;
            VerticalAlignment = VerticalAlignment.Top;
            HorizontalAlignment = HorizontalAlignment.Right;
            Margin = new Thickness(0, 8, 20, 0); // Spaced from top and vertical scrollbar
            ZIndex = 150;
            Background = new SolidColorBrush(Color.Parse("#252526")); // Visual Studio dark grey
            BorderBrush = new SolidColorBrush(Color.Parse("#3F3F46")); // Visual Studio border grey
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(4);
            BoxShadow = BoxShadows.Parse("0 4 12 0 #80000000"); // Drop shadow

            var mainLayout = new Grid();
            mainLayout.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Row 0: Find input & controls
            mainLayout.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Row 1: Replace input & controls

            // --- Row 0: Find Input Row ---
            var findGrid = new Grid();
            findGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // 0: Toggle replace button
            findGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star)); // 1: Find TextBox
            findGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // 2: Aa
            findGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // 3: ab
            findGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // 4: .*
            findGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // 5: Match counts
            findGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // 6: Prev
            findGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // 7: Next
            findGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // 8: Close

            // Toggle Replace Button
            _toggleReplaceBtn = new Button
            {
                Content = "▸",
                Background = Brushes.Transparent,
                Foreground = Brushes.LightGray,
                BorderBrush = Brushes.Transparent,
                Width = 24,
                Height = 24,
                FontSize = 12,
                Padding = new Thickness(0),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            _toggleReplaceBtn.Click += (s, e) => ToggleReplace();
            findGrid.Children.Add(_toggleReplaceBtn);
            Grid.SetColumn(_toggleReplaceBtn, 0);

            // Find Input
            _findInput = new TextBox
            {
                Watermark = "Find",
                Background = new SolidColorBrush(Color.Parse("#333337")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#3F3F46")),
                BorderThickness = new Thickness(1),
                Height = 22,
                FontSize = 12,
                Margin = new Thickness(4, 4, 2, 4),
                Padding = new Thickness(4, 0, 4, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                CaretBrush = Brushes.White
            };
            AutomationProperties.SetAutomationId(_findInput, "FindOverlay.FindBox");
            _findInput.TextChanged += (s, e) => OnFindTextChanged();
            _findInput.KeyDown += OnInputKeyDown;
            findGrid.Children.Add(_findInput);
            Grid.SetColumn(_findInput, 1);

            // Match Case, Whole Word, Regex ToggleButtons
            _matchCaseBtn = CreateOptionToggle("Aa", "Match Case");
            AutomationProperties.SetAutomationId(_matchCaseBtn, "FindOverlay.MatchCase");
            AutomationProperties.SetName(_matchCaseBtn, "Match Case");
            findGrid.Children.Add(_matchCaseBtn);
            Grid.SetColumn(_matchCaseBtn, 2);

            _wholeWordBtn = CreateOptionToggle("ab", "Match Whole Word");
            AutomationProperties.SetAutomationId(_wholeWordBtn, "FindOverlay.WholeWord");
            AutomationProperties.SetName(_wholeWordBtn, "Match Whole Word");
            findGrid.Children.Add(_wholeWordBtn);
            Grid.SetColumn(_wholeWordBtn, 3);

            _regexBtn = CreateOptionToggle(".*", "Use Regular Expression");
            AutomationProperties.SetAutomationId(_regexBtn, "FindOverlay.Regex");
            AutomationProperties.SetName(_regexBtn, "Use Regular Expression");
            findGrid.Children.Add(_regexBtn);
            Grid.SetColumn(_regexBtn, 4);

            // Status Label
            _statusLabel = new TextBlock
            {
                Text = "0 of 0",
                Foreground = Brushes.Gray,
                FontSize = 10,
                Margin = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(_statusLabel, "FindOverlay.Status");
            findGrid.Children.Add(_statusLabel);
            Grid.SetColumn(_statusLabel, 5);

            // Prev Button
            var prevBtn = CreateIconButton("↑", "Previous Match (Shift+Enter)", () =>
            {
                _canvas.FindPrevMatch();
                UpdateStatus();
            });
            AutomationProperties.SetAutomationId(prevBtn, "FindOverlay.Prev");
            AutomationProperties.SetName(prevBtn, "Previous Match");
            findGrid.Children.Add(prevBtn);
            Grid.SetColumn(prevBtn, 6);

            // Next Button
            var nextBtn = CreateIconButton("↓", "Next Match (Enter)", () =>
            {
                _canvas.FindNextMatch();
                UpdateStatus();
            });
            AutomationProperties.SetAutomationId(nextBtn, "FindOverlay.Next");
            AutomationProperties.SetName(nextBtn, "Next Match");
            findGrid.Children.Add(nextBtn);
            Grid.SetColumn(nextBtn, 7);

            // Close Button
            var closeBtn = CreateIconButton("✕", "Close (Esc)", () => Hide());
            AutomationProperties.SetAutomationId(closeBtn, "FindOverlay.Close");
            AutomationProperties.SetName(closeBtn, "Close Find and Replace");
            findGrid.Children.Add(closeBtn);
            Grid.SetColumn(closeBtn, 8);

            mainLayout.Children.Add(findGrid);
            Grid.SetRow(findGrid, 0);

            // --- Row 1: Replace Input Row ---
            _replaceRow = new Grid();
            _replaceRow.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(24))); // spacer
            _replaceRow.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star)); // Replace TextBox
            _replaceRow.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // Replace button
            _replaceRow.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // Replace All button
            _replaceRow.Margin = new Thickness(0, 0, 4, 4);
            _replaceRow.IsVisible = false;

            // Replace Input
            _replaceInput = new TextBox
            {
                Watermark = "Replace with",
                Background = new SolidColorBrush(Color.Parse("#333337")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#3F3F46")),
                BorderThickness = new Thickness(1),
                Height = 22,
                FontSize = 12,
                Margin = new Thickness(4, 0, 2, 0),
                Padding = new Thickness(4, 0, 4, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                CaretBrush = Brushes.White
            };
            AutomationProperties.SetAutomationId(_replaceInput, "FindOverlay.ReplaceBox");
            _replaceInput.KeyDown += OnInputKeyDown;
            _replaceRow.Children.Add(_replaceInput);
            Grid.SetColumn(_replaceInput, 1);

            // Replace Button
            var replaceBtn = CreateTextButton("Replace", "Replace Current Match", () => {
                _canvas.ReplaceActiveMatch(_replaceInput.Text ?? "");
                UpdateStatus();
            });
            AutomationProperties.SetAutomationId(replaceBtn, "FindOverlay.Replace");
            _replaceRow.Children.Add(replaceBtn);
            Grid.SetColumn(replaceBtn, 2);

            // Replace All Button
            var replaceAllBtn = CreateTextButton("All", "Replace All Matches", () => {
                _canvas.ReplaceAllMatches(_replaceInput.Text ?? "");
                UpdateStatus();
            });
            AutomationProperties.SetAutomationId(replaceAllBtn, "FindOverlay.ReplaceAll");
            _replaceRow.Children.Add(replaceAllBtn);
            Grid.SetColumn(replaceAllBtn, 3);

            mainLayout.Children.Add(_replaceRow);
            Grid.SetRow(_replaceRow, 1);

            Child = mainLayout;
            IsVisible = false;
        }

        private ToggleButton CreateOptionToggle(string text, string tooltip)
        {
            var btn = new ToggleButton
            {
                Content = text,
                Background = Brushes.Transparent,
                Foreground = Brushes.LightGray,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                Width = 22,
                Height = 22,
                FontSize = 10,
                Padding = new Thickness(0),
                Margin = new Thickness(1, 0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Focusable = false
            };
            ToolTip.SetTip(btn, tooltip);
            btn.IsCheckedChanged += (s, e) =>
            {
                bool active = btn.IsChecked == true;
                btn.Background = active ? new SolidColorBrush(Color.Parse("#007ACC")) : Brushes.Transparent;
                btn.Foreground = active ? Brushes.White : Brushes.LightGray;
                OnSearchOptionsChanged();
            };
            return btn;
        }

        private void OnSearchOptionsChanged()
        {
            _canvas.SetSearchOptions(
                _matchCaseBtn.IsChecked == true,
                _wholeWordBtn.IsChecked == true,
                _regexBtn.IsChecked == true);
            UpdateStatus();
        }

        private Button CreateIconButton(string text, string tooltip, Action action)
        {
            var btn = new Button
            {
                Content = text,
                Background = Brushes.Transparent,
                Foreground = Brushes.LightGray,
                BorderBrush = Brushes.Transparent,
                Width = 24,
                Height = 24,
                FontSize = 11,
                Padding = new Thickness(0),
                Cursor = new Cursor(StandardCursorType.Hand),
                Focusable = false
            };
            ToolTip.SetTip(btn, tooltip);
            btn.Click += (s, e) => action();
            return btn;
        }

        private Button CreateTextButton(string text, string tooltip, Action action)
        {
            var btn = new Button
            {
                Content = text,
                Background = new SolidColorBrush(Color.Parse("#3E3E42")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#555555")),
                BorderThickness = new Thickness(1),
                Height = 22,
                FontSize = 10,
                Padding = new Thickness(6, 0, 6, 0),
                Margin = new Thickness(2, 0, 2, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Focusable = false
            };
            ToolTip.SetTip(btn, tooltip);
            btn.Click += (s, e) => action();
            return btn;
        }

        public void Show(bool showReplace)
        {
            IsVisible = true;
            _isReplaceVisible = showReplace;
            _replaceRow.IsVisible = showReplace;
            _toggleReplaceBtn.Content = showReplace ? "▾" : "▸";
            
            // Populate selection text only if there is an actual active selection (avoid prefilling entire line)
            if (_canvas.HasSelection(out _, out _))
            {
                string selectedText = _canvas.GetSelectedText(out _, out _);
                if (!string.IsNullOrEmpty(selectedText) && !selectedText.Contains('\n') && !selectedText.Contains('\r'))
                {
                    _findInput.Text = selectedText;
                }
            }

            _findInput.Focus();
            _findInput.SelectAll();
            OnFindTextChanged();
        }

        public void Hide()
        {
            IsVisible = false;
            _canvas.ClearSearchMatches();
            _pane.Canvas.Focus();
        }

        private void ToggleReplace()
        {
            _isReplaceVisible = !_isReplaceVisible;
            _replaceRow.IsVisible = _isReplaceVisible;
            _toggleReplaceBtn.Content = _isReplaceVisible ? "▾" : "▸";
        }

        private void OnCanvasSearchMatchesUpdated()
        {
            if (IsVisible)
            {
                UpdateStatus();
            }
        }

        private void OnFindTextChanged()
        {
            _canvas.UpdateSearchQuery(_findInput.Text ?? "");
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            if (!string.IsNullOrEmpty(_canvas.SearchError))
            {
                _statusLabel.Text = _canvas.SearchError;
                _statusLabel.Foreground = Brushes.IndianRed;
                return;
            }

            int total = _canvas.SearchMatches.Count;
            if (total == 0)
            {
                _statusLabel.Text = "No results";
                _statusLabel.Foreground = Brushes.Gray;
            }
            else
            {
                int current = _canvas.ActiveSearchMatchIndex + 1;
                _statusLabel.Text = $"{current} of {total}";
                _statusLabel.Foreground = Brushes.LightGray;
            }
        }

        private void OnInputKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Hide();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                if (e.KeyModifiers == KeyModifiers.Shift)
                {
                    _canvas.FindPrevMatch();
                }
                else
                {
                    _canvas.FindNextMatch();
                }
                UpdateStatus();
                e.Handled = true;
            }
        }
    }
}
