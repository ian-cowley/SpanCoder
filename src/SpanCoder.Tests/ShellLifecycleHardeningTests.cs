using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using SpanCoder.Contracts;
using SpanCoder.Engine;
using SpanCoder.Shell;
using Xunit;

namespace SpanCoder.Tests;

public class ShellLifecycleHardeningTests
{
    private sealed class TrackingEngineConnection : IEngineConnection, IDisposable
    {
        private Action<byte[]>? _messageReceived;
        private readonly Dictionary<int, IDocumentView> _documents = new();

        public int SubscriberCount { get; private set; }
        public int SentCount => SentMessages.Count;
        public List<byte[]> SentMessages { get; } = new();
        public bool Disposed { get; private set; }

        public event Action<byte[]>? MessageReceived
        {
            add
            {
                _messageReceived += value;
                SubscriberCount++;
            }
            remove
            {
                _messageReceived -= value;
                SubscriberCount = Math.Max(0, SubscriberCount - 1);
            }
        }

        public void RegisterDocument(int docId, IDocumentView doc) => _documents[docId] = doc;

        public void Send(byte[] message) => SentMessages.Add(message.ToArray());

        public IDocumentView? GetDocument(int documentId)
            => _documents.TryGetValue(documentId, out var doc) ? doc : null;

        public void RaiseMessage(byte[] payload) => _messageReceived?.Invoke(payload);

        public void Dispose() => Disposed = true;
    }

    private static string CreateTempDirectory()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"spancoder_hardening_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CloseShellCleanly(ShellWindow window)
    {
        foreach (var dirty in window.GetDeduplicatedDirtyDocuments())
        {
            dirty.IsDirty = false;
        }
        foreach (var owned in window.OwnedWindows.ToList())
        {
            owned.Close();
        }
        window.Close();
        window.DisposeUiResources();
        Dispatcher.UIThread.RunJobs();
    }

