using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SpanCoder.Contracts;

namespace SpanCoder.Shell
{
    public sealed class HelpWindow : Window
    {
        private static HelpWindow? _activeInstance;

        internal static HelpWindow? ActiveInstance => _activeInstance;

        private ShellWindow? _shellWindow;
        private string? _contextLabel;
        private bool _isClosed;
        private bool _suppressListSelection;

        private readonly List<string> _history = new();
        private int _historyIndex = -1;

        private readonly TextBox _searchBox;
        private readonly Button _clearSearchButton;
        private readonly TextBlock _matchCountBadge;
        private readonly Button _backButton;
        private readonly Button _forwardButton;
        private readonly Border _contextPillBorder;
        private readonly TextBlock _contextPillText;
        private readonly Button _closeButton;
        private readonly ListBox _topicList;
        private readonly TextBlock _emptyFilterHint;
        private readonly ScrollViewer _contentScroll;
        private readonly StackPanel _contentHost;

        public string CurrentTopicId { get; private set; } = "welcome-tour";

        public HelpWindow(string? initialTopicId = null, ShellWindow? shellWindow = null, string? contextLabel = null)
        {
            _shellWindow = shellWindow;
            _contextLabel = string.IsNullOrWhiteSpace(contextLabel) ? null : contextLabel.Trim();

            Title = "SpanCoder Help Center";
            Width = 980;
            Height = 680;
            MinWidth = 760;
            MinHeight = 520;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.Parse("#1E1E1E"));
            Foreground = new SolidColorBrush(Color.Parse("#E4E4E4"));

            AutomationProperties.SetAutomationId(this, "Help.Window");
            AutomationProperties.SetName(this, "SpanCoder Help Center");

            var rootGrid = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*")
            };

