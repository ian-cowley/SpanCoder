using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Glacier.Graphics;
using Glacier.Graphics.Raster;
using Glacier.Graphics.Text;
using Glacier.Graphics.Vector;
using SpanCoder.Contracts;
using GFont = Glacier.Graphics.Text.Font;
using GPaint = Glacier.Graphics.Paint;
using GRgba32 = Glacier.Graphics.Rgba32;

namespace SpanCoder.Shell
{
    public partial class TextEditorCanvas
    {
        private static IBrush? _keywordBrush;
        private static IBrush? _commentBrush;
        private static IBrush? _stringBrush;
        private static IBrush? _numberBrush;
        private static IBrush? _typeBrush;
        private static IBrush? _methodBrush;
        private static IBrush? _preprocessorBrush;
        private static IBrush? _attributeBrush;
        private static IBrush? _tagBrush;
        private static IBrush? _selectorBrush;
        private static IBrush? _propertyBrush;
        private static IBrush? _headingBrush;

        private static IBrush KeywordBrush => _keywordBrush ??= new SolidColorBrush(Color.Parse("#569CD6")).ToImmutable();
        private static IBrush CommentBrush => _commentBrush ??= new SolidColorBrush(Color.Parse("#6A9955")).ToImmutable();
        private static IBrush StringBrush => _stringBrush ??= new SolidColorBrush(Color.Parse("#D69D85")).ToImmutable();
        private static IBrush NumberBrush => _numberBrush ??= new SolidColorBrush(Color.Parse("#B5CEA8")).ToImmutable();
        private static IBrush TypeBrush => _typeBrush ??= new SolidColorBrush(Color.Parse("#4EC9B0")).ToImmutable();
        private static IBrush MethodBrush => _methodBrush ??= new SolidColorBrush(Color.Parse("#DCDCAA")).ToImmutable();
        private static IBrush PreprocessorBrush => _preprocessorBrush ??= new SolidColorBrush(Color.Parse("#9B9B9B")).ToImmutable();
        private static IBrush AttributeBrush => _attributeBrush ??= new SolidColorBrush(Color.Parse("#4EC9B0")).ToImmutable();
        private static IBrush TagBrush => _tagBrush ??= new SolidColorBrush(Color.Parse("#569CD6")).ToImmutable();
        private static IBrush SelectorBrush => _selectorBrush ??= new SolidColorBrush(Color.Parse("#D7BA7D")).ToImmutable();
        private static IBrush PropertyBrush => _propertyBrush ??= new SolidColorBrush(Color.Parse("#9CDCFE")).ToImmutable();
        private static IBrush HeadingBrush => _headingBrush ??= new SolidColorBrush(Color.Parse("#569CD6")).ToImmutable();

        private static readonly GPaint KeywordPaint = new(new GRgba32(0x56, 0x9C, 0xD6, 255));
        private static readonly GPaint CommentPaint = new(new GRgba32(0x6A, 0x99, 0x55, 255));
        private static readonly GPaint StringPaint = new(new GRgba32(0xD6, 0x9D, 0x85, 255));
        private static readonly GPaint NumberPaint = new(new GRgba32(0xB5, 0xCE, 0xA8, 255));
        private static readonly GPaint TypePaint = new(new GRgba32(0x4E, 0xC9, 0xB0, 255));
        private static readonly GPaint MethodPaint = new(new GRgba32(0xDC, 0xDC, 0xAA, 255));
        private static readonly GPaint PreprocessorPaint = new(new GRgba32(0x9B, 0x9B, 0x9B, 255));
        private static readonly GPaint AttributePaint = new(new GRgba32(0x4E, 0xC9, 0xB0, 255));
        private static readonly GPaint TagPaint = new(new GRgba32(0x56, 0x9C, 0xD6, 255));
        private static readonly GPaint SelectorPaint = new(new GRgba32(0xD7, 0xBA, 0x7D, 255));
        private static readonly GPaint PropertyPaint = new(new GRgba32(0x9C, 0xDC, 0xFE, 255));
        private static readonly GPaint HeadingPaint = new(new GRgba32(0x56, 0x9C, 0xD6, 255));
        private static readonly GPaint DefaultTextPaint = new(new GRgba32(211, 211, 211, 255));
        private static readonly GPaint GhostTextPaint = new(new GRgba32(0x70, 0x70, 0x70, 255));
        private static readonly GPaint GutterNumberPaint = new(new GRgba32(0x85, 0x85, 0x85, 255));

        private static GPaint GetTokenPaint(TokenType type)
        {
            return type switch
            {
                TokenType.Keyword => KeywordPaint,
                TokenType.Comment => CommentPaint,
                TokenType.String => StringPaint,
                TokenType.Number => NumberPaint,
                TokenType.Type => TypePaint,
                TokenType.Method => MethodPaint,
                TokenType.Preprocessor => PreprocessorPaint,
                TokenType.Attribute => AttributePaint,
                TokenType.Tag => TagPaint,
                TokenType.Selector => SelectorPaint,
                TokenType.Property => PropertyPaint,
                TokenType.Heading => HeadingPaint,
                _ => DefaultTextPaint
            };
        }

        private IBrush? GetTokenBrush(TokenType type)
        {
            return type switch
            {
                TokenType.Keyword => KeywordBrush,
                TokenType.Comment => CommentBrush,
                TokenType.String => StringBrush,
                TokenType.Number => NumberBrush,
                TokenType.Type => TypeBrush,
                TokenType.Method => MethodBrush,
                TokenType.Preprocessor => PreprocessorBrush,
                TokenType.Attribute => AttributeBrush,
                TokenType.Tag => TagBrush,
                TokenType.Selector => SelectorBrush,
                TokenType.Property => PropertyBrush,
                TokenType.Heading => HeadingBrush,
                _ => null
            };
        }

        public void EnsureGlacierFont()
        {
            if (_glacierFont != null) return;

            if (_glacierTrueTypeFont == null)
            {
                _glacierTrueTypeFont = TryLoadSystemTrueTypeFont();
            }

            if (_glacierTrueTypeFont != null)
            {
                _glacierFont = new GFont(_glacierTrueTypeFont, (float)_fontSize);
            }
            else
            {
                _glacierFont = new GFont((float)_fontSize, "Consolas");
            }
        }

