using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SpanCoder.Contracts;
using SpanCoder.Shell;
using Xunit;

namespace SpanCoder.Tests
{
    public class UiHelpSystemTests
    {
        private static readonly string[] ExpectedTopicIds =
        {
            "welcome-tour",
            "quick-start",
            "editor-basics",
            "split-panes",
            "find-replace",
            "command-palette",
            "vim-mode",
            "git-source-control",
            "debugging-dap",
            "lsp-diagnostics",
            "terminal-output-perf",
            "nuget-and-build",
            "ai-agent",
            "extensions",
            "remote-and-collab",
            "hardware-micropython",
            "shortcuts-reference",
            "settings-themes"
        };

        private static readonly string[] MojibakeMarkers =
        {
            "\uFFFD",
            "\u00C3\u00A2",
            "\u00C3\u00A9",
            "\u00C3\u20AC",
            "\u00E2\u20AC",
            "\u00EF\u00BB\u00BF",
            "\u00F0\u0178"
        };

        private static IReadOnlyList<CommandDescriptor> GetShellCommands()
        {
            Type registryType = typeof(ShellWindow).Assembly.GetType("SpanCoder.Contracts.GeneratedCommandRegistry", throwOnError: true)!;
            FieldInfo commandsField = registryType.GetField("Commands", BindingFlags.Public | BindingFlags.Static)!;
            return (IReadOnlyList<CommandDescriptor>)commandsField.GetValue(null)!;
        }

        private static void AssertNoMojibake(string? text, string context)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            foreach (string marker in MojibakeMarkers)
            {
                Assert.False(text.Contains(marker, StringComparison.Ordinal),
                    $"Mojibake marker found in {context}: '{text}'");
            }
        }

        private static T FindByAutomationId<T>(Visual root, string automationId) where T : Control
        {
            T? match = root.GetVisualDescendants()
                .OfType<T>()
                .FirstOrDefault(c => string.Equals(AutomationProperties.GetAutomationId(c), automationId, StringComparison.Ordinal));
            Assert.NotNull(match);
            return match!;
        }

