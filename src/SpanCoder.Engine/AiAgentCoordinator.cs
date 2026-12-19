using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SpanCoder.Contracts;

namespace SpanCoder.Engine
{
    public class AiAgentCoordinator
    {
        private static readonly HttpClient SharedHttpClient = new();
        private readonly LlmClient _llmClient;
        private readonly Action<byte[]> _sendResponse;
        private readonly AiToolsRegistry _toolsRegistry;
        private readonly string? _settingsPathOverride;
        private CancellationTokenSource? _activeCts;
        private readonly object _lock = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingApprovals = new();

        public AiAgentCoordinator(Action<byte[]> sendResponse, string? settingsPath = null, string? workspaceRoot = null)
        {
            _llmClient = new LlmClient(SharedHttpClient);
            _sendResponse = sendResponse;
            _settingsPathOverride = settingsPath;
            _toolsRegistry = new AiToolsRegistry(workspaceRoot);
        }

        public void StartRequest(string requestJson)
        {
            lock (_lock)
            {
                // Abort any active loop; its finally block disposes its own CTS
                _activeCts?.Cancel();
                var requestCts = new CancellationTokenSource();
                _activeCts = requestCts;

                foreach (var tcs in _pendingApprovals.Values)
                {
                    tcs.TrySetCanceled();
                }
                _pendingApprovals.Clear();

                Task.Run(() => RunAgentLoopAsync(requestJson, requestCts));
            }
        }

        public void StopActiveRequest()
        {
            lock (_lock)
            {
                if (_activeCts != null)
                {
                    _activeCts.Cancel();
                    _activeCts = null;
                }
                SpanCoderDiagnostics.LogInformation("[AiAgentCoordinator] Stop requested. Agent loop terminated.");

                foreach (var tcs in _pendingApprovals.Values)
                {
                    tcs.TrySetCanceled();
                }
                _pendingApprovals.Clear();
            }
        }

        public void HandleToolApproval(string json)
        {
            try
            {
                var msg = JsonSerializer.Deserialize<ToolApprovalMessage>(json, ContractsJsonContext.Default.ToolApprovalMessage);
                if (msg != null && _pendingApprovals.TryGetValue(msg.ToolCallId, out var tcs))
                {
                    tcs.TrySetResult(msg.Approved);
                }
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[AiAgentCoordinator] Error handling tool approval: {ex.Message}", ex);
            }
        }

