using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Glacier.Desktop.Windowing;
using Glacier.Graphics.Text;
using SpanCoder.Contracts;
using GFont = Glacier.Graphics.Text.Font;

namespace SpanCoder.Shell
{
    public enum VimMode
    {
        Normal,
        Insert
    }

    public partial class TextEditorCanvas : Control
    {
        protected override Avalonia.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
            new Avalonia.Automation.Peers.ControlAutomationPeer(this);

        // Vim Emulation State
        private bool _vimEnabled = false;
        private VimMode _vimMode = VimMode.Insert;
        private string _pendingVimCommand = "";

        public bool VimEnabled => _vimEnabled;
        public VimMode VimMode => _vimMode;

        public event Action? VimModeChanged;
        public event Action? UndoRequested;
        public event Action? RedoRequested;
        public static readonly StyledProperty<IDocumentView?> DocumentProperty =
            AvaloniaProperty.Register<TextEditorCanvas, IDocumentView?>(nameof(Document));

        public IDocumentView? Document
        {
            get => GetValue(DocumentProperty);
            set => SetValue(DocumentProperty, value);
        }

        public double ScrollX { get; set; } = 0;
        public double ScrollY { get; set; } = 0;

        public double LineHeight { get; set; } = 20.0;
        private double _fontSize = 14.0;
        private Typeface _typeface = new Typeface("Consolas");
        public double CaretThickness { get; set; } = 2.0;

        private TrueTypeFont? _glacierTrueTypeFont;
        private GFont? _glacierFont;
        private IWindow? _nativeWindow;
        private Avalonia.Media.Imaging.WriteableBitmap? _softwareBackbuffer;

        public TrueTypeFont? GlacierTrueTypeFont
        {
            get
            {
                EnsureGlacierFont();
                return _glacierTrueTypeFont;
            }
        }

        public GFont? GlacierFont
        {
            get
            {
                EnsureGlacierFont();
                return _glacierFont;
            }
        }

        public IWindow? NativeWindow => _nativeWindow;
        public bool UseGlacierRendering { get; set; } = true;

        private double _charWidth = 0.0;

        public double CharWidth
        {
            get
            {
                if (_charWidth <= 0.0)
                {
                    EnsureGlacierFont();
                    if (_glacierFont != null)
                    {
                        ReadOnlySpan<char> measure = "X".AsSpan();
                        float measured = _glacierFont.MeasureText(measure);
                        if (measured > 0f)
                        {
                            _charWidth = measured;
                            return _charWidth;
                        }
                    }

                    try
                    {
                        var measureText = new string('X', 100);
                        var formatted = new FormattedText(
                            measureText,
                            CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight,
                            _typeface,
                            _fontSize,
                            Brushes.LightGray
                        );
                        _charWidth = formatted.Width / 100.0;
                    }
                    catch
                    {
                        _charWidth = 8.2; // Monospace fallback
                    }
                }
                return _charWidth;
            }
        }

        private bool _isGutterVisible = true;
        public bool IsGutterVisible
        {
            get => _isGutterVisible;
            set
            {
                if (_isGutterVisible != value)
                {
                    _isGutterVisible = value;
                    InvalidateVisual();
                }
            }
        }

        public double GetGutterWidth()
        {
            if (!_isGutterVisible || Document == null) return 0;
            int lineCount = Document.GetLineCount();
            int digits = Math.Max(2, (int)Math.Log10(Math.Max(1, lineCount)) + 1);
            return digits * CharWidth + 25.0;
        }

        public class FoldingRange
        {
            public int StartLine { get; set; } // 0-indexed
            public int EndLine { get; set; }   // 0-indexed
            public bool IsFolded { get; set; }
        }

        private readonly List<FoldingRange> _foldingRanges = new();
        private readonly List<int> _visibleLines = new();
        private int[] _docToVisualLine = Array.Empty<int>();

