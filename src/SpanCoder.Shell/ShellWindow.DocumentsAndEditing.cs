using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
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

        public async Task TriggerOpenFileAsync()
        {
            try
            {
                var files = await this.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Open Text File",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("Text Files") { Patterns = new[] { "*.txt", "*.log", "*.cs", "*.md", "*.json" } },
                        new FilePickerFileType("All Files") { Patterns = new[] { "*" } }
                    }
                });

                if (files != null && files.Count > 0)
                {
                    var filePath = files[0].Path.LocalPath;
                    Dispatcher.UIThread.Post(() => LoadFile(filePath));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error opening file: {ex}");
            }
        }

        public void LoadFile(string filePath)
        {
            OpenFile(filePath);
        }

        internal void OpenFile(string filePath)
        {
            if (_engine == null) return;

            var existing = _openDocuments.FirstOrDefault(d => d.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                SwitchToDocument(existing);
                return;
            }

            var otherPaneDoc = _editorPanes
                .SelectMany(p => p.OpenDocuments)
                .FirstOrDefault(d => d.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase));
            if (otherPaneDoc != null)
            {
                var sharedCopy = new OpenDocument(otherPaneDoc.SharedState);
                _activePane.OpenDocuments.Add(sharedCopy);
                SwitchToDocument(sharedCopy);
                return;
            }

            byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize + 4 + filePath.Length * 2];
            BinaryMessageSerializer.WriteLoadFile(buffer, filePath);
            _engine.Send(buffer);

            _currentFilePath = filePath;
            _statusBar.Text = $"Loading {filePath}...";
            _ = RefreshGitStatusAsync();
        }

        internal void SwitchToDocument(OpenDocument openDoc)
        {
            if (_activeDocument == openDoc)
            {
                _activePane.UpdateDocumentView();
                return;
            }

            if (_activeDocument != null)
            {
                _activeDocument.CaretLine = _canvas.CaretLine;
                _activeDocument.CaretCol = _canvas.CaretCol;
                _activeDocument.ScrollX = _canvas.ScrollX;
                _activeDocument.ScrollY = _canvas.ScrollY;
            }

            _activeDocument = openDoc;
            _currentFilePath = openDoc.FilePath;
            _canvas.ClearSelection();
            _canvas.ClearExtraCarets();
            _canvas.Document = openDoc.Document;

            _canvas.ScrollX = openDoc.ScrollX;
            _canvas.ScrollY = openDoc.ScrollY;
            _canvas.MoveCaret(openDoc.CaretLine, openDoc.CaretCol);

            RebuildTabsUI();
            UpdateScrollbars();
            UpdateStatusBar();
            UpdateEditMenuState();
            UpdateInlayHintsAndCodeLens();
            TriggerHtmlPreviewUpdate();
            _activePane.UpdateDocumentView();
        }

        public string GetDocumentText(IDocumentView doc)
        {
            if (doc == null) return "";
            var sb = new System.Text.StringBuilder(doc.Length);
            int lineCount = doc.GetLineCount();
            for (int i = 0; i < lineCount; i++)
            {
                var lineSpan = doc.GetLine(i, out _, out var rented);
                sb.Append(lineSpan.ToString());
                if (rented != null) System.Buffers.ArrayPool<char>.Shared.Return(rented);
            }
            return sb.ToString();
        }

        public async Task SaveFileAsync()
        {
            var targetDoc = _activeDocument;
            if (targetDoc != null && targetDoc.Document != null)
            {
                try
                {
                    long expectedVersion = targetDoc.SharedState.CaptureEditVersion();
                    string text = GetDocumentText(targetDoc.Document);

                    bool formatOnSave = SettingsManager.Get<bool>("editor.formatOnSave", false);
                    string ext = System.IO.Path.GetExtension(targetDoc.FilePath) ?? "";
                    if (formatOnSave && _extensionManager != null && _formattersByFileExtension.TryGetValue(ext, out var extId))
                    {
                        _statusBar.Text = "Formatting document...";
                        string? formattedText = await _extensionManager.FormatDocumentAsync(extId, targetDoc.Id, targetDoc.FilePath, text);
                        if (_isWindowClosed || WindowClosingToken.IsCancellationRequested) return;
                        if (formattedText != null && formattedText != text && targetDoc.SharedState.CaptureEditVersion() == expectedVersion)
                        {
                            text = formattedText;
                            targetDoc.SharedState.MarkPendingCleanBatch();
                            ReplaceDocumentText(targetDoc.Id, text);
                            expectedVersion = targetDoc.SharedState.CaptureEditVersion();
                        }
                    }

                    await AtomicFileWriter.WriteAllTextAsync(targetDoc.FilePath, text, WindowClosingToken);
                    if (_isWindowClosed) return;

                    int savedDocId = targetDoc.Id;
                    bool modifiedDuringSave = targetDoc.SharedState.CaptureEditVersion() != expectedVersion;
                    if (!modifiedDuringSave)
                    {
                        foreach (var pane in _editorPanes)
                        {
                            bool paneChanged = false;
                            foreach (var paneDoc in pane.OpenDocuments.Where(d => d.Id == savedDocId))
                            {
                                paneDoc.IsDirty = false;
                                paneChanged = true;
                            }
                            if (paneChanged)
                            {
                                RebuildTabsUI(pane);
                            }
                        }
                        if (_engine != null)
                        {
                            byte[] saveMsg = new byte[BinaryMessageSerializer.HeaderSize];
                            BinaryMessageSerializer.WriteSaveFile(saveMsg, savedDocId);
                            _engine.Send(saveMsg);
                        }
                        _statusBar.Text = $"File saved: {targetDoc.FilePath}";
                    }
                    else
                    {
                        targetDoc.IsDirty = true;
                        foreach (var pane in _editorPanes)
                        {
                            if (pane.OpenDocuments.Any(d => d.Id == savedDocId))
                            {
                                RebuildTabsUI(pane);
                            }
                        }
                        _statusBar.Text = $"File saved (newer edits remain unsaved): {targetDoc.FilePath}";
                    }

                    if (!_isWindowClosed && !WindowClosingToken.IsCancellationRequested)
                    {
                        _ = RefreshGitStatusAsync();
                        RunLiveUnitTests();
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _statusBar.Text = $"Failed to save file: {ex.Message}";
                }
            }
        }

        private const int MaxUndoHistory = 500;
        private bool _isApplyingUndoRedo;

        private void RecordUndoTransaction(OpenDocument? openDoc, IDocumentView doc, TextEdit[] forwardEdits, int caretLineBefore, int caretColBefore)
        {
            if (_isApplyingUndoRedo || openDoc == null || forwardEdits.Length == 0) return;

            var sortedAsc = forwardEdits.OrderBy(e => e.Offset).ToArray();
            var inverseEdits = new TextEdit[sortedAsc.Length];
            int cumulativeDelta = 0;

            for (int i = 0; i < sortedAsc.Length; i++)
            {
                var edit = sortedAsc[i];
                int origOffset = Math.Clamp(edit.Offset, 0, doc.Length);
                int delLen = Math.Clamp(edit.DeleteLength, 0, doc.Length - origOffset);
                string removedText = delLen > 0 ? doc.GetTextRange(origOffset, delLen) : "";
                string insertedText = edit.Text ?? "";

                int postOffset = Math.Max(0, origOffset + cumulativeDelta);
                inverseEdits[i] = new TextEdit
                {
                    Offset = postOffset,
                    DeleteLength = insertedText.Length,
                    Text = removedText
                };
                cumulativeDelta += insertedText.Length - delLen;
            }

            var tx = new UndoTransaction
            {
                ForwardEdits = forwardEdits,
                InverseEdits = inverseEdits,
                CaretLineBefore = caretLineBefore,
                CaretColBefore = caretColBefore
            };

            openDoc.UndoStack.AddLast(tx);
            if (openDoc.UndoStack.Count > MaxUndoHistory)
            {
                openDoc.UndoStack.RemoveFirst();
            }
            openDoc.RedoStack.Clear();
            openDoc.SharedState.MarkEdit();
        }

        public void PerformUndo()
        {
            var doc = _activeDocument;
            if (doc == null || _engine == null || doc.UndoStack.Count == 0) return;

            var tx = doc.UndoStack.Last!.Value;
            doc.UndoStack.RemoveLast();
            doc.RedoStack.AddLast(tx);
            if (doc.RedoStack.Count > MaxUndoHistory)
            {
                doc.RedoStack.RemoveFirst();
            }
            doc.SharedState.MarkEdit();

            SendUndoRedoBatch(doc.Id, tx.InverseEdits);
        }

        public void PerformRedo()
        {
            var doc = _activeDocument;
            if (doc == null || _engine == null || doc.RedoStack.Count == 0) return;

            var tx = doc.RedoStack.Last!.Value;
            doc.RedoStack.RemoveLast();
            doc.UndoStack.AddLast(tx);
            if (doc.UndoStack.Count > MaxUndoHistory)
            {
                doc.UndoStack.RemoveFirst();
            }
            doc.SharedState.MarkEdit();

            SendUndoRedoBatch(doc.Id, tx.ForwardEdits);
        }

        private void SendUndoRedoBatch(int docId, TextEdit[] edits)
        {
            if (_engine == null || edits.Length == 0) return;
            _isApplyingUndoRedo = true;
            try
            {
                SendBatchEditToEngine(docId, edits);
            }
            finally
            {
                _isApplyingUndoRedo = false;
            }
        }

        private void SendBatchEditToEngine(int docId, TextEdit[] edits)
        {
            if (_engine == null) return;
            int textEditsBytes = 0;
            foreach (var edit in edits)
            {
                textEditsBytes += sizeof(int) * 3;
                if (edit.Text != null)
                {
                    textEditsBytes += edit.Text.Length * sizeof(char);
                }
            }
            byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + textEditsBytes];
            int len = BinaryMessageSerializer.WriteBatchEditRequest(buffer, docId, edits);
            byte[] finalBuffer = new byte[len];
            Array.Copy(buffer, 0, finalBuffer, 0, len);
            _engine.Send(finalBuffer);
        }

        private void ReplaceDocumentText(int docId, string newText)
        {
            if (_engine == null) return;
            var doc = _engine.GetDocument(docId);
            if (doc == null) return;

            var edits = new[]
            {
                new TextEdit { Offset = 0, DeleteLength = doc.Length, Text = newText }
            };

            var openDoc = _editorPanes.SelectMany(p => p.OpenDocuments).FirstOrDefault(d => d.Id == docId);
            RecordUndoTransaction(openDoc, doc, edits, _canvas.CaretLine, _canvas.CaretCol);
            SendBatchEditToEngine(docId, edits);
        }

        public async Task FormatActiveDocumentAsync()
        {
            if (_activeDocument != null && _activeDocument.Document != null && _extensionManager != null)
            {
                string ext = System.IO.Path.GetExtension(_activeDocument.FilePath) ?? "";
                if (_formattersByFileExtension.TryGetValue(ext, out var extId))
                {
                    _statusBar.Text = "Formatting document...";
                    string text = GetDocumentText(_activeDocument.Document);
                    string? formattedText = await _extensionManager.FormatDocumentAsync(extId, _activeDocument.Id, _activeDocument.FilePath, text);
                    if (formattedText != null)
                    {
                        if (formattedText != text)
                        {
                            ReplaceDocumentText(_activeDocument.Id, formattedText);
                            _statusBar.Text = "Document formatted.";
                        }
                        else
                        {
                            _statusBar.Text = "Document is already formatted.";
                        }
                    }
                    else
                    {
                        _statusBar.Text = "Formatting failed or timed out.";
                    }
                }
                else
                {
                    _statusBar.Text = $"No formatter registered for extension '{ext}'.";
                }
            }
        }

        private async Task CloseDocumentAsync(OpenDocument docToClose)
        {
            if (docToClose.IsDirty)
            {
                var dialog = new SaveChangesDialog(new List<string> { System.IO.Path.GetFileName(docToClose.FilePath) });
                await dialog.ShowDialog(this);
                if (_isWindowClosed) return;

                if (dialog.Result == SaveChangesDialog.DialogResult.Save)
                {
                    try
                    {
                        string text = GetDocumentText(docToClose.Document);
                        await AtomicFileWriter.WriteAllTextAsync(docToClose.FilePath, text, WindowClosingToken);
                        if (_isWindowClosed) return;
                        docToClose.IsDirty = false;
                        if (_engine != null)
                        {
                            byte[] saveMsg = new byte[BinaryMessageSerializer.HeaderSize];
                            BinaryMessageSerializer.WriteSaveFile(saveMsg, docToClose.Id);
                            _engine.Send(saveMsg);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        _statusBar.Text = $"Failed to save file: {ex.Message}";
                        return;
                    }
                }
                else if (dialog.Result == SaveChangesDialog.DialogResult.Cancel)
                {
                    return;
                }
            }

            var pane = _editorPanes.FirstOrDefault(p => p.OpenDocuments.Contains(docToClose));
            if (pane == null) return;

            int closedDocId = docToClose.Id;
            pane.OpenDocuments.Remove(docToClose);

            if (pane.OpenDocuments.Count == 0)
            {
                if (_editorPanes.Count > 1)
                {
                    UnsplitPane(pane);
                }
                else
                {
                    _activeDocument = null;
                    _currentFilePath = "Untitled";
                    _canvas.Document = null;
                    _canvas.MoveCaret(0, 0);
                    _canvas.ScrollX = 0;
                    _canvas.ScrollY = 0;
                    RebuildTabsUI(pane);
                    UpdateScrollbars();
                    UpdateStatusBar();
                    pane.UpdateDocumentView();
                }
            }
            else
            {
                if (pane.ActiveDocument == docToClose)
                {
                    var nextDoc = pane.OpenDocuments[^1];
                    if (_activePane == pane)
                    {
                        SwitchToDocument(nextDoc);
                    }
                    else
                    {
                        pane.ActiveDocument = nextDoc;
                        RebuildTabsUI(pane);
                    }
                }
                else
                {
                    RebuildTabsUI(pane);
                }
            }

            if (!_editorPanes.Any(p => p.OpenDocuments.Any(d => d.Id == closedDocId)))
            {
                NotifyEngineDocumentClosed(closedDocId);
            }

            UpdateEditMenuState();
        }

        private void RebuildTabsUI(EditorPane? pane = null)
        {
            pane ??= _activePane;
            if (pane == null) return;
            
            pane.TabsContainer.Children.Clear();
            SpanCoderDiagnostics.LogInformation($"[RebuildTabsUI] pane.OpenDocuments.Count={pane.OpenDocuments.Count}");
            foreach (var doc in pane.OpenDocuments)
            {
                var tabBorder = new AccessibleBorder
                {
                    Background = doc == pane.ActiveDocument ? new SolidColorBrush(Color.Parse("#1E1E1E")) : new SolidColorBrush(Color.Parse("#2D2D2D")),
                    BorderBrush = new SolidColorBrush(Color.Parse("#3D3D3D")),
                    BorderThickness = new Thickness(1, 1, 1, 0),
                    Padding = new Thickness(10, 4),
                    Margin = new Thickness(2, 0)
                };

                var tabContent = new StackPanel { Orientation = Orientation.Horizontal };
                string fileName = System.IO.Path.GetFileName(doc.FilePath);
                string tabName = doc.FilePath.StartsWith("extension://") 
                    ? "Extension: " + doc.FilePath.Substring("extension://".Length)
                    : fileName;
                AutomationProperties.SetAutomationId(tabBorder, $"Editor.Tab.{fileName}");
                AutomationProperties.SetName(tabBorder, tabName);
                var nameLabel = new TextBlock
                {
                    Text = tabName + (doc.IsDirty ? "*" : ""),
                    Foreground = doc == pane.ActiveDocument ? Brushes.White : Brushes.Gray,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12
                };
                tabContent.Children.Add(nameLabel);

                var closeButton = new Button
                {
                    Content = "\u00D7",
                    Background = Brushes.Transparent,
                    BorderBrush = Brushes.Transparent,
                    Foreground = Brushes.Gray,
                    Padding = new Thickness(4, 0),
                    Margin = new Thickness(8, 0, 0, 0),
                    FontSize = 12,
                    Focusable = false
                };
                AutomationProperties.SetAutomationId(closeButton, $"Editor.TabClose.{fileName}");
                AutomationProperties.SetName(closeButton, $"Close {tabName}");
                closeButton.PointerEntered += (s, e) => closeButton.Foreground = Brushes.Red;
                closeButton.PointerExited += (s, e) => closeButton.Foreground = Brushes.Gray;
                
                var localDoc = doc;
                closeButton.Click += (s, e) =>
                {
                    SetActivePane(pane);
                    SpanCoderDiagnostics.FireAndForget(CloseDocumentAsync(localDoc), nameof(CloseDocumentAsync));
                };
                tabContent.Children.Add(closeButton);

                tabBorder.Child = tabContent;
                
                tabBorder.PointerPressed += (s, e) =>
                {
                    SetActivePane(pane);
                    SwitchToDocument(localDoc);
                    pane.Canvas.Focus();
                    e.Handled = true;
                };

                pane.TabsContainer.Children.Add(tabBorder);
            }
        }

        private void RebuildTabsUI()
        {
            RebuildTabsUI(_activePane);
        }

        [Command("File.OpenFolder", "Open Folder", "File", "Ctrl+Shift+O")]
        [MenuItem("File.OpenFolder", "File/Open Folder", 11)]
        public static void OpenFolderCommand(ShellWindow window)
        {
            SpanCoderDiagnostics.FireAndForget(window.TriggerOpenFolderAsync(), nameof(OpenFolderCommand));
        }

        public void SetActivePane(EditorPane pane)
        {
            if (_activePane == pane) return;

            if (_activePane != null)
            {
                _activePane.Border.BorderBrush = Brushes.Transparent;
            }

            // Move overlays to new active pane
            if (_autocompleteBorder.Parent is Grid oldAutoGrid) oldAutoGrid.Children.Remove(_autocompleteBorder);
            if (_hoverBorder.Parent is Grid oldHoverGrid) oldHoverGrid.Children.Remove(_hoverBorder);
            if (_debugToolbar.Parent is Grid oldDebugGrid) oldDebugGrid.Children.Remove(_debugToolbar);

            _activePane = pane;
            _currentFilePath = _activePane.ActiveDocument?.FilePath ?? "Untitled";
            _activePane.Border.BorderBrush = new SolidColorBrush(Color.Parse("#007ACC"));

            pane.EditorGrid.Children.Add(_autocompleteBorder);
            pane.EditorGrid.Children.Add(_hoverBorder);
            pane.EditorGrid.Children.Add(_debugToolbar);

            RebuildTabsUI(pane);
            pane.UpdateScrollbars();
            UpdateStatusBar();
            UpdateEditMenuState();
            UpdateInlayHintsAndCodeLens();
        }

        public void SplitActivePane(bool horizontal)
        {
            SplitActivePane(horizontal, 0.5);
        }

        public void SplitActivePane(bool horizontal, double ratio)
        {
            if (_editorPanes.Count >= 2)
            {
                _statusBar.Text = "Maximum 2 editor panes supported.";
                return;
            }

            var newPane = new EditorPane(this);
            WireCanvasEvents(newPane);

            if (_activePane.ActiveDocument != null)
            {
                var originalDoc = _activePane.ActiveDocument;
                var copiedDoc = new OpenDocument(originalDoc.SharedState)
                {
                    CaretLine = originalDoc.CaretLine,
                    CaretCol = originalDoc.CaretCol,
                    ScrollX = originalDoc.ScrollX,
                    ScrollY = originalDoc.ScrollY
                };
                newPane.OpenDocuments.Add(copiedDoc);
                newPane.ActiveDocument = copiedDoc;
                newPane.Canvas.Document = copiedDoc.Document;
                newPane.Canvas.MoveCaret(copiedDoc.CaretLine, copiedDoc.CaretCol);
                newPane.Canvas.ScrollX = copiedDoc.ScrollX;
                newPane.Canvas.ScrollY = copiedDoc.ScrollY;
            }

            _editorPanes.Add(newPane);
            RebuildSplitLayout(horizontal, ratio);
            SetActivePane(newPane);

            // Update split handles visibility on all panes
            foreach (var pane in _editorPanes)
            {
                pane.UpdateSplitHandlesVisibility();
            }
        }

        public void UnsplitPane(EditorPane paneToRemove)
        {
            if (_editorPanes.Count < 2) return;

            var remainingPane = _editorPanes.First(p => p != paneToRemove);

            _editorPanes.Remove(paneToRemove);

            // Remove overlays
            if (_autocompleteBorder.Parent is Grid autoGrid) autoGrid.Children.Remove(_autocompleteBorder);
            if (_hoverBorder.Parent is Grid hoverGrid) hoverGrid.Children.Remove(_hoverBorder);
            if (_debugToolbar.Parent is Grid debugGrid) debugGrid.Children.Remove(_debugToolbar);

            _editorSplitContainer.Children.Clear();
            _editorSplitContainer.RowDefinitions.Clear();
            _editorSplitContainer.ColumnDefinitions.Clear();

            _editorSplitContainer.Children.Add(remainingPane);
            Grid.SetRow(remainingPane, 0);
            Grid.SetColumn(remainingPane, 0);
            Grid.SetRowSpan(remainingPane, 1);
            Grid.SetColumnSpan(remainingPane, 1);

            SetActivePane(remainingPane);

            // Update split handles visibility on the remaining pane
            remainingPane.UpdateSplitHandlesVisibility();

            // Force layout update to restore everything back to normal
            _editorSplitContainer.InvalidateMeasure();
            _editorSplitContainer.InvalidateArrange();
        }

        public void UnsplitActivePane()
        {
            UnsplitPane(_activePane);
        }

        private void RebuildSplitLayout(bool horizontal)
        {
            RebuildSplitLayout(horizontal, 0.5);
        }

        private void RebuildSplitLayout(bool horizontal, double ratio)
        {
            _editorSplitContainer.Children.Clear();
            _editorSplitContainer.RowDefinitions.Clear();
            _editorSplitContainer.ColumnDefinitions.Clear();

            if (_editorPanes.Count == 1)
            {
                _editorSplitContainer.Children.Add(_editorPanes[0]);
                Grid.SetRow(_editorPanes[0], 0);
                Grid.SetColumn(_editorPanes[0], 0);
            }
            else if (_editorPanes.Count == 2)
            {
                var pane1 = _editorPanes[0];
                var pane2 = _editorPanes[1];

                var splitter = new GridSplitter
                {
                    Background = new SolidColorBrush(Color.Parse("#2D2D2D")),
                };

                // Clamp ratio to a reasonable range
                ratio = Math.Max(0.1, Math.Min(0.9, ratio));

                if (horizontal)
                {
                    _editorSplitContainer.RowDefinitions.Add(new RowDefinition(new GridLength(ratio, GridUnitType.Star)));
                    _editorSplitContainer.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                    _editorSplitContainer.RowDefinitions.Add(new RowDefinition(new GridLength(1.0 - ratio, GridUnitType.Star)));

                    splitter.Height = 4;
                    splitter.HorizontalAlignment = HorizontalAlignment.Stretch;
                    splitter.ResizeDirection = GridResizeDirection.Rows;

                    _editorSplitContainer.Children.Add(pane1);
                    Grid.SetRow(pane1, 0);

                    _editorSplitContainer.Children.Add(splitter);
                    Grid.SetRow(splitter, 1);

                    _editorSplitContainer.Children.Add(pane2);
                    Grid.SetRow(pane2, 2);
                }
                else
                {
                    _editorSplitContainer.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(ratio, GridUnitType.Star)));
                    _editorSplitContainer.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
                    _editorSplitContainer.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1.0 - ratio, GridUnitType.Star)));

                    splitter.Width = 4;
                    splitter.VerticalAlignment = VerticalAlignment.Stretch;
                    splitter.ResizeDirection = GridResizeDirection.Columns;

                    _editorSplitContainer.Children.Add(pane1);
                    Grid.SetColumn(pane1, 0);

                    _editorSplitContainer.Children.Add(splitter);
                    Grid.SetColumn(splitter, 1);

                    _editorSplitContainer.Children.Add(pane2);
                    Grid.SetColumn(pane2, 2);
                }
            }
        }

        private void WireCanvasEvents(EditorPane pane)
        {
            var canvas = pane.Canvas;
            int lastBlameLine = -1;
            IDocumentView? lastBlameDoc = null;

            canvas.TextInputReceived += (offset, text) =>
            {
                if (canvas.Document == null || _engine == null) return;
                RecordUndoTransaction(
                    pane.ActiveDocument,
                    canvas.Document,
                    new[] { new TextEdit { Offset = offset, DeleteLength = 0, Text = text } },
                    canvas.CaretLine,
                    canvas.CaretCol);

                byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize + 4 + text.Length * 2];
                BinaryMessageSerializer.WriteInsertText(buffer, canvas.Document.Id, offset, text);
                _engine.Send(buffer);

                if (_collabClient != null && _collabClient.IsConnected)
                {
                    for (int i = 0; i < text.Length; i++)
                    {
                        _ = _collabClient.SendInsertAsync(offset + i, text[i]);
                    }
                }
            };

            canvas.TextDeleteReceived += (offset, len) =>
            {
                if (canvas.Document == null || _engine == null) return;
                RecordUndoTransaction(
                    pane.ActiveDocument,
                    canvas.Document,
                    new[] { new TextEdit { Offset = offset, DeleteLength = len, Text = "" } },
                    canvas.CaretLine,
                    canvas.CaretCol);

                byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize + 4];
                BinaryMessageSerializer.WriteDeleteText(buffer, canvas.Document.Id, offset, len);
                _engine.Send(buffer);

                if (_collabClient != null && _collabClient.IsConnected)
                {
                    for (int i = 0; i < len; i++)
                    {
                        _ = _collabClient.SendDeleteAsync(offset);
                    }
                }
            };

            canvas.BatchEditReceived += (edits) =>
            {
                LogHelper.Log($"[ShellWindow] canvas.BatchEditReceived: editsCount={edits.Length}");
                if (canvas.Document == null || _engine == null) return;
                RecordUndoTransaction(pane.ActiveDocument, canvas.Document, edits, canvas.CaretLine, canvas.CaretCol);
                SendBatchEditToEngine(canvas.Document.Id, edits);
            };

            canvas.UndoRequested += () =>
            {
                SetActivePane(pane);
                PerformUndo();
            };
            canvas.RedoRequested += () =>
            {
                SetActivePane(pane);
                PerformRedo();
            };

            canvas.CaretMoved += () =>
            {
                UpdateStatusBar();
                if (_collabClient != null && _collabClient.IsConnected && canvas.Document != null)
                {
                    SpanCoderDiagnostics.FireAndForget(
                        _collabClient.SendCursorAsync(canvas.CaretLine, canvas.CaretCol, canvas.SelectionStartOffset, canvas.SelectionEndOffset),
                        "SendCollabCursor");
                }

                // Inline Git Blame
                if (_gitProvider == null) return;

                if (canvas.Document == null || string.IsNullOrEmpty(canvas.Document.FilePath))
                {
                    canvas.ActiveLineGitBlame = null;
                    lastBlameDoc = null;
                    return;
                }

                int currentLine = canvas.CaretLine;
                var currentDoc = canvas.Document;
                if (currentLine == lastBlameLine && currentDoc == lastBlameDoc) return;
                lastBlameLine = currentLine;
                lastBlameDoc = currentDoc;

                canvas.ActiveLineGitBlame = null;

                SpanCoderDiagnostics.FireAndForget(async () =>
                {
                    try
                    {
                        string? blameText = await _gitProvider.GetLineBlameAsync(currentDoc.FilePath, currentLine + 1);
                        if (canvas.CaretLine == currentLine && canvas.Document == currentDoc)
                        {
                            canvas.ActiveLineGitBlame = blameText;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        SpanCoderDiagnostics.LogDebug($"[ShellWindow] Git blame failed: {ex.Message}");
                        if (canvas.CaretLine == currentLine && canvas.Document == currentDoc)
                        {
                            canvas.ActiveLineGitBlame = null;
                        }
                    }
                }, "CaretMovedGitBlame");
            };

            canvas.VimModeChanged += UpdateStatusBar;

            canvas.AutocompleteRequested += (offset) =>
            {
                if (canvas.Document == null || _engine == null) return;
                byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteAutocompleteRequest(buffer, canvas.Document.Id, offset);
                _engine.Send(buffer);
            };

            canvas.HoverRequested += (offset, x, y) =>
            {
                if (canvas.Document == null || _engine == null) return;
                _lastHoverMouseX = x;
                _lastHoverMouseY = y;
                byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteHoverRequest(buffer, canvas.Document.Id, offset);
                _engine.Send(buffer);
            };

            canvas.GotoDefinitionRequested += (offset) =>
            {
                if (canvas.Document == null || _engine == null) return;
                byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteGotoDefinitionRequest(buffer, canvas.Document.Id, offset);
                _engine.Send(buffer);
            };

            canvas.FindReferencesRequested += (offset) =>
            {
                if (canvas.Document == null || _engine == null) return;
                byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteFindReferencesRequest(buffer, canvas.Document.Id, offset);
                _engine.Send(buffer);
            };

            canvas.RenameRequested += (offset) => SpanCoderDiagnostics.FireAndForget(async () =>
            {
                if (canvas.Document == null || _engine == null) return;
                string word = GetWordAtCaret();
                if (string.IsNullOrEmpty(word)) return;

                var dialog = new RenameDialog(word);
                await dialog.ShowDialog(this);
                if (!string.IsNullOrEmpty(dialog.Result) && dialog.Result != word)
                {
                    byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize + 4 + dialog.Result.Length * 2];
                    BinaryMessageSerializer.WriteRenameRequest(buffer, canvas.Document.Id, offset, dialog.Result);
                    _engine.Send(buffer);
                }
            }, "CanvasRenameRequested");

            canvas.MouseMovedOrLeft += HideHover;

            canvas.BreakpointsChanged += (bps) =>
            {
                _debugBreakpointsList.ItemsSource = bps.Select(bp => $"Line {bp}").ToList();
                if (_isDebugging)
                {
                    SendBreakpointsToEngine();
                }
            };

            canvas.AutocompleteUpRequested += OnAutocompleteUp;
            canvas.AutocompleteDownRequested += OnAutocompleteDown;
            canvas.AutocompleteCommitRequested += OnAutocompleteCommit;
            canvas.AutocompleteCancelRequested += HideAutocomplete;

            canvas.CutRequested += () => SpanCoderDiagnostics.FireAndForget(ExecuteCutAsync(), nameof(ExecuteCutAsync));
            canvas.CopyRequested += () => SpanCoderDiagnostics.FireAndForget(ExecuteCopyAsync(), nameof(ExecuteCopyAsync));
            canvas.PasteRequested += () => SpanCoderDiagnostics.FireAndForget(ExecutePasteAsync(), nameof(ExecutePasteAsync));
            canvas.ExtensionContextMenuItemClicked += OnCommandInvoked;

            foreach (var item in _extensionContextMenuItems)
            {
                canvas.ExtensionContextMenuItems.Add(item);
            }
        }

        [Command("File.OpenSolution", "Open Solution", "File", "Ctrl+Shift+L")]
        [MenuItem("File.OpenSolution", "File/Open Solution", 12)]
        public static void OpenSolutionCommand(ShellWindow window)
        {
            SpanCoderDiagnostics.FireAndForget(window.TriggerOpenSolutionAsync(), nameof(OpenSolutionCommand));
        }

        public async Task TriggerOpenSolutionAsync()
        {
            try
            {
                var files = await this.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Open Solution",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("Visual Studio Solutions") { Patterns = new[] { "*.slnx", "*.sln" } },
                        new FilePickerFileType("All Files") { Patterns = new[] { "*" } }
                    }
                });

                if (files != null && files.Count > 0)
                {
                    var filePath = files[0].Path.LocalPath;
                    Dispatcher.UIThread.Post(() => _fileTree.SetRootPath(filePath));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error opening solution: {ex}");
            }
        }

        public async Task TriggerOpenFolderAsync()
        {
            try
            {
                var folders = await this.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Open Workspace Folder",
                    AllowMultiple = false
                });

                if (folders != null && folders.Count > 0)
                {
                    var folderPath = folders[0].Path.LocalPath;
                    Dispatcher.UIThread.Post(() => _fileTree.SetRootPath(folderPath));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error opening folder: {ex}");
            }
        }


        [Command("Edit.Undo", "Undo", "Edit", "Ctrl+Z")]
        [MenuItem("Edit.Undo", "Edit/Undo", 1)]
        public static void UndoCommand(ShellWindow window)
        {
            window.PerformUndo();
        }

        [Command("Edit.Redo", "Redo", "Edit", "Ctrl+Y")]
        [MenuItem("Edit.Redo", "Edit/Redo", 2)]
        public static void RedoCommand(ShellWindow window)
        {
            window.PerformRedo();
        }

        [Command("Edit.Cut", "Cut", "Edit", "Ctrl+X")]
        [MenuItem("Edit.Cut", "Edit/Cut", 10)]
        public static void CutCommand(ShellWindow window)
        {
            SpanCoderDiagnostics.FireAndForget(window.ExecuteCutAsync(), nameof(CutCommand));
        }

        [Command("Edit.Copy", "Copy", "Edit", "Ctrl+C")]
        [MenuItem("Edit.Copy", "Edit/Copy", 20)]
        public static void CopyCommand(ShellWindow window)
        {
            SpanCoderDiagnostics.FireAndForget(window.ExecuteCopyAsync(), nameof(CopyCommand));
        }

        [Command("Edit.Paste", "Paste", "Edit", "Ctrl+V")]
        [MenuItem("Edit.Paste", "Edit/Paste", 30)]
        public static void PasteCommand(ShellWindow window)
        {
            SpanCoderDiagnostics.FireAndForget(window.ExecutePasteAsync(), nameof(PasteCommand));
        }

        [Command("Edit.Find", "Quick Find", "Edit", "Ctrl+F")]
        [MenuItem("Edit.Find", "Edit/Find and Replace/Quick Find", 60)]
        public static void FindCommand(ShellWindow window)
        {
            window._activePane.ShowFindReplace(showReplace: false);
        }

        [Command("Edit.Replace", "Quick Replace", "Edit", "Ctrl+H")]
        [MenuItem("Edit.Replace", "Edit/Find and Replace/Quick Replace", 70)]
        public static void ReplaceCommand(ShellWindow window)
        {
            window._activePane.ShowFindReplace(showReplace: true);
        }

        [Command("Edit.FindInFiles", "Find in Files", "Edit", "Ctrl+Shift+F")]
        [MenuItem("Edit.FindInFiles", "Edit/Find and Replace/Find in Files", 71)]
        public static void FindInFilesCommand(ShellWindow window)
        {
            window.ShowFindReplaceFilesWindow(showReplace: false);
        }

        [Command("Edit.ReplaceInFiles", "Replace in Files", "Edit", "Ctrl+Shift+H")]
        [MenuItem("Edit.ReplaceInFiles", "Edit/Find and Replace/Replace in Files", 72)]
        public static void ReplaceInFilesCommand(ShellWindow window)
        {
            window.ShowFindReplaceFilesWindow(showReplace: true);
        }

        public void ShowFindReplaceFilesWindow(bool showReplace)
        {
            if (_findReplaceFilesWindow == null)
            {
                _findReplaceFilesWindow = new FindReplaceFilesWindow(this, showReplace);
                _findReplaceFilesWindow.Closed += (s, e) => _findReplaceFilesWindow = null;
                _findReplaceFilesWindow.Show(this);
            }
            else
            {
                _findReplaceFilesWindow.FocusSearch(selectedText(this), showReplace);
                _findReplaceFilesWindow.Activate();
            }
        }

        public void DisplayWorkspaceSearchResults(string query, List<Glacier.Grep.SearchResult> results)
        {
            _findResultsPanel.DisplayResults(query, results, WorkspaceRootPath ?? "");
            _bottomTabControl.SelectedItem = _findResultsTab;
        }

        private static string? selectedText(ShellWindow window)
        {
            string sel = window._canvas.GetSelectedText(out _, out _);
            return (string.IsNullOrEmpty(sel) || sel.Contains('\n') || sel.Contains('\r')) ? null : sel;
        }

        public void ReplaceWorkspaceMatches(string findText, string replaceText, bool caseSensitive) =>
            _ = ReplaceWorkspaceMatchesAsync(findText, replaceText, caseSensitive);

        public async Task<int> ReplaceWorkspaceMatchesAsync(
            string findText,
            string replaceText,
            bool caseSensitive,
            bool wholeWord = false,
            bool useRegex = false,
            string? fileFilter = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(findText) || _isWindowClosed) return 0;

            CancellationTokenSource? linkedCts = null;
            try
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(WindowClosingToken, cancellationToken);
            }
            catch (ObjectDisposedException)
            {
                return 0;
            }

            using (linkedCts)
            {
                CancellationToken ct = linkedCts.Token;
                if (ct.IsCancellationRequested) return 0;

                string? wsPath = WorkspaceRootPath;
                if (string.IsNullOrEmpty(wsPath)) return 0;

                string scanRoot = File.Exists(wsPath) ? (Path.GetDirectoryName(wsPath) ?? wsPath) : wsPath;

                string basePattern = useRegex ? findText : System.Text.RegularExpressions.Regex.Escape(findText);
                string pattern = wholeWord ? $@"\b(?:{basePattern})\b" : basePattern;
                var regexOptions = System.Text.RegularExpressions.RegexOptions.Multiline;
                if (!caseSensitive)
                {
                    regexOptions |= System.Text.RegularExpressions.RegexOptions.IgnoreCase;
                }

                System.Text.RegularExpressions.Regex regex;
                try
                {
                    regex = new System.Text.RegularExpressions.Regex(pattern, regexOptions);
                }
                catch (ArgumentException ex)
                {
                    SpanCoderDiagnostics.LogWarning($"[ShellWindow] Invalid replace regex '{pattern}': {ex.Message}");
                    return 0;
                }

                int totalReplaced = 0;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    bool searchAsRegex = useRegex || wholeWord;
                    var searchEngine = new Glacier.Grep.SearchEngine(scanRoot);
                    var results = await searchEngine.SearchAsync(pattern, isRegex: searchAsRegex, caseSensitive: caseSensitive);
                    ct.ThrowIfCancellationRequested();

                    if (!string.IsNullOrWhiteSpace(fileFilter))
                    {
                        string[] filters = fileFilter.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        var inclusions = filters.Where(f => !f.StartsWith("!")).ToList();
                        var exclusions = filters.Where(f => f.StartsWith("!")).Select(f => f.Substring(1)).ToList();

                        results = results.Where(r =>
                        {
                            string fileName = Path.GetFileName(r.FilePath);
                            if (inclusions.Count > 0)
                            {
                                bool included = inclusions.Any(inc =>
                                    System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(inc, fileName, ignoreCase: true));
                                if (!included) return false;
                            }
                            if (exclusions.Count > 0)
                            {
                                bool excluded = exclusions.Any(exc =>
                                    System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(exc, fileName, ignoreCase: true) ||
                                    r.FilePath.Contains(exc.Replace("*", "").Replace("\\", "/"), StringComparison.OrdinalIgnoreCase));
                                if (excluded) return false;
                            }
                            return true;
                        }).ToList();
                    }

                    var fileGroups = results.GroupBy(r => Path.GetFullPath(Path.Combine(scanRoot, r.FilePath)));
                    foreach (var group in fileGroups)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (_isWindowClosed) break;

                        string fullPath = group.Key;
                        var openDocs = _editorPanes
                            .SelectMany(p => p.OpenDocuments)
                            .Where(d => string.Equals(d.FilePath, fullPath, StringComparison.OrdinalIgnoreCase))
                            .ToList();

                        if (openDocs.Count > 0)
                        {
                            var primaryDoc = openDocs[0];
                            string content = GetDocumentText(primaryDoc.Document);
                            int matchCount = regex.Matches(content).Count;
                            if (matchCount == 0) continue;

                            string newContent = regex.Replace(content, replaceText);
                            long expectedVersion = primaryDoc.SharedState.CaptureEditVersion();
                            if (!_isWindowClosed && !ct.IsCancellationRequested && _engine != null)
                            {
                                primaryDoc.SharedState.MarkPendingCleanBatch();
                                ReplaceDocumentText(primaryDoc.Id, newContent);
                                expectedVersion = primaryDoc.SharedState.CaptureEditVersion();
                            }
                            if (File.Exists(fullPath))
                            {
                                await AtomicFileWriter.WriteAllTextAsync(fullPath, newContent, ct);
                                if (!_isWindowClosed && primaryDoc.SharedState.CaptureEditVersion() == expectedVersion)
                                {
                                    primaryDoc.IsDirty = false;
                                    foreach (var pane in _editorPanes)
                                    {
                                        if (pane.OpenDocuments.Any(d => d.Id == primaryDoc.Id))
                                        {
                                            RebuildTabsUI(pane);
                                        }
                                    }
                                }
                            }
                            totalReplaced += matchCount;
                        }
                        else if (File.Exists(fullPath))
                        {
                            string content = await File.ReadAllTextAsync(fullPath, ct);
                            int matchCount = regex.Matches(content).Count;
                            if (matchCount == 0) continue;

                            string newContent = regex.Replace(content, replaceText);
                            await AtomicFileWriter.WriteAllTextAsync(fullPath, newContent, ct);
                            totalReplaced += matchCount;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return totalReplaced;
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[ShellWindow] ReplaceWorkspaceMatchesAsync error: {ex.Message}");
                }

                return totalReplaced;
            }
        }

        public async Task ExecuteCutAsync()
        {
            if (_canvas.Document == null || _engine == null) return;
            if (_canvas.VimEnabled && _canvas.VimMode == VimMode.Normal) return;
            var clipboard = Clipboard;
            if (clipboard == null) return;
            string text = _canvas.GetSelectedText(out int start, out int len);
            if (len > 0)
            {
                try
                {
                    await clipboard.SetTextAsync(text);
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[ShellWindow] Cut Clipboard error: {ex.Message}");
                }

                RecordUndoTransaction(
                    _activeDocument,
                    _canvas.Document,
                    new[] { new TextEdit { Offset = start, DeleteLength = len, Text = "" } },
                    _canvas.CaretLine,
                    _canvas.CaretCol);

                byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize + 4];
                BinaryMessageSerializer.WriteDeleteText(buffer, _canvas.Document.Id, start, len);
                _engine.Send(buffer);
            }
        }

        public async Task ExecuteCopyAsync()
        {
            if (_canvas.Document == null) return;
            var clipboard = Clipboard;
            if (clipboard == null) return;
            string text = _canvas.GetSelectedText(out int start, out int len);
            if (len > 0)
            {
                try
                {
                    await clipboard.SetTextAsync(text);
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[ShellWindow] Copy Clipboard error: {ex.Message}");
                }
            }
        }

        public async Task ExecutePasteAsync()
        {
            if (_canvas.Document == null || _engine == null) return;
            if (_canvas.VimEnabled && _canvas.VimMode == VimMode.Normal) return;
            var clipboard = Clipboard;
            if (clipboard == null) return;
            try
            {
                string? text = await clipboard.GetTextAsync();
                if (!string.IsNullOrEmpty(text))
                {
                    bool hasSel = _canvas.HasSelection(out int start, out int len);
                    if (hasSel)
                    {
                        var edits = new[] { new TextEdit { Offset = start, DeleteLength = len, Text = text } };
                        RecordUndoTransaction(_activeDocument, _canvas.Document, edits, _canvas.CaretLine, _canvas.CaretCol);
                        SendBatchEditToEngine(_canvas.Document.Id, edits);
                    }
                    else
                    {
                        int offset = _canvas.GetCaretAbsoluteOffset();
                        RecordUndoTransaction(
                            _activeDocument,
                            _canvas.Document,
                            new[] { new TextEdit { Offset = offset, DeleteLength = 0, Text = text } },
                            _canvas.CaretLine,
                            _canvas.CaretCol);
                        byte[] insBuf = new byte[BinaryMessageSerializer.HeaderSize + 4 + text.Length * 2];
                        BinaryMessageSerializer.WriteInsertText(insBuf, _canvas.Document.Id, offset, text);
                        _engine.Send(insBuf);
                    }
                }
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[ShellWindow] Paste Clipboard error: {ex.Message}");
            }
        }

        private void UpdateEditMenuState()
        {
            if (_mainMenu == null) return;
            var editMenu = _mainMenu.Items.OfType<MenuItem>().FirstOrDefault(x => (x.Header as string) == "Edit");
            if (editMenu == null) return;

            bool hasActiveDoc = _activeDocument != null;

            var cutItem = editMenu.Items.OfType<MenuItem>().FirstOrDefault(x => (x.Header as string) == "Cut");
            var copyItem = editMenu.Items.OfType<MenuItem>().FirstOrDefault(x => (x.Header as string) == "Copy");
            var pasteItem = editMenu.Items.OfType<MenuItem>().FirstOrDefault(x => (x.Header as string) == "Paste");

            if (cutItem != null) cutItem.IsEnabled = hasActiveDoc;
            if (copyItem != null) copyItem.IsEnabled = hasActiveDoc;
            if (pasteItem != null) pasteItem.IsEnabled = hasActiveDoc;
        }
        [Command("Edit.ToggleLineComment", "Toggle Line Comment", "Edit", "Ctrl+/")]
        [MenuItem("Edit.ToggleLineComment", "Edit/Comments/Toggle Line Comment", 40)]
        public static void ToggleLineCommentCommand(ShellWindow window)
        {
            window.ExecuteToggleLineComment();
        }

        [Command("Edit.ToggleBlockComment", "Toggle Block Comment", "Edit", "Ctrl+Shift+/")]
        [MenuItem("Edit.ToggleBlockComment", "Edit/Comments/Toggle Block Comment", 50)]
        public static void ToggleBlockCommentCommand(ShellWindow window)
        {
            window.ExecuteToggleBlockComment();
        }

        public void ExecuteToggleLineComment()
        {
            if (_canvas.Document == null || _engine == null) return;
            CommentHelper.ToggleLineComment(_canvas, _engine, _canvas.Document.FilePath);
        }

        public void ExecuteToggleBlockComment()
        {
            if (_canvas.Document == null || _engine == null) return;
            CommentHelper.ToggleBlockComment(_canvas, _engine, _canvas.Document.FilePath);
        }

        internal sealed class UndoTransaction
        {
            public TextEdit[] ForwardEdits { get; init; } = Array.Empty<TextEdit>();
            public TextEdit[] InverseEdits { get; init; } = Array.Empty<TextEdit>();
            public int CaretLineBefore { get; init; }
            public int CaretColBefore { get; init; }
        }

        internal sealed class SharedDocumentState
        {
            public int Id { get; }
            public string FilePath { get; set; }
            public IDocumentView Document { get; set; }
            private bool _isDirty;
            private long _editVersion;

            public bool IsDirty
            {
                get => _isDirty;
                set
                {
                    _isDirty = value;
                    if (value)
                    {
                        _editVersion++;
                    }
                }
            }

            public long EditVersion => _editVersion;
            public LinkedList<UndoTransaction> UndoStack { get; } = new();
            public LinkedList<UndoTransaction> RedoStack { get; } = new();
            private int _pendingCleanBatchCount;

            public SharedDocumentState(int id, string filePath, IDocumentView doc)
            {
                Id = id;
                FilePath = filePath;
                Document = doc;
            }

            public long CaptureEditVersion() => _editVersion;

            public void MarkEdit() => _editVersion++;

            public void MarkPendingCleanBatch() => _pendingCleanBatchCount++;

            public bool ConsumePendingCleanBatch()
            {
                if (_pendingCleanBatchCount > 0)
                {
                    _pendingCleanBatchCount--;
                    return true;
                }

                return false;
            }
        }

        public class OpenDocument
        {
            internal SharedDocumentState SharedState { get; }
            public int Id => SharedState.Id;
            public string FilePath
            {
                get => SharedState.FilePath;
                set => SharedState.FilePath = value;
            }
            public IDocumentView Document
            {
                get => SharedState.Document;
                set => SharedState.Document = value;
            }
            public int CaretLine { get; set; }
            public int CaretCol { get; set; }
            public double ScrollX { get; set; }
            public double ScrollY { get; set; }
            public bool IsDirty
            {
                get => SharedState.IsDirty;
                set => SharedState.IsDirty = value;
            }
            internal LinkedList<UndoTransaction> UndoStack => SharedState.UndoStack;
            internal LinkedList<UndoTransaction> RedoStack => SharedState.RedoStack;

            public OpenDocument(int id, string filePath, IDocumentView doc)
                : this(new SharedDocumentState(id, filePath, doc))
            {
            }

            internal OpenDocument(SharedDocumentState sharedState)
            {
                SharedState = sharedState ?? throw new ArgumentNullException(nameof(sharedState));
            }
        }

        public class MarketplaceExtension
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public string Description { get; set; } = "";
            public string ManifestJson { get; set; } = "";
            public bool IsInstalled { get; set; }
        }
    }
}
