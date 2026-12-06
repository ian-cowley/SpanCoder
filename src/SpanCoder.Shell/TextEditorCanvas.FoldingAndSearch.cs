using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SpanCoder.Contracts;

namespace SpanCoder.Shell
{
    public partial class TextEditorCanvas
    {
        public event Action? SearchMatchesUpdated;

        public void UpdateSearchQuery(string query)
        {
            string normalized = query ?? "";
            if (_searchQuery != normalized)
            {
                _searchQuery = normalized;
                RefreshSearchMatches();
            }
        }

        public void SetSearchOptions(bool matchCase, bool wholeWord, bool useRegex)
        {
            if (_searchMatchCase != matchCase || _searchWholeWord != wholeWord || _searchUseRegex != useRegex)
            {
                _searchMatchCase = matchCase;
                _searchWholeWord = wholeWord;
                _searchUseRegex = useRegex;
                RefreshSearchMatches();
            }
        }

        public void Search(string query, bool matchCase = false, bool wholeWord = false, bool useRegex = false)
        {
            _searchQuery = query ?? "";
            _searchMatchCase = matchCase;
            _searchWholeWord = wholeWord;
            _searchUseRegex = useRegex;
            RefreshSearchMatches();
        }

        public void ClearSearchMatches()
        {
            _searchQuery = "";
            _searchError = null;
            _searchMatches.Clear();
            _activeSearchMatchIndex = -1;
            SearchMatchesUpdated?.Invoke();
            InvalidateVisual();
        }

        public void RefreshSearchMatches()
        {
            _searchMatches.Clear();
            _searchError = null;
            if (string.IsNullOrEmpty(_searchQuery) || Document == null)
            {
                _activeSearchMatchIndex = -1;
                SearchMatchesUpdated?.Invoke();
                InvalidateVisual();
                return;
            }

            try
            {
                string docText = Document.GetTextRange(0, Document.Length);
                if (!_searchWholeWord && !_searchUseRegex)
                {
                    var comparison = _searchMatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                    int idx = 0;
                    while (true)
                    {
                        idx = docText.IndexOf(_searchQuery, idx, comparison);
                        if (idx < 0) break;
                        _searchMatches.Add((idx, idx + _searchQuery.Length));
                        idx += _searchQuery.Length;
                    }
                }
                else
                {
                    string basePattern = _searchUseRegex ? _searchQuery : Regex.Escape(_searchQuery);
                    string pattern = _searchWholeWord ? $@"\b(?:{basePattern})\b" : basePattern;
                    var options = RegexOptions.Multiline;
                    if (!_searchMatchCase) options |= RegexOptions.IgnoreCase;
                    var regex = new Regex(pattern, options, TimeSpan.FromSeconds(1));
                    foreach (Match m in regex.Matches(docText))
                    {
                        if (m.Length > 0)
                        {
                            _searchMatches.Add((m.Index, m.Index + m.Length));
                        }
                        else if (m.Index >= docText.Length)
                        {
                            break;
                        }
                    }
                }
            }
            catch (RegexMatchTimeoutException ex)
            {
                _searchError = "Search timed out";
                _activeSearchMatchIndex = -1;
                SpanCoderDiagnostics.LogWarning($"[TextEditorCanvas] Search regex timed out for '{_searchQuery}': {ex.Message}");
                SearchMatchesUpdated?.Invoke();
                InvalidateVisual();
                return;
            }
            catch (ArgumentException ex)
            {
                _searchError = "Invalid regex";
                _activeSearchMatchIndex = -1;
                SpanCoderDiagnostics.LogWarning($"[TextEditorCanvas] Invalid search regex '{_searchQuery}': {ex.Message}");
                SearchMatchesUpdated?.Invoke();
                InvalidateVisual();
                return;
            }
            catch (OutOfMemoryException ex)
            {
                SpanCoderDiagnostics.LogWarning($"[TextEditorCanvas] Search match refresh failed: {ex.Message}");
            }

            if (_searchMatches.Count > 0)
            {
                int caretOffset = GetCaretAbsoluteOffset();
                int bestIdx = _searchMatches.FindIndex(m => m.Start >= caretOffset);
                if (bestIdx < 0) bestIdx = 0;
                _activeSearchMatchIndex = bestIdx;
            }
            else
            {
                _activeSearchMatchIndex = -1;
            }
            SearchMatchesUpdated?.Invoke();
            InvalidateVisual();
        }

