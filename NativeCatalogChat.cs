using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol;

namespace DiskMaster;

record AgentModel(string Id, string Name);
record AgentModelGroup(string Provider, string Name, string? Version, AgentModel[] Models, string? Error = null);
record NativeAgentConnection(string? Version, bool? SignedIn = null, bool? ModelAvailable = null, string? Error = null);
record ChatChunk(string MessageId, string Text);

static class NativeCatalogChat
{
    internal static readonly string[] CodexDisabled = ["shell_tool", "unified_exec", "view_image", "browser_use",
        "image_generation", "apps", "plugins", "hooks", "multi_agent_v2"];
    const string McpName = "diskmaster";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string? Executable(string provider) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(path => path.Trim('"')).Where(Path.IsPathFullyQualified)
            .Select(path => Path.Combine(path, provider + ".exe")).FirstOrDefault(File.Exists);

    public static async Task<AgentModelGroup> ModelsAsync(string provider, string? executable, string directory, CancellationToken token)
    {
        string name = provider == "codex" ? "Codex" : "Claude Code";
        if (executable is null) return new(provider, name, null, [], $"{name} CLI was not found.");
        string? version = null;
        try
        {
            string versionOutput = (await OutputAsync(executable, directory, ["--version"], token)).Trim();
            version = provider == "codex" ? versionOutput.Split(' ').LastOrDefault() : versionOutput.Split(' ')[0];
            if (provider == "claude")
                return new(provider, name, version, [new("", "CLI default"),
                    new("fable", "Fable"), new("opus", "Opus"), new("sonnet", "Sonnet")]);

            using var server = await CodexServer.OpenAsync(executable, directory, [], token);
            var models = new List<AgentModel>();
            string? cursor = null;
            do
            {
                var page = await server.RequestAsync("model/list", cursor is null ? new { } : new { cursor }, token);
                foreach (var row in page.GetProperty("data").EnumerateArray())
                    if (!row.TryGetProperty("hidden", out var hidden) || hidden.ValueKind != JsonValueKind.True)
                        models.Add(new(row.GetProperty("id").GetString()!, String(row, "displayName") ?? row.GetProperty("id").GetString()!));
                cursor = String(page, "nextCursor");
            } while (!string.IsNullOrEmpty(cursor));
            return new(provider, name, version, models.ToArray());
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            string stage = version is null ? $"{name} CLI startup failed." : $"{name} model discovery failed.";
            return new(provider, name, version, [], error is AgentCliException ? $"{stage} {error.Message}" : stage);
        }
    }

    public static async Task<NativeAgentConnection> CheckConnectionAsync(string provider, string? executable, string directory,
        string? model, CancellationToken token)
    {
        var group = await ModelsAsync(provider, executable, directory, token);
        if (executable is null || group.Version is null) return new(null, Error: group.Error);
        bool? available = model is not null && group.Error is null ? group.Models.Any(item => item.Id == model) : null;
        try
        {
            bool signedIn;
            if (provider == "codex")
            {
                var (exit, output, stderr) = await CommandAsync(executable, directory, ["login", "status"], token);
                if (exit != 0 && FailureDetail(output + "\n" + stderr) != "Sign in to the agent CLI.") throw ExitFailure(exit, stderr);
                signedIn = exit == 0;
            }
            else
            {
                var (exit, output, stderr) = await CommandAsync(executable, directory, ["auth", "status", "--json"], token);
                if (exit is not (0 or 1)) throw ExitFailure(exit, stderr);
                using var document = JsonDocument.Parse(output);
                signedIn = document.RootElement.GetProperty("loggedIn").GetBoolean();
            }
            return new(group.Version, signedIn, available, group.Error);
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            const string failed = "Could not check CLI sign-in.";
            return new(group.Version, ModelAvailable: available, Error: error is AgentCliException ? $"{failed} {error.Message}" : failed);
        }
    }

