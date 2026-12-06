using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
        public void InitializeLayout()
        {
            var mainGrid = new Grid();
            mainGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Row 0: Menu
            mainGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Row 1: Toolbar
            mainGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star)); // Row 2: Workspace
            mainGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Row 3: Status Bar

            // 1. Dynamic Menu
            _mainMenu = ShellLayoutManager.BuildMenu(OnCommandInvoked);
            AutomationProperties.SetAutomationId(_mainMenu, "Shell.MainMenu");
            mainGrid.Children.Add(_mainMenu);
            Grid.SetRow(_mainMenu, 0);

            // 1.5. Dynamic Toolbar
            _toolbarPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Background = new SolidColorBrush(Color.Parse("#252526")),
                Height = 36,
                Spacing = 6,
                Margin = new Thickness(0)
            };
            AutomationProperties.SetAutomationId(_toolbarPanel, "Shell.Toolbar");

            _toolbarBorder = new Border
            {
                BorderBrush = new SolidColorBrush(Color.Parse("#2D2D2D")),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(8, 4),
                Background = new SolidColorBrush(Color.Parse("#252526")),
                Child = _toolbarPanel
            };

            mainGrid.Children.Add(_toolbarBorder);
            Grid.SetRow(_toolbarBorder, 1);

            // Add default toolbar items
            AddToolbarButton("Toggle Line Comment", "Edit.ToggleLineComment", "Toggle Line Comment (Ctrl+/)");
            AddToolbarButton("Toggle Block Comment", "Edit.ToggleBlockComment", "Toggle Block Comment (Ctrl+Shift+/)");
            AddToolbarButton("Hot Reload", "Build.HotReload", "Hot Reload Changes (F4)");
            AddToolbarButton("Deploy & Debug", "Build.DeployToHardware", "Deploy to Microcontroller & Debug (F6)");
            AddToolbarButton("Help Center", "Help.Open", "Help Center (F1)");

            // 2. Workspace Layout
            var workspaceGrid = new Grid();
            
            // Column 0: Activity Bar
            workspaceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            // Column 1: Sidebar
            _sidebarCol = new ColumnDefinition { Width = new GridLength(220), MinWidth = 150 };
            workspaceGrid.ColumnDefinitions.Add(_sidebarCol);
            // Column 2: Splitter
            workspaceGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            // Column 3: Editor Pane
            workspaceGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            _activityBarPanel = new StackPanel
            {
                Width = 48,
                Background = new SolidColorBrush(Color.Parse("#181818")),
                Orientation = Orientation.Vertical,
                Spacing = 8
            };

            // 2.1. Sidebar TabControl
            _sidebarTabControl = new TabControl
            {
                Background = new SolidColorBrush(Color.Parse("#1A1A1A")),
                TabStripPlacement = Dock.Top,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetAutomationId(_sidebarTabControl, "Shell.SidebarTabs");

            // Collapse horizontal tab headers so only Activity Bar controls switching
            _sidebarTabControl.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<TabItem>())
            {
                Setters =
                {
                    new Setter(TabItem.HeightProperty, 0.0),
                    new Setter(TabItem.WidthProperty, 0.0),
                    new Setter(TabItem.PaddingProperty, new Thickness(0)),
                    new Setter(TabItem.MarginProperty, new Thickness(0)),
                    new Setter(TabItem.OpacityProperty, 0.0),
                    new Setter(TabItem.IsEnabledProperty, false),
                    new Setter(TabItem.FocusableProperty, false)
                }
            });

            var explorerGrid = new Grid();
            explorerGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Header
            explorerGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star)); // TreeView

            var sidebarHeader = new TextBlock
            {
                Text = "EXPLORER",
                Foreground = Brushes.DarkGray,
                FontWeight = FontWeight.Bold,
                FontSize = 11,
                Padding = new Thickness(10, 8, 10, 4)
            };
            explorerGrid.Children.Add(sidebarHeader);
            Grid.SetRow(sidebarHeader, 0);

            _fileTree = new SidebarFileTree(this);
            _fileTree.FileSelected += OpenFile;
            _fileTree.GitDiffSelected += (absolutePath) =>
            {
                if (!string.IsNullOrEmpty(_fileTree.RootPath))
                {
                    string baseDir = Directory.Exists(_fileTree.RootPath) ? _fileTree.RootPath : Path.GetDirectoryName(_fileTree.RootPath) ?? "";
                    string relativePath = Path.GetRelativePath(baseDir, absolutePath).Replace("\\", "/");
                    OpenGitDiffPage(relativePath);
                }
            };
            explorerGrid.Children.Add(_fileTree);
            Grid.SetRow(_fileTree, 1);

            var explorerTabHeader = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 2)
            };
            explorerTabHeader.Children.Add(new Avalonia.Controls.Shapes.Path
            {
                Width = 14,
                Height = 14,
                Data = StreamGeometry.Parse("M19,3 H5 C3.9,3 3,3.9 3,5 V19 C3,20.1 3.9,21 5,21 H19 C20.1,21 21,20.1 21,19 V5 C21,3.9 20.1,3 19,3 Z M14,17 H7 V15 H14 V17 Z M17,13 H7 V11 H17 V13 Z M17,9 H7 V7 H17 V9 Z"),
                Fill = new SolidColorBrush(Color.Parse("#519ABA")),
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            explorerTabHeader.Children.Add(new TextBlock
            {
                Text = "Explorer",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });

            var explorerTab = new TabItem
            {
                Header = explorerTabHeader,
                Content = explorerGrid
            };
            _sidebarTabControl.Items.Add(explorerTab);

            // 2.1.2. Source Control Tab Layout
            var gitGrid = new Grid();
            gitGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Changes header
            gitGrid.RowDefinitions.Add(new RowDefinition(new GridLength(1.0, GridUnitType.Star))); // Changes ListBox
            gitGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Commit section

            var headerGrid = new Grid();
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var gitHeader = new TextBlock
            {
                Text = "CHANGES",
                Foreground = Brushes.DarkGray,
                FontSize = 11,
                Padding = new Thickness(8, 8, 4, 4),
                FontWeight = FontWeight.Bold,
                VerticalAlignment = VerticalAlignment.Center
            };
            headerGrid.Children.Add(gitHeader);
            Grid.SetColumn(gitHeader, 0);

            var gitToolbar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 4, 6, 0),
                Spacing = 2
            };

            BtnGitRefresh = new Button
            {
                Content = "Refresh",
                FontSize = 10,
                Padding = new Thickness(4, 2),
                Background = new SolidColorBrush(Color.Parse("#333333")),
                Foreground = Brushes.White,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            ToolTip.SetTip(BtnGitRefresh, "Refresh Source Control Status");
            AutomationProperties.SetAutomationId(BtnGitRefresh, "Git.Refresh");
            BtnGitRefresh.Click += (s, e) => SpanCoderDiagnostics.FireAndForget(async () =>
            {
                if (string.IsNullOrEmpty(_fileTree.RootPath))
                {
                    _statusBar.Text = "Git refresh skipped: No active workspace folder.";
                    return;
                }
                _statusBar.Text = "Refreshing git status...";
                await RefreshGitStatusAsync();
                _statusBar.Text = _gitProvider.LastCommandSucceeded
                    ? "Git status refreshed."
                    : (string.IsNullOrWhiteSpace(_gitProvider.LastError)
                        ? "Git refresh failed."
                        : $"Git refresh failed: {_gitProvider.LastError}");
            }, "GitRefresh");

            BtnGitPull = new Button
            {
                Content = "Pull",
                FontSize = 10,
                Padding = new Thickness(4, 2),
                Background = new SolidColorBrush(Color.Parse("#333333")),
                Foreground = Brushes.White,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            ToolTip.SetTip(BtnGitPull, "Pull from Remote");
            AutomationProperties.SetAutomationId(BtnGitPull, "Git.Pull");
            BtnGitPull.Click += (s, e) => SpanCoderDiagnostics.FireAndForget(async () =>
            {
                if (string.IsNullOrEmpty(_fileTree.RootPath))
                {
                    _statusBar.Text = "Git pull skipped: No active workspace folder.";
                    return;
                }
                _statusBar.Text = "Pulling from remote...";
                await _gitProvider.PullAsync();
                bool ok = _gitProvider.LastCommandSucceeded;
                string? err = _gitProvider.LastError;
                await RefreshGitStatusAsync();
                _statusBar.Text = ok
                    ? "Pulled from remote."
                    : (string.IsNullOrWhiteSpace(err) ? "Pull failed." : $"Pull failed: {err}");
            }, "GitPull");

            BtnGitStageAll = new Button
            {
                Content = "Stage All",
                FontSize = 10,
                Padding = new Thickness(4, 2),
                Background = new SolidColorBrush(Color.Parse("#333333")),
                Foreground = Brushes.White,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            ToolTip.SetTip(BtnGitStageAll, "Stage All Changes");
            AutomationProperties.SetAutomationId(BtnGitStageAll, "Git.StageAll");
            BtnGitStageAll.Click += (s, e) => SpanCoderDiagnostics.FireAndForget(async () =>
            {
                if (string.IsNullOrEmpty(_fileTree.RootPath))
                {
                    _statusBar.Text = "Stage All skipped: No active workspace folder.";
                    return;
                }
                _statusBar.Text = "Staging all files...";
                await _gitProvider.StageAllAsync();
                bool ok = _gitProvider.LastCommandSucceeded;
                string? err = _gitProvider.LastError;
                await RefreshGitStatusAsync();
                _statusBar.Text = ok
                    ? "Staged all files."
                    : (string.IsNullOrWhiteSpace(err) ? "Stage All failed." : $"Stage All failed: {err}");
            }, "GitStageAll");

            BtnGitUnstageAll = new Button
            {
                Content = "Unstage All",
                FontSize = 10,
                Padding = new Thickness(4, 2),
                Background = new SolidColorBrush(Color.Parse("#333333")),
                Foreground = Brushes.White,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            ToolTip.SetTip(BtnGitUnstageAll, "Unstage All Changes");
            AutomationProperties.SetAutomationId(BtnGitUnstageAll, "Git.UnstageAll");
            BtnGitUnstageAll.Click += (s, e) => SpanCoderDiagnostics.FireAndForget(async () =>
            {
                if (string.IsNullOrEmpty(_fileTree.RootPath))
                {
                    _statusBar.Text = "Unstage All skipped: No active workspace folder.";
                    return;
                }
                _statusBar.Text = "Unstaging all files...";
                await _gitProvider.UnstageAllAsync();
                bool ok = _gitProvider.LastCommandSucceeded;
                string? err = _gitProvider.LastError;
                await RefreshGitStatusAsync();
                _statusBar.Text = ok
                    ? "Unstaged all files."
                    : (string.IsNullOrWhiteSpace(err) ? "Unstage All failed." : $"Unstage All failed: {err}");
            }, "GitUnstageAll");

            gitToolbar.Children.Add(BtnGitRefresh);
            gitToolbar.Children.Add(BtnGitPull);
            gitToolbar.Children.Add(BtnGitStageAll);
            gitToolbar.Children.Add(BtnGitUnstageAll);
            
            headerGrid.Children.Add(gitToolbar);
            Grid.SetColumn(gitToolbar, 1);

            gitGrid.Children.Add(headerGrid);
            Grid.SetRow(headerGrid, 0);

            _gitChangesList = new ListBox
            {
                Background = new SolidColorBrush(Color.Parse("#1A1A1A")),
                Foreground = Brushes.LightGray,
                FontSize = 11
            };
            
            _gitChangesList.DoubleTapped += (s, e) =>
            {
                if (_gitChangesList.SelectedItem is GitFileStatus status && !string.IsNullOrEmpty(_fileTree.RootPath))
                {
                    OpenGitDiffPage(status.FilePath);
                }
            };

            _gitChangesList.ItemTemplate = new FuncDataTemplate<GitFileStatus>((status, names) =>
            {
                var panel = new DockPanel { HorizontalAlignment = HorizontalAlignment.Stretch, LastChildFill = true };
                
                IBrush badgeBrush = status.Status switch
                {
                    "A" => Brushes.LightGreen,
                    "D" => Brushes.Red,
                    "U" => Brushes.Gold,
                    _ => Brushes.SkyBlue
                };

                var badge = new Border
                {
                    Background = badgeBrush,
                    CornerRadius = new CornerRadius(2),
                    Padding = new Thickness(4, 1),
                    Margin = new Thickness(4, 0),
                    Child = new TextBlock
                    {
                        Text = status.Status,
                        Foreground = Brushes.Black,
                        FontWeight = FontWeight.Bold,
                        FontSize = 10
                    }
                };
                DockPanel.SetDock(badge, Dock.Right);
                panel.Children.Add(badge);

                var text = new TextBlock
                {
                    Text = status.FilePath,
                    Foreground = status.Staged ? Brushes.LightGreen : Brushes.LightGray,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                };
                panel.Children.Add(text);

                return panel;
            }, true);

            var gitContextMenu = new ContextMenu();

            var menuDiff = new MenuItem { Header = "Open Git Diff" };
            menuDiff.Click += (s, e) =>
            {
                if (_gitChangesList.SelectedItem is GitFileStatus status)
                {
                    OpenGitDiffPage(status.FilePath);
                }
            };
            gitContextMenu.Items.Add(menuDiff);

            var menuStage = new MenuItem { Header = "Stage File" };
            menuStage.Click += (s, e) => SpanCoderDiagnostics.FireAndForget(async () =>
            {
                if (_gitChangesList.SelectedItem is GitFileStatus status)
                {
                    await _gitProvider.StageFileAsync(status.FilePath);
                    await RefreshGitStatusAsync();
                }
            }, "GitStageFile");
            var menuUnstage = new MenuItem { Header = "Unstage File" };
            menuUnstage.Click += (s, e) => SpanCoderDiagnostics.FireAndForget(async () =>
            {
                if (_gitChangesList.SelectedItem is GitFileStatus status)
                {
                    await _gitProvider.UnstageFileAsync(status.FilePath);
                    await RefreshGitStatusAsync();
                }
            }, "GitUnstageFile");
            gitContextMenu.Items.Add(menuStage);
            gitContextMenu.Items.Add(menuUnstage);
            _gitChangesList.ContextMenu = gitContextMenu;

            gitGrid.Children.Add(_gitChangesList);
            Grid.SetRow(_gitChangesList, 1);

            // Commit Section
            var commitPanel = new StackPanel { Orientation = Orientation.Vertical, Spacing = 4 };
            _commitMessageInput = new TextBox
            {
                Watermark = "Commit message...",
                Background = new SolidColorBrush(Color.Parse("#252526")),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.Parse("#3E3E42")),
                Margin = new Thickness(8, 4),
                FontSize = 12
            };
            AutomationProperties.SetAutomationId(_commitMessageInput, "Git.CommitMessage");
            commitPanel.Children.Add(_commitMessageInput);

            var buttonsPanel = new Grid();
            buttonsPanel.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            buttonsPanel.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var btnCommit = new Button
            {
                Content = "Commit",
                Background = new SolidColorBrush(Color.Parse("#0E639C")),
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(8, 2, 4, 4),
                Height = 28
            };
            AutomationProperties.SetAutomationId(btnCommit, "Git.Commit");
            btnCommit.Click += (s, e) => SpanCoderDiagnostics.FireAndForget(async () =>
            {
                string msg = _commitMessageInput.Text ?? "";
                if (string.IsNullOrWhiteSpace(msg))
                {
                    _statusBar.Text = "Please enter a commit message before committing.";
                    return;
                }
                if (string.IsNullOrEmpty(_fileTree.RootPath))
                {
                    _statusBar.Text = "Commit skipped: No active workspace folder.";
                    return;
                }
                _statusBar.Text = "Committing changes...";
                await _gitProvider.CommitAsync(msg);
                bool ok = _gitProvider.LastCommandSucceeded;
                string? err = _gitProvider.LastError;
                if (ok)
                {
                    _commitMessageInput.Text = "";
                }
                await RefreshGitStatusAsync();
                _statusBar.Text = ok
                    ? "Committed changes."
                    : (string.IsNullOrWhiteSpace(err) ? "Commit failed." : $"Commit failed: {err}");
            }, "GitCommit");
            buttonsPanel.Children.Add(btnCommit);
            Grid.SetColumn(btnCommit, 0);

            var btnPush = new Button
            {
                Content = "Push",
                Background = new SolidColorBrush(Color.Parse("#333333")),
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(4, 2, 8, 4),
                Height = 28
            };
            AutomationProperties.SetAutomationId(btnPush, "Git.Push");
            btnPush.Click += (s, e) => SpanCoderDiagnostics.FireAndForget(async () =>
            {
                if (string.IsNullOrEmpty(_fileTree.RootPath))
                {
                    _statusBar.Text = "Push skipped: No active workspace folder.";
                    return;
                }
                _statusBar.Text = "Pushing changes...";
                await _gitProvider.PushAsync();
                bool ok = _gitProvider.LastCommandSucceeded;
                string? err = _gitProvider.LastError;
                await RefreshGitStatusAsync();
                _statusBar.Text = ok
                    ? "Pushed changes to remote."
                    : (string.IsNullOrWhiteSpace(err) ? "Push failed." : $"Push failed: {err}");
            }, "GitPush");
            buttonsPanel.Children.Add(btnPush);
            Grid.SetColumn(btnPush, 1);

            commitPanel.Children.Add(buttonsPanel);
            gitGrid.Children.Add(commitPanel);
            Grid.SetRow(commitPanel, 2);

            var gitTabHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2) };
            gitTabHeader.Children.Add(new Avalonia.Controls.Shapes.Path
            {
                Width = 14,
                Height = 14,
                Data = StreamGeometry.Parse("M12,2 C6.48,2 2,6.48 2,12 C2,15.62 3.9,18.8 6.75,20.6 L6.75,20.65 L6.75,22 C6.75,22.55 7.2,23 7.75,23 C8.3,23 8.75,22.55 8.75,22 L8.75,20.25 L9,20 C10,19.3 11,19 12,19 C13,19 14,19.3 15,20 L15.25,20.25 L15.25,22 C15.25,22.55 15.7,23 16.25,23 C16.8,23 17.25,22.55 17.25,22 L17.25,20.65 C20.1,18.8 22,15.62 22,12 C22,6.48 17.52,2 12,2 Z"),
                Fill = new SolidColorBrush(Color.Parse("#F05032")),
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            gitTabHeader.Children.Add(new TextBlock { Text = "Source Control", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });

            var gitTab = new TabItem
            {
                Header = gitTabHeader,
                Content = gitGrid
            };
            _sidebarTabControl.Items.Add(gitTab);

            // 2.1.5. Debug Tab Layout
            var debugGrid = new Grid();
            debugGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Variables header
            debugGrid.RowDefinitions.Add(new RowDefinition(new GridLength(1.0, GridUnitType.Star))); // Variables ListBox
            debugGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Call Stack header
            debugGrid.RowDefinitions.Add(new RowDefinition(new GridLength(1.0, GridUnitType.Star))); // Call Stack ListBox
            debugGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Breakpoints header
            debugGrid.RowDefinitions.Add(new RowDefinition(new GridLength(0.8, GridUnitType.Star))); // Breakpoints ListBox

            var varHeader = new TextBlock { Text = "VARIABLES", Foreground = Brushes.DarkGray, FontSize = 11, Padding = new Thickness(10, 8, 10, 4), FontWeight = FontWeight.Bold };
            debugGrid.Children.Add(varHeader);
            Grid.SetRow(varHeader, 0);

            _debugVariablesList = new ListBox
            {
                Background = new SolidColorBrush(Color.Parse("#1A1A1A")),
                Foreground = Brushes.LightGray,
                FontSize = 11
            };
            debugGrid.Children.Add(_debugVariablesList);
            Grid.SetRow(_debugVariablesList, 1);

            var stackHeader = new TextBlock { Text = "CALL STACK", Foreground = Brushes.DarkGray, FontSize = 11, Padding = new Thickness(10, 8, 10, 4), FontWeight = FontWeight.Bold };
            debugGrid.Children.Add(stackHeader);
            Grid.SetRow(stackHeader, 2);

            _debugCallStackList = new ListBox
            {
                Background = new SolidColorBrush(Color.Parse("#1A1A1A")),
                Foreground = Brushes.LightGray,
                FontSize = 11
            };
            _debugCallStackList.DoubleTapped += OnCallStackDoubleTapped;
            debugGrid.Children.Add(_debugCallStackList);
            Grid.SetRow(_debugCallStackList, 3);

            var bpHeader = new TextBlock { Text = "BREAKPOINTS", Foreground = Brushes.DarkGray, FontSize = 11, Padding = new Thickness(10, 8, 10, 4), FontWeight = FontWeight.Bold };
            debugGrid.Children.Add(bpHeader);
            Grid.SetRow(bpHeader, 4);

            _debugBreakpointsList = new ListBox
            {
                Background = new SolidColorBrush(Color.Parse("#1A1A1A")),
                Foreground = Brushes.LightGray,
                FontSize = 11
            };
            debugGrid.Children.Add(_debugBreakpointsList);
            Grid.SetRow(_debugBreakpointsList, 5);

            var debugTabHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2) };
            debugTabHeader.Children.Add(new Avalonia.Controls.Shapes.Path
            {
                Width = 14,
                Height = 14,
                Data = StreamGeometry.Parse("M19,8 H16.24 A6,6 0 0,0 12,5 A6,6 0 0,0 7.76,8 H5 A1,1 0 0,0 5,10 H7.12 A6,6 0 0,0 7,12 A6,6 0 0,0 7.12,14 H5 A1,1 0 0,0 5,16 H7.76 A6,6 0 0,0 12,19 A6,6 0 0,0 16.24,16 H19 A1,1 0 0,0 19,14 H16.88 A6,6 0 0,0 17,12 A6,6 0 0,0 16.88,10 H19 A1,1 0 0,0 19,8 Z"),
                Fill = new SolidColorBrush(Color.Parse("#75B943")),
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            debugTabHeader.Children.Add(new TextBlock { Text = "Debug", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });

            _debugTab = new TabItem
            {
                Header = debugTabHeader,
                Content = debugGrid
            };
            _sidebarTabControl.Items.Add(_debugTab);

            // 2.1.6. Extensions Tab Layout
            var extGrid = new Grid();
            extGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Search
            extGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star)); // ListBox

            var extSearchBox = new TextBox
            {
                Watermark = "Search extensions...",
                Background = new SolidColorBrush(Color.Parse("#252526")),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.Parse("#3E3E42")),
                Margin = new Thickness(8, 4),
                FontSize = 12
            };
            extGrid.Children.Add(extSearchBox);
            Grid.SetRow(extSearchBox, 0);

            var extListBox = new ListBox
            {
                Background = new SolidColorBrush(Color.Parse("#1A1A1A")),
                Foreground = Brushes.LightGray,
                FontSize = 11,
                Margin = new Thickness(0, 4)
            };
            extGrid.Children.Add(extListBox);
            Grid.SetRow(extListBox, 1);

            _marketplaceExtensions = new List<MarketplaceExtension>
            {
                new MarketplaceExtension
                {
                    Id = "prettier-extension",
                    Name = "Prettier Formatter",
                    Description = "Opinionated code formatter for JS, JSON, and CSS.",
                    IsInstalled = false,
                    ManifestJson = @"{
                      ""id"": ""prettier-extension"",
                      ""displayName"": ""Prettier Formatter Extension"",
                      ""version"": ""1.0.0"",
                      ""entryPoint"": ""SpanCoder.Extensions.Prettier.dll"",
                      ""formatters"": [
                        "".js"",
                        "".json"",
                        "".css""
                      ],
                      ""commands"": [
                        {
                          ""id"": ""prettier.format"",
                          ""displayName"": ""Format Document with Prettier"",
                          ""category"": ""Format""
                        }
                      ],
                      ""toolbarItems"": [
                        {
                          ""commandId"": ""prettier.format"",
                          ""displayName"": ""Format"",
                          ""orderPriority"": 220
                        }
                      ],
                      ""settings"": [
                        {
                          ""id"": ""prettier-extension.prettierPath"",
                          ""displayName"": ""Prettier CLI Path"",
                          ""type"": ""string"",
                          ""defaultValue"": """"
                        }
                      ]
                    }"
                },
                new MarketplaceExtension
                {
                    Id = "languages-extension",
                    Name = "Core Languages Support",
                    Description = "Syntax highlighting and tools for Python, C++, Rust, and Go.",
                    IsInstalled = false,
                    ManifestJson = @"{
                      ""id"": ""languages-extension"",
                      ""displayName"": ""Core Languages Extension Support"",
                      ""version"": ""1.0.0"",
                      ""entryPoint"": ""SpanCoder.Extensions.Languages.dll"",
                      ""languages"": [
                        {
                          ""extension"": "".py"",
                          ""lineComment"": ""#"",
                          ""keywords"": [
                            ""and"", ""as"", ""assert"", ""async"", ""await"", ""break"", ""class"", ""continue"", ""def"",
                            ""del"", ""elif"", ""else"", ""except"", ""False"", ""finally"", ""for"", ""from"", ""global"",
                            ""if"", ""import"", ""in"", ""is"", ""lambda"", ""None"", ""nonlocal"", ""not"", ""or"", ""pass"",
                            ""raise"", ""return"", ""True"", ""try"", ""while"", ""with"", ""yield""
                          ],
                          ""types"": [
                            ""int"", ""float"", ""complex"", ""str"", ""bytes"", ""bytearray"", ""list"", ""tuple"", ""range"",
                            ""dict"", ""set"", ""frozenset"", ""bool"", ""memoryview"", ""object""
                          ]
                        },
                        {
                          ""extension"": "".cpp"",
                          ""lineComment"": ""//"",
                          ""blockCommentStart"": ""/*"",
                          ""blockCommentEnd"": ""*/"",
                          ""keywords"": [
                            ""alignas"", ""alignof"", ""asm"", ""auto"", ""break"", ""case"", ""catch"", ""class"", ""concept"", ""const"", ""consteval"", ""constexpr"", ""constinit"", ""continue"", ""co_await"", ""co_return"", ""co_yield"", ""decltype"", ""default"", ""delete"", ""do"", ""else"", ""enum"", ""explicit"", ""export"", ""extern"", ""false"", ""for"", ""friend"", ""goto"", ""if"", ""inline"", ""mutable"", ""namespace"", ""new"", ""noexcept"", ""nullptr"", ""operator"", ""private"", ""protected"", ""public"", ""register"", ""reinterpret_cast"", ""requires"", ""return"", ""sizeof"", ""static"", ""static_assert"", ""static_cast"", ""struct"", ""switch"", ""template"", ""this"", ""thread_local"", ""throw"", ""true"", ""try"", ""typedef"", ""typeid"", ""typename"", ""union"", ""using"", ""virtual"", ""volatile"", ""while""
                          ],
                          ""types"": [
                            ""bool"", ""char"", ""char8_t"", ""char16_t"", ""char32_t"", ""double"", ""float"", ""int"", ""long"", ""short"", ""signed"", ""unsigned"", ""void"", ""wchar_t"", ""size_t"", ""std""
                          ]
                        },
                        {
                          ""extension"": "".rs"",
                          ""lineComment"": ""//"",
                          ""blockCommentStart"": ""/*"",
                          ""blockCommentEnd"": ""*/"",
                          ""keywords"": [
                            ""as"", ""async"", ""await"", ""break"", ""const"", ""continue"", ""crate"", ""dyn"", ""else"",
                            ""enum"", ""extern"", ""false"", ""fn"", ""for"", ""if"", ""impl"", ""in"", ""let"", ""loop"",
                            ""match"", ""mod"", ""move"", ""mut"", ""pub"", ""ref"", ""return"", ""self"", ""Self"", ""static"",
                            ""struct"", ""super"", ""trait"", ""true"", ""type"", ""union"", ""unsafe"", ""use"", ""where"",
                            ""while""
                          ],
                          ""types"": [
                            ""i8"", ""i16"", ""i32"", ""i64"", ""i128"", ""isize"", ""u8"", ""u16"", ""u32"", ""u64"", ""u128"", ""usize"",
                            ""f32"", ""f64"", ""char"", ""bool"", ""str"", ""Option"", ""Result"", ""String"", ""Vec""
                          ]
                        },
                        {
                          ""extension"": "".go"",
                          ""lineComment"": ""//"",
                          ""blockCommentStart"": ""/*"",
                          ""blockCommentEnd"": ""*/"",
                          ""keywords"": [
                            ""break"", ""default"", ""func"", ""interface"", ""select"", ""case"", ""defer"", ""go"",
                            ""map"", ""struct"", ""chan"", ""else"", ""goto"", ""package"", ""switch"", ""const"",
                            ""fallthrough"", ""if"", ""range"", ""type"", ""continue"", ""for"", ""import"", ""return"",
                            ""var""
                          ],
                          ""types"": [
                            ""bool"", ""string"", ""int"", ""int8"", ""int16"", ""int32"", ""int64"", ""uint"", ""uint8"",
                            ""uint16"", ""uint32"", ""uint64"", ""uintptr"", ""byte"", ""rune"", ""float32"", ""float64"",
                            ""complex64"", ""complex128"", ""error""
                          ]
                        }
                      ],
                      ""commands"": [
                        {
                          ""id"": ""languages.cargoBuild"",
                          ""displayName"": ""Cargo Build"",
                          ""category"": ""Languages""
                        }
                      ],
                      ""toolbarItems"": [
                        {
                          ""commandId"": ""languages.cargoBuild"",
                          ""displayName"": ""Cargo Build"",
                          ""orderPriority"": 210
                        }
                      ],
                      ""settings"": [
                        {
                          ""id"": ""languages-extension.enableFormatting"",
                          ""displayName"": ""Enable Languages Formatting"",
                          ""type"": ""boolean"",
                          ""defaultValue"": ""true""
                        }
                      ],
                      ""statusBarItems"": [
                        {
                          ""id"": ""languages-status"",
                          ""text"": ""Py/Cargo: Idle"",
                          ""tooltip"": ""Languages extension is ready"",
                          ""alignment"": 1,
                          ""orderPriority"": 200
                        }
                      ]
                    }"
                },
                new MarketplaceExtension
                {
                    Id = "html-preview",
                    Name = "HTML Previewer",
                    Description = "Live preview for HTML files.",
                    ManifestJson = @"{
                      ""id"": ""html-preview"",
                      ""commands"": [
                        {
                          ""id"": ""html-preview.show"",
                          ""displayName"": ""Show HTML Preview"",
                          ""category"": ""View"",
                          ""defaultShortcut"": ""Ctrl+Shift+V""
                        }
                      ],
                      ""menuItems"": [
                        {
                          ""commandId"": ""html-preview.show"",
                          ""menuPath"": ""View/Show HTML Preview"",
                          ""orderPriority"": 50
                        }
                      ],
                      ""panels"": [
                        {
                          ""id"": ""html-preview-panel"",
                          ""title"": ""HTML Preview""
                        }
                      ],
                      ""toolbarItems"": [
                        {
                          ""commandId"": ""html-preview.show"",
                          ""displayName"": ""HTML Preview"",
                          ""orderPriority"": 200
                        }
                      ]
                    }"
                }
            };
            // Dynamically set IsInstalled on startup based on folder presence
            foreach (var item in _marketplaceExtensions)
            {
                var pluginsDir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "plugins", item.Id);
                if (System.IO.Directory.Exists(pluginsDir))
                {
                    item.IsInstalled = true;
                }
            }

            void RefreshExtensionsList()
            {
                string query = extSearchBox.Text ?? "";
                var filtered = _marketplaceExtensions
                    .Where(x => x.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                x.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                extListBox.ItemsSource = filtered;
            }

            _refreshExtensionsListAction = RefreshExtensionsList;

            extSearchBox.KeyUp += (s, e) => RefreshExtensionsList();

            extListBox.ItemTemplate = new FuncDataTemplate<MarketplaceExtension>((item, names) =>
            {
                var itemPanel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(6, 4) };
                
                var titleText = new TextBlock { Text = item.Name, Foreground = Brushes.White, FontWeight = FontWeight.Bold, FontSize = 12 };
                var descText = new TextBlock { Text = item.Description, Foreground = Brushes.Gray, FontSize = 10, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 4) };
                
                var btnAction = new Button
                {
                    Content = item.IsInstalled ? "Uninstall" : "Install",
                    Background = item.IsInstalled ? new SolidColorBrush(Color.Parse("#444444")) : new SolidColorBrush(Color.Parse("#0E639C")),
                    Foreground = Brushes.White,
                    FontSize = 10,
                    Padding = new Thickness(8, 2),
                    Height = 22,
                    HorizontalAlignment = HorizontalAlignment.Left
                };

                btnAction.Click += (s, e) =>
                {
                    var pluginsDir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "plugins", item.Id);
                    bool hasRealPlugin = System.IO.Directory.Exists(pluginsDir);

                    if (item.IsInstalled)
                    {
                        if (hasRealPlugin)
                        {
                            if (_extensionManager != null)
                            {
                                _extensionManager.UninstallPlugin(item.Id);
                            }
                            else
                            {
                                UnregisterExtensionUI(item.Id);
                            }
                        }
                        else
                        {
                            StopMockExtension(item.Id);
                            UnregisterExtensionUI(item.Id);
                        }
                        item.IsInstalled = false;
                    }
                    else
                    {
                        if (hasRealPlugin && _extensionManager != null)
                        {
                            _extensionManager.InstallAndLaunchPlugin(pluginsDir);
                            item.IsInstalled = true;
                        }
                        else
                        {
                            StartMockExtension(item.Id, item.ManifestJson);
                            item.IsInstalled = true;
                        }
                    }
                    RefreshExtensionsList();
                };

                itemPanel.Children.Add(titleText);
                itemPanel.Children.Add(descText);
                itemPanel.Children.Add(btnAction);

                return itemPanel;
            }, true);

            extListBox.SelectionChanged += (s, e) =>
            {
                if (extListBox.SelectedItem is MarketplaceExtension selected)
                {
                    OpenExtensionDetailsPage(selected);
                    extListBox.SelectedItem = null;
                }
            };

            var extTabHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2) };
            extTabHeader.Children.Add(new Avalonia.Controls.Shapes.Path
            {
                Width = 14,
                Height = 14,
                Data = StreamGeometry.Parse("M20.5,11 H19 V9 C19,7.9 18.1,7 17,7 H15 V5.5 C15,4.12 13.88,3 12.5,3 C11.12,3 10,4.12 10,5.5 V7 H8 C6.9,7 6,7.9 6,9 V11 H4.5 C3.12,11 2,12.12 2,13.5 C2,14.88 3.12,16 4.5,16 H6 V18 C6,19.1 6.9,20 8,20 H10 V21.5 C10,22.88 11.12,24 12.5,24 C13.88,24 15,22.88 15,21.5 V20 H17 C18.1,20 19,19.1 19,18 V16 H20.5 C21.88,16 23,14.88 23,13.5 C23,12.12 21.88,11 20.5,11 Z"),
                Fill = new SolidColorBrush(Color.Parse("#D8A0DF")),
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            extTabHeader.Children.Add(new TextBlock { Text = "Extensions", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });

            var extTab = new TabItem
            {
                Header = extTabHeader,
                Content = extGrid
            };
            _sidebarTabControl.Items.Add(extTab);

            // AI Chat Tab Layout
            _aiChatPanel = new AiChatPanel();
            var aiTabHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2) };
            aiTabHeader.Children.Add(new Avalonia.Controls.Shapes.Path
            {
                Width = 14,
                Height = 14,
                Data = StreamGeometry.Parse("M20,2 H4 C2.9,2 2,2.9 2,4 V22 L6,18 H20 C21.1,18 22,17.1 22,16 V4 C22,2.9 21.1,2 20,2 Z M18,14 H6 V12 H18 V14 Z M18,10 H6 V8 H18 V10 Z"),
                Fill = new SolidColorBrush(Color.Parse("#4EC9B0")),
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            aiTabHeader.Children.Add(new TextBlock { Text = "AI Chat", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });

            var aiTab = new TabItem
            {
                Header = aiTabHeader,
                Content = _aiChatPanel
            };
            _sidebarTabControl.Items.Add(aiTab);

            RefreshExtensionsList();

            // Column 0: Activity Bar
            workspaceGrid.Children.Add(_activityBarPanel);
            Grid.SetColumn(_activityBarPanel, 0);

            // Column 1: Sidebar TabControl
            workspaceGrid.Children.Add(_sidebarTabControl);
            Grid.SetColumn(_sidebarTabControl, 1);

            SetupActivityBar();
            _sidebarTabControl.SelectionChanged += (s, e) =>
            {
                UpdateActivityBarSelection(_sidebarTabControl.SelectedIndex);
            };

            // 2.2. Grid Splitter
            _sidebarSplitter = new GridSplitter
            {
                Width = 4,
                Background = new SolidColorBrush(Color.Parse("#2D2D2D")),
                ResizeDirection = GridResizeDirection.Columns
            };
            workspaceGrid.Children.Add(_sidebarSplitter);
            Grid.SetColumn(_sidebarSplitter, 2);

            // 2.3. Editor Pane (Tabs + Editor Canvas Container)
            _editorPaneGrid = new Grid();
            _editorPaneGrid.RowDefinitions.Add(new RowDefinition(GridLength.Star)); // Row 0: Editor Split Container
            _editorPaneGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Row 1: Bottom Splitter
            _editorPaneGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(180, GridUnitType.Pixel) }); // Row 2: Bottom Panel

            _editorSplitContainer = new Grid();
            _editorPaneGrid.Children.Add(_editorSplitContainer);
            Grid.SetRow(_editorSplitContainer, 0);

            // Initial Editor Pane
            var initialPane = new EditorPane(this);
            _editorPanes.Add(initialPane);
            _activePane = initialPane;
            initialPane.Border.BorderBrush = new SolidColorBrush(Color.Parse("#007ACC"));

            _editorSplitContainer.Children.Add(initialPane);
            Grid.SetRow(initialPane, 0);
            Grid.SetColumn(initialPane, 0);

            // Autocomplete Overlay
            _autocompleteList = new ListBox
            {
                Background = new SolidColorBrush(Color.Parse("#252526")),
                Foreground = Brushes.LightGray,
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.Parse("#3E3E42")),
                MaxHeight = 150,
                Width = 250,
                Focusable = false
            };

            _autocompleteList.ItemTemplate = new FuncDataTemplate<AutocompleteItem>((item, names) =>
            {
                var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 2) };
                var labelText = new TextBlock { Text = item.Label, Foreground = Brushes.White, FontWeight = FontWeight.Bold, FontSize = 12 };
                var detailText = new TextBlock { Text = $"  {item.Detail}", Foreground = Brushes.Gray, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
                panel.Children.Add(labelText);
                panel.Children.Add(detailText);
                return panel;
            }, true);

            _autocompleteBorder = new Border
            {
                Child = _autocompleteList,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsVisible = false,
                ZIndex = 100
            };

            initialPane.EditorGrid.Children.Add(_autocompleteBorder);
            Grid.SetRow(_autocompleteBorder, 0);
            Grid.SetColumn(_autocompleteBorder, 0);

            // Hover Tooltip Overlay
            _hoverText = new TextBlock
            {
                Foreground = Brushes.White,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };

            _hoverBorder = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#2D2D30")),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.Parse("#434346")),
                Padding = new Thickness(6, 4),
                CornerRadius = new CornerRadius(3),
                Child = _hoverText,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsVisible = false,
                MaxWidth = 300,
                ZIndex = 101
            };

            initialPane.EditorGrid.Children.Add(_hoverBorder);
            Grid.SetRow(_hoverBorder, 0);
            Grid.SetColumn(_hoverBorder, 0);

            // Floating Debug Toolbar Overlay
            var debugToolbarPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(4)
            };

            var btnContinue = CreateDebugToolbarButton("|> Continue", "Debug.Start", Brushes.Green);
            var btnStepOver = CreateDebugToolbarButton("Step Over", "Debug.StepOver", Brushes.LightBlue);
            var btnStepInto = CreateDebugToolbarButton("Step Into", "Debug.StepInto", Brushes.LightGreen);
            var btnStepOut = CreateDebugToolbarButton("Step Out", "Debug.StepOut", Brushes.LightYellow);
            var btnStop = CreateDebugToolbarButton("Stop", "Debug.Stop", Brushes.Red);

            debugToolbarPanel.Children.Add(btnContinue);
            debugToolbarPanel.Children.Add(btnStepOver);
            debugToolbarPanel.Children.Add(btnStepInto);
            debugToolbarPanel.Children.Add(btnStepOut);
            debugToolbarPanel.Children.Add(btnStop);

            _debugToolbar = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#2D2D30")),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.Parse("#434346")),
                Padding = new Thickness(6, 4),
                CornerRadius = new CornerRadius(3),
                Child = debugToolbarPanel,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 10, 20, 0), // Anchored top-right of canvas
                IsVisible = false,
                ZIndex = 102
            };

            initialPane.EditorGrid.Children.Add(_debugToolbar);
            Grid.SetRow(_debugToolbar, 0);
            Grid.SetColumn(_debugToolbar, 0);

            // Row 1: Bottom Splitter
            _bottomSplitter = new GridSplitter
            {
                Height = 4,
                Background = new SolidColorBrush(Color.Parse("#2D2D2D")),
                ResizeDirection = GridResizeDirection.Rows,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            _editorPaneGrid.Children.Add(_bottomSplitter);
            Grid.SetRow(_bottomSplitter, 1);

            // Row 3: Bottom Panel TabControl
            _bottomTabControl = new TabControl
            {
                Background = new SolidColorBrush(Color.Parse("#1E1E1E")),
                TabStripPlacement = Dock.Top
            };
            AutomationProperties.SetAutomationId(_bottomTabControl, "Shell.BottomTabs");

            var terminalTabHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2) };
            terminalTabHeader.Children.Add(new Avalonia.Controls.Shapes.Path
            {
                Width = 12,
                Height = 12,
                Data = StreamGeometry.Parse("M20,19 V17 H4 V19 H20 Z M4.5,14 L8.5,10 L4.5,6 L6,5 L11,10 L6,15 L4.5,14 Z"),
                Fill = new SolidColorBrush(Color.Parse("#CCCCCC")),
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            terminalTabHeader.Children.Add(new TextBlock { Text = "Terminal", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });

            _terminalControl = new TerminalControl();
            var terminalTab = new TabItem { Header = terminalTabHeader, Content = _terminalControl };
            _bottomTabControl.Items.Add(terminalTab);

            // Output Tab
            var outputTabHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2) };
            outputTabHeader.Children.Add(new Avalonia.Controls.Shapes.Path
            {
                Width = 12,
                Height = 12,
                Data = StreamGeometry.Parse("M14,2 H6 C4.9,2 4,2.9 4,4 V20 C4,21.1 4.9,22 6,22 H18 C19.1,22 20,21.1 20,20 V8 L14,2 Z M16,18 H8 V16 H16 V18 Z M16,14 H8 V12 H16 V14 Z M13,9 V3.5 L18.5,9 H13 Z"),
                Fill = new SolidColorBrush(Color.Parse("#29B6F6")),
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            outputTabHeader.Children.Add(new TextBlock { Text = "Output", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });

            _outputControl = new OutputControl();
            var outputTab = new TabItem { Header = outputTabHeader, Content = _outputControl };
            _bottomTabControl.Items.Add(outputTab);

            var perfTabHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2) };
            perfTabHeader.Children.Add(new Avalonia.Controls.Shapes.Path
            {
                Width = 12,
                Height = 12,
                Data = StreamGeometry.Parse("M19,3 H5 C3.9,3 3,3.9 3,5 V19 C3,20.1 3.9,21 5,21 H19 C20.1,21 21,20.1 21,19 V5 C21,3.9 20.1,3 19,3 Z M9,17 H7 V10 H9 V17 Z M13,17 H11 V7 H13 V17 Z M17,17 H15 V12 H17 V17 Z"),
                Fill = new SolidColorBrush(Color.Parse("#00E676")),
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            perfTabHeader.Children.Add(new TextBlock { Text = "Performance", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });

            var perfControl = new PerformanceGraphsControl();
            var perfTab = new TabItem { Header = perfTabHeader, Content = perfControl };
            _bottomTabControl.Items.Add(perfTab);

            // Serial REPL Tab
            var serialTabHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2) };
            serialTabHeader.Children.Add(new Avalonia.Controls.Shapes.Path
            {
                Width = 12,
                Height = 12,
                Data = StreamGeometry.Parse("M9,9 H11 V11 H9 V9 Z M13,9 H15 V11 H13 V9 Z M17,9 H19 V11 H17 V9 Z M9,13 H11 V15 H9 V13 Z M13,13 H15 V15 H13 V13 Z M17,13 H19 V15 H17 V13 Z M21,5 H3 V19 H21 V5 Z M19,17 H5 V7 H19 V17 Z"),
                Fill = new SolidColorBrush(Color.Parse("#FFB74D")),
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            serialTabHeader.Children.Add(new TextBlock { Text = "Serial REPL", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });

            var serialControl = new SerialReplControl();
            var serialTab = new TabItem { Header = serialTabHeader, Content = serialControl };
            _bottomTabControl.Items.Add(serialTab);

            // Find Results Tab
            _findResultsPanel = new FindResultsPanel(this);
            var findResultsTabHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2) };
            findResultsTabHeader.Children.Add(new Avalonia.Controls.Shapes.Path
            {
                Width = 12,
                Height = 12,
                Data = StreamGeometry.Parse("M15.5,14 L14.71,14 L14.43,13.72 C15.41,12.59 16,11.11 16,9.5 C16,5.91 13.09,3 9.5,3 C5.91,3 3,5.91 3,9.5 C3,13.09 5.91,16 9.5,16 C11.11,16 12.59,15.41 13.72,14.43 L14,14.71 L14,15.5 L19,20.5 L20.5,19 L15.5,14 Z"),
                Fill = new SolidColorBrush(Color.Parse("#81D4FA")),
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            findResultsTabHeader.Children.Add(new TextBlock { Text = "Find Results", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });

            _findResultsTab = new TabItem { Header = findResultsTabHeader, Content = _findResultsPanel };
            _bottomTabControl.Items.Add(_findResultsTab);

            _editorPaneGrid.Children.Add(_bottomTabControl);
            Grid.SetRow(_bottomTabControl, 2);

            // Capture default workspace synchronously, then defer PTY startup and workspace file enumeration off the UI critical path
            _terminalPty = new PtyHost();
            string defaultWorkspace = Environment.GetEnvironmentVariable("SPANCODER_DEFAULT_WORKSPACE") ?? Environment.CurrentDirectory;
            string workingDir = Directory.Exists(defaultWorkspace) ? defaultWorkspace : "C:\\";

            string shellPath = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "powershell.exe" : "/bin/bash";
            string[] shellArgs = Array.Empty<string>();
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                if (shellPath.Contains("powershell", StringComparison.OrdinalIgnoreCase))
                {
                    shellArgs = new[] { "-NoExit", "-Command", "$OutputEncoding = [System.Text.Encoding]::UTF8; [Console]::InputEncoding = [Console]::OutputEncoding = [System.Text.Encoding]::UTF8;" };
                }
                else if (shellPath.Contains("cmd.exe", StringComparison.OrdinalIgnoreCase))
                {
                    shellArgs = new[] { "/K", "chcp 65001" };
                }
            }

            _ = Task.Run(() =>
            {
                if (_isWindowClosed) return;
                if (_terminalPty.Start(shellPath, shellArgs, workingDir, 80, 24))
                {
                    if (_isWindowClosed)
                    {
                        _terminalPty.Dispose();
                        return;
                    }
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_isWindowClosed)
                        {
                            _terminalPty.Dispose();
                            return;
                        }
                        _terminalControl?.BindPty(_terminalPty);
                    });
                }
            });

            workspaceGrid.Children.Add(_editorPaneGrid);
            Grid.SetColumn(_editorPaneGrid, 3);

            mainGrid.Children.Add(workspaceGrid);
            Grid.SetRow(workspaceGrid, 2);

            // 3. Status Bar Container
            _statusBarGrid = new Grid
            {
                Background = new SolidColorBrush(Color.Parse("#1A1A1A")),
                Height = 22
            };
            AutomationProperties.SetAutomationId(_statusBarGrid, "Shell.StatusBar");
            _statusBarGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star)); // Left status text
            _statusBarGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // Encoding & Language blocks
            _statusBarGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); // Right extension controls

            _leftStatusBarPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            _gitBranchStatusText = new TextBlock
            {
                Text = "Git: -",
                Foreground = Brushes.White,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(_gitBranchStatusText, "StatusBar.GitBranch");

            _gitBranchStatusBlock = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(10, 0),
                Height = 22,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = _gitBranchStatusText
            };

            _gitBranchStatusBlock.PointerEntered += (s, e) =>
            {
                _gitBranchStatusBlock.Background = new SolidColorBrush(Color.Parse("#2D2D2D"));
            };
            _gitBranchStatusBlock.PointerExited += (s, e) =>
            {
                _gitBranchStatusBlock.Background = Brushes.Transparent;
            };

            _gitBranchStatusBlock.PointerPressed += (s, e) =>
            {
                e.Handled = true;
                SpanCoderDiagnostics.FireAndForget(OpenBranchSwitcherPaletteAsync(), nameof(OpenBranchSwitcherPaletteAsync));
            };

            _leftStatusBarPanel.Children.Add(_gitBranchStatusBlock);

            var barSeparator = new TextBlock
            {
                Text = "|",
                Foreground = Brushes.DarkGray,
                Margin = new Thickness(4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 11
            };
            _leftStatusBarPanel.Children.Add(barSeparator);

            _statusBar = new TextBlock
            {
                Foreground = Brushes.DarkGray,
                Padding = new Thickness(8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 11
            };
            AutomationProperties.SetAutomationId(_statusBar, "StatusBar.MainText");
            _statusBar.PropertyChanged += (s, e) =>
            {
                if (e.Property == TextBlock.TextProperty)
                {
                    UpdateEncodingAndLanguageStatus();
                }
            };
            _leftStatusBarPanel.Children.Add(_statusBar);

            _statusBarGrid.Children.Add(_leftStatusBarPanel);
            Grid.SetColumn(_leftStatusBarPanel, 0);

            _encodingStatusText = new TextBlock
            {
                Text = "UTF-8",
                Foreground = Brushes.DarkGray,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0)
            };
            AutomationProperties.SetAutomationId(_encodingStatusText, "StatusBar.Encoding");

            _languageStatusText = new TextBlock
            {
                Text = "Plain Text",
                Foreground = Brushes.DarkGray,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0)
            };
            AutomationProperties.SetAutomationId(_languageStatusText, "StatusBar.Language");

            var metadataSep = new TextBlock
            {
                Text = "|",
                Foreground = Brushes.DarkGray,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };

            var metadataGrid = new Grid
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 8, 0)
            };
            metadataGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            metadataGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            metadataGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            metadataGrid.Children.Add(_encodingStatusText);
            Grid.SetColumn(_encodingStatusText, 0);
            metadataGrid.Children.Add(metadataSep);
            Grid.SetColumn(metadataSep, 1);
            metadataGrid.Children.Add(_languageStatusText);
            Grid.SetColumn(_languageStatusText, 2);

            _statusBarGrid.Children.Add(metadataGrid);
            Grid.SetColumn(metadataGrid, 1);

            _statusBarExtensionPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _statusBarGrid.Children.Add(_statusBarExtensionPanel);
            Grid.SetColumn(_statusBarExtensionPanel, 2);

            mainGrid.Children.Add(_statusBarGrid);
            Grid.SetRow(_statusBarGrid, 3);

            // 4. Command Palette Overlay
            _commandPalette = new CommandPalette(this);
            mainGrid.Children.Add(_commandPalette);
            Grid.SetRow(_commandPalette, 0);
            Grid.SetRowSpan(_commandPalette, 4);

            Content = mainGrid;

            // Wire initial canvas events
            WireCanvasEvents(initialPane);

            this.LayoutUpdated += (s, e) => UpdateScrollbars();

            // Defer workspace *.slnx/*.sln enumeration off the synchronous UI thread
            if (Directory.Exists(defaultWorkspace))
            {
                _ = Task.Run(() =>
                {
                    if (_isWindowClosed) return;
                    string? resolvedRoot = null;
                    try
                    {
                        string? solutionFile = Directory.EnumerateFiles(defaultWorkspace, "*.slnx").FirstOrDefault()
                            ?? Directory.EnumerateFiles(defaultWorkspace, "*.sln").FirstOrDefault();
                        resolvedRoot = solutionFile ?? defaultWorkspace;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        resolvedRoot = defaultWorkspace;
                    }

                    if (_isWindowClosed || resolvedRoot == null) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_isWindowClosed && _fileTree.RootPath == null)
                        {
                            _fileTree.SetRootPath(resolvedRoot);
                        }
                    });
                });
            }

            // Register key bindings for all core commands
            RebuildKeyBindings();
            _keybindingsChangedHandler = () =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(RebuildKeyBindings);
            };
            KeybindingsManager.KeybindingsChanged += _keybindingsChangedHandler;
            this.Closed += (_, _) => HelpWindow.CloseActiveHelpWindow();

            // Apply and observe workbench settings
            _statusBarGrid.IsVisible = !string.Equals(SettingsManager.Get("workbench.statusBarVisible"), "false", StringComparison.OrdinalIgnoreCase);
            ApplyWorkbenchTheme(SettingsManager.Get("workbench.theme"));
            _settingChangedHandler = OnShellSettingChanged;
            SettingsManager.SettingChanged += _settingChangedHandler;

            UpdateStatusBar();
            UpdateEncodingAndLanguageStatus();
            UpdateEditMenuState();
            InitializeGitMonitoring();
            StartLocalAiMonitoring();
        }

        private void OnShellSettingChanged(string id)
        {
            if (id.Equals("workbench.statusBarVisible", StringComparison.OrdinalIgnoreCase))
            {
                void ApplyStatusVisibility()
                {
                    if (_isWindowClosed) return;
                    bool visible = !string.Equals(SettingsManager.Get("workbench.statusBarVisible"), "false", StringComparison.OrdinalIgnoreCase);
                    _zenPrevStatusBarVisible = visible;
                    if (!_zenMode)
                    {
                        _statusBarGrid.IsVisible = visible;
                    }
                }

                if (Dispatcher.UIThread.CheckAccess()) ApplyStatusVisibility();
                else Dispatcher.UIThread.Post(ApplyStatusVisibility);
            }
            else if (id.Equals("workbench.theme", StringComparison.OrdinalIgnoreCase))
            {
                void ApplyTheme()
                {
                    if (_isWindowClosed) return;
                    ApplyWorkbenchTheme(SettingsManager.Get("workbench.theme"));
                }

                if (Dispatcher.UIThread.CheckAccess()) ApplyTheme();
                else Dispatcher.UIThread.Post(ApplyTheme);
            }
        }

        private void ApplyWorkbenchTheme(string? themeName)
        {
            bool isLight = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase);
            if (Application.Current != null)
            {
                Application.Current.RequestedThemeVariant = isLight ? ThemeVariant.Light : ThemeVariant.Dark;
            }

            if (isLight)
            {
                _toolbarBorder.Background = new SolidColorBrush(Color.Parse("#F3F3F3"));
                _toolbarPanel.Background = new SolidColorBrush(Color.Parse("#F3F3F3"));
                _toolbarBorder.BorderBrush = new SolidColorBrush(Color.Parse("#CCCCCC"));
                _activityBarPanel.Background = new SolidColorBrush(Color.Parse("#EAEAEA"));
                _sidebarTabControl.Background = new SolidColorBrush(Color.Parse("#F5F5F5"));
                _statusBarGrid.Background = new SolidColorBrush(Color.Parse("#E5E5E5"));
                _gitBranchStatusText.Foreground = new SolidColorBrush(Color.Parse("#1E1E1E"));
                var lightText = new SolidColorBrush(Color.Parse("#333333"));
                _statusBar.Foreground = lightText;
                _encodingStatusText.Foreground = lightText;
                _languageStatusText.Foreground = lightText;
            }
            else
            {
                _toolbarBorder.Background = new SolidColorBrush(Color.Parse("#252526"));
                _toolbarPanel.Background = new SolidColorBrush(Color.Parse("#252526"));
                _toolbarBorder.BorderBrush = new SolidColorBrush(Color.Parse("#2D2D2D"));
                _activityBarPanel.Background = new SolidColorBrush(Color.Parse("#181818"));
                _sidebarTabControl.Background = new SolidColorBrush(Color.Parse("#1A1A1A"));
                _statusBarGrid.Background = new SolidColorBrush(Color.Parse("#1A1A1A"));
                _gitBranchStatusText.Foreground = Brushes.White;
                _statusBar.Foreground = Brushes.DarkGray;
                _encodingStatusText.Foreground = Brushes.DarkGray;
                _languageStatusText.Foreground = Brushes.DarkGray;
            }
        }

        private void UpdateEncodingAndLanguageStatus()
        {
            if (_encodingStatusText == null || _languageStatusText == null) return;
            _encodingStatusText.Text = "UTF-8";
            string? path = _activeDocument?.FilePath ?? (_canvas.Document != null ? _currentFilePath : null);
            _languageStatusText.Text = ResolveLanguageDisplayName(path);
        }

        internal static string ResolveLanguageDisplayName(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) ||
                string.Equals(filePath, "Untitled", StringComparison.OrdinalIgnoreCase) ||
                filePath.StartsWith("extension://", StringComparison.OrdinalIgnoreCase))
            {
                return "Plain Text";
            }

            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            return ext switch
            {
                ".cs" => "C#",
                ".py" => "Python",
                ".js" => "JavaScript",
                ".ts" => "TypeScript",
                ".json" => "JSON",
                ".md" => "Markdown",
                ".xml" or ".csproj" or ".slnx" => "XML",
                ".html" or ".htm" => "HTML",
                ".css" => "CSS",
                ".rs" => "Rust",
                ".cpp" or ".h" => "C++",
                _ => "Plain Text"
            };
        }


        private void SetupActivityBar()
        {
            _activityBarButtons.Clear();
            _activityBarIndicators.Clear();
            _activityBarPanel.Children.Clear();

            // Add top spacer to simulate padding
            _activityBarPanel.Children.Add(new Border { Height = 8 });

            // 0: Explorer
            AddActivityBarButton(0, "M19,3 H5 C3.9,3 3,3.9 3,5 V19 C3,20.1 3.9,21 5,21 H19 C20.1,21 21,20.1 21,19 V5 C21,3.9 20.1,3 19,3 Z M14,17 H7 V15 H14 V17 Z M17,13 H7 V11 H17 V13 Z M17,9 H7 V7 H17 V9 Z", "#519ABA", "Explorer");
            // 1: Source Control
            AddActivityBarButton(1, "M12,2 C6.48,2 2,6.48 2,12 C2,15.62 3.9,18.8 6.75,20.6 L6.75,20.65 L6.75,22 C6.75,22.55 7.2,23 7.75,23 C8.3,23 8.75,22.55 8.75,22 L8.75,20.25 L9,20 C10,19.3 11,19 12,19 C13,19 14,19.3 15,20 L15.25,20.25 L15.25,22 C15.25,22.55 15.7,23 16.25,23 C16.8,23 17.25,22.55 17.25,22 L17.25,20.65 C20.1,18.8 22,15.62 22,12 C22,6.48 17.52,2 12,2 Z", "#F05032", "Source Control");
            // 2: Run & Debug
            AddActivityBarButton(2, "M19,8 H16.24 A6,6 0 0,0 12,5 A6,6 0 0,0 7.76,8 H5 A1,1 0 0,0 5,10 H7.12 A6,6 0 0,0 7,12 A6,6 0 0,0 7.12,14 H5 A1,1 0 0,0 5,16 H7.76 A6,6 0 0,0 12,19 A6,6 0 0,0 16.24,16 H19 A1,1 0 0,0 19,14 H16.88 A6,6 0 0,0 17,12 A6,6 0 0,0 16.88,10 H19 A1,1 0 0,0 19,8 Z", "#75B943", "Run and Debug");
            // 3: Extensions
            AddActivityBarButton(3, "M20.5,11 H19 V9 C19,7.9 18.1,7 17,7 H15 V5.5 C15,4.12 13.88,3 12.5,3 C11.12,3 10,4.12 10,5.5 V7 H8 C6.9,7 6,7.9 6,9 V11 H4.5 C3.12,11 2,12.12 2,13.5 C2,14.88 3.12,16 4.5,16 H6 V18 C6,19.1 6.9,20 8,20 H10 V21.5 C10,22.88 11.12,24 12.5,24 C13.88,24 15,22.88 15,21.5 V20 H17 C18.1,20 19,19.1 19,18 V16 H20.5 C21.88,16 23,14.88 23,13.5 C23,12.12 21.88,11 20.5,11 Z", "#3F51B5", "Extensions");
            // 4: AI Chat
            AddActivityBarButton(4, "M20,2 H4 C2.9,2 2,2.9 2,4 V22 L6,18 H20 C21.1,18 22,17.1 22,16 V4 C22,2.9 21.1,2 20,2 Z M18,14 H6 V12 H18 V14 Z M18,10 H6 V8 H18 V10 Z", "#007ACC", "AI Chat");

            UpdateActivityBarSelection(0);
        }

        private void AddActivityBarButton(int index, string pathData, string iconColor, string tooltipText)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) }); // Active indicator
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var indicator = new Border
            {
                Width = 3,
                Height = 24,
                Background = new SolidColorBrush(Color.Parse(iconColor)),
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false
            };
            grid.Children.Add(indicator);
            Grid.SetColumn(indicator, 0);
            _activityBarIndicators.Add(indicator);

            var button = new Button
            {
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Width = 40,
                Height = 40,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(button, tooltipText);
            string activityId = index switch
            {
                0 => "ActivityBar.Explorer",
                1 => "ActivityBar.SourceControl",
                2 => "ActivityBar.RunAndDebug",
                3 => "ActivityBar.Extensions",
                4 => "ActivityBar.AiChat",
                _ => $"ActivityBar.Tab{index}"
            };
            AutomationProperties.SetAutomationId(button, activityId);
            AutomationProperties.SetName(button, tooltipText);
            button.Click += (s, e) =>
            {
                bool isCollapsed = _sidebarCol.Width.Value <= 50 || !_sidebarTabControl.IsVisible;
                if (isCollapsed)
                {
                    SetSidebarExpanded(true);
                    _sidebarTabControl.SelectedIndex = index;
                }
                else if (_sidebarTabControl.SelectedIndex == index)
                {
                    SetSidebarExpanded(false);
                }
                else
                {
                    _sidebarTabControl.SelectedIndex = index;
                }

                UpdateActivityBarSelection(_sidebarTabControl.SelectedIndex);
            };

            var iconPath = new Avalonia.Controls.Shapes.Path
            {
                Width = 20,
                Height = 20,
                Data = StreamGeometry.Parse(pathData),
                Fill = new SolidColorBrush(Color.Parse("#858585")), // Dim color by default
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            button.Content = iconPath;

            grid.Children.Add(button);
            Grid.SetColumn(button, 1);
            _activityBarButtons.Add(button);

            _activityBarPanel.Children.Add(grid);
        }

        private void UpdateActivityBarSelection(int selectedIndex)
        {
            for (int i = 0; i < _activityBarButtons.Count; i++)
            {
                var button = _activityBarButtons[i];
                var indicator = _activityBarIndicators[i];
                var iconPath = button.Content as Avalonia.Controls.Shapes.Path;

                bool isActive = i == selectedIndex && _sidebarCol.Width.Value > 50 && _sidebarTabControl.IsVisible;

                if (indicator != null)
                {
                    indicator.IsVisible = isActive;
                }

                if (iconPath != null)
                {
                    // Active button has fully lit/colored icon. Inactive has grey/dim icon.
                    iconPath.Fill = isActive 
                        ? (indicator?.Background ?? Brushes.Gray) 
                        : new SolidColorBrush(Color.Parse("#858585"));
                }
            }
        }

        [Command("View.SplitEditorHorizontal", "Split Editor Horizontally", "View", "Ctrl+E, H")]
        [MenuItem("View.SplitEditorHorizontal", "View/Editor Layout/Split Horizontally", 30)]
        public static void SplitEditorHorizontalCommand(ShellWindow window)
        {
            window.SplitActivePane(true);
        }

        [Command("View.SplitEditorVertical", "Split Editor Vertically", "View", "Ctrl+E, V")]
        [MenuItem("View.SplitEditorVertical", "View/Editor Layout/Split Vertically", 31)]
        public static void SplitEditorVerticalCommand(ShellWindow window)
        {
            window.SplitActivePane(false);
        }

        [Command("View.UnsplitEditor", "Remove Split Editor", "View", "Ctrl+E, U")]
        [MenuItem("View.UnsplitEditor", "View/Editor Layout/Remove Split", 32)]
        public static void UnsplitEditorCommand(ShellWindow window)
        {
            window.UnsplitActivePane();
        }

        public void ToggleMenu()
        {
            _mainMenu.IsVisible = !_mainMenu.IsVisible;
        }

        public void ToggleToolbar()
        {
            _toolbarBorder.IsVisible = !_toolbarBorder.IsVisible;
        }

        private double _lastSidebarWidth = 220;
        private void SetSidebarExpanded(bool expanded)
        {
            if (expanded)
            {
                _sidebarCol.MinWidth = 150;
                _sidebarCol.Width = new GridLength(_lastSidebarWidth > 0 ? _lastSidebarWidth : 220);
                _sidebarSplitter.IsVisible = true;
                _sidebarTabControl.IsVisible = true;
            }
            else
            {
                if (_sidebarCol.Width.Value > 0)
                {
                    _lastSidebarWidth = _sidebarCol.Width.Value;
                }
                _sidebarCol.MinWidth = 0;
                _sidebarCol.Width = new GridLength(0);
                _sidebarSplitter.IsVisible = false;
                _sidebarTabControl.IsVisible = false;
            }
        }

        public void ToggleSidebar()
        {
            bool isCurrentlyVisible = _sidebarCol.Width.Value > 0 && _sidebarTabControl.IsVisible;
            SetSidebarExpanded(!isCurrentlyVisible);
            UpdateActivityBarSelection(_sidebarTabControl.SelectedIndex);
        }

        private double _lastBottomPanelHeight = 180;
        public void ToggleBottomPanel()
        {
            var bottomRow = _editorPaneGrid.RowDefinitions[2];
            bool isCurrentlyVisible = bottomRow.Height.Value > 0;
            if (isCurrentlyVisible)
            {
                _lastBottomPanelHeight = bottomRow.Height.Value;
                bottomRow.Height = new GridLength(0);
                _bottomSplitter.IsVisible = false;
                _bottomTabControl.IsVisible = false;
            }
            else
            {
                bottomRow.Height = new GridLength(_lastBottomPanelHeight > 0 ? _lastBottomPanelHeight : 180);
                _bottomSplitter.IsVisible = true;
                _bottomTabControl.IsVisible = true;
            }
        }

        public void ToggleStatusBar()
        {
            _statusBarGrid.IsVisible = !_statusBarGrid.IsVisible;
        }

        [Command("View.ToggleMenu", "Toggle Menu Bar", "View", "Ctrl+Alt+M")]
        [MenuItem("View.ToggleMenu", "View/Appearance/Toggle Menu Bar", 40)]
        public static void ToggleMenuCommand(ShellWindow window)
        {
            window.ToggleMenu();
        }

        [Command("View.ToggleToolbar", "Toggle Toolbar", "View", "Ctrl+Alt+T")]
        [MenuItem("View.ToggleToolbar", "View/Appearance/Toggle Toolbar", 41)]
        public static void ToggleToolbarCommand(ShellWindow window)
        {
            window.ToggleToolbar();
        }

        [Command("View.ToggleSidebar", "Toggle Sidebar", "View", "Ctrl+B")]
        [MenuItem("View.ToggleSidebar", "View/Appearance/Toggle Sidebar", 42)]
        public static void ToggleSidebarCommand(ShellWindow window)
        {
            window.ToggleSidebar();
        }

        [Command("View.ToggleBottomPanel", "Toggle Bottom Panel", "View", "Ctrl+J")]
        [MenuItem("View.ToggleBottomPanel", "View/Appearance/Toggle Bottom Panel", 43)]
        public static void ToggleBottomPanelCommand(ShellWindow window)
        {
            window.ToggleBottomPanel();
        }

        [Command("View.ToggleStatusBar", "Toggle Status Bar", "View", "Ctrl+Alt+S")]
        [MenuItem("View.ToggleStatusBar", "View/Appearance/Toggle Status Bar", 44)]
        public static void ToggleStatusBarCommand(ShellWindow window)
        {
            window.ToggleStatusBar();
        }

        [Command("View.ToggleZenMode", "Toggle Zen Mode", "View", "Ctrl+K, Z")]
        [MenuItem("View.ToggleZenMode", "View/Appearance/Toggle Zen Mode", 50)]
        public static void ToggleZenModeCommand(ShellWindow window)
        {
            window.ToggleZenMode();
        }

        private bool _zenPrevMenuVisible = true;
        private bool _zenPrevToolbarVisible = true;
        private bool _zenPrevStatusBarVisible = true;
        private bool _zenPrevSidebarVisible = true;
        private double _zenPrevSidebarWidth = 220;
        private bool _zenPrevBottomPanelVisible = true;
        private double _zenPrevBottomPanelHeight = 180;
        private bool _zenPrevGutterVisible = true;

        public void ToggleZenMode()
        {
            _zenMode = !_zenMode;

            if (_zenMode)
            {
                _zenPrevMenuVisible = _mainMenu.IsVisible;
                _zenPrevToolbarVisible = _toolbarBorder.IsVisible;
                _zenPrevStatusBarVisible = _statusBarGrid.IsVisible;
                _zenPrevSidebarVisible = _sidebarCol.Width.Value > 0 && _sidebarTabControl.IsVisible;
                if (_zenPrevSidebarVisible)
                {
                    _zenPrevSidebarWidth = _sidebarCol.Width.Value;
                }
                var bottomRow = _editorPaneGrid.RowDefinitions[2];
                _zenPrevBottomPanelVisible = bottomRow.Height.Value > 0 && _bottomTabControl.IsVisible;
                if (_zenPrevBottomPanelVisible)
                {
                    _zenPrevBottomPanelHeight = bottomRow.Height.Value;
                }
                _zenPrevGutterVisible = _activePane.Canvas.IsGutterVisible;

                foreach (var pane in _editorPanes)
                {
                    pane.Canvas.IsGutterVisible = false;
                }

                _mainMenu.IsVisible = false;
                _toolbarBorder.IsVisible = false;
                _statusBarGrid.IsVisible = false;

                SetSidebarExpanded(false);

                bottomRow.Height = new GridLength(0);
                _bottomSplitter.IsVisible = false;
                _bottomTabControl.IsVisible = false;
            }
            else
            {
                foreach (var pane in _editorPanes)
                {
                    pane.Canvas.IsGutterVisible = _zenPrevGutterVisible;
                }

                _mainMenu.IsVisible = _zenPrevMenuVisible;
                _toolbarBorder.IsVisible = _zenPrevToolbarVisible;
                _statusBarGrid.IsVisible = _zenPrevStatusBarVisible;

                if (_zenPrevSidebarVisible)
                {
                    _lastSidebarWidth = _zenPrevSidebarWidth > 0 ? _zenPrevSidebarWidth : 220;
                    SetSidebarExpanded(true);
                }
                else
                {
                    SetSidebarExpanded(false);
                }

                var bottomRow = _editorPaneGrid.RowDefinitions[2];
                if (_zenPrevBottomPanelVisible)
                {
                    bottomRow.Height = new GridLength(_zenPrevBottomPanelHeight > 0 ? _zenPrevBottomPanelHeight : 180);
                    _bottomSplitter.IsVisible = true;
                    _bottomTabControl.IsVisible = true;
                }
                else
                {
                    bottomRow.Height = new GridLength(0);
                    _bottomSplitter.IsVisible = false;
                    _bottomTabControl.IsVisible = false;
                }
            }
            UpdateActivityBarSelection(_sidebarTabControl.SelectedIndex);
            UpdateScrollbars();
        }


        private static readonly Dictionary<string, (string PathData, string Color)> _toolbarIcons = new(StringComparer.OrdinalIgnoreCase)
        {
            { "Edit.ToggleLineComment", ("M4,4 H20 V16 H6 L2,20 V4 Z M6,7 H18 M6,11 H14", "#858585") },
            { "Edit.ToggleBlockComment", ("M3,3 H21 V17 H3 Z M5,5 H19 V15 H5 Z M7,7 L17,13 M17,7 L7,13", "#858585") },
            { "Build.HotReload", ("M11,15 H6 L13,1 L11,9 H16 L9,23 Z", "#FF8C00") },
            { "Build.DeployToHardware", ("M12,2 L16,8 H13 V14 H11 V8 H8 L12,2 Z M5,16 H19 V18 H5 V16 Z M7,20 H17 V22 H7 V20 Z", "#4EC9B0") },
            { "html-preview.show", ("M20,4 H4 C2.9,4 2,4.9 2,6 V18 C2,19.1 2.9,20 4,20 H20 C21.1,20 22,19.1 22,18 V6 C22,4.9 21.1,4 20,4 Z M20,18 H4 V6 H20 V18 Z M6,8 H10 V12 H6 V8 Z", "#D8A0DF") },
            { "languages.cargoBuild", ("M20,6 L12,2 L4,6 L12,10 L20,6 Z M4,8 V18 L12,22 L12,12 L4,8 Z M20,8 L12,12 V22 L20,18 V8 Z", "#F05032") },

            { "prettier.format", ("M3,5 H21 V7 H3 Z M3,11 H21 V13 H3 Z M3,17 H15 V19 H3 Z", "#519ABA") },
            { "Help.Open", ("M12,2 C6.48,2 2,6.48 2,12 C2,17.52 6.48,22 12,22 C17.52,22 22,17.52 22,12 C22,6.48 17.52,2 12,2 Z M12,20 C7.58,20 4,16.42 4,12 C4,7.58 7.58,4 12,4 C16.42,4 20,7.58 20,12 C20,16.42 16.42,20 12,20 Z M11,16 H13 V18 H11 Z M12,6.5 C9.9,6.5 8.5,7.8 8.5,9.7 H10.4 C10.4,8.7 11.1,8.1 12,8.1 C12.9,8.1 13.5,8.7 13.5,9.5 C13.5,10.2 13,10.6 12.1,11.2 C11.2,11.8 11,12.5 11,14 V14.5 H12.9 V14 C12.9,13.1 13.1,12.8 13.9,12.2 C14.9,11.6 15.5,10.7 15.5,9.4 C15.5,7.6 14,6.5 12,6.5 Z", "#4FC1FF") }
        };

        private void AddToolbarButton(string text, string commandId, string tooltip)
        {
            AddToolbarButton("", text, commandId, tooltip);
        }

        private void AddToolbarButton(string extensionId, string text, string commandId, string tooltip)
        {
            Control contentControl;
            if (_toolbarIcons.TryGetValue(commandId, out var iconInfo))
            {
                var path = new Avalonia.Controls.Shapes.Path
                {
                    Width = 16,
                    Height = 16,
                    Data = StreamGeometry.Parse(iconInfo.PathData),
                    Fill = new SolidColorBrush(Color.Parse(iconInfo.Color)),
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center
                };
                contentControl = path;
            }
            else
            {
                contentControl = new TextBlock
                {
                    Text = text,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12
                };
            }

            var btn = new Button
            {
                Content = contentControl,
                Background = Brushes.Transparent,
                Foreground = Brushes.LightGray,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 4),
                Focusable = false,
                Cursor = new Cursor(StandardCursorType.Hand)
            };

            btn.PointerEntered += (s, e) => {
                btn.Background = new SolidColorBrush(Color.Parse("#3E3E40"));
                btn.Foreground = Brushes.White;
            };
            btn.PointerExited += (s, e) => {
                btn.Background = Brushes.Transparent;
                btn.Foreground = Brushes.LightGray;
            };

            btn.Click += (s, e) => OnCommandInvoked(commandId);

            ToolTip.SetTip(btn, tooltip);
            AutomationProperties.SetAutomationId(btn, $"Toolbar.{commandId}");
            AutomationProperties.SetName(btn, string.IsNullOrWhiteSpace(text) ? tooltip : text);
            _toolbarPanel.Children.Add(btn);

            if (!string.IsNullOrEmpty(extensionId))
            {
                TrackExtensionUiElement(extensionId, btn);
            }
        }
    }
}
