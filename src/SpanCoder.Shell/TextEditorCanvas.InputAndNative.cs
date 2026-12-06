using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Glacier.Desktop.Windowing;
using SpanCoder.Contracts;

namespace SpanCoder.Shell
{
    public partial class TextEditorCanvas
    {
        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Focus();

            var pos = e.GetPosition(this);
            double gutterWidth = GetGutterWidth();

            if (pos.X < gutterWidth)
            {
                int visibleLineIndex = (int)((pos.Y + ScrollY) / LineHeight);
                int clickedLine = 0;
                if (_visibleLines.Count > 0 && visibleLineIndex >= 0 && visibleLineIndex < _visibleLines.Count)
                {
                    clickedLine = _visibleLines[visibleLineIndex] + 1;
                }
                else
                {
                    clickedLine = visibleLineIndex + 1;
                }

                if (Document != null && clickedLine >= 1 && clickedLine <= Document.GetLineCount())
                {
                    if (pos.X >= gutterWidth - 15)
                    {
                        var range = _foldingRanges.FirstOrDefault(r => r.StartLine == clickedLine - 1);
                        if (range != null)
                        {
                            range.IsFolded = !range.IsFolded;
                            UpdateFoldingLayout();
                            InvalidateVisual();
                        }
                    }
                    else
                    {
                        ToggleBreakpoint(clickedLine);
                    }
                }
                e.Handled = true;
                return;
            }

            if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
            {
                var (clickLine, clickCol) = GetLineColFromPointer(pos);
                MoveCaret(clickLine, clickCol);
                ShowContextMenu(e);
                e.Handled = true;
                return;
            }

            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                bool isAltPressed = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
                LogHelper.Log($"[TextEditorCanvas] OnPointerPressed: IsLeftButtonPressed=true, isAltPressed={isAltPressed}");
                if (isAltPressed)
                {
                    _isBlockDragging = true;
                    var (clickLine, clickCol) = GetLineColFromPointer(pos);
                    _blockDragStartLine = clickLine;
                    _blockDragStartCol = clickCol;

                    _selectionStartOffset = -1;
                    _selectionEndOffset = -1;
                    _extraCarets.Clear();

                    MoveCaret(clickLine, clickCol);
                    e.Handled = true;
                }
                else
                {
                    _extraCarets.Clear();
                    int clickOffset = GetOffsetFromPointer(pos);

                    if (e.ClickCount == 3 && Document != null)
                    {
                        var (clickLine, _) = GetLineColFromPointer(pos);
                        SelectLineAt(clickLine);
                        _isDragging = true;
                    }
                    else if (e.ClickCount == 2 && Document != null)
                    {
                        var (clickLine, clickCol) = GetLineColFromPointer(pos);
                        SelectWordAt(clickLine, clickCol);
                        _isDragging = true;
                    }
                    else
                    {
                        _selectionStartOffset = clickOffset;
                        _selectionEndOffset = clickOffset;
                        _isDragging = true;
                        MoveCaretToOffset(clickOffset);
                    }
                    e.Handled = true;
                }
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            LogHelper.Log($"[TextEditorCanvas] OnKeyDown: key={e.Key}, modifiers={e.KeyModifiers}, caretLine={CaretLine}, caretCol={CaretCol}, extraCaretsCount={_extraCarets.Count}");

            if (_vimEnabled)
            {
                if (_vimMode == VimMode.Insert && e.Key == Key.Escape)
                {
                    if (CaretCol > 0)
                    {
                        MoveCaret(CaretLine, CaretCol - 1);
                    }
                    SetVimMode(VimMode.Normal);
                    e.Handled = true;
                    return;
                }

                if (_vimMode == VimMode.Normal)
                {
                    if (GhostText != null)
                    {
                        GhostText = null;
                        GhostTextOffset = -1;
                        InvalidateVisual();
                    }

                    bool handled = HandleVimNormalModeKey(e.Key, e.KeyModifiers);
                    if (handled)
                    {
                        e.Handled = true;
                        return;
                    }
                    else if (e.Key == Key.Back || e.Key == Key.Delete || e.Key == Key.Enter || e.Key == Key.Tab)
                    {
                        e.Handled = true;
                        return;
                    }
                }
            }