            // --- Top Toolbar ---
            var topBarBorder = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#252526")),
                BorderBrush = new SolidColorBrush(Color.Parse("#2D2D2D")),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(12, 8)
            };

            var topBarGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto,Auto,*,Auto,Auto")
            };

            _backButton = CreateNavButton("\u2190 Back", "Help.BackButton", "Navigate back (Alt+Left)");
            _backButton.Margin = new Thickness(0, 0, 6, 0);
            _backButton.Click += (_, _) => GoBack();
            topBarGrid.Children.Add(_backButton);
            Grid.SetColumn(_backButton, 0);

            _forwardButton = CreateNavButton("Forward \u2192", "Help.ForwardButton", "Navigate forward (Alt+Right)");
            _forwardButton.Margin = new Thickness(0, 0, 12, 0);
            _forwardButton.Click += (_, _) => GoForward();
            topBarGrid.Children.Add(_forwardButton);
            Grid.SetColumn(_forwardButton, 1);

            _searchBox = new TextBox
            {
                Width = 280,
                Watermark = "Search topics, features, shortcuts...",
                Background = new SolidColorBrush(Color.Parse("#18181A")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#3E3E42")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 5, 28, 5),
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(_searchBox, "Help.SearchBox");
            AutomationProperties.SetName(_searchBox, "Search Help Topics");

            _clearSearchButton = new Button
            {
                Content = "\u00D7",
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 4, 0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Color.Parse("#AAAAAA")),
                FontSize = 14,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                IsVisible = false
            };
            AutomationProperties.SetAutomationId(_clearSearchButton, "Help.ClearSearchButton");
            AutomationProperties.SetName(_clearSearchButton, "Clear Search");
            ToolTip.SetTip(_clearSearchButton, "Clear search query");
            _clearSearchButton.Click += (_, _) =>
            {
                _searchBox.Text = string.Empty;
                _searchBox.Focus();
            };

            _searchBox.InnerRightContent = _clearSearchButton;
            _searchBox.TextChanged += (_, _) => ApplySearchFilter();
            _searchBox.KeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Enter && _topicList is { Items.Count: > 0 } list && list.Items[0] is ListBoxItem firstItem && firstItem.Tag is string firstId)
                {
                    NavigateToTopic(firstId);
                    ke.Handled = true;
                }
            };
            topBarGrid.Children.Add(_searchBox);
            Grid.SetColumn(_searchBox, 2);

            _matchCountBadge = new TextBlock
            {
                Text = string.Empty,
                Foreground = new SolidColorBrush(Color.Parse("#9CDCFE")),
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            var matchCountPill = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#1F2A36")),
                BorderBrush = new SolidColorBrush(Color.Parse("#2D4A66")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 3),
                Margin = new Thickness(8, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = _matchCountBadge
            };
            topBarGrid.Children.Add(matchCountPill);
            Grid.SetColumn(matchCountPill, 3);

            _contextPillText = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.Parse("#CE9178")),
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            _contextPillBorder = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#2D241E")),
                BorderBrush = new SolidColorBrush(Color.Parse("#5C3D2E")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(9, 3),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false,
                Child = _contextPillText
            };
            topBarGrid.Children.Add(_contextPillBorder);
            Grid.SetColumn(_contextPillBorder, 6);

            _closeButton = new Button
            {
                Content = "Close",
                Background = new SolidColorBrush(Color.Parse("#333337")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#454549")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(12, 5),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            AutomationProperties.SetAutomationId(_closeButton, "Help.CloseButton");
            AutomationProperties.SetName(_closeButton, "Close Help Center");
            _closeButton.Click += (_, _) => Close();
            topBarGrid.Children.Add(_closeButton);
            Grid.SetColumn(_closeButton, 7);

            topBarBorder.Child = topBarGrid;
            rootGrid.Children.Add(topBarBorder);
            Grid.SetRow(topBarBorder, 0);

            // --- Main Split Body ---
            var bodyGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("250,*")
            };

            var leftPaneBorder = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#202022")),
                BorderBrush = new SolidColorBrush(Color.Parse("#2D2D2D")),
                BorderThickness = new Thickness(0, 0, 1, 0)
            };

            var leftPaneGrid = new Grid();
            _topicList = new ListBox
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 8)
            };
            AutomationProperties.SetAutomationId(_topicList, "Help.TopicList");
            AutomationProperties.SetName(_topicList, "Help Topics");
            _topicList.SelectionChanged += (_, _) =>
            {
                if (_suppressListSelection)
                {
                    return;
                }
                if (_topicList.SelectedItem is ListBoxItem item && item.Tag is string topicId)
                {
                    NavigateToTopic(topicId);
                }
            };

            _emptyFilterHint = new TextBlock
            {
                Text = "No matching help topics.\nClear the search box to browse all topics.",
                Foreground = new SolidColorBrush(Color.Parse("#888888")),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(16, 24),
                IsVisible = false
            };

            leftPaneGrid.Children.Add(_topicList);
            leftPaneGrid.Children.Add(_emptyFilterHint);
            leftPaneBorder.Child = leftPaneGrid;
            bodyGrid.Children.Add(leftPaneBorder);
            Grid.SetColumn(leftPaneBorder, 0);

            _contentHost = new StackPanel
            {
                Margin = new Thickness(28, 22, 28, 32),
                Spacing = 16
            };

            _contentScroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = _contentHost
            };
            bodyGrid.Children.Add(_contentScroll);
            Grid.SetColumn(_contentScroll, 1);

            rootGrid.Children.Add(bodyGrid);
            Grid.SetRow(bodyGrid, 1);

            Content = rootGrid;

            KeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Escape)
                {
                    Close();
                    ke.Handled = true;
                }
                else if (ke.Key == Key.Left && ke.KeyModifiers == KeyModifiers.Alt)
                {
                    GoBack();
                    ke.Handled = true;
                }
                else if (ke.Key == Key.Right && ke.KeyModifiers == KeyModifiers.Alt)
                {
                    GoForward();
                    ke.Handled = true;
                }
            };

            KeybindingsManager.KeybindingsChanged += OnKeybindingsChanged;
            Closed += (_, _) =>
            {
                _isClosed = true;
                KeybindingsManager.KeybindingsChanged -= OnKeybindingsChanged;
                if (ReferenceEquals(_activeInstance, this))
                {
                    _activeInstance = null;
                }
            };

            UpdateContextPill(_contextLabel);
            PopulateTopicList(HelpTopicsCatalog.AllTopics);
            NavigateToTopic(initialTopicId ?? "welcome-tour", _contextLabel, recordHistory: true);
        }

        public void NavigateToTopic(string topicId, string? contextLabel = null, bool recordHistory = true)
        {
            var topic = HelpTopicsCatalog.GetById(topicId);
            CurrentTopicId = topic.Id;

            if (contextLabel != null)
            {
                UpdateContextPill(contextLabel);
            }

            if (recordHistory)
            {
                if (_history.Count == 0 || !string.Equals(_history[_historyIndex], topic.Id, StringComparison.Ordinal))
                {
                    if (_historyIndex >= 0 && _historyIndex < _history.Count - 1)
                    {
                        _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
                    }
                    _history.Add(topic.Id);
                    _historyIndex = _history.Count - 1;
                }
            }

            // Ensure target topic is visible in the sidebar list
            if (!TrySelectTopicInList(topic.Id) && !string.IsNullOrEmpty(_searchBox.Text))
            {
                _searchBox.Text = string.Empty;
                TrySelectTopicInList(topic.Id);
            }

            UpdateNavButtons();
            RenderTopic(topic);
        }

        public void SetSearchQuery(string query)
        {
            _searchBox.Text = query ?? string.Empty;
        }

        public static HelpWindow ShowTopic(Window? owner, string topicId, ShellWindow? shellWindow = null, string? contextLabel = null)
        {
            if (_activeInstance is { _isClosed: false } existing)
            {
                if (shellWindow != null)
                {
                    existing._shellWindow = shellWindow;
                }
                existing.UpdateContextPill(contextLabel);
                existing.NavigateToTopic(topicId, contextLabel, recordHistory: true);
                if (!existing.IsVisible)
                {
                    ShowWithSafeOwner(existing, owner);
                }
                existing.Activate();
                return existing;
            }

            var win = new HelpWindow(topicId, shellWindow, contextLabel);
            _activeInstance = win;
            ShowWithSafeOwner(win, owner);
            win.Activate();
            return win;
        }

        public static void CloseActiveHelpWindow()
        {
            var inst = _activeInstance;
            _activeInstance = null;
            if (inst is { _isClosed: false })
            {
                inst.Close();
            }
        }

        private static void ShowWithSafeOwner(Window window, Window? owner)
        {
            if (owner is { IsVisible: true })
            {
                window.Show(owner);
            }
            else
            {
                window.Show();
            }
        }

        private void OnKeybindingsChanged()
        {
            if (_isClosed)
            {
                return;
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                RenderTopic(HelpTopicsCatalog.GetById(CurrentTopicId));
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_isClosed)
                    {
                        RenderTopic(HelpTopicsCatalog.GetById(CurrentTopicId));
                    }
                });
            }
        }

        private void GoBack()
        {
            if (_historyIndex > 0)
            {
                _historyIndex--;
                NavigateToTopic(_history[_historyIndex], recordHistory: false);
            }
        }

        private void GoForward()
        {
            if (_historyIndex >= 0 && _historyIndex + 1 < _history.Count)
            {
                _historyIndex++;
                NavigateToTopic(_history[_historyIndex], recordHistory: false);
            }
        }

        private void UpdateNavButtons()
        {
            _backButton.IsEnabled = _historyIndex > 0;
            _forwardButton.IsEnabled = _historyIndex >= 0 && _historyIndex + 1 < _history.Count;
        }

        private void UpdateContextPill(string? label)
        {
            _contextLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
            if (_contextLabel != null)
            {
                _contextPillText.Text = $"Context: {_contextLabel}";
                _contextPillBorder.IsVisible = true;
            }
            else
            {
                _contextPillText.Text = string.Empty;
                _contextPillBorder.IsVisible = false;
            }
        }

        private void ApplySearchFilter()
        {
            string query = _searchBox.Text ?? string.Empty;
            _clearSearchButton.IsVisible = !string.IsNullOrEmpty(query);
            var matches = HelpTopicsCatalog.Search(query);
            PopulateTopicList(matches);
            TrySelectTopicInList(CurrentTopicId);
        }

        private void PopulateTopicList(IReadOnlyList<HelpTopic> topics)
        {
            _suppressListSelection = true;
            try
            {
                _topicList.Items.Clear();
                string? lastCategory = null;
                bool isSearching = !string.IsNullOrWhiteSpace(_searchBox.Text);

                foreach (var topic in topics)
                {
                    var itemPanel = new StackPanel { Spacing = 2 };

                    if (!isSearching && !string.Equals(lastCategory, topic.Category, StringComparison.Ordinal))
                    {
                        lastCategory = topic.Category;
                        itemPanel.Children.Add(new TextBlock
                        {
                            Text = topic.Category.ToUpperInvariant(),
                            Foreground = new SolidColorBrush(Color.Parse("#8A8A8A")),
                            FontSize = 10,
                            FontWeight = FontWeight.Bold,
                            Margin = new Thickness(0, _topicList.Items.Count == 0 ? 0 : 6, 0, 2)
                        });
                    }

                    itemPanel.Children.Add(new TextBlock
                    {
                        Text = topic.Title,
                        Foreground = new SolidColorBrush(Color.Parse("#E4E4E4")),
                        FontSize = 13,
                        FontWeight = FontWeight.Medium,
                        TextWrapping = TextWrapping.Wrap
                    });

                    if (isSearching)
                    {
                        itemPanel.Children.Add(new TextBlock
                        {
                            Text = topic.Category,
                            Foreground = new SolidColorBrush(Color.Parse("#7F8C98")),
                            FontSize = 10
                        });
                    }

                    var item = new ListBoxItem
                    {
                        Tag = topic.Id,
                        Padding = new Thickness(10, 6),
                        CornerRadius = new CornerRadius(4),
                        Content = itemPanel
                    };
                    AutomationProperties.SetName(item, topic.Title);
                    _topicList.Items.Add(item);
                }

                _emptyFilterHint.IsVisible = topics.Count == 0;
                _matchCountBadge.Text = string.IsNullOrWhiteSpace(_searchBox.Text)
                    ? $"{topics.Count} topics"
                    : $"{topics.Count} {(topics.Count == 1 ? "match" : "matches")}";
            }
            finally
            {
                _suppressListSelection = false;
            }
        }

        private bool TrySelectTopicInList(string topicId)
        {
            _suppressListSelection = true;
            try
            {
                foreach (var obj in _topicList.Items)
                {
                    if (obj is ListBoxItem item && string.Equals(item.Tag as string, topicId, StringComparison.Ordinal))
                    {
                        _topicList.SelectedItem = item;
                        return true;
                    }
                }
                _topicList.SelectedItem = null;
                return false;
            }
            finally
            {
                _suppressListSelection = false;
            }
        }

        private void RenderTopic(HelpTopic topic)
        {
            _contentHost.Children.Clear();

            // Category + Context Header Row
            var badgeRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8
            };
            badgeRow.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.Parse("#1E3A54")),
                BorderBrush = new SolidColorBrush(Color.Parse("#2D5F8B")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 3),
                Child = new TextBlock
                {
                    Text = topic.Category.ToUpperInvariant(),
                    Foreground = new SolidColorBrush(Color.Parse("#7EC8FF")),
                    FontSize = 10,
                    FontWeight = FontWeight.Bold
                }
            });
            _contentHost.Children.Add(badgeRow);

            // Topic Title
            var titleText = new TextBlock
            {
                Text = topic.Title,
                FontSize = 24,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetAutomationId(titleText, "Help.ContentTitle");
            AutomationProperties.SetName(titleText, topic.Title);
            _contentHost.Children.Add(titleText);

            // Topic Summary
            _contentHost.Children.Add(new TextBlock
            {
                Text = topic.Summary,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.Parse("#CCCCCC")),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20
            });

            // Try It Now Button
            if (!string.IsNullOrWhiteSpace(topic.TryItCommandId))
            {
                string buttonText = string.IsNullOrWhiteSpace(topic.TryItLabel)
                    ? "Try It Now"
                    : $"Try It Now: {topic.TryItLabel}";

                var tryItBtn = new Button
                {
                    Content = buttonText,
                    Background = new SolidColorBrush(Color.Parse("#0E639C")),
                    Foreground = Brushes.White,
                    BorderBrush = new SolidColorBrush(Color.Parse("#1177BB")),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(14, 7),
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Cursor = new Cursor(StandardCursorType.Hand)
                };
                AutomationProperties.SetAutomationId(tryItBtn, "Help.TryItButton");
                AutomationProperties.SetName(tryItBtn, buttonText);
                string commandId = topic.TryItCommandId;
                tryItBtn.Click += (_, _) => _shellWindow?.ExecuteHelpTryItCommand(commandId);
                _contentHost.Children.Add(tryItBtn);
            }

            // Mini-Illustration Card
            var illustration = HelpIllustrationFactory.Build(topic.Illustration, topic.IllustrationCaption);
            _contentHost.Children.Add(illustration);

            // Live Keycap Shortcut Chips
            if (topic.Shortcuts.Count > 0)
            {
                _contentHost.Children.Add(BuildSectionLabel("KEYBOARD SHORTCUTS"));
                var shortcutsWrap = new WrapPanel
                {
                    Orientation = Orientation.Horizontal
                };

                foreach (var shortcut in topic.Shortcuts)
                {
                    string liveGesture = KeybindingsManager.GetShortcut(shortcut.CommandId, shortcut.FallbackShortcut);
                    shortcutsWrap.Children.Add(BuildShortcutChip(shortcut.Label, liveGesture));
                }

                _contentHost.Children.Add(shortcutsWrap);
            }

            // Structured HelpSection Cards
            foreach (var section in topic.Sections)
            {
                _contentHost.Children.Add(BuildSectionCard(section));
            }

            // Dynamic Full Keyboard Shortcuts Reference Table
            if (string.Equals(topic.Id, "shortcuts-reference", StringComparison.Ordinal))
            {
                _contentHost.Children.Add(BuildDynamicShortcutsReferenceSection());
            }

            // Clickable "See Also" Related Topics
            if (topic.RelatedTopicIds.Count > 0)
            {
                _contentHost.Children.Add(BuildSectionLabel("SEE ALSO"));
                var relatedWrap = new WrapPanel
                {
                    Orientation = Orientation.Horizontal
                };

                foreach (string relId in topic.RelatedTopicIds)
                {
                    var relTopic = HelpTopicsCatalog.GetById(relId);
                    var relBtn = new Button
                    {
                        Content = $"{relTopic.Title} \u2192",
                        Tag = relTopic.Id,
                        Background = new SolidColorBrush(Color.Parse("#262629")),
                        Foreground = new SolidColorBrush(Color.Parse("#9CDCFE")),
                        BorderBrush = new SolidColorBrush(Color.Parse("#3A3A3E")),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(11, 6),
                        Margin = new Thickness(0, 0, 8, 8),
                        FontSize = 12,
                        Cursor = new Cursor(StandardCursorType.Hand)
                    };
                    ToolTip.SetTip(relBtn, relTopic.Summary);
                    string targetId = relTopic.Id;
                    relBtn.Click += (_, _) => NavigateToTopic(targetId);
                    relatedWrap.Children.Add(relBtn);
                }

                _contentHost.Children.Add(relatedWrap);
            }

            _contentScroll.Offset = Vector.Zero;
        }

        private static TextBlock BuildSectionLabel(string text)
        {
            return new TextBlock
            {
                Text = text,
                Foreground = new SolidColorBrush(Color.Parse("#8E8E93")),
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                Margin = new Thickness(0, 4, 0, 0)
            };
        }

        private static Border BuildShortcutChip(string label, string gesture)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center
            };

            row.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = new SolidColorBrush(Color.Parse("#D4D4D4")),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });

            row.Children.Add(BuildKeycapCluster(gesture));

            return new Border
            {
                Background = new SolidColorBrush(Color.Parse("#252527")),
                BorderBrush = new SolidColorBrush(Color.Parse("#36363A")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 6),
                Margin = new Thickness(0, 0, 8, 8),
                Child = row
            };
        }

        private static Control BuildKeycapCluster(string gesture)
        {
            string effective = string.IsNullOrWhiteSpace(gesture) ? "Unbound" : gesture.Trim();
            return new Border
            {
                Background = new SolidColorBrush(Color.Parse("#1A1A1D")),
                BorderBrush = new SolidColorBrush(Color.Parse("#48484D")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2),
                Child = new TextBlock
                {
                    Text = effective,
                    Foreground = Brushes.White,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        private static Border BuildSectionCard(HelpSection section)
        {
            var stack = new StackPanel { Spacing = 8 };

            stack.Children.Add(new TextBlock
            {
                Text = section.Heading,
                Foreground = new SolidColorBrush(Color.Parse("#4FC1FF")),
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });

            if (!string.IsNullOrWhiteSpace(section.Body))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = section.Body,
                    Foreground = new SolidColorBrush(Color.Parse("#D4D4D4")),
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 19
                });
            }

            if (section.Bullets is { Count: > 0 })
            {
                var bulletStack = new StackPanel { Spacing = 4, Margin = new Thickness(4, 2, 0, 2) };
                foreach (string bullet in section.Bullets)
                {
                    var bulletGrid = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("14,*")
                    };
                    var glyph = new TextBlock
                    {
                        Text = "\u2022",
                        Foreground = new SolidColorBrush(Color.Parse("#4FC1FF")),
                        FontSize = 13,
                        FontWeight = FontWeight.Bold
                    };
                    var text = new TextBlock
                    {
                        Text = bullet,
                        Foreground = new SolidColorBrush(Color.Parse("#CCCCCC")),
                        FontSize = 12.5,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 18
                    };
                    bulletGrid.Children.Add(glyph);
                    Grid.SetColumn(glyph, 0);
                    bulletGrid.Children.Add(text);
                    Grid.SetColumn(text, 1);
                    bulletStack.Children.Add(bulletGrid);
                }
                stack.Children.Add(bulletStack);
            }

            if (!string.IsNullOrWhiteSpace(section.CodeExample))
            {
                stack.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.Parse("#141414")),
                    BorderBrush = new SolidColorBrush(Color.Parse("#2D2D30")),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(12, 9),
                    Margin = new Thickness(0, 2, 0, 0),
                    Child = new TextBlock
                    {
                        Text = section.CodeExample,
                        Foreground = new SolidColorBrush(Color.Parse("#DCDCAA")),
                        FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap
                    }
                });
            }

            if (!string.IsNullOrWhiteSpace(section.Tip))
            {
                stack.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.Parse("#192836")),
                    BorderBrush = new SolidColorBrush(Color.Parse("#007ACC")),
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(12, 8),
                    Margin = new Thickness(0, 2, 0, 0),
                    Child = new TextBlock
                    {
                        Text = $"Tip: {section.Tip}",
                        Foreground = new SolidColorBrush(Color.Parse("#BFE4FF")),
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 17
                    }
                });
            }

            return new Border
            {
                Background = new SolidColorBrush(Color.Parse("#232325")),
                BorderBrush = new SolidColorBrush(Color.Parse("#2E2E32")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(16, 14),
                Child = stack
            };
        }

        private static Control BuildDynamicShortcutsReferenceSection()
        {
            var container = new StackPanel { Spacing = 8 };
            container.Children.Add(BuildSectionLabel("ALL REGISTERED COMMAND SHORTCUTS (LIVE)"));

            var tableStack = new StackPanel { Spacing = 0 };

            // Header row
            var headerRow = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,130,150"),
                Margin = new Thickness(10, 8)
            };
            headerRow.Children.Add(CreateTableHeader("Command"));
            var catHeader = CreateTableHeader("Category");
            Grid.SetColumn(catHeader, 1);
            headerRow.Children.Add(catHeader);
            var keyHeader = CreateTableHeader("Active Shortcut");
            Grid.SetColumn(keyHeader, 2);
            headerRow.Children.Add(keyHeader);

            tableStack.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.Parse("#2B2B2E")),
                CornerRadius = new CornerRadius(4, 4, 0, 0),
                Child = headerRow
            });

            var commands = GeneratedCommandRegistry.Commands
                .OrderBy(c => string.IsNullOrWhiteSpace(c.Category) ? "General" : c.Category, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (int i = 0; i < commands.Count; i++)
            {
                var cmd = commands[i];
                string activeShortcut = KeybindingsManager.GetShortcut(cmd.Id, cmd.DefaultShortcut);
                bool isCustom = KeybindingsManager.HasCustomShortcut(cmd.Id);

                var rowGrid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,130,150"),
                    Margin = new Thickness(10, 6)
                };

                var nameStack = new StackPanel { Spacing = 1 };
                nameStack.Children.Add(new TextBlock
                {
                    Text = cmd.DisplayName,
                    Foreground = new SolidColorBrush(Color.Parse("#E4E4E4")),
                    FontSize = 12,
                    FontWeight = FontWeight.Medium,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                nameStack.Children.Add(new TextBlock
                {
                    Text = cmd.Id,
                    Foreground = new SolidColorBrush(Color.Parse("#7F848E")),
                    FontSize = 10,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                rowGrid.Children.Add(nameStack);
                Grid.SetColumn(nameStack, 0);

                var catText = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(cmd.Category) ? "General" : cmd.Category,
                    Foreground = new SolidColorBrush(Color.Parse("#A6A6A6")),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                rowGrid.Children.Add(catText);
                Grid.SetColumn(catText, 1);

                var shortcutText = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(activeShortcut) ? "--" : activeShortcut,
                    Foreground = isCustom
                        ? new SolidColorBrush(Color.Parse("#4FC1FF"))
                        : new SolidColorBrush(Color.Parse("#D4D4D4")),
                    FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                    FontSize = 11,
                    FontWeight = string.IsNullOrWhiteSpace(activeShortcut) ? FontWeight.Normal : FontWeight.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                rowGrid.Children.Add(shortcutText);
                Grid.SetColumn(shortcutText, 2);

                tableStack.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.Parse(i % 2 == 0 ? "#212123" : "#252528")),
                    BorderBrush = new SolidColorBrush(Color.Parse("#2E2E32")),
                    BorderThickness = new Thickness(0, 1, 0, 0),
                    Child = rowGrid
                });
            }

            container.Children.Add(new Border
            {
                BorderBrush = new SolidColorBrush(Color.Parse("#2E2E32")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Child = tableStack
            });

            return container;
        }

        private static TextBlock CreateTableHeader(string text)
        {
            return new TextBlock
            {
                Text = text,
                Foreground = new SolidColorBrush(Color.Parse("#CCCCCC")),
                FontSize = 11,
                FontWeight = FontWeight.Bold
            };
        }

        private static Button CreateNavButton(string label, string automationId, string tooltip)
        {
            var btn = new Button
            {
                Content = label,
                Background = new SolidColorBrush(Color.Parse("#333337")),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#454549")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 5),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            AutomationProperties.SetAutomationId(btn, automationId);
            AutomationProperties.SetName(btn, label);
            ToolTip.SetTip(btn, tooltip);
            return btn;
        }
    }
}
