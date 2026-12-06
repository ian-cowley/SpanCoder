using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using SpanCoder.Contracts;

namespace SpanCoder.Shell
{
    public partial class TextEditorCanvas
    {
        public bool HasSelection(out int start, out int len)
        {
            start = 0;
            len = 0;
            int min = Math.Min(_selectionStartOffset, _selectionEndOffset);
            int max = Math.Max(_selectionStartOffset, _selectionEndOffset);
            if (min != -1 && max != -1 && min != max)
            {
                start = min;
                len = max - min;
                return true;
            }
            return false;
        }

        public string GetSelectedText(out int startOffset, out int length)
        {
            startOffset = 0;
            length = 0;
            if (Document == null) return "";

            int min = Math.Min(_selectionStartOffset, _selectionEndOffset);
            int max = Math.Max(_selectionStartOffset, _selectionEndOffset);

            if (min != -1 && max != -1 && min != max)
            {
                startOffset = min;
                length = max - min;
                return GetTextFromDocument(min, length);
            }

            int line = CaretLine;
            int lineCount = Document.GetLineCount();
            long start = Document.GetLineStart(line);
            long end = (line + 1 < lineCount) ? Document.GetLineStart(line + 1) : Document.Length;

            startOffset = (int)start;
            length = (int)(end - start);

            if (length <= 0) return "";

            return GetTextFromDocument((int)start, length);
        }

        private string GetTextFromDocument(int offset, int len)
        {
            if (Document == null || len <= 0) return "";

            var sb = new StringBuilder(len);
            int lineCount = Document.GetLineCount();
            int remaining = len;
            int currentOffset = offset;

            for (int i = 0; i < lineCount && remaining > 0; i++)
            {
                long lineStart = Document.GetLineStart(i);
                long lineEnd = (i + 1 < lineCount) ? Document.GetLineStart(i + 1) : Document.Length;

                if (lineStart < currentOffset + remaining && lineEnd > currentOffset)
                {
                    int selStartInLine = Math.Max((int)lineStart, currentOffset) - (int)lineStart;
                    int selEndInLine = Math.Min((int)lineEnd, currentOffset + remaining) - (int)lineStart;

                    int chunkLen = selEndInLine - selStartInLine;
                    if (chunkLen > 0)
                    {
                        char[]? rented = null;
                        try
                        {
                            var lineSpan = Document.GetLine(i, out _, out rented);
                            sb.Append(lineSpan.Slice(selStartInLine, chunkLen).ToString());
                        }
                        finally
                        {
                            if (rented != null) ArrayPool<char>.Shared.Return(rented);
                        }

                        remaining -= chunkLen;
                        currentOffset += chunkLen;
                    }
                }
            }

            return sb.ToString();
        }

        public void AdjustCaretsForBatch(TextEdit[] edits)
        {
            _selectionStartOffset = -1;
            _selectionEndOffset = -1;
            if (Document == null) return;
            LogHelper.Log($"[TextEditorCanvas] AdjustCaretsForBatch: editsCount={edits.Length}");
            foreach (var edit in edits)
            {
                LogHelper.Log($"[TextEditorCanvas] AdjustCaretsForBatch edit: offset={edit.Offset}, deleteLen={edit.DeleteLength}, text='{edit.Text}'");
            }
            UpdateLineStates(0);
            RecomputeFoldingRanges();
            UpdateFoldingLayout();

            int mainOffset = GetCaretAbsoluteOffset();
            LogHelper.Log($"[TextEditorCanvas] AdjustCaretsForBatch: beforeMainOffset={mainOffset}, extraCaretsCount={_extraCarets.Count}");
            mainOffset = AdjustOffset(mainOffset, edits);
            MoveCaretToOffset(mainOffset);

            for (int i = 0; i < _extraCarets.Count; i++)
            {
                var extra = _extraCarets[i];
                int newOffset = Math.Clamp(AdjustOffset(extra.AbsoluteOffset, edits), 0, Document.Length);
                var (rawLine, rawCol) = GetLineColFromOffset(newOffset);
                var (clampedLine, clampedCol) = ClampToPrintable(rawLine, rawCol);
                int clampedOffset = (int)Document.GetLineStart(clampedLine) + clampedCol;
                _extraCarets[i] = new ExtraCaret
                {
                    Line = clampedLine,
                    Col = clampedCol,
                    AbsoluteOffset = clampedOffset
                };
            }
            DeduplicateExtraCarets();
            LogHelper.Log($"[TextEditorCanvas] AdjustCaretsForBatch: afterMainOffset={GetCaretAbsoluteOffset()}, extraCaretsCount={_extraCarets.Count}");

            if (!string.IsNullOrEmpty(_searchQuery))
            {
                RefreshSearchMatches();
            }
            InvalidateVisual();
        }