        private static TrueTypeFont? TryLoadSystemTrueTypeFont()
        {
            string fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            string[] candidatePaths =
            {
                // Windows / macOS preferred paths first
                Path.Combine(fontsDir, "consola.ttf"),
                Path.Combine(fontsDir, "cascadia.ttf"),
                Path.Combine(fontsDir, "CascadiaCode.ttf"),
                Path.Combine(fontsDir, "arial.ttf"),
                Path.Combine(fontsDir, "segoeui.ttf"),
                "/System/Library/Fonts/SFNSMono.ttf",
                // Fedora / RHEL / Arch / Debian monospace paths
                "/usr/share/fonts/adwaita-mono-fonts/AdwaitaMono-Regular.ttf",
                "/usr/share/fonts/dejavu-sans-mono-fonts/DejaVuSansMono.ttf",
                "/usr/share/fonts/liberation-mono-fonts/LiberationMono-Regular.ttf",
                "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf",
                "/usr/share/fonts/truetype/liberation/LiberationMono-Regular.ttf",
                "/usr/share/fonts/TTF/DejaVuSansMono.ttf",
                "/usr/share/fonts/TTF/JetBrainsMono-Regular.ttf"
            };

            foreach (string path in candidatePaths)
            {
                var loaded = TryLoadValidatedTrueTypeFont(path);
                if (loaded != null)
                {
                    return loaded;
                }
            }

            string userFontsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local",
                "share",
                "fonts");

            foreach (string path in CollectDiscoveredFontCandidates("/usr/share/fonts", userFontsDir))
            {
                var loaded = TryLoadValidatedTrueTypeFont(path);
                if (loaded != null)
                {
                    return loaded;
                }
            }

            try
            {
                return new TrueTypeFont(EmbeddedFallbackFontBuilder.CreateFallbackMinimalTrueTypeFont());
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogWarning($"[TextEditorCanvas] Failed creating fallback TrueType font: {ex.Message}");
                return null;
            }
        }

        private static TrueTypeFont? TryLoadValidatedTrueTypeFont(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    return null;
                }

                byte[] fontBytes = File.ReadAllBytes(path);
                var font = new TrueTypeFont(fontBytes);
                if (font.HasGlyfTable && font.NumGlyphs > 50)
                {
                    return font;
                }

