using System;
using System.IO;
using System.Text;
using SpanCoder.App;
using SpanCoder.Engine;
using SpanCoder.Shell;
using Xunit;

namespace SpanCoder.Tests;

public sealed class SpanCoderWave1SecurityTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _outsideDir;

    public SpanCoderWave1SecurityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "spancoder_w1_" + Guid.NewGuid().ToString("N"));
        _outsideDir = Path.Combine(Path.GetTempPath(), "spancoder_w1_out_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        Directory.CreateDirectory(_outsideDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
        try { if (Directory.Exists(_outsideDir)) Directory.Delete(_outsideDir, recursive: true); } catch { }
    }

    [Fact]
    public void ExtensionManager_RejectsTraversalAndRootedEntryPoints()
    {
        string pluginDir = Path.Combine(_tempDir, "my-plugin");
        Directory.CreateDirectory(pluginDir);

        Assert.False(ExtensionManager.TryResolveContainedEntryPoint(pluginDir, "../../evil.exe", out _));
        Assert.False(ExtensionManager.TryResolveContainedEntryPoint(pluginDir, _outsideDir, out _));
        Assert.False(ExtensionManager.TryResolveContainedEntryPoint(pluginDir, Path.Combine(_outsideDir, "evil.exe"), out _));
        Assert.False(ExtensionManager.TryResolveContainedEntryPoint(pluginDir, "a\0b.dll", out _));
        Assert.True(ExtensionManager.TryResolveContainedEntryPoint(pluginDir, "plugin.dll", out string resolved));
        Assert.StartsWith(SpanCoder.Contracts.PathSafety.ResolveCanonicalPath(pluginDir), resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HtmlPreview_StripsScriptsHandlersAndAddsCsp()
    {
        string malicious = "<script>alert(1)</script><img src=x onerror=\"alert(2)\"><a href=\"javascript:alert(3)\">click</a><iframe src=\"http://evil\"></iframe>";
        string preview = SpanCoder.Extensions.HtmlPreview.Program.GetPreviewContent(malicious);

        Assert.Contains("Content-Security-Policy", preview, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", preview, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror=", preview, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", preview, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<iframe", preview, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Content-Length: 100", true, 100)]
    [InlineData("Content-Length: 16777216", true, 16_777_216)]
    [InlineData("Content-Length: 16777217", false, 0)]
    [InlineData("Content-Length: 0", false, 0)]
    [InlineData("Content-Length: -5", false, 0)]
    [InlineData("Content-Length: notanint", false, 0)]
    [InlineData("Content-Length: 999999999999", false, 0)]
    public void LspClient_TryParseContentLength_EnforcesBounds(string header, bool expectedOk, int expectedLen)
    {
        bool ok = LspClient.TryParseContentLength(header, out int parsed);
        Assert.Equal(expectedOk, ok);
        if (expectedOk) Assert.Equal(expectedLen, parsed);
    }

    [Fact]
    public void EngineHost_TryReadFileContent_DetectsUtf16Bom_AndReportsError()
    {
        string utf16Path = Path.Combine(_tempDir, "utf16.txt");
        const string expected = "Hello UTF-16 世界";
        File.WriteAllText(utf16Path, expected, Encoding.Unicode);

        Assert.True(EngineHost.TryReadFileContent(utf16Path, out var content, out var err), err);
        Assert.Equal(expected, content.ToString());

        // Attempting to read a directory path must return false with an error message (never silent empty doc)
        Assert.False(EngineHost.TryReadFileContent(_tempDir, out _, out string? dirErr));
        Assert.False(string.IsNullOrWhiteSpace(dirErr));
    }

    [Fact]
    public void SidebarFileTree_RejectsTraversalAndInvalidIdentifiers()
    {
        Assert.False(SidebarFileTree.IsSafeProjectIdentifier("."));
        Assert.False(SidebarFileTree.IsSafeProjectIdentifier(".."));
        Assert.False(SidebarFileTree.IsSafeProjectIdentifier("foo..bar"));
        Assert.True(SidebarFileTree.IsSafeProjectIdentifier("My.App_1"));

        Assert.False(SidebarFileTree.TryResolveContainedPath(_tempDir, "../escape.cs", out _));
        Assert.False(SidebarFileTree.TryResolveContainedPath(_tempDir, _outsideDir, out _));
        Assert.True(SidebarFileTree.TryResolveContainedPath(_tempDir, "src/Program.cs", out string safe));
        Assert.StartsWith(SpanCoder.Contracts.PathSafety.ResolveCanonicalPath(_tempDir), safe, StringComparison.OrdinalIgnoreCase);

        Assert.False(SidebarFileTree.IsValidCSharpIdentifier("123Bad"));
        Assert.False(SidebarFileTree.IsValidCSharpIdentifier("Foo { }"));
        Assert.True(SidebarFileTree.IsValidCSharpIdentifier("ValidClass_1"));
    }

    [Theory]
    [InlineData("a\"b.elf")]
    [InlineData("a{b}.elf")]
    [InlineData("a[exec id].elf")]
    [InlineData("a;exit.elf")]
    [InlineData("a$env.elf")]
    [InlineData("a\nb.elf")]
    [InlineData("a\rb.elf")]
    public void HardwareDeploy_BuildOpenOcdProgramCommand_RejectsTclMetacharacters(string prog)
    {
        Assert.Throws<ArgumentException>(() => HardwareDeployWindow.BuildOpenOcdProgramCommand("cmsis-dap.cfg", "rp2040.cfg", prog));
    }

    [Fact]
    public void CoberturaParser_ProhibitsDtd_ConfinesPaths_AndMergesMultiClassHits()
    {
        string dtdXml = "<!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><coverage><packages><package><classes></classes></package></packages></coverage>";
        Assert.Throws<System.Xml.XmlException>(() => CoberturaParser.Parse(dtdXml, _tempDir));

        string multiClassXml = """
            <coverage>
              <packages><package><classes>
                <class filename="../outside.cs"><lines><line number="1" hits="1"/></lines></class>
                <class filename="src/Shared.cs"><lines><line number="10" hits="2"/><line number="11" hits="0"/></lines></class>
                <class filename="src/Shared.cs"><lines><line number="10" hits="0"/><line number="11" hits="3"/><line number="bad" hits="1"/></lines></class>
              </classes></package></packages>
            </coverage>
            """;

        var result = CoberturaParser.Parse(multiClassXml, _tempDir);
        Assert.Single(result);
        string sharedPath = Path.GetFullPath(Path.Combine(_tempDir, "src", "Shared.cs"));
        Assert.True(result.TryGetValue(sharedPath, out var lines));
        Assert.True(lines[10]);
        Assert.True(lines[11]);
    }

    [Fact]
    public void DiffAlgorithm_HandlesLargeFilesWithoutOom()
    {
        string[] left = new string[3000];
        string[] right = new string[3000];
        for (int i = 0; i < 3000; i++)
        {
            left[i] = $"left_{i}";
            right[i] = $"right_{i}";
        }

        var diff = DiffAlgorithm.ComputeDiff(left, right);
        Assert.Equal(6000, diff.Count);
    }
}
