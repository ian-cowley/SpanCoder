using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaShapePath = Avalonia.Controls.Shapes.Path;
using AvaloniaEllipse = Avalonia.Controls.Shapes.Ellipse;
using AvaloniaRectangle = Avalonia.Controls.Shapes.Rectangle;

namespace SpanCoder.Shell
{
    public static class HelpIllustrationFactory
    {
        public static Control Build(HelpIllustrationKind kind, string caption)
        {
            Control diagram = kind switch
            {
                HelpIllustrationKind.WorkspaceOverview => BuildWorkspaceOverview(),
                HelpIllustrationKind.EditorAndGutter => BuildEditorAndGutter(),
                HelpIllustrationKind.SplitPanes => BuildSplitPanes(),
                HelpIllustrationKind.FindAndReplace => BuildFindAndReplace(),
                HelpIllustrationKind.CommandPalette => BuildCommandPalette(),
                HelpIllustrationKind.Keybindings => BuildKeybindings(),
                HelpIllustrationKind.GitAndDiff => BuildGitAndDiff(),
                HelpIllustrationKind.DebuggingDap => BuildDebuggingDap(),
                HelpIllustrationKind.TerminalAndOutput => BuildTerminalAndOutput(),
                HelpIllustrationKind.AiAgentAndGhostText => BuildAiAgentAndGhostText(),
                HelpIllustrationKind.ExtensionsSystem => BuildExtensionsSystem(),
                HelpIllustrationKind.RemoteAndCollab => BuildRemoteAndCollab(),
                HelpIllustrationKind.HardwareAndUf2 => BuildHardwareAndUf2(),
                HelpIllustrationKind.VimAndZenMode => BuildVimAndZenMode(),
                _ => BuildWorkspaceOverview()
            };

            var rootGrid = new Grid();
            rootGrid.RowDefinitions.Add(new RowDefinition(new GridLength(196)));
            rootGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

            var stage = new Border
            {
                Background = Brush("#141414"),
                Padding = new Thickness(12, 10),
                ClipToBounds = true,
                Child = diagram
            };
            rootGrid.Children.Add(stage);
            Grid.SetRow(stage, 0);

            var footer = new Border
            {
                Background = Brush("#222222"),
                BorderBrush = Brush("#2D2D2D"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(12, 7),
                Child = new TextBlock
                {
                    Text = caption ?? string.Empty,
                    Foreground = Brush("#CCCCCC"),
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap
                }
            };
            rootGrid.Children.Add(footer);
            Grid.SetRow(footer, 1);

            return new Border
            {
                Background = Brush("#141414"),
                BorderBrush = Brush("#2D2D2D"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                MinWidth = 480,
                MaxWidth = 620,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Child = rootGrid
            };
        }

        // -----------------------------------------------------------------
        // 1. Workspace Overview
        // -----------------------------------------------------------------
        private static Control BuildWorkspaceOverview()
        {
            var outer = new Grid();
            outer.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Menu + Toolbar
            outer.RowDefinitions.Add(new RowDefinition(GridLength.Star)); // Body
            outer.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); // Status Bar

            // Menu + Toolbar strip
            var topBar = new Border
            {
                Background = Brush("#252526"),
                BorderBrush = Brush("#2D2D2D"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(8, 4),
                Child = Row(10,
                    Label("File", "#CCCCCC", 10),
                    Label("Edit", "#CCCCCC", 10),
                    Label("View", "#CCCCCC", 10),
                    Label("Debug", "#CCCCCC", 10),
                    Label("Help", "#569CD6", 10, FontWeight.Bold),
                    Pill("Hot Reload (F4)", "#2D2D30", "#FF8C00", 9.5),
                    Pill("Help (F1)", "#2D2D30", "#81D4FA", 9.5))
            };
            outer.Children.Add(topBar);
            Grid.SetRow(topBar, 0);

            // Workspace 3 columns: ActivityBar | Sidebar | Editor+Bottom
            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(26)));
            body.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(122)));
            body.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var actBar = new Border
            {
                Background = Brush("#181818"),
                BorderBrush = Brush("#2D2D2D"),
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(3, 6),
                Child = Col(7,
                    Row(3,
                        new Border { Width = 2.5, Height = 14, Background = Brush("#007ACC"), CornerRadius = new CornerRadius(1) },
                        IconPath("M4,4 H18 V18 H4 Z", "#519ABA", 11)),
                    IconPath("M12,2 C6.5,2 2,6.5 2,12 C2,17.5 6.5,22 12,22 C17.5,22 22,17.5 22,12 Z", "#858585", 11),
                    IconPath("M8,5 V19 L19,12 Z", "#858585", 11),
                    IconPath("M4,4 H20 V16 H8 L4,20 Z", "#858585", 11))
            };
            body.Children.Add(actBar);
            Grid.SetColumn(actBar, 0);

            var sidebar = new Border
            {
                Background = Brush("#1A1A1A"),
                BorderBrush = Brush("#2D2D2D"),
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(6, 5),
                Child = Col(4,
                    Row(5, CalloutBadge("1", "#519ABA"), Label("EXPLORER", "#9E9E9E", 9.5, FontWeight.Bold)),
                    Label("v src/", "#CCCCCC", 10),
                    Label("   Program.cs", "#4EC9B0", 10),
                    Label("   Engine.cs", "#CCCCCC", 10),
                    Label("   README.md", "#858585", 10))
            };
            body.Children.Add(sidebar);
            Grid.SetColumn(sidebar, 1);