    public static async Task CodexTurnAsync(string executable, string directory, string model, string instructions, string prompt,
        AIFunction[] tools, Action<string> onText, Action<string> onTool, CancellationToken token, Action<ChatChunk>? onMessage = null)
    {
        var messages = new HashSet<string>();
        void Emit(string id, string text)
        {
            if (messages.Add(id) && messages.Count > 1) onText("\n\n");
            onText(text);
            onMessage?.Invoke(new(id, text));
        }
        string[] disabled = await DisabledCodexMcpAsync(executable, directory, token);
        using var server = await CodexServer.OpenAsync(executable, directory, disabled, token);
        var thread = await server.RequestAsync("thread/start", new
        {
            model, cwd = directory, ephemeral = true, approvalPolicy = "never", sandbox = "read-only",
            runtimeWorkspaceRoots = Array.Empty<string>(), environments = Array.Empty<object>(),
            developerInstructions = instructions,
            dynamicTools = tools.Select(tool => new { name = tool.Name, description = tool.Description, inputSchema = tool.JsonSchema, deferLoading = false })
        }, token);
        var sandbox = thread.GetProperty("sandbox");
        if (sandbox.ValueKind != JsonValueKind.Object || String(sandbox, "type") != "readOnly"
            || sandbox.GetProperty("networkAccess").GetBoolean() || String(thread, "approvalPolicy") != "never")
            throw new IOException("Codex did not confirm the catalog-only chat policy.");
        string threadId = thread.GetProperty("thread").GetProperty("id").GetString()!;
        var available = tools.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        int turnId = await server.SendAsync("turn/start", new
        {
            threadId, input = new[] { new { type = "text", text = prompt } }, environments = Array.Empty<object>()
        }, token);
        var streamed = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var message = await server.ReadAsync(token);
            if (server.IsResponse(message, turnId))
            {
                server.Result(message);
                continue;
            }
            string? method = String(message, "method");
            if (method is null) continue;
            if (!message.TryGetProperty("params", out var parameters)) continue;
            if (message.TryGetProperty("id", out var id))
            {
                if (method == "item/tool/call")
                {
                    bool success = false;
                    object? value;
                    try
                    {
                        string name = parameters.GetProperty("tool").GetString()!;
                        if (!available.TryGetValue(name, out var tool))
                            throw new IOException("Use one of DiskMaster's catalog tools.");
                        var arguments = new AIFunctionArguments();
                        foreach (var item in parameters.GetProperty("arguments").EnumerateObject())
                            arguments.Add(item.Name, item.Value.Clone());
                        onTool(name);
                        value = await tool.InvokeAsync(arguments, token);
                        success = true;
                    }
                    catch (Exception error) when (error is IOException or McpException or JsonException or ArgumentException or InvalidOperationException)
                    {
                        value = new { error = error.Message };
                    }
                    await server.WriteAsync(new { id, result = new { success,
                        contentItems = new[] { new { type = "inputText", text = JsonSerializer.Serialize(value, Json) } } } }, token);
                }
                else await server.WriteAsync(new { id, error = new { code = -32601, message = "Only DiskMaster catalog tools are available." } }, token);
                continue;
            }
            if (method == "item/agentMessage/delta" && String(parameters, "delta") is { Length: > 0 } delta)
            {
                streamed.Add(String(parameters, "itemId") ?? "assistant");
                Emit(String(parameters, "itemId") ?? "assistant", delta);
            }
            else if (method == "item/completed")
            {
                var item = parameters.GetProperty("item");
                if (String(item, "type") == "agentMessage" && streamed.Add(String(item, "id") ?? "assistant")
                    && String(item, "text") is { Length: > 0 } text) Emit(String(item, "id") ?? "assistant", text);
            }
            else if (method == "turn/completed")
            {
                var turn = parameters.GetProperty("turn");
                if (String(turn, "status") == "completed") return;
                throw new AgentCliException("Codex did not complete the turn.",
                    turn.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? String(error, "message") : null);
            }
        }
    }

    public static async Task ClaudeTurnAsync(string executable, string directory, string application, string[] mcpArgs, string model,
        string instructions, string prompt, Action<string> onText, Action<string> onTool, CancellationToken token, Action<ChatChunk>? onMessage = null)
    {
        var messages = new HashSet<string>();
        string messageId = Guid.NewGuid().ToString("N");
        void Emit(string text)
        {
            if (messages.Add(messageId) && messages.Count > 1) onText("\n\n");
            onText(text);
            onMessage?.Invoke(new(messageId, text));
        }
        string config = JsonSerializer.Serialize(new { mcpServers = new { diskmaster = new { command = application, args = mcpArgs } } });
        var args = new List<string> { "--print", "--verbose", "--output-format", "stream-json", "--input-format", "stream-json",
            "--include-partial-messages", "--no-session-persistence", "--restricted", "--strict-mcp-config", "--mcp-config", config,
            "--setting-sources", "", "--settings", "{\"disableAllHooks\":true}", "--disable-slash-commands", "--tools", "",
            "--allowedTools", "mcp__diskmaster__*", "--permission-mode", "dontAsk", "--system-prompt", instructions };
        if (model.Length > 0) args.AddRange(["--model", model]);
        using var client = new ClientProcess(executable, directory, args);
        await client.WriteAsync(new { type = "user", message = new { role = "user", content = new[] { new { type = "text", text = prompt } } } }, token);
        client.Input.Close();
        bool streamed = false;
        bool receivedText = false;
        while (true)
        {
            var message = await client.ReadAsync(token);
            switch (String(message, "type"))
            {
                case "system" when String(message, "subtype") == "init":
                    if (message.GetProperty("tools").EnumerateArray().Any(tool => tool.GetString()?.StartsWith("mcp__" + McpName + "__", StringComparison.Ordinal) != true))
                        throw new IOException("Claude Code reported a tool outside DiskMaster's catalog.");
                    break;
                case "stream_event":
                    var detail = message.GetProperty("event");
                    if (String(detail, "type") == "message_start") { streamed = false; messageId = Guid.NewGuid().ToString("N"); }
                    if (String(detail, "type") == "content_block_delta" && String(detail.GetProperty("delta"), "text") is { Length: > 0 } delta)
                    {
                        streamed = receivedText = true;
                        Emit(delta);
                    }
                    break;
                case "assistant":
                    if (!streamed) messageId = Guid.NewGuid().ToString("N");
                    foreach (var block in message.GetProperty("message").GetProperty("content").EnumerateArray())
                    {
                        if (!streamed && String(block, "type") == "text" && String(block, "text") is { Length: > 0 } text)
                        {
                            receivedText = true;
                            Emit(text);
                        }
                        else if (String(block, "type") == "tool_use" && String(block, "name") is { } tool)
                            onTool(tool.StartsWith("mcp__diskmaster__", StringComparison.Ordinal) ? tool["mcp__diskmaster__".Length..] : tool);
                    }
                    break;
                case "result":
                    if (String(message, "subtype") != "success" || message.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True)
                        throw new AgentCliException("Claude Code did not complete the turn.", String(message, "result"));
                    if (!receivedText && String(message, "result") is { Length: > 0 } result) Emit(result);
                    return;
            }
        }
    }

    public static async Task<string[]> DisabledCodexMcpAsync(string executable, string directory, CancellationToken token)
    {
        string output = await OutputAsync(executable, directory, ["mcp", "list", "--json"], token);
        using var list = JsonDocument.Parse(output);
        return list.RootElement.EnumerateArray().Where(server => server.GetProperty("enabled").GetBoolean())
            .Select(server =>
            {
                // Codex validates the transport even for disabled entries.
                string transport = String(server.GetProperty("transport"), "type") switch
                {
                    "stdio" => "command=\"\"",
                    "streamable_http" => "url=\"http://127.0.0.1:1\"",
                    _ => throw new IOException("The installed Codex CLI reported an unsupported MCP transport.")
                };
                return JsonSerializer.Serialize(server.GetProperty("name").GetString()) + "={enabled=false," + transport + "}";
            }).ToArray();
    }

    static async Task<string> OutputAsync(string executable, string directory, string[] args, CancellationToken token)
    {
        var (exit, output, stderr) = await CommandAsync(executable, directory, args, token);
        if (exit != 0) throw ExitFailure(exit, stderr);
        return output;
    }

    static async Task<(int Exit, string Output, string Error)> CommandAsync(string executable, string directory, string[] args,
        CancellationToken token)
    {
        using var process = new ClientProcess(executable, directory, args);
        var output = process.Output.ReadToEndAsync(token);
        await process.Process.WaitForExitAsync(token);
        return (process.Process.ExitCode, await output, await process.Error.WaitAsync(token));
    }

    static AgentCliException ExitFailure(int exit, string stderr) => new($"The agent CLI exited before returning a result (exit code {exit}).", stderr);

    static string? FailureDetail(string? diagnostic)
    {
        if (string.IsNullOrWhiteSpace(diagnostic)) return null;
        string message = diagnostic.ToLowerInvariant();
        if (message.Contains("not logged in") || message.Contains("invalid api key") || message.Contains("authentication required")
            || message.Contains("token has expired") || message.Contains("401 unauthorized")) return "Sign in to the agent CLI.";
        if (message.Contains("unsupported model") || message.Contains("model_not_found") || message.Contains("model not found")
            || message.Contains("do not have access to model") || message.Contains("does not support the model"))
            return "The selected model is unavailable.";
        if (message.Contains("unknown argument") || message.Contains("unexpected argument") || message.Contains("unknown option"))
            return "The installed CLI rejected an option.";
        if (message.Contains("failed to initialize sqlite state runtime")
            && (message.Contains("access is denied") || message.Contains("permission denied") || message.Contains("os error 5")))
            return "The CLI could not access its local state directory.";
        if (message.Contains("connection refused") || message.Contains("network is unreachable") || message.Contains("failed to connect"))
            return "The CLI could not connect.";
        if (message.Contains("rate limit exceeded") || message.Contains("insufficient_quota")) return "The provider's usage limit was reached.";
        return null;
    }

    sealed class AgentCliException(string summary, string? diagnostic) : IOException(
        FailureDetail(diagnostic) is { } reason ? $"{summary} {reason}" : summary);

    static string? String(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    sealed class CodexServer(ClientProcess client) : IDisposable
    {
        int id;
        public static async Task<CodexServer> OpenAsync(string executable, string directory, string[] mcpOverrides, CancellationToken token)
        {
            var args = new List<string> { "app-server", "--stdio", "-c", "web_search=\"disabled\"",
                "-c", "mcp_servers={" + string.Join(",", mcpOverrides) + "}" };
            foreach (string feature in CodexDisabled) args.AddRange(["--disable", feature]);
            var server = new CodexServer(new(executable, directory, args));
            try
            {
                await server.RequestAsync("initialize", new { clientInfo = new { name = "diskmaster", title = "DiskMaster", version = "1.0" },
                    capabilities = new { experimentalApi = true } }, token);
                await server.WriteAsync(new { method = "initialized", @params = new { } }, token);
                return server;
            }
            catch { server.Dispose(); throw; }
        }
        public async Task<int> SendAsync(string method, object parameters, CancellationToken token)
        {
            int key = ++id;
            await WriteAsync(new { id = key, method, @params = parameters }, token);
            return key;
        }
        public async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken token)
        {
            int key = await SendAsync(method, parameters, token);
            while (true)
            {
                var message = await ReadAsync(token);
                if (IsResponse(message, key)) return Result(message);
                if (message.TryGetProperty("id", out var call))
                    await WriteAsync(new { id = call, error = new { code = -32601, message = "This request is unavailable." } }, token);
            }
        }
        public bool IsResponse(JsonElement message, int key) => !message.TryGetProperty("method", out _)
            && message.TryGetProperty("id", out var responseId) && responseId.ValueKind == JsonValueKind.Number && responseId.GetInt32() == key;
        public JsonElement Result(JsonElement message) => message.TryGetProperty("result", out var result) ? result
            : throw new AgentCliException("Codex rejected the request.",
                message.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? String(error, "message") : null);
        public Task WriteAsync(object value, CancellationToken token) => client.WriteAsync(value, token);
        public Task<JsonElement> ReadAsync(CancellationToken token) => client.ReadAsync(token);
        public void Dispose() => client.Dispose();
    }

    sealed class ClientProcess : IDisposable
    {
        public Process Process { get; }
        public StreamReader Output => Process.StandardOutput;
        public StreamWriter Input => Process.StandardInput;
        public Task<string> Error { get; }
        public ClientProcess(string executable, string directory, IEnumerable<string> args)
        {
            var start = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 };
            foreach (string arg in args) start.ArgumentList.Add(arg);
            Process = System.Diagnostics.Process.Start(start) ?? throw new IOException("Could not start the agent CLI.");
            Error = Process.StandardError.ReadToEndAsync();
        }
        public async Task WriteAsync(object value, CancellationToken token)
        {
            await Input.WriteLineAsync(JsonSerializer.Serialize(value, Json).AsMemory(), token);
            await Input.FlushAsync(token);
        }
        public async Task<JsonElement> ReadAsync(CancellationToken token)
        {
            while (await Output.ReadLineAsync(token) is { } line)
            {
                if (!line.StartsWith('{')) continue;
                using var document = JsonDocument.Parse(line);
                return document.RootElement.Clone();
            }
            try
            {
                await Process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(2), token);
                throw ExitFailure(Process.ExitCode, await Error.WaitAsync(TimeSpan.FromSeconds(2), token));
            }
            catch (TimeoutException) { throw new AgentCliException("The agent CLI closed its response stream before returning a result.", null); }
        }
        public void Dispose()
        {
            try { if (!Process.HasExited) { Process.Kill(entireProcessTree: true); Process.WaitForExit(2000); } }
            catch (InvalidOperationException) { }
            finally { Process.Dispose(); }
        }
    }
}