        private int AdjustOffset(int originalOffset, TextEdit[] edits)
        {
            int offset = Math.Max(0, originalOffset);
            // EngineHost.HandleBatchEditRequest sorts edits descending by offset so earlier edits do not shift later ones.
            foreach (var edit in edits.OrderByDescending(e => e.Offset))
            {
                int addedLen = edit.Text?.Length ?? 0;
                int delLen = Math.Max(0, edit.DeleteLength);

                if (edit.Offset < offset)
                {
                    if (offset < edit.Offset + delLen)
                    {
                        offset = edit.Offset + addedLen;
                    }
                    else
                    {
                        offset += addedLen - delLen;
                    }
                }
                else if (edit.Offset == offset && addedLen > 0)
                {
                    offset += addedLen;
                }
            }

            if (Document != null)
            {
                offset = Math.Clamp(offset, 0, Document.Length);
            }
            return offset;
        }

        internal void AddExtraCaret(int line, int col)
        {
            if (Document == null) return;
            var (clampedLine, clampedCol) = ClampToPrintable(line, col);
            int offset = (int)Document.GetLineStart(clampedLine) + clampedCol;
            _extraCarets.Add(new ExtraCaret
            {
                Line = clampedLine,
                Col = clampedCol,
                AbsoluteOffset = offset
            });
            DeduplicateExtraCarets();
        }

        private void DeduplicateExtraCarets()
        {
            if (_extraCarets.Count == 0) return;

            var seenLines = new HashSet<int> { CaretLine };
            var uniqueCarets = new List<ExtraCaret>();

            foreach (var extra in _extraCarets)
            {
                if (!seenLines.Contains(extra.Line))
                {
                    seenLines.Add(extra.Line);
                    uniqueCarets.Add(extra);
                }
            }

            _extraCarets.Clear();
            _extraCarets.AddRange(uniqueCarets);
        }

        private string GetLeadingWhitespace(int lineIndex, int caretCol)
        {
            if (Document == null) return "";
            char[]? rented = null;
            try
            {
                var lineSpan = Document.GetLine(lineIndex, out _, out rented);
                int len = 0;
                while (len < lineSpan.Length && len < caretCol && (lineSpan[len] == ' ' || lineSpan[len] == '\t'))
                {
                    len++;
                }
                return new string(lineSpan.Slice(0, len));
            }
            finally
            {
                if (rented != null) ArrayPool<char>.Shared.Return(rented);
            }
        }

        private int GetLineLength(int lineIndex) => GetPrintableLineLength(lineIndex);

        private void VimMoveWord(bool forward)
        {
            if (Document == null) return;
            int offset = GetCaretAbsoluteOffset();
            if (forward)
            {
                if (offset >= Document.Length) return;
                int lookahead = Math.Min(200, Document.Length - offset);
                if (lookahead <= 0) return;
                string text = Document.GetTextRange(offset, lookahead);

                int i = 0;
                if (i < text.Length)
                {
                    char startChar = text[i];
                    bool startWordClass = char.IsLetterOrDigit(startChar);
                    while (i < text.Length && char.IsLetterOrDigit(text[i]) == startWordClass && !char.IsWhiteSpace(text[i]))
                    {
                        i++;
                    }
                    while (i < text.Length && char.IsWhiteSpace(text[i]))
                    {
                        i++;
                    }
                }
                if (i > 0)
                {
                    MoveCaretToOffset(offset + i);
                }
            }
            else
            {
                if (offset <= 0) return;
                int lookbehind = Math.Min(200, offset);
                string text = Document.GetTextRange(offset - lookbehind, lookbehind);

                int i = text.Length - 1;
                while (i >= 0 && char.IsWhiteSpace(text[i]))
                {
                    i--;
                }
                if (i >= 0)
                {
                    char targetChar = text[i];
                    bool targetWordClass = char.IsLetterOrDigit(targetChar);
                    while (i >= 0 && char.IsLetterOrDigit(text[i]) == targetWordClass && !char.IsWhiteSpace(text[i]))
                    {
                        i--;
                    }
                    i++;
                }
                else
                {
                    i = 0;
                }
                int newOffset = offset - lookbehind + i;
                if (newOffset != offset)
                {
                    MoveCaretToOffset(newOffset);
                }
            }
        }

