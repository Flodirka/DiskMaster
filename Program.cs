using System.Text.Json;

namespace DiskMaster;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--mcp")
        {
            AgentMcp.RunAsync(new(AgentWorkspace.DefaultDirectory)).GetAwaiter().GetResult();
            return;
        }
        if (args is ["--health-mcp", string payload])
        {
            var request = JsonSerializer.Deserialize<AgentScanRequest>(Convert.FromBase64String(payload))
                ?? throw new IOException("Invalid DiskMaster scan request.");
            AgentMcp.RunAsync(new(AgentWorkspace.DefaultDirectory), request).GetAwaiter().GetResult();
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new WebForm(new LocalStorageSource()));
    }
}
