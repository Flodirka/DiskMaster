using System.Text.Json;

namespace DiskMaster;

static class NativeChatFixture
{
    public static bool Run(string[] args)
    {
        if (args is ["--version"])
        {
            Console.WriteLine("Fixture CLI 1.0");
            return true;
        }
        if (args is ["mcp", "list", "--json"])
        {
            Console.WriteLine("""
                [
                  {"name":"external","enabled":true,"transport":{"type":"stdio","command":"fixture-local"}},
                  {"name":"remote","enabled":true,"transport":{"type":"streamable_http","url":"https://fixture.invalid/private"}},
                  {"name":"off","enabled":false,"transport":{"type":"stdio","command":"fixture-off"}}
                ]
                """);
            return true;
        }
        if (args is ["login", "status"])
        {
            bool signedIn = Path.GetFileName(Environment.CurrentDirectory) != "signed-out";
            Console.Error.WriteLine(signedIn ? "Logged in using ChatGPT" : "Not logged in");
            Environment.ExitCode = signedIn ? 0 : 1;
            return true;
        }
        if (args is ["auth", "status", "--json"])
        {
            bool signedIn = Path.GetFileName(Environment.CurrentDirectory) != "signed-out";
            Write(new { loggedIn = signedIn });
            Environment.ExitCode = signedIn ? 0 : 1;
            return true;
        }
        if (args.FirstOrDefault() == "app-server")
        {
            Codex(args);
            return true;
        }
        if (args.FirstOrDefault() == "--print")
        {
            Claude(args);
            return true;
        }
        return false;
    }

    static void Codex(string[] args)
    {
        string config = args.Single(arg => arg.StartsWith("mcp_servers=", StringComparison.Ordinal));
        if (config != "mcp_servers={}" &&
            config != """mcp_servers={"external"={enabled=false,command=""},"remote"={enabled=false,url="http://127.0.0.1:1"}}""")
        {
            Console.Error.WriteLine("Error: invalid transport");
            Environment.ExitCode = 1;
            return;
        }
        using var initialize = Read();
        Check(initialize.RootElement.GetProperty("method").GetString() == "initialize", "No Codex handshake");
        Write(new { id = 1, result = new { } });
        using var initialized = Read();
        Check(initialized.RootElement.GetProperty("method").GetString() == "initialized", "Missing initialized notification");
        using var second = Read();
        if (second.RootElement.GetProperty("method").GetString() == "model/list")
        {
            if (Path.GetFileName(Environment.CurrentDirectory) == "state-unavailable")
            {
                Console.Error.WriteLine("Error: failed to initialize sqlite state runtime. Access is denied. Authorization: fixture-secret");
                Environment.ExitCode = 1;
                return;
            }
            Write(new { id = 2, result = new { data = new[] { new { id = "fixture-codex", displayName = "Fixture Codex" } } } });
            return;
        }
        Check(config != "mcp_servers={}", "External MCP was not disabled");
        Check(args.Contains("shell_tool") && args.Contains("unified_exec"), "Built-in Codex execution was not disabled");
        var thread = second.RootElement.GetProperty("params");
        if (thread.GetProperty("model").GetString() == "fixture-unsupported")
        {
            Console.Error.WriteLine("Unsupported model. Authorization: Bearer fixture-secret");
            Environment.ExitCode = 2;
            return;
        }
        Check(thread.GetProperty("model").GetString() == "fixture-codex"
            && thread.GetProperty("environments").GetArrayLength() == 0
            && thread.GetProperty("runtimeWorkspaceRoots").GetArrayLength() == 0
            && thread.GetProperty("dynamicTools").EnumerateArray().Any(tool => tool.GetProperty("name").GetString() == "diskmaster_find_files"),
            "Codex thread settings escaped the catalog scope");
        Write(new { id = 2, result = new { thread = new { id = "fixture" }, sandbox = new { type = "readOnly", networkAccess = false }, approvalPolicy = "never" } });
        using var turn = Read();
        Check(turn.RootElement.GetProperty("method").GetString() == "turn/start"
            && turn.RootElement.GetProperty("params").GetProperty("environments").GetArrayLength() == 0, "Missing turn isolation");
        Write(new { id = 3, result = new { turn = new { id = "turn" } } });
        Write(new { id = "invalid", method = "item/tool/call", @params = new { tool = "unknown_tool", arguments = new { } } });
        using var denial = Read();
        Check(!denial.RootElement.GetProperty("result").GetProperty("success").GetBoolean(), "The client allowed an unknown tool");
        string prompt = turn.RootElement.GetProperty("params").GetProperty("input")[0].GetProperty("text").GetString()!;
        string query = prompt.Contains("visible-fixture.txt", StringComparison.Ordinal) ? "visible-fixture.txt" : "hidden.txt";
        Write(new { id = "catalog", method = "item/tool/call", @params = new { tool = "diskmaster_find_files", arguments = new { query } } });
        using var result = Read();
        var toolResult = result.RootElement.GetProperty("result");
        Check(toolResult.GetProperty("success").GetBoolean()
            && toolResult.GetProperty("contentItems")[0].GetProperty("text").GetString()!.Contains(query, StringComparison.Ordinal),
            "The native Codex tool did not receive indexed results");
        Write(new { method = "item/agentMessage/delta", @params = new { itemId = "progress", delta = "Codex progress." } });
        Write(new { method = "item/completed", @params = new { item = new { id = "progress", type = "agentMessage", text = "Codex progress." } } });
        Write(new { method = "item/agentMessage/delta", @params = new { itemId = "reply", delta = "Codex indexed reply." } });
        Write(new { method = "item/completed", @params = new { item = new { id = "reply", type = "agentMessage", text = "Codex indexed reply." } } });
        Write(new { method = "turn/completed", @params = new { turn = new { status = "completed" } } });
    }

    static void Claude(string[] args)
    {
        Check(args.Contains("--restricted") && args.Contains("--strict-mcp-config") && args.Contains("--tools")
            && args[Array.IndexOf(args, "--tools") + 1] == "" && args[Array.IndexOf(args, "--model") + 1] == "sonnet",
            "Claude CLI flags or model changed");
        using var request = Read();
        Check(request.RootElement.GetProperty("type").GetString() == "user", "Claude did not receive a chat turn");
        Write(new { type = "system", subtype = "init", tools = new[] { "mcp__diskmaster__diskmaster_find_files" } });
        Write(new { type = "stream_event", @event = new { type = "message_start" } });
        Write(new { type = "stream_event", @event = new { type = "content_block_delta", delta = new { text = "Claude progress." } } });
        Write(new { type = "assistant", message = new { content = new[] { new { type = "text", text = "Claude progress." } } } });
        Write(new { type = "stream_event", @event = new { type = "message_start" } });
        Write(new { type = "stream_event", @event = new { type = "content_block_delta", delta = new { text = "Claude indexed reply." } } });
        Write(new { type = "assistant", message = new { content = new[] {
            new { type = "tool_use", name = "mcp__diskmaster__diskmaster_find_files", text = "" },
            new { type = "text", name = "", text = "Claude indexed reply." }
        } } });
        Write(new { type = "result", subtype = "success", is_error = false, result = "Claude indexed reply." });
    }

    static JsonDocument Read() => JsonDocument.Parse(Console.ReadLine() ?? throw new IOException("CLI input ended before a full request."));
    static void Write(object data) => Console.WriteLine(JsonSerializer.Serialize(data));
    static void Check(bool condition, string error) { if (!condition) throw new IOException(error); }
}
