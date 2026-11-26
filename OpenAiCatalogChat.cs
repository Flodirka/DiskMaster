using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using ModelContextProtocol;

namespace DiskMaster;

record ChatEndpoint(string BaseUrl, string Model, string? ApiKey)
{
    public Uri Completions()
    {
        if (!Uri.TryCreate(BaseUrl.Trim().TrimEnd('/') + "/chat/completions", UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0
            || string.IsNullOrWhiteSpace(Model))
            throw new IOException("Enter an HTTP or HTTPS API base URL and a model name.");
        return uri;
    }
}

record ChatFunctionCall(string Name, string Arguments);
record ChatToolCall(string Id, string Type, ChatFunctionCall Function);
record CatalogChatMessage(string Role, string? Content,
    [property: JsonPropertyName("tool_calls")] ChatToolCall[]? ToolCalls = null,
    [property: JsonPropertyName("tool_call_id")] string? ToolCallId = null);

sealed class OpenAiCatalogChat(HttpClient http)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task TestAsync(ChatEndpoint endpoint, CancellationToken token)
    {
        var tool = AIFunctionFactory.Create(() => "ok", "diskmaster_connection_test", "Report whether tool calling works.");
        var response = await CompleteAsync(endpoint, [new("user", "Call diskmaster_connection_test now.")], [tool], false, null, token);
        if (response.ToolCalls is not [{ Function.Name: "diskmaster_connection_test" }])
            throw new IOException("The endpoint responded without the expected tool call. Test a model that supports function tools.");
    }

    public async Task TurnAsync(ChatEndpoint endpoint, List<CatalogChatMessage> history, AIFunction[] tools,
        string prompt, Action<string> onText, Action<string> onTool, CancellationToken token, Action<ChatChunk>? onMessage = null)
    {
        var available = tools.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        history.Add(new("user", prompt));
        bool wroteText = false;
        for (int turn = 0; turn < 64; turn++)
        {
            token.ThrowIfCancellationRequested();
            string messageId = Guid.NewGuid().ToString("N");
            bool first = true;
            var reply = await CompleteAsync(endpoint, history, tools, true, text =>
            {
                if (first && wroteText) onText("\n\n");
                first = false; wroteText = true;
                onText(text);
                onMessage?.Invoke(new(messageId, text));
            }, token);
            history.Add(reply);
            if (reply.ToolCalls is not { Length: > 0 }) return;
            foreach (var call in reply.ToolCalls)
            {
                token.ThrowIfCancellationRequested();
                object? result;
                try
                {
                    if (!available.TryGetValue(call.Function.Name, out var tool))
                        throw new IOException("Use one of the supplied DiskMaster tools.");
                    using var arguments = JsonDocument.Parse(call.Function.Arguments);
                    if (arguments.RootElement.ValueKind != JsonValueKind.Object)
                        throw new IOException("Tool arguments must be a JSON object.");
                    onTool(tool.Name);
                    var values = new AIFunctionArguments();
                    foreach (var arg in arguments.RootElement.EnumerateObject())
                        values.Add(arg.Name, arg.Value.Clone());
                    result = await tool.InvokeAsync(values, token);
                }
                catch (Exception error) when (error is JsonException or IOException or McpException or ArgumentException)
                {
                    result = new { error = error.Message };
                }
                history.Add(new("tool", JsonSerializer.Serialize(result, Json), ToolCallId: call.Id));
            }
        }
        throw new IOException("This turn reached its tool-call limit. Send a follow-up to continue the assessment.");
    }

    async Task<CatalogChatMessage> CompleteAsync(ChatEndpoint endpoint, List<CatalogChatMessage> messages, AIFunction[] tools,
        bool stream, Action<string>? onText, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.Completions());
        if (!string.IsNullOrWhiteSpace(endpoint.ApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey.Trim());
        request.Content = JsonContent.Create(new
        {
            model = endpoint.Model.Trim(), messages, stream,
            tools = tools.Select(tool => new { type = "function", function = new
            {
                name = tool.Name, description = tool.Description, parameters = tool.JsonSchema
            } })
        }, options: Json);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
            throw new IOException($"The endpoint returned HTTP {(int)response.StatusCode}.");
        using var body = await response.Content.ReadAsStreamAsync(token);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
        {
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: token);
            var reply = document.RootElement.GetProperty("choices")[0].GetProperty("message")
                .Deserialize<CatalogChatMessage>(Json) ?? throw new IOException("The endpoint returned an empty response.");
            if (reply.Role != "assistant" || (string.IsNullOrEmpty(reply.Content) && reply.ToolCalls is not { Length: > 0 }))
                throw new IOException("The endpoint returned an empty or invalid assistant response.");
            if (reply.Content is { Length: > 0 }) onText?.Invoke(reply.Content);
            return reply;
        }

        using var reader = new StreamReader(body);
        var content = new StringBuilder();
        var calls = new SortedDictionary<int, CallParts>();
        bool finished = false;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data == "[DONE]")
            {
                finished = true;
                break;
            }
            using var document = JsonDocument.Parse(data);
            if (!document.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) continue;
            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
            {
                if (reason.GetString() == "length") throw new IOException("The model ran out of output tokens.");
                finished = true;
            }
            if (!choice.TryGetProperty("delta", out var delta)) continue;
            if (delta.TryGetProperty("content", out var chunk) && chunk.GetString() is { Length: > 0 } text)
            {
                content.Append(text);
                onText?.Invoke(text);
            }
            if (!delta.TryGetProperty("tool_calls", out var chunkCalls) || chunkCalls.ValueKind != JsonValueKind.Array) continue;
            foreach (var call in chunkCalls.EnumerateArray())
            {
                int index = call.GetProperty("index").GetInt32();
                if (!calls.TryGetValue(index, out var parts)) calls.Add(index, parts = new());
                if (call.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } value) parts.Id = value;
                if (!call.TryGetProperty("function", out var function)) continue;
                if (function.TryGetProperty("name", out var name) && name.GetString() is { } method) parts.Name.Append(method);
                if (function.TryGetProperty("arguments", out var args) && args.GetString() is { } json) parts.Arguments.Append(json);
            }
        }
        if (!finished || (content.Length == 0 && calls.Count == 0)
            || calls.Values.Any(call => call.Id.Length == 0 || call.Name.Length == 0))
            throw new IOException("The endpoint interrupted the response.");
        return new("assistant", content.Length > 0 ? content.ToString() : null,
            calls.Count == 0 ? null : calls.Values.Select(call => new ChatToolCall(call.Id, "function",
                new(call.Name.ToString(), call.Arguments.ToString()))).ToArray());
    }

    sealed class CallParts
    {
        public string Id = "";
        public readonly StringBuilder Name = new();
        public readonly StringBuilder Arguments = new();
    }
}