            if (e.Key == Key.LeftAlt || e.Key == Key.RightAlt)
            {
                LogHelper.Log($"[TextEditorCanvas] Handling Alt key in OnKeyDown to prevent menu focus steal");
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Tab && !string.IsNullOrEmpty(GhostText) && CaretAbsoluteOffset == GhostTextOffset)
            {
                LogHelper.Log($"[TextEditorCanvas] Intercepted Tab key to accept GhostText: '{GhostText}'");
                string acceptedText = GhostText;
                int offset = GhostTextOffset;
                GhostText = null;
                GhostTextOffset = -1;
                InvalidateVisual();
                TextInputReceived?.Invoke(offset, acceptedText);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape && !string.IsNullOrEmpty(GhostText))
            {
                LogHelper.Log("[TextEditorCanvas] Intercepted Escape to clear GhostText");
                GhostText = null;
                GhostTextOffset = -1;
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (e.Key != Key.LeftCtrl && e.Key != Key.RightCtrl &&
                e.Key != Key.LeftAlt && e.Key != Key.RightAlt &&
                e.Key != Key.LeftShift && e.Key != Key.RightShift)
            {
                if (GhostText != null)
                {
                    GhostText = null;
                    GhostTextOffset = -1;
                    InvalidateVisual();
                }
            }
            if (IsAutocompleteVisible)
            {
                if (e.Key == Key.Up)
                {
                    AutocompleteUpRequested?.Invoke();
                    e.Handled = true;
                    return;
                }
                else if (e.Key == Key.Down)
                {
                    AutocompleteDownRequested?.Invoke();
                    e.Handled = true;
                    return;
                }
                else if (e.Key == Key.Enter || e.Key == Key.Tab)
                {
                    AutocompleteCommitRequested?.Invoke();
                    e.Handled = true;
                    return;
                }
                else if (e.Key == Key.Escape)
                {
                    AutocompleteCancelRequested?.Invoke();
                    e.Handled = true;
                    return;
                }
            }

            if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.Control)
            {
                AutocompleteRequested?.Invoke(GetCaretAbsoluteOffset());
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape && _extraCarets.Count > 0)
            {
                _extraCarets.Clear();
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            base.OnKeyDown(e);
            if (Document == null) return;

            bool shiftPressed = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            bool ctrlPressed = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            bool altPressed = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            int prevOffset = GetCaretAbsoluteOffset();
            bool isNavigationKey = e.Key == Key.Up || e.Key == Key.Down || e.Key == Key.Left || e.Key == Key.Right
                || e.Key == Key.Home || e.Key == Key.End || e.Key == Key.PageUp || e.Key == Key.PageDown;

            if (isNavigationKey)
            {
                if (shiftPressed)
                {
                    if (_selectionStartOffset == -1)
                    {
                        _selectionStartOffset = prevOffset;
                    }
                }
                else
                {
                    _selectionStartOffset = -1;
                    _selectionEndOffset = -1;
                }
            }

            switch (e.Key)
            {
                case Key.Z:
                    if (ctrlPressed && !altPressed)
                    {
                        if (shiftPressed)
                            RedoRequested?.Invoke();
                        else
                            UndoRequested?.Invoke();
                        e.Handled = true;
                    }
                    break;
                case Key.Y:
                    if (ctrlPressed && !altPressed)
                    {
                        RedoRequested?.Invoke();
                        e.Handled = true;
                    }
                    break;
                case Key.OemPlus:
                case Key.Add:
                    if (ctrlPressed && !altPressed)
                    {
                        ZoomIn();
                        e.Handled = true;
                    }
                    break;
                case Key.OemMinus:
                case Key.Subtract:
                    if (ctrlPressed && !altPressed)
                    {
                        ZoomOut();
                        e.Handled = true;
                    }
                    break;
                case Key.D0:
                case Key.NumPad0:
                    if (ctrlPressed && !altPressed)
                    {
                        ResetZoom();
                        e.Handled = true;
                    }
                    break;
                case Key.A:
                    if (ctrlPressed && !altPressed)
                    {
                        _extraCarets.Clear();
                        if (Document.Length > 0)
                        {
                            _selectionStartOffset = 0;
                            _selectionEndOffset = Document.Length;
                            MoveCaretToOffset(Document.Length);
                        }
                        else
                        {
                            _selectionStartOffset = -1;
                            _selectionEndOffset = -1;
                            MoveCaret(0, 0);
                        }
                        InvalidateVisual();
                        e.Handled = true;
                    }
                    break;
                case Key.Home:
                    {
                        if (ctrlPressed)
                        {
                            _extraCarets.Clear();
                            MoveCaret(0, 0);
                        }
                        else
                        {
                            for (int i = 0; i < _extraCarets.Count; i++)
                            {
                                var extra = _extraCarets[i];
                                long start = Document.GetLineStart(extra.Line);
                                _extraCarets[i] = new ExtraCaret { Line = extra.Line, Col = 0, AbsoluteOffset = (int)start };
                            }
                            MoveCaret(CaretLine, 0);
                            DeduplicateExtraCarets();
                        }
                        e.Handled = true;
                    }
                    break;
                case Key.End:
                    {
                        if (ctrlPressed)
                        {
                            _extraCarets.Clear();
                            int lastLine = Math.Max(0, Document.GetLineCount() - 1);
                            MoveCaret(lastLine, GetLineLength(lastLine));
                        }
                        else
                        {
                            for (int i = 0; i < _extraCarets.Count; i++)
                            {
                                var extra = _extraCarets[i];
                                int len = GetLineLength(extra.Line);
                                long start = Document.GetLineStart(extra.Line);
                                _extraCarets[i] = new ExtraCaret { Line = extra.Line, Col = len, AbsoluteOffset = (int)start + len };
                            }
                            MoveCaret(CaretLine, GetLineLength(CaretLine));
                            DeduplicateExtraCarets();
                        }
                        e.Handled = true;
                    }
                    break;
                case Key.PageUp:
                    MoveCaretByPage(-1);
                    e.Handled = true;
                    break;
                case Key.PageDown:
                    MoveCaretByPage(1);
                    e.Handled = true;
                    break;
                case Key.Tab:
                    if (!ctrlPressed && !altPressed)
                    {
                        int tabSize = Math.Clamp(SettingsManager.Get<int>("editor.tabSize", 4), 1, 16);
                        string indent = new string(' ', tabSize);
                        if (_extraCarets.Count > 0)
                        {
                            var editsList = new List<TextEdit>(_extraCarets.Count + 1)
                            {
                                new TextEdit { Offset = GetCaretAbsoluteOffset(), DeleteLength = 0, Text = indent }
                            };
                            foreach (var extra in _extraCarets)
                            {
                                editsList.Add(new TextEdit { Offset = extra.AbsoluteOffset, DeleteLength = 0, Text = indent });
                            }
                            BatchEditReceived?.Invoke(editsList.ToArray());
                        }
                        else
                        {
                            EmitInsertOrReplaceSelection(indent);
                        }
                        e.Handled = true;
                    }
                    break;
                case Key.F9:
                    ToggleBreakpoint(CaretLine + 1);
                    e.Handled = true;
                    break;
                case Key.F12:
                    if (e.KeyModifiers == KeyModifiers.Shift)
                    {
                        FindReferencesRequested?.Invoke(GetCaretAbsoluteOffset());
                    }
                    else
                    {
                        GotoDefinitionRequested?.Invoke(GetCaretAbsoluteOffset());
                    }
                    e.Handled = true;
                    break;
                case Key.F2:
                    RenameRequested?.Invoke(GetCaretAbsoluteOffset());
                    e.Handled = true;
                    break;
                case Key.Up:
                    {
                        if (_extraCarets.Count > 0)
                        {
                            for (int i = 0; i < _extraCarets.Count; i++)
                            {
                                var extra = _extraCarets[i];
                                var (nl, nc) = GetNewCaretPosUp(extra.Line, extra.Col);
                                long start = Document.GetLineStart(nl);
                                _extraCarets[i] = new ExtraCaret
                                {
                                    Line = nl,
                                    Col = nc,
                                    AbsoluteOffset = (int)start + nc
                                };
                            }
                        }
                        var (newLine, newCol) = GetNewCaretPosUp(CaretLine, CaretCol);
                        MoveCaret(newLine, newCol);
                        DeduplicateExtraCarets();
                        e.Handled = true;
                    }
                    break;
                case Key.Down:
                    {
                        if (_extraCarets.Count > 0)
                        {
                            for (int i = 0; i < _extraCarets.Count; i++)
                            {
                                var extra = _extraCarets[i];
                                var (nl, nc) = GetNewCaretPosDown(extra.Line, extra.Col);
                                long start = Document.GetLineStart(nl);
                                _extraCarets[i] = new ExtraCaret
                                {
                                    Line = nl,
                                    Col = nc,
                                    AbsoluteOffset = (int)start + nc
                                };
                            }
                        }
                        var (newLine, newCol) = GetNewCaretPosDown(CaretLine, CaretCol);
                        MoveCaret(newLine, newCol);
                        DeduplicateExtraCarets();
                        e.Handled = true;
                    }
                    break;
                case Key.Left:
                    {
                        bool isMultiCaret = _extraCarets.Count > 0;
                        if (isMultiCaret)
                        {
                            for (int i = 0; i < _extraCarets.Count; i++)
                            {
                                var extra = _extraCarets[i];
                                var (nl, nc) = GetNewCaretPosLeft(extra.Line, extra.Col, preventWrap: true);
                                long start = Document.GetLineStart(nl);
                                _extraCarets[i] = new ExtraCaret
                                {
                                    Line = nl,
                                    Col = nc,
                                    AbsoluteOffset = (int)start + nc
                                };
                            }
                        }
                        var (newLine, newCol) = GetNewCaretPosLeft(CaretLine, CaretCol, preventWrap: isMultiCaret);
                        MoveCaret(newLine, newCol);
                        DeduplicateExtraCarets();
                        e.Handled = true;
                    }
                    break;
                case Key.Right:
                    {
                        bool isMultiCaret = _extraCarets.Count > 0;
                        if (isMultiCaret)
                        {
                            for (int i = 0; i < _extraCarets.Count; i++)
                            {
                                var extra = _extraCarets[i];
                                var (nl, nc) = GetNewCaretPosRight(extra.Line, extra.Col, preventWrap: true);
                                long start = Document.GetLineStart(nl);
                                _extraCarets[i] = new ExtraCaret
                                {
                                    Line = nl,
                                    Col = nc,
                                    AbsoluteOffset = (int)start + nc
                                };
                            }
                        }
                        var (newLine, newCol) = GetNewCaretPosRight(CaretLine, CaretCol, preventWrap: isMultiCaret);
                        MoveCaret(newLine, newCol);
                        DeduplicateExtraCarets();
                        e.Handled = true;
                    }
                    break;

                case Key.Back:
                    {
                        if (_extraCarets.Count > 0)
                        {
                            var editsList = new List<TextEdit>();
                            LogHelper.Log($"[TextEditorCanvas] OnKeyDown Key.Back: generating batch edits for {_extraCarets.Count + 1} carets");
                            int mainOffset = GetCaretAbsoluteOffset();
                            if (mainOffset > 0)
                            {
                                editsList.Add(new TextEdit { Offset = mainOffset - 1, DeleteLength = 1, Text = "" });
                            }
                            foreach (var extra in _extraCarets)
                            {
                                if (extra.AbsoluteOffset > 0)
                                {
                                    editsList.Add(new TextEdit { Offset = extra.AbsoluteOffset - 1, DeleteLength = 1, Text = "" });
                                }
                            }
                            if (editsList.Count > 0)
                            {
                                LogHelper.Log($"[TextEditorCanvas] OnKeyDown Key.Back: Invoking BatchEditReceived with {editsList.Count} edits");
                                BatchEditReceived?.Invoke(editsList.ToArray());
                            }
                        }
                        else if (HasSelection(out int selStart, out int selLen))
                        {
                            _selectionStartOffset = -1;
                            _selectionEndOffset = -1;
                            TextDeleteReceived?.Invoke(selStart, selLen);
                        }
                        else
                        {
                            int offset = GetCaretAbsoluteOffset();
                            if (offset > 0)
                            {
                                TextDeleteReceived?.Invoke(offset - 1, 1);
                            }
                        }
                        e.Handled = true;
                    }
                    break;

                case Key.Delete:
                    {
                        if (_extraCarets.Count > 0)
                        {
                            var editsList = new List<TextEdit>();
                            LogHelper.Log($"[TextEditorCanvas] OnKeyDown Key.Delete: generating batch edits for {_extraCarets.Count + 1} carets");
                            int mainOffset = GetCaretAbsoluteOffset();
                            if (mainOffset < Document.Length)
                            {
                                editsList.Add(new TextEdit { Offset = mainOffset, DeleteLength = 1, Text = "" });
                            }
                            foreach (var extra in _extraCarets)
                            {
                                if (extra.AbsoluteOffset < Document.Length)
                                {
                                    editsList.Add(new TextEdit { Offset = extra.AbsoluteOffset, DeleteLength = 1, Text = "" });
                                }
                            }
                            if (editsList.Count > 0)
                            {
                                LogHelper.Log($"[TextEditorCanvas] OnKeyDown Key.Delete: Invoking BatchEditReceived with {editsList.Count} edits");
                                BatchEditReceived?.Invoke(editsList.ToArray());
                            }
                        }
                        else if (HasSelection(out int selStart, out int selLen))
                        {
                            _selectionStartOffset = -1;
                            _selectionEndOffset = -1;
                            TextDeleteReceived?.Invoke(selStart, selLen);
                        }
                        else
                        {
                            int offset = GetCaretAbsoluteOffset();
                            if (offset < Document.Length)
                            {
                                TextDeleteReceived?.Invoke(offset, 1);
                            }
                        }
                        e.Handled = true;
                    }
                    break;

                case Key.Enter:
                    {
                        if (_extraCarets.Count > 0)
                        {
                            var editsList = new List<TextEdit>();
                            LogHelper.Log($"[TextEditorCanvas] OnKeyDown Key.Enter: generating batch edits for {_extraCarets.Count + 1} carets");
                            int mainOffset = GetCaretAbsoluteOffset();
                            string mainWS = GetLeadingWhitespace(CaretLine, CaretCol);
                            editsList.Add(new TextEdit { Offset = mainOffset, DeleteLength = 0, Text = "\n" + mainWS });
                            foreach (var extra in _extraCarets)
                            {
                                string extraWS = GetLeadingWhitespace(extra.Line, extra.Col);
                                editsList.Add(new TextEdit { Offset = extra.AbsoluteOffset, DeleteLength = 0, Text = "\n" + extraWS });
                            }
                            LogHelper.Log($"[TextEditorCanvas] OnKeyDown Key.Enter: Invoking BatchEditReceived with {editsList.Count} edits");
                            BatchEditReceived?.Invoke(editsList.ToArray());
                        }
                        else
                        {
                            string mainWS = GetLeadingWhitespace(CaretLine, CaretCol);
                            EmitInsertOrReplaceSelection("\n" + mainWS);
                        }
                        e.Handled = true;
                    }
                    break;
            }

            if (isNavigationKey && shiftPressed)
            {
                _selectionEndOffset = GetCaretAbsoluteOffset();
                InvalidateVisual();
            }
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            LogHelper.Log($"[TextEditorCanvas] OnKeyUp: key={e.Key}, modifiers={e.KeyModifiers}");
            if (e.Key == Key.LeftAlt || e.Key == Key.RightAlt)
            {
                LogHelper.Log($"[TextEditorCanvas] Handling Alt key in OnKeyUp to prevent menu focus steal");
                e.Handled = true;
                return;
            }
            base.OnKeyUp(e);
        }

        protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e)
        {
            base.OnLostFocus(e);
            var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            LogHelper.Log($"[TextEditorCanvas] LostFocus! FocusedElement is now: {focused?.GetType().Name} (HashCode: {focused?.GetHashCode()})");
        }

        protected override void OnTextInput(TextInputEventArgs e)
        {
            if (_vimEnabled && _vimMode == VimMode.Normal)
            {
                e.Handled = true;
                return;
            }
            base.OnTextInput(e);
            LogHelper.Log($"[TextEditorCanvas] OnTextInput: text='{e.Text}', mainCaretOffset={GetCaretAbsoluteOffset()}, extraCaretsCount={_extraCarets.Count}");
            if (GhostText != null)
            {
                GhostText = null;
                GhostTextOffset = -1;
                InvalidateVisual();
            }
            if (Document == null || string.IsNullOrEmpty(e.Text) || e.Text == "\r" || e.Text == "\n")
                return;
            if (e.Text.Length == 1 && char.IsControl(e.Text[0]) && e.Text[0] != '\t')
                return;

            if (_extraCarets.Count > 0)
            {
                var editsList = new List<TextEdit>();
                int mainOffset = GetCaretAbsoluteOffset();
                editsList.Add(new TextEdit { Offset = mainOffset, DeleteLength = 0, Text = e.Text });
                foreach (var extra in _extraCarets)
                {
                    editsList.Add(new TextEdit { Offset = extra.AbsoluteOffset, DeleteLength = 0, Text = e.Text });
                }
                LogHelper.Log($"[TextEditorCanvas] OnTextInput: Invoking BatchEditReceived with {editsList.Count} edits");
                BatchEditReceived?.Invoke(editsList.ToArray());
            }
            else
            {
                LogHelper.Log($"[TextEditorCanvas] OnTextInput: Invoking insert/replace at offset={GetCaretAbsoluteOffset()}, text='{e.Text}'");
                EmitInsertOrReplaceSelection(e.Text);
            }
            e.Handled = true;

            if (e.Text == ".")
            {
                Dispatcher.UIThread.Post(() => AutocompleteRequested?.Invoke(GetCaretAbsoluteOffset()));
            }
        }

