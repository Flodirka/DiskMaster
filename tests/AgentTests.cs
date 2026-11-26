using Microsoft.Data.Sqlite;
using System.Net;
using System.Text;
using System.Text.Json;

namespace DiskMaster;

static class AgentTests
{
    public static AgentWorkspace Prepare(string root)
    {
        Directory.CreateDirectory(root);
        string incoming = Directory.CreateDirectory(Path.Combine(root, "Работа")).FullName;
        string outside = Directory.CreateDirectory(Path.Combine(root, "Личное")).FullName;
        string outgoing = Directory.CreateDirectory(Path.Combine(root, "Архив")).FullName;
        Directory.CreateDirectory(Path.Combine(incoming, "Проект А"));
        File.WriteAllText(Path.Combine(incoming, "Проект А", "исходник.txt"), "test source");
        File.WriteAllText(Path.Combine(incoming, "дубль.txt"), "test source");
        File.WriteAllText(Path.Combine(outside, "hidden.txt"), "must stay private");
        var workspace = new AgentWorkspace(Path.Combine(root, "data"));
        var storage = new StorageInfo(root, root, StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, null, null);
        workspace.Catalog.Scan(new LocalStorageSource(), storage, null, CancellationToken.None);
        workspace.SetFolders([incoming.ToUpperInvariant(), outgoing]);
        var duplicates = Duplicates.Find(workspace.Catalog, CancellationToken.None);
        workspace.Archive.Save("duplicates", "Проверка", "Завершена", duplicates);
        return workspace;
    }

    public static (AgentWorkspace Workspace, AgentScanRequest Request) PrepareScan(string root)
    {
        string nestedReview = Directory.CreateDirectory(Path.Combine(root, "folder-review-fixture", "inner")).FullName;
        File.WriteAllText(Path.Combine(nestedReview, "indexed.txt"), "Indexed fixture for folder reconciliation.");
        var workspace = Prepare(root);
        workspace.SetFolders([]);
        string secondRoot = Directory.CreateDirectory(Path.Combine(root, "second-source")).FullName;
        File.WriteAllText(Path.Combine(secondRoot, "second.txt"), "second source");
        var second = new StorageInfo(secondRoot, secondRoot, StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, null, null);
        workspace.Catalog.Scan(new LocalStorageSource(), second, null, CancellationToken.None);
        var cloud = new StorageInfo("rclone:scan-fixture", "scan-fixture:", StorageCapabilities.LogicalSize, QuotaKind.CloudAccount, 1000, 900);
        workspace.Catalog.Scan(new FixtureCloud(new IndexedFile("scan-fixture:folder/cloud.txt", "cloud.txt", 100, null, DateTimeOffset.UtcNow)),
            cloud, null, CancellationToken.None);
        workspace.Catalog.SaveSummary("quota:" + cloud.Id, "1", cloud);
        var local = new StorageInfo(root, root, StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, 1000, 500);
        workspace.Catalog.SaveSummary("recycle:" + local.Id, "1", new RecycleSnapshot(50, 1));
        var library = new ProjectLibrary(workspace.DirectoryPath);
        library.SetCleanupMark(new(cloud.Id, "scan-fixture:folder/cloud.txt", false), true);
        return (workspace, new("fixture-request", "codex", "organize", null, "health", [local], true));
    }

