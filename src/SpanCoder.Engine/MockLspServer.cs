using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
#if USE_ROSLYN_MOCK_LSP
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
#endif

namespace SpanCoder.Engine
{
    public class MockLspServer
    {
        private static readonly object _writeLock = new object();

        public static void Run()
        {
            var stdin = Console.OpenStandardInput();
            var stdout = Console.OpenStandardOutput();

            byte[] headerLineBuffer = new byte[1024];
            var documents = new ConcurrentDictionary<string, string>();

            try
            {
                while (true)
                {
                    int lineLen = ReadLineBytes(stdin, headerLineBuffer);
                    if (lineLen <= 0) break;

                    string header = Encoding.ASCII.GetString(headerLineBuffer, 0, lineLen);
                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!int.TryParse(header.Substring("Content-Length:".Length).Trim(), out int contentLength) ||
                            contentLength <= 0 ||
                            contentLength > 64 * 1024 * 1024)
                        {
                            break;
                        }

                        while (true)
                        {
                            int emptyLen = ReadLineBytes(stdin, headerLineBuffer);
                            if (emptyLen <= 2) break;
                        }

                        byte[] body = new byte[contentLength];
                        int totalRead = 0;
                        while (totalRead < contentLength)
                        {
                            int read = stdin.Read(body, totalRead, contentLength - totalRead);
                            if (read <= 0)
                            {
                                break;
                            }
                            totalRead += read;
                        }

                        if (totalRead == contentLength)
                        {
                            ProcessMessage(body, documents, stdout);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MockLspServer] Error: {ex}");
            }
        }

        private static int ReadLineBytes(Stream stream, byte[] buffer)
        {
            int index = 0;
            while (index < buffer.Length)
            {
                int b = stream.ReadByte();
                if (b == -1) return index;
                buffer[index++] = (byte)b;
                if (b == '\n') break;
            }
            return index;
        }

        internal static string ApplyContentChange(string currentText, JsonElement change)
        {
            string newText = change.TryGetProperty("text", out var textEl) ? (textEl.GetString() ?? "") : "";
            if (!change.TryGetProperty("range", out var rangeEl))
            {
                return newText;
            }

            var startEl = rangeEl.GetProperty("start");
            var endEl = rangeEl.GetProperty("end");
            int startLine = startEl.GetProperty("line").GetInt32();
            int startChar = startEl.GetProperty("character").GetInt32();
            int endLine = endEl.GetProperty("line").GetInt32();
            int endChar = endEl.GetProperty("character").GetInt32();

            int startOffset = LineCharToOffset(currentText, startLine, startChar);
            int endOffset = LineCharToOffset(currentText, endLine, endChar);
            if (endOffset < startOffset) endOffset = startOffset;

            return string.Concat(currentText.AsSpan(0, startOffset), newText, currentText.AsSpan(endOffset));
        }

        internal static int LineCharToOffset(string text, int targetLine, int targetChar)
        {
            int line = 0;
            int i = 0;
            while (i < text.Length && line < targetLine)
            {
                if (text[i] == '\n')
                {
                    line++;
                }
                i++;
            }

            int lineStart = i;
            int lineEnd = lineStart;
            while (lineEnd < text.Length && text[lineEnd] != '\n')
            {
                lineEnd++;
            }

            return Math.Clamp(lineStart + Math.Max(0, targetChar), lineStart, lineEnd);
        }

        private static bool IsCSharpUri(string uri)
        {
            return uri.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                   uri.EndsWith(".csx", StringComparison.OrdinalIgnoreCase);
        }