        public void FindNextMatch()
        {
            if (_searchMatches.Count == 0) return;
            _activeSearchMatchIndex = (_activeSearchMatchIndex + 1) % _searchMatches.Count;
            FocusActiveMatch();
            SearchMatchesUpdated?.Invoke();
        }

        public void FindPrevMatch()
        {
            if (_searchMatches.Count == 0) return;
            _activeSearchMatchIndex = (_activeSearchMatchIndex - 1 + _searchMatches.Count) % _searchMatches.Count;
            FocusActiveMatch();
            SearchMatchesUpdated?.Invoke();
        }

        private void FocusActiveMatch()
        {
            if (_activeSearchMatchIndex < 0 || _activeSearchMatchIndex >= _searchMatches.Count) return;
            var match = _searchMatches[_activeSearchMatchIndex];
            MoveCaretToOffset(match.Start);
            SetSelection(match.Start, match.End);
            EnsureCaretVisible();
            InvalidateVisual();
        }

        public void ReplaceActiveMatch(string replaceText)
        {
            if (_activeSearchMatchIndex < 0 || _activeSearchMatchIndex >= _searchMatches.Count) return;
            var match = _searchMatches[_activeSearchMatchIndex];

            BatchEditReceived?.Invoke(new[]
            {
                new TextEdit
                {
                    Offset = match.Start,
                    DeleteLength = match.End - match.Start,
                    Text = replaceText ?? ""
                }
            });
        }

        public void ReplaceAllMatches(string replaceText)
        {
            if (_searchMatches.Count == 0) return;

            var edits = _searchMatches
                .OrderByDescending(m => m.Start)
                .Select(m => new TextEdit
                {
                    Offset = m.Start,
                    DeleteLength = m.End - m.Start,
                    Text = replaceText ?? ""
                })
                .ToArray();

            BatchEditReceived?.Invoke(edits);
        }

        private void UpdateLineStates(int startLineIndex)
        {
            if (Document == null) return;
            int lineCount = Document.GetLineCount();

            while (_lineStates.Count < lineCount)
            {
                _lineStates.Add(LineState.Normal);
            }
            if (_lineStates.Count > lineCount)
            {
                _lineStates.RemoveRange(lineCount, _lineStates.Count - lineCount);
            }

            LineState currentState = startLineIndex > 0 ? _lineStates[startLineIndex - 1] : LineState.Normal;
            for (int i = startLineIndex; i < lineCount; i++)
            {
                LineState nextState;
                char[]? rented = null;
                try
                {
                    var lineSpan = Document.GetLine(i, out _, out rented);
                    int renderLen = lineSpan.Length;
                    if (renderLen > 0 && lineSpan[renderLen - 1] == '\n') renderLen--;
                    if (renderLen > 0 && lineSpan[renderLen - 1] == '\r') renderLen--;

                    string extension = System.IO.Path.GetExtension(Document.FilePath ?? "");
                    nextState = DocumentLexer.ComputeEndState(lineSpan.Slice(0, renderLen), extension, currentState);
                }
                finally
                {
                    if (rented != null) ArrayPool<char>.Shared.Return(rented);
                }

                _lineStates[i] = nextState;
                currentState = nextState;
            }
        }

        public int GetVisibleLineCount()
        {
            if (Document == null) return 0;
            return _visibleLines.Count > 0 ? _visibleLines.Count : Document.GetLineCount();
        }

        public void SetFoldingRangesFromLsp(FoldingRangeItem[] items)
        {
            if (Document == null) return;
            var oldRanges = _foldingRanges.ToList();
            _foldingRanges.Clear();

            foreach (var item in items)
            {
                _foldingRanges.Add(new FoldingRange
                {
                    StartLine = item.StartLine,
                    EndLine = item.EndLine,
                    IsFolded = false
                });
            }

            RestoreFoldedStates(oldRanges);
            UpdateFoldingLayout();
            InvalidateVisual();
        }

        private void RestoreFoldedStates(List<FoldingRange> oldRanges)
        {
            foreach (var newRange in _foldingRanges)
            {
                var match = oldRanges.FirstOrDefault(r => r.StartLine == newRange.StartLine);
                if (match == null)
                {
                    string newStartLineText = GetTrimmedLineText(newRange.StartLine);
                    match = oldRanges.FirstOrDefault(r => Math.Abs(r.StartLine - newRange.StartLine) < 50
                        && GetTrimmedLineText(r.StartLine) == newStartLineText);
                }

                if (match != null)
                {
                    newRange.IsFolded = match.IsFolded;
                    oldRanges.Remove(match);
                }
            }
        }