    static void VerifyScanDraft(string root)
    {
        var (workspace, request) = PrepareScan(root);
        using (var reader = new SqliteConnection($"Data Source={Path.Combine(workspace.DirectoryPath, "catalog.sqlite")};Pooling=False;Default Timeout=1"))
        {
            reader.Open();
            using var command = reader.CreateCommand();
            command.CommandText = "SELECT id FROM files";
            using var rows = command.ExecuteReader();
            Check(rows.Read(), "Fixture has a live SQLite reader");
            using var writer = new SqliteConnection(reader.ConnectionString);
            writer.Open();
            using var change = writer.CreateCommand();
            change.CommandText = "INSERT INTO summaries(kind,version,payload) VALUES ('parallel-test','1',X'')";
            Check(change.ExecuteNonQuery() == 1, "A catalog write commits independently of an open reader");
        }
        var source = workspace.Catalog.Search("hidden.txt", "", 0).Single();
        var cloud = workspace.Catalog.Search("cloud.txt", "", 0).Single();
        var folderProjection = workspace.FolderIndexes.Open(source.StorageId, "");
        Check(folderProjection.Files == workspace.Catalog.Status().Single(item => item.Id == source.StorageId).Files
            && folderProjection.Children.Any(path => path.EndsWith("Личное\\", StringComparison.Ordinal))
            && Directory.GetFiles(Path.Combine(workspace.DirectoryPath, "indexes"), "index.md", SearchOption.AllDirectories).Length == 1
            && !Directory.GetFiles(root, "index.md").Any(), "Folder index is linked, lazy, and stored in app data");
        var page = workspace.Catalog.Page(null, 0);
        Check(page.Files.Any(file => file.Id == cloud.Id) && workspace.Catalog.Page(page.Revision, 2_000_000).Files.Count == 0,
            "Indexed cloud and local files are available through an uncapped cursor");
        var changedFolder = workspace.Catalog.GetFolderKey(source.StorageId, Path.GetDirectoryName(source.Path)!);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var coverage = workspace.Catalog.Status().Select(item => new PlanCoverage(item.Id, item.Files,
            "Fixture category and folder review", Guid.NewGuid().ToString("N"))).ToArray();
        SavedAgentDraft Save(AgentScanRequest target, object submission) => AgentPlanContract.Save(workspace, target,
            JsonSerializer.SerializeToElement(submission, json), (sourceId, revision, evidence) => revision == page.Revision
                && coverage.Any(item => item.Source == sourceId && item.EvidenceId == evidence)
                ? new(evidence, sourceId, workspace.Catalog.GetFolderKey(sourceId, "").Path, null, null,
                    workspace.Catalog.Status().Single(item => item.Id == sourceId).Files, true, true) : null, CancellationToken.None);
        var input = new PlanSubmission(AgentPlanContract.Version, page.Revision, request.Mode, "Reorganize indexed documents", 0, coverage,
            [new("move", "Place the document in its project folder", FileId: source.Id, RelativePath: "Sorted/hidden.txt")]);
        var strict = Save(request, input);
        var draft = workspace.Archive.Load<AgentPlan>(strict.DraftId, AgentPlans.Kind);
        Check(draft.ProposedMoves is [{ } strictMove] && strictMove.Path == source.Path,
            "The structured contract resolves the exact indexed path");
        Reject(() => Save(request, input with { Coverage = [] }),
            "A draft must account for every source");
        Reject(() => Save(request, input with { Coverage = coverage.Select(item => item with { EvidenceId = null }).ToArray() }),
            "Matching file counts alone cannot support an assessment");
        Reject(() => Save(request, input with { Coverage = coverage.Select(item => item with { EvidenceId = Guid.NewGuid().ToString("N") }).ToArray() }),
            "Fabricated evidence references cannot support an assessment");
        Reject(() => Save(request, new { suggestions = new[] { "Generic comment" } }),
            "A prose-only draft does not validate");
        Reject(() => Save(request, input with
            { Actions = [new("move", "File ID out of date", FileId: long.MaxValue, RelativePath: "Sorted/test.txt")] }),
            "A stale file ID does not validate");
        Reject(() => Save(request, input with
            { Actions = [new("move", "Cloud move", FileId: cloud.Id, RelativePath: "cloud.txt")] }),
            "Cloud metadata remains visible but cannot be submitted as a local move");
        Reject(() => Save(request, input with
            { Actions = [new("move", "Path escapes", FileId: source.Id, RelativePath: "../hidden.txt")] }),
            "Move proposals cannot escape the destination later chosen in DiskMaster");
        var duplicate = workspace.Archive.Load<DuplicateReport>(workspace.Archive.Latest("duplicates")!.Id, "duplicates")
            .Groups.First(group => group.LocalExact).Files;
        var recycle = input with
        {
            Mode = "space",
            Goal = "Recycle a verified duplicate",
            Actions = [new("recycle_duplicate", "Keep the project copy", FileId: duplicate[0].Id, KeepFileId: duplicate[1].Id)]
        };
        var cleanupRequest = request with { Mode = "space", Id = "strict-cleanup" };
        var cleanupResult = Save(cleanupRequest, recycle);
        var savedCleanup = workspace.Archive.Load<AgentPlan>(cleanupResult.DraftId, AgentPlans.Kind);
        var chatPlan = Save(request with { Mode = "chat", Id = "freeform" }, recycle);
        Check(chatPlan.RecycleActions == 1 && workspace.Archive.CurrentPlan()?.Id == chatPlan.DraftId
            && workspace.Archive.Find(cleanupResult.DraftId) is null, "The chat uses the selected cleanup mode and replaces the current draft");
        Reject(() => Save(request, recycle),
            "A targeted reorganization request cannot silently switch to cleanup");
        Check(savedCleanup.Evidence?.Actions is [{ Keeper: not null }] && File.Exists(duplicate[0].Path), "Cleanup uses the same contract and preserves a verified keeper");
        Reject(() => Save(cleanupRequest, recycle with
            { Actions = [recycle.Actions[0] with { KeepFileId = source.Id }] }),
            "A same-catalog file is insufficient evidence to recycle a duplicate");
        VerifyApiChat(workspace, request with { Id = "api-fixture" }, input).GetAwaiter().GetResult();
        VerifyNativeChat(workspace, request).GetAwaiter().GetResult();
        string disposable = Path.Combine(root, "folder-review-fixture");
        string nested = Path.Combine(disposable, "inner");
        var reviewFolder = workspace.Catalog.GetFolderKey(source.StorageId, disposable);
        Check(workspace.FolderIndexes.Open(source.StorageId, nested).Files == 1, "The removed folder has cached indexed descendants");
        var remoteFolder = workspace.Catalog.GetFolderKey(cloud.StorageId, "scan-fixture:folder/");
        File.Delete(Path.Combine(nested, "indexed.txt"));
        Directory.Delete(nested);
        Directory.Delete(disposable);
        var mixed = savedCleanup with { Evidence = savedCleanup.Evidence! with { Actions =
            [new("review", "Check local folder", null, reviewFolder, null), new("review", "Check cloud file", cloud, null, null),
             new("review", "Check cloud folder", null, remoteFolder, null)] } };
        var mixedReview = AgentPlanReview.RefreshAsync(workspace, mixed, CancellationToken.None, (_, path, _) =>
            path == cloud.Path ? Task.FromResult<(bool, IndexedFile?)?>((false, new(path, cloud.Name, cloud.Size + 1, null, null)))
                : throw new IOException("Remote offline")).GetAwaiter().GetResult();
        Check(mixedReview.Evidence?.Actions.Select(action => action.State).SequenceEqual(
            [AgentMoveState.AlreadyAbsent, AgentMoveState.Changed, AgentMoveState.Unavailable]) == true
            && workspace.Catalog.Get(cloud.Id)?.Size == cloud.Size + 1
            && !workspace.FolderIndexes.Open(source.StorageId, nested).Exists,
            "Plan review distinguishes removed local folders, changed cloud files and unavailable cloud folders and refreshes changed cloud metadata");
        File.Delete(duplicate[0].Path);
        var reviewed = AgentPlanReview.RefreshAsync(workspace, savedCleanup, CancellationToken.None).GetAwaiter().GetResult();
        Check(reviewed.Evidence?.Actions is [{ State: AgentMoveState.AlreadyAbsent }] && workspace.Catalog.Get(duplicate[0].Id) is null
            && File.Exists(duplicate[1].Path), "Manual removal is reconciled with the index and the retained copy survives");
        long chatEntry = workspace.Archive.Save(ReportArchive.ChatKind, "Fixture chat", "fixture-model", new { });
        Check(workspace.Archive.List(0, ReportArchive.ChatKind).Single().Id == chatEntry
            && workspace.Archive.List(0).All(entry => entry.Id != chatEntry), "Chat history stays separate from plan and scan history");
        var unchangedFolder = workspace.Catalog.GetFolderKey(source.StorageId, Path.Combine(root, "Работа"));
        Check(workspace.Access().Folders.Length == 0 && workspace.Catalog.Status().Count == 3,
            "Scan analysis starts without folder grants and includes multiple local and cloud sources");
        string target = Path.Combine(root, "Архив");
        string destination = Path.Combine(target, "Sorted", "hidden.txt");
        Check(draft.Items.Length == 0 && draft.ProposedMoves is [{ } proposed] && proposed.Path == source.Path
            && File.Exists(source.Path) && !File.Exists(destination), "Agent output is a proposal with no executable moves or filesystem changes");
        long id = workspace.Archive.Save(AgentPlans.Kind, "Scan draft", "Draft", draft);
        workspace.Archive.Save(AgentPlans.Kind, "Other draft", "Draft", savedCleanup with { Request = savedCleanup.Request! with { ScanRequestId = "other-request" } });
        var received = workspace.Archive.FindScanDraft(request.Id, 0);
        Check(received?.Id == id && workspace.Archive.FindScanDraft(request.Id, id) is null,
            "DiskMaster matches a draft by request ID even if a newer, unrelated draft exists");

        var plan = AgentPlans.PreviewScanMoves(workspace, received!.Value.Plan, target);
        Check(plan.Items is [{ State: AgentMoveState.Ready }] && plan.Items[0].Destination == destination
            && File.Exists(source.Path) && !File.Exists(destination), "DiskMaster creates a verified preview after choosing a destination");
        var access = new AgentAccess(plan.Revision, plan.LocalFolders!, plan.ScanSources);
        var moved = AgentTransfer.Execute(plan.Items[0], access, 0, CancellationToken.None);
        Check(moved.State == AgentMoveState.Moved && File.Exists(destination) && !File.Exists(source.Path),
            "DiskMaster executes the confirmed move from an indexed source without folder grants");
        workspace.Catalog.RecordMove(source.Id, destination, source.StorageId);
        Check(workspace.FolderIndexes.Open(source.StorageId, changedFolder.Path).Files == 0
            && workspace.Catalog.GetFolderKey(source.StorageId, unchangedFolder.Path) == unchangedFolder,
            "Folder refresh follows the affected paths and preserves the sibling revision");
        Reject(() => workspace.Catalog.Page(page.Revision, 1), "Cursor detects catalog updates");
        Reject(() => AgentPlans.PreviewScanMoves(workspace, plan with { Items = [moved] }, target),
            "A completed plan cannot be reset by changing its destination");
        Console.WriteLine("PASS: full catalog and lazy folder indexes, shared plan validation, API tool calling, manual deletion review and verified move");
    }