        private void EmitInsertOrReplaceSelection(string text)
        {
            if (HasSelection(out int selStart, out int selLen))
            {
                _selectionStartOffset = -1;
                _selectionEndOffset = -1;
                if (BatchEditReceived != null)
                {
                    BatchEditReceived.Invoke(new[]
                    {
                        new TextEdit { Offset = selStart, DeleteLength = selLen, Text = text }
                    });
                }
                else
                {
                    TextDeleteReceived?.Invoke(selStart, selLen);
                    TextInputReceived?.Invoke(selStart, text);
                }
            }
            else
            {
                TextInputReceived?.Invoke(GetCaretAbsoluteOffset(), text);
            }
        }

        private void MoveCaretByPage(int direction)
        {
            if (Document == null) return;
            int pageLines = Math.Max(1, Bounds.Height > 0 && LineHeight > 0 ? (int)(Bounds.Height / LineHeight) : 20);
            int delta = direction * pageLines;
            if (_visibleLines.Count > 0)
            {
                int currentVisible = _docToVisualLine.Length > CaretLine ? _docToVisualLine[CaretLine] : 0;
                int targetVisible = Math.Clamp(currentVisible + delta, 0, _visibleLines.Count - 1);
                var (nl, nc) = ClampToPrintable(_visibleLines[targetVisible], CaretCol);
                MoveCaret(nl, nc);
            }
            else
            {
                int lineCount = Math.Max(1, Document.GetLineCount());
                int targetLine = Math.Clamp(CaretLine + delta, 0, lineCount - 1);
                var (nl, nc) = ClampToPrintable(targetLine, CaretCol);
                MoveCaret(nl, nc);
            }
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                if (e.Delta.Y > 0) ZoomIn();
                else if (e.Delta.Y < 0) ZoomOut();
                e.Handled = true;
                return;
            }
            double deltaY = -e.Delta.Y * LineHeight * 2;
            double deltaX = -e.Delta.X * CharWidth * 4;
            ScrollRequested?.Invoke(deltaX, deltaY);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            _lastMousePos = e.GetPosition(this);
            _hoverTimer?.Stop();
            _hoverTimer?.Start();
            MouseMovedOrLeft?.Invoke();