        private void RecomputeFoldingRanges()
        {
            if (Document == null) return;
            int lineCount = Document.GetLineCount();

            var oldRanges = _foldingRanges.ToList();
            _foldingRanges.Clear();

            var braceStack = new Stack<int>();
            var regionStack = new Stack<int>();

            string extension = System.IO.Path.GetExtension(Document.FilePath ?? "");
            LineState lexerState = LineState.Normal;

            for (int i = 0; i < lineCount; i++)
            {
                char[]? rented = null;
                try
                {
                    var lineSpan = Document.GetLine(i, out _, out rented);
                    int len = lineSpan.Length;
                    if (len > 0 && lineSpan[len - 1] == '\n') len--;
                    if (len > 0 && lineSpan[len - 1] == '\r') len--;
                    var cleanSpan = lineSpan.Slice(0, len);

                    string lineStr = cleanSpan.ToString().Trim();
                    if (lineStr.StartsWith("#region", StringComparison.OrdinalIgnoreCase))
                    {
                        regionStack.Push(i);
                    }
                    else if (lineStr.StartsWith("#endregion", StringComparison.OrdinalIgnoreCase))
                    {
                        if (regionStack.Count > 0)
                        {
                            int start = regionStack.Pop();
                            if (i > start)
                            {
                                _foldingRanges.Add(new FoldingRange { StartLine = start, EndLine = i, IsFolded = false });
                            }
                        }
                    }

                    var lexer = new DocumentLexer(cleanSpan, extension, lexerState);
                    while (lexer.NextToken(out var token, out var nextState))
                    {
                        lexerState = nextState;
                        if (token.Type == TokenType.String || token.Type == TokenType.Comment)
                        {
                            continue;
                        }

                        var tokenText = cleanSpan.Slice(token.Start, token.Length);
                        for (int charIdx = 0; charIdx < tokenText.Length; charIdx++)
                        {
                            char c = tokenText[charIdx];
                            if (c == '{')
                            {
                                braceStack.Push(i);
                            }
                            else if (c == '}')
                            {
                                if (braceStack.Count > 0)
                                {
                                    int start = braceStack.Pop();
                                    if (i > start)
                                    {
                                        _foldingRanges.Add(new FoldingRange { StartLine = start, EndLine = i, IsFolded = false });
                                    }
                                }
                            }
                        }
                    }
                }
                finally
                {
                    if (rented != null) ArrayPool<char>.Shared.Return(rented);
                }
            }

            RestoreFoldedStates(oldRanges);
        }

        public void UpdateFoldingLayout()
        {
            _visibleLines.Clear();
            if (Document == null)
            {
                _docToVisualLine = Array.Empty<int>();
                LayoutChanged?.Invoke();
                return;
            }

            int lineCount = Document.GetLineCount();
            if (_docToVisualLine.Length < lineCount)
            {
                _docToVisualLine = new int[lineCount * 2];
            }

            for (int i = 0; i < lineCount; i++)
            {
                if (IsLineVisible(i))
                {
                    _docToVisualLine[i] = _visibleLines.Count;
                    _visibleLines.Add(i);
                }
                else
                {
                    int headerLine = FindFoldingHeader(i);
                    _docToVisualLine[i] = (uint)headerLine < (uint)_docToVisualLine.Length ? _docToVisualLine[headerLine] : 0;
                }
            }

            LayoutChanged?.Invoke();
            InvalidateVisual();
        }

        private bool IsLineVisible(int lineIndex)
        {
            foreach (var r in _foldingRanges)
            {
                if (r.IsFolded && lineIndex > r.StartLine && lineIndex <= r.EndLine)
                {
                    return false;
                }
            }
            return true;
        }

        private int FindFoldingHeader(int lineIndex)
        {
            int innermostStart = -1;
            foreach (var r in _foldingRanges)
            {
                if (r.IsFolded && lineIndex > r.StartLine && lineIndex <= r.EndLine)
                {
                    if (innermostStart == -1 || r.StartLine > innermostStart)
                    {
                        innermostStart = r.StartLine;
                    }
                }
            }
            return innermostStart;
        }

        private string GetTrimmedLineText(int lineIndex)
        {
            if (Document == null || lineIndex < 0 || lineIndex >= Document.GetLineCount()) return "";
            char[]? rented = null;
            try
            {
                var span = Document.GetLine(lineIndex, out _, out rented);
                return span.ToString().Trim();
            }
            finally
            {
                if (rented != null) ArrayPool<char>.Shared.Return(rented);
            }
        }
    }
}