        internal void VimDeleteCurrentLine()
        {
            if (Document == null) return;
            int lineCount = Document.GetLineCount();
            if (lineCount <= 0) return;

            long start = Document.GetLineStart(CaretLine);
            long end;
            if (CaretLine + 1 < lineCount)
            {
                end = Document.GetLineStart(CaretLine + 1);
            }
            else
            {
                end = Document.Length;
                if (start > 0)
                {
                    string trailing = Document.GetTextRange((int)(start - 1), 1);
                    if (trailing == "\n")
                    {
                        start--;
                        if (start > 0 && Document.GetTextRange((int)(start - 1), 1) == "\r")
                        {
                            start--;
                        }
                    }
                    else if (trailing == "\r")
                    {
                        start--;
                    }
                }
            }

            int len = (int)(end - start);
            if (len > 0)
            {
                TextDeleteReceived?.Invoke((int)start, len);
                int newLine = Math.Max(0, Math.Min(CaretLine, Math.Max(0, Document.GetLineCount() - 1)));
                MoveCaret(newLine, 0);
            }
        }

        private bool HandleVimNormalModeKey(Key key, KeyModifiers modifiers)
        {
            bool shiftPressed = (modifiers & KeyModifiers.Shift) != 0;
            bool ctrlPressed = (modifiers & KeyModifiers.Control) != 0;

            if (_pendingVimCommand == "d")
            {
                if (key == Key.D)
                {
                    VimDeleteCurrentLine();
                    _pendingVimCommand = "";
                    return true;
                }
                _pendingVimCommand = "";
                return true;
            }

            if (_pendingVimCommand == "g")
            {
                if (key == Key.G && !shiftPressed)
                {
                    MoveCaret(0, 0);
                    _pendingVimCommand = "";
                    return true;
                }
                _pendingVimCommand = "";
                return true;
            }

            switch (key)
            {
                case Key.Enter:
                    {
                        var (nl, nc) = GetNewCaretPosDown(CaretLine, CaretCol);
                        MoveCaret(nl, nc);
                        return true;
                    }
                case Key.H:
                case Key.Left:
                    {
                        var (nl, nc) = GetNewCaretPosLeft(CaretLine, CaretCol, preventWrap: true);
                        MoveCaret(nl, nc);
                        return true;
                    }
                case Key.L:
                case Key.Right:
                    {
                        var (nl, nc) = GetNewCaretPosRight(CaretLine, CaretCol, preventWrap: true);
                        MoveCaret(nl, nc);
                        return true;
                    }
                case Key.J:
                case Key.Down:
                    {
                        var (nl, nc) = GetNewCaretPosDown(CaretLine, CaretCol);
                        MoveCaret(nl, nc);
                        return true;
                    }
                case Key.K:
                case Key.Up:
                    {
                        var (nl, nc) = GetNewCaretPosUp(CaretLine, CaretCol);
                        MoveCaret(nl, nc);
                        return true;
                    }

                case Key.W:
                    VimMoveWord(forward: true);
                    return true;
                case Key.B:
                    VimMoveWord(forward: false);
                    return true;

                case Key.D0:
                    if (!shiftPressed)
                    {
                        MoveCaret(CaretLine, 0);
                        return true;
                    }
                    break;
                case Key.D4:
                    if (shiftPressed)
                    {
                        int len = GetLineLength(CaretLine);
                        MoveCaret(CaretLine, len);
                        return true;
                    }
                    break;

                case Key.I:
                    if (shiftPressed)
                    {
                        if (Document != null)
                        {
                            int idx = 0;
                            char[]? rented = null;
                            try
                            {
                                var lineSpan = Document.GetLine(CaretLine, out _, out rented);
                                while (idx < lineSpan.Length && (lineSpan[idx] == ' ' || lineSpan[idx] == '\t'))
                                {
                                    idx++;
                                }
                            }
                            finally
                            {
                                if (rented != null) ArrayPool<char>.Shared.Return(rented);
                            }
                            MoveCaret(CaretLine, idx);
                        }
                        SetVimMode(VimMode.Insert);
                    }
                    else
                    {
                        SetVimMode(VimMode.Insert);
                    }
                    return true;

                case Key.A:
                    if (shiftPressed)
                    {
                        int len = GetLineLength(CaretLine);
                        MoveCaret(CaretLine, len);
                        SetVimMode(VimMode.Insert);
                    }
                    else
                    {
                        var (nl, nc) = GetNewCaretPosRight(CaretLine, CaretCol, preventWrap: true);
                        MoveCaret(nl, nc);
                        SetVimMode(VimMode.Insert);
                    }
                    return true;

                case Key.O:
                    if (shiftPressed)
                    {
                        MoveCaret(CaretLine, 0);
                        int offset = GetCaretAbsoluteOffset();
                        string ws = GetLeadingWhitespace(CaretLine, CaretCol);
                        TextInputReceived?.Invoke(offset, ws + "\n");
                        MoveCaret(CaretLine, ws.Length);
                        SetVimMode(VimMode.Insert);
                    }
                    else
                    {
                        int len = GetLineLength(CaretLine);
                        MoveCaret(CaretLine, len);
                        int offset = GetCaretAbsoluteOffset();
                        string ws = GetLeadingWhitespace(CaretLine, CaretCol);
                        TextInputReceived?.Invoke(offset, "\n" + ws);
                        SetVimMode(VimMode.Insert);
                    }
                    return true;

                case Key.X:
                    {
                        int offset = GetCaretAbsoluteOffset();
                        if (Document != null && offset < Document.Length)
                        {
                            TextDeleteReceived?.Invoke(offset, 1);
                        }
                        return true;
                    }

                case Key.D:
                    _pendingVimCommand = "d";
                    return true;

                case Key.G:
                    if (shiftPressed)
                    {
                        if (Document != null)
                        {
                            MoveCaret(Document.GetLineCount() - 1, 0);
                        }
                        return true;
                    }
                    else
                    {
                        _pendingVimCommand = "g";
                        return true;
                    }

                case Key.U:
                    if (ctrlPressed)
                    {
                        RedoRequested?.Invoke();
                    }
                    else
                    {
                        UndoRequested?.Invoke();
                    }
                    return true;

                case Key.R:
                    if (ctrlPressed)
                    {
                        RedoRequested?.Invoke();
                        return true;
                    }
                    break;
            }

            return false;
        }