                SpanCoderDiagnostics.LogDebug(
                    $"[TextEditorCanvas] Skipping system font '{path}': HasGlyfTable={font.HasGlyfTable}, NumGlyphs={font.NumGlyphs}");
                return null;
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogDebug($"[TextEditorCanvas] Skipping system font '{path}': {ex.Message}");
                return null;
            }
        }

        private static List<string> CollectDiscoveredFontCandidates(params string[] roots)
        {
            var discovered = new List<string>();
            var pending = new Stack<(string Dir, int Depth)>();

            foreach (string root in roots)
            {
                if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
                {
                    pending.Push((root, 0));
                }
            }

            while (pending.Count > 0)
            {
                (string dir, int depth) = pending.Pop();
                try
                {
                    foreach (string file in Directory.EnumerateFiles(dir))
                    {
                        if (file.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase))
                        {
                            discovered.Add(file);
                        }
                    }

                    if (depth < 6)
                    {
                        foreach (string subDir in Directory.EnumerateDirectories(dir))
                        {
                            pending.Push((subDir, depth + 1));
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
                {
                    SpanCoderDiagnostics.LogDebug($"[TextEditorCanvas] Skipping font scan dir '{dir}': {ex.Message}");
                }
            }

            discovered.Sort(static (a, b) =>
            {
                int rankCmp = GetFontCandidateRank(a).CompareTo(GetFontCandidateRank(b));
                return rankCmp != 0 ? rankCmp : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            });

            return discovered;
        }

        private static int GetFontCandidateRank(string filePath)
        {
            string name = Path.GetFileName(filePath);
            bool isMono = name.Contains("Mono", StringComparison.OrdinalIgnoreCase);
            bool isRegular = name.Contains("Regular", StringComparison.OrdinalIgnoreCase);
            bool isStyled = name.Contains("Bold", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Italic", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Oblique", StringComparison.OrdinalIgnoreCase);

            if (isMono && isRegular && !isStyled) return 0;
            if (isMono && !isStyled) return 1;
            if (isMono && isRegular) return 2;
            if (isMono) return 3;
            if (isRegular && !isStyled) return 4;
            if (!isStyled) return 5;
            if (isRegular) return 6;
            return 7;
        }

        private static void FillRect(IGraphicsCanvas canvas, float x, float y, float w, float h, in GPaint paint)
        {
            if (w <= 0f || h <= 0f) return;
            var path = new VectorPath();
            path.AddRect(x, y, w, h);
            canvas.FillPath(path, paint);
        }

        private static void DrawLine(IGraphicsCanvas canvas, float x1, float y1, float x2, float y2, in GPaint paint)
        {
            var path = new VectorPath();
            path.AddLine(x1, y1, x2, y2);
            canvas.DrawPath(path, paint);
        }

        public void Render(IGraphicsCanvas canvas)
        {
            float width = (float)Math.Max(1.0, Bounds.Width);
            float height = (float)Math.Max(1.0, Bounds.Height);
            RenderToGlacierCanvas(canvas, width, height);
        }

        public void RenderToGlacierCanvas(IGraphicsCanvas canvas, float width, float height)
        {
            if (canvas == null) throw new ArgumentNullException(nameof(canvas));

            canvas.Clear(new GRgba32(0, 0, 0, 255));

            var doc = Document;
            if (doc == null) return;

            int lineCount = doc.GetLineCount();
            if (lineCount <= 0) return;

            int visibleLineCount = _visibleLines.Count > 0 ? _visibleLines.Count : lineCount;
            if (visibleLineCount <= 0) return;

            float gutterWidth = (float)GetGutterWidth();
            EnsureGlacierFont();
            var font = _glacierFont!;
            // CpuGraphicsCanvas.DrawText treats y as the text baseline (BearingY is negative ascent),
            // so offset each line's top y by font ascent + padding to keep Line 1 unclipped.
            float ascent = font.EffectiveTypeface is { Ascender: > 0, UnitsPerEm: > 0 } tf
                ? (tf.Ascender / (float)tf.UnitsPerEm) * font.Size
                : font.Size * 0.8f;
            float baselineOffset = ascent + Math.Max(1.0f, (float)((LineHeight - font.Size) * 0.35));

            int startVisibleIndex = (int)(ScrollY / LineHeight);
            int endVisibleIndex = (int)((ScrollY + height) / LineHeight) + 1;

            startVisibleIndex = Math.Max(0, Math.Min(startVisibleIndex, visibleLineCount - 1));
            endVisibleIndex = Math.Max(0, Math.Min(endVisibleIndex, visibleLineCount - 1));

            for (int v = startVisibleIndex; v <= endVisibleIndex; v++)
            {
                int i = (_visibleLines.Count > 0 && v < _visibleLines.Count) ? _visibleLines[v] : v;
                if (!TryGetLineRangeSafe(doc, i, out long lineStartOffset, out long lineEndOffset))
                {
                    continue;
                }

                float yOffset = (float)((v * LineHeight) - ScrollY);

                if (DebugActiveLine == i + 1)
                {
                    FillRect(canvas, gutterWidth, yOffset, width - gutterWidth, (float)LineHeight, new GPaint(new GRgba32(255, 255, 0, 40)));
                }

                char[]? rented = null;
                try
                {
                    var lineSpan = doc.GetLine(i, out _, out rented);

                    int renderLen = lineSpan.Length;
                    if (renderLen > 0 && lineSpan[renderLen - 1] == '\n') renderLen--;
                    if (renderLen > 0 && lineSpan[renderLen - 1] == '\r') renderLen--;

                for (int matchIdx = 0; matchIdx < _searchMatches.Count; matchIdx++)
                {
                    var match = _searchMatches[matchIdx];
                    if (lineStartOffset < match.End && lineEndOffset > match.Start)
                    {
                        int selStartInLine = Math.Max((int)lineStartOffset, match.Start) - (int)lineStartOffset;
                        int selEndInLine = Math.Min((int)lineEndOffset, match.End) - (int)lineStartOffset;
                        int startCol = Math.Min(renderLen, selStartInLine);
                        int endCol = Math.Min(renderLen, selEndInLine);
                        float startX = (float)(gutterWidth + 10 + startCol * CharWidth - ScrollX);
                        float endX = (float)(gutterWidth + 10 + endCol * CharWidth - ScrollX);
                        if (endX > startX)
                        {
                            bool isActive = matchIdx == _activeSearchMatchIndex;
                            var matchPaint = isActive
                                ? new GPaint(new GRgba32(255, 215, 0, 120))
                                : new GPaint(new GRgba32(255, 165, 0, 60));
                            FillRect(canvas, startX, yOffset, endX - startX, (float)LineHeight, matchPaint);
                        }
                    }
                }

                int minOffset = Math.Min(_selectionStartOffset, _selectionEndOffset);
                int maxOffset = Math.Max(_selectionStartOffset, _selectionEndOffset);
                if (minOffset != -1 && maxOffset != -1 && minOffset != maxOffset)
                {
                    if (lineStartOffset < maxOffset && lineEndOffset > minOffset)
                    {
                        int selStartInLine = Math.Max((int)lineStartOffset, minOffset) - (int)lineStartOffset;
                        int selEndInLine = Math.Min((int)lineEndOffset, maxOffset) - (int)lineStartOffset;

                        int startCol = Math.Min(renderLen, selStartInLine);
                        int endCol = Math.Min(renderLen, selEndInLine);

                        float startX = (float)(gutterWidth + 10 + startCol * CharWidth - ScrollX);
                        float endX = (float)(gutterWidth + 10 + endCol * CharWidth - ScrollX);
                        if (selEndInLine > renderLen && i + 1 < lineCount)
                        {
                            endX += (float)CharWidth;
                        }

                        if (endX > startX)
                        {
                            FillRect(canvas, startX, yOffset, endX - startX, (float)LineHeight, new GPaint(new GRgba32(0x26, 0x4F, 0x78, 255)));
                        }
                    }
                }

                bool hasGhost = i == CaretLine && !string.IsNullOrEmpty(GhostText) && CaretAbsoluteOffset == GhostTextOffset;
                float textStartX = (float)(gutterWidth + 10 - ScrollX);

                float textY = yOffset + baselineOffset;

                if (renderLen > 0)
                {
                    ReadOnlySpan<char> span = lineSpan.Slice(0, renderLen);
                    LineState startState = i > 0 && (i - 1) < _lineStates.Count ? _lineStates[i - 1] : LineState.Normal;
                    string extension = Path.GetExtension(doc.FilePath ?? "");
                    var lexer = new DocumentLexer(span, extension, startState);

                    int currentPos = 0;
                    while (lexer.NextToken(out var token, out _))
                    {
                        if (token.Start > currentPos)
                        {
                            var gapSpan = span.Slice(currentPos, token.Start - currentPos);
                            float gapX = textStartX + (float)(currentPos * CharWidth);
                            canvas.DrawText(gapSpan, gapX, textY, font, DefaultTextPaint);
                        }

                        var tokenSpan = span.Slice(token.Start, token.Length);
                        float tokenX = textStartX + (float)(token.Start * CharWidth);
                        var tokenPaint = GetTokenPaint(token.Type);
                        canvas.DrawText(tokenSpan, tokenX, textY, font, tokenPaint);
                        currentPos = token.Start + token.Length;
                    }

                    if (currentPos < span.Length)
                    {
                        var tailSpan = span.Slice(currentPos, span.Length - currentPos);
                        float tailX = textStartX + (float)(currentPos * CharWidth);
                        canvas.DrawText(tailSpan, tailX, textY, font, DefaultTextPaint);
                    }
                }

                if (hasGhost)
                {
                    int caretColClamped = Math.Max(0, Math.Min(CaretCol, renderLen));
                    float ghostX = textStartX + (float)(caretColClamped * CharWidth);
                    canvas.DrawText(GhostText.AsSpan(), ghostX, textY, font, GhostTextPaint);
                }

                foreach (var diag in _diagnostics)
                {
                    if (diag.StartOffset < lineEndOffset && diag.EndOffset >= lineStartOffset)
                    {
                        int startCol = Math.Max(0, diag.StartOffset - (int)lineStartOffset);
                        int endCol = Math.Min(renderLen, diag.EndOffset - (int)lineStartOffset);
                        if (startCol < endCol)
                        {
                            float startX = (float)(gutterWidth + 10 + startCol * CharWidth - ScrollX);
                            float endX = (float)(gutterWidth + 10 + endCol * CharWidth - ScrollX);
                            float squiggleY = yOffset + (float)LineHeight - 2.0f;
                            var diagPaint = diag.Severity == 1
                                ? new GPaint(new GRgba32(255, 60, 60, 255), PaintStyle.Stroke, 1.0f)
                                : new GPaint(new GRgba32(255, 200, 0, 255), PaintStyle.Stroke, 1.0f);
                            var sqPath = new VectorPath();
                            float sx = startX;
                            bool up = true;
                            sqPath.MoveTo(sx, squiggleY + 1.5f);
                            while (sx < endX)
                            {
                                sx = Math.Min(sx + 2.0f, endX);
                                sqPath.LineTo(sx, squiggleY + (up ? -1.5f : 1.5f));
                                up = !up;
                            }
                            canvas.DrawPath(sqPath, diagPaint);
                        }
                    }
                }
                }
                finally
                {
                    if (rented != null)
                    {
                        ArrayPool<char>.Shared.Return(rented);
                    }
                }
            }

            if (_caretVisible)
            {
                int caretVisibleIndex = GetVisualLineIndexSafe(CaretLine);
                if (caretVisibleIndex >= startVisibleIndex && caretVisibleIndex <= endVisibleIndex)
                {
                    float caretX = (float)(gutterWidth + 10 + (CaretCol * CharWidth) - ScrollX);
                    float caretY = (float)((caretVisibleIndex * LineHeight) - ScrollY);
                    if (_vimEnabled && _vimMode == VimMode.Normal)
                    {
                        FillRect(canvas, caretX, caretY + 2, (float)CharWidth, (float)(LineHeight - 4), new GPaint(new GRgba32(211, 211, 211, 120)));
                    }
                    else
                    {
                        DrawLine(canvas, caretX, caretY + 2, caretX, caretY + (float)LineHeight - 2, new GPaint(new GRgba32(211, 211, 211, 255), PaintStyle.Stroke, (float)CaretThickness));
                    }
                }

                foreach (var extra in _extraCarets)
                {
                    int extraVisibleIndex = GetVisualLineIndexSafe(extra.Line);
                    if (extraVisibleIndex >= startVisibleIndex && extraVisibleIndex <= endVisibleIndex)
                    {
                        float caretX = (float)(gutterWidth + 10 + (extra.Col * CharWidth) - ScrollX);
                        float caretY = (float)((extraVisibleIndex * LineHeight) - ScrollY);
                        if (_vimEnabled && _vimMode == VimMode.Normal)
                        {
                            FillRect(canvas, caretX, caretY + 2, (float)CharWidth, (float)(LineHeight - 4), new GPaint(new GRgba32(211, 211, 211, 120)));
                        }
                        else
                        {
                            DrawLine(canvas, caretX, caretY + 2, caretX, caretY + (float)LineHeight - 2, new GPaint(new GRgba32(211, 211, 211, 255), PaintStyle.Stroke, (float)CaretThickness));
                        }
                    }
                }
            }

            if (_isGutterVisible)
            {
                FillRect(canvas, 0, 0, gutterWidth, height, new GPaint(new GRgba32(30, 30, 30, 255)));
                DrawLine(canvas, gutterWidth, 0, gutterWidth, height, new GPaint(new GRgba32(50, 50, 50, 255), PaintStyle.Stroke, 1.0f));

                Span<char> numSpan = stackalloc char[16];
                var bpPaint = new GPaint(new GRgba32(229, 20, 0, 255));
                var debugArrowPaint = new GPaint(new GRgba32(255, 215, 0, 255));
                var foldPaint = new GPaint(new GRgba32(0x85, 0x85, 0x85, 255), PaintStyle.Stroke, 1.2f);
                for (int v = startVisibleIndex; v <= endVisibleIndex; v++)
                {
                    int docLineIdx = (_visibleLines.Count > 0 && v < _visibleLines.Count) ? _visibleLines[v] : v;
                    if (docLineIdx < 0 || docLineIdx >= doc.GetLineCount()) continue;
                    int lineNum = docLineIdx + 1;
                    float rowTop = (float)((v * LineHeight) - ScrollY);

                    if (_gitLineChanges.TryGetValue(lineNum, out var gitStatus))
                    {
                        var gitPaint = gitStatus switch
                        {
                            GitLineChangeType.Added => new GPaint(new GRgba32(0x23, 0xD1, 0x60, 255)),
                            GitLineChangeType.Modified => new GPaint(new GRgba32(0x20, 0x9C, 0xEE, 255)),
                            GitLineChangeType.Deleted => new GPaint(new GRgba32(0xFF, 0x38, 0x60, 255)),
                            _ => default
                        };
                        if (gitStatus == GitLineChangeType.Deleted)
                        {
                            FillRect(canvas, 0, rowTop, 3, 3, gitPaint);
                        }
                        else if (gitPaint.Color.A > 0)
                        {
                            FillRect(canvas, 0, rowTop, 3, (float)LineHeight, gitPaint);
                        }
                    }

                    if (_breakpoints.Contains(lineNum))
                    {
                        var bpPath = new VectorPath();
                        bpPath.AddCircle(10f, rowTop + (float)(LineHeight * 0.5), 4.5f);
                        canvas.FillPath(bpPath, bpPaint);
                    }

                    if (DebugActiveLine == lineNum)
                    {
                        var arrowPath = new VectorPath();
                        arrowPath.MoveTo(4f, rowTop + 4f);
                        arrowPath.LineTo(14f, rowTop + (float)(LineHeight * 0.5));
                        arrowPath.LineTo(4f, rowTop + (float)LineHeight - 4f);
                        arrowPath.Close();
                        canvas.FillPath(arrowPath, debugArrowPaint);
                    }

                    var range = _foldingRanges.FirstOrDefault(r => r.StartLine == docLineIdx);
                    if (range != null)
                    {
                        var foldPath = new VectorPath();
                        float cx = gutterWidth - 8f;
                        float cy = rowTop + (float)(LineHeight * 0.5);
                        if (range.IsFolded)
                        {
                            foldPath.MoveTo(cx - 2f, cy - 3.5f);
                            foldPath.LineTo(cx + 2f, cy);
                            foldPath.LineTo(cx - 2f, cy + 3.5f);
                        }
                        else
                        {
                            foldPath.MoveTo(cx - 3.5f, cy - 2f);
                            foldPath.LineTo(cx, cy + 2f);
                            foldPath.LineTo(cx + 3.5f, cy - 2f);
                        }
                        canvas.DrawPath(foldPath, foldPaint);
                    }

                    lineNum.TryFormat(numSpan, out int charsWritten);
                    float lineNumX = gutterWidth - 18 - (float)(charsWritten * CharWidth);
                    float lineNumY = rowTop + baselineOffset;
                    canvas.DrawText(numSpan.Slice(0, charsWritten), lineNumX, lineNumY, font, GutterNumberPaint);
                }
            }
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);

            if (UseGlacierRendering && Bounds.Width > 0 && Bounds.Height > 0)
            {
                int pxWidth = Math.Max(1, (int)Math.Ceiling(Bounds.Width));
                int pxHeight = Math.Max(1, (int)Math.Ceiling(Bounds.Height));

                if (_softwareBackbuffer == null || _softwareBackbuffer.PixelSize.Width != pxWidth || _softwareBackbuffer.PixelSize.Height != pxHeight)
                {
                    _softwareBackbuffer?.Dispose();
                    _softwareBackbuffer = new Avalonia.Media.Imaging.WriteableBitmap(
                        new PixelSize(pxWidth, pxHeight),
                        new Vector(96, 96),
                        PixelFormat.Rgba8888,
                        AlphaFormat.Premul);
                }

                unsafe
                {
                    using var locked = _softwareBackbuffer.Lock();
                    using var fb = new LinearFramebuffer((void*)locked.Address, pxWidth, pxHeight, locked.RowBytes);
                    using var canvas = new CpuGraphicsCanvas(fb);
                    RenderToGlacierCanvas(canvas, pxWidth, pxHeight);
                }

                context.DrawImage(_softwareBackbuffer, new Rect(0, 0, pxWidth, pxHeight), new Rect(0, 0, pxWidth, pxHeight));
                return;
            }

            context.FillRectangle(Brushes.Black, Bounds);

            var doc = Document;
            if (doc == null)
                return;

            double height = Bounds.Height;

            int lineCount = doc!.GetLineCount();
            if (lineCount <= 0)
                return;
            int visibleLineCount = _visibleLines.Count > 0 ? _visibleLines.Count : lineCount;
            if (visibleLineCount <= 0)
                return;
            double gutterWidth = GetGutterWidth();

            int startVisibleIndex = (int)(ScrollY / LineHeight);
            int endVisibleIndex = (int)((ScrollY + height) / LineHeight) + 1;

            startVisibleIndex = Math.Max(0, Math.Min(startVisibleIndex, visibleLineCount - 1));
            endVisibleIndex = Math.Max(0, Math.Min(endVisibleIndex, visibleLineCount - 1));

            for (int v = startVisibleIndex; v <= endVisibleIndex; v++)
            {
                int i = (_visibleLines.Count > 0 && v < _visibleLines.Count) ? _visibleLines[v] : v;
                if (!TryGetLineRangeSafe(doc!, i, out long lineStartOffset, out long lineEndOffset))
                {
                    continue;
                }

                double yOffset = (v * LineHeight) - ScrollY;
                if (DebugActiveLine == i + 1)
                {
                    context.FillRectangle(new SolidColorBrush(Color.FromArgb(40, 255, 255, 0)), new Rect(gutterWidth, yOffset, Bounds.Width - gutterWidth, LineHeight));
                }

                char[]? rented = null;
                try
                {
                    var lineSpan = doc!.GetLine(i, out _, out rented);

                    int renderLen = lineSpan.Length;
                    if (renderLen > 0 && lineSpan[renderLen - 1] == '\n') renderLen--;
                    if (renderLen > 0 && lineSpan[renderLen - 1] == '\r') renderLen--;

                    if (_codeLensItems.TryGetValue(i + 1, out var lensText))
                {
                    int indentSpaces = 0;
                    while (indentSpaces < lineSpan.Length && char.IsWhiteSpace(lineSpan[indentSpaces]))
                    {
                        indentSpaces++;
                    }
                    double indentOffset = indentSpaces * CharWidth;

                    var formattedLens = new FormattedText(
                        lensText,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        _typeface,
                        10.0,
                        new SolidColorBrush(Color.Parse("#858585"))
                    );
                    context.DrawText(formattedLens, new Point(gutterWidth + 10 + indentOffset - ScrollX, yOffset - 12));
                }

                var lineHints = new List<(int Col, string Label)>();
                foreach (var hint in _inlayHints)
                {
                    var (hLine, hCol) = GetLineColFromOffset(hint.Offset);
                    if (hLine == i)
                    {
                        lineHints.Add((hCol, hint.Label));
                    }
                }

                foreach (var hint in lineHints)
                {
                    double hintX = gutterWidth + 10 + hint.Col * CharWidth - ScrollX;
                    var formattedHint = new FormattedText(
                        hint.Label,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        _typeface,
                        9.0,
                        new SolidColorBrush(Color.Parse("#519ABA"))
                    );

                    double badgeW = formattedHint.Width + 4;
                    double badgeH = 12;
                    context.FillRectangle(
                        new SolidColorBrush(Color.FromArgb(40, 81, 154, 186)),
                        new Rect(hintX, yOffset - 8, badgeW, badgeH),
                        2.0f
                    );
                    context.DrawText(formattedHint, new Point(hintX + 2, yOffset - 8));
                }

                for (int matchIdx = 0; matchIdx < _searchMatches.Count; matchIdx++)
                {
                    var match = _searchMatches[matchIdx];
                    if (lineStartOffset < match.End && lineEndOffset > match.Start)
                    {
                        int selStartInLine = Math.Max((int)lineStartOffset, match.Start) - (int)lineStartOffset;
                        int selEndInLine = Math.Min((int)lineEndOffset, match.End) - (int)lineStartOffset;

                        int startCol = Math.Min(renderLen, selStartInLine);
                        int endCol = Math.Min(renderLen, selEndInLine);

                        double startX = gutterWidth + 10 + startCol * CharWidth - ScrollX;
                        double endX = gutterWidth + 10 + endCol * CharWidth - ScrollX;

                        if (endX > startX)
                        {
                            double y = (v * LineHeight) - ScrollY;
                            bool isActive = matchIdx == _activeSearchMatchIndex;
                            IBrush highlightBrush = isActive
                                ? new SolidColorBrush(Color.FromArgb(120, 255, 215, 0))
                                : new SolidColorBrush(Color.FromArgb(60, 255, 165, 0));
                            context.FillRectangle(highlightBrush, new Rect(startX, y, endX - startX, LineHeight));
                        }
                    }
                }

                int minOffset = Math.Min(_selectionStartOffset, _selectionEndOffset);
                int maxOffset = Math.Max(_selectionStartOffset, _selectionEndOffset);
                if (minOffset != -1 && maxOffset != -1 && minOffset != maxOffset)
                {
                    if (lineStartOffset < maxOffset && lineEndOffset > minOffset)
                    {
                        int selStartInLine = Math.Max((int)lineStartOffset, minOffset) - (int)lineStartOffset;
                        int selEndInLine = Math.Min((int)lineEndOffset, maxOffset) - (int)lineStartOffset;

                        int startCol = Math.Min(renderLen, selStartInLine);
                        int endCol = Math.Min(renderLen, selEndInLine);

                        double startX = gutterWidth + 10 + startCol * CharWidth - ScrollX;
                        double endX = gutterWidth + 10 + endCol * CharWidth - ScrollX;

                        if (selEndInLine > renderLen && i + 1 < lineCount)
                        {
                            endX += CharWidth;
                        }

                        if (endX > startX)
                        {
                            double y = (v * LineHeight) - ScrollY;
                            context.FillRectangle(new SolidColorBrush(Color.Parse("#264F78")), new Rect(startX, y, endX - startX, LineHeight));
                        }
                    }
                }

                foreach (var remote in _remoteCursors.Values)
                {
                    int rMin = Math.Min(remote.SelectionStartOffset, remote.SelectionEndOffset);
                    int rMax = Math.Max(remote.SelectionStartOffset, remote.SelectionEndOffset);
                    if (rMin != -1 && rMax != -1 && rMin != rMax)
                    {
                        if (lineStartOffset < rMax && lineEndOffset > rMin)
                        {
                            int selStartInLine = Math.Max((int)lineStartOffset, rMin) - (int)lineStartOffset;
                            int selEndInLine = Math.Min((int)lineEndOffset, rMax) - (int)lineStartOffset;

                            int startCol = Math.Min(renderLen, selStartInLine);
                            int endCol = Math.Min(renderLen, selEndInLine);

                            double startX = gutterWidth + 10 + startCol * CharWidth - ScrollX;
                            double endX = gutterWidth + 10 + endCol * CharWidth - ScrollX;

                            if (selEndInLine > renderLen && i + 1 < lineCount)
                            {
                                endX += CharWidth;
                            }

                            if (endX > startX)
                            {
                                double y = (v * LineHeight) - ScrollY;
                                Color c = Color.TryParse(remote.ColorHex, out Color parsedRemoteColor) ? parsedRemoteColor : Color.FromRgb(0x22, 0xD3, 0xEE);
                                context.FillRectangle(new SolidColorBrush(Color.FromArgb(40, c.R, c.G, c.B)), new Rect(startX, y, endX - startX, LineHeight));
                            }
                        }
                    }
                }

                bool hasGhost = i == CaretLine && !string.IsNullOrEmpty(GhostText) && CaretAbsoluteOffset == GhostTextOffset;
                double textWidth = 0;
                if (renderLen > 0 || hasGhost)
                {
                    string textStr = renderLen > 0 ? lineSpan.Slice(0, renderLen).ToString() : "";
                    string renderText = textStr;
                    int ghostIndex = 0;
                    if (hasGhost)
                    {
                        int caretColClamped = Math.Max(0, Math.Min(CaretCol, textStr.Length));
                        renderText = textStr.Substring(0, caretColClamped) + GhostText + textStr.Substring(caretColClamped);
                        ghostIndex = caretColClamped;
                    }

                    var formatted = new FormattedText(
                        renderText,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        _typeface,
                        _fontSize,
                        Brushes.LightGray
                    );

                    if (renderLen > 0)
                    {
                        LineState startState = i > 0 && (i - 1) < _lineStates.Count ? _lineStates[i - 1] : LineState.Normal;
                        string extension = Path.GetExtension(doc.FilePath ?? "");
                        var lexer = new DocumentLexer(lineSpan.Slice(0, renderLen), extension, startState);
                        while (lexer.NextToken(out var token, out _))
                        {
                            var brush = GetTokenBrush(token.Type);
                            if (brush != null)
                            {
                                if (hasGhost && token.Start >= ghostIndex)
                                {
                                    formatted.SetForegroundBrush(brush, token.Start + GhostText!.Length, token.Length);
                                }
                                else
                                {
                                    formatted.SetForegroundBrush(brush, token.Start, token.Length);
                                }
                            }
                        }
                    }

                    if (hasGhost)
                    {
                        formatted.SetForegroundBrush(new SolidColorBrush(Color.Parse("#707070")), ghostIndex, GhostText!.Length);
                    }

                    textWidth = formatted.Width;
                    context.DrawText(formatted, new Point(gutterWidth + 10 - ScrollX, yOffset));
                }

                long lineStart = lineStartOffset;
                long lineEnd = lineEndOffset;

                var lineDiags = new List<DiagnosticItem>();
                foreach (var diag in _diagnostics)
                {
                    if (diag.StartOffset < lineEnd && diag.EndOffset >= lineStart)
                    {
                        lineDiags.Add(diag);
                    }
                }

                double diagWidth = 0;
                bool hasDiagnostics = lineDiags.Count > 0;
                if (hasDiagnostics)
                {
                    byte highestSeverity = 4;
                    var messages = new List<string>();
                    foreach (var diag in lineDiags)
                    {
                        byte sev = diag.Severity == 0 ? (byte)4 : diag.Severity;
                        if (sev < highestSeverity)
                        {
                            highestSeverity = sev;
                        }
                        if (!string.IsNullOrEmpty(diag.Message))
                        {
                            messages.Add(diag.Message);
                        }
                    }

                    string joinedMessage = string.Join(" • ", messages);
                    if (joinedMessage.Length > 150)
                    {
                        joinedMessage = joinedMessage.Substring(0, 147) + "...";
                    }

                    IBrush diagTextBrush;
                    IBrush diagBgBrush;
                    if (highestSeverity == 1)
                    {
                        diagTextBrush = new SolidColorBrush(Color.Parse("#FF5C5C"));
                        diagBgBrush = new SolidColorBrush(Color.FromArgb(20, 244, 71, 71));
                    }
                    else if (highestSeverity == 2)
                    {
                        diagTextBrush = new SolidColorBrush(Color.Parse("#FFC800"));
                        diagBgBrush = new SolidColorBrush(Color.FromArgb(20, 255, 200, 0));
                    }
                    else if (highestSeverity == 3)
                    {
                        diagTextBrush = new SolidColorBrush(Color.Parse("#519ABA"));
                        diagBgBrush = new SolidColorBrush(Color.FromArgb(15, 81, 154, 186));
                    }
                    else
                    {
                        diagTextBrush = new SolidColorBrush(Color.Parse("#858585"));
                        diagBgBrush = new SolidColorBrush(Color.FromArgb(15, 133, 133, 133));
                    }

                    var diagFormatted = new FormattedText(
                        joinedMessage,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        _typeface,
                        _fontSize - 2.0,
                        diagTextBrush
                    );

                    double diagX = gutterWidth + 10 + textWidth - ScrollX + 20;
                    diagWidth = diagFormatted.Width;

                    context.FillRectangle(
                        diagBgBrush,
                        new Rect(diagX, yOffset + 2, diagWidth + 8, LineHeight - 4),
                        2.0f
                    );
                    context.DrawText(diagFormatted, new Point(diagX + 4, yOffset + 1.0));
                }

                if (i == CaretLine && !string.IsNullOrEmpty(ActiveLineGitBlame))
                {
                    var blameFormatted = new FormattedText(
                        ActiveLineGitBlame,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        new Typeface(_typeface.FontFamily, FontStyle.Italic, FontWeight.Normal),
                        _fontSize - 2.0,
                        new SolidColorBrush(Color.Parse("#707070"))
                    );
                    double blameX = gutterWidth + 10 + textWidth - ScrollX + 20;
                    if (hasDiagnostics)
                    {
                        blameX += diagWidth + 15;
                    }
                    context.DrawText(blameFormatted, new Point(blameX, yOffset + 1.0));
                }

                foreach (var diag in lineDiags)
                {
                    int startCol = Math.Max(0, diag.StartOffset - (int)lineStart);
                    int endCol = Math.Min(renderLen, diag.EndOffset - (int)lineStart);
                    if (startCol < endCol)
                    {
                        double startX = gutterWidth + 10 + startCol * CharWidth - ScrollX;
                        double endX = gutterWidth + 10 + endCol * CharWidth - ScrollX;
                        double y = (v * LineHeight) - ScrollY + LineHeight - 2;
                        IBrush brush = diag.Severity == 1 ? Brushes.Red : new SolidColorBrush(Color.Parse("#FFC800"));
                        DrawSquiggle(context, startX, endX, y, brush);
                    }
                }
                }
                finally
                {
                    if (rented != null)
                    {
                        ArrayPool<char>.Shared.Return(rented);
                    }
                }
            }

            if (_caretVisible)
            {
                var pen = new Pen(Brushes.LightGray, CaretThickness);
                var blockBrush = new SolidColorBrush(Color.FromArgb(120, 211, 211, 211));
                int caretVisibleIndex = GetVisualLineIndexSafe(CaretLine);
                if (caretVisibleIndex >= startVisibleIndex && caretVisibleIndex <= endVisibleIndex)
                {
                    double caretX = gutterWidth + 10 + (CaretCol * CharWidth) - ScrollX;
                    double caretY = (caretVisibleIndex * LineHeight) - ScrollY;
                    if (_vimEnabled && _vimMode == VimMode.Normal)
                    {
                        context.FillRectangle(blockBrush, new Rect(caretX, caretY + 2, CharWidth, LineHeight - 4));
                    }
                    else
                    {
                        context.DrawLine(pen, new Point(caretX, caretY + 2), new Point(caretX, caretY + LineHeight - 2));
                    }
                }
                foreach (var extra in _extraCarets)
                {
                    int extraVisibleIndex = GetVisualLineIndexSafe(extra.Line);
                    if (extraVisibleIndex >= startVisibleIndex && extraVisibleIndex <= endVisibleIndex)
                    {
                        double caretX = gutterWidth + 10 + (extra.Col * CharWidth) - ScrollX;
                        double caretY = (extraVisibleIndex * LineHeight) - ScrollY;
                        if (_vimEnabled && _vimMode == VimMode.Normal)
                        {
                            context.FillRectangle(blockBrush, new Rect(caretX, caretY + 2, CharWidth, LineHeight - 4));
                        }
                        else
                        {
                            context.DrawLine(pen, new Point(caretX, caretY + 2), new Point(caretX, caretY + LineHeight - 2));
                        }
                    }
                }
            }

            foreach (var remote in _remoteCursors.Values)
            {
                int remoteVisibleIndex = GetVisualLineIndexSafe(remote.Line);
                if (remoteVisibleIndex >= startVisibleIndex && remoteVisibleIndex <= endVisibleIndex)
                {
                    double caretX = gutterWidth + 10 + (remote.Character * CharWidth) - ScrollX;
                    double caretY = (remoteVisibleIndex * LineHeight) - ScrollY;

                    Color c = Color.TryParse(remote.ColorHex, out Color parsedRemoteColor) ? parsedRemoteColor : Color.FromRgb(0x22, 0xD3, 0xEE);
                    var brush = new SolidColorBrush(c);
                    var pen = new Pen(brush, 2.0);

                    context.DrawLine(pen, new Point(caretX, caretY + 2), new Point(caretX, caretY + LineHeight - 2));

                    if (!string.IsNullOrEmpty(remote.Username))
                    {
                        var formattedName = new FormattedText(
                            remote.Username,
                            CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight,
                            _typeface,
                            8.0,
                            Brushes.Black
                        );

                        double badgeW = formattedName.Width + 6;
                        double badgeH = 12;
                        double badgeX = caretX;
                        double badgeY = caretY - 10;

                        context.FillRectangle(brush, new Rect(badgeX, badgeY, badgeW, badgeH), 2.0f);
                        context.DrawText(formattedName, new Point(badgeX + 3, badgeY + 1));
                    }
                }
            }

            if (gutterWidth > 0)
            {
                context.FillRectangle(new SolidColorBrush(Color.Parse("#1A1A1A")), new Rect(0, 0, gutterWidth, Bounds.Height));
                context.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#2D2D2D")), 1.0), new Point(gutterWidth, 0), new Point(gutterWidth, Bounds.Height));

                for (int v = startVisibleIndex; v <= endVisibleIndex; v++)
                {
                    int i = (_visibleLines.Count > 0 && v < _visibleLines.Count) ? _visibleLines[v] : v;
                    if (i < 0 || i >= doc!.GetLineCount()) continue;
                    double yOffset = (v * LineHeight) - ScrollY;

                    if (_gitLineChanges.TryGetValue(i + 1, out var gitStatus))
                    {
                        IBrush gitBrush = gitStatus switch
                        {
                            GitLineChangeType.Added => new SolidColorBrush(Color.Parse("#23D160")),
                            GitLineChangeType.Modified => new SolidColorBrush(Color.Parse("#209CEE")),
                            GitLineChangeType.Deleted => new SolidColorBrush(Color.Parse("#FF3860")),
                            _ => Brushes.Transparent
                        };

                        if (gitStatus == GitLineChangeType.Deleted)
                        {
                            context.FillRectangle(gitBrush, new Rect(0, yOffset, 3, 3));
                        }
                        else
                        {
                            context.FillRectangle(gitBrush, new Rect(0, yOffset, 3, LineHeight));
                        }
                    }

                    if (_lineCoverage.TryGetValue(i + 1, out var isCovered))
                    {
                        IBrush covBrush = isCovered ? new SolidColorBrush(Color.Parse("#23D160")) : new SolidColorBrush(Color.Parse("#FF3860"));
                        context.FillRectangle(covBrush, new Rect(gutterWidth - 2, yOffset, 2, LineHeight));
                    }

                    if (_breakpoints.Contains(i + 1))
                    {
                        context.DrawGeometry(Brushes.Red, null, new EllipseGeometry(new Rect(5, yOffset + (LineHeight - 10) / 2.0, 10, 10)));
                    }

                    if (DebugActiveLine == i + 1)
                    {
                        var pg = new PathGeometry();
                        var fig = new PathFigure { StartPoint = new Point(4, yOffset + 4), IsClosed = true };
                        fig.Segments ??= new PathSegments();
                        fig.Segments.Add(new LineSegment { Point = new Point(14, yOffset + LineHeight / 2.0) });
                        fig.Segments.Add(new LineSegment { Point = new Point(4, yOffset + LineHeight - 4) });
                        pg.Figures ??= new PathFigures();
                        pg.Figures.Add(fig);
                        context.DrawGeometry(Brushes.Yellow, null, pg);
                    }

                    var range = _foldingRanges.FirstOrDefault(r => r.StartLine == i);
                    if (range != null)
                    {
                        string toggleStr = range.IsFolded ? "▸" : "▾";
                        var formattedToggle = new FormattedText(
                            toggleStr,
                            CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight,
                            _typeface,
                            _fontSize - 1.0,
                            new SolidColorBrush(Color.Parse("#858585"))
                        );
                        context.DrawText(formattedToggle, new Point(gutterWidth - 12.0, yOffset + 1));
                    }

                    string lineNumStr = (i + 1).ToString();
                    var formattedNum = new FormattedText(
                        lineNumStr,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        _typeface,
                        _fontSize - 1.0,
                        new SolidColorBrush(Color.Parse("#858585"))
                    );
                    double xOffset = gutterWidth - 18.0 - formattedNum.Width;
                    context.DrawText(formattedNum, new Point(xOffset, yOffset + 1));
                }
            }
        }

        internal static bool TryGetLineRangeSafe(IDocumentView doc, int lineIndex, out long lineStart, out long lineEnd)
        {
            lineStart = 0;
            lineEnd = 0;
            if (lineIndex < 0)
            {
                return false;
            }

            try
            {
                int currentCount = doc.GetLineCount();
                if (lineIndex >= currentCount)
                {
                    return false;
                }

                lineStart = doc.GetLineStart(lineIndex);
                lineEnd = (lineIndex + 1 < doc.GetLineCount()) ? doc.GetLineStart(lineIndex + 1) : doc.Length;
                if (lineEnd < lineStart)
                {
                    lineEnd = lineStart;
                }
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                // Document line count can shrink concurrently on EngineHost.Worker before folding/visible lines refresh.
                return false;
            }
        }

        private void DrawSquiggle(DrawingContext context, double startX, double endX, double y, IBrush brush)
        {
            var pen = new Pen(brush, 1.0);
            double x = startX;
            bool up = true;
            while (x < endX)
            {
                double nextX = Math.Min(x + 2.0, endX);
                double nextY = y + (up ? -1.5 : 1.5);
                context.DrawLine(pen, new Point(x, y + (up ? 1.5 : -1.5)), new Point(nextX, nextY));
                x = nextX;
                up = !up;
            }
        }
    }
}