            var rightArea = new Grid();
            rightArea.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            rightArea.RowDefinitions.Add(new RowDefinition(new GridLength(46)));

            var editorBox = new Border
            {
                Background = Brush("#1E1E1E"),
                Padding = new Thickness(8, 5),
                Child = Col(3,
                    Row(6,
                        Pill("Program.cs x", "#2D2D2D", "#FFFFFF", 9.5),
                        CalloutBadge("2", "#007ACC")),
                    CodeLine(1, ("public static void ", "#569CD6"), ("Main", "#DCDCAA"), ("()", "#D4D4D4")),
                    CodeLine(2, ("    Console.", "#D4D4D4"), ("WriteLine", "#DCDCAA"), ("(\"SpanCoder\");", "#D69D85")))
            };
            rightArea.Children.Add(editorBox);
            Grid.SetRow(editorBox, 0);

            var bottomPanel = new Border
            {
                Background = Brush("#181818"),
                BorderBrush = Brush("#2D2D2D"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(8, 4),
                Child = Col(2,
                    Row(8,
                        CalloutBadge("3", "#00E676"),
                        Label("Terminal", "#FFFFFF", 9.5, FontWeight.Bold),
                        Label("Output", "#858585", 9.5),
                        Label("Perf", "#858585", 9.5)),
                    Label("PS> dotnet test --no-build  [Passed: 281]", "#4EC9B0", 9.5, FontWeight.Normal, "Consolas"))
            };
            rightArea.Children.Add(bottomPanel);
            Grid.SetRow(bottomPanel, 1);

            body.Children.Add(rightArea);
            Grid.SetColumn(rightArea, 2);

            outer.Children.Add(body);
            Grid.SetRow(body, 1);

            var statusBar = new Border
            {
                Background = Brush("#007ACC"),
                Padding = new Thickness(8, 3),
                Child = Row(8,
                    CalloutBadge("4", "#1E1E1E"),
                    Label("Git: main", "#FFFFFF", 9.5, FontWeight.SemiBold),
                    Label("|  Ln 2, Col 18  |  UTF-8  |  C#", "#E6F2FA", 9.5))
            };
            outer.Children.Add(statusBar);
            Grid.SetRow(statusBar, 2);

            return FrameBox(outer, "#2D2D2D");
        }

