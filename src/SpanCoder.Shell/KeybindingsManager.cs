using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SpanCoder.Contracts;

namespace SpanCoder.Shell
{
    public static class KeybindingsManager
    {
        private static readonly string KeybindingsFilePath = GetDefaultKeybindingsFilePath();
        private static readonly Dictionary<string, string> _customBindings = new(StringComparer.OrdinalIgnoreCase);

        public static event Action? KeybindingsChanged;

        static KeybindingsManager()
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SPANCODER_KEYBINDINGS_PATH")))
            {
                try
                {
                    if (File.Exists(KeybindingsFilePath))
                    {
                        File.Delete(KeybindingsFilePath);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    SpanCoderDiagnostics.LogWarning($"[KeybindingsManager] Failed deleting custom keybindings file '{KeybindingsFilePath}': {ex.Message}");
                }
            }
            Load();
        }

        private static string GetDefaultKeybindingsFilePath()
        {
            string? envPath = Environment.GetEnvironmentVariable("SPANCODER_KEYBINDINGS_PATH");
            if (!string.IsNullOrWhiteSpace(envPath))
            {
                return envPath;
            }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SpanCoder",
                "keybindings.json"
            );
        }

        public static string GetShortcut(string commandId, string defaultShortcut)
        {
            if (_customBindings.TryGetValue(commandId, out var custom))
            {
                return custom;
            }
            return defaultShortcut;
        }

        public static void SetShortcut(string commandId, string gesture)
        {
            if (string.IsNullOrEmpty(gesture))
            {
                _customBindings.Remove(commandId);
            }
            else
            {
                _customBindings[commandId] = gesture;
            }
            Save();
            KeybindingsChanged?.Invoke();
        }

        public static void ResetShortcut(string commandId)
        {
            if (_customBindings.Remove(commandId))
            {
                Save();
                KeybindingsChanged?.Invoke();
            }
        }

        public static bool HasCustomShortcut(string commandId)
        {
            return _customBindings.ContainsKey(commandId);
        }

        public static void Load()
        {
            try
            {
                _customBindings.Clear();
                if (!File.Exists(KeybindingsFilePath)) return;
                string json = File.ReadAllText(KeybindingsFilePath);
                using var doc = JsonDocument.Parse(json);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    _customBindings[prop.Name] = prop.Value.ToString();
                }
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[KeybindingsManager] Failed to load keybindings: {ex.Message}");
            }
        }

        public static void Save()
        {
            try
            {
                string? dir = Path.GetDirectoryName(KeybindingsFilePath);
                if (dir != null && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                using var stream = new MemoryStream();
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    foreach (var kvp in _customBindings)
                    {
                        writer.WriteString(kvp.Key, kvp.Value);
                    }
                    writer.WriteEndObject();
                }

                File.WriteAllText(KeybindingsFilePath, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[KeybindingsManager] Failed to save keybindings: {ex.Message}");
            }
        }
        public static string NormalizeShortcut(string shortcut)
        {
            if (string.IsNullOrEmpty(shortcut)) return shortcut;

            if (shortcut.EndsWith("+/"))
            {
                return shortcut.Substring(0, shortcut.Length - 1) + "Oem2";
            }
            if (shortcut == "/")
            {
                return "Oem2";
            }
            if (shortcut.Length > 2 && shortcut[^1] == '/' && shortcut[^2] == '+')
            {
                return shortcut.Substring(0, shortcut.Length - 1) + "Oem2";
            }
            return shortcut;
        }
    }
}
