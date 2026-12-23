using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using SpanCoder.Contracts;
using SpanCoder.Shell;
using Xunit;

namespace SpanCoder.Tests
{
    public class UiDialogsAndFormsTests
    {
        private static string CreateTempDirectory(string prefix)
        {
            string dir = Path.Combine(Path.GetTempPath(), $"spancoder_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void DeleteDirectorySafe(string dir)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup in test teardown
            }
        }

        private static ShellWindow CreateInitializedShell(string? workspaceDir = null)
        {
            var shell = new ShellWindow();
            shell.InitializeLayout();
            if (!string.IsNullOrEmpty(workspaceDir))
            {
                var tree = shell.GetLogicalDescendants().OfType<SidebarFileTree>().FirstOrDefault();
                Assert.NotNull(tree);
                tree!.SetRootPath(workspaceDir);
            }
            return shell;
        }

        private static void CloseShellCleanly(ShellWindow? shell)
        {
            if (shell == null) return;
            try
            {
                foreach (var doc in shell.GetDeduplicatedDirtyDocuments())
                {
                    doc.IsDirty = false;
                }
                shell.DisposeUiResources();
                shell.Close();
                Dispatcher.UIThread.RunJobs();
            }
            catch
            {
                // Best-effort cleanup in test teardown
            }
        }

        private static void ClickButton(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        private static void RaiseKeyUp(Interactive target, Key key, KeyModifiers modifiers = KeyModifiers.None)
        {
            target.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyUpEvent,
                Key = key,
                KeyModifiers = modifiers,
                Route = RoutingStrategies.Bubble
            });
        }