        private static void ClickButton(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        private static void PressKey(Window window, Key key, KeyModifiers modifiers = KeyModifiers.None)
        {
            window.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = key,
                KeyModifiers = modifiers,
                Source = window
            });
            Dispatcher.UIThread.RunJobs();
        }

        private static ShellWindow CreateInitializedShell(bool show = true)
        {
            var shell = new ShellWindow
            {
                Width = 1280,
                Height = 800
            };
            shell.InitializeLayout();
            if (show)
            {
                shell.Show();
                shell.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
            }
            return shell;
        }

        [Fact]
        public void HelpTopicsCatalog_ContainsAll18CanonicalTopicsWithValidSectionsRelatedIdsAndCommands()
        {
            var topics = HelpTopicsCatalog.AllTopics;
            Assert.Equal(18, topics.Count);

            var idSet = topics.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(18, idSet.Count);
            foreach (string expectedId in ExpectedTopicIds)
            {
                Assert.Contains(expectedId, idSet);
                Assert.Equal(expectedId, HelpTopicsCatalog.GetById(expectedId).Id);
            }

            Assert.Equal("welcome-tour", HelpTopicsCatalog.GetById(null).Id);
            Assert.Equal("welcome-tour", HelpTopicsCatalog.GetById("non-existent-topic-xyz").Id);

            var validCommandIds = GetShellCommands()
                .Select(c => c.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var topic in topics)
            {
                Assert.False(string.IsNullOrWhiteSpace(topic.Title));
                Assert.False(string.IsNullOrWhiteSpace(topic.Category));
                Assert.Contains(topic.Category, HelpTopicsCatalog.Categories);
                Assert.False(string.IsNullOrWhiteSpace(topic.Summary));
                Assert.False(string.IsNullOrWhiteSpace(topic.IllustrationCaption));
                Assert.True(topic.Sections.Count >= 2, $"Topic '{topic.Id}' must have >= 2 sections");
                Assert.True(topic.Keywords.Count >= 2, $"Topic '{topic.Id}' must have >= 2 keywords");
                Assert.NotEmpty(topic.RelatedTopicIds);

                AssertNoMojibake(topic.Title, $"{topic.Id}.Title");
                AssertNoMojibake(topic.Summary, $"{topic.Id}.Summary");
                AssertNoMojibake(topic.IllustrationCaption, $"{topic.Id}.Caption");

                foreach (var section in topic.Sections)
                {
                    Assert.False(string.IsNullOrWhiteSpace(section.Heading));
                    Assert.False(string.IsNullOrWhiteSpace(section.Body));
                    AssertNoMojibake(section.Heading, $"{topic.Id}.Section.Heading");
                    AssertNoMojibake(section.Body, $"{topic.Id}.Section.Body");
                    AssertNoMojibake(section.Tip, $"{topic.Id}.Section.Tip");
                    AssertNoMojibake(section.CodeExample, $"{topic.Id}.Section.CodeExample");
                    if (section.Bullets != null)
                    {
                        foreach (string bullet in section.Bullets)
                        {
                            AssertNoMojibake(bullet, $"{topic.Id}.Section.Bullet");
                        }
                    }
                }

                foreach (string relId in topic.RelatedTopicIds)
                {
                    Assert.Contains(relId, idSet);
                    Assert.NotEqual(topic.Id, relId);
                }

                if (!string.IsNullOrWhiteSpace(topic.TryItCommandId))
                {
                    Assert.Contains(topic.TryItCommandId, validCommandIds);
                }
            }
        }

        [Fact]
        public void HelpTopicsCatalog_Search_RanksMatchesHandlesEmptyAndNoMatch()
        {
            Assert.Equal(18, HelpTopicsCatalog.Search(null).Count);
            Assert.Equal(18, HelpTopicsCatalog.Search("   ").Count);

            var debugMatches = HelpTopicsCatalog.Search("debugging");
            Assert.NotEmpty(debugMatches);
            Assert.Equal("debugging-dap", debugMatches[0].Id);

            var uf2Matches = HelpTopicsCatalog.Search("uf2");
            Assert.Contains(uf2Matches, t => t.Id == "hardware-micropython");

            var shortcutMatches = HelpTopicsCatalog.Search("shortcuts");
            Assert.Contains(shortcutMatches, t => t.Id == "shortcuts-reference");

            Assert.Empty(HelpTopicsCatalog.Search("zzznomatchxyz999"));
        }

        [AvaloniaFact]
        public void HelpIllustrationFactory_BuildsAll14KindsWithPositiveNonZeroBounds()
        {
            HelpIllustrationKind[] kinds = Enum.GetValues<HelpIllustrationKind>();
            Assert.Equal(14, kinds.Length);

            foreach (HelpIllustrationKind kind in kinds)
            {
                string caption = $"Illustration test caption for {kind}";
                Control card = HelpIllustrationFactory.Build(kind, caption);
                var hostWindow = new Window
                {
                    Width = 720,
                    Height = 320,
                    Content = new Border
                    {
                        Padding = new Thickness(16),
                        Child = card
                    }
                };

                try
                {
                    hostWindow.Show();
                    hostWindow.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    Assert.True(card.Bounds.Width > 100 && card.Bounds.Height > 100,
                        $"Illustration {kind} card bounds must be non-trivial, got {card.Bounds}");

                    var visibleTexts = card.GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Where(tb => tb.IsVisible && !string.IsNullOrWhiteSpace(tb.Text))
                        .ToList();
                    Assert.NotEmpty(visibleTexts);
                    Assert.Contains(visibleTexts, tb => string.Equals(tb.Text, caption, StringComparison.Ordinal));

                    foreach (TextBlock tb in visibleTexts)
                    {
                        AssertNoMojibake(tb.Text, $"Illustration.{kind}");
                        Assert.True(tb.Bounds.Width > 0 && tb.Bounds.Height > 0,
                            $"Illustration {kind} text '{tb.Text}' laid out with zero bounds: {tb.Bounds}");
                    }
                }
                finally
                {
                    hostWindow.Close();
                }
            }
        }

        [AvaloniaFact]
        public void HelpWindow_DefaultAndExplicitTopic_HasRequiredAutomationIdsAndCatalogList()
        {
            var help = new HelpWindow();
            try
            {
                help.Show();
                help.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("welcome-tour", help.CurrentTopicId);
                Assert.Equal(980, help.Width);
                Assert.Equal(680, help.Height);
                Assert.Equal("Help.Window", AutomationProperties.GetAutomationId(help));

                TextBox searchBox = FindByAutomationId<TextBox>(help, "Help.SearchBox");
                ListBox topicList = FindByAutomationId<ListBox>(help, "Help.TopicList");
                Button backBtn = FindByAutomationId<Button>(help, "Help.BackButton");
                Button fwdBtn = FindByAutomationId<Button>(help, "Help.ForwardButton");
                TextBlock titleBlock = FindByAutomationId<TextBlock>(help, "Help.ContentTitle");
                Button closeBtn = FindByAutomationId<Button>(help, "Help.CloseButton");

                Assert.NotNull(searchBox);
                Assert.False(backBtn.IsEnabled);
                Assert.False(fwdBtn.IsEnabled);
                Assert.True(closeBtn.Bounds.Width > 0 && closeBtn.Bounds.Height > 0);
                Assert.Equal(HelpTopicsCatalog.GetById("welcome-tour").Title, titleBlock.Text);

                Assert.Equal(18, topicList.Items.Count);
                foreach (var topic in HelpTopicsCatalog.AllTopics)
                {
                    bool hasNamedItem = topicList.Items
                        .OfType<ListBoxItem>()
                        .Any(item => string.Equals(AutomationProperties.GetName(item), topic.Title, StringComparison.Ordinal));
                    Assert.True(hasNamedItem, $"TopicList missing named ListBoxItem for '{topic.Title}'");
                }
            }
            finally
            {
                help.Close();
                HelpWindow.CloseActiveHelpWindow();
            }
        }

        [AvaloniaFact]
        public void HelpWindow_LiveSearchFilteringAndClear_UpdatesTopicListAndBadge()
        {
            var help = new HelpWindow();
            try
            {
                help.Show();
                help.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                ListBox topicList = FindByAutomationId<ListBox>(help, "Help.TopicList");
                Button clearBtn = FindByAutomationId<Button>(help, "Help.ClearSearchButton");
                Assert.False(clearBtn.IsVisible);

                help.SetSearchQuery("debugging");
                Dispatcher.UIThread.RunJobs();
                Assert.True(clearBtn.IsVisible);
                Assert.InRange(topicList.Items.Count, 1, 17);
                Assert.Contains(topicList.Items.OfType<ListBoxItem>(),
                    i => string.Equals(i.Tag as string, "debugging-dap", StringComparison.Ordinal));

                help.SetSearchQuery("zzznomatchxyz999");
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(topicList.Items);

                ClickButton(clearBtn);
                Assert.False(clearBtn.IsVisible);
                Assert.Equal(18, topicList.Items.Count);
            }
            finally
            {
                help.Close();
                HelpWindow.CloseActiveHelpWindow();
            }
        }

        [AvaloniaFact]
        public void HelpWindow_BackForwardAndSeeAlsoNavigation_TracksHistoryProperly()
        {
            var help = new HelpWindow("welcome-tour");
            try
            {
                help.Show();
                help.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                Button backBtn = FindByAutomationId<Button>(help, "Help.BackButton");
                Button fwdBtn = FindByAutomationId<Button>(help, "Help.ForwardButton");
                TextBlock titleBlock = FindByAutomationId<TextBlock>(help, "Help.ContentTitle");

                Assert.False(backBtn.IsEnabled);
                Assert.False(fwdBtn.IsEnabled);

                // Click first "See Also" button in the rendered content
                string expectedRelId = HelpTopicsCatalog.GetById("welcome-tour").RelatedTopicIds[0];
                Button relatedBtn = help.GetVisualDescendants()
                    .OfType<Button>()
                    .First(b => string.Equals(b.Tag as string, expectedRelId, StringComparison.Ordinal));
                ClickButton(relatedBtn);

                Assert.Equal(expectedRelId, help.CurrentTopicId);
                Assert.True(backBtn.IsEnabled);
                Assert.False(fwdBtn.IsEnabled);

                help.NavigateToTopic("git-source-control");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("git-source-control", help.CurrentTopicId);
                Assert.Equal(HelpTopicsCatalog.GetById("git-source-control").Title,
                    FindByAutomationId<TextBlock>(help, "Help.ContentTitle").Text);

                ClickButton(backBtn);
                Assert.Equal(expectedRelId, help.CurrentTopicId);
                Assert.True(fwdBtn.IsEnabled);

                ClickButton(backBtn);
                Assert.Equal("welcome-tour", help.CurrentTopicId);
                Assert.False(backBtn.IsEnabled);
                Assert.True(fwdBtn.IsEnabled);

                ClickButton(fwdBtn);
                Assert.Equal(expectedRelId, help.CurrentTopicId);

                Assert.NotNull(titleBlock);
            }
            finally
            {
                help.Close();
                HelpWindow.CloseActiveHelpWindow();
            }
        }

        [AvaloniaFact]
        public void HelpWindow_ShortcutsReference_ReflectsLiveKeybindingsChanges()
        {
            var command = GetShellCommands().First(c => !string.IsNullOrWhiteSpace(c.DefaultShortcut));
            HelpWindow? help = null;
            try
            {
                KeybindingsManager.SetShortcut(command.Id, "Ctrl+Shift+Y");
                help = new HelpWindow("shortcuts-reference");
                help.Show();
                help.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                bool foundCustomInitial = help.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(tb => string.Equals(tb.Text, "Ctrl+Shift+Y", StringComparison.Ordinal));
                Assert.True(foundCustomInitial, "Expected live custom keybinding 'Ctrl+Shift+Y' in shortcuts-reference");

                // Mutate while open and confirm KeybindingsChanged re-renders live
                KeybindingsManager.SetShortcut(command.Id, "Ctrl+Alt+K");
                Dispatcher.UIThread.RunJobs();

                bool foundUpdated = help.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(tb => string.Equals(tb.Text, "Ctrl+Alt+K", StringComparison.Ordinal));
                Assert.True(foundUpdated, "Expected live keybinding update 'Ctrl+Alt+K' in open HelpWindow");
            }
            finally
            {
                KeybindingsManager.ResetShortcut(command.Id);
                help?.Close();
                HelpWindow.CloseActiveHelpWindow();
            }
        }

        [AvaloniaFact]
        public void HelpWindow_TryItButton_DispatchesCommandOnShellWindow()
        {
            ShellWindow? shell = null;
            HelpWindow? help = null;
            try
            {
                shell = CreateInitializedShell(show: true);
                Assert.False(shell.CommandPalette.IsVisible);

                help = new HelpWindow("command-palette", shell, "Command Palette");
                help.Show();
                help.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                Button tryItBtn = FindByAutomationId<Button>(help, "Help.TryItButton");
                ClickButton(tryItBtn);

                Assert.True(shell.CommandPalette.IsVisible, "Clicking Help.TryItButton on 'command-palette' should open ShellWindow.CommandPalette");
            }
            finally
            {
                help?.Close();
                HelpWindow.CloseActiveHelpWindow();
                shell?.Close();
            }
        }

        [AvaloniaFact]
        public void HelpWindow_SingletonShowTopic_ReusesWindow_AndCloseActiveCloses()
        {
            HelpWindow.CloseActiveHelpWindow();
            ShellWindow? shell = null;
            try
            {
                shell = CreateInitializedShell(show: true);

                HelpWindow w1 = HelpWindow.ShowTopic(shell, "editor-basics", shell, "Editor");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("editor-basics", w1.CurrentTopicId);
                Assert.True(w1.IsVisible);

                HelpWindow w2 = HelpWindow.ShowTopic(shell, "ai-agent", shell, "AI Chat");
                Dispatcher.UIThread.RunJobs();
                Assert.Same(w1, w2);
                Assert.Equal("ai-agent", w2.CurrentTopicId);
                bool hasContextPill = w2.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(tb => tb.IsVisible && string.Equals(tb.Text, "Context: AI Chat", StringComparison.Ordinal));
                Assert.True(hasContextPill);

                HelpWindow.CloseActiveHelpWindow();
                Dispatcher.UIThread.RunJobs();
                Assert.Null(HelpWindow.ActiveInstance);

                HelpWindow w3 = HelpWindow.ShowTopic(shell, "vim-mode", shell, "Vim Mode");
                Dispatcher.UIThread.RunJobs();
                Assert.NotSame(w1, w3);
                Assert.Equal("vim-mode", w3.CurrentTopicId);
            }
            finally
            {
                HelpWindow.CloseActiveHelpWindow();
                shell?.Close();
            }
        }

        [AvaloniaFact]
        public void HelpWindow_EscapeAndCloseButton_CloseWindow()
        {
            var help1 = new HelpWindow("quick-start");
            bool closed1 = false;
            help1.Closed += (_, _) => closed1 = true;
            try
            {
                help1.Show();
                Dispatcher.UIThread.RunJobs();
                PressKey(help1, Key.Escape);
                Assert.True(closed1);
            }
            finally
            {
                if (!closed1) help1.Close();
            }

            var help2 = new HelpWindow("quick-start");
            bool closed2 = false;
            help2.Closed += (_, _) => closed2 = true;
            try
            {
                help2.Show();
                help2.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                ClickButton(FindByAutomationId<Button>(help2, "Help.CloseButton"));
                Assert.True(closed2);
            }
            finally
            {
                if (!closed2) help2.Close();
                HelpWindow.CloseActiveHelpWindow();
            }
        }

        [AvaloniaFact]
        public void ShellWindow_F1CommandAndContextResolver_OpensContextualAndCleansUpHelpWindow()
        {
            HelpWindow.CloseActiveHelpWindow();
            string originalVim = SettingsManager.Get("editor.vimEnabled");
            ShellWindow? shell = null;
            try
            {
                shell = CreateInitializedShell(show: true);

                // Default context (Explorer + default Terminal does not shadow Workspace Tour)
                Assert.Equal("welcome-tour", shell.ResolveContextualHelpTopicId());
                Assert.Equal("Workspace Tour", shell.ResolveContextualHelpLabel());

                // Find/Replace Overlay
                shell._activePane!.ShowFindReplace(false);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("find-replace", shell.ResolveContextualHelpTopicId());
                shell._activePane.FindReplaceOverlay!.IsVisible = false;

                // Sidebar tabs (Source Control, Debug, Extensions, AI Chat)
                if (shell._sidebarCol.Width.Value <= 0)
                {
                    shell.ToggleSidebar();
                }
                shell._sidebarTabControl.SelectedIndex = 1;
                Assert.Equal("git-source-control", shell.ResolveContextualHelpTopicId());
                shell._sidebarTabControl.SelectedIndex = 2;
                Assert.Equal("debugging-dap", shell.ResolveContextualHelpTopicId());
                shell._sidebarTabControl.SelectedIndex = 3;
                Assert.Equal("extensions", shell.ResolveContextualHelpTopicId());
                shell._sidebarTabControl.SelectedIndex = 4;
                Assert.Equal("ai-agent", shell.ResolveContextualHelpTopicId());
                shell._sidebarTabControl.SelectedIndex = 0;

                // Bottom panel tabs (Output=1, Performance=2, Serial REPL=3, Find Results=4)
                if (!shell._bottomTabControl.IsVisible)
                {
                    shell.ToggleBottomPanel();
                }
                shell._bottomTabControl.SelectedIndex = 1;
                Assert.Equal("terminal-output-perf", shell.ResolveContextualHelpTopicId());
                shell._bottomTabControl.SelectedIndex = 2;
                Assert.Equal("terminal-output-perf", shell.ResolveContextualHelpTopicId());
                shell._bottomTabControl.SelectedIndex = 3;
                Assert.Equal("hardware-micropython", shell.ResolveContextualHelpTopicId());
                shell._bottomTabControl.SelectedIndex = 4;
                Assert.Equal("find-replace", shell.ResolveContextualHelpTopicId());
                shell._bottomTabControl.SelectedIndex = 0;

                // Vim Mode & Split Panes
                SettingsManager.Set("editor.vimEnabled", "true");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("vim-mode", shell.ResolveContextualHelpTopicId());
                SettingsManager.Set("editor.vimEnabled", "false");
                Dispatcher.UIThread.RunJobs();

                shell.SplitActivePane(horizontal: true);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("split-panes", shell.ResolveContextualHelpTopicId());

                // Command Palette has overlay precedence and Help.Open launches contextual HelpWindow
                shell.CommandPalette.Show(GetShellCommands());
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("command-palette", shell.ResolveContextualHelpTopicId());

                shell.ExecuteHelpTryItCommand("Help.Open");
                Dispatcher.UIThread.RunJobs();

                Assert.NotNull(HelpWindow.ActiveInstance);
                Assert.Equal("command-palette", HelpWindow.ActiveInstance!.CurrentTopicId);

                // Closing ShellWindow must close active HelpWindow cleanly
                shell.Close();
                shell = null;
                Dispatcher.UIThread.RunJobs();
                Assert.Null(HelpWindow.ActiveInstance);
            }
            finally
            {
                SettingsManager.Set("editor.vimEnabled", originalVim);
                HelpWindow.CloseActiveHelpWindow();
                shell?.Close();
            }
        }

        [AvaloniaFact]
        public void Dialogs_HelpButtonAndF1Shortcut_OpenContextualHelpTopics()
        {
            HelpWindow.CloseActiveHelpWindow();
            ShellWindow? shell = null;
            string tempDir = Path.Combine(Path.GetTempPath(), $"spancoder_help_dlg_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string dummyCsproj = Path.Combine(tempDir, "HelpSample.csproj");
            File.WriteAllText(dummyCsproj, "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");

            try
            {
                shell = CreateInitializedShell(show: true);

                // 1. SettingsWindow (General -> settings-themes, Keyboard Shortcuts -> shortcuts-reference)
                var settings = new SettingsWindow(shell);
                try
                {
                    settings.Show();
                    settings.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    Button helpBtn = FindByAutomationId<Button>(settings, "Settings.HelpButton");
                    Assert.True(helpBtn.Bounds.Width > 0 && helpBtn.Bounds.Height > 0);
                    ClickButton(helpBtn);
                    Assert.Equal("settings-themes", HelpWindow.ActiveInstance?.CurrentTopicId);
                    HelpWindow.CloseActiveHelpWindow();

                    ListBox catList = settings.GetVisualDescendants().OfType<ListBox>().First();
                    catList.SelectedItem = "Keyboard Shortcuts";
                    Dispatcher.UIThread.RunJobs();
                    PressKey(settings, Key.F1);
                    Assert.Equal("shortcuts-reference", HelpWindow.ActiveInstance?.CurrentTopicId);
                    HelpWindow.CloseActiveHelpWindow();
                }
                finally
                {
                    settings.Close();
                }

                // 2. FindReplaceFilesWindow
                var findReplace = new FindReplaceFilesWindow(shell, false);
                try
                {
                    VerifyDialogHelp(findReplace, "FindFiles.HelpButton", "find-replace");
                }
                finally
                {
                    findReplace.Close();
                }

                // 3. CollabSetupWindow
                var collab = new CollabSetupWindow(isHost: true);
                try
                {
                    VerifyDialogHelp(collab, "Collab.HelpButton", "remote-and-collab");
                }
                finally
                {
                    collab.Close();
                }

                // 4. HardwareDeployWindow
                var hwDeploy = new HardwareDeployWindow(shell);
                try
                {
                    VerifyDialogHelp(hwDeploy, "HardwareDeploy.HelpButton", "hardware-micropython");
                }
                finally
                {
                    hwDeploy.Close();
                }

                // 5. NuGetManagerWindow
                var nuget = new NuGetManagerWindow(dummyCsproj, shell);
                try
                {
                    VerifyDialogHelp(nuget, "NuGet.HelpButton", "nuget-and-build");
                }
                finally
                {
                    nuget.Close();
                }

                // 6. InstallMicroPythonWindow
                var microPython = new InstallMicroPythonWindow();
                try
                {
                    VerifyDialogHelp(microPython, "MicroPython.HelpButton", "hardware-micropython");
                }
                finally
                {
                    microPython.Close();
                }
            }
            finally
            {
                HelpWindow.CloseActiveHelpWindow();
                shell?.Close();
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, true); } catch { /* best-effort cleanup */ }
                }
            }
        }

        private static void VerifyDialogHelp(Window dialog, string helpButtonAutomationId, string expectedTopicId)
        {
            dialog.Show();
            dialog.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Button helpBtn = FindByAutomationId<Button>(dialog, helpButtonAutomationId);
            Assert.True(helpBtn.Bounds.Width > 0 && helpBtn.Bounds.Height > 0,
                $"{helpButtonAutomationId} must have positive bounds, got {helpBtn.Bounds}");

            ClickButton(helpBtn);
            Assert.NotNull(HelpWindow.ActiveInstance);
            Assert.Equal(expectedTopicId, HelpWindow.ActiveInstance!.CurrentTopicId);
            HelpWindow.CloseActiveHelpWindow();
            Dispatcher.UIThread.RunJobs();

            PressKey(dialog, Key.F1);
            Assert.NotNull(HelpWindow.ActiveInstance);
            Assert.Equal(expectedTopicId, HelpWindow.ActiveInstance!.CurrentTopicId);
            HelpWindow.CloseActiveHelpWindow();
            Dispatcher.UIThread.RunJobs();
        }

        [AvaloniaFact]
        public void HelpWindow_SkiaVisualRender_ProducesRichDistinctPixelsAndOptionalScreenshots()
        {
            var help = new HelpWindow("welcome-tour", null, "Workspace Tour");
            try
            {
                help.Show();
                help.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                using WriteableBitmap? frame = help.CaptureRenderedFrame();
                Assert.NotNull(frame);
                Assert.Equal(980, frame!.PixelSize.Width);
                Assert.Equal(680, frame.PixelSize.Height);

                var (distinctColors, hasBrightText, sidebarAvgLuma, contentAvgLuma) = AnalyzeHelpFrame(frame!);
                Assert.True(distinctColors >= 15, $"Expected rich Help Center render, got {distinctColors} distinct colors");
                Assert.True(hasBrightText, "Expected bright legible typography pixels in Help Center");
                Assert.True(sidebarAvgLuma > 10 && contentAvgLuma > 10,
                    $"Expected dark-IDE non-black content (sidebar={sidebarAvgLuma:F1}, content={contentAvgLuma:F1})");

                string? exportDir = Environment.GetEnvironmentVariable("SPANCODER_AUDIT_SCREENSHOT_DIR");
                if (!string.IsNullOrWhiteSpace(exportDir))
                {
                    Directory.CreateDirectory(exportDir);
                    frame.Save(Path.Combine(exportDir, "help_welcome_tour.png"));

                    SaveTopicScreenshot(help, "editor-basics", Path.Combine(exportDir, "help_editor_basics.png"));
                    SaveTopicScreenshot(help, "ai-agent", Path.Combine(exportDir, "help_ai_agent.png"));
                    SaveTopicScreenshot(help, "hardware-micropython", Path.Combine(exportDir, "help_hardware.png"));
                }
            }
            finally
            {
                help.Close();
                HelpWindow.CloseActiveHelpWindow();
            }
        }

        private static void SaveTopicScreenshot(HelpWindow help, string topicId, string outPath)
        {
            help.NavigateToTopic(topicId);
            help.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            using WriteableBitmap? frame = help.CaptureRenderedFrame();
            if (frame != null)
            {
                frame.Save(outPath);
            }
        }

        private static (int DistinctColors, bool HasBrightText, double SidebarAvgLuma, double ContentAvgLuma) AnalyzeHelpFrame(
            WriteableBitmap frame)
        {
            using var fb = frame.Lock();
            int w = fb.Size.Width;
            int h = fb.Size.Height;
            int stride = fb.RowBytes;
            byte[] buf = new byte[stride * h];
            Marshal.Copy(fb.Address, buf, 0, buf.Length);

            var uniqueColors = new HashSet<int>();
            bool hasBrightText = false;
            double sideLuma = 0;
            int sideCount = 0;
            double bodyLuma = 0;
            int bodyCount = 0;

            for (int y = 0; y < h; y += 2)
            {
                int rowOffset = y * stride;
                for (int x = 0; x < w; x += 2)
                {
                    int idx = rowOffset + x * 4;
                    byte b = buf[idx];
                    byte g = buf[idx + 1];
                    byte r = buf[idx + 2];
                    byte a = buf[idx + 3];

                    int packed = (b << 24) | (g << 16) | (r << 8) | a;
                    uniqueColors.Add(packed);

                    double luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                    if (a > 200 && luma > 150.0)
                    {
                        hasBrightText = true;
                    }

                    if (y >= 60 && y <= 620)
                    {
                        if (x >= 16 && x <= 230)
                        {
                            sideLuma += luma;
                            sideCount++;
                        }
                        else if (x >= 280 && x <= 930)
                        {
                            bodyLuma += luma;
                            bodyCount++;
                        }
                    }
                }
            }

            return (
                uniqueColors.Count,
                hasBrightText,
                sideCount > 0 ? sideLuma / sideCount : 0,
                bodyCount > 0 ? bodyLuma / bodyCount : 0);
        }
    }
}