    static async Task VerifyNativeChat(AgentWorkspace workspace, AgentScanRequest request)
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "Tests.exe");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var codex = await NativeCatalogChat.ModelsAsync("codex", executable, workspace.DirectoryPath, timeout.Token);
        var claude = await NativeCatalogChat.ModelsAsync("claude", executable, workspace.DirectoryPath, timeout.Token);
        Check(codex.Models is [{ Id: "fixture-codex" }] && claude.Models.Any(model => model.Id == "sonnet"), "Both native providers list their models");
        var connected = await NativeCatalogChat.CheckConnectionAsync("codex", executable, workspace.DirectoryPath, "fixture-codex", timeout.Token);
        var unknownModel = await NativeCatalogChat.CheckConnectionAsync("codex", executable, workspace.DirectoryPath, "unknown", timeout.Token);
        string signedOutFolder = Directory.CreateDirectory(Path.Combine(workspace.DirectoryPath, "signed-out")).FullName;
        var signedOut = await NativeCatalogChat.CheckConnectionAsync("claude", executable, signedOutFolder, "", timeout.Token);
        var signedOutCodex = await NativeCatalogChat.CheckConnectionAsync("codex", executable, signedOutFolder, "fixture-codex", timeout.Token);
        var missing = await NativeCatalogChat.CheckConnectionAsync("codex", null, workspace.DirectoryPath, null, timeout.Token);
        string inaccessible = Directory.CreateDirectory(Path.Combine(workspace.DirectoryPath, "state-unavailable")).FullName;
        var localState = await NativeCatalogChat.CheckConnectionAsync("codex", executable, inaccessible, "fixture-codex", timeout.Token);
        Check(localState is { SignedIn: true, ModelAvailable: null, Error: not null }
            && localState.Error.Contains("could not access its local state directory") && !localState.Error.Contains("fixture-secret"),
            "Settings reports unavailable CLI state without showing stderr");
        Check(connected is { Version: "1.0", SignedIn: true, ModelAvailable: true, Error: null }
            && unknownModel is { SignedIn: true, ModelAvailable: false }
            && signedOut is { SignedIn: false, ModelAvailable: true }
            && signedOutCodex is { SignedIn: false, ModelAvailable: true }
            && missing is { Version: null, Error: not null }, "Connection checks distinguish sign-in, model availability and a missing CLI");
        var tools = new AgentMcp.AgentScanMcp(workspace, request).Functions();
        var text = new StringBuilder();
        var calls = new List<string>();
        var chunks = new List<ChatChunk>();
        await NativeCatalogChat.CodexTurnAsync(executable, workspace.DirectoryPath, "fixture-codex", "Use the catalog", "Find hidden.txt",
            tools, delta => text.Append(delta), calls.Add, timeout.Token, chunks.Add);
        await NativeCatalogChat.ClaudeTurnAsync(executable, workspace.DirectoryPath, executable, ["--health-agent-fixture", workspace.DirectoryPath],
            "sonnet", "Use the catalog", "Find hidden.txt", delta => text.Append(delta), calls.Add, timeout.Token, chunks.Add);
        Check(chunks.Select(chunk => chunk.MessageId).Distinct().Count() == 4
            && chunks.Select(chunk => chunk.Text).SequenceEqual(["Codex progress.", "Codex indexed reply.", "Claude progress.", "Claude indexed reply."]),
            "Progress and final messages keep distinct IDs without duplicated completion text");
        Check(text.ToString() == "Codex progress.\n\nCodex indexed reply.Claude progress.\n\nClaude indexed reply." && calls.SequenceEqual(["diskmaster_find_files", "diskmaster_find_files"]),
            "Both native CLIs stream text and report catalog tool calls without duplicate text");
        string? failure = null;
        try
        {
            await NativeCatalogChat.CodexTurnAsync(executable, workspace.DirectoryPath, "fixture-unsupported", "", "",
                tools, _ => { }, _ => { }, timeout.Token);
        }
        catch (IOException error) { failure = error.Message; }
        Check(failure is not null && failure.Contains("model is unavailable") && failure.Contains("exit code 2")
            && !failure.Contains("fixture-secret"), "An early CLI exit identifies the cause and does not echo stderr");
        Console.WriteLine("PASS: Codex and Claude model discovery, catalog-only tools and in-app streaming through CLI fixtures");
    }

    static async Task VerifyApiChat(AgentWorkspace workspace, AgentScanRequest request, PlanSubmission input)
    {
        using var handler = new FixtureChatProvider(input);
        using var http = new HttpClient(handler);
        var client = new OpenAiCatalogChat(http);
        var endpoint = new ChatEndpoint("http://127.0.0.1:11434/v1", "fixture", null);
        await client.TestAsync(endpoint, CancellationToken.None);
        var history = new List<CatalogChatMessage>();
        var tools = new AgentMcp.AgentScanMcp(workspace, request).Functions();
        var output = new StringBuilder();
        var chunks = new List<ChatChunk>();
        await client.TurnAsync(endpoint, history, tools, "Draft a plan", text => output.Append(text), _ => { }, CancellationToken.None, chunks.Add);
        Check(chunks.Select(chunk => chunk.MessageId).Distinct().Count() == 2
            && output.ToString() == "Catalog assessed.\n\nDraft ready." && history.Any(item => item.Role == "tool" && item.Content!.Contains("hidden.txt"))
            && history.Any(item => item.Role == "tool" && item.Content!.Contains("supplied DiskMaster tools"))
            && workspace.Archive.FindScanDraft(request.Id, 0)?.Plan.Evidence is { SchemaVersion: AgentPlanContract.Version, Observations.Length: 3 },
            "API chat can query the catalog, rejects unlisted tools, and saves a valid shared draft");
    }

    sealed class FixtureChatProvider(PlanSubmission plan) : HttpMessageHandler
    {
        int requestCount;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(request.RequestUri?.AbsolutePath == "/v1/chat/completions", "Provider uses the configured API base URL");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var messages = body.RootElement.GetProperty("messages");
            var tools = body.RootElement.GetProperty("tools");
            Check(!tools.EnumerateArray().Any(item => item.GetProperty("function").GetProperty("name").GetString() == "filesystem"), "Only catalog actions are advertised");
            return ++requestCount switch
            {
                1 => Reply(Call("test", "diskmaster_connection_test", "{}")),
                2 => Reply([Call("search", "diskmaster_find_files", """{"query":"hidden.txt"}"""), Call("blocked", "filesystem", "{}"),
                    .. plan.Coverage.Select((entry, i) => Call($"source{i}", "diskmaster_analyze", JsonSerializer.Serialize(new { source = entry.Source })))]),
                3 => new(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { message = new
                    {
                        role = "assistant", content = "Catalog assessed.", tool_calls = new[] {
                            Call("plan", "diskmaster_save_draft", JsonSerializer.Serialize(new { plan = ObserveSources(messages) },
                                new JsonSerializerOptions(JsonSerializerDefaults.Web))) }
                    } } } }), Encoding.UTF8, "application/json")
                },
                4 => new(HttpStatusCode.OK)
                {
                    Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"Draft \"}}]}\n\n"
                        + "data: {\"choices\":[{\"delta\":{\"content\":\"ready.\"}}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
                },
                _ => throw new Exception("Unexpected chat request")
            };
        }

        PlanSubmission ObserveSources(JsonElement messages)
        {
            var replies = messages.EnumerateArray().Where(item => item.GetProperty("role").GetString() == "tool")
                .ToDictionary(item => item.GetProperty("tool_call_id").GetString()!, item => item.GetProperty("content").GetString()!);
            return plan with { Coverage = plan.Coverage.Select((entry, i) =>
            {
                using var observation = JsonDocument.Parse(replies[$"source{i}"]);
                return entry with { EvidenceId = observation.RootElement.GetProperty("evidenceId").GetString() };
            }).ToArray() };
        }

        static object Call(string id, string name, string arguments) => new { id, type = "function", function = new { name, arguments } };

        static HttpResponseMessage Reply(params object[] calls) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { role = "assistant", tool_calls = calls } } }
            }), Encoding.UTF8, "application/json")
        };
    }

    public static void Run()
    {
        string root = Path.Combine(Environment.CurrentDirectory, ".diskmaster-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var workspace = Prepare(root);
            var access = workspace.Access();
            string incoming = access.Folders[0];
            string outgoing = access.Folders[1];
            var index = workspace.IndexFor(incoming)!;
            var rows = workspace.Catalog.Search("", "", 0, index.Id, incoming + '\\', ignorePathCase: true);
            Check(rows.Count == 2 && rows.All(file => AgentPaths.Within(file.Path, incoming)), "Agent search stays within a selected folder with Unicode and different case");
            var folders = workspace.Catalog.Browse(index.Id, incoming + '\\', false, 0, ignorePathCase: true);
            Check(folders.Count == 2 && folders.Any(folder => folder.Directory && folder.Name == "Проект А"), "Agent browse returns one row for a project folder");

            var source = rows.Single(file => file.Name == "исходник.txt");
            var outside = workspace.Catalog.Search("hidden.txt", "", 0).Single();
            var library = new ProjectLibrary(workspace.DirectoryPath);
            var project = library.Create("Проект А");
            var fileLink = new ProjectEntry(index.Id, source.Path, false);
            var folderLink = new ProjectEntry(index.Id, incoming + '\\', true);
            library.Add(project.Id, [fileLink, folderLink, fileLink]);
            library.SetCleanupMark(fileLink, true);
            library.SetCleanupMark(folderLink, true);
            library.SetCleanupMark(fileLink, true);
            Check(library.CleanupMarks().SequenceEqual([fileLink, folderLink]) && File.Exists(source.Path),
                "Cleanup stores file and folder marks without removing either item");
            Check(library.Read().Single().Entries.SequenceEqual([fileLink, folderLink]) && File.Exists(source.Path),
                "Virtual project groups existing files and folders without creating or moving them");
            library.Rename(project.Id, "Материалы");
            Check(library.Read().Single().Name == "Материалы", "Virtual project name persists");
            Reject(() => AgentPlans.Create(workspace, "organize", "Outside", [new(outside.Id, 1, "test", "hidden.txt")], [], 0), "Outside files cannot enter plans");
            Reject(() => AgentPlans.Create(workspace, "organize", "Escape", [new(source.Id, 1, "test", "../hidden.txt")], [], 0), "Destination is confined to its selected folder");
            Reject(() => AgentPlans.Create(workspace, "space", "Rename", [new(source.Id, 1, "test", "different.txt")], [], 0), "Space mode preserves names");

            var space = AgentPlans.Create(workspace, "space", "Free space", [new(source.Id, 1, "test")], [], 0);
            Check(space.Items is [{ State: AgentMoveState.Blocked }] &&
                  space.Items[0].Destination.EndsWith(@"РАБОТА\Проект А\исходник.txt", StringComparison.OrdinalIgnoreCase),
                "Space mode preserves project structure and rejects a move that cannot free space");

            string destination = Path.Combine(outgoing, "Материалы", source.Name);
            var plan = AgentPlans.Create(workspace, "organize", "Organize project", [new(source.Id, 1, "test", "Материалы/исходник.txt")],
                ["Проверить дубликаты."], 0);
            Check(plan.Items is [{ State: AgentMoveState.Ready }] && plan.Suggestions.Length == 1 && plan.Items[0].Destination == destination,
                "Organize mode previews an exact path and additional suggestions");
            long id = workspace.Archive.Save(AgentPlans.Kind, "План", "Черновик", plan);
            var stored = workspace.Archive.Load<AgentPlan>(id, AgentPlans.Kind);
            Check(workspace.Archive.Latest(AgentPlans.Kind)?.Id == id && stored.Items.SequenceEqual(plan.Items),
                "Draft round trips through report history with no file writes");

            var move = stored.Items.Single();
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllText(destination, "existing");
            Reject(() => AgentTransfer.Execute(move, access, 0, CancellationToken.None), "Existing destination blocks execution");
            Check(File.ReadAllText(destination) == "existing" && File.ReadAllText(move.Source) == "test source",
                "Destination conflict leaves both files intact");
            File.Delete(destination);
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try
                {
                    AgentTransfer.Execute(move, access, 0, cancelled.Token);
                    throw new Exception("Cancelled move must stop");
                }
                catch (OperationCanceledException) { }
            }
            Check(File.Exists(move.Source) && !File.Exists(destination), "Cancelled move leaves the source available");

            File.WriteAllText(move.Source, "changed after preview");
            Reject(() => AgentTransfer.Execute(move, access, 0, CancellationToken.None), "A changed source blocks execution");
            Check(File.ReadAllText(move.Source) == "changed after preview" && !File.Exists(destination), "Changed content is kept");
            File.WriteAllText(move.Source, "test source");
            File.SetLastWriteTimeUtc(move.Source, move.ModifiedUtc);
            Reject(() => AgentTransfer.Execute(move, access, 0, CancellationToken.None), "A file rewritten with the same size and timestamp requires a new preview");
            move = AgentPlans.Create(workspace, "organize", "Organize project", [new(source.Id, 1, "test", "Материалы/исходник.txt")],
                [], 0).Items[0];

            var moved = AgentTransfer.Execute(move, access, 0, CancellationToken.None);
            Check(moved.State == AgentMoveState.Moved && !File.Exists(move.Source) && File.ReadAllText(destination) == "test source",
                "Approved rename moves the exact file and keeps contents");
            workspace.Catalog.RecordMove(move.FileId, destination, index.Id);
            library.RecordMove(move.Source, destination, index.Id);
            Check(workspace.Catalog.Get(move.FileId)?.Path == destination, "Index follows a completed move");
            Check(library.Read().Single().Entries.Any(entry => !entry.Directory && entry.Path == destination),
                "Direct project reference follows a DiskMaster move");
            Check(library.CleanupMarks().Any(entry => !entry.Directory && entry.Path == destination),
                "Cleanup mark follows the file after a move");

            if (new DriveInfo(Path.GetPathRoot(root)!).DriveFormat == "NTFS")
            {
                var duplicate = rows.Single(file => file.Name == "дубль.txt");
                var copy = AgentPlans.Create(workspace, "organize", "Copy verification", [new(duplicate.Id, 1, "test", "дубль.txt")], [], 0).Items[0];
                var verified = AgentTransfer.CopyAndRemove(copy, CancellationToken.None);
                Check(verified.State == AgentMoveState.Moved && !File.Exists(copy.Source) && File.ReadAllText(copy.Destination) == "test source",
                    "Copy and remove verifies content before releasing the source");
                Check(!Directory.EnumerateFiles(outgoing, ".diskmaster-*.tmp").Any(), "Copy leaves no staging file");
            }
            var storage = new StorageInfo(root, root, StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, null, null);
            workspace.Catalog.Scan(new LocalStorageSource(), storage, null, CancellationToken.None);
            Check(workspace.Catalog.Get(move.FileId) == null && library.Read().Single().Entries.Any(entry => entry.Path == destination),
                "Project references persist across replacement of catalog IDs on rescan");
            library.RemoveEntry(project.Id, folderLink);
            library.Remove(project.Id);
            Check(library.Read().Length == 0 && File.Exists(destination), "Removing virtual project membership keeps physical files");
            VerifyHealthRanking(workspace, storage);
            Console.WriteLine("PASS: folder scope, both plan modes, preview, confirmed move, conflict, stale source, cancellation and verified copy");
            string? secondVolume = Environment.GetEnvironmentVariable("DISKMASTER_TEST_SECOND_VOLUME");
            if (secondVolume != null) CrossVolume(workspace, secondVolume);
            VerifyScanDraft(Path.Combine(root, "health-scan"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    static void VerifyHealthRanking(AgentWorkspace workspace, StorageInfo storage)
    {
        string scanRoot = Directory.CreateDirectory(Path.Combine(storage.Name, "sorting")).FullName;
        storage = storage with { Id = scanRoot, Name = scanRoot };
        for (int i = 0; i < 102; i++)
        {
            string folder = Directory.CreateDirectory(Path.Combine(scanRoot, $"A{i:000}")).FullName;
            File.WriteAllBytes(Path.Combine(folder, "small.bin"), [0]);
        }
        string large = Directory.CreateDirectory(Path.Combine(scanRoot, "Z-largest")).FullName;
        string first = Directory.CreateDirectory(Path.Combine(large, "A-child")).FullName;
        string largestChild = Directory.CreateDirectory(Path.Combine(large, "Z-child")).FullName;
        File.WriteAllBytes(Path.Combine(first, "install-1.bin"), new byte[20]);
        File.WriteAllBytes(Path.Combine(first, "install-2.bin"), new byte[80]);
        File.WriteAllBytes(Path.Combine(largestChild, "large.bin"), new byte[180]);
        workspace.Catalog.Scan(new LocalStorageSource(), storage, null, CancellationToken.None);
        var page = workspace.Catalog.Browse(storage.Id, storage.Name + '\\', false, 0, orderBy: "size", descending: true);
        Check(page.First().Name == "Z-largest" && page.Count == 101, "Size sorting uses all folders before applying pagination");
        var subfolder = workspace.Catalog.Browse(storage.Id, large + '\\', false, 0, orderBy: "size", descending: true);
        Check(subfolder.First().Name == "Z-child", "The same order applies inside a folder");

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(workspace.DirectoryPath, "catalog.sqlite"), Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE files SET installation=$folder,installation_kind='Игры' WHERE name LIKE 'install-%'";
        command.Parameters.AddWithValue("$folder", first);
        command.ExecuteNonQuery();
        var installs = workspace.Catalog.LargestInstallations();
        Check(installs.Any(item => item.Name == first && item.Size == 100 && item.Files == 2) &&
            workspace.Catalog.LargestByCategory(byStorage: true).All(item => !item.Path.StartsWith(first, StringComparison.OrdinalIgnoreCase)),
            "Health shows the whole installation and omits its individual files");
        Console.WriteLine("PASS: disk sorting before pagination, nested sorting and whole installation reporting.");
    }

    static void CrossVolume(AgentWorkspace workspace, string baseFolder)
    {
        string sourceDirectory = workspace.Access().Folders[0];
        Check(!string.Equals(Path.GetPathRoot(sourceDirectory), Path.GetPathRoot(baseFolder), StringComparison.OrdinalIgnoreCase),
            "Cross-volume fixture requires a different drive");
        string target = Directory.CreateDirectory(Path.Combine(baseFolder, ".diskmaster-test-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var access = workspace.SetFolders([sourceDirectory, target]);
            var catalogFile = workspace.Catalog.Search("Материалы", "", 0).Single();
            var indexed = workspace.Catalog.Get(catalogFile.Id)!;
            var direct = new AgentAccess("local", [Path.GetPathRoot(indexed.Path)!, target]);
            var draft = AgentPlans.Create(workspace, "space", "Освободить место",
                [new(catalogFile.Id, 1, "План из сводки")], [], 0, direct);
            Check(draft.LocalFolders != null && draft.Items is [{ State: AgentMoveState.Ready }] && File.Exists(indexed.Path),
                "Health draft uses its own destination and prepares a non-mutating preview");
            string path = Path.Combine(sourceDirectory, "large.dat");
            using (var large = File.Create(path)) large.SetLength(256L * 1024 * 1024);
            var item = new AgentMove(0, path, Path.Combine(target, "large.dat"), new FileInfo(path).Length, null,
                File.GetLastWriteTimeUtc(path), "Cross-volume cancellation");
            using (var cancel = new CancellationTokenSource())
            using (var watch = new FileSystemWatcher(target, ".diskmaster-*.tmp"))
            {
                watch.Created += (_, _) => cancel.Cancel();
                watch.EnableRaisingEvents = true;
                try
                {
                    AgentTransfer.Execute(item, access, 0, cancel.Token);
                    throw new Exception("Copy must stop after cancellation during staging");
                }
                catch (OperationCanceledException) { }
            }
            Check(File.Exists(path) && !File.Exists(item.Destination) && !Directory.EnumerateFiles(target).Any(),
                "Interrupted copy keeps the source and cleans up staging on a second volume");

            string sample = Path.Combine(sourceDirectory, "cross-volume.txt");
            File.WriteAllText(sample, "across volumes");
            File.WriteAllText(sample + ":fixture", "alternate stream");
            var move = new AgentMove(0, sample, Path.Combine(target, "cross-volume.txt"), new FileInfo(sample).Length, null,
                File.GetLastWriteTimeUtc(sample), "Cross-volume verification");
            var result = AgentTransfer.Execute(move, access, 0, CancellationToken.None);
            Check(result.State == AgentMoveState.Moved && !File.Exists(sample) &&
                File.ReadAllText(move.Destination) == "across volumes" &&
                File.ReadAllText(move.Destination + ":fixture") == "alternate stream",
                "Cross-volume move preserves contents and NTFS streams");
            Console.WriteLine("PASS: confirmed transfer and interruption across two Windows volumes.");
        }
        finally { Directory.Delete(target, recursive: true); }
    }

    static void Reject(Action work, string reason)
    {
        try { work(); }
        catch (IOException) { return; }
        throw new Exception(reason);
    }

    static void Check(bool condition, string reason)
    {
        if (!condition) throw new Exception(reason);
    }
}