        private async Task RunAgentLoopAsync(string requestJson, CancellationTokenSource requestCts)
        {
            CancellationToken token = requestCts.Token;
            try
            {
                var request = JsonSerializer.Deserialize<AiChatRequest>(requestJson, ContractsJsonContext.Default.AiChatRequest);
                if (request == null)
                {
                    if (!token.IsCancellationRequested) SendError("Error: Failed to deserialize AiChatRequest.");
                    return;
                }

                string apiKey = GetApiKeyForProvider(request.Provider);
                if (string.IsNullOrEmpty(apiKey) && !request.Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase))
                {
                    if (!token.IsCancellationRequested) SendError($"Error: API Key is not configured for provider '{request.Provider}'. Go to Tools -> Options -> AI Settings to configure.");
                    return;
                }

                // 1. Build initial LLM Messages list
                var messages = new List<LlmRequestMessage>();

                // A. Add System Prompt
                messages.Add(new LlmRequestMessage
                {
                    Role = "system",
                    Content = GetSystemPrompt(request.YoloMode)
                });

                // B. Add Chat History
                foreach (var msg in request.History)
                {
                    var llmMsg = new LlmRequestMessage
                    {
                        Role = msg.Role,
                        Content = msg.Content,
                        ToolCallId = msg.ToolCallId,
                        Name = msg.ToolName
                    };
                    messages.Add(llmMsg);
                }

                // C. Add User Request
                messages.Add(new LlmRequestMessage
                {
                    Role = "user",
                    Content = request.Prompt
                });

                int loopCount = 0;
                const int maxLoops = 15; // Safeguard against infinite loops

                while (!token.IsCancellationRequested && loopCount < maxLoops)
                {
                    loopCount++;
                    SendToolProgress("agent_loop", $"iteration_{loopCount}", "running", $"Starting agent loop iteration {loopCount}...");

                    // 2. Call LLM
                    var tools = AiToolsRegistry.GetToolsDefinition();
                    var response = await _llmClient.SendChatRequestAsync(
                        request.Provider,
                        request.Model,
                        apiKey,
                        messages,
                        tools,
                        token
                    ).ConfigureAwait(false);

                    if (token.IsCancellationRequested) return;

                    if (response == null || response.Choices.Count == 0)
                    {
                        SendError("Error: LLM returned an empty or failed response.");
                        return;
                    }

                    var choice = response.Choices[0];
                    var assistantMsg = choice.Message;

                    var assistantHistoryMsg = new LlmRequestMessage
                    {
                        Role = "assistant",
                        Content = string.IsNullOrEmpty(assistantMsg.Content) ? null : assistantMsg.Content,
                        ToolCalls = assistantMsg.ToolCalls
                    };
                    messages.Add(assistantHistoryMsg);

                    // 3. Handle assistant text response
                    if (!string.IsNullOrEmpty(assistantMsg.Content))
                    {
                        SendTextToken(assistantMsg.Content);
                    }

                    // 4. Handle assistant tool calls
                    if (assistantMsg.ToolCalls != null && assistantMsg.ToolCalls.Count > 0)
                    {
                        foreach (var toolCall in assistantMsg.ToolCalls)
                        {
                            if (token.IsCancellationRequested) return;

                            string toolName = toolCall.Function.Name;
                            string args = toolCall.Function.Arguments;

                            SpanCoderDiagnostics.LogInformation($"[AiAgent] Executing tool '{toolName}' with arguments: {args}");

                            // Run tool (require approval for commands, file writes, and builds when not in YoloMode)
                            string toolOutput;
                            bool requiresApproval = toolName is "execute_terminal_command" or "write_file" or "edit_file_replace" or "run_build_and_test";
                            if (requiresApproval && !request.YoloMode)
                            {
                                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                                _pendingApprovals[toolCall.Id] = tcs;
                                using var cancelReg = token.Register(() => tcs.TrySetCanceled(token));

                                SendToolProgress(toolCall.Id, toolName, "pending_approval", $"Tool '{toolName}' requires approval: {args}");

                                bool approved = false;
                                try
                                {
                                    approved = await tcs.Task.ConfigureAwait(false);
                                }
                                finally
                                {
                                    _pendingApprovals.TryRemove(toolCall.Id, out _);
                                }

                                if (token.IsCancellationRequested) return;

                                if (approved)
                                {
                                    SendToolProgress(toolCall.Id, toolName, "running", $"Executing {toolName}...");
                                    toolOutput = await _toolsRegistry.ExecuteToolInstanceAsync(toolName, args, token).ConfigureAwait(false);
                                }
                                else
                                {
                                    toolOutput = "Error: Execution rejected by the user.";
                                }
                            }
                            else
                            {
                                toolOutput = await _toolsRegistry.ExecuteToolInstanceAsync(toolName, args, token).ConfigureAwait(false);
                            }

                            if (token.IsCancellationRequested) return;

                            if (toolOutput.StartsWith("Error:", StringComparison.OrdinalIgnoreCase))
                            {
                                SendToolProgress(toolCall.Id, toolName, "failed", toolOutput);
                            }
                            else
                            {
                                SendToolProgress(toolCall.Id, toolName, "completed", toolOutput);
                            }

                            // Append tool output message to context
                            messages.Add(new LlmRequestMessage
                            {
                                Role = "tool",
                                Content = toolOutput,
                                ToolCallId = toolCall.Id,
                                Name = toolName
                            });
                        }
                    }
                    else
                    {
                        // No tool calls returned, agent is done
                        SendDone();
                        return;
                    }
                }

                if (!token.IsCancellationRequested && loopCount >= maxLoops)
                {
                    SendError("Error: Maximum autonomous loop iteration limit (15) reached to prevent runaway usage.");
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Stopped cleanly by user/next request; never emit stale error packets
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    SendError($"Error in agent loop: {ex.Message}");
                }
            }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_activeCts, requestCts))
                    {
                        _activeCts = null;
                    }
                }
                requestCts.Dispose();
            }
        }

        private string GetApiKeyForProvider(string provider)
        {
            // Read configured API Key from settings.json
            string settingsFile = GetSettingsFilePath();
            if (!File.Exists(settingsFile)) return "";

            try
            {
                string json = File.ReadAllText(settingsFile);
                using var doc = JsonDocument.Parse(json);
                string key = $"ai.{provider.ToLower()}.apikey";
                string encryptedKey = "";
                if (doc.RootElement.TryGetProperty(key, out var keyProp))
                {
                    encryptedKey = keyProp.GetString() ?? "";
                }
                else if (doc.RootElement.TryGetProperty("values", out var vals))
                {
                    if (vals.TryGetProperty(key, out var keyPropNested))
                    {
                        encryptedKey = keyPropNested.GetString() ?? "";
                    }
                }

                return DpapiHelper.Decrypt(encryptedKey);
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogWarning($"[AiAgentCoordinator] Failed reading API key for '{provider}' from '{settingsFile}': {ex.Message}", ex);
            }

            return "";
        }

        private string GetSettingsFilePath()
        {
            if (!string.IsNullOrWhiteSpace(_settingsPathOverride))
            {
                return _settingsPathOverride;
            }
            string? envPath = Environment.GetEnvironmentVariable("SPANCODER_SETTINGS_PATH");
            if (!string.IsNullOrWhiteSpace(envPath))
            {
                return envPath;
            }
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "SpanCoder", "settings.json");
        }

        private string GetSystemPrompt(bool yoloMode)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("You are SpanCoder AI, an elite autonomous software engineering agent embedded inside the developer's IDE.");
            sb.AppendLine("Your goal is to solve the developer's request by calling your registered tools.");
            sb.AppendLine("Guidelines:");
            sb.AppendLine("1. EXPLORE: If you do not know the codebase structure, call list_workspace_files to see the available files, and search_grep to locate code definitions.");
            sb.AppendLine("2. PRECISE EDITS: Never overwrite entire files if you are only modifying a few lines. Use edit_file_replace to target specific lines with exact indentation matches.");
            sb.AppendLine("3. COMPILE & VERIFY: Always verify your changes compile and pass tests by calling run_build_and_test. Never assume your edits compile. If errors occur, read the logs, edit files to fix them, and re-test.");
            sb.AppendLine("4. TERMINAL CAPABILITY: You have direct access to execute_terminal_command. Use it for database migrations, tool installations, git staging, or running scripts.");
            if (yoloMode)
            {
                sb.AppendLine("5. YOLO DEV MODE: You are authorized to run terminal commands and modify files completely autonomously. Move fast and fix things yourself.");
            }
            else
            {
                sb.AppendLine("5. CONFIRMATION: The user expects updates on your steps, but you should run your plans autonomously. For high-risk actions, explain them briefly first.");
            }
            return sb.ToString();
        }

        #region Helpers to send Socket TCP Packets

        private void SendTextToken(string token)
        {
            var res = new AiChatResponse { TextToken = token };
            SendResponsePacket(MessageTypes.AiChatResponse, res);
        }

        private void SendError(string error)
        {
            var res = new AiChatResponse { Error = error, IsDone = true };
            SendResponsePacket(MessageTypes.AiChatResponse, res);
        }

        private void SendDone()
        {
            var res = new AiChatResponse { IsDone = true };
            SendResponsePacket(MessageTypes.AiChatResponse, res);
        }

        private void SendToolProgress(string callId, string name, string status, string output)
        {
            var ev = new AiToolExecutionEvent
            {
                ToolName = name,
                Arguments = callId, // Using args field to map tool call ID
                Status = status,
                Output = output
            };
            SendResponsePacket(MessageTypes.AiToolExecutionEvent, ev);
        }

        public void SetWorkspaceRoot(string workspaceRoot) => _toolsRegistry.SetWorkspaceRoot(workspaceRoot);

        private void SendResponsePacket<T>(byte type, T payload)
        {
            try
            {
                string json = JsonSerializer.Serialize(payload, typeof(T), ContractsJsonContext.Default);
                byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize + 8 + json.Length * sizeof(char)];
                int len = BinaryMessageSerializer.WriteStringPayload(buffer, type, json);
                
                byte[] finalBuffer = new byte[len];
                Array.Copy(buffer, 0, finalBuffer, 0, len);
                _sendResponse(finalBuffer);
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[AiAgentCoordinator] Error sending response packet: {ex.Message}", ex);
            }
        }

        #endregion
    }

    #region Context for Contracts JSON (Native AOT Safe)
    [JsonSerializable(typeof(AiChatRequest))]
    [JsonSerializable(typeof(AiChatResponse))]
    [JsonSerializable(typeof(AiToolExecutionEvent))]
    [JsonSerializable(typeof(AiMessage))]
    [JsonSerializable(typeof(List<AiMessage>))]
    [JsonSerializable(typeof(ToolApprovalMessage))]
    public partial class ContractsJsonContext : JsonSerializerContext
    {
    }
    #endregion
}
