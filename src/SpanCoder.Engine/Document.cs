using System;
using System.Buffers;
using SpanCoder.Contracts;

namespace SpanCoder.Engine
{
    public class Document : IDocumentView, IDisposable
    {
        private readonly object _syncRoot = new();

        public int Id { get; }
        public string FilePath { get; set; }
        public PieceTable PieceTable { get; private set; }
        public LineIndex LineIndex { get; private set; }

        public int Length
        {
            get
            {
                lock (_syncRoot)
                {
                    return PieceTable?.Length ?? 0;
                }
            }
        }

        public Document(int id, ReadOnlyMemory<char> initialText, string filePath = "")
        {
            Id = id;
            FilePath = filePath;
            PieceTable = new PieceTable(initialText);
            LineIndex = new LineIndex();
            LineIndex.Initialize(initialText.Span);
        }

        public void Insert(int offset, ReadOnlySpan<char> text)
        {
            lock (_syncRoot)
            {
                if (PieceTable == null || LineIndex == null)
                    return;

                if (offset < 0 || offset > PieceTable.Length)
                    throw new ArgumentOutOfRangeException(nameof(offset));

                // Must update line index BEFORE piece table is modified so the offset calculations are relative to current offsets
                LineIndex.Insert(offset, text.Length, text);
                PieceTable.Insert(offset, text);
            }
        }

        public void Delete(int offset, int length)
        {
            lock (_syncRoot)
            {
                if (PieceTable == null || LineIndex == null)
                    return;

                if (offset < 0 || length < 0 || offset + length > PieceTable.Length)
                    throw new ArgumentOutOfRangeException(nameof(offset));

                // Must update line index BEFORE piece table is modified so the offsets are mapped correctly
                LineIndex.Delete(offset, length);
                PieceTable.Delete(offset, length);
            }
        }

        public int GetLineCount()
        {
            lock (_syncRoot)
            {
                return LineIndex?.Count ?? 0;
            }
        }

        public long GetLineStart(int lineIndex)
        {
            lock (_syncRoot)
            {
                if (LineIndex == null) return 0;
                if (lineIndex < 0 || lineIndex >= LineIndex.Count)
                    throw new ArgumentOutOfRangeException(nameof(lineIndex));
                return LineIndex.GetLineStart(lineIndex);
            }
        }

        public ReadOnlySpan<char> GetLine(int lineIndex, out bool isContiguous, out char[]? rentedBuffer)
        {
            lock (_syncRoot)
            {
                if (LineIndex == null || PieceTable == null || lineIndex < 0 || lineIndex >= LineIndex.Count)
                {
                    isContiguous = true;
                    rentedBuffer = null;
                    return ReadOnlySpan<char>.Empty;
                }

                long start = LineIndex.GetLineStart(lineIndex);
                long end = (lineIndex + 1 < LineIndex.Count) ? LineIndex.GetLineStart(lineIndex + 1) : PieceTable.Length;
                int length = (int)(end - start);

                if (length <= 0)
                {
                    isContiguous = true;
                    rentedBuffer = null;
                    return ReadOnlySpan<char>.Empty;
                }

                var span = PieceTable.GetImmutableOriginalSpan((int)start, length, out bool isImmutableOriginal);
                if (isImmutableOriginal)
                {
                    isContiguous = true;
                    rentedBuffer = null;
                    return span;
                }

                // Copy under lock to avoid returning a span backed by mutable _addedText
                isContiguous = false;
                rentedBuffer = ArrayPool<char>.Shared.Rent(length);
                PieceTable.GetText((int)start, length, rentedBuffer.AsSpan(0, length));
                return rentedBuffer.AsSpan(0, length);
            }
        }

        public string GetTextRange(int offset, int length)
        {
            lock (_syncRoot)
            {
                if (PieceTable == null || length <= 0) return "";
                int totalLen = PieceTable.Length;
                int clampedOffset = Math.Clamp(offset, 0, totalLen);
                int clampedLength = Math.Clamp(length, 0, totalLen - clampedOffset);
                if (clampedLength <= 0) return "";

                char[] buffer = new char[clampedLength];
                PieceTable.GetText(clampedOffset, clampedLength, buffer);
                return new string(buffer);
            }
        }

        public string GetFullText()
        {
            lock (_syncRoot)
            {
                if (PieceTable == null) return "";
                int len = PieceTable.Length;
                if (len <= 0) return "";

                char[] rented = ArrayPool<char>.Shared.Rent(len);
                try
                {
                    PieceTable.GetText(0, len, rented.AsSpan(0, len));
                    return new string(rented, 0, len);
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(rented);
                }
            }
        }

        public char[] RentFullText(out int length)
        {
            lock (_syncRoot)
            {
                if (PieceTable == null)
                {
                    length = 0;
                    return ArrayPool<char>.Shared.Rent(1);
                }

                length = PieceTable.Length;
                char[] rented = ArrayPool<char>.Shared.Rent(Math.Max(1, length));
                if (length > 0)
                {
                    PieceTable.GetText(0, length, rented.AsSpan(0, length));
                }
                return rented;
            }
        }

        public (int Line, int Character) GetLineAndColumnFromOffset(int offset)
        {
            lock (_syncRoot)
            {
                if (PieceTable == null || LineIndex == null || LineIndex.Count <= 0)
                    return (0, 0);

                int clamped = Math.Clamp(offset, 0, PieceTable.Length);
                int line = Math.Clamp(LineIndex.GetLineIndexFromOffset(clamped), 0, LineIndex.Count - 1);
                long lineStart = LineIndex.GetLineStart(line);
                return (line, (int)(clamped - lineStart));
            }
        }

        public void Dispose()
        {
            lock (_syncRoot)
            {
                PieceTable?.Dispose();
                PieceTable = null!;
                LineIndex = null!;
            }
        }
    }
}