        private static void ProcessMessage(byte[] body, ConcurrentDictionary<string, string> documents, Stream stdout)
        {
            using var jsonDoc = JsonDocument.Parse(body);
            var root = jsonDoc.RootElement;

            if (root.TryGetProperty("method", out var methodProp) && !root.TryGetProperty("id", out _))
            {
                string method = methodProp.GetString() ?? "";
                if (method == "textDocument/didOpen")
                {
                    var paramsEl = root.GetProperty("params");
                    var textDocument = paramsEl.GetProperty("textDocument");
                    string uri = textDocument.GetProperty("uri").GetString() ?? "";
                    string text = textDocument.GetProperty("text").GetString() ?? "";
                    documents[uri] = text;

                    PublishDiagnostics(stdout, uri, text);
                }
                else if (method == "textDocument/didChange")
                {
                    var paramsEl = root.GetProperty("params");
                    var textDocument = paramsEl.GetProperty("textDocument");
                    string uri = textDocument.GetProperty("uri").GetString() ?? "";
                    var contentChanges = paramsEl.GetProperty("contentChanges");
                    if (contentChanges.GetArrayLength() > 0)
                    {
                        string current = documents.TryGetValue(uri, out var existing) ? existing : "";
                        foreach (var change in contentChanges.EnumerateArray())
                        {
                            current = ApplyContentChange(current, change);
                        }
                        documents[uri] = current;
                        PublishDiagnostics(stdout, uri, current);
                    }
                }
                return;
            }

            if (root.TryGetProperty("id", out var idProp) && root.TryGetProperty("method", out var requestMethodProp))
            {
                int id = idProp.GetInt32();
                string method = requestMethodProp.GetString() ?? "";

                if (method == "initialize")
                {
                    SendJsonResponse(stdout, id, writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteStartObject("capabilities");
                        writer.WriteNumber("textDocumentSync", 2);
                        writer.WriteStartObject("completionProvider");
                        writer.WriteEndObject();
                        writer.WriteBoolean("hoverProvider", true);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    });
                    return;
                }

                var paramsEl = root.GetProperty("params");
                var textDocument = paramsEl.GetProperty("textDocument");
                string uri = textDocument.GetProperty("uri").GetString() ?? "";

                if (method == "textDocument/completion")
                {
                    var position = paramsEl.GetProperty("position");
                    int line = position.GetProperty("line").GetInt32();
                    int character = position.GetProperty("character").GetInt32();

                    documents.TryGetValue(uri, out string? text);
                    SendJsonResponse(stdout, id, writer => WriteMockCompletions(writer, uri, text, line, character));
                }
                else if (method == "textDocument/hover")
                {
                    var position = paramsEl.GetProperty("position");
                    int line = position.GetProperty("line").GetInt32();
                    int character = position.GetProperty("character").GetInt32();

                    documents.TryGetValue(uri, out string? text);
                    SendJsonResponse(stdout, id, writer => WriteMockHover(writer, text, line, character));
                }
                else if (method == "textDocument/definition")
                {
                    var position = paramsEl.GetProperty("position");
                    int line = position.GetProperty("line").GetInt32();
                    int character = position.GetProperty("character").GetInt32();

                    documents.TryGetValue(uri, out string? text);
                    SendJsonResponse(stdout, id, writer => WriteMockDefinition(writer, documents, uri, text, line, character));
                }
                else if (method == "textDocument/references")
                {
                    var position = paramsEl.GetProperty("position");
                    int line = position.GetProperty("line").GetInt32();
                    int character = position.GetProperty("character").GetInt32();

                    documents.TryGetValue(uri, out string? text);
                    SendJsonResponse(stdout, id, writer => WriteMockReferences(writer, documents, uri, text, line, character));
                }
                else if (method == "textDocument/rename")
                {
                    var position = paramsEl.GetProperty("position");
                    int line = position.GetProperty("line").GetInt32();
                    int character = position.GetProperty("character").GetInt32();
                    string newName = paramsEl.GetProperty("newName").GetString() ?? "";

                    documents.TryGetValue(uri, out string? text);
                    SendJsonResponse(stdout, id, writer => WriteMockRename(writer, documents, uri, text, line, character, newName));
                }
                else if (method == "textDocument/documentSymbol")
                {
                    documents.TryGetValue(uri, out string? text);
                    SendJsonResponse(stdout, id, writer => WriteMockDocumentSymbols(writer, uri, text));
                }
                else if (method == "textDocument/foldingRange")
                {
                    documents.TryGetValue(uri, out string? text);
                    SendJsonResponse(stdout, id, writer => WriteMockFoldingRanges(writer, text));
                }
            }
        }