        private static void RaiseKeyDown(Interactive target, Key key, KeyModifiers modifiers = KeyModifiers.None)
        {
            target.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = key,
                KeyModifiers = modifiers,
                Route = RoutingStrategies.Bubble
            });
        }

        private static void RaiseLeftPointerPress(Control target)
        {
            var args = new PointerPressedEventArgs(
                target,
                new Pointer(0, PointerType.Mouse, true),
                target,
                new Point(1, 1),
                0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None);
            target.RaiseEvent(args);
        }

        private static CommandDescriptor[] GetShellCommands()
        {
            var registryType = typeof(ShellWindow).Assembly.GetType("SpanCoder.Contracts.GeneratedCommandRegistry", throwOnError: true)!;
            return (CommandDescriptor[])registryType.GetField("Commands")!.GetValue(null)!;
        }

        private static (ListBox CategoryList, TextBox SearchBox, StackPanel SettingsContainer) GetSettingsParts(SettingsWindow win)
        {
            var mainGrid = win.Content as Grid;
            Assert.NotNull(mainGrid);

            var searchBorder = mainGrid!.Children.OfType<Border>().First();
            var searchBox = searchBorder.Child as TextBox;
            Assert.NotNull(searchBox);

            var contentGrid = mainGrid.Children.OfType<Grid>().First();
            var categoryList = contentGrid.Children.OfType<ListBox>().First();
            var scroll = contentGrid.Children.OfType<ScrollViewer>().First();
            var settingsContainer = scroll.Content as StackPanel;
            Assert.NotNull(settingsContainer);

            return (categoryList, searchBox!, settingsContainer!);
        }

        private static List<string> GetRenderedSettingIds(StackPanel settingsContainer)
        {
            return settingsContainer.Children
                .OfType<StackPanel>()
                .Select(sp => sp.Children.OfType<TextBlock>().Skip(1).FirstOrDefault()?.Text ?? "")
                .Where(id => !string.IsNullOrEmpty(id))
                .ToList();
        }

        private static StackPanel FindSettingPanelById(StackPanel settingsContainer, string settingId)
        {
            var panel = settingsContainer.Children
                .OfType<StackPanel>()
                .FirstOrDefault(sp => sp.Children.OfType<TextBlock>().Skip(1).FirstOrDefault()?.Text == settingId);
            Assert.NotNull(panel);
            return panel!;
        }

        // -----------------------------------------------------------------
        // 1. SettingsWindow & SettingsManager
        // -----------------------------------------------------------------

        [AvaloniaFact]
        public void SettingsWindow_CategoriesAndControls_FilterAndPersistCleanly()
        {
            const string extPrefix = "uitestext";
            const string extBoolId = extPrefix + ".enableFeature";
            const string extStrId = extPrefix + ".endpointUrl";

            string origVim = SettingsManager.Get("editor.vimEnabled");
            string origTabSize = SettingsManager.Get("editor.tabSize");
            string origStatusBar = SettingsManager.Get("workbench.statusBarVisible");
            string origAiProvider = SettingsManager.Get("ai.provider");

            SettingsManager.RegisterExtensionSetting(new SettingDescriptor(extBoolId, "UI Test Ext Toggle", "boolean", "false"));
            SettingsManager.RegisterExtensionSetting(new SettingDescriptor(extStrId, "UI Test Ext Endpoint", "string", "https://example.invalid"));

            var settingsWindow = new SettingsWindow();
            try
            {
                settingsWindow.Show();
                Dispatcher.UIThread.RunJobs();

                var (categoryList, _, container) = GetSettingsParts(settingsWindow);

                var categories = categoryList.ItemsSource?.Cast<string>().ToList();
                Assert.NotNull(categories);
                Assert.Equal(
                    new[] { "All", "Text Editor", "Workbench", "AI Settings", "Extensions", "Keyboard Shortcuts", "Hardware Debugging" },
                    categories!);

                // "All" shows all built-ins + extension settings
                categoryList.SelectedItem = "All";
                Dispatcher.UIThread.RunJobs();
                var allIds = GetRenderedSettingIds(container);
                Assert.Contains("editor.fontSize", allIds);
                Assert.Contains("workbench.theme", allIds);
                Assert.Contains("ai.provider", allIds);
                Assert.Contains("liveUnitTesting.enabled", allIds);
                Assert.Contains(extBoolId, allIds);
                Assert.Contains(extStrId, allIds);

                // "Text Editor" category
                categoryList.SelectedItem = "Text Editor";
                Dispatcher.UIThread.RunJobs();
                var editorIds = GetRenderedSettingIds(container);
                Assert.NotEmpty(editorIds);
                Assert.All(editorIds, id => Assert.StartsWith("editor.", id, StringComparison.OrdinalIgnoreCase));
                Assert.Contains("editor.vimEnabled", editorIds);
                Assert.Contains("editor.tabSize", editorIds);

                // Toggle CheckBox -> persists immediately via SettingsManager
                var vimPanel = FindSettingPanelById(container, "editor.vimEnabled");
                var vimCheck = vimPanel.Children.OfType<CheckBox>().FirstOrDefault();
                Assert.NotNull(vimCheck);
                bool targetVim = !(vimCheck!.IsChecked == true);
                vimCheck.IsChecked = targetVim;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(targetVim ? "true" : "false", SettingsManager.Get("editor.vimEnabled"));

                // Edit TextBox saves on TextChanged when valid, rejects invalid integer bounds
                var tabPanel = FindSettingPanelById(container, "editor.tabSize");
                var tabBox = tabPanel.Children.OfType<TextBox>().FirstOrDefault();
                Assert.NotNull(tabBox);
                tabBox!.Text = "abc";
                Dispatcher.UIThread.RunJobs();
                Assert.NotEqual("abc", SettingsManager.Get("editor.tabSize"));
                Assert.Contains(tabPanel.Children.OfType<TextBlock>(), tb => tb.IsVisible && (tb.Text ?? "").Contains("integer", StringComparison.OrdinalIgnoreCase));

                tabBox.Text = "2";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("2", SettingsManager.Get("editor.tabSize"));
                Assert.DoesNotContain(tabPanel.Children.OfType<TextBlock>(), tb => tb.IsVisible && (tb.Text ?? "").Contains("integer", StringComparison.OrdinalIgnoreCase));

                // "Workbench" category
                categoryList.SelectedItem = "Workbench";
                Dispatcher.UIThread.RunJobs();
                var wbIds = GetRenderedSettingIds(container);
                Assert.NotEmpty(wbIds);
                Assert.All(wbIds, id => Assert.StartsWith("workbench.", id, StringComparison.OrdinalIgnoreCase));
                var sbPanel = FindSettingPanelById(container, "workbench.statusBarVisible");
                var sbCheck = sbPanel.Children.OfType<CheckBox>().First();
                sbCheck.IsChecked = false;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("false", SettingsManager.Get("workbench.statusBarVisible"));

                // "AI Settings" category: API keys must be masked with PasswordChar = '•'
                categoryList.SelectedItem = "AI Settings";
                Dispatcher.UIThread.RunJobs();
                var aiIds = GetRenderedSettingIds(container);
                Assert.NotEmpty(aiIds);
                Assert.All(aiIds, id => Assert.StartsWith("ai.", id, StringComparison.OrdinalIgnoreCase));
                var openaiKeyBox = FindSettingPanelById(container, "ai.openai.apikey").Children.OfType<TextBox>().First();
                var geminiKeyBox = FindSettingPanelById(container, "ai.gemini.apikey").Children.OfType<TextBox>().First();
                var ollamaKeyBox = FindSettingPanelById(container, "ai.ollama.apikey").Children.OfType<TextBox>().First();
                Assert.Equal('•', openaiKeyBox.PasswordChar);
                Assert.Equal('•', geminiKeyBox.PasswordChar);
                Assert.Equal('•', ollamaKeyBox.PasswordChar);

                var aiProvPanel = FindSettingPanelById(container, "ai.provider");
                var aiProvBox = aiProvPanel.Children.OfType<TextBox>().First();
                Assert.Equal('\0', aiProvBox.PasswordChar);
                aiProvBox.Text = "Gemini";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Gemini", SettingsManager.Get("ai.provider"));

                // "Extensions" category
                categoryList.SelectedItem = "Extensions";
                Dispatcher.UIThread.RunJobs();
                var extIds = GetRenderedSettingIds(container);
                Assert.Contains(extBoolId, extIds);
                Assert.Contains(extStrId, extIds);
                Assert.DoesNotContain(extIds, id => id.StartsWith("editor.", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(extIds, id => id.StartsWith("workbench.", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(extIds, id => id.StartsWith("ai.", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(extIds, id => id.StartsWith("liveUnitTesting.", StringComparison.OrdinalIgnoreCase));

                var extBoolCheck = FindSettingPanelById(container, extBoolId).Children.OfType<CheckBox>().First();
                extBoolCheck.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("true", SettingsManager.Get(extBoolId));

                var extStrBox = FindSettingPanelById(container, extStrId).Children.OfType<TextBox>().First();
                extStrBox.Text = "https://updated.local";
                extStrBox.RaiseEvent(new RoutedEventArgs(InputElement.LostFocusEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("https://updated.local", SettingsManager.Get(extStrId));

                // "Hardware Debugging" category (null shellWindow must not throw when clicking button)
                categoryList.SelectedItem = "Hardware Debugging";
                Dispatcher.UIThread.RunJobs();
                var hwBtn = container.Children.OfType<Button>().FirstOrDefault();
                Assert.NotNull(hwBtn);
                Assert.Equal("Configure Deploy & Debug Settings...", hwBtn!.Content as string);
                ClickButton(hwBtn);
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                settingsWindow.Close();
                SettingsManager.UnregisterExtensionSettings(extPrefix);
                SettingsManager.Set("editor.vimEnabled", origVim);
                SettingsManager.Set("editor.tabSize", origTabSize);
                SettingsManager.Set("workbench.statusBarVisible", origStatusBar);
                SettingsManager.Set("ai.provider", origAiProvider);
                Dispatcher.UIThread.RunJobs();
            }
        }

        [AvaloniaFact]
        public void SettingsWindow_SearchBox_FiltersCaseInsensitivelyAndClears()
        {
            var settingsWindow = new SettingsWindow();
            try
            {
                settingsWindow.Show();
                Dispatcher.UIThread.RunJobs();

                var (categoryList, searchBox, container) = GetSettingsParts(settingsWindow);
                categoryList.SelectedItem = "All";
                Dispatcher.UIThread.RunJobs();

                int totalCount = container.Children.Count;
                Assert.True(totalCount >= 10);

                // Case-insensitive display name match filters immediately via TextChanged (no KeyUp needed)
                searchBox.Text = "VIM";
                Dispatcher.UIThread.RunJobs();
                var vimMatches = GetRenderedSettingIds(container);
                Assert.Single(vimMatches);
                Assert.Equal("editor.vimEnabled", vimMatches[0]);

                // Setting ID match
                searchBox.Text = "editor.tabSize";
                Dispatcher.UIThread.RunJobs();
                var idMatches = GetRenderedSettingIds(container);
                Assert.Single(idMatches);
                Assert.Equal("editor.tabSize", idMatches[0]);

                // Non-matching query yields empty list cleanly
                searchBox.Text = "no_such_setting_xyz_999";
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(container.Children);

                // Clearing query restores full list
                searchBox.Text = "";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(totalCount, container.Children.Count);
            }
            finally
            {
                settingsWindow.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }

        [AvaloniaFact]
        public void SettingsWindow_KeyboardShortcuts_FilterRemapCancelAndReset()
        {
            var allCommands = GetShellCommands();
            var targetCmd = allCommands[0];
            var conflictCmd = allCommands[1];
            bool hadCustomTarget = KeybindingsManager.HasCustomShortcut(targetCmd.Id);
            string prevTargetShortcut = KeybindingsManager.GetShortcut(targetCmd.Id, targetCmd.DefaultShortcut);
            bool hadCustomConflict = KeybindingsManager.HasCustomShortcut(conflictCmd.Id);
            string prevConflictShortcut = KeybindingsManager.GetShortcut(conflictCmd.Id, conflictCmd.DefaultShortcut);
            const string uniqueConflictCombo = "Ctrl+Alt+F11";

            var settingsWindow = new SettingsWindow();
            try
            {
                settingsWindow.Show();
                Dispatcher.UIThread.RunJobs();

                var (categoryList, searchBox, container) = GetSettingsParts(settingsWindow);
                var mainGrid = (Grid)settingsWindow.Content!;

                categoryList.SelectedItem = "Keyboard Shortcuts";
                Dispatcher.UIThread.RunJobs();

                int allRowsCount = container.Children.OfType<Grid>().Count();
                Assert.True(allRowsCount >= allCommands.Length);

                // Filter shortcuts by command id
                searchBox.Text = targetCmd.Id;
                RaiseKeyUp(searchBox, Key.Enter);
                Dispatcher.UIThread.RunJobs();
                Assert.True(container.Children.OfType<Grid>().Any());

                // Open remapper overlay
                var editBtn = container.Children.OfType<Grid>().First()
                    .GetLogicalDescendants().OfType<Button>()
                    .First(b => (b.Content as string) == "Edit");
                ClickButton(editBtn);
                Dispatcher.UIThread.RunJobs();

                // Overlay should now be added to _mainGrid
                var overlay = mainGrid.Children.OfType<Border>().LastOrDefault(b => Grid.GetRowSpan(b) == 2);
                Assert.NotNull(overlay);

                // Modifier-only keypress must be ignored ("Press keys..." stays)
                RaiseKeyDown(overlay!, Key.LeftCtrl, KeyModifiers.Control);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(overlay!.GetLogicalDescendants().OfType<TextBlock>(), tb => tb.Text == "Press keys...");

                // Escape cancels overlay without saving
                RaiseKeyDown(overlay, Key.Escape);
                Dispatcher.UIThread.RunJobs();
                Assert.Null(mainGrid.Children.OfType<Border>().FirstOrDefault(b => Grid.GetRowSpan(b) == 2));
                Assert.False(KeybindingsManager.HasCustomShortcut(targetCmd.Id));

                // Re-open remapper, press Ctrl+Shift+F9, then Enter to save
                editBtn = container.Children.OfType<Grid>().First()
                    .GetLogicalDescendants().OfType<Button>()
                    .First(b => (b.Content as string) == "Edit");
                ClickButton(editBtn);
                Dispatcher.UIThread.RunJobs();

                overlay = mainGrid.Children.OfType<Border>().LastOrDefault(b => Grid.GetRowSpan(b) == 2);
                Assert.NotNull(overlay);

                RaiseKeyDown(overlay!, Key.F9, KeyModifiers.Control | KeyModifiers.Shift);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(overlay!.GetLogicalDescendants().OfType<TextBlock>(), tb => tb.Text == "Ctrl+Shift+F9");

                RaiseKeyDown(overlay, Key.Enter);
                Dispatcher.UIThread.RunJobs();

                Assert.True(KeybindingsManager.HasCustomShortcut(targetCmd.Id));
                Assert.Equal("Ctrl+Shift+F9", KeybindingsManager.GetShortcut(targetCmd.Id, targetCmd.DefaultShortcut));

                // Conflict detection & overwrite flow against conflictCmd
                KeybindingsManager.SetShortcut(conflictCmd.Id, uniqueConflictCombo);
                editBtn = container.Children.OfType<Grid>().First()
                    .GetLogicalDescendants().OfType<Button>()
                    .First(b => (b.Content as string) == "Edit");
                ClickButton(editBtn);
                Dispatcher.UIThread.RunJobs();

                overlay = mainGrid.Children.OfType<Border>().LastOrDefault(b => Grid.GetRowSpan(b) == 2);
                Assert.NotNull(overlay);
                RaiseKeyDown(overlay!, Key.F11, KeyModifiers.Control | KeyModifiers.Alt);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(overlay!.GetLogicalDescendants().OfType<TextBlock>(),
                    tb => tb.IsVisible && (tb.Text ?? "").Contains("Conflicts with", StringComparison.Ordinal));

                // First Enter asks to confirm overwrite
                RaiseKeyDown(overlay, Key.Enter);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(overlay.GetLogicalDescendants().OfType<TextBlock>(),
                    tb => tb.IsVisible && (tb.Text ?? "").Contains("Press Enter again to overwrite", StringComparison.Ordinal));

                // Second Enter saves and closes overlay
                RaiseKeyDown(overlay, Key.Enter);
                Dispatcher.UIThread.RunJobs();
                Assert.Null(mainGrid.Children.OfType<Border>().FirstOrDefault(b => Grid.GetRowSpan(b) == 2));
                Assert.Equal(uniqueConflictCombo, KeybindingsManager.GetShortcut(targetCmd.Id, targetCmd.DefaultShortcut));

                // Reset button must now be rendered; clicking it restores default
                var resetBtn = container.Children.OfType<Grid>().First()
                    .GetLogicalDescendants().OfType<Button>()
                    .FirstOrDefault(b => (b.Content as string) == "Reset");
                Assert.NotNull(resetBtn);
                ClickButton(resetBtn!);
                Dispatcher.UIThread.RunJobs();
                Assert.False(KeybindingsManager.HasCustomShortcut(targetCmd.Id));
            }
            finally
            {
                settingsWindow.Close();
                if (hadCustomTarget)
                    KeybindingsManager.SetShortcut(targetCmd.Id, prevTargetShortcut);
                else
                    KeybindingsManager.ResetShortcut(targetCmd.Id);

                if (hadCustomConflict)
                    KeybindingsManager.SetShortcut(conflictCmd.Id, prevConflictShortcut);
                else
                    KeybindingsManager.ResetShortcut(conflictCmd.Id);

                Dispatcher.UIThread.RunJobs();
            }
        }

        [Fact]
        public void SettingsManager_TypedGetAndApiKeyRoundTrip()
        {
            string origTab = SettingsManager.Get("editor.tabSize");
            string origVim = SettingsManager.Get("editor.vimEnabled");
            string origApiKey = SettingsManager.Get("ai.openai.apikey");

            try
            {
                SettingsManager.Set("editor.tabSize", "8");
                Assert.Equal(8, SettingsManager.Get("editor.tabSize", 4));

                SettingsManager.Set("editor.tabSize", "invalid-int");
                Assert.Equal(4, SettingsManager.Get("editor.tabSize", 4));

                SettingsManager.Set("editor.vimEnabled", "true");
                Assert.True(SettingsManager.Get("editor.vimEnabled", false));

                SettingsManager.Set("ai.openai.apikey", "sk-test-roundtrip-12345");
                Assert.Equal("sk-test-roundtrip-12345", SettingsManager.Get("ai.openai.apikey"));

                SettingsManager.Set("ai.openai.apikey", "");
                Assert.Equal("", SettingsManager.Get("ai.openai.apikey"));
            }
            finally
            {
                SettingsManager.Set("editor.tabSize", origTab);
                SettingsManager.Set("editor.vimEnabled", origVim);
                SettingsManager.Set("ai.openai.apikey", origApiKey);
            }
        }

        // -----------------------------------------------------------------
        // 2. FindReplaceFilesWindow
        // -----------------------------------------------------------------

        [AvaloniaFact]
        public void FindReplaceFilesWindow_ModeSwitch_TogglesAllFieldsAndButtons()
        {
            string tempDir = CreateTempDirectory("find_modes");
            ShellWindow? shell = null;
            FindReplaceFilesWindow? dialog = null;

            try
            {
                shell = CreateInitializedShell(tempDir);
                dialog = new FindReplaceFilesWindow(shell, showReplace: false);
                dialog.Show();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(500, dialog.Height);

                var textBoxes = dialog.GetLogicalDescendants().OfType<TextBox>().ToList();
                var findBox = textBoxes.FirstOrDefault(tb => tb.Watermark == "Find what");
                var replaceBox = textBoxes.FirstOrDefault(tb => tb.Watermark == "Replace with");
                var fileTypesBox = textBoxes.FirstOrDefault(tb => tb.Text == "!*\\bin\\*;!*\\obj\\*;!*.*\\*");
                Assert.NotNull(findBox);
                Assert.NotNull(replaceBox);
                Assert.NotNull(fileTypesBox);

                // Replace row is hidden initially
                var replaceRow = replaceBox!.Parent as Grid;
                Assert.NotNull(replaceRow);
                Assert.False(replaceRow!.IsVisible);

                var checkBoxes = dialog.GetLogicalDescendants().OfType<CheckBox>().ToList();
                Assert.Contains(checkBoxes, c => (c.Content as string) == "Match case");
                Assert.Contains(checkBoxes, c => (c.Content as string) == "Match whole word");
                Assert.Contains(checkBoxes, c => (c.Content as string) == "Use regular expressions");

                var combos = dialog.GetLogicalDescendants().OfType<ComboBox>().ToList();
                Assert.Single(combos);
                Assert.Contains("Entire solution", combos[0].Items.Cast<object>().Select(x => x.ToString()));

                var buttons = dialog.GetLogicalDescendants().OfType<Button>().ToList();
                var findAllBtn = buttons.First(b => (b.Content as string) == "Find All");
                var replaceAllBtn = buttons.First(b => (b.Content as string) == "Replace All");
                var closeBtn = buttons.FirstOrDefault(b => (b.Content as string) == "Close");
                Assert.NotNull(closeBtn);
                Assert.True(findAllBtn.IsVisible);
                Assert.False(replaceAllBtn.IsVisible);
                Assert.Contains(buttons, b => (b.Content as string) == "Find Previous");
                Assert.Contains(buttons, b => (b.Content as string) == "Find Next");
                Assert.Contains(buttons, b => (b.Content as string) == "Skip File");
                Assert.Contains(buttons, b =>
                    b.Content is Avalonia.Controls.Shapes.Path &&
                    Avalonia.Automation.AutomationProperties.GetAutomationId(b) == "FindFiles.BrowseButton");

                // Switch to Replace in Files via tab header click
                var replaceTabText = dialog.GetLogicalDescendants().OfType<TextBlock>()
                    .First(tb => tb.Text == "Replace in Files");
                var replaceTabPanel = replaceTabText.Parent as StackPanel;
                Assert.NotNull(replaceTabPanel);
                RaiseLeftPointerPress(replaceTabPanel!);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(530, dialog.Height);
                Assert.True(replaceRow.IsVisible);
                Assert.False(findAllBtn.IsVisible);
                Assert.True(replaceAllBtn.IsVisible);

                // Switch back to Find in Files
                var findTabText = dialog.GetLogicalDescendants().OfType<TextBlock>()
                    .First(tb => tb.Text == "Find in Files");
                RaiseLeftPointerPress((StackPanel)findTabText.Parent!);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(500, dialog.Height);
                Assert.False(replaceRow.IsVisible);
                Assert.True(findAllBtn.IsVisible);
                Assert.False(replaceAllBtn.IsVisible);

                // Close button closes dialog
                bool closedByBtn = false;
                dialog.Closed += (s, e) => closedByBtn = true;
                ClickButton(closeBtn!);
                Dispatcher.UIThread.RunJobs();
                Assert.True(closedByBtn);
            }
            finally
            {
                dialog?.Close();
                CloseShellCleanly(shell);
                Dispatcher.UIThread.RunJobs();
                DeleteDirectorySafe(tempDir);
            }
        }

        [AvaloniaFact]
        public void FindReplaceFilesWindow_SearchNavigationAndInvalidInputs_DoNotBlockOrCrash()
        {
            string tempDir = CreateTempDirectory("find_search");
            File.WriteAllText(Path.Combine(tempDir, "alpha.cs"), "public class Needle { }\n// needle lowercase\n");
            File.WriteAllText(Path.Combine(tempDir, "beta.cs"), "// NeedleExtra should not match whole word\n// Needle exact\n");
            File.WriteAllText(Path.Combine(tempDir, "notes.txt"), "Needle in text file\n");

            ShellWindow? shell = null;
            FindReplaceFilesWindow? dialog = null;

            try
            {
                shell = CreateInitializedShell(tempDir);
                shell.Show();
                Dispatcher.UIThread.RunJobs();

                dialog = new FindReplaceFilesWindow(shell, showReplace: false);
                dialog.Show();
                Dispatcher.UIThread.RunJobs();

                var textBoxes = dialog.GetLogicalDescendants().OfType<TextBox>().ToList();
                var findBox = textBoxes.First(tb => tb.Watermark == "Find what");
                var fileTypesBox = textBoxes.First(tb => tb.Text == "!*\\bin\\*;!*\\obj\\*;!*.*\\*");

                var checkBoxes = dialog.GetLogicalDescendants().OfType<CheckBox>().ToList();
                var caseCheck = checkBoxes.First(c => (c.Content as string) == "Match case");
                var wholeWordCheck = checkBoxes.First(c => (c.Content as string) == "Match whole word");
                var regexCheck = checkBoxes.First(c => (c.Content as string) == "Use regular expressions");

                var buttons = dialog.GetLogicalDescendants().OfType<Button>().ToList();
                var findAllBtn = buttons.First(b => (b.Content as string) == "Find All");
                var findNextBtn = buttons.First(b => (b.Content as string) == "Find Next");
                var findPrevBtn = buttons.First(b => (b.Content as string) == "Find Previous");
                var skipBtn = buttons.First(b => (b.Content as string) == "Skip File");

                // 1. Empty input should not block or crash
                findBox.Text = "";
                ClickButton(findAllBtn);
                ClickButton(findNextBtn);
                ClickButton(findPrevBtn);
                ClickButton(skipBtn);
                Dispatcher.UIThread.RunJobs();

                // 2. Invalid regex input shows inline error gracefully without crashing
                regexCheck.IsChecked = true;
                findBox.Text = "[unclosed_regex";
                Dispatcher.UIThread.RunJobs();
                ClickButton(findAllBtn);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(dialog.GetLogicalDescendants().OfType<TextBlock>(),
                    tb => tb.IsVisible && (tb.Text ?? "").Contains("Invalid regular expression", StringComparison.Ordinal));
                regexCheck.IsChecked = false;

                // 3. Case-sensitive + Whole-word + *.cs file filter
                caseCheck.IsChecked = true;
                wholeWordCheck.IsChecked = true;
                fileTypesBox.Text = "*.cs";
                findBox.Text = "Needle";

                var resultsPanel = shell.GetLogicalDescendants().OfType<FindResultsPanel>().FirstOrDefault();
                Assert.NotNull(resultsPanel);

                ClickButton(findAllBtn);

                var sw = Stopwatch.StartNew();
                string summaryText = "";
                while (sw.ElapsedMilliseconds < 4000)
                {
                    Dispatcher.UIThread.RunJobs();
                    summaryText = resultsPanel!.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault()?.Text ?? "";
                    if (summaryText.Contains("2 occurrence(s) found in 2 file(s)", StringComparison.Ordinal))
                    {
                        break;
                    }
                    Thread.Sleep(20);
                }

                Assert.Contains("2 occurrence(s) found in 2 file(s)", summaryText);
                var resultTexts = resultsPanel!.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();
                Assert.Contains(resultTexts, t => t.Contains("alpha.cs", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(resultTexts, t => t.Contains("beta.cs", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(resultTexts, t => t.Contains("notes.txt", StringComparison.OrdinalIgnoreCase));

                // 4. Find Next / Skip File / Find Previous execute navigation without crashing
                ClickButton(findNextBtn);
                ClickButton(skipBtn);
                ClickButton(findPrevBtn);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("2 occurrence(s) found in 2 file(s)", summaryText);

                // 5. Window-level Escape closes the dialog even when FindBox is not the target
                bool closed = false;
                dialog.Closed += (s, e) => closed = true;
                RaiseKeyDown(dialog, Key.Escape);
                Dispatcher.UIThread.RunJobs();
                Assert.True(closed);
            }
            finally
            {
                dialog?.Close();
                CloseShellCleanly(shell);
                Dispatcher.UIThread.RunJobs();
                DeleteDirectorySafe(tempDir);
            }
        }

        [AvaloniaFact]
        public void FindReplaceFilesWindow_ReplaceAll_RespectsWholeWordFileFilterAndDoesNotBlock()
        {
            string tempDir = CreateTempDirectory("find_replace");
            string csPath = Path.Combine(tempDir, "target.cs");
            string txtPath = Path.Combine(tempDir, "notes.txt");
            File.WriteAllText(csPath, "Alpha OldToken\nBeta OldTokenExtra\nGamma OldToken\n");
            File.WriteAllText(txtPath, "Keep OldToken untouched in txt\n");

            ShellWindow? shell = null;
            FindReplaceFilesWindow? dialog = null;

            try
            {
                shell = CreateInitializedShell(tempDir);
                dialog = new FindReplaceFilesWindow(shell, showReplace: true);
                dialog.Show();
                Dispatcher.UIThread.RunJobs();

                var textBoxes = dialog.GetLogicalDescendants().OfType<TextBox>().ToList();
                var findBox = textBoxes.First(tb => tb.Watermark == "Find what");
                var replaceBox = textBoxes.First(tb => tb.Watermark == "Replace with");
                var fileTypesBox = textBoxes.First(tb => tb.Text == "!*\\bin\\*;!*\\obj\\*;!*.*\\*");
                var wholeWordCheck = dialog.GetLogicalDescendants().OfType<CheckBox>()
                    .First(c => (c.Content as string) == "Match whole word");
                var replaceAllBtn = dialog.GetLogicalDescendants().OfType<Button>()
                    .First(b => (b.Content as string) == "Replace All");

                findBox.Text = "OldToken";
                replaceBox.Text = "NewToken";
                fileTypesBox.Text = "*.cs";
                wholeWordCheck.IsChecked = true;

                var sw = Stopwatch.StartNew();
                ClickButton(replaceAllBtn);
                Dispatcher.UIThread.RunJobs();
                Assert.True(sw.ElapsedMilliseconds < 5000);

                var waitSw = Stopwatch.StartNew();
                string updatedCs = "";
                while (waitSw.ElapsedMilliseconds < 8000)
                {
                    Dispatcher.UIThread.RunJobs();
                    try
                    {
                        using var fs = new FileStream(csPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var sr = new StreamReader(fs);
                        updatedCs = sr.ReadToEnd();
                        if (updatedCs.Contains("Gamma NewToken", StringComparison.Ordinal))
                        {
                            break;
                        }
                    }
                    catch (IOException)
                    {
                        // Concurrent write/search on Windows may briefly hold an exclusive lock.
                    }
                    Thread.Sleep(20);
                }

                // Whole word + *.cs filter: OldToken replaced, OldTokenExtra preserved, notes.txt untouched
                Assert.Equal("Alpha NewToken\nBeta OldTokenExtra\nGamma NewToken\n", updatedCs);
                string txtContent;
                using (var fs = new FileStream(txtPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs))
                {
                    txtContent = sr.ReadToEnd();
                }
                Assert.Equal("Keep OldToken untouched in txt\n", txtContent);
            }
            finally
            {
                dialog?.Close();
                CloseShellCleanly(shell);
                Dispatcher.UIThread.RunJobs();
                DeleteDirectorySafe(tempDir);
            }
        }

        // -----------------------------------------------------------------
        // 3. RenameDialog
        // -----------------------------------------------------------------

        [AvaloniaFact]
        public void RenameDialog_InitialText_ConfirmButton_And_EnterKey()
        {
            var dlg1 = new RenameDialog("OldSymbol");
            try
            {
                dlg1.Show();
                Dispatcher.UIThread.RunJobs();

                var label = dlg1.GetLogicalDescendants().OfType<Label>().FirstOrDefault();
                Assert.NotNull(label);
                Assert.Equal("Rename 'OldSymbol' to:", label!.Content as string);

                var tb = dlg1.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault();
                Assert.NotNull(tb);
                Assert.Equal("OldSymbol", tb!.Text);
                Assert.Equal(0, tb.SelectionStart);
                Assert.Equal("OldSymbol".Length, tb.SelectionEnd);
                Assert.Null(dlg1.Result);

                bool closed1 = false;
                dlg1.Closed += (s, e) => closed1 = true;

                tb.Text = "  NewSymbol  ";
                var renameBtn = dlg1.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Rename");
                ClickButton(renameBtn);
                Dispatcher.UIThread.RunJobs();

                Assert.True(closed1);
                Assert.Equal("NewSymbol", dlg1.Result);
            }
            finally
            {
                dlg1.Close();
            }

            // Confirm via Enter key on TextBox
            var dlg2 = new RenameDialog("Alpha");
            try
            {
                dlg2.Show();
                Dispatcher.UIThread.RunJobs();

                bool closed2 = false;
                dlg2.Closed += (s, e) => closed2 = true;

                var tb2 = dlg2.GetLogicalDescendants().OfType<TextBox>().First();
                tb2.Text = "Beta";
                RaiseKeyDown(tb2, Key.Enter);
                Dispatcher.UIThread.RunJobs();

                Assert.True(closed2);
                Assert.Equal("Beta", dlg2.Result);
            }
            finally
            {
                dlg2.Close();
            }
        }

        [AvaloniaFact]
        public void RenameDialog_EmptyWhitespace_Cancel_Escape_And_InvalidChars()
        {
            var dlg = new RenameDialog("Original");
            try
            {
                dlg.Show();
                Dispatcher.UIThread.RunJobs();

                var tb = dlg.GetLogicalDescendants().OfType<TextBox>().First();
                var renameBtn = dlg.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Rename");
                bool closed = false;
                dlg.Closed += (s, e) => closed = true;

                // Empty string -> shows inline error and keeps dialog open
                tb.Text = "";
                ClickButton(renameBtn);
                Dispatcher.UIThread.RunJobs();
                Assert.False(closed);
                Assert.Null(dlg.Result);
                Assert.Contains(dlg.GetLogicalDescendants().OfType<TextBlock>(),
                    t => t.IsVisible && (t.Text ?? "").Contains("empty", StringComparison.OrdinalIgnoreCase));

                // Whitespace-only + Enter -> does not close or set Result
                tb.Text = "   \t  ";
                RaiseKeyDown(tb, Key.Enter);
                Dispatcher.UIThread.RunJobs();
                Assert.False(closed);
                Assert.Null(dlg.Result);

                // Window-level Escape cancels and closes with null Result
                RaiseKeyDown(dlg, Key.Escape);
                Dispatcher.UIThread.RunJobs();
                Assert.True(closed);
                Assert.Null(dlg.Result);
            }
            finally
            {
                dlg.Close();
            }

            // Cancel button closes with null Result
            var dlgCancel = new RenameDialog("Original");
            try
            {
                dlgCancel.Show();
                Dispatcher.UIThread.RunJobs();
                bool closedCancel = false;
                dlgCancel.Closed += (s, e) => closedCancel = true;

                var cancelBtn = dlgCancel.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Cancel");
                ClickButton(cancelBtn);
                Dispatcher.UIThread.RunJobs();

                Assert.True(closedCancel);
                Assert.Null(dlgCancel.Result);
            }
            finally
            {
                dlgCancel.Close();
            }

            // Invalid filename/symbol characters are rejected with inline error (and null ctor guard)
            var dlgInvalid = new RenameDialog(null!);
            try
            {
                dlgInvalid.Show();
                Dispatcher.UIThread.RunJobs();
                var tbInvalid = dlgInvalid.GetLogicalDescendants().OfType<TextBox>().First();
                var renameBtn = dlgInvalid.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Rename");
                bool closedInvalid = false;
                dlgInvalid.Closed += (s, e) => closedInvalid = true;

                tbInvalid.Text = "bad/name*?";
                ClickButton(renameBtn);
                Dispatcher.UIThread.RunJobs();
                Assert.False(closedInvalid);
                Assert.Null(dlgInvalid.Result);
                Assert.Contains(dlgInvalid.GetLogicalDescendants().OfType<TextBlock>(),
                    t => t.IsVisible && (t.Text ?? "").Contains("invalid", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                dlgInvalid.Close();
            }
        }

        // -----------------------------------------------------------------
        // 4. SaveChangesDialog
        // -----------------------------------------------------------------

        [AvaloniaFact]
        public void SaveChangesDialog_DisplaysItems_And_ButtonsAndKeysSetResult()
        {
            var items = new List<string> { "Program.cs", "Helper.cs" };

            // 1. Save button
            var dlgSave = new SaveChangesDialog(items);
            try
            {
                Assert.Equal(SaveChangesDialog.DialogResult.Cancel, dlgSave.Result);
                dlgSave.Show();
                Dispatcher.UIThread.RunJobs();

                var texts = dlgSave.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
                Assert.Contains("Save changes to the following items?", texts);
                Assert.Contains("Program.cs*", texts);
                Assert.Contains("Helper.cs*", texts);

                bool closed = false;
                dlgSave.Closed += (s, e) => closed = true;
                var saveBtn = dlgSave.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Save");
                ClickButton(saveBtn);
                Dispatcher.UIThread.RunJobs();
                Assert.True(closed);
                Assert.Equal(SaveChangesDialog.DialogResult.Save, dlgSave.Result);
            }
            finally
            {
                dlgSave.Close();
            }

            // 2. Don't Save button
            var dlgDontSave = new SaveChangesDialog(items);
            try
            {
                dlgDontSave.Show();
                Dispatcher.UIThread.RunJobs();
                var dontSaveBtn = dlgDontSave.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Don't Save");
                ClickButton(dontSaveBtn);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(SaveChangesDialog.DialogResult.DontSave, dlgDontSave.Result);
            }
            finally
            {
                dlgDontSave.Close();
            }

            // 3. Cancel button
            var dlgCancel = new SaveChangesDialog(items);
            try
            {
                dlgCancel.Show();
                Dispatcher.UIThread.RunJobs();
                var cancelBtn = dlgCancel.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Cancel");
                ClickButton(cancelBtn);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(SaveChangesDialog.DialogResult.Cancel, dlgCancel.Result);
            }
            finally
            {
                dlgCancel.Close();
            }

            // 4. Close (✕) button
            var dlgX = new SaveChangesDialog(items);
            try
            {
                dlgX.Show();
                Dispatcher.UIThread.RunJobs();
                var closeX = dlgX.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "✕");
                ClickButton(closeX);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(SaveChangesDialog.DialogResult.Cancel, dlgX.Result);
            }
            finally
            {
                dlgX.Close();
            }

            // 5. Enter & Escape keys
            var dlgEnter = new SaveChangesDialog(items);
            try
            {
                dlgEnter.Show();
                Dispatcher.UIThread.RunJobs();
                RaiseKeyDown(dlgEnter, Key.Enter);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(SaveChangesDialog.DialogResult.Save, dlgEnter.Result);
            }
            finally
            {
                dlgEnter.Close();
            }

            var dlgEsc = new SaveChangesDialog(items);
            try
            {
                dlgEsc.Show();
                Dispatcher.UIThread.RunJobs();
                RaiseKeyDown(dlgEsc, Key.Escape);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(SaveChangesDialog.DialogResult.Cancel, dlgEsc.Result);
            }
            finally
            {
                dlgEsc.Close();
            }

            // 6. Null / empty list guard
            var dlgNull = new SaveChangesDialog(null!);
            try
            {
                dlgNull.Show();
                Dispatcher.UIThread.RunJobs();
                var texts = dlgNull.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
                Assert.Contains("(No modified items)", texts);
            }
            finally
            {
                dlgNull.Close();
            }
        }

        // -----------------------------------------------------------------
        // 5. CollabSetupWindow
        // -----------------------------------------------------------------

        [AvaloniaFact]
        public void CollabSetupWindow_HostAndJoinModes_FieldsButtonsAndResults()
        {
            // Host mode via button click
            var hostWin = new CollabSetupWindow(isHost: true);
            try
            {
                Assert.Equal("Host Collaboration", hostWin.Title);
                Assert.True(hostWin.IsCancelled);
                Assert.Equal(5080, hostWin.Port);
                Assert.Equal("127.0.0.1", hostWin.HostIp);

                hostWin.Show();
                Dispatcher.UIThread.RunJobs();

                // Verify layout fits comfortably inside window bounds (no footer clipping)
                Assert.True(hostWin.Height >= 340);
                foreach (var btn in hostWin.GetLogicalDescendants().OfType<Button>())
                {
                    var topLeft = btn.TranslatePoint(new Point(0, 0), hostWin);
                    Assert.NotNull(topLeft);
                    Assert.True(topLeft!.Value.Y + btn.Bounds.Height <= hostWin.Height - 12,
                        $"Button '{btn.Content}' bottom {topLeft.Value.Y + btn.Bounds.Height} exceeds {hostWin.Height - 12}");
                }

                var textBlocks = hostWin.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
                Assert.Contains("Host Collaboration Session", textBlocks);
                Assert.Contains("Port:", textBlocks);
                Assert.Contains("Auth Token (optional; auto-generated if blank):", textBlocks);

                var inputs = hostWin.GetLogicalDescendants().OfType<TextBox>().ToList();
                Assert.Equal(3, inputs.Count);
                Assert.Equal(Environment.UserName, inputs[0].Text);
                Assert.Equal("5080", inputs[1].Text);
                Assert.Equal('•', inputs[2].PasswordChar);

                inputs[0].Text = "AliceHost";
                inputs[1].Text = "6123";
                inputs[2].Text = "  secret-token  ";

                var hostBtn = hostWin.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Host");
                bool closed = false;
                hostWin.Closed += (s, e) => closed = true;
                ClickButton(hostBtn);
                Dispatcher.UIThread.RunJobs();

                Assert.True(closed);
                Assert.False(hostWin.IsCancelled);
                Assert.Equal("AliceHost", hostWin.Username);
                Assert.Equal(6123, hostWin.Port);
                Assert.Equal("secret-token", hostWin.AuthToken);
            }
            finally
            {
                hostWin.Close();
            }

            // Join mode via button click
            var joinWin = new CollabSetupWindow(isHost: false);
            try
            {
                Assert.Equal("Join Collaboration", joinWin.Title);
                joinWin.Show();
                Dispatcher.UIThread.RunJobs();

                var textBlocks = joinWin.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
                Assert.Contains("Join Collaboration Session", textBlocks);
                Assert.Contains("Host IP : Port:", textBlocks);
                Assert.Contains("Auth Token:", textBlocks);

                var inputs = joinWin.GetLogicalDescendants().OfType<TextBox>().ToList();
                Assert.Equal(3, inputs.Count);
                Assert.Equal("127.0.0.1:5080", inputs[1].Text);

                inputs[0].Text = "BobGuest";
                inputs[1].Text = "198.51.100.40:7777";
                inputs[2].Text = "join-tok";

                var joinBtn = joinWin.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Join");
                ClickButton(joinBtn);
                Dispatcher.UIThread.RunJobs();

                Assert.False(joinWin.IsCancelled);
                Assert.Equal("BobGuest", joinWin.Username);
                Assert.Equal("198.51.100.40", joinWin.HostIp);
                Assert.Equal(7777, joinWin.Port);
                Assert.Equal("join-tok", joinWin.AuthToken);
            }
            finally
            {
                joinWin.Close();
            }

            // Cancel, Close X, Escape, and Enter transitions
            var cancelWin = new CollabSetupWindow(isHost: true);
            try
            {
                cancelWin.Show();
                Dispatcher.UIThread.RunJobs();
                ClickButton(cancelWin.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Cancel"));
                Dispatcher.UIThread.RunJobs();
                Assert.True(cancelWin.IsCancelled);
            }
            finally
            {
                cancelWin.Close();
            }

            var escWin = new CollabSetupWindow(isHost: false);
            try
            {
                escWin.Show();
                Dispatcher.UIThread.RunJobs();
                RaiseKeyDown(escWin, Key.Escape);
                Dispatcher.UIThread.RunJobs();
                Assert.True(escWin.IsCancelled);
            }
            finally
            {
                escWin.Close();
            }

            var enterWin = new CollabSetupWindow(isHost: true);
            try
            {
                enterWin.Show();
                Dispatcher.UIThread.RunJobs();
                var inputs = enterWin.GetLogicalDescendants().OfType<TextBox>().ToList();
                inputs[0].Text = "EnterUser";
                inputs[1].Text = "5999";
                RaiseKeyDown(enterWin, Key.Enter);
                Dispatcher.UIThread.RunJobs();
                Assert.False(enterWin.IsCancelled);
                Assert.Equal("EnterUser", enterWin.Username);
                Assert.Equal(5999, enterWin.Port);
            }
            finally
            {
                enterWin.Close();
            }
        }

        [AvaloniaFact]
        public void CollabSetupWindow_EmptyAndMalformedHostOrPort_ShowsValidationAndDoesNotOpenNetwork()
        {
            // Host mode: empty username & invalid ports stay open with inline validation errors
            var hostValidation = new CollabSetupWindow(isHost: true);
            try
            {
                hostValidation.Show();
                Dispatcher.UIThread.RunJobs();
                var inputs = hostValidation.GetLogicalDescendants().OfType<TextBox>().ToList();
                var hostBtn = hostValidation.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Host");
                bool closed = false;
                hostValidation.Closed += (s, e) => closed = true;

                // Empty username rejected
                inputs[0].Text = "   ";
                inputs[1].Text = "5080";
                ClickButton(hostBtn);
                Dispatcher.UIThread.RunJobs();
                Assert.False(closed);
                Assert.True(hostValidation.IsCancelled);
                Assert.Contains(hostValidation.GetLogicalDescendants().OfType<TextBlock>(),
                    tb => tb.IsVisible && (tb.Text ?? "").Contains("Username", StringComparison.OrdinalIgnoreCase));

                // Non-numeric / out-of-range port rejected
                inputs[0].Text = "ValidUser";
                foreach (string badPort in new[] { "not-a-port", "0", "65536" })
                {
                    inputs[1].Text = badPort;
                    ClickButton(hostBtn);
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(closed);
                    Assert.True(hostValidation.IsCancelled);
                    Assert.Contains(hostValidation.GetLogicalDescendants().OfType<TextBlock>(),
                        tb => tb.IsVisible && (tb.Text ?? "").Contains("1 and 65535", StringComparison.OrdinalIgnoreCase));
                }
            }
            finally
            {
                hostValidation.Close();
            }

            // Join mode: empty host, ":5080", and bad port rejected; host-without-port defaults to 5080
            var joinValidation = new CollabSetupWindow(isHost: false);
            try
            {
                joinValidation.Show();
                Dispatcher.UIThread.RunJobs();
                var inputs = joinValidation.GetLogicalDescendants().OfType<TextBox>().ToList();
                var joinBtn = joinValidation.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Join");
                bool closed = false;
                joinValidation.Closed += (s, e) => closed = true;

                foreach (string badConn in new[] { "", ":5080", "127.0.0.1:99999" })
                {
                    inputs[1].Text = badConn;
                    ClickButton(joinBtn);
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(closed);
                    Assert.True(joinValidation.IsCancelled);
                }

                // Valid host without port keeps default Port 5080
                inputs[1].Text = "myhost";
                ClickButton(joinBtn);
                Dispatcher.UIThread.RunJobs();
                Assert.True(closed);
                Assert.False(joinValidation.IsCancelled);
                Assert.Equal("myhost", joinValidation.HostIp);
                Assert.Equal(5080, joinValidation.Port);
            }
            finally
            {
                joinValidation.Close();
            }
        }

        // -----------------------------------------------------------------
        // 6. NuGetManagerWindow, HardwareDeployWindow, InstallMicroPythonWindow
        // -----------------------------------------------------------------

        [AvaloniaFact]
        public void NuGetManagerWindow_ConstructionTabsControlsAndClose_DoNotBlock()
        {
            string tempDir = CreateTempDirectory("nuget_mgr");
            string csprojPath = Path.Combine(tempDir, "EmptyTestApp.csproj");
            File.WriteAllText(csprojPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");

            Window? owner = null;
            NuGetManagerWindow? nugetWin = null;

            try
            {
                owner = new Window { Width = 400, Height = 300 };
                owner.Show();

                var sw = Stopwatch.StartNew();
                nugetWin = new NuGetManagerWindow(csprojPath, owner);
                nugetWin.Show();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("NuGet Package Manager: EmptyTestApp", nugetWin.Title);

                var buttons = nugetWin.GetLogicalDescendants().OfType<Button>().ToList();
                var browseBtn = buttons.FirstOrDefault(b => (b.Content as string) == "Browse");
                var installedBtn = buttons.FirstOrDefault(b => (b.Content as string) == "Installed");
                var updatesBtn = buttons.FirstOrDefault(b => (b.Content as string) == "Updates");
                var searchBtn = buttons.FirstOrDefault(b => (b.Content as string) == "Search");
                var refreshBtn = buttons.FirstOrDefault(b => (b.Content as string) == "↻");

                Assert.NotNull(browseBtn);
                Assert.NotNull(installedBtn);
                Assert.NotNull(updatesBtn);
                Assert.NotNull(searchBtn);
                Assert.NotNull(refreshBtn);

                var searchBox = nugetWin.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault();
                Assert.NotNull(searchBox);
                Assert.Equal("Search (Ctrl+L)", searchBox!.Watermark);

                var prereleaseCheck = nugetWin.GetLogicalDescendants().OfType<CheckBox>().FirstOrDefault();
                Assert.NotNull(prereleaseCheck);
                Assert.Equal("Include prerelease", prereleaseCheck!.Content as string);
                Assert.False(prereleaseCheck.IsChecked == true);

                var texts = nugetWin.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();
                Assert.Contains(texts, t => t.Contains("Each package is licensed to you by its owner.", StringComparison.Ordinal));

                // Switch across Installed and Updates tabs cleanly without network blocking;
                // user selection must not be clobbered by background LoadAllInstalledPackagesAsync
                ClickButton(installedBtn!);
                Dispatcher.UIThread.RunJobs();
                ClickButton(updatesBtn!);
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(50);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(Avalonia.Media.Brushes.White, updatesBtn!.Foreground);
                Assert.Equal(Avalonia.Media.Brushes.Gray, browseBtn!.Foreground);

                // Typing into search box + pressing Enter on non-Browse tab must not crash
                searchBox.Text = "Newtonsoft.Json";
                RaiseKeyDown(searchBox, Key.Enter);
                Dispatcher.UIThread.RunJobs();

                // Toggle prerelease checkbox cleanly
                prereleaseCheck.IsChecked = true;
                Dispatcher.UIThread.RunJobs();

                // Ctrl+L focuses search box
                RaiseKeyDown(nugetWin, Key.L, KeyModifiers.Control);
                Dispatcher.UIThread.RunJobs();

                nugetWin.Close();
                Dispatcher.UIThread.RunJobs();
                sw.Stop();

                Assert.True(sw.ElapsedMilliseconds < 5000, $"NuGetManagerWindow blocked UI thread for {sw.ElapsedMilliseconds}ms");
            }
            finally
            {
                nugetWin?.Close();
                owner?.Close();
                Dispatcher.UIThread.RunJobs();
                DeleteDirectorySafe(tempDir);
            }
        }

        [AvaloniaFact]
        public void HardwareDeployWindow_PresetsSaveLoadAndValidation_WithTempWorkspace()
        {
            string tempDir = CreateTempDirectory("hw_deploy");
            ShellWindow? shellNoWs = null;
            HardwareDeployWindow? dlgNoWs = null;
            ShellWindow? shellWs = null;
            HardwareDeployWindow? dlgWs1 = null;
            HardwareDeployWindow? dlgWs2 = null;
            HardwareDeployWindow? dlgBadJson = null;

            try
            {
                // 1. Without active workspace: Save Config disabled + warning status
                shellNoWs = CreateInitializedShell();
                var treeNoWs = shellNoWs.GetLogicalDescendants().OfType<SidebarFileTree>().First();
                treeNoWs.SetRootPath("");
                Assert.Null(shellNoWs.WorkspaceRootPath);

                dlgNoWs = new HardwareDeployWindow(shellNoWs);
                dlgNoWs.Show();
                Dispatcher.UIThread.RunJobs();

                var noWsButtons = dlgNoWs.GetLogicalDescendants().OfType<Button>().ToList();
                var saveBtnNoWs = noWsButtons.First(b => (b.Content as string) == "Save Config");
                var deployBtnNoWs = noWsButtons.First(b => (b.Content as string) == "Deploy Now");
                var closeBtnNoWs = noWsButtons.First(b => (b.Content as string) == "Close");
                Assert.False(saveBtnNoWs.IsEnabled);

                var combos = dlgNoWs.GetLogicalDescendants().OfType<ComboBox>().ToList();
                Assert.Equal(2, combos.Count);
                Assert.Equal(5, combos[0].ItemsSource!.Cast<string>().Count());
                Assert.Equal(5, combos[1].ItemsSource!.Cast<string>().Count());

                var boxesNoWs = dlgNoWs.GetLogicalDescendants().OfType<TextBox>().ToList();
                Assert.Equal(4, boxesNoWs.Count);
                Assert.Equal("gdb-multiarch", boxesNoWs[0].Text);
                Assert.Equal("build/firmware.elf", boxesNoWs[1].Text);
                Assert.Equal("localhost:3333", boxesNoWs[2].Text);
                Assert.Contains("rp2040.cfg", boxesNoWs[3].Text);

                // Changing board & probe updates OpenOCD preset
                combos[0].SelectedIndex = 1; // RP2350
                combos[1].SelectedIndex = 1; // J-Link
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("rp2350.cfg", boxesNoWs[3].Text);
                Assert.Contains("jlink.cfg", boxesNoWs[3].Text);

                combos[0].SelectedIndex = 2; // STM32F4
                combos[1].SelectedIndex = 2; // ST-Link
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("stm32f4x.cfg", boxesNoWs[3].Text);
                Assert.Contains("stlink.cfg", boxesNoWs[3].Text);

                combos[0].SelectedIndex = 3; // ESP32 DevKit
                combos[1].SelectedIndex = 3; // ESP-Prog
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("esp32.cfg", boxesNoWs[3].Text);
                Assert.Contains("cmsis-dap.cfg", boxesNoWs[3].Text);

                // Empty deploy command sets error status without throwing or spawning anything
                boxesNoWs[3].Text = "";
                ClickButton(deployBtnNoWs);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(dlgNoWs.GetLogicalDescendants().OfType<TextBlock>(),
                    tb => (tb.Text ?? "").Contains("No active workspace", StringComparison.OrdinalIgnoreCase));

                bool closedNoWs = false;
                dlgNoWs.Closed += (s, e) => closedNoWs = true;
                ClickButton(closeBtnNoWs);
                Dispatcher.UIThread.RunJobs();
                Assert.True(closedNoWs);

                // 2. With isolated temp workspace: manual deploy command is not overwritten by combo change;
                //    empty required field validation blocks saving; valid config persists board/probe & reloads
                shellWs = CreateInitializedShell(tempDir);
                dlgWs1 = new HardwareDeployWindow(shellWs);
                dlgWs1.Show();
                Dispatcher.UIThread.RunJobs();

                var saveBtnWs = dlgWs1.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Save Config");
                Assert.True(saveBtnWs.IsEnabled);

                var combosWs = dlgWs1.GetLogicalDescendants().OfType<ComboBox>().ToList();
                var boxesWs = dlgWs1.GetLogicalDescendants().OfType<TextBox>().ToList();

                // Validation blocks saving when required field is blank
                boxesWs[0].Text = "   ";
                ClickButton(saveBtnWs);
                Dispatcher.UIThread.RunJobs();
                string cfgPath = Path.Combine(tempDir, "spancoder_debug.json");
                Assert.False(File.Exists(cfgPath));
                Assert.Contains(dlgWs1.GetLogicalDescendants().OfType<TextBlock>(),
                    tb => (tb.Text ?? "").Contains("Validation failed", StringComparison.OrdinalIgnoreCase));

                // Manual deploy command edit is preserved when changing board/probe combos
                boxesWs[0].Text = "arm-none-eabi-gdb";
                boxesWs[1].Text = "out/app.elf";
                boxesWs[2].Text = "127.0.0.1:4444";
                boxesWs[3].Text = "custom-flash --verify";
                Dispatcher.UIThread.RunJobs();
                combosWs[0].SelectedIndex = 2; // STM32F4
                combosWs[1].SelectedIndex = 2; // ST-Link
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("custom-flash --verify", boxesWs[3].Text);

                // Disallowed shell metacharacter in Deploy Now is rejected safely without spawning process
                boxesWs[3].Text = "openocd; echo blocked";
                var deployBtnWs = dlgWs1.GetLogicalDescendants().OfType<Button>().First(b => (b.Content as string) == "Deploy Now");
                ClickButton(deployBtnWs);
                Dispatcher.UIThread.RunJobs();
                var outputCtrl = shellWs.GetLogicalDescendants().OfType<OutputControl>().FirstOrDefault();
                Assert.NotNull(outputCtrl);
                string deployLog = outputCtrl!.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault()?.Text ?? "";
                Assert.Contains("Deployment Rejected", deployLog, StringComparison.Ordinal);

                // Restore valid deploy command and save for reload check
                boxesWs[3].Text = "openocd -f interface/stlink.cfg -f target/stm32f4x.cfg";
                ClickButton(saveBtnWs);
                Dispatcher.UIThread.RunJobs();

                Assert.True(File.Exists(cfgPath));
                using (var doc = JsonDocument.Parse(File.ReadAllText(cfgPath)))
                {
                    Assert.Equal("silicon", doc.RootElement.GetProperty("type").GetString());
                    Assert.Equal("STM32F4 Discovery", doc.RootElement.GetProperty("board").GetString());
                    Assert.Equal("ST-Link v2 / v3", doc.RootElement.GetProperty("probe").GetString());
                    Assert.Equal("arm-none-eabi-gdb", doc.RootElement.GetProperty("gdbPath").GetString());
                    Assert.Equal("out/app.elf", doc.RootElement.GetProperty("program").GetString());
                    Assert.Equal("127.0.0.1:4444", doc.RootElement.GetProperty("target").GetString());
                    Assert.Equal("openocd -f interface/stlink.cfg -f target/stm32f4x.cfg", doc.RootElement.GetProperty("deployCmd").GetString());
                }

                // Re-open HardwareDeployWindow -> restores saved fields including board and probe combos
                dlgWs2 = new HardwareDeployWindow(shellWs);
                dlgWs2.Show();
                Dispatcher.UIThread.RunJobs();
                var combosReload = dlgWs2.GetLogicalDescendants().OfType<ComboBox>().ToList();
                var boxesReload = dlgWs2.GetLogicalDescendants().OfType<TextBox>().ToList();
                Assert.Equal(2, combosReload[0].SelectedIndex);
                Assert.Equal(2, combosReload[1].SelectedIndex);
                Assert.Equal("arm-none-eabi-gdb", boxesReload[0].Text);
                Assert.Equal("out/app.elf", boxesReload[1].Text);
                Assert.Equal("127.0.0.1:4444", boxesReload[2].Text);
                Assert.Equal("openocd -f interface/stlink.cfg -f target/stm32f4x.cfg", boxesReload[3].Text);

                // 3. Malformed spancoder_debug.json shows error message gracefully without throwing
                File.WriteAllText(cfgPath, "{ malformed json !!!");
                dlgBadJson = new HardwareDeployWindow(shellWs);
                dlgBadJson.Show();
                Dispatcher.UIThread.RunJobs();
                var textsBad = dlgBadJson.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();
                Assert.Contains(textsBad, t => t.Contains("Error reading spancoder_debug.json", StringComparison.Ordinal));
            }
            finally
            {
                dlgBadJson?.Close();
                dlgWs2?.Close();
                dlgWs1?.Close();
                CloseShellCleanly(shellWs);
                dlgNoWs?.Close();
                CloseShellCleanly(shellNoWs);
                Dispatcher.UIThread.RunJobs();
                DeleteDirectorySafe(tempDir);
            }
        }

        [AvaloniaFact]
        public void InstallMicroPythonWindow_ControlsValidationAndRescan_DoNotBlockOnHardware()
        {
            string tempDir = CreateTempDirectory("uf2_dlg");
            string dummyUf2 = Path.Combine(tempDir, "firmware.uf2");
            File.WriteAllBytes(dummyUf2, new byte[512]);

            InstallMicroPythonWindow? win = null;
            try
            {
                var sw = Stopwatch.StartNew();
                win = new InstallMicroPythonWindow();
                win.Show();
                Dispatcher.UIThread.RunJobs();
                sw.Stop();

                Assert.True(sw.ElapsedMilliseconds < 5000, $"InstallMicroPythonWindow blocked UI thread for {sw.ElapsedMilliseconds}ms");
                Assert.Equal("Flash UF2 Bootloader Firmware", win.Title);

                var volumeCombo = win.GetLogicalDescendants().OfType<ComboBox>().FirstOrDefault();
                var fileBox = win.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault();
                var progressBar = win.GetLogicalDescendants().OfType<ProgressBar>().FirstOrDefault();
                var buttons = win.GetLogicalDescendants().OfType<Button>().ToList();
                var browseBtn = buttons.FirstOrDefault(b => (b.Content as string) == "Browse...");
                var rescanBtn = buttons.FirstOrDefault(b => (b.Content as string) == "Rescan Drives");
                var flashBtn = buttons.FirstOrDefault(b => (b.Content as string) == "Flash UF2");
                var closeBtn = buttons.FirstOrDefault(b => (b.Content as string) == "Close");

                Assert.NotNull(volumeCombo);
                Assert.NotNull(fileBox);
                Assert.NotNull(progressBar);
                Assert.NotNull(browseBtn);
                Assert.NotNull(rescanBtn);
                Assert.NotNull(flashBtn);
                Assert.NotNull(closeBtn);

                Assert.False(progressBar!.IsVisible);
                Assert.Equal(0, progressBar.Minimum);
                Assert.Equal(100, progressBar.Maximum);
                Assert.False(flashBtn!.IsEnabled);
                Assert.True(volumeCombo!.SelectedIndex >= 0);

                // Empty / whitespace / nonexistent file keeps Flash UF2 disabled
                fileBox!.Text = "   ";
                Dispatcher.UIThread.RunJobs();
                Assert.False(flashBtn.IsEnabled);

                fileBox.Text = Path.Combine(tempDir, "does_not_exist.uf2");
                Dispatcher.UIThread.RunJobs();
                Assert.False(flashBtn.IsEnabled);

                // Existing file without a mounted UF2 bootloader keeps Flash UF2 disabled safely
                fileBox.Text = dummyUf2;
                Dispatcher.UIThread.RunJobs();

                // Wait briefly for async ScanVolumesAsync to complete cleanly
                var scanSw = Stopwatch.StartNew();
                while (scanSw.ElapsedMilliseconds < 2000)
                {
                    Dispatcher.UIThread.RunJobs();
                    string firstItem = volumeCombo.ItemsSource?.Cast<string>().FirstOrDefault() ?? "";
                    if (!firstItem.Contains("Scanning drives", StringComparison.Ordinal))
                    {
                        break;
                    }
                    Thread.Sleep(15);
                }

                int countBeforeRescan = volumeCombo.ItemsSource!.Cast<string>().Count();
                ClickButton(rescanBtn!);
                var rescanSw = Stopwatch.StartNew();
                while (rescanSw.ElapsedMilliseconds < 2000)
                {
                    Dispatcher.UIThread.RunJobs();
                    string firstItem = volumeCombo.ItemsSource?.Cast<string>().FirstOrDefault() ?? "";
                    if (!firstItem.Contains("Scanning drives", StringComparison.Ordinal))
                    {
                        break;
                    }
                    Thread.Sleep(15);
                }
                int countAfterRescan = volumeCombo.ItemsSource!.Cast<string>().Count();
                Assert.Equal(countBeforeRescan, countAfterRescan);

                bool closed = false;
                win.Closed += (s, e) => closed = true;
                ClickButton(closeBtn!);
                Dispatcher.UIThread.RunJobs();
                Assert.True(closed);
            }
            finally
            {
                win?.Close();
                Dispatcher.UIThread.RunJobs();
                DeleteDirectorySafe(tempDir);
            }
        }

        [Fact]
        public void InstallMicroPythonWindow_Uf2Validator_CoversMultiBlockAndMalformedHeaders()
        {
            byte[] twoBlocks = new byte[1024];
            for (int i = 0; i < 2; i++)
            {
                Span<byte> blk = twoBlocks.AsSpan(i * 512, 512);
                BinaryPrimitives.WriteUInt32LittleEndian(blk.Slice(0, 4), InstallMicroPythonWindow.Uf2MagicStart0);
                BinaryPrimitives.WriteUInt32LittleEndian(blk.Slice(4, 4), InstallMicroPythonWindow.Uf2MagicStart1);
                BinaryPrimitives.WriteUInt32LittleEndian(blk.Slice(16, 4), 256u);
                BinaryPrimitives.WriteUInt32LittleEndian(blk.Slice(20, 4), (uint)i);
                BinaryPrimitives.WriteUInt32LittleEndian(blk.Slice(24, 4), 2u);
                BinaryPrimitives.WriteUInt32LittleEndian(blk.Slice(508, 4), InstallMicroPythonWindow.Uf2MagicEnd);
                blk[32] = (byte)(i + 1);
            }

            Assert.True(InstallMicroPythonWindow.TryValidateUf2Image(twoBlocks, out int blockCount, out string okErr));
            Assert.Equal(2, blockCount);
            Assert.Equal("", okErr);

            // Corrupt payload size (> 476)
            byte[] badPayloadSize = (byte[])twoBlocks.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badPayloadSize.AsSpan(16, 4), 477u);
            Assert.False(InstallMicroPythonWindow.TryValidateUf2Image(badPayloadSize, out _, out string sizeErr));
            Assert.Contains("invalid payload size", sizeErr, StringComparison.OrdinalIgnoreCase);

            // Corrupt sequence number
            byte[] badSeq = (byte[])twoBlocks.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badSeq.AsSpan(512 + 20, 4), 5u);
            Assert.False(InstallMicroPythonWindow.TryValidateUf2Image(badSeq, out _, out string seqErr));
            Assert.Contains("sequence mismatch", seqErr, StringComparison.OrdinalIgnoreCase);

            // Corrupt magic footer
            byte[] badMagic = (byte[])twoBlocks.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badMagic.AsSpan(508, 4), 0u);
            Assert.False(InstallMicroPythonWindow.TryValidateUf2Image(badMagic, out _, out string magicErr));
            Assert.Contains("magic", magicErr, StringComparison.OrdinalIgnoreCase);
        }
    }
}