            if (Document == null) return;

            if (_isDragging)
            {
                int dragOffset = GetOffsetFromPointer(_lastMousePos);
                MoveCaretToOffset(dragOffset);
                _selectionEndOffset = dragOffset;
                InvalidateVisual();
            }
            else if (_isBlockDragging)
            {
                var (currentLine, currentCol) = GetLineColFromPointer(_lastMousePos);
                LogHelper.Log($"[TextEditorCanvas] OnPointerMoved block dragging: startLine={_blockDragStartLine}, currentLine={currentLine}, currentCol={currentCol}");
                _extraCarets.Clear();
                int start = Math.Min(_blockDragStartLine, currentLine);
                int end = Math.Max(_blockDragStartLine, currentLine);

                for (int line = start; line <= end; line++)
                {
                    if (line == currentLine)
                        continue;

                    var (_, extraCol) = ClampToPrintable(line, currentCol);
                    long lineStart = Document.GetLineStart(line);
                    _extraCarets.Add(new ExtraCaret
                    {
                        Line = line,
                        Col = extraCol,
                        AbsoluteOffset = (int)lineStart + extraCol
                    });
                }

                MoveCaret(currentLine, currentCol);
                LogHelper.Log($"[TextEditorCanvas] OnPointerMoved block dragging: CaretLine={CaretLine}, CaretCol={CaretCol}, extraCaretsCount={_extraCarets.Count}");
                InvalidateVisual();
            }
        }

        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            _hoverTimer?.Stop();
            MouseMovedOrLeft?.Invoke();
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_isDragging)
            {
                _isDragging = false;
                if (_selectionStartOffset == _selectionEndOffset)
                {
                    _selectionStartOffset = -1;
                    _selectionEndOffset = -1;
                }
                InvalidateVisual();
            }
            if (_isBlockDragging)
            {
                LogHelper.Log($"[TextEditorCanvas] OnPointerReleased: _isBlockDragging was true. Final extraCaretsCount={_extraCarets.Count}");
                _isBlockDragging = false;
                InvalidateVisual();
            }
        }

        public void AttachNativeWindow(IWindow window)
        {
            if (_nativeWindow != null)
            {
                _nativeWindow.InputReceived -= ProcessNativeInput;
            }

            _nativeWindow = window ?? throw new ArgumentNullException(nameof(window));
            _nativeWindow.InputReceived += ProcessNativeInput;
        }

        public void DetachNativeWindow()
        {
            if (_nativeWindow != null)
            {
                _nativeWindow.InputReceived -= ProcessNativeInput;
                _nativeWindow = null;
            }
        }

        public void PollEvents()
        {
            _nativeWindow?.PollEvents();
        }

        public void ProcessNativeInput(InputEvent e)
        {
            switch (e.Type)
            {
                case InputEventType.MouseDown:
                    HandleNativeMouseDown(e.KeyOrButton, e.X, e.Y);
                    break;
                case InputEventType.MouseMove:
                    HandleNativeMouseMove(e.X, e.Y);
                    break;
                case InputEventType.MouseUp:
                    HandleNativeMouseUp(e.KeyOrButton, e.X, e.Y);
                    break;
                case InputEventType.MouseWheel:
                    HandleNativeMouseWheel(e.X, e.Y);
                    break;
                case InputEventType.KeyDown:
                    HandleNativeKeyDown(e.KeyOrButton);
                    break;
                case InputEventType.KeyUp:
                    HandleNativeKeyUp(e.KeyOrButton);
                    break;
            }
        }

        private void HandleNativeMouseDown(int button, float x, float y)
        {
            var pos = new Point(x, y);
            var (clickLine, clickCol) = GetLineColFromPointer(pos);
            MoveCaret(clickLine, clickCol);
            _isDragging = true;
            int clickOffset = GetOffsetFromPointer(pos);
            _selectionStartOffset = clickOffset;
            _selectionEndOffset = clickOffset;
            _extraCarets.Clear();
            InvalidateVisual();
        }

        private void HandleNativeMouseMove(float x, float y)
        {
            if (_isDragging)
            {
                var pos = new Point(x, y);
                var (dragLine, dragCol) = GetLineColFromPointer(pos);
                MoveCaret(dragLine, dragCol);
                _selectionEndOffset = GetOffsetFromPointer(pos);
                InvalidateVisual();
            }
        }

        private void HandleNativeMouseUp(int button, float x, float y)
        {
            _isDragging = false;
        }

        private void HandleNativeMouseWheel(float deltaX, float deltaY)
        {
            ScrollY = Math.Max(0, ScrollY - (deltaY * LineHeight * 3.0));
            ScrollX = Math.Max(0, ScrollX - (deltaX * CharWidth * 3.0));
            InvalidateVisual();
        }

        private void HandleNativeKeyDown(int keyCode)
        {
            if (Document == null) return;

            if (keyCode == 37) // Left
            {
                if (CaretCol > 0) MoveCaret(CaretLine, CaretCol - 1);
            }
            else if (keyCode == 39) // Right
            {
                MoveCaret(CaretLine, CaretCol + 1);
            }
            else if (keyCode == 38) // Up
            {
                if (CaretLine > 0) MoveCaret(CaretLine - 1, CaretCol);
            }
            else if (keyCode == 40) // Down
            {
                MoveCaret(CaretLine + 1, CaretCol);
            }
            else if (keyCode == 36) // Home
            {
                MoveCaret(CaretLine, 0);
            }
            else if (keyCode == 8) // Backspace
            {
                int minSel = Math.Min(_selectionStartOffset, _selectionEndOffset);
                int maxSel = Math.Max(_selectionStartOffset, _selectionEndOffset);
                if (minSel >= 0 && maxSel > minSel)
                {
                    TextDeleteReceived?.Invoke(minSel, maxSel - minSel);
                    MoveCaretToOffset(minSel);
                    _selectionStartOffset = -1;
                    _selectionEndOffset = -1;
                }
                else if (CaretAbsoluteOffset > 0)
                {
                    TextDeleteReceived?.Invoke(CaretAbsoluteOffset - 1, 1);
                    MoveCaretToOffset(CaretAbsoluteOffset - 1);
                }
            }
            else if (keyCode == 46) // Delete
            {
                int minSel = Math.Min(_selectionStartOffset, _selectionEndOffset);
                int maxSel = Math.Max(_selectionStartOffset, _selectionEndOffset);
                if (minSel >= 0 && maxSel > minSel)
                {
                    TextDeleteReceived?.Invoke(minSel, maxSel - minSel);
                    MoveCaretToOffset(minSel);
                    _selectionStartOffset = -1;
                    _selectionEndOffset = -1;
                }
                else if (CaretAbsoluteOffset < Document.Length)
                {
                    TextDeleteReceived?.Invoke(CaretAbsoluteOffset, 1);
                }
            }
            else if (keyCode == 13) // Enter
            {
                TextInputReceived?.Invoke(CaretAbsoluteOffset, "\n");
                MoveCaretToOffset(CaretAbsoluteOffset + 1);
            }
            else if (keyCode >= 32 && keyCode <= 126) // Printable ASCII
            {
                char ch = (char)keyCode;
                TextInputReceived?.Invoke(CaretAbsoluteOffset, ch.ToString());
                MoveCaretToOffset(CaretAbsoluteOffset + 1);
            }

            InvalidateVisual();
        }

        private void HandleNativeKeyUp(int keyCode)
        {
        }

        private (int Line, int Col) GetLineColFromPointer(Point pos)
        {
            if (Document == null) return (0, 0);
            int lineCount = Document.GetLineCount();

            double targetY = pos.Y + ScrollY;
            double targetX = pos.X + ScrollX;

            int visibleLineIndex = (int)(targetY / LineHeight);
            int lineIndex = 0;
            if (_visibleLines.Count > 0)
            {
                visibleLineIndex = Math.Max(0, Math.Min(visibleLineIndex, _visibleLines.Count - 1));
                lineIndex = _visibleLines[visibleLineIndex];
            }
            else
            {
                lineIndex = Math.Max(0, Math.Min(visibleLineIndex, lineCount - 1));
            }

            double gutterWidth = GetGutterWidth();
            int colIndex = (int)Math.Round((targetX - gutterWidth - 10) / CharWidth);
            colIndex = Math.Max(0, colIndex);

            return ClampToPrintable(lineIndex, colIndex);
        }

        private int GetOffsetFromPointer(Point pos)
        {
            if (Document == null) return 0;
            int lineCount = Document.GetLineCount();

            double targetY = pos.Y + ScrollY;
            double targetX = pos.X + ScrollX;

            int visibleLineIndex = (int)(targetY / LineHeight);
            int lineIndex = 0;
            if (_visibleLines.Count > 0)
            {
                visibleLineIndex = Math.Max(0, Math.Min(visibleLineIndex, _visibleLines.Count - 1));
                lineIndex = _visibleLines[visibleLineIndex];
            }
            else
            {
                lineIndex = Math.Max(0, Math.Min(visibleLineIndex, lineCount - 1));
            }

            double gutterWidth = GetGutterWidth();
            int colIndex = (int)Math.Round((targetX - gutterWidth - 10) / CharWidth);
            colIndex = Math.Max(0, colIndex);

            long start = Document.GetLineStart(lineIndex);
            long end = (lineIndex + 1 < lineCount) ? Document.GetLineStart(lineIndex + 1) : Document.Length;
            int lineLen = (int)(end - start);
            var lineSpan = Document.GetLine(lineIndex, out _, out var rented);
            int printableLen = lineLen;
            if (printableLen > 0 && lineSpan[printableLen - 1] == '\n') printableLen--;
            if (printableLen > 0 && lineSpan[printableLen - 1] == '\r') printableLen--;
            if (rented != null) ArrayPool<char>.Shared.Return(rented);

            colIndex = Math.Min(colIndex, printableLen);
            return (int)start + colIndex;
        }
    }
}