        public IReadOnlyList<FoldingRange> FoldingRanges => _foldingRanges;
        public IReadOnlyList<int> VisibleLines => _visibleLines;
        public int[] DocToVisualLineMap => _docToVisualLine;

        public event Action? LayoutChanged;

        // Caret state
        public int CaretLine { get; private set; } = 0;
        public int CaretCol { get; private set; } = 0;
        public int CaretAbsoluteOffset { get; private set; } = 0;
        private bool _caretVisible = true;

        public struct ExtraCaret
        {
            public int Line { get; set; }
            public int Col { get; set; }
            public int AbsoluteOffset { get; set; }
        }

        private readonly List<ExtraCaret> _extraCarets = new();
        public IReadOnlyList<ExtraCaret> ExtraCarets => _extraCarets;

        public class RemoteCaretState
        {
            public string ClientId { get; set; } = "";
            public string Username { get; set; } = "";
            public int Line { get; set; }
            public int Character { get; set; }
            public int SelectionStartOffset { get; set; }
            public int SelectionEndOffset { get; set; }
            public string ColorHex { get; set; } = "#FF0000";
        }

        private readonly Dictionary<string, RemoteCaretState> _remoteCursors = new();
        public IReadOnlyDictionary<string, RemoteCaretState> RemoteCursors => _remoteCursors;

        private int _selectionStartOffset = -1;
        private int _selectionEndOffset = -1;
        public int SelectionStartOffset => _selectionStartOffset;
        public int SelectionEndOffset => _selectionEndOffset;

        private readonly List<(int Start, int End)> _searchMatches = new();
        private int _activeSearchMatchIndex = -1;
        private string _searchQuery = "";
        private bool _searchMatchCase;
        private bool _searchWholeWord;
        private bool _searchUseRegex;
        private string? _searchError;

        public IReadOnlyList<(int Start, int End)> SearchMatches => _searchMatches;
        public int ActiveSearchMatchIndex => _activeSearchMatchIndex;
        public string SearchQuery => _searchQuery;
        public bool SearchMatchCase => _searchMatchCase;
        public bool SearchWholeWord => _searchWholeWord;
        public bool SearchUseRegex => _searchUseRegex;
        public string? SearchError => _searchError;
        private bool _isDragging;
        private bool _isBlockDragging;
        private int _blockDragStartLine;
        private int _blockDragStartCol;
        private readonly List<LineState> _lineStates = new();
        private DispatcherTimer? _caretTimer;

        private readonly List<DiagnosticItem> _diagnostics = new();
        private DispatcherTimer? _hoverTimer;
        private Point _lastMousePos;

        private readonly HashSet<int> _breakpoints = new();
        private int? _debugActiveLine;
        private Dictionary<int, GitLineChangeType> _gitLineChanges = new();

        private readonly List<InlayHintItem> _inlayHints = new();
        private readonly Dictionary<int, string> _codeLensItems = new();
        private readonly Dictionary<int, bool> _lineCoverage = new();

        public void SetInlayHints(IEnumerable<InlayHintItem> hints)
        {
            _inlayHints.Clear();
            _inlayHints.AddRange(hints);
            InvalidateVisual();
        }

        public void SetCodeLens(Dictionary<int, string> items)
        {
            _codeLensItems.Clear();
            foreach (var kvp in items)
            {
                _codeLensItems[kvp.Key] = kvp.Value;
            }
            InvalidateVisual();
        }

        public void SetLineCoverage(Dictionary<int, bool> coverage)
        {
            _lineCoverage.Clear();
            foreach (var kvp in coverage)
            {
                _lineCoverage[kvp.Key] = kvp.Value;
            }
            InvalidateVisual();
        }