        private bool IsCaretOnWord()
        {
            if (Document == null) return false;
            char[]? rented = null;
            try
            {
                var lineSpan = Document.GetLine(CaretLine, out _, out rented);
                if (CaretCol < 0 || CaretCol >= lineSpan.Length)
                {
                    return false;
                }
                char c = lineSpan[CaretCol];
                return char.IsLetterOrDigit(c) || c == '_';
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
            {
                SpanCoderDiagnostics.LogDebug($"[TextEditorCanvas] IsCaretOnWord check failed: {ex.Message}");
                return false;
            }
            finally
            {
                if (rented != null) ArrayPool<char>.Shared.Return(rented);
            }
        }

        public void SelectWordAt(int line, int col)
        {
            if (Document == null) return;
            if (line < 0 || line >= Document.GetLineCount()) return;

            int newSelectionEndOffset = -1;
            char[]? rentedBuffer = null;
            try
            {
                var lineSpan = Document.GetLine(line, out _, out rentedBuffer);
                if (col < 0 || col > lineSpan.Length)
                {
                    return;
                }

                int targetCol = Math.Min(col, lineSpan.Length - 1);
                if (targetCol >= 0)
                {
                    char c = lineSpan[targetCol];
                    bool isWordChar = char.IsLetterOrDigit(c) || c == '_';

                    int startCol = targetCol;
                    int endCol = targetCol;

                    if (isWordChar)
                    {
                        while (startCol > 0 && (char.IsLetterOrDigit(lineSpan[startCol - 1]) || lineSpan[startCol - 1] == '_'))
                        {
                            startCol--;
                        }
                        while (endCol < lineSpan.Length - 1 && (char.IsLetterOrDigit(lineSpan[endCol + 1]) || lineSpan[endCol + 1] == '_'))
                        {
                            endCol++;
                        }
                    }
                    else if (char.IsWhiteSpace(c))
                    {
                        while (startCol > 0 && char.IsWhiteSpace(lineSpan[startCol - 1]))
                        {
                            startCol--;
                        }
                        while (endCol < lineSpan.Length - 1 && char.IsWhiteSpace(lineSpan[endCol + 1]))
                        {
                            endCol++;
                        }
                    }

                    long lineStart = Document.GetLineStart(line);
                    _selectionStartOffset = (int)lineStart + startCol;
                    _selectionEndOffset = (int)lineStart + endCol + 1;
                    newSelectionEndOffset = _selectionEndOffset;
                }
            }
            finally
            {
                if (rentedBuffer != null) ArrayPool<char>.Shared.Return(rentedBuffer);
            }

            if (newSelectionEndOffset >= 0)
            {
                MoveCaretToOffset(newSelectionEndOffset);
            }
        }

        public void SelectLineAt(int line)
        {
            if (Document == null) return;
            if (line < 0 || line >= Document.GetLineCount()) return;

            long start = Document.GetLineStart(line);
            long end = (line + 1 < Document.GetLineCount()) ? Document.GetLineStart(line + 1) : Document.Length;

            _selectionStartOffset = (int)start;
            _selectionEndOffset = (int)end;
            MoveCaretToOffset(_selectionEndOffset);
        }

        private void ShowContextMenu(PointerPressedEventArgs e)
        {
            var contextMenu = new ContextMenu();
            bool onWord = IsCaretOnWord();

            var cutItem = new MenuItem { Header = "Cut", InputGesture = new KeyGesture(Key.X, KeyModifiers.Control) };
            cutItem.Click += (s, ev) => CutRequested?.Invoke();

            var copyItem = new MenuItem { Header = "Copy", InputGesture = new KeyGesture(Key.C, KeyModifiers.Control) };
            copyItem.Click += (s, ev) => CopyRequested?.Invoke();

            var pasteItem = new MenuItem { Header = "Paste", InputGesture = new KeyGesture(Key.V, KeyModifiers.Control) };
            pasteItem.Click += (s, ev) => PasteRequested?.Invoke();

            contextMenu.Items.Add(cutItem);
            contextMenu.Items.Add(copyItem);
            contextMenu.Items.Add(pasteItem);

            contextMenu.Items.Add(new Separator());

            var gotoDefItem = new MenuItem { Header = "Go to Definition", InputGesture = new KeyGesture(Key.F12), IsEnabled = onWord };
            gotoDefItem.Click += (s, ev) => GotoDefinitionRequested?.Invoke(GetCaretAbsoluteOffset());
            contextMenu.Items.Add(gotoDefItem);

            var findRefsItem = new MenuItem { Header = "Find All References", InputGesture = new KeyGesture(Key.F12, KeyModifiers.Shift), IsEnabled = onWord };
            findRefsItem.Click += (s, ev) => FindReferencesRequested?.Invoke(GetCaretAbsoluteOffset());
            contextMenu.Items.Add(findRefsItem);

            var renameItem = new MenuItem { Header = "Rename Symbol", InputGesture = new KeyGesture(Key.F2), IsEnabled = onWord };
            renameItem.Click += (s, ev) => RenameRequested?.Invoke(GetCaretAbsoluteOffset());
            contextMenu.Items.Add(renameItem);

            contextMenu.Items.Add(new Separator());

            var toggleBpItem = new MenuItem { Header = "Toggle Breakpoint", InputGesture = new KeyGesture(Key.F9) };
            toggleBpItem.Click += (s, ev) => ToggleBreakpoint(CaretLine + 1);
            contextMenu.Items.Add(toggleBpItem);

            if (ExtensionContextMenuItems.Count > 0)
            {
                contextMenu.Items.Add(new Separator());
                foreach (var item in ExtensionContextMenuItems)
                {
                    var extItem = new MenuItem { Header = item.Header };
                    var localCommandId = item.CommandId;
                    extItem.Click += (s, ev) => ExtensionContextMenuItemClicked?.Invoke(localCommandId);
                    contextMenu.Items.Add(extItem);
                }
            }

            contextMenu.Open(this);
        }
    }
}
