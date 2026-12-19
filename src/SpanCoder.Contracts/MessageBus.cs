using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SpanCoder.Contracts
{
    public static class MessageTypes
    {
        public const byte InsertText = 1;
        public const byte DeleteText = 2;
        public const byte LoadFile = 3;
        public const byte DocumentChanged = 4;
        public const byte CommandRequest = 5;
        public const byte DiagnosticsReport = 6;
        public const byte AutocompleteRequest = 7;
        public const byte AutocompleteResponse = 8;
        public const byte HoverRequest = 9;
        public const byte HoverResponse = 10;
        public const byte RegisterExtension = 11;
        public const byte ExecuteExtensionCommand = 12;
        public const byte UpdateExtensionPanel = 13;
        public const byte GotoDefinitionRequest = 14;
        public const byte GotoDefinitionResponse = 15;
        public const byte FindReferencesRequest = 16;
        public const byte FindReferencesResponse = 17;
        public const byte RenameRequest = 18;
        public const byte RenameResponse = 19;
        public const byte DocumentSymbolsRequest = 20;
        public const byte DocumentSymbolsResponse = 21;
        public const byte DebugStartRequest = 22;
        public const byte DebugStopRequest = 23;
        public const byte DebugStepOverRequest = 24;
        public const byte DebugStepIntoRequest = 25;
        public const byte DebugStepOutRequest = 26;
        public const byte DebugContinueRequest = 27;
        public const byte DebugSetBreakpointsRequest = 28;
        public const byte DebugStoppedEvent = 29;
        public const byte DebugStateReport = 30;
        public const byte AiChatRequest = 31;
        public const byte AiChatResponse = 32;
        public const byte AiToolExecutionEvent = 33;
        public const byte AiStopCommand = 34;
        public const byte FoldingRangeRequest = 35;
        public const byte FoldingRangeResponse = 36;
        public const byte BatchEditRequest = 37;
        public const byte BatchEditResponse = 38;
        public const byte SaveFile = 39;
        public const byte SaveFileResponse = 40;
        public const byte UpdateExtensionStatusBarItem = 41;
        public const byte ExtensionSettingChanged = 42;
        public const byte FormatDocumentRequest = 43;
        public const byte FormatDocumentResponse = 44;
        public const byte ExecuteExtensionCommandWithContext = 45;
        public const byte AiToolApproval = 46;
        public const byte AuthHandshake = 47;
        public const byte LoadFileResponse = 48;
        public const byte CloseDocument = 49;
        public const byte EngineError = 50;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct MessageHeader
    {
        public byte Type;
        public int Length; // Total length of message including header
        public int DocumentId;
        public int Offset;
    }

    public struct DiagnosticItem
    {
        public int StartOffset;
        public int EndOffset;
        public byte Severity; // 1 = Error, 2 = Warning, 3 = Info, 4 = Hint
        public string Message;
    }

    public struct AutocompleteItem
    {
        public string Label;
        public string Detail;
    }

    public struct ReferenceItem
    {
        public string FilePath;
        public int Line;
        public int Character;
    }

    public struct DocumentSymbolItem
    {
        public string Name;
        public string Detail;
        public int Line;
        public int Character;
    }

    public struct InlayHintItem
    {
        public int Offset;
        public string Label;
        public string Tooltip;

        public InlayHintItem(int offset, string label, string tooltip = "")
        {
            Offset = offset;
            Label = label;
            Tooltip = tooltip;
        }
    }

    public struct FoldingRangeItem
    {
        public int StartLine;
        public int EndLine;
    }

    public struct TextEdit
    {
        public int Offset;
        public int DeleteLength;
        public string Text;
    }

    public static class BinaryMessageSerializer
    {
        public static readonly int HeaderSize = Marshal.SizeOf<MessageHeader>();

        public static int WriteHeader(Span<byte> buffer, byte type, int totalLength, int documentId, int offset)
        {
            if (buffer.Length < HeaderSize)
                throw new ArgumentException("Buffer too small for header", nameof(buffer));

            var header = new MessageHeader
            {
                Type = type,
                Length = totalLength,
                DocumentId = documentId,
                Offset = offset
            };

            MemoryMarshal.Write(buffer, in header);
            return HeaderSize;
        }

        public static bool TryParseHeader(ReadOnlySpan<byte> buffer, out MessageHeader header)
        {
            if (buffer.Length < HeaderSize)
            {
                header = default;
                return false;
            }

            header = MemoryMarshal.Read<MessageHeader>(buffer.Slice(0, HeaderSize));
            return true;
        }

        private static int ValidateFrame(ReadOnlySpan<byte> messageBuffer, out MessageHeader header)
        {
            if (messageBuffer.Length < HeaderSize)
                throw new InvalidDataException($"Message buffer too small for header ({messageBuffer.Length} < {HeaderSize}).");

            header = MemoryMarshal.Read<MessageHeader>(messageBuffer.Slice(0, HeaderSize));
            if (header.Length < HeaderSize || header.Length > messageBuffer.Length)
                throw new InvalidDataException($"Invalid frame length {header.Length} for buffer of {messageBuffer.Length} bytes.");

            return header.Length;
        }

        private static int ReadInt32Checked(ReadOnlySpan<byte> buffer, scoped ref int offset, int frameEnd)
        {
            if (offset < 0 || frameEnd - offset < sizeof(int))
                throw new InvalidDataException($"Truncated Int32 field at offset {offset} (frame end {frameEnd}).");

            int value = MemoryMarshal.Read<int>(buffer.Slice(offset, sizeof(int)));
            offset += sizeof(int);
            return value;
        }

        private static byte ReadByteChecked(ReadOnlySpan<byte> buffer, scoped ref int offset, int frameEnd)
        {
            if (offset < 0 || frameEnd - offset < sizeof(byte))
                throw new InvalidDataException($"Truncated Byte field at offset {offset} (frame end {frameEnd}).");

            byte value = buffer[offset];
            offset += sizeof(byte);
            return value;
        }

        private static ReadOnlySpan<char> ReadCharSliceChecked(ReadOnlySpan<byte> buffer, scoped ref int offset, int charCount, int frameEnd)
        {
            if (charCount < 0)
                throw new InvalidDataException($"Negative char length {charCount} at offset {offset}.");

            long byteCount = (long)charCount * sizeof(char);
            if (offset < 0 || byteCount > frameEnd - offset)
                throw new InvalidDataException($"Truncated char payload of {charCount} chars ({byteCount} bytes) at offset {offset} (frame end {frameEnd}).");

            if (charCount == 0)
                return ReadOnlySpan<char>.Empty;

            int bytesInt = (int)byteCount;
            ReadOnlySpan<byte> slice = buffer.Slice(offset, bytesInt);
            offset += bytesInt;
            return MemoryMarshal.Cast<byte, char>(slice);
        }

        private static ReadOnlySpan<byte> ReadByteSliceChecked(ReadOnlySpan<byte> buffer, scoped ref int offset, int byteCount, int frameEnd)
        {
            if (byteCount < 0 || offset < 0 || byteCount > frameEnd - offset)
                throw new InvalidDataException($"Invalid byte payload length {byteCount} at offset {offset} (frame end {frameEnd}).");

            if (byteCount == 0)
                return ReadOnlySpan<byte>.Empty;

            ReadOnlySpan<byte> slice = buffer.Slice(offset, byteCount);
            offset += byteCount;
            return slice;
        }

        private static void ValidateItemCount(int count, int minItemBytes, int offset, int frameEnd)
        {
            if (count < 0)
                throw new InvalidDataException($"Negative item count {count} at offset {offset}.");

            long minTotalBytes = (long)count * minItemBytes;
            if (minTotalBytes > frameEnd - offset)
                throw new InvalidDataException($"Item count {count} exceeds remaining frame bytes {frameEnd - offset}.");
        }

        public static int WriteAuthHandshake(Span<byte> buffer, ReadOnlySpan<char> token)
        {
            int tokenBytesCount = token.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + tokenBytesCount;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.AuthHandshake, totalLength, 0, 0);
            int tokenLen = token.Length;
            MemoryMarshal.Write(buffer.Slice(HeaderSize, sizeof(int)), in tokenLen);
            if (tokenLen > 0)
            {
                MemoryMarshal.AsBytes(token).CopyTo(buffer.Slice(HeaderSize + sizeof(int)));
            }
            return totalLength;
        }

        public static string ParseAuthHandshake(ReadOnlySpan<byte> messageBuffer)
        {
            int frameEnd = ValidateFrame(messageBuffer, out _);
            int readOffset = HeaderSize;
            int tokenLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            return new string(ReadCharSliceChecked(messageBuffer, ref readOffset, tokenLen, frameEnd));
        }

        public static int WriteInsertText(Span<byte> buffer, int documentId, int offset, ReadOnlySpan<char> text)
        {
            int textBytesCount = text.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + textBytesCount;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.InsertText, totalLength, documentId, offset);
            
            int textLenBytes = text.Length;
            MemoryMarshal.Write(buffer.Slice(HeaderSize, sizeof(int)), in textLenBytes);

            ReadOnlySpan<byte> textSpanBytes = MemoryMarshal.AsBytes(text);
            textSpanBytes.CopyTo(buffer.Slice(HeaderSize + sizeof(int)));

            return totalLength;
        }

        public static ReadOnlySpan<char> ParseInsertText(ReadOnlySpan<byte> messageBuffer, out int documentId, out int offset)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;
            offset = header.Offset;

            int readOffset = HeaderSize;
            int textLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            return ReadCharSliceChecked(messageBuffer, ref readOffset, textLen, frameEnd);
        }

        public static int WriteDeleteText(Span<byte> buffer, int documentId, int offset, int length)
        {
            int totalLength = HeaderSize + sizeof(int);

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DeleteText, totalLength, documentId, offset);
            MemoryMarshal.Write(buffer.Slice(HeaderSize, sizeof(int)), in length);

            return totalLength;
        }

        public static int ParseDeleteText(ReadOnlySpan<byte> messageBuffer, out int documentId, out int offset)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;
            offset = header.Offset;

            int readOffset = HeaderSize;
            return ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
        }

        public static int WriteLoadFile(Span<byte> buffer, ReadOnlySpan<char> filePath)
        {
            int pathBytesCount = filePath.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + pathBytesCount;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.LoadFile, totalLength, 0, 0);
            
            int pathLen = filePath.Length;
            MemoryMarshal.Write(buffer.Slice(HeaderSize, sizeof(int)), in pathLen);

            ReadOnlySpan<byte> pathSpanBytes = MemoryMarshal.AsBytes(filePath);
            pathSpanBytes.CopyTo(buffer.Slice(HeaderSize + sizeof(int)));

            return totalLength;
        }

        public static ReadOnlySpan<char> ParseLoadFile(ReadOnlySpan<byte> messageBuffer)
        {
            int frameEnd = ValidateFrame(messageBuffer, out _);
            int readOffset = HeaderSize;
            int pathLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            return ReadCharSliceChecked(messageBuffer, ref readOffset, pathLen, frameEnd);
        }

        public static int WriteLoadFileResponse(Span<byte> buffer, int documentId, ReadOnlySpan<char> text)
        {
            int textBytesCount = text.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + textBytesCount;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.LoadFileResponse, totalLength, documentId, 0);

            int textLen = text.Length;
            MemoryMarshal.Write(buffer.Slice(HeaderSize, sizeof(int)), in textLen);

            if (textBytesCount > 0)
            {
                ReadOnlySpan<byte> textSpanBytes = MemoryMarshal.AsBytes(text);
                textSpanBytes.CopyTo(buffer.Slice(HeaderSize + sizeof(int)));
            }

            return totalLength;
        }

        public static ReadOnlySpan<char> ParseLoadFileResponse(ReadOnlySpan<byte> messageBuffer, out int documentId)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;

            int readOffset = HeaderSize;
            int textLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            return ReadCharSliceChecked(messageBuffer, ref readOffset, textLen, frameEnd);
        }

        public static int WriteCloseDocument(Span<byte> buffer, int documentId)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.CloseDocument, totalLength, documentId, 0);
            return totalLength;
        }

        public static int ParseCloseDocument(ReadOnlySpan<byte> messageBuffer, out int documentId)
        {
            ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;
            return documentId;
        }

        public static int WriteDocumentChanged(Span<byte> buffer, int documentId, int offset, int addedLength, int deletedLength, ReadOnlySpan<char> insertedText)
        {
            int textBytesCount = insertedText.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + sizeof(int) + textBytesCount;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DocumentChanged, totalLength, documentId, offset);
            MemoryMarshal.Write(buffer.Slice(HeaderSize, sizeof(int)), in addedLength);
            MemoryMarshal.Write(buffer.Slice(HeaderSize + sizeof(int), sizeof(int)), in deletedLength);

            if (textBytesCount > 0)
            {
                ReadOnlySpan<byte> textSpanBytes = MemoryMarshal.AsBytes(insertedText);
                textSpanBytes.CopyTo(buffer.Slice(HeaderSize + sizeof(int) + sizeof(int)));
            }

            return totalLength;
        }

        public static ReadOnlySpan<char> ParseDocumentChanged(ReadOnlySpan<byte> messageBuffer, out int documentId, out int offset, out int addedLength, out int deletedLength)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;
            offset = header.Offset;

            int readOffset = HeaderSize;
            addedLength = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            deletedLength = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            if (addedLength < 0 || deletedLength < 0)
                throw new InvalidDataException($"Negative DocumentChanged lengths: added={addedLength}, deleted={deletedLength}.");

            return ReadCharSliceChecked(messageBuffer, ref readOffset, addedLength, frameEnd);
        }

        public static int WriteCommandRequest(Span<byte> buffer, ReadOnlySpan<char> commandId)
        {
            int cmdBytesCount = commandId.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + cmdBytesCount;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.CommandRequest, totalLength, 0, 0);

            int cmdLen = commandId.Length;
            MemoryMarshal.Write(buffer.Slice(HeaderSize, sizeof(int)), in cmdLen);

            ReadOnlySpan<byte> cmdSpanBytes = MemoryMarshal.AsBytes(commandId);
            cmdSpanBytes.CopyTo(buffer.Slice(HeaderSize + sizeof(int)));

            return totalLength;
        }

        public static ReadOnlySpan<char> ParseCommandRequest(ReadOnlySpan<byte> messageBuffer)
        {
            int frameEnd = ValidateFrame(messageBuffer, out _);
            int readOffset = HeaderSize;
            int cmdLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            return ReadCharSliceChecked(messageBuffer, ref readOffset, cmdLen, frameEnd);
        }

        public static int WriteDiagnosticsReport(Span<byte> buffer, int documentId, ReadOnlySpan<DiagnosticItem> items)
        {
            int bodyLength = sizeof(int);
            for (int i = 0; i < items.Length; i++)
            {
                bodyLength += sizeof(int) * 2 + sizeof(byte) + sizeof(int) + items[i].Message.Length * sizeof(char);
            }
            int totalLength = HeaderSize + bodyLength;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DiagnosticsReport, totalLength, documentId, 0);
            int writeOffset = HeaderSize;

            int count = items.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in count);
            writeOffset += sizeof(int);

            for (int i = 0; i < count; i++)
            {
                int start = items[i].StartOffset;
                int end = items[i].EndOffset;
                byte severity = items[i].Severity;
                int msgLen = items[i].Message.Length;

                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in start);
                writeOffset += sizeof(int);

                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in end);
                writeOffset += sizeof(int);

                buffer[writeOffset] = severity;
                writeOffset += sizeof(byte);

                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in msgLen);
                writeOffset += sizeof(int);

                if (msgLen > 0)
                {
                    ReadOnlySpan<byte> msgBytes = MemoryMarshal.AsBytes(items[i].Message.AsSpan());
                    msgBytes.CopyTo(buffer.Slice(writeOffset));
                    writeOffset += msgLen * sizeof(char);
                }
            }

            return totalLength;
        }

        public static System.Collections.Generic.List<DiagnosticItem> ParseDiagnosticsReport(ReadOnlySpan<byte> messageBuffer, out int documentId)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;

            int readOffset = HeaderSize;
            int count = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            ValidateItemCount(count, sizeof(int) * 3 + sizeof(byte), readOffset, frameEnd);

            var items = new System.Collections.Generic.List<DiagnosticItem>(count);
            for (int i = 0; i < count; i++)
            {
                int start = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                int end = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                byte severity = ReadByteChecked(messageBuffer, ref readOffset, frameEnd);
                int msgLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                string message = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, msgLen, frameEnd));

                items.Add(new DiagnosticItem
                {
                    StartOffset = start,
                    EndOffset = end,
                    Severity = severity,
                    Message = message
                });
            }

            return items;
        }

        public static int WriteAutocompleteRequest(Span<byte> buffer, int documentId, int offset)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.AutocompleteRequest, totalLength, documentId, offset);
            return totalLength;
        }

        public static int WriteAutocompleteResponse(Span<byte> buffer, int documentId, int offset, ReadOnlySpan<AutocompleteItem> items)
        {
            int bodyLength = sizeof(int);
            for (int i = 0; i < items.Length; i++)
            {
                bodyLength += sizeof(int) * 2 + (items[i].Label.Length + items[i].Detail.Length) * sizeof(char);
            }

            int totalLength = HeaderSize + bodyLength;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.AutocompleteResponse, totalLength, documentId, offset);
            int writeOffset = HeaderSize;

            int count = items.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in count);
            writeOffset += sizeof(int);

            for (int i = 0; i < count; i++)
            {
                int labelLen = items[i].Label.Length;
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in labelLen);
                writeOffset += sizeof(int);

                if (labelLen > 0)
                {
                    ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(items[i].Label.AsSpan());
                    bytes.CopyTo(buffer.Slice(writeOffset));
                    writeOffset += labelLen * sizeof(char);
                }

                int detailLen = items[i].Detail.Length;
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in detailLen);
                writeOffset += sizeof(int);

                if (detailLen > 0)
                {
                    ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(items[i].Detail.AsSpan());
                    bytes.CopyTo(buffer.Slice(writeOffset));
                    writeOffset += detailLen * sizeof(char);
                }
            }

            return totalLength;
        }

        public static System.Collections.Generic.List<AutocompleteItem> ParseAutocompleteResponse(ReadOnlySpan<byte> messageBuffer, out int documentId, out int offset)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;
            offset = header.Offset;

            int readOffset = HeaderSize;
            int count = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            ValidateItemCount(count, sizeof(int) * 2, readOffset, frameEnd);

            var items = new System.Collections.Generic.List<AutocompleteItem>(count);
            for (int i = 0; i < count; i++)
            {
                int labelLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                string label = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, labelLen, frameEnd));

                int detailLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                string detail = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, detailLen, frameEnd));

                items.Add(new AutocompleteItem { Label = label, Detail = detail });
            }

            return items;
        }

        public static int WriteHoverRequest(Span<byte> buffer, int documentId, int offset)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.HoverRequest, totalLength, documentId, offset);
            return totalLength;
        }

        public static int WriteHoverResponse(Span<byte> buffer, int documentId, int offset, int startOffset, int endOffset, ReadOnlySpan<char> text)
        {
            int textBytesCount = text.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) * 3 + textBytesCount;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.HoverResponse, totalLength, documentId, offset);
            int writeOffset = HeaderSize;

            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in startOffset);
            writeOffset += sizeof(int);

            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in endOffset);
            writeOffset += sizeof(int);

            int textLen = text.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in textLen);
            writeOffset += sizeof(int);

            if (textBytesCount > 0)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(text);
                bytes.CopyTo(buffer.Slice(writeOffset));
            }

            return totalLength;
        }

        public static string ParseHoverResponse(ReadOnlySpan<byte> messageBuffer, out int documentId, out int offset, out int startOffset, out int endOffset)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;
            offset = header.Offset;

            int readOffset = HeaderSize;
            startOffset = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            endOffset = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            int textLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);

            return new string(ReadCharSliceChecked(messageBuffer, ref readOffset, textLen, frameEnd));
        }

        public static int WriteRegisterExtension(Span<byte> buffer, ReadOnlySpan<char> token, ReadOnlySpan<byte> manifestJsonBytes)
        {
            int tokenBytesCount = token.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + tokenBytesCount + sizeof(int) + manifestJsonBytes.Length;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.RegisterExtension, totalLength, 0, 0);
            int writeOffset = HeaderSize;

            int tokenLen = token.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in tokenLen);
            writeOffset += sizeof(int);

            if (tokenLen > 0)
            {
                ReadOnlySpan<byte> tokenBytes = MemoryMarshal.AsBytes(token);
                tokenBytes.CopyTo(buffer.Slice(writeOffset));
                writeOffset += tokenBytesCount;
            }

            int jsonLen = manifestJsonBytes.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in jsonLen);
            writeOffset += sizeof(int);

            manifestJsonBytes.CopyTo(buffer.Slice(writeOffset));
            return totalLength;
        }

        public static ReadOnlySpan<byte> ParseRegisterExtension(ReadOnlySpan<byte> messageBuffer, out string token)
        {
            int frameEnd = ValidateFrame(messageBuffer, out _);
            int readOffset = HeaderSize;

            int tokenLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            token = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, tokenLen, frameEnd));

            int jsonLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            return ReadByteSliceChecked(messageBuffer, ref readOffset, jsonLen, frameEnd);
        }

        public static int WriteExecuteExtensionCommand(Span<byte> buffer, ReadOnlySpan<char> commandId)
        {
            int bytesCount = commandId.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + bytesCount;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.ExecuteExtensionCommand, totalLength, 0, 0);
            int len = commandId.Length;
            MemoryMarshal.Write(buffer.Slice(HeaderSize, sizeof(int)), in len);
            ReadOnlySpan<byte> cmdBytes = MemoryMarshal.AsBytes(commandId);
            cmdBytes.CopyTo(buffer.Slice(HeaderSize + sizeof(int)));
            return totalLength;
        }

        public static string ParseExecuteExtensionCommand(ReadOnlySpan<byte> messageBuffer)
        {
            int frameEnd = ValidateFrame(messageBuffer, out _);
            int readOffset = HeaderSize;
            int len = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            return new string(ReadCharSliceChecked(messageBuffer, ref readOffset, len, frameEnd));
        }

        public static int WriteUpdateExtensionPanel(Span<byte> buffer, ReadOnlySpan<char> panelId, ReadOnlySpan<char> content)
        {
            int panelIdBytesCount = panelId.Length * sizeof(char);
            int contentBytesCount = content.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + panelIdBytesCount + sizeof(int) + contentBytesCount;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.UpdateExtensionPanel, totalLength, 0, 0);
            int writeOffset = HeaderSize;

            int panelIdLen = panelId.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in panelIdLen);
            writeOffset += sizeof(int);

            ReadOnlySpan<byte> panelIdBytes = MemoryMarshal.AsBytes(panelId);
            panelIdBytes.CopyTo(buffer.Slice(writeOffset));
            writeOffset += panelIdBytesCount;

            int contentLen = content.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in contentLen);
            writeOffset += sizeof(int);

            ReadOnlySpan<byte> contentBytes = MemoryMarshal.AsBytes(content);
            contentBytes.CopyTo(buffer.Slice(writeOffset));

            return totalLength;
        }

        public static void ParseUpdateExtensionPanel(ReadOnlySpan<byte> messageBuffer, out string panelId, out string content)
        {
            int frameEnd = ValidateFrame(messageBuffer, out _);
            int readOffset = HeaderSize;

            int panelIdLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            panelId = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, panelIdLen, frameEnd));

            int contentLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            content = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, contentLen, frameEnd));
        }

        public static int WriteGotoDefinitionRequest(Span<byte> buffer, int documentId, int offset)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.GotoDefinitionRequest, totalLength, documentId, offset);
            return totalLength;
        }

        public static int WriteGotoDefinitionResponse(Span<byte> buffer, int documentId, int offset, ReadOnlySpan<char> filePath, int line, int character)
        {
            int pathBytesCount = filePath.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + pathBytesCount + sizeof(int) + sizeof(int);

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.GotoDefinitionResponse, totalLength, documentId, offset);
            int writeOffset = HeaderSize;

            int pathLen = filePath.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in pathLen);
            writeOffset += sizeof(int);

            if (pathBytesCount > 0)
            {
                ReadOnlySpan<byte> pathBytes = MemoryMarshal.AsBytes(filePath);
                pathBytes.CopyTo(buffer.Slice(writeOffset));
                writeOffset += pathBytesCount;
            }

            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in line);
            writeOffset += sizeof(int);

            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in character);

            return totalLength;
        }

        public static string ParseGotoDefinitionResponse(ReadOnlySpan<byte> messageBuffer, out int documentId, out int offset, out int line, out int character)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;
            offset = header.Offset;

            int readOffset = HeaderSize;
            int pathLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            string filePath = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, pathLen, frameEnd));

            line = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            character = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);

            return filePath;
        }

        public static int WriteFindReferencesRequest(Span<byte> buffer, int documentId, int offset)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.FindReferencesRequest, totalLength, documentId, offset);
            return totalLength;
        }

        public static int WriteFindReferencesResponse(Span<byte> buffer, int documentId, int offset, ReadOnlySpan<ReferenceItem> items)
        {
            int bodyLength = sizeof(int);
            for (int i = 0; i < items.Length; i++)
            {
                bodyLength += sizeof(int) + items[i].FilePath.Length * sizeof(char) + sizeof(int) + sizeof(int);
            }

            int totalLength = HeaderSize + bodyLength;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.FindReferencesResponse, totalLength, documentId, offset);
            int writeOffset = HeaderSize;

            int count = items.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in count);
            writeOffset += sizeof(int);

            for (int i = 0; i < count; i++)
            {
                string path = items[i].FilePath;
                int pathLen = path.Length;
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in pathLen);
                writeOffset += sizeof(int);

                if (pathLen > 0)
                {
                    ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(path.AsSpan());
                    bytes.CopyTo(buffer.Slice(writeOffset));
                    writeOffset += pathLen * sizeof(char);
                }

                int line = items[i].Line;
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in line);
                writeOffset += sizeof(int);

                int character = items[i].Character;
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in character);
                writeOffset += sizeof(int);
            }

            return totalLength;
        }

        public static System.Collections.Generic.List<ReferenceItem> ParseFindReferencesResponse(ReadOnlySpan<byte> messageBuffer, out int documentId, out int offset)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;
            offset = header.Offset;

            int readOffset = HeaderSize;
            int count = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            ValidateItemCount(count, sizeof(int) * 3, readOffset, frameEnd);

            var items = new System.Collections.Generic.List<ReferenceItem>(count);
            for (int i = 0; i < count; i++)
            {
                int pathLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                string path = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, pathLen, frameEnd));
                int line = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                int character = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);

                items.Add(new ReferenceItem { FilePath = path, Line = line, Character = character });
            }

            return items;
        }

        public static int WriteRenameRequest(Span<byte> buffer, int documentId, int offset, ReadOnlySpan<char> newName)
        {
            int nameBytesCount = newName.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + nameBytesCount;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.RenameRequest, totalLength, documentId, offset);
            int writeOffset = HeaderSize;

            int nameLen = newName.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in nameLen);
            writeOffset += sizeof(int);

            if (nameBytesCount > 0)
            {
                ReadOnlySpan<byte> nameBytes = MemoryMarshal.AsBytes(newName);
                nameBytes.CopyTo(buffer.Slice(writeOffset));
            }

            return totalLength;
        }

        public static string ParseRenameRequest(ReadOnlySpan<byte> messageBuffer, out int documentId, out int offset)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;
            offset = header.Offset;

            int readOffset = HeaderSize;
            int nameLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            return new string(ReadCharSliceChecked(messageBuffer, ref readOffset, nameLen, frameEnd));
        }

        public static int WriteRenameResponse(Span<byte> buffer, int documentId, int offset, bool success)
        {
            int totalLength = HeaderSize + sizeof(byte);
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.RenameResponse, totalLength, documentId, offset);
            buffer[HeaderSize] = success ? (byte)1 : (byte)0;
            return totalLength;
        }

        public static bool ParseRenameResponse(ReadOnlySpan<byte> messageBuffer, out int documentId, out int offset)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;
            offset = header.Offset;
            int readOffset = HeaderSize;
            return ReadByteChecked(messageBuffer, ref readOffset, frameEnd) == 1;
        }

        public static int WriteDocumentSymbolsRequest(Span<byte> buffer, int documentId)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DocumentSymbolsRequest, totalLength, documentId, 0);
            return totalLength;
        }

        public static int WriteDocumentSymbolsResponse(Span<byte> buffer, int documentId, ReadOnlySpan<DocumentSymbolItem> items)
        {
            int bodyLength = sizeof(int);
            for (int i = 0; i < items.Length; i++)
            {
                bodyLength += sizeof(int) + items[i].Name.Length * sizeof(char) +
                             sizeof(int) + items[i].Detail.Length * sizeof(char) +
                             sizeof(int) + sizeof(int);
            }

            int totalLength = HeaderSize + bodyLength;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DocumentSymbolsResponse, totalLength, documentId, 0);
            int writeOffset = HeaderSize;

            int count = items.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in count);
            writeOffset += sizeof(int);

            for (int i = 0; i < count; i++)
            {
                string name = items[i].Name;
                int nameLen = name.Length;
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in nameLen);
                writeOffset += sizeof(int);

                if (nameLen > 0)
                {
                    ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(name.AsSpan());
                    bytes.CopyTo(buffer.Slice(writeOffset));
                    writeOffset += nameLen * sizeof(char);
                }

                string detail = items[i].Detail;
                int detailLen = detail.Length;
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in detailLen);
                writeOffset += sizeof(int);

                if (detailLen > 0)
                {
                    ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(detail.AsSpan());
                    bytes.CopyTo(buffer.Slice(writeOffset));
                    writeOffset += detailLen * sizeof(char);
                }

                int line = items[i].Line;
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in line);
                writeOffset += sizeof(int);

                int character = items[i].Character;
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in character);
                writeOffset += sizeof(int);
            }

            return totalLength;
        }

        public static System.Collections.Generic.List<DocumentSymbolItem> ParseDocumentSymbolsResponse(ReadOnlySpan<byte> messageBuffer, out int documentId)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;

            int readOffset = HeaderSize;
            int count = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            ValidateItemCount(count, sizeof(int) * 4, readOffset, frameEnd);

            var items = new System.Collections.Generic.List<DocumentSymbolItem>(count);
            for (int i = 0; i < count; i++)
            {
                int nameLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                string name = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, nameLen, frameEnd));

                int detailLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                string detail = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, detailLen, frameEnd));

                int line = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                int character = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);

                items.Add(new DocumentSymbolItem { Name = name, Detail = detail, Line = line, Character = character });
            }

            return items;
        }

        public static int WriteDebugStartRequest(Span<byte> buffer, int documentId, ReadOnlySpan<char> path)
        {
            int pathBytesCount = path.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + pathBytesCount;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DebugStartRequest, totalLength, documentId, 0);
            int writeOffset = HeaderSize;

            int pathLen = path.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in pathLen);
            writeOffset += sizeof(int);

            if (pathBytesCount > 0)
            {
                ReadOnlySpan<byte> pathBytes = MemoryMarshal.AsBytes(path);
                pathBytes.CopyTo(buffer.Slice(writeOffset));
            }

            return totalLength;
        }

        public static string ParseDebugStartRequest(ReadOnlySpan<byte> messageBuffer, out int documentId)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;

            int readOffset = HeaderSize;
            int pathLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            return new string(ReadCharSliceChecked(messageBuffer, ref readOffset, pathLen, frameEnd));
        }

        public static int WriteDebugSetBreakpointsRequest(Span<byte> buffer, int documentId, ReadOnlySpan<int> lines)
        {
            int bodyLen = sizeof(int) + lines.Length * sizeof(int);
            int totalLength = HeaderSize + bodyLen;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DebugSetBreakpointsRequest, totalLength, documentId, 0);
            int writeOffset = HeaderSize;

            int count = lines.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in count);
            writeOffset += sizeof(int);

            for (int i = 0; i < count; i++)
            {
                int line = lines[i];
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in line);
                writeOffset += sizeof(int);
            }

            return totalLength;
        }

        public static System.Collections.Generic.List<int> ParseDebugSetBreakpointsRequest(ReadOnlySpan<byte> messageBuffer, out int documentId)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;

            int readOffset = HeaderSize;
            int count = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            ValidateItemCount(count, sizeof(int), readOffset, frameEnd);

            var list = new System.Collections.Generic.List<int>(count);
            for (int i = 0; i < count; i++)
            {
                int line = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                list.Add(line);
            }
            return list;
        }

        public static int WriteDebugStoppedEvent(Span<byte> buffer, int documentId, int line, int character, ReadOnlySpan<char> reason)
        {
            int reasonBytesCount = reason.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + sizeof(int) + sizeof(int) + reasonBytesCount;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DebugStoppedEvent, totalLength, documentId, 0);
            int writeOffset = HeaderSize;

            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in line);
            writeOffset += sizeof(int);

            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in character);
            writeOffset += sizeof(int);

            int reasonLen = reason.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in reasonLen);
            writeOffset += sizeof(int);

            if (reasonBytesCount > 0)
            {
                ReadOnlySpan<byte> reasonBytes = MemoryMarshal.AsBytes(reason);
                reasonBytes.CopyTo(buffer.Slice(writeOffset));
            }

            return totalLength;
        }

        public static string ParseDebugStoppedEvent(ReadOnlySpan<byte> messageBuffer, out int documentId, out int line, out int character)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;

            int readOffset = HeaderSize;
            line = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            character = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            int reasonLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);

            return new string(ReadCharSliceChecked(messageBuffer, ref readOffset, reasonLen, frameEnd));
        }

        public static int WriteDebugStateReport(Span<byte> buffer, int documentId, System.Collections.Generic.List<string> stackFrames, System.Collections.Generic.List<string> variables)
        {
            int bodyLen = sizeof(int); // stackFrames count
            for (int i = 0; i < stackFrames.Count; i++)
            {
                bodyLen += sizeof(int) + stackFrames[i].Length * sizeof(char);
            }

            bodyLen += sizeof(int); // variables count
            for (int i = 0; i < variables.Count; i++)
            {
                bodyLen += sizeof(int) + variables[i].Length * sizeof(char);
            }

            int totalLength = HeaderSize + bodyLen;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DebugStateReport, totalLength, documentId, 0);
            int writeOffset = HeaderSize;

            int sfCount = stackFrames.Count;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in sfCount);
            writeOffset += sizeof(int);

            for (int i = 0; i < sfCount; i++)
            {
                string sf = stackFrames[i];
                int sfLen = sf.Length;
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in sfLen);
                writeOffset += sizeof(int);

                if (sfLen > 0)
                {
                    ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(sf.AsSpan());
                    bytes.CopyTo(buffer.Slice(writeOffset));
                    writeOffset += sfLen * sizeof(char);
                }
            }

            int varCount = variables.Count;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in varCount);
            writeOffset += sizeof(int);

            for (int i = 0; i < varCount; i++)
            {
                string v = variables[i];
                int vLen = v.Length;
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in vLen);
                writeOffset += sizeof(int);

                if (vLen > 0)
                {
                    ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(v.AsSpan());
                    bytes.CopyTo(buffer.Slice(writeOffset));
                    writeOffset += vLen * sizeof(char);
                }
            }

            return totalLength;
        }

        public static void ParseDebugStateReport(ReadOnlySpan<byte> messageBuffer, out int documentId, out System.Collections.Generic.List<string> stackFrames, out System.Collections.Generic.List<string> variables)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;

            int readOffset = HeaderSize;

            int sfCount = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            ValidateItemCount(sfCount, sizeof(int), readOffset, frameEnd);

            stackFrames = new System.Collections.Generic.List<string>(sfCount);
            for (int i = 0; i < sfCount; i++)
            {
                int sfLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                string sf = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, sfLen, frameEnd));
                stackFrames.Add(sf);
            }

            int varCount = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            ValidateItemCount(varCount, sizeof(int), readOffset, frameEnd);

            variables = new System.Collections.Generic.List<string>(varCount);
            for (int i = 0; i < varCount; i++)
            {
                int vLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                string v = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, vLen, frameEnd));
                variables.Add(v);
            }
        }

        public static int WriteDebugStopRequest(Span<byte> buffer, int documentId)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DebugStopRequest, totalLength, documentId, 0);
            return totalLength;
        }

        public static int WriteDebugStepOverRequest(Span<byte> buffer, int documentId)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DebugStepOverRequest, totalLength, documentId, 0);
            return totalLength;
        }

        public static int WriteDebugStepIntoRequest(Span<byte> buffer, int documentId)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DebugStepIntoRequest, totalLength, documentId, 0);
            return totalLength;
        }

        public static int WriteDebugStepOutRequest(Span<byte> buffer, int documentId)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DebugStepOutRequest, totalLength, documentId, 0);
            return totalLength;
        }

        public static int WriteDebugContinueRequest(Span<byte> buffer, int documentId)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.DebugContinueRequest, totalLength, documentId, 0);
            return totalLength;
        }

        public static int WriteStringPayload(Span<byte> buffer, byte messageType, string payload)
        {
            int payloadBytesCount = payload.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + payloadBytesCount;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, messageType, totalLength, 0, 0);
            
            int payloadLen = payload.Length;
            MemoryMarshal.Write(buffer.Slice(HeaderSize, sizeof(int)), in payloadLen);

            ReadOnlySpan<byte> payloadSpanBytes = MemoryMarshal.AsBytes(payload.AsSpan());
            payloadSpanBytes.CopyTo(buffer.Slice(HeaderSize + sizeof(int)));

            return totalLength;
        }

        public static string ParseStringPayload(ReadOnlySpan<byte> messageBuffer)
        {
            int frameEnd = ValidateFrame(messageBuffer, out _);
            int readOffset = HeaderSize;
            int payloadLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            return new string(ReadCharSliceChecked(messageBuffer, ref readOffset, payloadLen, frameEnd));
        }

        public static int WriteFoldingRangeRequest(Span<byte> buffer, int documentId)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.FoldingRangeRequest, totalLength, documentId, 0);
            return totalLength;
        }

        public static int WriteFoldingRangeResponse(Span<byte> buffer, int documentId, ReadOnlySpan<FoldingRangeItem> items)
        {
            int bodyLength = sizeof(int) + items.Length * sizeof(int) * 2;
            int totalLength = HeaderSize + bodyLength;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.FoldingRangeResponse, totalLength, documentId, 0);
            int writeOffset = HeaderSize;

            int count = items.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in count);
            writeOffset += sizeof(int);

            for (int i = 0; i < count; i++)
            {
                int start = items[i].StartLine;
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in start);
                writeOffset += sizeof(int);

                int end = items[i].EndLine;
                MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in end);
                writeOffset += sizeof(int);
            }

            return totalLength;
        }

        public static System.Collections.Generic.List<FoldingRangeItem> ParseFoldingRangeResponse(ReadOnlySpan<byte> messageBuffer, out int documentId)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;

            int readOffset = HeaderSize;
            int count = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            ValidateItemCount(count, sizeof(int) * 2, readOffset, frameEnd);

            var items = new System.Collections.Generic.List<FoldingRangeItem>(count);
            for (int i = 0; i < count; i++)
            {
                int start = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
                int end = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);

                items.Add(new FoldingRangeItem { StartLine = start, EndLine = end });
            }

            return items;
        }

        public static int WriteAiStopCommand(Span<byte> buffer)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.AiStopCommand, totalLength, 0, 0);
            return totalLength;
        }

        public static int WriteBatchEditRequest(Span<byte> buffer, int documentId, TextEdit[] edits)
        {
            int textEditsBytes = 0;
            foreach (var edit in edits)
            {
                textEditsBytes += sizeof(int) * 3;
                if (edit.Text != null)
                {
                    textEditsBytes += edit.Text.Length * sizeof(char);
                }
            }
            int totalLength = HeaderSize + sizeof(int) + textEditsBytes;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.BatchEditRequest, totalLength, documentId, 0);

            int editsCount = edits.Length;
            MemoryMarshal.Write(buffer.Slice(HeaderSize, sizeof(int)), in editsCount);

            int currentOffset = HeaderSize + sizeof(int);
            foreach (var edit in edits)
            {
                int offset = edit.Offset;
                int delLen = edit.DeleteLength;
                int textLen = edit.Text?.Length ?? 0;

                MemoryMarshal.Write(buffer.Slice(currentOffset, sizeof(int)), in offset);
                currentOffset += sizeof(int);

                MemoryMarshal.Write(buffer.Slice(currentOffset, sizeof(int)), in delLen);
                currentOffset += sizeof(int);

                MemoryMarshal.Write(buffer.Slice(currentOffset, sizeof(int)), in textLen);
                currentOffset += sizeof(int);

                if (textLen > 0)
                {
                    ReadOnlySpan<byte> textSpanBytes = MemoryMarshal.AsBytes(edit.Text.AsSpan());
                    textSpanBytes.CopyTo(buffer.Slice(currentOffset, textLen * sizeof(char)));
                    currentOffset += textLen * sizeof(char);
                }
            }

            return totalLength;
        }

        public static TextEdit[] ParseBatchEditRequest(ReadOnlySpan<byte> messageBuffer, out int documentId)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;

            int currentOffset = HeaderSize;
            int editsCount = ReadInt32Checked(messageBuffer, ref currentOffset, frameEnd);
            ValidateItemCount(editsCount, sizeof(int) * 3, currentOffset, frameEnd);

            var edits = new TextEdit[editsCount];
            for (int i = 0; i < editsCount; i++)
            {
                int offset = ReadInt32Checked(messageBuffer, ref currentOffset, frameEnd);
                int delLen = ReadInt32Checked(messageBuffer, ref currentOffset, frameEnd);
                int textLen = ReadInt32Checked(messageBuffer, ref currentOffset, frameEnd);
                string text = new string(ReadCharSliceChecked(messageBuffer, ref currentOffset, textLen, frameEnd));

                edits[i] = new TextEdit
                {
                    Offset = offset,
                    DeleteLength = delLen,
                    Text = text
                };
            }

            return edits;
        }

        public static int WriteBatchEditResponse(Span<byte> buffer, int documentId, TextEdit[] edits)
        {
            int textEditsBytes = 0;
            foreach (var edit in edits)
            {
                textEditsBytes += sizeof(int) * 3;
                if (edit.Text != null)
                {
                    textEditsBytes += edit.Text.Length * sizeof(char);
                }
            }
            int totalLength = HeaderSize + sizeof(int) + textEditsBytes;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.BatchEditResponse, totalLength, documentId, 0);

            int editsCount = edits.Length;
            MemoryMarshal.Write(buffer.Slice(HeaderSize, sizeof(int)), in editsCount);

            int currentOffset = HeaderSize + sizeof(int);
            foreach (var edit in edits)
            {
                int offset = edit.Offset;
                int delLen = edit.DeleteLength;
                int textLen = edit.Text?.Length ?? 0;

                MemoryMarshal.Write(buffer.Slice(currentOffset, sizeof(int)), in offset);
                currentOffset += sizeof(int);

                MemoryMarshal.Write(buffer.Slice(currentOffset, sizeof(int)), in delLen);
                currentOffset += sizeof(int);

                MemoryMarshal.Write(buffer.Slice(currentOffset, sizeof(int)), in textLen);
                currentOffset += sizeof(int);

                if (textLen > 0)
                {
                    ReadOnlySpan<byte> textSpanBytes = MemoryMarshal.AsBytes(edit.Text.AsSpan());
                    textSpanBytes.CopyTo(buffer.Slice(currentOffset, textLen * sizeof(char)));
                    currentOffset += textLen * sizeof(char);
                }
            }

            return totalLength;
        }

        public static TextEdit[] ParseBatchEditResponse(ReadOnlySpan<byte> messageBuffer, out int documentId)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;

            int currentOffset = HeaderSize;
            int editsCount = ReadInt32Checked(messageBuffer, ref currentOffset, frameEnd);
            ValidateItemCount(editsCount, sizeof(int) * 3, currentOffset, frameEnd);

            var edits = new TextEdit[editsCount];
            for (int i = 0; i < editsCount; i++)
            {
                int offset = ReadInt32Checked(messageBuffer, ref currentOffset, frameEnd);
                int delLen = ReadInt32Checked(messageBuffer, ref currentOffset, frameEnd);
                int textLen = ReadInt32Checked(messageBuffer, ref currentOffset, frameEnd);
                string text = new string(ReadCharSliceChecked(messageBuffer, ref currentOffset, textLen, frameEnd));

                edits[i] = new TextEdit
                {
                    Offset = offset,
                    DeleteLength = delLen,
                    Text = text
                };
            }

            return edits;
        }

        public static int WriteSaveFile(Span<byte> buffer, int documentId)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.SaveFile, totalLength, documentId, 0);
            return totalLength;
        }

        public static int WriteSaveFileResponse(Span<byte> buffer, int documentId)
        {
            int totalLength = HeaderSize;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.SaveFileResponse, totalLength, documentId, 0);
            return totalLength;
        }

        public static int WriteUpdateExtensionStatusBarItem(Span<byte> buffer, ReadOnlySpan<char> itemId, ReadOnlySpan<char> text, ReadOnlySpan<char> tooltip, ReadOnlySpan<char> commandId)
        {
            int itemIdBytesCount = itemId.Length * sizeof(char);
            int textBytesCount = text.Length * sizeof(char);
            int tooltipBytesCount = tooltip.Length * sizeof(char);
            int commandIdBytesCount = commandId.Length * sizeof(char);

            int totalLength = HeaderSize + sizeof(int) + itemIdBytesCount + sizeof(int) + textBytesCount + sizeof(int) + tooltipBytesCount + sizeof(int) + commandIdBytesCount;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.UpdateExtensionStatusBarItem, totalLength, 0, 0);
            int writeOffset = HeaderSize;

            int itemIdLen = itemId.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in itemIdLen);
            writeOffset += sizeof(int);
            if (itemIdLen > 0)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(itemId);
                bytes.CopyTo(buffer.Slice(writeOffset));
                writeOffset += itemIdBytesCount;
            }

            int textLen = text.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in textLen);
            writeOffset += sizeof(int);
            if (textLen > 0)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(text);
                bytes.CopyTo(buffer.Slice(writeOffset));
                writeOffset += textBytesCount;
            }

            int tooltipLen = tooltip.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in tooltipLen);
            writeOffset += sizeof(int);
            if (tooltipLen > 0)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(tooltip);
                bytes.CopyTo(buffer.Slice(writeOffset));
                writeOffset += tooltipBytesCount;
            }

            int commandIdLen = commandId.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in commandIdLen);
            writeOffset += sizeof(int);
            if (commandIdLen > 0)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(commandId);
                bytes.CopyTo(buffer.Slice(writeOffset));
                writeOffset += commandIdBytesCount;
            }

            return totalLength;
        }

        public static void ParseUpdateExtensionStatusBarItem(ReadOnlySpan<byte> messageBuffer, out string itemId, out string text, out string tooltip, out string commandId)
        {
            int frameEnd = ValidateFrame(messageBuffer, out _);
            int readOffset = HeaderSize;

            int itemIdLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            itemId = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, itemIdLen, frameEnd));

            int textLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            text = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, textLen, frameEnd));

            int tooltipLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            tooltip = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, tooltipLen, frameEnd));

            int commandIdLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            commandId = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, commandIdLen, frameEnd));
        }

        public static int WriteExtensionSettingChanged(Span<byte> buffer, ReadOnlySpan<char> settingId, ReadOnlySpan<char> value)
        {
            int settingIdBytesCount = settingId.Length * sizeof(char);
            int valueBytesCount = value.Length * sizeof(char);

            int totalLength = HeaderSize + sizeof(int) + settingIdBytesCount + sizeof(int) + valueBytesCount;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.ExtensionSettingChanged, totalLength, 0, 0);
            int writeOffset = HeaderSize;

            int settingIdLen = settingId.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in settingIdLen);
            writeOffset += sizeof(int);
            if (settingIdLen > 0)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(settingId);
                bytes.CopyTo(buffer.Slice(writeOffset));
                writeOffset += settingIdBytesCount;
            }

            int valueLen = value.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in valueLen);
            writeOffset += sizeof(int);
            if (valueLen > 0)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(value);
                bytes.CopyTo(buffer.Slice(writeOffset));
                writeOffset += valueBytesCount;
            }

            return totalLength;
        }

        public static void ParseExtensionSettingChanged(ReadOnlySpan<byte> messageBuffer, out string settingId, out string value)
        {
            int frameEnd = ValidateFrame(messageBuffer, out _);
            int readOffset = HeaderSize;

            int settingIdLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            settingId = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, settingIdLen, frameEnd));

            int valueLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            value = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, valueLen, frameEnd));
        }

        public static int WriteFormatDocumentRequest(Span<byte> buffer, int documentId, ReadOnlySpan<char> filePath, ReadOnlySpan<char> content)
        {
            int pathBytesCount = filePath.Length * sizeof(char);
            int contentBytesCount = content.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + pathBytesCount + sizeof(int) + contentBytesCount;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.FormatDocumentRequest, totalLength, documentId, 0);
            int writeOffset = HeaderSize;

            int pathLen = filePath.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in pathLen);
            writeOffset += sizeof(int);

            if (pathLen > 0)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(filePath);
                bytes.CopyTo(buffer.Slice(writeOffset));
                writeOffset += pathBytesCount;
            }

            int contentLen = content.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in contentLen);
            writeOffset += sizeof(int);

            if (contentLen > 0)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(content);
                bytes.CopyTo(buffer.Slice(writeOffset));
            }

            return totalLength;
        }

        public static void ParseFormatDocumentRequest(ReadOnlySpan<byte> messageBuffer, out int documentId, out string filePath, out string content)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;

            int readOffset = HeaderSize;

            int pathLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            filePath = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, pathLen, frameEnd));

            int contentLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            content = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, contentLen, frameEnd));
        }

        public static int WriteFormatDocumentResponse(Span<byte> buffer, int documentId, ReadOnlySpan<char> formattedContent)
        {
            int contentBytesCount = formattedContent.Length * sizeof(char);
            int totalLength = HeaderSize + sizeof(int) + contentBytesCount;

            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.FormatDocumentResponse, totalLength, documentId, 0);
            int writeOffset = HeaderSize;

            int contentLen = formattedContent.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in contentLen);
            writeOffset += sizeof(int);

            if (contentLen > 0)
            {
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(formattedContent);
                bytes.CopyTo(buffer.Slice(writeOffset));
            }

            return totalLength;
        }

        public static string ParseFormatDocumentResponse(ReadOnlySpan<byte> messageBuffer, out int documentId)
        {
            int frameEnd = ValidateFrame(messageBuffer, out var header);
            documentId = header.DocumentId;

            int readOffset = HeaderSize;
            int contentLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            return new string(ReadCharSliceChecked(messageBuffer, ref readOffset, contentLen, frameEnd));
        }

        public static int WriteExecuteExtensionCommandWithContext(Span<byte> buffer, ReadOnlySpan<char> commandId, ReadOnlySpan<char> activeFilePath, ReadOnlySpan<char> activeContent)
        {
            int cmdBytesCount = commandId.Length * sizeof(char);
            int pathBytesCount = activeFilePath.Length * sizeof(char);
            int contentBytesCount = activeContent.Length * sizeof(char);

            int totalLength = HeaderSize + sizeof(int) + cmdBytesCount + sizeof(int) + pathBytesCount + sizeof(int) + contentBytesCount;
            if (buffer.Length < totalLength)
                throw new ArgumentException("Buffer too small", nameof(buffer));

            WriteHeader(buffer, MessageTypes.ExecuteExtensionCommandWithContext, totalLength, 0, 0);
            int writeOffset = HeaderSize;

            int cmdLen = commandId.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in cmdLen);
            writeOffset += sizeof(int);
            if (cmdLen > 0)
            {
                ReadOnlySpan<byte> cmdBytes = MemoryMarshal.AsBytes(commandId);
                cmdBytes.CopyTo(buffer.Slice(writeOffset));
                writeOffset += cmdBytesCount;
            }

            int pathLen = activeFilePath.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in pathLen);
            writeOffset += sizeof(int);
            if (pathLen > 0)
            {
                ReadOnlySpan<byte> pathBytes = MemoryMarshal.AsBytes(activeFilePath);
                pathBytes.CopyTo(buffer.Slice(writeOffset));
                writeOffset += pathBytesCount;
            }

            int contentLen = activeContent.Length;
            MemoryMarshal.Write(buffer.Slice(writeOffset, sizeof(int)), in contentLen);
            writeOffset += sizeof(int);
            if (contentLen > 0)
            {
                ReadOnlySpan<byte> contentBytes = MemoryMarshal.AsBytes(activeContent);
                contentBytes.CopyTo(buffer.Slice(writeOffset));
            }

            return totalLength;
        }

        public static void ParseExecuteExtensionCommandWithContext(ReadOnlySpan<byte> messageBuffer, out string commandId, out string activeFilePath, out string activeContent)
        {
            int frameEnd = ValidateFrame(messageBuffer, out _);
            int readOffset = HeaderSize;

            int cmdLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            commandId = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, cmdLen, frameEnd));

            int pathLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            activeFilePath = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, pathLen, frameEnd));

            int contentLen = ReadInt32Checked(messageBuffer, ref readOffset, frameEnd);
            activeContent = new string(ReadCharSliceChecked(messageBuffer, ref readOffset, contentLen, frameEnd));
        }
    }
}