        private (int Line, int Col) GetLineColFromOffset(int absoluteOffset)
        {
            if (Document == null) return (0, 0);
            int lineCount = Document.GetLineCount();
            if (lineCount <= 0) return (0, 0);

            int low = 0;
            int high = lineCount - 1;
            int targetLine = 0;

            while (low <= high)
            {
                int mid = low + (high - low) / 2;
                long start = Document.GetLineStart(mid);
                if (start <= absoluteOffset)
                {
                    targetLine = mid;
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }

            long lineStart = Document.GetLineStart(targetLine);
            int col = absoluteOffset - (int)lineStart;
            return (targetLine, col);
        }

        public int? DebugActiveLine
        {
            get => _debugActiveLine;
            set
            {
                _debugActiveLine = value;
                InvalidateVisual();
            }
        }

        public Dictionary<int, GitLineChangeType> GitLineChanges
        {
            get => _gitLineChanges;
            set
            {
                _gitLineChanges = value;
                InvalidateVisual();
            }
        }

        private string? _activeLineGitBlame;
        public string? ActiveLineGitBlame
        {
            get => _activeLineGitBlame;
            set
            {
                if (_activeLineGitBlame != value)
                {
                    _activeLineGitBlame = value;
                    Dispatcher.UIThread.Post(InvalidateVisual, DispatcherPriority.Render);
                }
            }
        }

        public event Action<List<int>>? BreakpointsChanged;

        public List<int> GetBreakpoints() => new List<int>(_breakpoints);

        public void ToggleBreakpoint(int line)
        {
            if (_breakpoints.Contains(line))
            {
                _breakpoints.Remove(line);
            }
            else
            {
                _breakpoints.Add(line);
            }
            BreakpointsChanged?.Invoke(GetBreakpoints());
            InvalidateVisual();
        }

        public bool IsAutocompleteVisible { get; set; }
        private string? _ghostText;
        public string? GhostText
        {
            get => _ghostText;
            set
            {
                if (value != null)
                {
                    value = value.TrimStart('\r', '\n');
                    int nlIdx = value.IndexOfAny(new[] { '\r', '\n' });
                    if (nlIdx >= 0)
                    {
                        value = value.Substring(0, nlIdx);
                    }
                }
                _ghostText = value;
            }
        }
        public int GhostTextOffset { get; set; } = -1;

        public event Action<int, string>? TextInputReceived;
        public event Action<int, int>? TextDeleteReceived;
        public event Action<TextEdit[]>? BatchEditReceived;
        public event Action? CaretMoved;
        public event Action<double, double>? ScrollRequested;

        public event Action<int>? AutocompleteRequested;
        public event Action<int, double, double>? HoverRequested;
        public event Action<int>? GotoDefinitionRequested;
        public event Action<int>? FindReferencesRequested;
        public event Action<int>? RenameRequested;
        public event Action? MouseMovedOrLeft;
        public event Action? AutocompleteUpRequested;
        public event Action? AutocompleteDownRequested;
        public event Action? AutocompleteCommitRequested;
        public event Action? AutocompleteCancelRequested;

        public class ContextMenuItem
        {
            public string Header { get; set; } = "";
            public string CommandId { get; set; } = "";
            public string ExtensionId { get; set; } = "";
        }

        public List<ContextMenuItem> ExtensionContextMenuItems { get; } = new();
        public event Action<string>? ExtensionContextMenuItemClicked;

        public event Action? CutRequested;
        public event Action? CopyRequested;
        public event Action? PasteRequested;

        static TextEditorCanvas()
        {
            AffectsRender<TextEditorCanvas>(DocumentProperty);
        }

        public TextEditorCanvas()
        {
            Focusable = true;
            ClipToBounds = true;
            LoadSettings();
            SettingsManager.SettingChanged += OnSettingChanged;

            _caretTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _caretTimer.Tick += (s, e) =>
            {
                _caretVisible = !_caretVisible;
                InvalidateVisual();
            };
            _caretTimer.Start();

            _hoverTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _hoverTimer.Tick += HoverTimer_Tick;
        }

        private void LoadSettings()
        {
            double prevLineHeight = LineHeight;
            string prevFamily = _typeface.FontFamily.Name;

            _fontSize = Math.Clamp(SettingsManager.Get<double>("editor.fontSize", 14.0), 8.0, 72.0);
            string fontFamily = SettingsManager.Get("editor.fontFamily");
            if (string.IsNullOrEmpty(fontFamily)) fontFamily = "Consolas";
            _typeface = new Typeface(fontFamily);
            LineHeight = _fontSize + 6.0;
            _charWidth = 0.0;

            if (_glacierTrueTypeFont != null)
            {
                _glacierFont = new GFont(_glacierTrueTypeFont, (float)_fontSize);
            }
            else
            {
                _glacierFont = null;
                EnsureGlacierFont();
            }

            bool wasVimEnabled = _vimEnabled;
            _vimEnabled = SettingsManager.Get<bool>("editor.vimEnabled", false);
            if (_vimEnabled != wasVimEnabled)
            {
                _vimMode = _vimEnabled ? VimMode.Normal : VimMode.Insert;
                VimModeChanged?.Invoke();
            }

            if (Math.Abs(prevLineHeight - LineHeight) > 0.001 || !string.Equals(prevFamily, fontFamily, StringComparison.OrdinalIgnoreCase))
            {
                LayoutChanged?.Invoke();
            }

            InvalidateVisual();
        }

        public void ZoomIn() => SetZoomFontSize(_fontSize + 2.0);
        public void ZoomOut() => SetZoomFontSize(_fontSize - 2.0);
        public void ResetZoom() => SetZoomFontSize(14.0);

        private void SetZoomFontSize(double newSize)
        {
            double clamped = Math.Clamp(newSize, 8.0, 72.0);
            SettingsManager.Set("editor.fontSize", clamped.ToString(CultureInfo.InvariantCulture));
            LoadSettings();
        }

        public void SetVimMode(VimMode mode)
        {
            if (!_vimEnabled) return;
            if (_vimMode != mode)
            {
                _vimMode = mode;
                InvalidateVisual();
                VimModeChanged?.Invoke();
            }
        }

        private void OnSettingChanged(string id)
        {
            if (id.StartsWith("editor.", StringComparison.OrdinalIgnoreCase))
            {
                Dispatcher.UIThread.Post(() => LoadSettings());
            }
        }

        public void SetDiagnostics(IEnumerable<DiagnosticItem> items)
        {
            _diagnostics.Clear();
            _diagnostics.AddRange(items);
            InvalidateVisual();
        }

        private void HoverTimer_Tick(object? sender, EventArgs e)
        {
            _hoverTimer?.Stop();
            if (Document == null) return;

            double targetY = _lastMousePos.Y + ScrollY;
            double targetX = _lastMousePos.X + ScrollX;

            int visibleLineIndex = (int)(targetY / LineHeight);
            int lineIndex = 0;
            if (_visibleLines.Count > 0)
            {
                if (visibleLineIndex < 0 || visibleLineIndex >= _visibleLines.Count) return;
                lineIndex = _visibleLines[visibleLineIndex];
            }
            else
            {
                int lineCount = Document.GetLineCount();
                if (visibleLineIndex < 0 || visibleLineIndex >= lineCount) return;
                lineIndex = visibleLineIndex;
            }

            double gutterWidth = GetGutterWidth();
            int colIndex = (int)Math.Round((targetX - gutterWidth - 10) / CharWidth);
            colIndex = Math.Max(0, colIndex);

            long start = Document.GetLineStart(lineIndex);
            long end = (lineIndex + 1 < Document.GetLineCount()) ? Document.GetLineStart(lineIndex + 1) : Document.Length;
            int lineLen = (int)(end - start);

            var lineSpan = Document.GetLine(lineIndex, out _, out var rented);
            int printableLen = lineLen;
            if (printableLen > 0 && lineSpan[printableLen - 1] == '\n') printableLen--;
            if (printableLen > 0 && lineSpan[printableLen - 1] == '\r') printableLen--;
            if (rented != null) ArrayPool<char>.Shared.Return(rented);

            if (colIndex >= 0 && colIndex <= printableLen)
            {
                int offset = (int)start + colIndex;
                HoverRequested?.Invoke(offset, _lastMousePos.X, _lastMousePos.Y);
            }
        }

        public int GetCaretAbsoluteOffset()
        {
            return CaretAbsoluteOffset;
        }

        public void MoveCaret(int line, int col)
        {
            if (Document == null) return;
            LogHelper.Log($"[TextEditorCanvas] MoveCaret: line={line}, col={col} (current CaretLine={CaretLine}, CaretCol={CaretCol})");
            int lineCount = Document.GetLineCount();
            CaretLine = Math.Max(0, Math.Min(line, lineCount - 1));

            long start = Document.GetLineStart(CaretLine);
            long end = (CaretLine + 1 < lineCount) ? Document.GetLineStart(CaretLine + 1) : Document.Length;
            int lineLen = (int)(end - start);

            if (lineLen > 0)
            {
                var lineSpan = Document.GetLine(CaretLine, out _, out var rented);
                int printableLen = lineLen;
                if (printableLen > 0 && lineSpan[printableLen - 1] == '\n') printableLen--;
                if (printableLen > 0 && lineSpan[printableLen - 1] == '\r') printableLen--;
                if (rented != null) ArrayPool<char>.Shared.Return(rented);

                CaretCol = Math.Max(0, Math.Min(col, printableLen));
            }
            else
            {
                CaretCol = 0;
            }

            CaretAbsoluteOffset = (int)start + CaretCol;
            _caretVisible = true;
            CaretMoved?.Invoke();
            EnsureCaretVisible();
            InvalidateVisual();
            LogHelper.Log($"[TextEditorCanvas] MoveCaret finished: CaretLine={CaretLine}, CaretCol={CaretCol}, CaretAbsoluteOffset={CaretAbsoluteOffset}");
        }

        public void EnsureCaretVisible()
        {
            if (Document == null || Bounds.Height <= 0 || Bounds.Width <= 0) return;

            double dy = 0;
            int caretVisibleIndex = _docToVisualLine.Length > CaretLine ? _docToVisualLine[CaretLine] : CaretLine;
            double caretTopY = caretVisibleIndex * LineHeight;
            double caretBottomY = (caretVisibleIndex + 1) * LineHeight;

            if (caretTopY < ScrollY)
            {
                dy = caretTopY - ScrollY;
            }
            else if (caretBottomY > ScrollY + Bounds.Height)
            {
                dy = caretBottomY - Bounds.Height - ScrollY;
            }

            double dx = 0;
            double gutterWidth = GetGutterWidth();
            double caretLeftX = CaretCol * CharWidth;
            double caretRightX = (CaretCol + 1) * CharWidth;
            double textViewportWidth = Bounds.Width - gutterWidth - 20.0;

            if (textViewportWidth > 0)
            {
                if (caretLeftX < ScrollX)
                {
                    dx = caretLeftX - ScrollX;
                }
                else if (caretRightX > ScrollX + textViewportWidth)
                {
                    dx = caretRightX - textViewportWidth - ScrollX;
                }
            }

            if (dx != 0 || dy != 0)
            {
                ScrollRequested?.Invoke(dx, dy);
            }
        }

        public void MoveCaretToOffset(int absoluteOffset)
        {
            if (Document == null) return;
            LogHelper.Log($"[TextEditorCanvas] MoveCaretToOffset: absoluteOffset={absoluteOffset}");
            int lineCount = Document.GetLineCount();
            if (lineCount <= 0)
            {
                MoveCaret(0, 0);
                return;
            }

            int low = 0;
            int high = lineCount - 1;
            int targetLine = 0;

            while (low <= high)
            {
                int mid = low + (high - low) / 2;
                long start = Document.GetLineStart(mid);
                if (start <= absoluteOffset)
                {
                    targetLine = mid;
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }

            long lineStart = Document.GetLineStart(targetLine);
            int col = absoluteOffset - (int)lineStart;
            MoveCaret(targetLine, col);
        }

        public void AdjustCaret(int editOffset, int addedLength, int deletedLength)
        {
            _selectionStartOffset = -1;
            _selectionEndOffset = -1;
            if (Document == null) return;
            UpdateLineStates(0);
            RecomputeFoldingRanges();
            UpdateFoldingLayout();

            int caretOffset = GetCaretAbsoluteOffset();
            if (addedLength > 0)
            {
                if (caretOffset >= editOffset)
                {
                    caretOffset += addedLength;
                }
            }
            else if (deletedLength > 0)
            {
                if (caretOffset > editOffset)
                {
                    int shift = Math.Min(caretOffset - editOffset, deletedLength);
                    caretOffset -= shift;
                }
            }
            MoveCaretToOffset(caretOffset);
            if (!string.IsNullOrEmpty(_searchQuery))
            {
                RefreshSearchMatches();
            }
            InvalidateVisual();
        }

        public void UpdateRemoteCursor(string clientId, string username, int line, int character, int selStart, int selEnd, string colorHex)
        {
            if (line < 0 || character < 0)
            {
                _remoteCursors.Remove(clientId);
            }
            else
            {
                _remoteCursors[clientId] = new RemoteCaretState
                {
                    ClientId = clientId,
                    Username = username,
                    Line = line,
                    Character = character,
                    SelectionStartOffset = selStart,
                    SelectionEndOffset = selEnd,
                    ColorHex = colorHex
                };
            }
            InvalidateVisual();
        }

        public void ClearRemoteCursors()
        {
            _remoteCursors.Clear();
            InvalidateVisual();
        }

        private (int Line, int Col) ClampToPrintable(int line, int col)
        {
            if (Document == null) return (0, 0);
            int lineCount = Document.GetLineCount();
            int targetLine = Math.Max(0, Math.Min(line, lineCount - 1));
            long start = Document.GetLineStart(targetLine);
            long end = (targetLine + 1 < lineCount) ? Document.GetLineStart(targetLine + 1) : Document.Length;
            int lineLen = (int)(end - start);
            int clampedCol = 0;
            if (lineLen > 0)
            {
                var lineSpan = Document.GetLine(targetLine, out _, out var rented);
                int printableLen = lineLen;
                if (printableLen > 0 && lineSpan[printableLen - 1] == '\n') printableLen--;
                if (printableLen > 0 && lineSpan[printableLen - 1] == '\r') printableLen--;
                if (rented != null) ArrayPool<char>.Shared.Return(rented);
                clampedCol = Math.Max(0, Math.Min(col, printableLen));
            }
            return (targetLine, clampedCol);
        }

        private (int Line, int Col) GetNewCaretPosLeft(int line, int col, bool preventWrap = false)
        {
            if (Document == null) return (0, 0);
            if (col > 0)
            {
                return (line, col - 1);
            }

            if (preventWrap)
            {
                return (line, col);
            }

            if (_visibleLines.Count > 0)
            {
                int v = _docToVisualLine.Length > line ? _docToVisualLine[line] : 0;
                if (v > 0)
                {
                    int prevLine = _visibleLines[v - 1];
                    long start = Document.GetLineStart(prevLine);
                    long end = (prevLine + 1 < Document.GetLineCount()) ? Document.GetLineStart(prevLine + 1) : Document.Length;
                    int prevLen = (int)(end - start);
                    var lineSpan = Document.GetLine(prevLine, out _, out var rented);
                    int printableLen = prevLen;
                    if (printableLen > 0 && lineSpan[printableLen - 1] == '\n') printableLen--;
                    if (printableLen > 0 && lineSpan[printableLen - 1] == '\r') printableLen--;
                    if (rented != null) ArrayPool<char>.Shared.Return(rented);
                    return (prevLine, printableLen);
                }
            }
            else if (line > 0)
            {
                long start = Document.GetLineStart(line - 1);
                long end = Document.GetLineStart(line);
                int prevLen = (int)(end - start);
                var lineSpan = Document.GetLine(line - 1, out _, out var rented);
                int printableLen = prevLen;
                if (printableLen > 0 && lineSpan[printableLen - 1] == '\n') printableLen--;
                if (printableLen > 0 && lineSpan[printableLen - 1] == '\r') printableLen--;
                if (rented != null) ArrayPool<char>.Shared.Return(rented);
                return (line - 1, printableLen);
            }
            return (line, col);
        }

        private (int Line, int Col) GetNewCaretPosRight(int line, int col, bool preventWrap = false)
        {
            if (Document == null) return (0, 0);
            int lineCount = Document.GetLineCount();
            long start = Document.GetLineStart(line);
            long end = (line + 1 < lineCount) ? Document.GetLineStart(line + 1) : Document.Length;
            int lineLen = (int)(end - start);
            var lineSpan = Document.GetLine(line, out _, out var rented);
            int printableLen = lineLen;
            if (printableLen > 0 && lineSpan[printableLen - 1] == '\n') printableLen--;
            if (printableLen > 0 && lineSpan[printableLen - 1] == '\r') printableLen--;
            if (rented != null) ArrayPool<char>.Shared.Return(rented);

            if (col < printableLen)
            {
                return (line, col + 1);
            }

            if (preventWrap)
            {
                return (line, col);
            }

            if (_visibleLines.Count > 0)
            {
                int v = _docToVisualLine.Length > line ? _docToVisualLine[line] : 0;
                if (v + 1 < _visibleLines.Count)
                {
                    return (_visibleLines[v + 1], 0);
                }
            }
            else if (line + 1 < lineCount)
            {
                return (line + 1, 0);
            }
            return (line, col);
        }

        private (int Line, int Col) GetNewCaretPosUp(int line, int col)
        {
            if (Document == null) return (0, 0);
            if (_visibleLines.Count > 0)
            {
                int v = _docToVisualLine.Length > line ? _docToVisualLine[line] : 0;
                if (v > 0)
                {
                    return ClampToPrintable(_visibleLines[v - 1], col);
                }
            }
            else if (line > 0)
            {
                return ClampToPrintable(line - 1, col);
            }
            return (line, col);
        }

        private (int Line, int Col) GetNewCaretPosDown(int line, int col)
        {
            if (Document == null) return (0, 0);
            if (_visibleLines.Count > 0)
            {
                int v = _docToVisualLine.Length > line ? _docToVisualLine[line] : 0;
                if (v + 1 < _visibleLines.Count)
                {
                    return ClampToPrintable(_visibleLines[v + 1], col);
                }
            }
            else
            {
                int lineCount = Document.GetLineCount();
                if (line + 1 < lineCount)
                {
                    return ClampToPrintable(line + 1, col);
                }
            }
            return (line, col);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == DocumentProperty)
            {
                UpdateLineStates(0);
                RecomputeFoldingRanges();
                UpdateFoldingLayout();
                RefreshSearchMatches();
            }
        }

        public void SetSelection(int start, int end)
        {
            _selectionStartOffset = start;
            _selectionEndOffset = end;
            InvalidateVisual();
        }

        public void ClearSelection()
        {
            _selectionStartOffset = -1;
            _selectionEndOffset = -1;
            InvalidateVisual();
        }

        public void ClearExtraCarets()
        {
            if (_extraCarets.Count > 0)
            {
                _extraCarets.Clear();
                InvalidateVisual();
            }
        }
    }
}
