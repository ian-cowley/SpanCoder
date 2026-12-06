using System;
using System.IO;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Headless;
using SpanCoder.App;

[assembly: AvaloniaTestApplication(typeof(SpanCoder.Tests.TestAppBuilder))]
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace SpanCoder.Tests
{
    public static class TestAppBuilder
    {
        [ModuleInitializer]
        internal static void InitTestEnvironment()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SPANCODER_SETTINGS_PATH")))
            {
                Environment.SetEnvironmentVariable(
                    "SPANCODER_SETTINGS_PATH",
                    Path.Combine(Path.GetTempPath(), $"spancoder_test_settings_{Environment.ProcessId}.json"));
            }
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SPANCODER_KEYBINDINGS_PATH")))
            {
                Environment.SetEnvironmentVariable(
                    "SPANCODER_KEYBINDINGS_PATH",
                    Path.Combine(Path.GetTempPath(), $"spancoder_test_keybindings_{Environment.ProcessId}.json"));
            }
        }

        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<SpanCoder.App.App>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions
                {
                    UseHeadlessDrawing = false
                });
    }
}
