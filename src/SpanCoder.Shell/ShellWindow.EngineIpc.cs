using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Avalonia;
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
        public long DocumentUiSyncVersion { get; private set; }

        public void ConnectEngine(IEngineConnection engine)
        {
            if (_engine != null)
            {
                DisconnectEngine();
            }

            _engine = engine;
            _engine.MessageReceived += OnEngineMessage;
            _aiChatPanel.SetEngineConnection(engine);
        }

        public void DisconnectEngine()
        {
            if (_engine != null)
            {
                _engine.MessageReceived -= OnEngineMessage;
                _engine = null;
            }
        }


        private const int MaxIpcMessageBytes = 16 * 1024 * 1024;

        private void OnEngineMessage(byte[] rawPayload)
        {
            if (!BinaryMessageSerializer.TryParseHeader(rawPayload, out var header)) return;
            if (header.Length < BinaryMessageSerializer.HeaderSize ||
                header.Length > rawPayload.Length ||
                header.Length > MaxIpcMessageBytes)
            {
                SpanCoderDiagnostics.LogWarning($"[ShellWindow] Rejected invalid IPC frame length: {header.Length} (raw={rawPayload.Length})");
                return;
            }

            if (header.Type == MessageTypes.EngineError)
            {
                string engineError = BinaryMessageSerializer.ParseStringPayload(rawPayload.AsSpan(0, header.Length));
                Dispatcher.UIThread.Post(() => { if (!_isWindowClosed) UpdateStatus(engineError); });
                return;
            }

            byte[] payload = new byte[header.Length];
            Array.Copy(rawPayload, 0, payload, 0, header.Length);

            Dispatcher.UIThread.Post(() =>
            {
                if (_engine == null || _isWindowClosed) return;

                if (BinaryMessageSerializer.TryParseHeader(payload, out var innerHeader))
                {
                    LogHelper.Log($"[ShellWindow] OnEngineMessage received: Type={innerHeader.Type}, DocumentId={innerHeader.DocumentId}, Length={innerHeader.Length}");
                    if (innerHeader.Type == MessageTypes.LoadFileResponse)
                    {
                        BinaryMessageSerializer.ParseLoadFileResponse(payload, out int docId);
                        var doc = _engine.GetDocument(docId);
                        if (doc != null)
                        {
                            ApplyLoadedDocumentOnUiThread(docId, doc);
                            DocumentUiSyncVersion++;
                        }
                    }
                    else if (innerHeader.Type == MessageTypes.DocumentChanged)
                    {
                        BinaryMessageSerializer.ParseDocumentChanged(payload, out int docId, out int offset, out int addedLength, out int deletedLength);
                        var doc = _engine.GetDocument(docId);
                        if (doc != null)
                        {
                            var panesWithDoc = _editorPanes.Where(p => p.OpenDocuments.Any(d => d.Id == docId)).ToList();
                            if (panesWithDoc.Count == 0)
                            {
                                ApplyLoadedDocumentOnUiThread(docId, doc);
                            }
                            else
                            {
                                // Incremental edit or background document update in existing panes
                                foreach (var pane in panesWithDoc)
                                {
                                    var paneDoc = pane.OpenDocuments.First(d => d.Id == docId);
                                    paneDoc.Document = doc;
                                    paneDoc.IsDirty = true;

                                    if (pane.ActiveDocument == paneDoc)
                                    {
                                        pane.Canvas.Document = doc;
                                        pane.Canvas.InvalidateVisual();
                                        pane.UpdateScrollbars();

                                        if (pane == _activePane)
                                        {
                                            pane.Canvas.AdjustCaret(offset, addedLength, deletedLength);
                                            TriggerHtmlPreviewUpdate();
                                        }
                                        else if (!string.IsNullOrEmpty(pane.Canvas.SearchQuery))
                                        {
                                            pane.Canvas.RefreshSearchMatches();
                                        }
                                    }
                                    RebuildTabsUI(pane);
                                }

                                UpdateStatusBar();
                                UpdateInlayHintsAndCodeLens();
                                RefreshOpenGitDiffViews(doc.FilePath);
                                RequestLspFoldingRanges(docId);
                            }

                            DocumentUiSyncVersion++;
                        }
                    }
                    else if (header.Type == MessageTypes.DiagnosticsReport)
                    {
                        var items = BinaryMessageSerializer.ParseDiagnosticsReport(payload, out int docId);
                        if (_canvas.Document != null && _canvas.Document.Id == docId)
                        {
                            _canvas.SetDiagnostics(items);
                        }
                    }
                    else if (header.Type == MessageTypes.FoldingRangeResponse)
                    {
                        var items = BinaryMessageSerializer.ParseFoldingRangeResponse(payload, out int docId);
                        var panesWithDoc = _editorPanes.Where(p => p.OpenDocuments.Any(d => d.Id == docId)).ToList();
                        foreach (var pane in panesWithDoc)
                        {
                            var paneDoc = pane.OpenDocuments.First(d => d.Id == docId);
                            if (pane.ActiveDocument == paneDoc)
                            {
                                pane.Canvas.SetFoldingRangesFromLsp(items.ToArray());
                                pane.UpdateScrollbars();
                            }
                        }
                    }
                    else if (header.Type == MessageTypes.AutocompleteResponse)
                    {
                        var items = BinaryMessageSerializer.ParseAutocompleteResponse(payload, out int docId, out int offset);
                        if (_canvas.Document != null && _canvas.Document.Id == docId && offset == _canvas.GetCaretAbsoluteOffset())
                        {
                            ShowAutocomplete(offset, items);
                        }
                    }
                    else if (header.Type == MessageTypes.HoverResponse)
                    {
                        string text = BinaryMessageSerializer.ParseHoverResponse(payload, out int docId, out int offset, out int startAbs, out int endAbs);
                        if (_canvas.Document != null && _canvas.Document.Id == docId)
                        {
                            ShowHover(text, _lastHoverMouseX, _lastHoverMouseY);
                        }
                    }
                    else if (header.Type == MessageTypes.GotoDefinitionResponse)
                    {
                        string filePath = BinaryMessageSerializer.ParseGotoDefinitionResponse(payload, out int docId, out int offset, out int line, out int character);
                        if (!string.IsNullOrEmpty(filePath) && System.IO.File.Exists(filePath))
                        {
                            var existing = _openDocuments.FirstOrDefault(d => d.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase));
                            if (existing != null)
                            {
                                SwitchToDocument(existing);
                                _canvas.MoveCaret(line, character);
                            }
                            else
                            {
                                _pendingNavigation = (filePath, line, character);
                                LoadFile(filePath);
                            }
                        }
                    }
                    else if (header.Type == MessageTypes.FindReferencesResponse)
                    {
                        var items = BinaryMessageSerializer.ParseFindReferencesResponse(payload, out int docId, out int offset);
                        _commandPalette.ShowReferences(items);
                    }
                    else if (header.Type == MessageTypes.RenameResponse)
                    {
                        bool success = BinaryMessageSerializer.ParseRenameResponse(payload, out int docId, out int offset);
                        _statusBar.Text = success ? "Rename completed successfully." : "Rename failed.";
                    }
                    else if (header.Type == MessageTypes.DocumentSymbolsResponse)
                    {
                        var items = BinaryMessageSerializer.ParseDocumentSymbolsResponse(payload, out int docId);
                        _commandPalette.ShowDocumentSymbols(items);
                    }
                    else if (header.Type == MessageTypes.DebugStoppedEvent)
                    {
                        string reason = BinaryMessageSerializer.ParseDebugStoppedEvent(payload, out int docId, out int line, out int character);
                        _canvas.DebugActiveLine = line;
                        _sidebarTabControl.SelectedItem = _debugTab;
                        _debugToolbar.IsVisible = true;
                        if (_canvas.Document != null && _canvas.Document.Id == docId)
                        {
                            _canvas.MoveCaret(line - 1, character - 1);
                        }
                    }
                    else if (header.Type == MessageTypes.DebugStateReport)
                    {
                        BinaryMessageSerializer.ParseDebugStateReport(payload, out int docId, out var stackFrames, out var variables);
                        _debugCallStackList.ItemsSource = stackFrames;
                        _debugVariablesList.ItemsSource = variables;
                    }
                    else if (header.Type == MessageTypes.AiChatResponse)
                    {
                        string json = BinaryMessageSerializer.ParseStringPayload(payload);
                        _aiChatPanel.HandleChatResponse(json);
                    }
                    else if (header.Type == MessageTypes.AiToolExecutionEvent)
                    {
                        string json = BinaryMessageSerializer.ParseStringPayload(payload);
                        _aiChatPanel.HandleToolExecutionEvent(json);
                    }
                    else if (innerHeader.Type == MessageTypes.BatchEditResponse)
                    {
                        var edits = BinaryMessageSerializer.ParseBatchEditResponse(payload, out int docId);
                        LogHelper.Log($"[ShellWindow] OnEngineMessage BatchEditResponse: docId={docId}, editsCount={edits.Length}");
                        if (_engine != null)
                        {
                            var doc = _engine.GetDocument(docId);
                            LogHelper.Log($"[ShellWindow] OnEngineMessage BatchEditResponse: doc retrieved={doc != null}, docLength={doc?.Length}");
                            if (doc != null)
                            {
                                var panesWithDoc = _editorPanes.Where(p => p.OpenDocuments.Any(d => d.Id == docId)).ToList();
                                LogHelper.Log($"[ShellWindow] OnEngineMessage BatchEditResponse: panesWithDocCount={panesWithDoc.Count}");
                                bool keepClean = panesWithDoc.Count > 0 && panesWithDoc[0].OpenDocuments.First(d => d.Id == docId).SharedState.ConsumePendingCleanBatch();
                                foreach (var pane in panesWithDoc)
                                {
                                    var paneDoc = pane.OpenDocuments.First(d => d.Id == docId);
                                    paneDoc.Document = doc;
                                    if (!keepClean)
                                    {
                                        paneDoc.IsDirty = true;
                                    }
                                    
                                    if (pane.ActiveDocument == paneDoc)
                                    {
                                        pane.Canvas.Document = doc;
                                        pane.Canvas.InvalidateVisual();
                                        pane.UpdateScrollbars();
                                        
                                        if (pane == _activePane)
                                        {
                                            LogHelper.Log($"[ShellWindow] OnEngineMessage BatchEditResponse: Calling AdjustCaretsForBatch on active pane canvas");
                                            pane.Canvas.AdjustCaretsForBatch(edits);
                                        }
                                        else if (!string.IsNullOrEmpty(pane.Canvas.SearchQuery))
                                        {
                                            pane.Canvas.RefreshSearchMatches();
                                        }
                                    }
                                    RebuildTabsUI(pane);
                                }
                                UpdateStatusBar();
                                UpdateInlayHintsAndCodeLens();
                                RefreshOpenGitDiffViews(doc.FilePath);
                                RequestLspFoldingRanges(docId);
                                DocumentUiSyncVersion++;
                            }
                        }
                    }
                }
            });
        }

        private void ApplyLoadedDocumentOnUiThread(int docId, IDocumentView doc)
        {
            var panesWithDoc = _editorPanes.Where(p => p.OpenDocuments.Any(d => d.Id == docId)).ToList();

            if (panesWithDoc.Count == 0)
            {
                var newOpenDoc = new OpenDocument(docId, doc.FilePath, doc);
                _activePane.OpenDocuments.Add(newOpenDoc);
                SwitchToDocument(newOpenDoc);

                if (_pendingNavigation.HasValue && _pendingNavigation.Value.FilePath.Equals(doc.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    _activePane.Canvas.MoveCaret(_pendingNavigation.Value.Line, _pendingNavigation.Value.Character);
                    _pendingNavigation = null;
                }
            }
            else
            {
                foreach (var pane in panesWithDoc)
                {
                    var paneDoc = pane.OpenDocuments.First(d => d.Id == docId);
                    paneDoc.Document = doc;
                    if (pane.ActiveDocument == paneDoc)
                    {
                        pane.Canvas.Document = doc;
                        pane.Canvas.InvalidateVisual();
                        pane.UpdateScrollbars();
                        if (pane == _activePane)
                        {
                            TriggerHtmlPreviewUpdate();
                        }
                        else if (!string.IsNullOrEmpty(pane.Canvas.SearchQuery))
                        {
                            pane.Canvas.RefreshSearchMatches();
                        }
                    }
                    RebuildTabsUI(pane);
                }
            }

            UpdateStatusBar();
            UpdateInlayHintsAndCodeLens();
            RefreshOpenGitDiffViews(doc.FilePath);
            RequestLspFoldingRanges(docId);
        }

        private void RefreshOpenGitDiffViews(string docFilePath)
        {
            if (string.IsNullOrEmpty(_fileTree.RootPath)) return;

            string baseDir = Directory.Exists(_fileTree.RootPath) ? _fileTree.RootPath : Path.GetDirectoryName(_fileTree.RootPath) ?? "";
            string relPath = Path.GetRelativePath(baseDir, docFilePath).Replace("\\", "/");
            string diffUrl = $"gitdiff://{relPath}";

            foreach (var pane in _editorPanes)
            {
                if (pane.ActiveDocument != null && pane.ActiveDocument.FilePath.Equals(diffUrl, StringComparison.OrdinalIgnoreCase))
                {
                    var gitDiffCtrl = pane.EditorGrid.Children.OfType<GitDiffControl>().FirstOrDefault();
                    if (gitDiffCtrl != null)
                    {
                        RefreshGitDiffControl(gitDiffCtrl, relPath);
                    }
                }
            }
        }

        private void UpdateScrollbars()
        {
            _activePane?.UpdateScrollbars();
        }

        private void UpdateStatusBar()
        {
            if (_canvas.Document == null)
            {
                _statusBar.Text = "No file open";
                return;
            }

            string startupStr = "";
            if (_startupStopwatch != null && _startupStopwatch.IsRunning)
            {
                _startupStopwatch.Stop();
                startupStr = $" | Startup: {_startupStopwatch.ElapsedMilliseconds}ms";
            }

            string vimStr = "";
            if (_canvas.VimEnabled)
            {
                vimStr = _canvas.VimMode == VimMode.Normal ? " | [NORMAL]" : " | [INSERT]";
            }

            _statusBar.Text = $"{_currentFilePath} | Line: {_canvas.CaretLine + 1}, Col: {_canvas.CaretCol + 1} | Total Lines: {_canvas.Document.GetLineCount()}{vimStr}{startupStr}";
        }

        private void OnCommandInvoked(string commandId)
        {
            // Route through compile-time GeneratedCommandRegistry to avoid reflection
            if (GeneratedCommandRegistry.Dispatch(commandId, this))
            {
                return;
            }

            if (_commandToExtensionMap.TryGetValue(commandId, out var extId) && _extensionManager != null)
            {
                if (extId == "html-preview" || extId == "languages-extension")
                {
                    string activeFilePath = _activeDocument?.FilePath ?? "";
                    string activeContent = "";
                    if (_activeDocument != null && _activeDocument.Document != null)
                    {
                        activeContent = GetDocumentText(_activeDocument.Document);
                    }
                    _extensionManager.ExecuteCommandWithContext(extId, commandId, activeFilePath, activeContent);
                }
                else
                {
                    _extensionManager.ExecuteCommand(extId, commandId);
                }
            }
        }

        internal void NotifyEngineDocumentClosed(int documentId)
        {
            if (_engine == null || documentId <= 0) return;
            byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize];
            int len = BinaryMessageSerializer.WriteCloseDocument(buffer, documentId);
            byte[] finalBuffer = new byte[len];
            Array.Copy(buffer, 0, finalBuffer, 0, len);
            _engine.Send(finalBuffer);
        }

        private void RequestLspFoldingRanges(int docId)
        {
            if (_engine == null) return;
            byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize];
            int len = BinaryMessageSerializer.WriteFoldingRangeRequest(buffer, docId);
            byte[] finalBuffer = new byte[len];
            Array.Copy(buffer, 0, finalBuffer, 0, len);
            _engine.Send(finalBuffer);
        }

    }
}