        private static void WriteRange(Utf8JsonWriter writer, int startLine, int startChar, int endLine, int endChar)
        {
            writer.WriteStartObject("range");
            writer.WriteStartObject("start");
            writer.WriteNumber("line", startLine);
            writer.WriteNumber("character", startChar);
            writer.WriteEndObject();
            writer.WriteStartObject("end");
            writer.WriteNumber("line", endLine);
            writer.WriteNumber("character", endChar);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        private static void PublishDiagnostics(Stream stdout, string uri, string text)
        {
            SendJsonNotification(stdout, writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteString("method", "textDocument/publishDiagnostics");
                writer.WriteStartObject("params");
                writer.WriteString("uri", uri);
                writer.WriteStartArray("diagnostics");

                if (IsCSharpUri(uri))
                {
#if USE_ROSLYN_MOCK_LSP
                    var syntaxTree = CSharpSyntaxTree.ParseText(text);
                    foreach (var diag in syntaxTree.GetDiagnostics())
                    {
                        var lineSpan = diag.Location.GetLineSpan();
                        int severity = diag.Severity switch
                        {
                            DiagnosticSeverity.Error => 1,
                            DiagnosticSeverity.Warning => 2,
                            DiagnosticSeverity.Info => 3,
                            _ => 4
                        };
                        string msg = diag.GetMessage().Replace("\r", "").Replace("\n", " ");
                        writer.WriteStartObject();
                        WriteRange(writer,
                            lineSpan.StartLinePosition.Line,
                            lineSpan.StartLinePosition.Character,
                            lineSpan.EndLinePosition.Line,
                            lineSpan.EndLinePosition.Character);
                        writer.WriteNumber("severity", severity);
                        writer.WriteString("message", msg);
                        writer.WriteEndObject();
                    }

                    var root = syntaxTree.GetCompilationUnitRoot();

                    foreach (var token in root.DescendantTokens())
                    {
                        if (token.IsKind(SyntaxKind.IdentifierToken) && token.Text.Equals("error", StringComparison.OrdinalIgnoreCase))
                        {
                            var span = token.GetLocation().GetLineSpan();
                            int startLine = span.StartLinePosition.Line;
                            int startChar = span.StartLinePosition.Character;
                            writer.WriteStartObject();
                            WriteRange(writer, startLine, startChar, startLine, startChar + 5);
                            writer.WriteNumber("severity", 1);
                            writer.WriteString("message", "Mock error description: Identifier 'error' unresolved");
                            writer.WriteEndObject();
                        }
                    }

                    foreach (var trivia in root.DescendantTrivia())
                    {
                        if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))
                        {
                            string comment = trivia.ToString();
                            int todoIdx = comment.IndexOf("todo", StringComparison.OrdinalIgnoreCase);
                            if (todoIdx >= 0)
                            {
                                var lineSpan = trivia.GetLocation().GetLineSpan();
                                int line = lineSpan.StartLinePosition.Line;
                                int charStart = lineSpan.StartLinePosition.Character + todoIdx;
                                writer.WriteStartObject();
                                WriteRange(writer, line, charStart, line, charStart + 4);
                                writer.WriteNumber("severity", 2);
                                writer.WriteString("message", "TODO comment found");
                                writer.WriteEndObject();
                            }
                        }
                    }
#else
                    PublishAotFallbackDiagnostics(writer, text);
#endif
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndObject();
            });
        }

