#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace SpanCoder.SourceGenerators
{
    [Generator]
    public class CommandGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var methodProvider = context.SyntaxProvider.CreateSyntaxProvider(
                (node, _) => node is MethodDeclarationSyntax && ((MethodDeclarationSyntax)node).AttributeLists.Count > 0,
                (ctx, _) => GetCommandMethodInfo(ctx)
            ).Where(m => m != null).Select((m, _) => m!);

            var classProvider = context.SyntaxProvider.CreateSyntaxProvider(
                (node, _) => node is ClassDeclarationSyntax && ((ClassDeclarationSyntax)node).AttributeLists.Count > 0,
                (ctx, _) => GetPluginClassInfo(ctx)
            ).Where(c => c != null).Select((c, _) => c!);

            var combined = methodProvider.Collect().Combine(classProvider.Collect());

            // Register the source output
            context.RegisterSourceOutput(combined, (spc, source) =>
            {
                var commands = source.Left;
                var plugins = source.Right;

                if (commands.IsDefaultOrEmpty)
                {
                    GenerateEmptyRegistry(spc);
                }
                else
                {
                    GenerateRegistry(spc, commands);
                }

                if (!plugins.IsDefaultOrEmpty)
                {
                    var usedNamespaces = new HashSet<string>(StringComparer.Ordinal);
                    var usedQualifiedHostClasses = new HashSet<string>(StringComparer.Ordinal);
                    var usedHintNames = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i < plugins.Length; i++)
                    {
                        var plugin = plugins[i];
                        string nsKey = plugin.Namespace ?? "";
                        bool isFirstForNamespace = usedNamespaces.Add(nsKey);
                        string baseHostClassName = isFirstForNamespace
                            ? "SpanCoderPluginHost"
                            : "SpanCoderPluginHost_" + SanitizeIdentifier(plugin.ClassName);

                        string hostClassName = baseHostClassName;
                        int classSuffix = 1;
                        while (!usedQualifiedHostClasses.Add($"{nsKey}::{hostClassName}"))
                        {
                            hostClassName = $"{baseHostClassName}_{classSuffix++}";
                        }

                        string hintName = i == 0
                            ? "SpanCoderPluginHost.g.cs"
                            : $"{SanitizeFilePart(nsKey)}.{SanitizeFilePart(plugin.ClassName)}.SpanCoderPluginHost.g.cs";

                        int suffix = 1;
                        while (!usedHintNames.Add(hintName))
                        {
                            hintName = $"{SanitizeFilePart(nsKey)}.{SanitizeFilePart(plugin.ClassName)}.SpanCoderPluginHost_{suffix++}.g.cs";
                        }

                        GeneratePluginHost(spc, plugin, commands, hostClassName, hintName);
                    }
                }
            });
        }

        private static string EscapeLiteral(string? value)
        {
            return SymbolDisplay.FormatLiteral(value ?? "", quote: true);
        }

        private static string SanitizeIdentifier(string? value)
        {
            if (string.IsNullOrEmpty(value)) return "Plugin";
            var sb = new StringBuilder(value!.Length);
            foreach (char c in value)
            {
                sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            }
            return sb.Length > 0 ? sb.ToString() : "Plugin";
        }

        private static string SanitizeFilePart(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value == "<global namespace>") return "Global";
            return SanitizeIdentifier(value);
        }

        private static CommandMethodInfo? GetCommandMethodInfo(GeneratorSyntaxContext context)
        {
            var methodSyntax = (MethodDeclarationSyntax)context.Node;
            var methodSymbol = context.SemanticModel.GetDeclaredSymbol(methodSyntax) as IMethodSymbol;
            if (methodSymbol == null) return null;

            AttributeData? commandAttr = null;
            var menuItems = new List<AttributeData>();

            foreach (var attr in methodSymbol.GetAttributes())
            {
                var attrName = attr.AttributeClass?.ToDisplayString();
                if (attrName == "SpanCoder.Contracts.CommandAttribute")
                {
                    commandAttr = attr;
                }
                else if (attrName == "SpanCoder.Contracts.MenuItemAttribute")
                {
                    menuItems.Add(attr);
                }
            }

            if (commandAttr == null) return null;

            // Extract constructor arguments
            string id = commandAttr.ConstructorArguments.Length > 0 ? commandAttr.ConstructorArguments[0].Value as string ?? "" : "";
            string displayName = commandAttr.ConstructorArguments.Length > 1 ? commandAttr.ConstructorArguments[1].Value as string ?? "" : "";
            string category = commandAttr.ConstructorArguments.Length > 2 ? commandAttr.ConstructorArguments[2].Value as string ?? "" : "";
            string defaultShortcut = commandAttr.ConstructorArguments.Length > 3 ? commandAttr.ConstructorArguments[3].Value as string ?? "" : "";

            // Handle named arguments (optional fallback)
            foreach (var arg in commandAttr.NamedArguments)
            {
                if (arg.Key == "Category") category = arg.Value.Value as string ?? "";
                if (arg.Key == "DefaultShortcut") defaultShortcut = arg.Value.Value as string ?? "";
            }

            var menuList = new List<MenuItemInfo>();
            foreach (var attr in menuItems)
            {
                string menuCmdId = attr.ConstructorArguments.Length > 0 ? attr.ConstructorArguments[0].Value as string ?? "" : "";
                string menuPath = attr.ConstructorArguments.Length > 1 ? attr.ConstructorArguments[1].Value as string ?? "" : "";
                int order = 100;

                if (attr.ConstructorArguments.Length > 2)
                    order = Convert.ToInt32(attr.ConstructorArguments[2].Value ?? 100);

                foreach (var arg in attr.NamedArguments)
                {
                    if (arg.Key == "OrderPriority") order = Convert.ToInt32(arg.Value.Value ?? 100);
                }

                menuList.Add(new MenuItemInfo(menuCmdId, menuPath, order));
            }

            string fullyQualifiedName = methodSymbol.ContainingType.ToDisplayString();
            string methodName = methodSymbol.Name;
            bool hasParameter = methodSymbol.Parameters.Length > 0;
            string parameterType = hasParameter ? methodSymbol.Parameters[0].Type.ToDisplayString() : "";

            return new CommandMethodInfo(
                id, displayName, category, defaultShortcut,
                fullyQualifiedName, methodName, hasParameter, parameterType,
                menuList
            );
        }

        private static void GenerateEmptyRegistry(SourceProductionContext spc)
        {
            const string code = @"// <auto-generated />
using System;
using SpanCoder.Contracts;

namespace SpanCoder.Contracts
{
    public static class GeneratedCommandRegistry
    {
        public static readonly CommandDescriptor[] Commands = Array.Empty<CommandDescriptor>();
        public static readonly MenuItemDescriptor[] MenuItems = Array.Empty<MenuItemDescriptor>();

        public static bool Dispatch(string commandId, object context)
        {
            return false;
        }
    }
}
";
            spc.AddSource("GeneratedCommandRegistry.g.cs", SourceText.From(code, Encoding.UTF8));
        }

        private static void GenerateRegistry(SourceProductionContext spc, System.Collections.Immutable.ImmutableArray<CommandMethodInfo> commands)
        {
            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated />");
            sb.AppendLine("using System;");
            sb.AppendLine("using SpanCoder.Contracts;");
            sb.AppendLine();
            sb.AppendLine("namespace SpanCoder.Contracts");
            sb.AppendLine("{");
            sb.AppendLine("    public static class GeneratedCommandRegistry");
            sb.AppendLine("    {");

            // Write Commands Array
            sb.AppendLine("        public static readonly CommandDescriptor[] Commands = new CommandDescriptor[]");
            sb.AppendLine("        {");
            foreach (var cmd in commands)
            {
                sb.AppendLine($"            new CommandDescriptor({EscapeLiteral(cmd.Id)}, {EscapeLiteral(cmd.DisplayName)}, {EscapeLiteral(cmd.Category)}, {EscapeLiteral(cmd.DefaultShortcut)}),");
            }
            sb.AppendLine("        };");
            sb.AppendLine();

            // Write MenuItems Array
            sb.AppendLine("        public static readonly MenuItemDescriptor[] MenuItems = new MenuItemDescriptor[]");
            sb.AppendLine("        {");
            foreach (var cmd in commands)
            {
                foreach (var menu in cmd.MenuItems)
                {
                    sb.AppendLine($"            new MenuItemDescriptor({EscapeLiteral(menu.CommandId)}, {EscapeLiteral(menu.MenuPath)}, {menu.OrderPriority}),");
                }
            }
            sb.AppendLine("        };");
            sb.AppendLine();

            // Write Dispatch Method
            sb.AppendLine("        public static bool Dispatch(string commandId, object context)");
            sb.AppendLine("        {");
            sb.AppendLine("            switch (commandId)");
            sb.AppendLine("            {");

            foreach (var cmd in commands)
            {
                sb.AppendLine($"                case {EscapeLiteral(cmd.Id)}:");
                if (cmd.HasParameter)
                {
                    sb.AppendLine($"                    {cmd.FullyQualifiedClassName}.{cmd.MethodName}(({cmd.ParameterType})context);");
                }
                else
                {
                    sb.AppendLine($"                    {cmd.FullyQualifiedClassName}.{cmd.MethodName}();");
                }
                sb.AppendLine("                    return true;");
            }

            sb.AppendLine("                default:");
            sb.AppendLine("                    return false;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");

            sb.AppendLine("    }");
            sb.AppendLine("}");

            spc.AddSource("GeneratedCommandRegistry.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
        }

        private static PluginClassInfo? GetPluginClassInfo(GeneratorSyntaxContext context)
        {
            var classSyntax = (ClassDeclarationSyntax)context.Node;
            var classSymbol = context.SemanticModel.GetDeclaredSymbol(classSyntax) as INamedTypeSymbol;
            if (classSymbol == null) return null;

            AttributeData? pluginAttr = null;
            var panelAttrs = new List<AttributeData>();
            var settingAttrs = new List<AttributeData>();
            var statusBarAttrs = new List<AttributeData>();

            foreach (var attr in classSymbol.GetAttributes())
            {
                var attrName = attr.AttributeClass?.ToDisplayString();
                if (attrName == "SpanCoder.Contracts.SpanCoderPluginAttribute")
                {
                    pluginAttr = attr;
                }
                else if (attrName == "SpanCoder.Contracts.CustomPanelAttribute")
                {
                    panelAttrs.Add(attr);
                }
                else if (attrName == "SpanCoder.Contracts.SettingAttribute")
                {
                    settingAttrs.Add(attr);
                }
                else if (attrName == "SpanCoder.Contracts.StatusBarItemAttribute")
                {
                    statusBarAttrs.Add(attr);
                }
            }

            if (pluginAttr == null) return null;

            string pluginId = pluginAttr.ConstructorArguments.Length > 0 ? pluginAttr.ConstructorArguments[0].Value as string ?? "" : "";
            string ns = classSymbol.ContainingNamespace is { IsGlobalNamespace: false }
                ? classSymbol.ContainingNamespace.ToDisplayString()
                : "";
            string className = classSymbol.Name;

            var panels = new List<PanelInfo>();
            foreach (var attr in panelAttrs)
            {
                string id = attr.ConstructorArguments.Length > 0 ? attr.ConstructorArguments[0].Value as string ?? "" : "";
                string title = attr.ConstructorArguments.Length > 1 ? attr.ConstructorArguments[1].Value as string ?? "" : "";
                panels.Add(new PanelInfo(id, title));
            }

            var settings = new List<SettingInfo>();
            foreach (var attr in settingAttrs)
            {
                string id = attr.ConstructorArguments.Length > 0 ? attr.ConstructorArguments[0].Value as string ?? "" : "";
                string displayName = attr.ConstructorArguments.Length > 1 ? attr.ConstructorArguments[1].Value as string ?? "" : "";
                string type = attr.ConstructorArguments.Length > 2 ? attr.ConstructorArguments[2].Value as string ?? "string" : "string";
                string defaultValue = attr.ConstructorArguments.Length > 3 ? attr.ConstructorArguments[3].Value as string ?? "" : "";
                settings.Add(new SettingInfo(id, displayName, type, defaultValue));
            }

            var statusBarItems = new List<StatusBarItemInfo>();
            foreach (var attr in statusBarAttrs)
            {
                string id = attr.ConstructorArguments.Length > 0 ? attr.ConstructorArguments[0].Value as string ?? "" : "";
                string text = attr.ConstructorArguments.Length > 1 ? attr.ConstructorArguments[1].Value as string ?? "" : "";
                string tooltip = attr.ConstructorArguments.Length > 2 ? attr.ConstructorArguments[2].Value as string ?? "" : "";
                string commandId = attr.ConstructorArguments.Length > 3 ? attr.ConstructorArguments[3].Value as string ?? "" : "";
                int alignment = attr.ConstructorArguments.Length > 4 ? Convert.ToInt32(attr.ConstructorArguments[4].Value ?? 1) : 1;
                int orderPriority = attr.ConstructorArguments.Length > 5 ? Convert.ToInt32(attr.ConstructorArguments[5].Value ?? 100) : 100;
                statusBarItems.Add(new StatusBarItemInfo(id, text, tooltip, commandId, alignment, orderPriority));
            }

            return new PluginClassInfo(pluginId, ns, className, panels, settings, statusBarItems);
        }

        private static void GeneratePluginHost(
            SourceProductionContext spc,
            PluginClassInfo plugin,
            System.Collections.Immutable.ImmutableArray<CommandMethodInfo> commands,
            string hostClassName,
            string hintName)
        {
            bool hasNamespace = !string.IsNullOrWhiteSpace(plugin.Namespace);
            string indent = hasNamespace ? "    " : "";
            string innerIndent = indent + "    ";

            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated />");
            sb.AppendLine("#nullable enable");
            sb.AppendLine("using System;");
            sb.AppendLine("using System.Buffers;");
            sb.AppendLine("using System.IO;");
            sb.AppendLine("using System.Net.Sockets;");
            sb.AppendLine("using System.Text;");
            sb.AppendLine("using System.Text.Json;");
            sb.AppendLine("using System.Threading;");
            sb.AppendLine("using System.Threading.Tasks;");
            sb.AppendLine("using SpanCoder.Contracts;");
            sb.AppendLine();

            if (hasNamespace)
            {
                sb.AppendLine("namespace " + plugin.Namespace);
                sb.AppendLine("{");
            }

            sb.AppendLine($"{indent}public static class {hostClassName}");
            sb.AppendLine($"{indent}{{");
            sb.AppendLine($"{innerIndent}private const int MaxFrameBytes = 64 * 1024 * 1024;");
            sb.AppendLine($"{innerIndent}private static TcpClient? _client;");
            sb.AppendLine($"{innerIndent}private static NetworkStream? _stream;");
            sb.AppendLine($"{innerIndent}private static readonly object _writeLock = new object();");
            sb.AppendLine();
            sb.AppendLine($"{innerIndent}public static void Start(string[] args)");
            sb.AppendLine($"{innerIndent}{{");
            sb.AppendLine($"{innerIndent}    int port = 0;");
            sb.AppendLine($"{innerIndent}    for (int i = 0; i < args.Length; i++)");
            sb.AppendLine($"{innerIndent}    {{");
            sb.AppendLine($"{innerIndent}        if (args[i] == \"--port\" && i + 1 < args.Length)");
            sb.AppendLine($"{innerIndent}        {{");
            sb.AppendLine($"{innerIndent}            int.TryParse(args[i + 1], out port);");
            sb.AppendLine($"{innerIndent}        }}");
            sb.AppendLine($"{innerIndent}    }}");
            sb.AppendLine();
            sb.AppendLine($"{innerIndent}    if (port == 0)");
            sb.AppendLine($"{innerIndent}    {{");
            sb.AppendLine($"{innerIndent}        Console.WriteLine(\"Usage: plugin --port <port>\");");
            sb.AppendLine($"{innerIndent}        return;");
            sb.AppendLine($"{innerIndent}    }}");
            sb.AppendLine();
            sb.AppendLine($"{innerIndent}    try");
            sb.AppendLine($"{innerIndent}    {{");
            sb.AppendLine($"{innerIndent}        _client = new TcpClient();");
            sb.AppendLine($"{innerIndent}        _client.Connect(\"127.0.0.1\", port);");
            sb.AppendLine($"{innerIndent}        _stream = _client.GetStream();");
            sb.AppendLine($"{innerIndent}    }}");
            sb.AppendLine($"{innerIndent}    catch (Exception ex)");
            sb.AppendLine($"{innerIndent}    {{");
            sb.AppendLine($"{innerIndent}        Console.WriteLine(\"[Plugin] Failed to connect to host: \" + ex.Message);");
            sb.AppendLine($"{innerIndent}        return;");
            sb.AppendLine($"{innerIndent}    }}");
            sb.AppendLine();
            sb.AppendLine($"{innerIndent}    // Send RegisterExtension message");
            sb.AppendLine($"{innerIndent}    SendRegistration();");
            sb.AppendLine();
            sb.AppendLine($"{innerIndent}    // Start Read Loop");
            sb.AppendLine($"{innerIndent}    try");
            sb.AppendLine($"{innerIndent}    {{");
            sb.AppendLine($"{innerIndent}        byte[] headerBuffer = new byte[BinaryMessageSerializer.HeaderSize];");
            sb.AppendLine($"{innerIndent}        while (_client.Connected)");
            sb.AppendLine($"{innerIndent}        {{");
            sb.AppendLine($"{innerIndent}            ReadExactly(_stream, headerBuffer, 0, headerBuffer.Length);");
            sb.AppendLine($"{innerIndent}            if (!BinaryMessageSerializer.TryParseHeader(headerBuffer, out var header))");
            sb.AppendLine($"{innerIndent}                throw new InvalidDataException(\"Invalid header\");");
            sb.AppendLine();
            sb.AppendLine($"{innerIndent}            if (header.Length < BinaryMessageSerializer.HeaderSize || header.Length > MaxFrameBytes)");
            sb.AppendLine($"{innerIndent}                throw new InvalidDataException(\"Invalid frame length: \" + header.Length);");
            sb.AppendLine();
            sb.AppendLine($"{innerIndent}            byte[] payload = new byte[header.Length];");
            sb.AppendLine($"{innerIndent}            Array.Copy(headerBuffer, 0, payload, 0, headerBuffer.Length);");
            sb.AppendLine($"{innerIndent}            if (header.Length > headerBuffer.Length)");
            sb.AppendLine($"{innerIndent}            {{");
            sb.AppendLine($"{innerIndent}                ReadExactly(_stream, payload, headerBuffer.Length, header.Length - headerBuffer.Length);");
            sb.AppendLine($"{innerIndent}            }}");
            sb.AppendLine();
            sb.AppendLine($"{innerIndent}            if (header.Type == MessageTypes.ExecuteExtensionCommand)");
            sb.AppendLine($"{innerIndent}            {{");
            sb.AppendLine($"{innerIndent}                string commandId = BinaryMessageSerializer.ParseExecuteExtensionCommand(payload);");
            sb.AppendLine($"{innerIndent}                DispatchCommand(commandId, null);");
            sb.AppendLine($"{innerIndent}            }}");
            sb.AppendLine($"{innerIndent}            else if (header.Type == MessageTypes.ExecuteExtensionCommandWithContext)");
            sb.AppendLine($"{innerIndent}            {{");
            sb.AppendLine($"{innerIndent}                BinaryMessageSerializer.ParseExecuteExtensionCommandWithContext(payload, out string commandId, out _, out string activeContent);");
            sb.AppendLine($"{innerIndent}                DispatchCommand(commandId, activeContent);");
            sb.AppendLine($"{innerIndent}            }}");
            sb.AppendLine($"{innerIndent}        }}");
            sb.AppendLine($"{innerIndent}    }}");
            sb.AppendLine($"{innerIndent}    catch (Exception ex)");
            sb.AppendLine($"{innerIndent}    {{");
            sb.AppendLine($"{innerIndent}        Console.WriteLine(\"[Plugin] Closed: \" + ex.Message);");
            sb.AppendLine($"{innerIndent}    }}");
            sb.AppendLine($"{innerIndent}}}");
            sb.AppendLine();
            sb.AppendLine($"{innerIndent}private static void ReadExactly(Stream stream, byte[] buffer, int offset, int count)");
            sb.AppendLine($"{innerIndent}{{");
            sb.AppendLine($"{innerIndent}    int total = 0;");
            sb.AppendLine($"{innerIndent}    while (total < count)");
            sb.AppendLine($"{innerIndent}    {{");
            sb.AppendLine($"{innerIndent}        int r = stream.Read(buffer, offset + total, count - total);");
            sb.AppendLine($"{innerIndent}        if (r <= 0) throw new IOException(\"Connection closed\");");
            sb.AppendLine($"{innerIndent}        total += r;");
            sb.AppendLine($"{innerIndent}    }}");
            sb.AppendLine($"{innerIndent}}}");
            sb.AppendLine();
            sb.AppendLine($"{innerIndent}public static void UpdatePanel(string panelId, string content)");
            sb.AppendLine($"{innerIndent}{{");
            sb.AppendLine($"{innerIndent}    if (_stream == null) return;");
            sb.AppendLine($"{innerIndent}    byte[] temp = new byte[BinaryMessageSerializer.HeaderSize + 8 + (panelId.Length + content.Length) * sizeof(char)];");
            sb.AppendLine($"{innerIndent}    int len = BinaryMessageSerializer.WriteUpdateExtensionPanel(temp, panelId, content);");
            sb.AppendLine($"{innerIndent}    lock (_writeLock)");
            sb.AppendLine($"{innerIndent}    {{");
            sb.AppendLine($"{innerIndent}        _stream.Write(temp, 0, len);");
            sb.AppendLine($"{innerIndent}        _stream.Flush();");
            sb.AppendLine($"{innerIndent}    }}");
            sb.AppendLine($"{innerIndent}}}");
            sb.AppendLine();
            sb.AppendLine($"{innerIndent}private static void SendRegistration()");
            sb.AppendLine($"{innerIndent}{{");
            sb.AppendLine($"{innerIndent}    if (_stream == null) return;");
            sb.AppendLine($"{innerIndent}    var bufferWriter = new ArrayBufferWriter<byte>();");
            sb.AppendLine($"{innerIndent}    using (var writer = new Utf8JsonWriter(bufferWriter))");
            sb.AppendLine($"{innerIndent}    {{");
            sb.AppendLine($"{innerIndent}        writer.WriteStartObject();");
            sb.AppendLine($"{innerIndent}        writer.WriteString(\"id\", {EscapeLiteral(plugin.PluginId)});");

            sb.AppendLine($"{innerIndent}        writer.WriteStartArray(\"commands\");");
            for (int i = 0; i < commands.Length; i++)
            {
                var cmd = commands[i];
                sb.AppendLine($"{innerIndent}        writer.WriteStartObject();");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"id\", {EscapeLiteral(cmd.Id)});");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"displayName\", {EscapeLiteral(cmd.DisplayName)});");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"category\", {EscapeLiteral(cmd.Category)});");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"defaultShortcut\", {EscapeLiteral(cmd.DefaultShortcut)});");
                sb.AppendLine($"{innerIndent}        writer.WriteEndObject();");
            }
            sb.AppendLine($"{innerIndent}        writer.WriteEndArray();");

            sb.AppendLine($"{innerIndent}        writer.WriteStartArray(\"menuItems\");");
            for (int i = 0; i < commands.Length; i++)
            {
                var cmd = commands[i];
                foreach (var menu in cmd.MenuItems)
                {
                    sb.AppendLine($"{innerIndent}        writer.WriteStartObject();");
                    sb.AppendLine($"{innerIndent}        writer.WriteString(\"commandId\", {EscapeLiteral(menu.CommandId)});");
                    sb.AppendLine($"{innerIndent}        writer.WriteString(\"menuPath\", {EscapeLiteral(menu.MenuPath)});");
                    sb.AppendLine($"{innerIndent}        writer.WriteNumber(\"orderPriority\", {menu.OrderPriority});");
                    sb.AppendLine($"{innerIndent}        writer.WriteEndObject();");
                }
            }
            sb.AppendLine($"{innerIndent}        writer.WriteEndArray();");

            sb.AppendLine($"{innerIndent}        writer.WriteStartArray(\"panels\");");
            for (int i = 0; i < plugin.Panels.Count; i++)
            {
                var p = plugin.Panels[i];
                sb.AppendLine($"{innerIndent}        writer.WriteStartObject();");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"id\", {EscapeLiteral(p.Id)});");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"title\", {EscapeLiteral(p.Title)});");
                sb.AppendLine($"{innerIndent}        writer.WriteEndObject();");
            }
            sb.AppendLine($"{innerIndent}        writer.WriteEndArray();");

            sb.AppendLine($"{innerIndent}        writer.WriteStartArray(\"languages\");");
            sb.AppendLine($"{innerIndent}        writer.WriteEndArray();");
            sb.AppendLine($"{innerIndent}        writer.WriteStartArray(\"toolbarItems\");");
            sb.AppendLine($"{innerIndent}        writer.WriteEndArray();");

            sb.AppendLine($"{innerIndent}        writer.WriteStartArray(\"settings\");");
            for (int i = 0; i < plugin.Settings.Count; i++)
            {
                var s = plugin.Settings[i];
                sb.AppendLine($"{innerIndent}        writer.WriteStartObject();");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"id\", {EscapeLiteral(s.Id)});");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"displayName\", {EscapeLiteral(s.DisplayName)});");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"type\", {EscapeLiteral(s.Type)});");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"defaultValue\", {EscapeLiteral(s.DefaultValue)});");
                sb.AppendLine($"{innerIndent}        writer.WriteEndObject();");
            }
            sb.AppendLine($"{innerIndent}        writer.WriteEndArray();");

            sb.AppendLine($"{innerIndent}        writer.WriteStartArray(\"statusBarItems\");");
            for (int i = 0; i < plugin.StatusBarItems.Count; i++)
            {
                var s = plugin.StatusBarItems[i];
                sb.AppendLine($"{innerIndent}        writer.WriteStartObject();");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"id\", {EscapeLiteral(s.Id)});");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"text\", {EscapeLiteral(s.Text)});");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"tooltip\", {EscapeLiteral(s.Tooltip)});");
                sb.AppendLine($"{innerIndent}        writer.WriteString(\"commandId\", {EscapeLiteral(s.CommandId)});");
                sb.AppendLine($"{innerIndent}        writer.WriteNumber(\"alignment\", {s.Alignment});");
                sb.AppendLine($"{innerIndent}        writer.WriteNumber(\"orderPriority\", {s.OrderPriority});");
                sb.AppendLine($"{innerIndent}        writer.WriteEndObject();");
            }
            sb.AppendLine($"{innerIndent}        writer.WriteEndArray();");

            sb.AppendLine($"{innerIndent}        writer.WriteEndObject();");
            sb.AppendLine($"{innerIndent}    }}");
            sb.AppendLine();
            sb.AppendLine($"{innerIndent}    string token = Environment.GetEnvironmentVariable(\"SPANCODER_EXT_TOKEN\") ?? \"\";");
            sb.AppendLine($"{innerIndent}    ReadOnlySpan<byte> jsonBytes = bufferWriter.WrittenSpan;");
            sb.AppendLine($"{innerIndent}    byte[] temp = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + token.Length * sizeof(char) + sizeof(int) + jsonBytes.Length];");
            sb.AppendLine($"{innerIndent}    int len = BinaryMessageSerializer.WriteRegisterExtension(temp, token, jsonBytes);");
            sb.AppendLine($"{innerIndent}    lock (_writeLock)");
            sb.AppendLine($"{innerIndent}    {{");
            sb.AppendLine($"{innerIndent}        _stream.Write(temp, 0, len);");
            sb.AppendLine($"{innerIndent}        _stream.Flush();");
            sb.AppendLine($"{innerIndent}    }}");
            sb.AppendLine($"{innerIndent}}}");
            sb.AppendLine();
            sb.AppendLine($"{innerIndent}private static void DispatchCommand(string commandId, string? context = null)");
            sb.AppendLine($"{innerIndent}{{");
            sb.AppendLine($"{innerIndent}    switch (commandId)");
            sb.AppendLine($"{innerIndent}    {{");
            foreach (var cmd in commands)
            {
                sb.AppendLine($"{innerIndent}        case {EscapeLiteral(cmd.Id)}:");
                if (cmd.HasParameter)
                {
                    if (cmd.ParameterType == "string" || cmd.ParameterType == "System.String")
                    {
                        sb.AppendLine($"{innerIndent}            {cmd.FullyQualifiedClassName}.{cmd.MethodName}(context ?? \"\");");
                    }
                    else
                    {
                        sb.AppendLine($"{innerIndent}            {cmd.FullyQualifiedClassName}.{cmd.MethodName}(default({cmd.ParameterType})!);");
                    }
                }
                else
                {
                    sb.AppendLine($"{innerIndent}            {cmd.FullyQualifiedClassName}.{cmd.MethodName}();");
                }
                sb.AppendLine($"{innerIndent}            break;");
            }
            sb.AppendLine($"{innerIndent}    }}");
            sb.AppendLine($"{innerIndent}}}");
            sb.AppendLine($"{indent}}}");

            if (hasNamespace)
            {
                sb.AppendLine("}");
            }

            spc.AddSource(hintName, SourceText.From(sb.ToString(), Encoding.UTF8));
        }

        private static bool ListEquals<T>(List<T> a, List<T> b) where T : IEquatable<T>
        {
            if (ReferenceEquals(a, b)) return true;
            if (a.Count != b.Count) return false;
            return a.SequenceEqual(b);
        }

        private static int ListHashCode<T>(List<T> list)
        {
            unchecked
            {
                int hash = 17;
                foreach (var item in list)
                {
                    hash = hash * 31 + (item?.GetHashCode() ?? 0);
                }
                return hash;
            }
        }
    }

    public sealed class CommandMethodInfo : IEquatable<CommandMethodInfo>
    {
        public string Id { get; }
        public string DisplayName { get; }
        public string Category { get; }
        public string DefaultShortcut { get; }
        public string FullyQualifiedClassName { get; }
        public string MethodName { get; }
        public bool HasParameter { get; }
        public string ParameterType { get; }
        public List<MenuItemInfo> MenuItems { get; }

        public CommandMethodInfo(
            string id, string displayName, string category, string defaultShortcut,
            string className, string methodName, bool hasParameter, string parameterType,
            List<MenuItemInfo> menuItems)
        {
            Id = id;
            DisplayName = displayName;
            Category = category;
            DefaultShortcut = defaultShortcut;
            FullyQualifiedClassName = className;
            MethodName = methodName;
            HasParameter = hasParameter;
            ParameterType = parameterType;
            MenuItems = menuItems;
        }

        public bool Equals(CommandMethodInfo? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return string.Equals(Id, other.Id, StringComparison.Ordinal)
                && string.Equals(DisplayName, other.DisplayName, StringComparison.Ordinal)
                && string.Equals(Category, other.Category, StringComparison.Ordinal)
                && string.Equals(DefaultShortcut, other.DefaultShortcut, StringComparison.Ordinal)
                && string.Equals(FullyQualifiedClassName, other.FullyQualifiedClassName, StringComparison.Ordinal)
                && string.Equals(MethodName, other.MethodName, StringComparison.Ordinal)
                && HasParameter == other.HasParameter
                && string.Equals(ParameterType, other.ParameterType, StringComparison.Ordinal)
                && MenuItems.SequenceEqual(other.MenuItems);
        }

        public override bool Equals(object? obj) => Equals(obj as CommandMethodInfo);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Id ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(DisplayName ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Category ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(DefaultShortcut ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(FullyQualifiedClassName ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(MethodName ?? "");
                hash = hash * 31 + HasParameter.GetHashCode();
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(ParameterType ?? "");
                foreach (var m in MenuItems)
                {
                    hash = hash * 31 + m.GetHashCode();
                }
                return hash;
            }
        }
    }

    public sealed class MenuItemInfo : IEquatable<MenuItemInfo>
    {
        public string CommandId { get; }
        public string MenuPath { get; }
        public int OrderPriority { get; }

        public MenuItemInfo(string commandId, string menuPath, int orderPriority)
        {
            CommandId = commandId;
            MenuPath = menuPath;
            OrderPriority = orderPriority;
        }

        public bool Equals(MenuItemInfo? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return string.Equals(CommandId, other.CommandId, StringComparison.Ordinal)
                && string.Equals(MenuPath, other.MenuPath, StringComparison.Ordinal)
                && OrderPriority == other.OrderPriority;
        }

        public override bool Equals(object? obj) => Equals(obj as MenuItemInfo);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(CommandId ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(MenuPath ?? "");
                hash = hash * 31 + OrderPriority.GetHashCode();
                return hash;
            }
        }
    }

    public sealed class PluginClassInfo : IEquatable<PluginClassInfo>
    {
        public string PluginId { get; }
        public string Namespace { get; }
        public string ClassName { get; }
        public List<PanelInfo> Panels { get; }
        public List<SettingInfo> Settings { get; }
        public List<StatusBarItemInfo> StatusBarItems { get; }

        public PluginClassInfo(string pluginId, string ns, string className, List<PanelInfo> panels, List<SettingInfo> settings, List<StatusBarItemInfo> statusBarItems)
        {
            PluginId = pluginId;
            Namespace = ns;
            ClassName = className;
            Panels = panels;
            Settings = settings;
            StatusBarItems = statusBarItems;
        }

        public bool Equals(PluginClassInfo? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return string.Equals(PluginId, other.PluginId, StringComparison.Ordinal)
                && string.Equals(Namespace, other.Namespace, StringComparison.Ordinal)
                && string.Equals(ClassName, other.ClassName, StringComparison.Ordinal)
                && Panels.SequenceEqual(other.Panels)
                && Settings.SequenceEqual(other.Settings)
                && StatusBarItems.SequenceEqual(other.StatusBarItems);
        }

        public override bool Equals(object? obj) => Equals(obj as PluginClassInfo);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(PluginId ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Namespace ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(ClassName ?? "");
                foreach (var p in Panels) hash = hash * 31 + p.GetHashCode();
                foreach (var s in Settings) hash = hash * 31 + s.GetHashCode();
                foreach (var sb in StatusBarItems) hash = hash * 31 + sb.GetHashCode();
                return hash;
            }
        }
    }

    public sealed class SettingInfo : IEquatable<SettingInfo>
    {
        public string Id { get; }
        public string DisplayName { get; }
        public string Type { get; }
        public string DefaultValue { get; }

        public SettingInfo(string id, string displayName, string type, string defaultValue)
        {
            Id = id;
            DisplayName = displayName;
            Type = type;
            DefaultValue = defaultValue;
        }

        public bool Equals(SettingInfo? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return string.Equals(Id, other.Id, StringComparison.Ordinal)
                && string.Equals(DisplayName, other.DisplayName, StringComparison.Ordinal)
                && string.Equals(Type, other.Type, StringComparison.Ordinal)
                && string.Equals(DefaultValue, other.DefaultValue, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj) => Equals(obj as SettingInfo);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Id ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(DisplayName ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Type ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(DefaultValue ?? "");
                return hash;
            }
        }
    }

    public sealed class StatusBarItemInfo : IEquatable<StatusBarItemInfo>
    {
        public string Id { get; }
        public string Text { get; }
        public string Tooltip { get; }
        public string CommandId { get; }
        public int Alignment { get; }
        public int OrderPriority { get; }

        public StatusBarItemInfo(string id, string text, string tooltip, string commandId, int alignment, int orderPriority)
        {
            Id = id;
            Text = text;
            Tooltip = tooltip;
            CommandId = commandId;
            Alignment = alignment;
            OrderPriority = orderPriority;
        }

        public bool Equals(StatusBarItemInfo? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return string.Equals(Id, other.Id, StringComparison.Ordinal)
                && string.Equals(Text, other.Text, StringComparison.Ordinal)
                && string.Equals(Tooltip, other.Tooltip, StringComparison.Ordinal)
                && string.Equals(CommandId, other.CommandId, StringComparison.Ordinal)
                && Alignment == other.Alignment
                && OrderPriority == other.OrderPriority;
        }

        public override bool Equals(object? obj) => Equals(obj as StatusBarItemInfo);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Id ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Text ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Tooltip ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(CommandId ?? "");
                hash = hash * 31 + Alignment.GetHashCode();
                hash = hash * 31 + OrderPriority.GetHashCode();
                return hash;
            }
        }
    }

    public sealed class PanelInfo : IEquatable<PanelInfo>
    {
        public string Id { get; }
        public string Title { get; }

        public PanelInfo(string id, string title)
        {
            Id = id;
            Title = title;
        }

        public bool Equals(PanelInfo? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return string.Equals(Id, other.Id, StringComparison.Ordinal)
                && string.Equals(Title, other.Title, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj) => Equals(obj as PanelInfo);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Id ?? "");
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Title ?? "");
                return hash;
            }
        }
    }
}