        // -----------------------------------------------------------------
        // 2. Editor & Gutter
        // -----------------------------------------------------------------
        private static Control BuildEditorAndGutter()
        {
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Star));

            var legend = Row(12,
                AnnotatedChip("1", "Breakpoints & Git Gutter", "#E51400"),
                AnnotatedChip("2", "CodeLens & Inlay Hints", "#4EC9B0"),
                AnnotatedChip("3", "Diagnostic Squiggles", "#F14C4C"));
            legend.Margin = new Thickness(0, 0, 0, 8);
            grid.Children.Add(legend);
            Grid.SetRow(legend, 0);

            var editorFrame = new Grid();
            editorFrame.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(44)));
            editorFrame.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            editorFrame.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(14)));

            // Gutter
            var gutter = new Border
            {
                Background = Brush("#1E1E1E"),
                BorderBrush = Brush("#2D2D2D"),
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(4, 6),
                Child = Col(6,
                    Row(4, Label("10", "#858585", 10, FontWeight.Normal, "Consolas"), Label("v", "#858585", 10)),
                    Row(4, new AvaloniaEllipse { Width = 7, Height = 7, Fill = Brush("#E51400") }, Label("11", "#FFFFFF", 10, FontWeight.Bold, "Consolas")),
                    Row(4, new AvaloniaRectangle { Width = 3, Height = 12, Fill = Brush("#4EC9B0") }, Label("12", "#858585", 10, FontWeight.Normal, "Consolas")),
                    Row(4, new AvaloniaRectangle { Width = 3, Height = 12, Fill = Brush("#569CD6") }, Label("13", "#858585", 10, FontWeight.Normal, "Consolas")),
                    Row(4, Label("14", "#858585", 10, FontWeight.Normal, "Consolas")))
            };
            editorFrame.Children.Add(gutter);
            Grid.SetColumn(gutter, 0);

            // Code Canvas
            var codeArea = new Border
            {
                Background = Brush("#0D0D0D"),
                Padding = new Thickness(10, 6),
                Child = Col(4,
                    Row(6, Label("    3 references", "#7A7A7A", 9.5, FontWeight.Normal, "Consolas"), CalloutBadge("2", "#4EC9B0")),
                    CodeLine(0, ("public static float ", "#569CD6"), ("Sum", "#DCDCAA"), ("(ReadOnlySpan<", "#D4D4D4"), ("float", "#569CD6"), ("> data)", "#D4D4D4")),
                    Row(6,
                        CodeLine(0, ("    var ", "#569CD6"), ("res = ", "#D4D4D4"), ("Compute", "#DCDCAA"), ("(", "#D4D4D4")),
                        Pill("data:", "#2A2D2E", "#9CDCFE", 9.5),
                        CodeLine(0, ("data);", "#D4D4D4"))),
                    Col(1,
                        Row(6,
                            CodeLine(0, ("    return ", "#569CD6"), ("unknownVar", "#D4D4D4"), (";", "#D4D4D4")),
                            CalloutBadge("3", "#F14C4C")),
                        SquiggleLine(96, "#F14C4C")),
                    CodeLine(0, ("}", "#D4D4D4")))
            };
            editorFrame.Children.Add(codeArea);
            Grid.SetColumn(codeArea, 1);

            // Scrollbar thumb
            var scrollTrack = new Border
            {
                Background = Brush("#1A1A1A"),
                BorderBrush = Brush("#2D2D2D"),
                BorderThickness = new Thickness(1, 0, 0, 0),
                Padding = new Thickness(3, 10),
                Child = new Border
                {
                    Background = Brush("#424242"),
                    CornerRadius = new CornerRadius(3),
                    Height = 44,
                    VerticalAlignment = VerticalAlignment.Top
                }
            };
            editorFrame.Children.Add(scrollTrack);
            Grid.SetColumn(scrollTrack, 2);

            grid.Children.Add(FrameBox(editorFrame, "#2D2D2D"));
            Grid.SetRow(grid.Children[grid.Children.Count - 1], 1);
            return grid;
        }

        // -----------------------------------------------------------------
        // 3. Split Panes
        // -----------------------------------------------------------------
        private static Control BuildSplitPanes()
        {
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Star));

            var topBar = Row(8,
                AnnotatedChip("1", "Active Pane (#007ACC)", "#007ACC"),
                AnnotatedChip("2", "Drag Split Handle", "#81D4FA"),
                Keycap("Ctrl+E, H"),
                Keycap("Ctrl+E, V"));
            topBar.Margin = new Thickness(0, 0, 0, 8);
            grid.Children.Add(topBar);
            Grid.SetRow(topBar, 0);

            var splitGrid = new Grid();
            splitGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            splitGrid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(16)));
            splitGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var leftPane = new Border
            {
                Background = Brush("#1E1E1E"),
                BorderBrush = Brush("#007ACC"),
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 6),
                Child = Col(5,
                    Row(6, Pill("Document.cs x", "#252526", "#FFFFFF", 10), CalloutBadge("1", "#007ACC")),
                    CodeLine(12, ("public int ", "#569CD6"), ("Length", "#9CDCFE"), (" => _len;", "#D4D4D4")),
                    CodeLine(13, ("public void ", "#569CD6"), ("Insert", "#DCDCAA"), ("(int off)", "#D4D4D4")),
                    CodeLine(14, ("    _table.Apply(off);", "#6A9955")))
            };
            splitGrid.Children.Add(leftPane);
            Grid.SetColumn(leftPane, 0);

            var splitter = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 4,
                Children =
                {
                    new Border { Width = 3, Height = 44, Background = Brush("#007ACC"), CornerRadius = new CornerRadius(1.5) },
                    CalloutBadge("2", "#81D4FA"),
                    new Border { Width = 3, Height = 44, Background = Brush("#007ACC"), CornerRadius = new CornerRadius(1.5) }
                }
            };
            splitGrid.Children.Add(splitter);
            Grid.SetColumn(splitter, 1);

            var rightPane = new Border
            {
                Background = Brush("#1A1A1A"),
                BorderBrush = Brush("#3C3C3C"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 6),
                Child = Col(5,
                    Row(6, Pill("DocumentTests.cs x", "#252526", "#CCCCCC", 10), CalloutBadge("3", "#4EC9B0")),
                    CodeLine(41, ("[Fact]", "#4EC9B0")),
                    CodeLine(42, ("public void ", "#569CD6"), ("Insert_Syncs()", "#DCDCAA")),
                    CodeLine(43, ("    Assert.", "#4EC9B0"), ("Equal", "#DCDCAA"), ("(12, doc.Length);", "#D4D4D4")))
            };
            splitGrid.Children.Add(rightPane);
            Grid.SetColumn(rightPane, 2);

            grid.Children.Add(splitGrid);
            Grid.SetRow(splitGrid, 1);
            return grid;
        }

        // -----------------------------------------------------------------
        // 4. Find and Replace
        // -----------------------------------------------------------------
        private static Control BuildFindAndReplace()
        {
            var outer = Col(8);

            // Overlay + code preview
            var card = new Border
            {
                Background = Brush("#1E1E1E"),
                BorderBrush = Brush("#3E3E42"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 8),
                Child = Col(6,
                    Row(6,
                        new Border
                        {
                            Background = Brush("#252526"),
                            BorderBrush = Brush("#007ACC"),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(3),
                            Padding = new Thickness(8, 3),
                            Width = 175,
                            Child = Label("SumVectorized", "#FFFFFF", 10.5, FontWeight.Normal, "Consolas")
                        },
                        Pill("Aa", "#0E639C", "#FFFFFF", 10),
                        Pill("ab", "#2D2D30", "#CCCCCC", 10),
                        Pill(".*", "#2D2D30", "#CCCCCC", 10),
                        Label("2 of 5", "#9CDCFE", 10),
                        Pill("Replace All", "#7C70F2", "#FFFFFF", 9.5)),
                    Row(6,
                        Label("14", "#858585", 10, FontWeight.Normal, "Consolas"),
                        Label("public static float ", "#569CD6", 10.5, FontWeight.Normal, "Consolas"),
                        new Border { Background = Brush("#613214"), BorderBrush = Brush("#D19A66"), BorderThickness = new Thickness(1), Padding = new Thickness(2, 0), Child = Label("SumVectorized", "#FFFFFF", 10.5, FontWeight.Bold, "Consolas") },
                        Label("(ReadOnlySpan<float> data)", "#D4D4D4", 10.5, FontWeight.Normal, "Consolas")),
                    Row(6,
                        Label("29", "#858585", 10, FontWeight.Normal, "Consolas"),
                        Label("    float total = ", "#D4D4D4", 10.5, FontWeight.Normal, "Consolas"),
                        new Border { Background = Brush("#4E3A1E"), Padding = new Thickness(2, 0), Child = Label("SumVectorized", "#FFE082", 10.5, FontWeight.Normal, "Consolas") },
                        Label("(span);", "#D4D4D4", 10.5, FontWeight.Normal, "Consolas")))
            };
            outer.Children.Add(card);

            // Workspace Find Results bar
            var bottomBar = new Border
            {
                Background = Brush("#252526"),
                BorderBrush = Brush("#2D2D2D"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 6),
                Child = Row(10,
                    CalloutBadge("1", "#7C70F2"),
                    Label("Find in Files: 5 matches in 2 files", "#CCCCCC", 10.5),
                    Keycap("Ctrl+F"),
                    Keycap("Ctrl+Shift+F"))
            };
            outer.Children.Add(bottomBar);

            return outer;
        }

        // -----------------------------------------------------------------
        // 5. Command Palette
        // -----------------------------------------------------------------
        private static Control BuildCommandPalette()
        {
            var outer = Col(8);

            var palette = new Border
            {
                Background = Brush("#1E1E1E"),
                BorderBrush = Brush("#007ACC"),
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7),
                Child = Col(5,
                    Row(8,
                        IconPath("M15.5,14 L14.71,14 L14.43,13.72 C15.41,12.59 16,11.11 16,9.5 C16,5.91 13.09,3 9.5,3 C5.91,3 3,5.91 3,9.5 C3,13.09 5.91,16 9.5,16 C11.11,16 12.59,15.41 13.72,14.43 L14,14.71 L14,15.5 L19,20.5 L20.5,19 L15.5,14 Z", "#858585", 12),
                        Label("> Split Editor|", "#FFFFFF", 11.5, FontWeight.SemiBold, "Consolas"),
                        Pill("Actions", "#0E639C", "#FFFFFF", 9.5),
                        Pill("Files", "#2D2D30", "#AAAAAA", 9.5),
                        Pill("Symbols", "#2D2D30", "#AAAAAA", 9.5)),
                    PaletteRow("ACTION", "#569CD6", "Split Editor Horizontally", "View.SplitEditorHorizontal", "Ctrl+E, H", true),
                    PaletteRow("ACTION", "#569CD6", "Split Editor Vertically", "View.SplitEditorVertical", "Ctrl+E, V", false),
                    PaletteRow("FILE", "#4EC9B0", "ShellWindow.Layout.cs", "src/SpanCoder.Shell", "Enter", false))
            };
            outer.Children.Add(palette);

            outer.Children.Add(Row(10,
                Label("Prefixes:", "#858585", 10),
                Keycap("plain = Files"),
                Keycap("> = Actions"),
                Keycap("@ = Symbols"),
                Keycap("? = Find")));

            return outer;
        }

        // -----------------------------------------------------------------
        // 6. Keybindings
        // -----------------------------------------------------------------
        private static Control BuildKeybindings()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(10)));
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var leftCard = MiniPanel("CORE KEYMAP",
                Col(6,
                    Row(8, Keycap("Ctrl+Shift+P"), Label("Command Palette", "#CCCCCC", 10.5)),
                    Row(8, Keycap("F1"), Label("Contextual Help", "#CCCCCC", 10.5)),
                    Row(8, Keycap("Ctrl+Z / Y"), Label("Undo / Redo", "#CCCCCC", 10.5)),
                    Row(8, Keycap("Ctrl+,"), Label("Settings & Shortcuts", "#CCCCCC", 10.5))),
                "#2D2D2D", "#1E1E1E");
            grid.Children.Add(leftCard);
            Grid.SetColumn(leftCard, 0);

            var rightCard = MiniPanel("REMAPPER & CONFLICT GUARD",
                Col(6,
                    Label("Remap: Show HTML Preview", "#FFFFFF", 10.5, FontWeight.SemiBold),
                    new Border
                    {
                        Background = Brush("#141414"),
                        BorderBrush = Brush("#3E3E42"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(8, 5),
                        Child = Row(8, Keycap("Ctrl+Shift+V"), Label("(captured)", "#4EC9B0", 10))
                    },
                    Label("No collision with Ctrl+Shift+H", "#81D4FA", 9.5),
                    Row(8, Keycap("Enter = Save"), Keycap("Esc = Cancel"))),
                "#007ACC", "#1E1E1E");
            grid.Children.Add(rightCard);
            Grid.SetColumn(rightCard, 2);

            return grid;
        }

        // -----------------------------------------------------------------
        // 7. Git & Diff
        // -----------------------------------------------------------------
        private static Control BuildGitAndDiff()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(185)));
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(8)));
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var sidebar = MiniPanel("SOURCE CONTROL",
                Col(5,
                    Row(4, Pill("Refresh", "#333333", "#FFFFFF", 9), Pill("Stage", "#333333", "#FFFFFF", 9), Pill("Pull", "#333333", "#FFFFFF", 9)),
                    Row(6, Label("ShellWindow.cs", "#CCCCCC", 10), Pill("M", "#569CD6", "#141414", 8.5)),
                    Row(6, Label("HelpWindow.cs", "#4EC9B0", 10), Pill("U", "#DCDCAA", "#141414", 8.5)),
                    new Border { Background = Brush("#252526"), Padding = new Thickness(6, 3), CornerRadius = new CornerRadius(2), Child = Label("feat: add Help Center", "#D4D4D4", 9.5) },
                    Row(6, Pill("Commit", "#0E639C", "#FFFFFF", 9.5), Pill("Push", "#333333", "#FFFFFF", 9.5))),
                "#2D2D2D", "#1A1A1A");
            grid.Children.Add(sidebar);
            Grid.SetColumn(sidebar, 0);

            var diffPanel = MiniPanel("DIFF: HEAD <-> WORKING COPY",
                Col(4,
                    new Border
                    {
                        Background = Brush("#3B1D1D"),
                        Padding = new Thickness(6, 3),
                        CornerRadius = new CornerRadius(2),
                        Child = Label("- checkProc.WaitForExit();", "#F48771", 10, FontWeight.Normal, "Consolas")
                    },
                    new Border
                    {
                        Background = Brush("#1E3A24"),
                        Padding = new Thickness(6, 3),
                        CornerRadius = new CornerRadius(2),
                        Child = Label("+ if (!checkProc.WaitForExit(5000))", "#89D185", 10, FontWeight.Normal, "Consolas")
                    },
                    new Border
                    {
                        Background = Brush("#1E3A24"),
                        Padding = new Thickness(6, 3),
                        CornerRadius = new CornerRadius(2),
                        Child = Label("+     checkProc.Kill();", "#89D185", 10, FontWeight.Normal, "Consolas")
                    },
                    Row(6, CalloutBadge("1", "#4EC9B0"), Label("Inline Git Blame + Gutter Bars", "#9E9E9E", 9.5))),
                "#2D2D2D", "#1E1E1E");
            grid.Children.Add(diffPanel);
            Grid.SetColumn(diffPanel, 2);

            return grid;
        }

        // -----------------------------------------------------------------
        // 8. Debugging DAP
        // -----------------------------------------------------------------
        private static Control BuildDebuggingDap()
        {
            var outer = Col(7);

            // Floating debug toolbar
            var dbgBar = new Border
            {
                Background = Brush("#2D2D30"),
                BorderBrush = Brush("#434346"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 4),
                HorizontalAlignment = HorizontalAlignment.Right,
                Child = Row(6,
                    Pill("|> Continue (F5)", "#3E3E42", "#89D185", 9.5),
                    Pill("Step Over (F10)", "#3E3E42", "#9CDCFE", 9.5),
                    Pill("Step Into (F11)", "#3E3E42", "#4EC9B0", 9.5),
                    Pill("Step Out", "#3E3E42", "#FFE082", 9.5),
                    Pill("Stop", "#3E3E42", "#F48771", 9.5))
            };
            outer.Children.Add(dbgBar);

            var split = new Grid();
            split.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(195)));
            split.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(8)));
            split.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var side = MiniPanel("VARIABLES & CALL STACK",
                Col(3,
                    Label("count = 16 (int)", "#9CDCFE", 10, FontWeight.Normal, "Consolas"),
                    Label("sum   = 136.0f", "#9CDCFE", 10, FontWeight.Normal, "Consolas"),
                    Label("SumVectorized() :14", "#DCDCAA", 9.5, FontWeight.Normal, "Consolas"),
                    Label("Program.Main()  :4", "#858585", 9.5, FontWeight.Normal, "Consolas")),
                "#2D2D2D", "#1A1A1A");
            split.Children.Add(side);
            Grid.SetColumn(side, 0);

            var code = MiniPanel("ACTIVE EXECUTION LINE",
                Col(4,
                    Row(6, Label("13", "#858585", 10, FontWeight.Normal, "Consolas"), CodeLine(0, ("int i = 0;", "#D4D4D4"))),
                    new Border
                    {
                        Background = Brush("#3F3B18"),
                        Padding = new Thickness(4, 2),
                        CornerRadius = new CornerRadius(2),
                        Child = Row(6,
                            new AvaloniaEllipse { Width = 8, Height = 8, Fill = Brush("#E51400") },
                            Label("14", "#FFE082", 10, FontWeight.Bold, "Consolas"),
                            Label("->", "#FFD54F", 10, FontWeight.Bold, "Consolas"),
                            CodeLine(0, ("acc += ", "#D4D4D4"), ("Vector512", "#4EC9B0"), (".LoadUnsafe(ref d[i]);", "#D4D4D4")))
                    },
                    Row(6, Label("15", "#858585", 10, FontWeight.Normal, "Consolas"), CodeLine(0, ("return Vector512.Sum(acc);", "#D4D4D4")))),
                "#2D2D2D", "#141414");
            split.Children.Add(code);
            Grid.SetColumn(code, 2);

            outer.Children.Add(split);
            return outer;
        }

        // -----------------------------------------------------------------
        // 9. Terminal, Output & Performance
        // -----------------------------------------------------------------
        private static Control BuildTerminalAndOutput()
        {
            var outer = Col(6);

            // Top tab strip (Dock.Top)
            var tabs = new Border
            {
                Background = Brush("#252526"),
                BorderBrush = Brush("#2D2D2D"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4, 4, 0, 0),
                Padding = new Thickness(8, 4),
                Child = Row(12,
                    Pill("Terminal", "#0E639C", "#FFFFFF", 10),
                    Label("Output", "#AAAAAA", 10),
                    Label("Performance", "#00E676", 10, FontWeight.SemiBold),
                    Label("Serial REPL", "#FFB74D", 10),
                    Label("Find Results", "#81D4FA", 10))
            };
            outer.Children.Add(tabs);

            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            body.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(8)));
            body.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var term = MiniPanel("PTY TERMINAL (ANSI)",
                Col(4,
                    Label("PS C:\\SpanCoder> dotnet test -c Release", "#CCCCCC", 10, FontWeight.Normal, "Consolas"),
                    Label("Passed!  - Failed: 0, Passed: 281", "#23D160", 10, FontWeight.Bold, "Consolas"),
                    Row(4, Label("PS C:\\SpanCoder> ", "#209CEE", 10, FontWeight.Normal, "Consolas"), new Border { Width = 7, Height = 12, Background = Brush("#CCCCCC") })),
                "#2D2D2D", "#141414");
            body.Children.Add(term);
            Grid.SetColumn(term, 0);

            var perf = MiniPanel("PERFORMANCE GRAPHS",
                Col(5,
                    Row(8, Label("CPU: 4.2%", "#00B0FF", 10, FontWeight.Bold), Label("Mem: 148 MB", "#00E676", 10, FontWeight.Bold)),
                    SparklineChart(new[] { 0.25, 0.42, 0.35, 0.72, 0.58, 0.30, 0.22, 0.28 }, "#00B0FF", 215, 56)),
                "#2D2D2D", "#1A1A1A");
            body.Children.Add(perf);
            Grid.SetColumn(perf, 2);

            outer.Children.Add(body);
            return outer;
        }

        // -----------------------------------------------------------------
        // 10. AI Agent & Ghost Text
        // -----------------------------------------------------------------
        private static Control BuildAiAgentAndGhostText()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(225)));
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(8)));
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var chat = MiniPanel("AI CHAT (OLLAMA / OPENAI / GEMINI)",
                Col(4,
                    Row(4, Pill("Ollama", "#2D2D30", "#4EC9B0", 9), Pill("YOLO", "#3E2723", "#FFB74D", 9), Pill("Clear", "#333333", "#CCCCCC", 9)),
                    new Border { Background = Brush("#252526"), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 4), Child = Label("You: Optimize loop with SIMD", "#FFFFFF", 9.5) },
                    new Border { Background = Brush("#182420"), BorderBrush = Brush("#2E4C40"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 4), Child = Label("Tool: ReadFile -> Vector512", "#4EC9B0", 9.5) }),
                "#2D2D2D", "#1A1A1A");
            grid.Children.Add(chat);
            Grid.SetColumn(chat, 0);

            var ghostEditor = MiniPanel("INLINE GHOST TEXT COMPLETION",
                Col(6,
                    CodeLine(11, ("public static float ", "#569CD6"), ("Sum", "#DCDCAA"), ("(Span<float> d)", "#D4D4D4")),
                    Row(0,
                        Label("    var acc = ", "#D4D4D4", 10.5, FontWeight.Normal, "Consolas"),
                        new Border { Width = 1.5, Height = 13, Background = Brush("#FFFFFF") },
                        Label("Vector512<float>.Zero;", "#707070", 10.5, FontWeight.Normal, "Consolas")),
                    Row(8, Keycap("Tab = Accept"), Keycap("Esc = Dismiss"))),
                "#007ACC", "#141414");
            grid.Children.Add(ghostEditor);
            Grid.SetColumn(ghostEditor, 2);

            return grid;
        }

        // -----------------------------------------------------------------
        // 11. Extensions System
        // -----------------------------------------------------------------
        private static Control BuildExtensionsSystem()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(165)));
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(110)));
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var host = MiniPanel("SPANCODER SHELL",
                Col(5,
                    Label("Menus & Commands", "#CCCCCC", 10),
                    Label("Toolbar & StatusBar", "#CCCCCC", 10),
                    Label("Sidebar Panels", "#4EC9B0", 10),
                    Label("Formatter Hooks", "#9CDCFE", 10)),
                "#007ACC", "#1E1E1E");
            grid.Children.Add(host);
            Grid.SetColumn(host, 0);

            var ipc = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 4,
                Children =
                {
                    Pill("TCP Binary IPC", "#252526", "#81D4FA", 9.5),
                    Label("<==========>", "#569CD6", 11, FontWeight.Bold, "Consolas"),
                    Label("Out-of-process", "#858585", 9.5)
                }
            };
            grid.Children.Add(ipc);
            Grid.SetColumn(ipc, 1);

            var exts = MiniPanel("ISOLATED EXTENSIONS",
                Col(5,
                    Row(6, Pill("HTML Preview", "#2A2438", "#D8A0DF", 9.5), Keycap("Ctrl+Shift+V")),
                    Row(6, Pill("Prettier", "#1E2E38", "#519ABA", 9.5), Label(".js .json .css", "#858585", 9.5)),
                    Row(6, Pill("Languages", "#33221E", "#F05032", 9.5), Label(".py .cpp .rs .go", "#858585", 9.5))),
                "#2D2D2D", "#1A1A1A");
            grid.Children.Add(exts);
            Grid.SetColumn(exts, 2);

            return grid;
        }

        // -----------------------------------------------------------------
        // 12. Remote & Collaboration
        // -----------------------------------------------------------------
        private static Control BuildRemoteAndCollab()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(94)));
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var host = MiniPanel("HOST (:5080)",
                Col(5,
                    Row(6, Pill("SHA-256 Token", "#252526", "#81D4FA", 9), Label("Loopback", "#858585", 9)),
                    Row(6, CodeLine(8, ("int x = 1;", "#D4D4D4")), Pill("Alice", "#0E639C", "#FFFFFF", 9)),
                    CodeLine(9, ("return x + 2;", "#4EC9B0"))),
                "#7C70F2", "#1E1E1E");
            grid.Children.Add(host);
            Grid.SetColumn(host, 0);

            var bridge = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 4,
                Children =
                {
                    Pill("ws:// CRDT", "#252526", "#4EC9B0", 9.5),
                    Label("<------>", "#7C70F2", 11, FontWeight.Bold, "Consolas"),
                    Label("Live Cursors", "#858585", 9.5)
                }
            };
            grid.Children.Add(bridge);
            Grid.SetColumn(bridge, 1);

            var client = MiniPanel("PEER CLIENT",
                Col(5,
                    Row(6, Pill("Connected", "#1E3A24", "#89D185", 9), Label("Collab menu", "#858585", 9)),
                    CodeLine(8, ("int x = 1;", "#D4D4D4")),
                    Row(6, CodeLine(9, ("return x + 2;", "#4EC9B0")), Pill("Bob", "#2E7D32", "#FFFFFF", 9))),
                "#4EC9B0", "#1E1E1E");
            grid.Children.Add(client);
            Grid.SetColumn(client, 2);

            return grid;
        }

        // -----------------------------------------------------------------
        // 13. Hardware & UF2
        // -----------------------------------------------------------------
        private static Control BuildHardwareAndUf2()
        {
            var outer = Col(8);

            var serial = MiniPanel("SERIAL REPL & OPENOCD DEPLOY",
                Row(8,
                    Pill("COM4", "#1E1E1E", "#FFFFFF", 9.5),
                    Pill("115200", "#1E1E1E", "#FFFFFF", 9.5),
                    Pill("Connect", "#0E639C", "#FFFFFF", 9.5),
                    Pill("Stop Ctrl+C", "#CC2929", "#FFFFFF", 9.5),
                    Label(">>> machine.Pin(25).on()", "#4EC9B0", 10, FontWeight.Normal, "Consolas")),
                "#2D2D2D", "#252526");
            outer.Children.Add(serial);

            var uf2 = MiniPanel("UF2 512-BYTE STRUCTURAL VALIDATOR",
                Col(5,
                    Row(6,
                        new Border
                        {
                            Background = Brush("#1E3A5F"),
                            BorderBrush = Brush("#569CD6"),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(3),
                            Padding = new Thickness(8, 4),
                            Child = Label("0..7 Magic", "#9CDCFE", 9.5, FontWeight.Bold, "Consolas")
                        },
                        new Border
                        {
                            Background = Brush("#1E3A24"),
                            BorderBrush = Brush("#4EC9B0"),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(3),
                            Padding = new Thickness(10, 4),
                            Child = Label("32..507 Payload (<=476B)", "#89D185", 9.5, FontWeight.Bold, "Consolas")
                        },
                        new Border
                        {
                            Background = Brush("#2E2142"),
                            BorderBrush = Brush("#C586C0"),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(3),
                            Padding = new Thickness(8, 4),
                            Child = Label("508..511 End", "#D8A0DF", 9.5, FontWeight.Bold, "Consolas")
                        }),
                    Label("Deploy (F6) validates OpenOCD commands against shell metacharacters", "#858585", 9.5)),
                "#2D2D2D", "#1E1E1E");
            outer.Children.Add(uf2);

            return outer;
        }

        // -----------------------------------------------------------------
        // 14. Vim & Zen Mode
        // -----------------------------------------------------------------
        private static Control BuildVimAndZenMode()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(250)));
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(8)));
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var vimCard = MiniPanel("VIM EMULATION (Ctrl+Alt+V)",
                Col(6,
                    Row(6, Pill("[NORMAL]", "#0E639C", "#FFFFFF", 9.5), Label("<->", "#858585", 10), Pill("[INSERT]", "#1E4D3B", "#4EC9B0", 9.5)),
                    Row(6, Keycap("h j k l"), Keycap("w / b"), Keycap("dd / yy / p")),
                    Row(6, Keycap("i / a / o"), Keycap("Esc"), Label("Block caret in Normal", "#9E9E9E", 9.5))),
                "#569CD6", "#1E1E1E");
            grid.Children.Add(vimCard);
            Grid.SetColumn(vimCard, 0);

            var zenCard = MiniPanel("ZEN MODE (Ctrl+K, Z)",
                Col(5,
                    Row(6, Keycap("Ctrl+K, Z"), Label("Restores prior layout on exit", "#9CDCFE", 9.5)),
                    new Border
                    {
                        Background = Brush("#0D0D0D"),
                        BorderBrush = Brush("#2D2D2D"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(3),
                        Padding = new Thickness(10, 8),
                        Child = Col(3,
                            CodeLine(0, ("// Distraction-free focus", "#6A9955")),
                            CodeLine(0, ("public void ", "#569CD6"), ("Execute", "#DCDCAA"), ("() => Run();", "#D4D4D4")))
                    }),
                "#4EC9B0", "#1A1A1A");
            grid.Children.Add(zenCard);
            Grid.SetColumn(zenCard, 2);

            return grid;
        }

        // -----------------------------------------------------------------
        // Shared UI Primitives
        // -----------------------------------------------------------------
        private static IBrush Brush(string hex) => new SolidColorBrush(Color.Parse(hex));

        private static StackPanel Row(double spacing, params Control[] children)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
            foreach (var c in children) sp.Children.Add(c);
            return sp;
        }

        private static StackPanel Col(double spacing, params Control[] children)
        {
            var sp = new StackPanel { Orientation = Orientation.Vertical, Spacing = spacing };
            foreach (var c in children) sp.Children.Add(c);
            return sp;
        }

        private static TextBlock Label(
            string text,
            string hex,
            double fontSize,
            FontWeight? weight = null,
            string? fontFamily = null)
        {
            var tb = new TextBlock
            {
                Text = text,
                Foreground = Brush(hex),
                FontSize = fontSize,
                FontWeight = weight ?? FontWeight.Normal,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (!string.IsNullOrEmpty(fontFamily))
            {
                tb.FontFamily = new FontFamily(fontFamily);
            }
            return tb;
        }

        private static Border Pill(string text, string bgHex, string fgHex, double fontSize)
        {
            return new Border
            {
                Background = Brush(bgHex),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = text,
                    Foreground = Brush(fgHex),
                    FontSize = fontSize,
                    FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        private static Border Keycap(string text)
        {
            return new Border
            {
                Background = Brush("#2A2A2D"),
                BorderBrush = Brush("#45454A"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = text,
                    Foreground = Brush("#EAEAEA"),
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 10,
                    FontWeight = FontWeight.Bold
                }
            };
        }

        private static Border CalloutBadge(string number, string accentHex)
        {
            return new Border
            {
                Width = 16,
                Height = 16,
                CornerRadius = new CornerRadius(8),
                Background = Brush(accentHex),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = number,
                    Foreground = Brushes.White,
                    FontSize = 9.5,
                    FontWeight = FontWeight.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        private static StackPanel AnnotatedChip(string number, string label, string accentHex)
        {
            return Row(5, CalloutBadge(number, accentHex), Label(label, "#D4D4D4", 10));
        }

        private static StackPanel CodeLine(int lineNumber, params (string Text, string ColorHex)[] tokens)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
            if (lineNumber > 0)
            {
                sp.Children.Add(new TextBlock
                {
                    Text = $"{lineNumber,2}  ",
                    Foreground = Brush("#6E7681"),
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 10.5,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            foreach (var (text, hex) in tokens)
            {
                sp.Children.Add(new TextBlock
                {
                    Text = text,
                    Foreground = Brush(hex),
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 10.5,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            return sp;
        }

        private static Border FrameBox(Control child, string borderHex)
        {
            return new Border
            {
                BorderBrush = Brush(borderHex),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                Child = child
            };
        }

        private static Border MiniPanel(string title, Control body, string borderHex, string bgHex)
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            g.RowDefinitions.Add(new RowDefinition(GridLength.Star));

            var header = new Border
            {
                Background = Brush("#252526"),
                BorderBrush = Brush("#2D2D2D"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(8, 4),
                Child = Label(title, "#9E9E9E", 9.5, FontWeight.Bold)
            };
            g.Children.Add(header);
            Grid.SetRow(header, 0);

            var content = new Border
            {
                Background = Brush(bgHex),
                Padding = new Thickness(8, 6),
                Child = body
            };
            g.Children.Add(content);
            Grid.SetRow(content, 1);

            return FrameBox(g, borderHex);
        }

        private static AvaloniaShapePath IconPath(string data, string fillHex, double size)
        {
            return new AvaloniaShapePath
            {
                Width = size,
                Height = size,
                Data = StreamGeometry.Parse(data),
                Fill = Brush(fillHex),
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        private static Border PaletteRow(string badge, string badgeHex, string title, string detail, string shortcut, bool selected)
        {
            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

            var badgePill = Pill(badge, selected ? "#0E639C" : "#252526", selected ? "#FFFFFF" : badgeHex, 8.5);
            badgePill.Margin = new Thickness(0, 0, 6, 0);
            rowGrid.Children.Add(badgePill);
            Grid.SetColumn(badgePill, 0);

            var textStack = Row(6, Label(title, "#FFFFFF", 10, selected ? FontWeight.SemiBold : FontWeight.Normal), Label(detail, "#858585", 9.5));
            rowGrid.Children.Add(textStack);
            Grid.SetColumn(textStack, 1);

            var key = Keycap(shortcut);
            rowGrid.Children.Add(key);
            Grid.SetColumn(key, 2);

            return new Border
            {
                Background = selected ? Brush("#094771") : Brushes.Transparent,
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 3),
                Child = rowGrid
            };
        }

        private static AvaloniaShapePath SquiggleLine(double width, string hex)
        {
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(0, 3), false);
                for (double x = 0; x < width; x += 6)
                {
                    ctx.LineTo(new Point(x + 3, 0));
                    ctx.LineTo(new Point(x + 6, 3));
                }
            }
            return new AvaloniaShapePath
            {
                Width = width,
                Height = 4,
                Data = geo,
                Stroke = Brush(hex),
                StrokeThickness = 1.2,
                Margin = new Thickness(40, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
        }

        private static Border SparklineChart(double[] normalizedValues, string strokeHex, double width, double height)
        {
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                double stepX = normalizedValues.Length > 1 ? width / (normalizedValues.Length - 1) : width;
                ctx.BeginFigure(new Point(0, height - (normalizedValues[0] * height)), false);
                for (int i = 1; i < normalizedValues.Length; i++)
                {
                    ctx.LineTo(new Point(i * stepX, height - (normalizedValues[i] * height)));
                }
            }
            return new Border
            {
                Background = Brush("#141414"),
                BorderBrush = Brush("#2D2D2D"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4),
                Child = new AvaloniaShapePath
                {
                    Width = width,
                    Height = height,
                    Data = geo,
                    Stroke = Brush(strokeHex),
                    StrokeThickness = 1.8
                }
            };
        }
    }
}