    private static void TryDeleteDirectory(string dir)
    {
        for (int i = 0; i < 6; i++)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
                return;
            }
            catch (IOException) when (i < 5)
            {
                Thread.Sleep(25);
            }
            catch (UnauthorizedAccessException) when (i < 5)
            {
                Thread.Sleep(25);
            }
        }
    }

    [Fact]
    public async Task AtomicFileWriter_ConcurrentReadsAndWrites_NeverObserveTruncatedOrCorruptContent()
    {
        string tempDir = CreateTempDirectory();
        string targetPath = Path.Combine(tempDir, "concurrent_target.cs");

        try
        {
            static string BuildPayload(int writerId, int iteration)
            {
                string prefix = $"START:{writerId}:{iteration}:";
                string suffix = $":END:{writerId}:{iteration}";
                string middle = new string((char)('A' + (iteration % 26)), 32 * 1024);
                return prefix + middle + suffix;
            }

            AtomicFileWriter.WriteAllText(targetPath, BuildPayload(0, 0));

            using var stopCts = new CancellationTokenSource();
            var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();

            // Two writers: one sync, one async, hammering the same file concurrently
            var syncWriter = Task.Run(() =>
            {
                try
                {
                    for (int i = 1; i <= 35; i++)
                    {
                        AtomicFileWriter.WriteAllText(targetPath, BuildPayload(1, i));
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue($"Sync writer threw: {ex}");
                }
            });

            var asyncWriter = Task.Run(async () =>
            {
                try
                {
                    for (int i = 1; i <= 35; i++)
                    {
                        await AtomicFileWriter.WriteAllTextAsync(targetPath, BuildPayload(2, i));
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue($"Async writer threw: {ex}");
                }
            });

            // Concurrent readers must always observe a complete, non-torn payload matching START..END
            var reader = Task.Run(() =>
            {
                while (!stopCts.IsCancellationRequested)
                {
                    try
                    {
                        byte[] bytes = File.ReadAllBytes(targetPath);
                        if (bytes.Length == 0)
                        {
                            errors.Enqueue("Reader observed 0-byte truncated file.");
                            break;
                        }

                        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                        {
                            errors.Enqueue("Reader observed unexpected UTF-8 BOM.");
                            break;
                        }

                        string text = Encoding.UTF8.GetString(bytes);
                        if (!text.StartsWith("START:", StringComparison.Ordinal))
                        {
                            errors.Enqueue($"Corrupt prefix observed: {text[..Math.Min(32, text.Length)]}");
                            break;
                        }

                        int colon1 = text.IndexOf(':', 6);
                        int colon2 = text.IndexOf(':', colon1 + 1);
                        if (colon1 < 0 || colon2 < 0)
                        {
                            errors.Enqueue("Truncated header observed.");
                            break;
                        }

                        string tag = text.Substring(6, colon2 - 6);
                        string expectedEnd = $":END:{tag}";
                        if (!text.EndsWith(expectedEnd, StringComparison.Ordinal))
                        {
                            errors.Enqueue($"Torn write observed: header tag '{tag}' did not match tail.");
                            break;
                        }
                    }
                    catch (IOException)
                    {
                        // Transient sharing retry on NTFS while another reader/move completes is expected.
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Transient NTFS replace-window access check.
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue($"Reader threw unexpected exception: {ex}");
                        break;
                    }
                }
            });

            await Task.WhenAll(syncWriter, asyncWriter);
            stopCts.Cancel();
            await reader;

            Assert.True(errors.IsEmpty, string.Join(Environment.NewLine, errors));

            // Zero orphaned temp files remain in target directory
            string[] leftoverTemps = Directory.GetFiles(tempDir, "*.tmp");
            Assert.Empty(leftoverTemps);

            // Final contents on disk must match a valid writer payload with no BOM
            byte[] finalBytes = File.ReadAllBytes(targetPath);
            Assert.False(finalBytes.Length >= 3 && finalBytes[0] == 0xEF && finalBytes[1] == 0xBB && finalBytes[2] == 0xBF);
            string finalText = Encoding.UTF8.GetString(finalBytes);
            Assert.StartsWith("START:", finalText);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task AtomicFileWriter_CanceledAsyncWrite_PreservesExistingFileAndCleansTempFiles()
    {
        string tempDir = CreateTempDirectory();
        string targetPath = Path.Combine(tempDir, "preserve.txt");

        try
        {
            const string original = "original intact contents\nline 2";
            await AtomicFileWriter.WriteAllTextAsync(targetPath, original);

            using var preCanceled = new CancellationTokenSource();
            preCanceled.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => AtomicFileWriter.WriteAllTextAsync(targetPath, "overwritten contents", preCanceled.Token));

            Assert.Equal(original, await File.ReadAllTextAsync(targetPath));
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [AvaloniaFact]
    public void ShellWindow_OpenConnectEditAndClose_UnsubscribesMessageReceivedAndIgnoresPostCloseMessages()
    {
        string tempDir = CreateTempDirectory();
        string filePath = Path.Combine(tempDir, "Sample.cs");
        AtomicFileWriter.WriteAllText(filePath, "class Sample { }\n");

        var engine = new TrackingEngineConnection();
        var doc = new Document(42, "class Sample { }\n".AsMemory(), filePath);
        engine.RegisterDocument(42, doc);

        var window = new ShellWindow();
        try
        {
            window.InitializeLayout();
            window.Show();
            Dispatcher.UIThread.RunJobs();

            window.ConnectEngine(engine);
            Assert.Equal(1, engine.SubscriberCount);

            var openDoc = new ShellWindow.OpenDocument(42, filePath, doc);
            window._activePane.OpenDocuments.Add(openDoc);
            window.SwitchToDocument(openDoc);
            Dispatcher.UIThread.RunJobs();

            // Simulate an edit arriving while connected
            doc.Insert(0, "// edited\n");
            byte[] liveChanged = new byte[BinaryMessageSerializer.HeaderSize + 128];
            int liveLen = BinaryMessageSerializer.WriteDocumentChanged(liveChanged, 42, 0, 10, 0, "// edited\n");
            engine.RaiseMessage(liveChanged.AsSpan(0, liveLen).ToArray());
            Dispatcher.UIThread.RunJobs();

            long syncBeforeClose = window.DocumentUiSyncVersion;
            Assert.True(syncBeforeClose >= 1);

            // Reset dirty state so Close() completes synchronously without modal prompt
            openDoc.IsDirty = false;
            window.Close();
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.IsWindowClosed);
            Assert.True(window.WindowClosingToken.IsCancellationRequested);
            Assert.Equal(0, engine.SubscriberCount);
            Assert.True(engine.Disposed);

            // Raising further engine messages after close must be a complete no-op with zero exceptions
            byte[] postCloseChanged = new byte[BinaryMessageSerializer.HeaderSize + 128];
            int postLen = BinaryMessageSerializer.WriteDocumentChanged(postCloseChanged, 42, 0, 5, 0, "// x\n");
            engine.RaiseMessage(postCloseChanged.AsSpan(0, postLen).ToArray());
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(syncBeforeClose, window.DocumentUiSyncVersion);
        }
        finally
        {
            CloseShellCleanly(window);
            TryDeleteDirectory(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task ShellWindow_SaveFileAsync_WritesAtomicallyWithoutBomAndClearsDirtyFlag()
    {
        string tempDir = CreateTempDirectory();
        string filePath = Path.Combine(tempDir, "SaveTest.cs");
        AtomicFileWriter.WriteAllText(filePath, "initial();");

        var engine = new TrackingEngineConnection();
        var window = new ShellWindow();
        try
        {
            window.InitializeLayout();
            window.Show();
            Dispatcher.UIThread.RunJobs();

            window.ConnectEngine(engine);

            string updated = "updated_atomic();\nline2();";
            var doc = new Document(7, updated.AsMemory(), filePath);
            engine.RegisterDocument(7, doc);

            var openDoc = new ShellWindow.OpenDocument(7, filePath, doc) { IsDirty = true };
            window._activePane.OpenDocuments.Add(openDoc);
            window.SwitchToDocument(openDoc);
            Dispatcher.UIThread.RunJobs();

            await window.SaveFileAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.False(openDoc.IsDirty);
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));

            byte[] savedBytes = await File.ReadAllBytesAsync(filePath);
            Assert.False(savedBytes.Length >= 3 && savedBytes[0] == 0xEF && savedBytes[1] == 0xBB && savedBytes[2] == 0xBF);
            Assert.Equal(updated, Encoding.UTF8.GetString(savedBytes));
            Assert.True(engine.SentCount >= 1);
        }
        finally
        {
            CloseShellCleanly(window);
            TryDeleteDirectory(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task FindReplaceFilesWindow_ReplaceAllAndImmediateClose_CompletesWithoutUnhandledExceptionsOrLeakedLocks()
    {
        string tempDir = CreateTempDirectory();
        try
        {
            for (int i = 0; i < 30; i++)
            {
                string file = Path.Combine(tempDir, $"file_{i:D2}.cs");
                AtomicFileWriter.WriteAllText(file, $"public class C{i} {{ string v = \"OLD_VAL\"; }}\n");
            }

            var window = new ShellWindow();
            FindReplaceFilesWindow? findWin = null;
            try
            {
                window.InitializeLayout();
                GetFileTree(window).SetRootPath(tempDir);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                findWin = new FindReplaceFilesWindow(window, showReplace: true);
                findWin.Show(window);
                Dispatcher.UIThread.RunJobs();

                var textBoxes = new List<TextBox>();
                var buttons = new List<Button>();
                CollectControls(findWin.Content as Visual, textBoxes, buttons);

                // First two TextBoxes in FindReplaceFilesWindow are Find and Replace inputs
                Assert.True(textBoxes.Count >= 2);
                textBoxes[0].Text = "OLD_VAL";
                textBoxes[1].Text = "NEW_VAL";

                var replaceAllBtn = buttons.FirstOrDefault(b =>
                    Avalonia.Automation.AutomationProperties.GetAutomationId(b) == "FindFiles.ReplaceAllButton");
                Assert.NotNull(replaceAllBtn);

                // Trigger Replace All and immediately close the dialog mid-flight
                replaceAllBtn!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                findWin.Close();
                Dispatcher.UIThread.RunJobs();

                // Close the owner window right behind it to verify linked cancellation tears down cleanly too
                window.Close();
                Dispatcher.UIThread.RunJobs();

                await Task.Delay(150);
                Dispatcher.UIThread.RunJobs();

                Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
            }
            finally
            {
                if (findWin != null && findWin.IsVisible)
                {
                    findWin.Close();
                }
                CloseShellCleanly(window);
            }
        }
        finally
        {
            // Also proves zero file handles were leaked on tempDir files
            TryDeleteDirectory(tempDir);
            Assert.False(Directory.Exists(tempDir));
        }
    }

    private sealed class FakeFormatterExtensionManager : IExtensionManager
    {
        private readonly Func<string, int, string, string, Task<string?>> _formatter;

        public FakeFormatterExtensionManager(string formattedOutput)
            : this((_, _, _, _) => Task.FromResult<string?>(formattedOutput))
        {
        }

        public FakeFormatterExtensionManager(Func<string, int, string, string, Task<string?>> formatter)
        {
            _formatter = formatter;
        }

        public int Port => 0;
        public event Action<string, ExtensionManifest> ExtensionRegistered = delegate { };
        public event Action<string, string>? PanelContentUpdated { add { } remove { } }
        public event Action<string>? ExtensionUnregistered { add { } remove { } }
        public event Action<string, string, string, string, string>? StatusBarItemUpdated { add { } remove { } }

        public void RaiseRegistered(string extensionId, ExtensionManifest manifest) =>
            ExtensionRegistered?.Invoke(extensionId, manifest);

        public void ExecuteCommand(string extensionId, string commandId) { }
        public void ExecuteCommandWithContext(string extensionId, string commandId, string activeFilePath, string activeContent) { }
        public void AddPendingToken(string token, string extensionId) { }
        public Task<string?> FormatDocumentAsync(string extensionId, int documentId, string filePath, string content) =>
            _formatter(extensionId, documentId, filePath, content);
        public void UninstallPlugin(string extensionId) { }
        public void InstallAndLaunchPlugin(string pluginDir) { }
    }

    [AvaloniaFact]
    public async Task SplitActivePane_SharesUndoRedoAndDirtyStateAcrossPanes_AndClosingDeduplicatesDirtyDocs()
    {
        string tempDir = CreateTempDirectory();
        string filePath = Path.Combine(tempDir, "SplitDoc.cs");
        AtomicFileWriter.WriteAllText(filePath, "int x = 1;\n");

        var engine = new TrackingEngineConnection();
        var doc = new Document(15, "int x = 1;\n".AsMemory(), filePath);
        engine.RegisterDocument(15, doc);

        var window = new ShellWindow();
        try
        {
            window.InitializeLayout();
            window.Show();
            Dispatcher.UIThread.RunJobs();

            window.ConnectEngine(engine);

            var pane1Doc = new ShellWindow.OpenDocument(15, filePath, doc);
            var pane1 = window._activePane;
            pane1.OpenDocuments.Add(pane1Doc);
            window.SwitchToDocument(pane1Doc);
            Dispatcher.UIThread.RunJobs();

            window.SplitActivePane(horizontal: true);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, window.EditorPanesCount);

            var pane2 = window._activePane;
            var pane2Doc = pane2.ActiveDocument;
            Assert.NotNull(pane2Doc);
            Assert.NotSame(pane1, pane2);
            Assert.Same(pane1Doc.SharedState, pane2Doc!.SharedState);
            Assert.Same(pane1Doc.UndoStack, pane2Doc.UndoStack);
            Assert.Same(pane1Doc.RedoStack, pane2Doc.RedoStack);

            // Edit via Pane 2's canvas so RecordUndoTransaction runs on SharedState
            pane2.Canvas.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "// " });
            Dispatcher.UIThread.RunJobs();

            Assert.Single(pane1Doc.UndoStack);
            doc.Insert(0, "// ");
            byte[] changedMsg = new byte[BinaryMessageSerializer.HeaderSize + 64];
            int changedLen = BinaryMessageSerializer.WriteDocumentChanged(changedMsg, 15, 0, 3, 0, "// ");
            engine.RaiseMessage(changedMsg.AsSpan(0, changedLen).ToArray());
            Dispatcher.UIThread.RunJobs();

            // Both panes reflect dirty state, yet OnClosing deduplicates to 1 dirty document
            Assert.True(pane1Doc.IsDirty);
            Assert.True(pane2Doc.IsDirty);
            Assert.Single(window.GetDeduplicatedDirtyDocuments());

            // Switching to Pane 1 and Undoing pops the edit pushed in Pane 2
            window.SetActivePane(pane1);
            window.PerformUndo();
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(pane1Doc.UndoStack);
            Assert.Single(pane2Doc.RedoStack);

            // SaveFileAsync clears SharedState.IsDirty across both panes
            await window.SaveFileAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.False(pane1Doc.IsDirty);
            Assert.False(pane2Doc.IsDirty);
            Assert.Empty(window.GetDeduplicatedDirtyDocuments());
        }
        finally
        {
            CloseShellCleanly(window);
            TryDeleteDirectory(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task SaveFileAsync_WithFormatOnSave_KeepsIsDirtyFalseAfterBatchEditResponse()
    {
        string originalFormatOnSave = SettingsManager.Get("editor.formatOnSave");
        string tempDir = CreateTempDirectory();
        string filePath = Path.Combine(tempDir, "FormatOnSave.cs");
        AtomicFileWriter.WriteAllText(filePath, "class Raw { }\n");

        var engine = new TrackingEngineConnection();
        const string rawText = "class Raw { }\n";
        const string formattedText = "class Formatted\n{\n}\n";
        var doc = new Document(21, rawText.AsMemory(), filePath);
        engine.RegisterDocument(21, doc);

        var fakeExt = new FakeFormatterExtensionManager(formattedText);
        var window = new ShellWindow();
        try
        {
            SettingsManager.Set("editor.formatOnSave", "true");
            window.InitializeLayout();
            window.ConnectExtensions(fakeExt);
            window.Show();
            Dispatcher.UIThread.RunJobs();

            fakeExt.RaiseRegistered("fmt-ext", new ExtensionManifest(
                "fmt-ext",
                new List<CommandDescriptor>(),
                new List<MenuItemDescriptor>(),
                new List<PanelDescriptor>(),
                new List<LanguageConfigDescriptor>(),
                new List<ToolbarItemDescriptor>(),
                new List<SettingDescriptor>(),
                new List<StatusBarItemDescriptor>(),
                new List<string> { ".cs" }));
            Dispatcher.UIThread.RunJobs();

            window.ConnectEngine(engine);

            var openDoc = new ShellWindow.OpenDocument(21, filePath, doc) { IsDirty = true };
            window._activePane.OpenDocuments.Add(openDoc);
            window.SwitchToDocument(openDoc);
            Dispatcher.UIThread.RunJobs();

            await window.SaveFileAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.False(openDoc.IsDirty);
            Assert.Equal(formattedText, await File.ReadAllTextAsync(filePath));

            // Simulate delayed BatchEditResponse arriving from engine for ReplaceDocumentText
            doc.Delete(0, doc.Length);
            doc.Insert(0, formattedText);
            var formatEdit = new[] { new TextEdit { Offset = 0, DeleteLength = rawText.Length, Text = formattedText } };
            byte[] batchResp = new byte[BinaryMessageSerializer.HeaderSize + 512];
            int batchLen = BinaryMessageSerializer.WriteBatchEditResponse(batchResp, 21, formatEdit);
            long syncBefore = window.DocumentUiSyncVersion;
            engine.RaiseMessage(batchResp.AsSpan(0, batchLen).ToArray());
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(syncBefore + 1, window.DocumentUiSyncVersion);
            Assert.False(openDoc.IsDirty);

            // A subsequent normal BatchEditResponse (not from formatOnSave) marks dirty as expected
            var normalEdit = new[] { new TextEdit { Offset = 0, DeleteLength = 0, Text = "//" } };
            byte[] normalResp = new byte[BinaryMessageSerializer.HeaderSize + 128];
            int normalLen = BinaryMessageSerializer.WriteBatchEditResponse(normalResp, 21, normalEdit);
            engine.RaiseMessage(normalResp.AsSpan(0, normalLen).ToArray());
            Dispatcher.UIThread.RunJobs();

            Assert.True(openDoc.IsDirty);
            openDoc.IsDirty = false;
        }
        finally
        {
            SettingsManager.Set("editor.formatOnSave", originalFormatOnSave);
            CloseShellCleanly(window);
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void SidebarFileTree_BuildRevealInExplorerStartInfo_UsesCrossPlatformSafeLaunchers()
    {
        string tempDir = CreateTempDirectory();
        string spacedDir = Path.Combine(tempDir, "folder with spaces");
        Directory.CreateDirectory(spacedDir);
        string spacedFile = Path.Combine(spacedDir, "my file.cs");
        AtomicFileWriter.WriteAllText(spacedFile, "// hi");

        try
        {
            var filePsi = SidebarFileTree.BuildRevealInExplorerStartInfo(spacedFile);
            var dirPsi = SidebarFileTree.BuildRevealInExplorerStartInfo(spacedDir);

            Assert.False(string.IsNullOrWhiteSpace(filePsi.FileName));
            Assert.False(string.IsNullOrWhiteSpace(dirPsi.FileName));

            if (OperatingSystem.IsWindows())
            {
                Assert.Equal("explorer.exe", filePsi.FileName);
                Assert.Contains("/select,", filePsi.Arguments, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(spacedFile, filePsi.Arguments, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(spacedDir, dirPsi.Arguments, StringComparison.OrdinalIgnoreCase);
            }
            else if (OperatingSystem.IsMacOS())
            {
                Assert.Equal("open", filePsi.FileName);
                Assert.Equal(new[] { "-R", spacedFile }, filePsi.ArgumentList);
            }
            else
            {
                Assert.Equal("xdg-open", filePsi.FileName);
                Assert.Equal(new[] { spacedDir }, filePsi.ArgumentList);
                Assert.Equal(new[] { spacedDir }, dirPsi.ArgumentList);
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [AvaloniaFact]
    public void TextEditorCanvas_VimDeleteLastLineOnCrlfDocument_LeavesZeroDanglingCarriageReturn()
    {
        var doc = new Document(1, "first line\r\nsecond line".AsMemory(), "crlf.cs");
        var canvas = new TextEditorCanvas { Document = doc };
        canvas.TextDeleteReceived += (offset, length) => doc.Delete(offset, length);

        canvas.MoveCaret(1, 3);
        canvas.VimDeleteCurrentLine();

        string remaining = doc.GetTextRange(0, doc.Length);
        Assert.Equal("first line", remaining);
        Assert.DoesNotContain("\r", remaining, StringComparison.Ordinal);
        Assert.Equal(0, canvas.CaretLine);
        Assert.Equal(0, canvas.CaretCol);
        canvas.DisposeResources();
    }

    [AvaloniaFact]
    public void TextEditorCanvas_AdjustCaretsForBatch_AdjustsSequentiallyAndClampsExtraCaretColumns()
    {
        var doc = new Document(2, "alpha\nbeta_long_line\ngamma".AsMemory(), "multi.cs");
        var canvas = new TextEditorCanvas { Document = doc };

        // Main caret at line 0 col 2 (offset 2); extra caret at line 1 col 12 (offset 18)
        canvas.MoveCaret(0, 2);
        canvas.AddExtraCaret(1, 12);
        Assert.Single(canvas.ExtraCarets);

        // Apply multi-edit batch in EngineHost order (descending by offset):
        // 1) Shrink line 1 from "beta_long_line" (14 chars) to "b" (1 char)
        // 2) Insert "XX" at offset 0
        var edits = new[]
        {
            new TextEdit { Offset = 0, DeleteLength = 0, Text = "XX" },
            new TextEdit { Offset = 7, DeleteLength = 13, Text = "" }
        };
        doc.Delete(7, 13);
        doc.Insert(0, "XX");

        canvas.AdjustCaretsForBatch(edits);

        // Main caret shifted right by "XX" -> (0, 4), offset 4
        Assert.Equal(0, canvas.CaretLine);
        Assert.Equal(4, canvas.CaretCol);
        Assert.Equal(4, canvas.GetCaretAbsoluteOffset());

        // Extra caret col 12 was deleted down to line 1 length ("b" -> printableLen = 1) and clamped cleanly
        Assert.Single(canvas.ExtraCarets);
        var extra = canvas.ExtraCarets[0];
        Assert.Equal(1, extra.Line);
        Assert.Equal(1, extra.Col);
        Assert.Equal(canvas.GetPrintableLineLength(1), extra.Col);
        Assert.InRange(extra.AbsoluteOffset, 0, doc.Length);
        canvas.DisposeResources();
    }

    [AvaloniaFact]
    public void TextEditorCanvas_SearchRegexTimeout_AndDetachCleanup_HandleSafely()
    {
        // 1. Regex catastrophic backtracking is bounded by timeout without hanging or crashing
        var evilInput = new string('a', 32) + "!";
        var doc = new Document(3, evilInput.AsMemory(), "regex.cs");
        var canvas = new TextEditorCanvas { Document = doc };
        try
        {
            canvas.Search("(a+)+$", matchCase: false, wholeWord: false, useRegex: true);
            Assert.True(canvas.SearchError == null || canvas.SearchError == "Search timed out");
        }
        finally
        {
            canvas.DisposeResources();
        }

        // 2. Closing ShellWindow detaches TextEditorCanvas and cleans up settings subscription, timer, and backbuffer
        var window = new ShellWindow();
        TextEditorCanvas activeCanvas;
        try
        {
            window.InitializeLayout();
            window.Show();
            Dispatcher.UIThread.RunJobs();

            activeCanvas = window.ActiveCanvas;
            Assert.True(activeCanvas.IsSubscribedToSettings);
            Assert.True(activeCanvas.IsCaretTimerEnabled);
        }
        finally
        {
            CloseShellCleanly(window);
        }

        Assert.False(activeCanvas.IsSubscribedToSettings);
        Assert.False(activeCanvas.IsCaretTimerEnabled);
        Assert.False(activeCanvas.HasSoftwareBackbuffer);
    }

    [AvaloniaFact]
    public void TextEditorCanvas_Render_WithStaleVisibleLinesAfterDocumentShrink_DoesNotThrow()
    {
        var doc = new Document(4, "line0\nline1\nline2\nline3\nline4".AsMemory(), "shrink.cs");
        var window = new ShellWindow();
        try
        {
            window.InitializeLayout();
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var canvas = window.ActiveCanvas;
            canvas.Document = doc;
            canvas.UpdateFoldingLayout();
            Dispatcher.UIThread.RunJobs();

            // Shrink document (delete trailing newlines) WITHOUT calling UpdateFoldingLayout yet,
            // leaving _visibleLines temporarily larger than doc.GetLineCount().
            doc.Delete(5, doc.Length - 5);
            Assert.Equal(1, doc.GetLineCount());

            canvas.Search("line", matchCase: false, wholeWord: false, useRegex: false);
            canvas.InvalidateVisual();
            Dispatcher.UIThread.RunJobs();

            Assert.True(TextEditorCanvas.TryGetLineRangeSafe(doc, 0, out long start, out long end));
            Assert.Equal(0, start);
            Assert.Equal(5, end);
            Assert.False(TextEditorCanvas.TryGetLineRangeSafe(doc, 4, out _, out _));
        }
        finally
        {
            CloseShellCleanly(window);
        }
    }

    [AvaloniaFact]
    public async Task SaveFileAsync_MidSaveEdit_PreservesIsDirtyTrue()
    {
        string originalFormatOnSave = SettingsManager.Get("editor.formatOnSave");
        string tempDir = CreateTempDirectory();
        string filePath = Path.Combine(tempDir, "MidSaveEdit.cs");
        AtomicFileWriter.WriteAllText(filePath, "class Initial { }\n");

        var engine = new TrackingEngineConnection();
        var doc = new Document(31, "class Initial { }\n".AsMemory(), filePath);
        engine.RegisterDocument(31, doc);

        var window = new ShellWindow();
        ShellWindow.OpenDocument? openDoc = null;
        try
        {
            var fakeExt = new FakeFormatterExtensionManager(async (_, _, _, _) =>
            {
                await Task.Yield();
                // Simulate a user edit arriving while FormatDocumentAsync is awaiting
                doc.Insert(0, "// mid-save user edit\n");
                openDoc!.SharedState.MarkEdit();
                openDoc.IsDirty = true;
                return "class StaleFormat { }\n";
            });

            SettingsManager.Set("editor.formatOnSave", "true");
            window.InitializeLayout();
            window.ConnectExtensions(fakeExt);
            window.Show();
            Dispatcher.UIThread.RunJobs();

            fakeExt.RaiseRegistered("fmt-ext", new ExtensionManifest(
                "fmt-ext",
                new List<CommandDescriptor>(),
                new List<MenuItemDescriptor>(),
                new List<PanelDescriptor>(),
                new List<LanguageConfigDescriptor>(),
                new List<ToolbarItemDescriptor>(),
                new List<SettingDescriptor>(),
                new List<StatusBarItemDescriptor>(),
                new List<string> { ".cs" }));
            Dispatcher.UIThread.RunJobs();

            window.ConnectEngine(engine);

            openDoc = new ShellWindow.OpenDocument(31, filePath, doc) { IsDirty = true };
            window._activePane.OpenDocuments.Add(openDoc);
            window.SwitchToDocument(openDoc);
            Dispatcher.UIThread.RunJobs();

            await window.SaveFileAsync();
            Dispatcher.UIThread.RunJobs();

            // Because an edit occurred mid-save, IsDirty must remain true and stale formatted text must NOT overwrite
            Assert.True(openDoc.IsDirty);
            Assert.Equal("class Initial { }\n", await File.ReadAllTextAsync(filePath));
            openDoc.IsDirty = false;
        }
        finally
        {
            SettingsManager.Set("editor.formatOnSave", originalFormatOnSave);
            CloseShellCleanly(window);
            TryDeleteDirectory(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task ReplaceWorkspaceMatchesAsync_WithOpenDocument_MarksPendingCleanBatchAndStaysCleanAfterBatchEditResponse()
    {
        string tempDir = CreateTempDirectory();
        string filePath = Path.Combine(tempDir, "ReplaceClean.cs");
        const string originalText = "public class OldName { int x = 1; }\n";
        const string expectedReplaced = "public class NewName { int x = 1; }\n";
        AtomicFileWriter.WriteAllText(filePath, originalText);

        var engine = new TrackingEngineConnection();
        var doc = new Document(33, originalText.AsMemory(), filePath);
        engine.RegisterDocument(33, doc);

        var window = new ShellWindow();
        try
        {
            window.InitializeLayout();
            GetFileTree(window).SetRootPath(tempDir);
            window.Show();
            Dispatcher.UIThread.RunJobs();

            window.ConnectEngine(engine);

            var openDoc = new ShellWindow.OpenDocument(33, filePath, doc);
            window._activePane.OpenDocuments.Add(openDoc);
            window.SwitchToDocument(openDoc);
            Dispatcher.UIThread.RunJobs();

            int replaced = await window.ReplaceWorkspaceMatchesAsync("OldName", "NewName", caseSensitive: true);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, replaced);
            Assert.False(openDoc.IsDirty);
            Assert.Equal(expectedReplaced, await File.ReadAllTextAsync(filePath));

            // Simulate engine echoing BatchEditResponse from ReplaceDocumentText
            doc.Delete(0, doc.Length);
            doc.Insert(0, expectedReplaced);
            var batchEdits = new[] { new TextEdit { Offset = 0, DeleteLength = originalText.Length, Text = expectedReplaced } };
            byte[] batchResp = new byte[BinaryMessageSerializer.HeaderSize + 512];
            int batchLen = BinaryMessageSerializer.WriteBatchEditResponse(batchResp, 33, batchEdits);
            engine.RaiseMessage(batchResp.AsSpan(0, batchLen).ToArray());
            Dispatcher.UIThread.RunJobs();

            Assert.False(openDoc.IsDirty);
        }
        finally
        {
            CloseShellCleanly(window);
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void RegisterSafeCancellation_WithDisposedCts_InvokesCallbackWithoutThrowing()
    {
        // ShellWindow and SidebarFileTree always Cancel() before Dispose() on teardown:
        var canceledCts = new CancellationTokenSource();
        CancellationToken canceledToken = canceledCts.Token;
        canceledCts.Cancel();
        canceledCts.Dispose();

        int callbackCount = 0;
        using var shellReg = ShellWindow.RegisterSafeCancellation(canceledToken, () => callbackCount++);
        using var treeReg = SidebarFileTree.RegisterSafeCancellation(canceledToken, () => callbackCount++);
        Assert.Equal(2, callbackCount);

        // Even an uncanceled disposed CTS token never throws ObjectDisposedException on registration:
        var disposedOnlyCts = new CancellationTokenSource();
        CancellationToken disposedOnlyToken = disposedOnlyCts.Token;
        disposedOnlyCts.Dispose();

        using var safeShellReg = ShellWindow.RegisterSafeCancellation(disposedOnlyToken, () => { });
        using var safeTreeReg = SidebarFileTree.RegisterSafeCancellation(disposedOnlyToken, () => { });
    }

    private static SidebarFileTree GetFileTree(ShellWindow window)
    {
        var explorerTab = Assert.IsType<TabItem>(window._sidebarTabControl.Items[0]);
        var explorerGrid = Assert.IsType<Grid>(explorerTab.Content);
        return explorerGrid.Children.OfType<SidebarFileTree>().Single();
    }

    private static void CollectControls(Visual? root, List<TextBox> textBoxes, List<Button> buttons)
    {
        if (root == null) return;
        if (root is TextBox tb) textBoxes.Add(tb);
        if (root is Button btn) buttons.Add(btn);
        foreach (var child in Avalonia.VisualTree.VisualExtensions.GetVisualChildren(root))
        {
            CollectControls(child, textBoxes, buttons);
        }
    }
}