#if !USE_ROSLYN_MOCK_LSP
        private static void PublishAotFallbackDiagnostics(Utf8JsonWriter writer, string text)
        {
            string[] lines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
            {
                string line = lines[lineIdx];
                int commentIdx = line.IndexOf("//", StringComparison.Ordinal);
                if (commentIdx >= 0)
                {
                    int todoIdx = line.IndexOf("todo", commentIdx, StringComparison.OrdinalIgnoreCase);
                    if (todoIdx >= 0)
                    {
                        writer.WriteStartObject();
                        WriteRange(writer, lineIdx, todoIdx, lineIdx, todoIdx + 4);
                        writer.WriteNumber("severity", 2);
                        writer.WriteString("message", "TODO comment found");
                        writer.WriteEndObject();
                    }
                }

                string codePart = commentIdx >= 0 ? line.Substring(0, commentIdx) : line;
                int searchIdx = 0;
                while ((searchIdx = codePart.IndexOf("error", searchIdx, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    bool leftOk = searchIdx == 0 || (!char.IsLetterOrDigit(codePart[searchIdx - 1]) && codePart[searchIdx - 1] != '_');
                    int after = searchIdx + 5;
                    bool rightOk = after >= codePart.Length || (!char.IsLetterOrDigit(codePart[after]) && codePart[after] != '_');
                    if (leftOk && rightOk)
                    {
                        writer.WriteStartObject();
                        WriteRange(writer, lineIdx, searchIdx, lineIdx, after);
                        writer.WriteNumber("severity", 1);
                        writer.WriteString("message", "Mock error description: Identifier 'error' unresolved");
                        writer.WriteEndObject();
                    }
                    searchIdx += 5;
                }
            }
        }
#endif

        private static void WriteMockCompletions(Utf8JsonWriter writer, string uri, string? text, int line, int character)
        {
            writer.WriteStartObject();
            writer.WriteStartArray("items");

            if (!string.IsNullOrEmpty(text) && IsCSharpUri(uri))
            {
                string[] lines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
                if (line >= 0 && line < lines.Length)
                {
                    string currentLine = lines[line];
                    string prefix = currentLine.Substring(0, Math.Min(character, currentLine.Length));

                    if (prefix.EndsWith("System.", StringComparison.Ordinal))
                    {
                        WriteCompletionItem(writer, "Console", "class System.Console");
                        WriteCompletionItem(writer, "Diagnostics", "namespace System.Diagnostics");
                        WriteCompletionItem(writer, "IO", "namespace System.IO");
                        WriteCompletionItem(writer, "Text", "namespace System.Text");
                    }
                    else if (prefix.EndsWith("Console.", StringComparison.Ordinal))
                    {
                        WriteCompletionItem(writer, "WriteLine", "void Console.WriteLine(string value)");
                        WriteCompletionItem(writer, "Write", "void Console.Write(string value)");
                        WriteCompletionItem(writer, "ReadLine", "string Console.ReadLine()");
                        WriteCompletionItem(writer, "Clear", "void Console.Clear()");
                    }
                    else
                    {
                        WriteCompletionItem(writer, "using", "keyword using");
                        WriteCompletionItem(writer, "namespace", "keyword namespace");
                        WriteCompletionItem(writer, "class", "keyword class");
                        WriteCompletionItem(writer, "public", "keyword public");
                        WriteCompletionItem(writer, "void", "keyword void");
                        WriteCompletionItem(writer, "string", "keyword string");
                        WriteCompletionItem(writer, "int", "keyword int");
                    }
                }
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        private static void WriteCompletionItem(Utf8JsonWriter writer, string label, string detail)
        {
            writer.WriteStartObject();
            writer.WriteString("label", label);
            writer.WriteString("detail", detail);
            writer.WriteEndObject();
        }

        private static void WriteMockHover(Utf8JsonWriter writer, string? text, int line, int character)
        {
            if (string.IsNullOrEmpty(text))
            {
                writer.WriteStartObject();
                writer.WriteString("contents", "");
                writer.WriteEndObject();
                return;
            }

            string[] lines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            if (line < 0 || line >= lines.Length)
            {
                writer.WriteStartObject();
                writer.WriteString("contents", "");
                writer.WriteEndObject();
                return;
            }

            string currentLine = lines[line];
            int clampedChar = Math.Clamp(character, 0, currentLine.Length);
            int start = clampedChar;
            while (start > 0 && char.IsLetterOrDigit(currentLine[start - 1])) start--;
            int end = clampedChar;
            while (end < currentLine.Length && char.IsLetterOrDigit(currentLine[end])) end++;

            if (start == end)
            {
                writer.WriteStartObject();
                writer.WriteString("contents", "");
                writer.WriteEndObject();
                return;
            }

            string word = currentLine.Substring(start, end - start);
            string contents = word switch
            {
                "Console" => "**class System.Console**\n\nProvides standard input, output, and error streams for console applications.",
                "WriteLine" => "**void Console.WriteLine(string? value)**\n\nWrites the specified string value, followed by the current line terminator, to the standard output stream.",
                "using" => "**keyword using**\n\nImports namespaces or defines a using statement/expression.",
                _ => $"**{word}**\n\nMock documentation for symbol '{word}'."
            };

            writer.WriteStartObject();
            writer.WriteString("contents", contents);
            WriteRange(writer, line, start, line, end);
            writer.WriteEndObject();
        }

        private static string? ExtractWordAt(string? text, int line, int character)
        {
            if (string.IsNullOrEmpty(text)) return null;
            string[] lines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            if (line < 0 || line >= lines.Length) return null;

            string currentLine = lines[line];
            int clampedChar = Math.Clamp(character, 0, currentLine.Length);
            int start = clampedChar;
            while (start > 0 && char.IsLetterOrDigit(currentLine[start - 1])) start--;
            int end = clampedChar;
            while (end < currentLine.Length && char.IsLetterOrDigit(currentLine[end])) end++;

            return start == end ? null : currentLine.Substring(start, end - start);
        }

        private static void WriteMockDefinition(Utf8JsonWriter writer, ConcurrentDictionary<string, string> documents, string uri, string? text, int line, int character)
        {
            string? word = IsCSharpUri(uri) ? ExtractWordAt(text, line, character) : null;
            if (word == null)
            {
                writer.WriteNullValue();
                return;
            }

#if USE_ROSLYN_MOCK_LSP
            foreach (var kvp in documents)
            {
                if (!IsCSharpUri(kvp.Key)) continue;
                var syntaxTree = CSharpSyntaxTree.ParseText(kvp.Value);
                var root = syntaxTree.GetCompilationUnitRoot();

                foreach (var node in root.DescendantNodes())
                {
                    SyntaxToken? ident = node switch
                    {
                        BaseTypeDeclarationSyntax typeDecl when typeDecl.Identifier.Text == word => typeDecl.Identifier,
                        MethodDeclarationSyntax methodDecl when methodDecl.Identifier.Text == word => methodDecl.Identifier,
                        PropertyDeclarationSyntax propDecl when propDecl.Identifier.Text == word => propDecl.Identifier,
                        _ => null
                    };

                    if (ident.HasValue)
                    {
                        var span = ident.Value.GetLocation().GetLineSpan();
                        int defLine = span.StartLinePosition.Line;
                        int defChar = span.StartLinePosition.Character;
                        writer.WriteStartObject();
                        writer.WriteString("uri", kvp.Key);
                        WriteRange(writer, defLine, defChar, defLine, defChar + word.Length);
                        writer.WriteEndObject();
                        return;
                    }
                }
            }
#else
            foreach (var kvp in documents)
            {
                if (!IsCSharpUri(kvp.Key)) continue;
                foreach (var (tokLine, tokChar) in FindIdentifierOccurrences(kvp.Value, word))
                {
                    writer.WriteStartObject();
                    writer.WriteString("uri", kvp.Key);
                    WriteRange(writer, tokLine, tokChar, tokLine, tokChar + word.Length);
                    writer.WriteEndObject();
                    return;
                }
            }
#endif

            writer.WriteNullValue();
        }

        private static void WriteMockReferences(Utf8JsonWriter writer, ConcurrentDictionary<string, string> documents, string uri, string? text, int line, int character)
        {
            writer.WriteStartArray();
            string? word = IsCSharpUri(uri) ? ExtractWordAt(text, line, character) : null;
            if (word != null)
            {
                foreach (var kvp in documents)
                {
                    if (!IsCSharpUri(kvp.Key)) continue;
#if USE_ROSLYN_MOCK_LSP
                    var syntaxTree = CSharpSyntaxTree.ParseText(kvp.Value);
                    var root = syntaxTree.GetCompilationUnitRoot();
                    foreach (var token in root.DescendantTokens())
                    {
                        if (token.IsKind(SyntaxKind.IdentifierToken) && token.Text == word)
                        {
                            var span = token.GetLocation().GetLineSpan();
                            int tokLine = span.StartLinePosition.Line;
                            int tokChar = span.StartLinePosition.Character;
                            writer.WriteStartObject();
                            writer.WriteString("uri", kvp.Key);
                            WriteRange(writer, tokLine, tokChar, tokLine, tokChar + word.Length);
                            writer.WriteEndObject();
                        }
                    }
#else
                    foreach (var (tokLine, tokChar) in FindIdentifierOccurrences(kvp.Value, word))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("uri", kvp.Key);
                        WriteRange(writer, tokLine, tokChar, tokLine, tokChar + word.Length);
                        writer.WriteEndObject();
                    }
#endif
                }
            }
            writer.WriteEndArray();
        }

        private static void WriteMockRename(Utf8JsonWriter writer, ConcurrentDictionary<string, string> documents, string uri, string? text, int line, int character, string newName)
        {
            writer.WriteStartObject();
            writer.WriteStartObject("changes");

            string? word = IsCSharpUri(uri) ? ExtractWordAt(text, line, character) : null;
            if (word != null)
            {
                foreach (var kvp in documents)
                {
                    if (!IsCSharpUri(kvp.Key)) continue;
                    var locations = new List<(int Line, int Char)>();
#if USE_ROSLYN_MOCK_LSP
                    var syntaxTree = CSharpSyntaxTree.ParseText(kvp.Value);
                    var root = syntaxTree.GetCompilationUnitRoot();
                    foreach (var token in root.DescendantTokens())
                    {
                        if (token.IsKind(SyntaxKind.IdentifierToken) && token.Text == word)
                        {
                            var span = token.GetLocation().GetLineSpan();
                            locations.Add((span.StartLinePosition.Line, span.StartLinePosition.Character));
                        }
                    }
#else
                    locations.AddRange(FindIdentifierOccurrences(kvp.Value, word));
#endif
                    if (locations.Count > 0)
                    {
                        writer.WriteStartArray(kvp.Key);
                        foreach (var (tokLine, tokChar) in locations)
                        {
                            writer.WriteStartObject();
                            WriteRange(writer, tokLine, tokChar, tokLine, tokChar + word.Length);
                            writer.WriteString("newText", newName);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndArray();
                    }
                }
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        private static void WriteMockDocumentSymbols(Utf8JsonWriter writer, string uri, string? text)
        {
            writer.WriteStartArray();
            if (!string.IsNullOrEmpty(text) && IsCSharpUri(uri))
            {
#if USE_ROSLYN_MOCK_LSP
                var syntaxTree = CSharpSyntaxTree.ParseText(text);
                var root = syntaxTree.GetCompilationUnitRoot();

                foreach (var node in root.DescendantNodes())
                {
                    if (node is BaseTypeDeclarationSyntax typeDecl)
                    {
                        var span = typeDecl.Identifier.GetLocation().GetLineSpan();
                        string kind = typeDecl.Kind().ToString().Replace("Declaration", "").ToLowerInvariant();
                        int line = span.StartLinePosition.Line;
                        int charIdx = span.StartLinePosition.Character;
                        int len = typeDecl.Identifier.Text.Length;
                        WriteSymbol(writer, typeDecl.Identifier.Text, kind, line, charIdx, len);
                    }
                    else if (node is MethodDeclarationSyntax methodDecl)
                    {
                        var span = methodDecl.Identifier.GetLocation().GetLineSpan();
                        string detail = methodDecl.ReturnType.ToString();
                        int line = span.StartLinePosition.Line;
                        int charIdx = span.StartLinePosition.Character;
                        int len = methodDecl.Identifier.Text.Length;
                        WriteSymbol(writer, methodDecl.Identifier.Text, detail, line, charIdx, len);
                    }
                    else if (node is PropertyDeclarationSyntax propDecl)
                    {
                        var span = propDecl.Identifier.GetLocation().GetLineSpan();
                        string detail = propDecl.Type.ToString();
                        int line = span.StartLinePosition.Line;
                        int charIdx = span.StartLinePosition.Character;
                        int len = propDecl.Identifier.Text.Length;
                        WriteSymbol(writer, propDecl.Identifier.Text, detail, line, charIdx, len);
                    }
                }
#else
                string[] lines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
                for (int i = 0; i < lines.Length; i++)
                {
                    string trimmed = lines[i].Trim();
                    foreach (var kw in new[] { "class ", "struct ", "interface ", "enum ", "record " })
                    {
                        int idx = lines[i].IndexOf(kw, StringComparison.Ordinal);
                        if (idx >= 0)
                        {
                            int nameStart = idx + kw.Length;
                            int nameEnd = nameStart;
                            while (nameEnd < lines[i].Length && (char.IsLetterOrDigit(lines[i][nameEnd]) || lines[i][nameEnd] == '_')) nameEnd++;
                            if (nameEnd > nameStart)
                            {
                                WriteSymbol(writer, lines[i].Substring(nameStart, nameEnd - nameStart), kw.Trim(), i, nameStart, nameEnd - nameStart);
                            }
                        }
                    }
                }
#endif
            }
            writer.WriteEndArray();
        }

        private static string SerializeWriterToString(Action<Utf8JsonWriter> writePayload)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using var writer = new Utf8JsonWriter(buffer);
            writePayload(writer);
            writer.Flush();
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }

        private static string? GetMockDefinition(ConcurrentDictionary<string, string> documents, string uri, string? text, int line, int character)
        {
            string json = SerializeWriterToString(writer => WriteMockDefinition(writer, documents, uri, text, line, character));
            return json == "null" ? null : json;
        }

        private static string GetMockReferences(ConcurrentDictionary<string, string> documents, string uri, string? text, int line, int character)
        {
            return SerializeWriterToString(writer => WriteMockReferences(writer, documents, uri, text, line, character));
        }

        private static string GetMockRename(ConcurrentDictionary<string, string> documents, string uri, string? text, int line, int character, string newName)
        {
            return SerializeWriterToString(writer => WriteMockRename(writer, documents, uri, text, line, character, newName));
        }

        private static string GetMockDocumentSymbols(string uri, string? text)
        {
            return SerializeWriterToString(writer => WriteMockDocumentSymbols(writer, uri, text));
        }

        private static void WriteSymbol(Utf8JsonWriter writer, string name, string detail, int line, int charIdx, int len)
        {
            writer.WriteStartObject();
            writer.WriteString("name", name);
            writer.WriteString("detail", detail);
            WriteRange(writer, line, charIdx, line, charIdx + len);
            writer.WriteEndObject();
        }

#if !USE_ROSLYN_MOCK_LSP
        private static IEnumerable<(int Line, int Char)> FindIdentifierOccurrences(string text, string word)
        {
            string[] lines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
            {
                string line = lines[lineIdx];
                int searchIdx = 0;
                while ((searchIdx = line.IndexOf(word, searchIdx, StringComparison.Ordinal)) >= 0)
                {
                    bool leftOk = searchIdx == 0 || (!char.IsLetterOrDigit(line[searchIdx - 1]) && line[searchIdx - 1] != '_');
                    int after = searchIdx + word.Length;
                    bool rightOk = after >= line.Length || (!char.IsLetterOrDigit(line[after]) && line[after] != '_');
                    if (leftOk && rightOk)
                    {
                        yield return (lineIdx, searchIdx);
                    }
                    searchIdx += word.Length;
                }
            }
        }
#endif

        private static void WriteMockFoldingRanges(Utf8JsonWriter writer, string? text)
        {
            writer.WriteStartArray();
            if (!string.IsNullOrEmpty(text))
            {
                var stack = new Stack<int>();
                string[] lines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
                for (int i = 0; i < lines.Length; i++)
                {
                    string lineText = lines[i];
                    for (int j = 0; j < lineText.Length; j++)
                    {
                        if (lineText[j] == '{')
                        {
                            stack.Push(i);
                        }
                        else if (lineText[j] == '}')
                        {
                            if (stack.Count > 0)
                            {
                                int start = stack.Pop();
                                if (i > start)
                                {
                                    writer.WriteStartObject();
                                    writer.WriteNumber("startLine", start);
                                    writer.WriteNumber("endLine", i);
                                    writer.WriteEndObject();
                                }
                            }
                        }
                    }
                }
            }
            writer.WriteEndArray();
        }

        private static void SendJsonResponse(Stream stdout, int id, Action<Utf8JsonWriter> writeResult)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteNumber("id", id);
                writer.WritePropertyName("result");
                writeResult(writer);
                writer.WriteEndObject();
            }
            WritePayload(stdout, buffer.WrittenSpan);
        }

        private static void SendJsonNotification(Stream stdout, Action<Utf8JsonWriter> writeEnvelope)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writeEnvelope(writer);
            }
            WritePayload(stdout, buffer.WrittenSpan);
        }

        private static void WritePayload(Stream stdout, ReadOnlySpan<byte> bytes)
        {
            string headers = $"Content-Length: {bytes.Length}\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(headers);

            lock (_writeLock)
            {
                stdout.Write(headerBytes, 0, headerBytes.Length);
                stdout.Write(bytes);
                stdout.Flush();
            }
        }
    }
}
