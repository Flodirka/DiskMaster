using DiskMaster;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

if (NativeChatFixture.Run(args)) return;

if (args is ["--classify-roots", .. var classificationRoots])
{
    var classifier = new LauncherFolders(FileKinds.FindInstallations());
    foreach (string classificationRoot in classificationRoots)
    {
        var installation = classifier.Find(Path.Combine(Path.GetFullPath(classificationRoot), "classification-probe.bin"));
        Console.WriteLine(JsonSerializer.Serialize(new { Root = classificationRoot, installation?.Name, installation?.Kind }));
    }
    return;
}

if (args is ["--game-classification"])
{
    GameClassificationTests.Run();
    return;
}

if (args is ["--browse-profile", string browseProfile])
{
    var browser = new Catalog(Path.Combine(browseProfile, "catalog.sqlite"));
    var hidden = new ProjectLibrary(browseProfile).Read().SelectMany(project => project.Entries).ToArray();
    var timer = System.Diagnostics.Stopwatch.StartNew();
    var entries = browser.Browse("", "", false, 0, hidden: hidden, library: true);
    Console.WriteLine($"Actual Files library: {entries.Count} rows, {timer.Elapsed.TotalMilliseconds:F1} ms, {hidden.Length} project links.");
    return;
}

if (args is ["--interactions"])
{
    InteractionTests.Run();
    return;
}

if (args is ["--ui-cleanup-fixture", string cleanupData, string cleanupRoot])
{
    WorkflowTests.SeedCleanup(cleanupData, cleanupRoot);
    return;
}

if (args is ["--workflow"])
{
    WorkflowTests.Run();
    return;
}

if (args is ["--managed-grouping"])
{
    ManagedGroupingTests.Run();
    return;
}

if (args is ["--refinement"])
{
    RefinementTests.Run();
    return;
}

if (args is ["--native-models"])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    foreach (string provider in new[] { "codex", "claude" })
    {
        var group = await NativeCatalogChat.ModelsAsync(provider, NativeCatalogChat.Executable(provider), Environment.CurrentDirectory, timeout.Token);
        Console.WriteLine($"{group.Name} {group.Version}: {string.Join(", ", group.Models.Select(model => model.Name))}{group.Error}");
        if (group.Models.Length == 0) Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--agent-fixture", string fixture])
{
    await AgentMcp.RunAsync(AgentTests.Prepare(fixture));
    return;
}

if (args is ["--health-agent-fixture", string healthFixture])
{
    var (workspace, request) = AgentTests.PrepareScan(healthFixture);
    await AgentMcp.RunAsync(workspace, request);
    return;
}

if (args is ["--report", string database])
{
    var report = new Catalog(database).BuildCategoryReport(30);
    foreach (var total in report.Totals.GroupBy(item => item.Category)
        .Select(group => new { Category = group.Key, Size = group.Sum(item => item.Size), Files = group.Sum(item => item.Files) })
        .OrderByDescending(item => item.Size))
        Console.WriteLine($"{total.Category,-10} {total.Size,15} {total.Files,10}");
    Console.WriteLine($"TOTAL {report.Totals.Sum(item => item.Size)}");
    return;
}

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

static async Task VerifySqliteInterrupt()
{
    using var connection = new SqliteConnection("Data Source=:memory:");
    connection.Open();
    using var entered = new ManualResetEventSlim();
    connection.CreateFunction("started", () => { entered.Set(); return 1; });
    using var command = connection.CreateCommand();
    command.CommandText = """
        WITH RECURSIVE counter(n) AS (
          SELECT started() UNION ALL SELECT n+1 FROM counter WHERE n<1000000000
        ) SELECT SUM(n) FROM counter
        """;
    using var stop = new CancellationTokenSource();
    var operation = Task.Run(() =>
    {
        using var interrupt = Catalog.Interrupt(command, stop.Token);
        try { command.ExecuteScalar(); return false; }
        catch (SqliteException error) when (error.SqliteErrorCode == 9) { return true; }
    });
    Check(entered.Wait(TimeSpan.FromSeconds(5)), "SQLite query is running when interrupted");
    stop.Cancel();
    Check(await operation.WaitAsync(TimeSpan.FromSeconds(5)), "SQLite interrupts the running statement");
    command.CommandText = "SELECT 1";
    Check((long?)command.ExecuteScalar() == 1, "The SQLite connection remains usable");
    Console.WriteLine("PASS: cancellation interrupts a running SQLite query");
}

static async Task VerifyLocalRefresh(string fixture)
{
    string data = Directory.CreateDirectory(Path.Combine(fixture, "data")).FullName;
    string root = Directory.CreateDirectory(Path.Combine(fixture, "indexed")).FullName;
    var catalog = new Catalog(Path.Combine(data, "catalog.sqlite"));
    var storage = new StorageInfo(root, root, StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, null, null);
    string old = Path.Combine(root, "old.txt");
    File.WriteAllText(old, "original");
    string removed = Path.Combine(root, "offline-deleted.txt");
    File.WriteAllText(removed, "removed while closed");
    catalog.Scan(new LocalStorageSource(), storage, null, CancellationToken.None);
    using (var refresh = new LocalIndexRefresh())
    {
        refresh.Synchronize(catalog.Status(), data);
        refresh.Prepare(catalog, data)!(CancellationToken.None);
        string created = Path.Combine(root, "created.txt");
        File.WriteAllText(created, "created while open");
        await WaitForIndex(refresh, () => catalog.FindPath(root, created)?.Size == 18);
        File.AppendAllText(created, "!");
        await WaitForIndex(refresh, () => catalog.FindPath(root, created)?.Size == 19);
        string renamed = Path.Combine(root, "renamed.txt");
        File.Move(created, renamed);
        File.Delete(old);
        await WaitForIndex(refresh, () => catalog.FindPath(root, renamed) is not null
            && catalog.FindPath(root, old) is null && catalog.FindPath(root, created) is null);
        Check(!refresh.NeedsRefresh(root), "Ordinary active changes do not require a manual scan");
    }

    string sub = Directory.CreateDirectory(Path.Combine(root, "new-folder")).FullName;
    string newFile = Path.Combine(sub, "offline.txt");
    File.Move(Path.Combine(root, "renamed.txt"), newFile);
    string another = Path.Combine(root, "offline-created.txt");
    File.WriteAllText(another, "created while closed");
    File.Delete(removed);
    var folderTime = Directory.GetLastWriteTimeUtc(sub);
    File.AppendAllText(newFile, "offline edit");
    Directory.SetLastWriteTimeUtc(sub, folderTime);
    using var reopened = new LocalIndexRefresh();
    reopened.Synchronize(catalog.Status(), data);
    reopened.Prepare(catalog, data)!(CancellationToken.None);
    Check(catalog.FindPath(root, newFile) is not null && catalog.FindPath(root, Path.Combine(root, "renamed.txt")) is null,
        "Startup catches a move into a new directory");
    Check(catalog.FindPath(root, another) is not null && catalog.FindPath(root, removed) is null,
        "Startup catches files added and removed while closed");
    Check(catalog.FindPath(root, newFile)?.Size == 31, "Startup catches content edits with an unchanged folder timestamp");
    Check(catalog.DescribeFolder(catalog.GetFolderKey(root, sub), CancellationToken.None).Files == 1,
        "The new folder is available in the linked index");
    Check(!reopened.NeedsRefresh(root), "Startup additions and removals complete without a manual scan");
    Console.WriteLine("PASS: live and startup index refresh for created, changed, moved and removed paths");

    async Task WaitForIndex(LocalIndexRefresh refresh, Func<bool> ready)
    {
        var until = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < until)
        {
            refresh.Prepare(catalog, data)?.Invoke(CancellationToken.None);
            if (ready()) return;
            await Task.Delay(50);
        }
        Check(false, "Filesystem notifications refresh the indexed paths");
    }
}

static void VerifyAiStorage(string fixture)
{
    string data = Directory.CreateDirectory(Path.Combine(fixture, "data")).FullName;
    string root = Directory.CreateDirectory(Path.Combine(fixture, "indexed")).FullName;
    string agents = Path.Combine(root, "agent-state");
    string models = Path.Combine(agents, "weights");
    string skills = Path.Combine(root, "repo", ".claude", "skills");
    foreach (string folder in new[] { agents, models, skills }) Directory.CreateDirectory(folder);
    string[] modelFiles = ["model-00001.safetensors", "model-00002.safetensors", "tokenizer.json", "config.json"];
    foreach (string file in modelFiles) File.WriteAllBytes(Path.Combine(models, file), new byte[9000]);
    File.WriteAllBytes(Path.Combine(agents, "plugins.zip"), new byte[5000]);
    File.WriteAllBytes(Path.Combine(skills, "SKILL.md"), new byte[5000]);
    File.WriteAllBytes(Path.Combine(root, "single.gguf"), new byte[11000]);
    File.WriteAllBytes(Path.Combine(root, "ordinary.bin"), new byte[7000]);
    var library = new ProjectLibrary(data);
    library.SetAiFolder(agents, AiStorage.Agents);
    library.SetAiFolder(models, AiStorage.Models);
    var catalog = new Catalog(Path.Combine(data, "catalog.sqlite"));
    var storage = new StorageInfo(root, root, StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, null, null);
    catalog.Scan(new LocalStorageSource(), storage, null, CancellationToken.None);
    var report = new Catalog(Path.Combine(data, "catalog.sqlite")).BuildCategoryReport(30);
    long expected = modelFiles.Sum(file => LocalStorageSource.Allocation(Path.Combine(models, file))!.Value);
    Check(report.Objects[AiStorage.Models].Any(item => item.Path == models && item.Directory && item.Allocated == expected)
        && report.Objects[AiStorage.Models].Any(item => item.Path == Path.Combine(root, "single.gguf") && item.Name == "single" && !item.Directory),
        "A sharded model folder is grouped and a standalone GGUF is listed");
    Check(report.Totals.Single(item => item.Category == AiStorage.Models).Files == 5
        && report.Totals.Single(item => item.Category == AiStorage.Agents).Files == 2
        && report.Totals.Sum(item => item.Files) == 8, "Nested AI rules assign each indexed file once");
    Check(report.AiTools!.Any(item => item.Name == "Claude Code" && item.Allocated > 0)
        && report.AiTools!.Any(item => item.Name == "Custom folder" && item.Allocated > 0), "Coding agent totals are grouped by tool or rule");
    var known = new AiStorage([]);
    string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    Check(known.Match(Path.Combine(profile, ".codex", "plugins", "plugin.json")) is { Owner: "Codex", Category: AiStorage.Agents }
        && known.Match(Path.Combine(profile, ".claude", "skills", "SKILL.md")) is { Owner: "Claude Code", Category: AiStorage.Agents },
        "User-level agent roots are recognized");
    string ollama = Path.Combine(profile, ".ollama", "models");
    Check(known.Match(Path.Combine(ollama, "blobs", "sha256-123"))?.Path == ollama
        && known.Match(Path.Combine(ollama, "manifests", "registry", "model"))?.Path == ollama,
        "Ollama manifests and unique stored blobs belong to one store");
    Check(known.Match(Path.Combine(profile, ".lmstudio", "models", "publisher", "model", "tokenizer.json"))
        is { Owner: "LM Studio", Directory: true } studio && Path.GetFileName(studio.Path) == "model",
        "LM Studio files group at their model folder");
    Console.WriteLine("PASS: AI category totals, model groups, coding-agent paths and nested custom rules");
}
RefinementTests.Run();
ManagedGroupingTests.Run();
GameClassificationTests.Run();
WorkflowTests.Run();
InteractionTests.Run();
AgentTests.Run();
var dir = Path.Combine(Path.GetTempPath(), "DiskMaster-test-" + Guid.NewGuid());
Directory.CreateDirectory(Path.Combine(dir, "one", "nested"));
Directory.CreateDirectory(Path.Combine(dir, "two"));
try
{
    File.WriteAllBytes(Path.Combine(dir, "one", "nested", "small.bin"), new byte[123]);
    File.WriteAllBytes(Path.Combine(dir, "two", "large.bin"), new byte[9000]);
    File.WriteAllBytes(Path.Combine(dir, "root.bin"), new byte[9]);
    var source = new LocalStorageSource();
    var storage = new StorageInfo(dir, dir, StorageCapabilities.LogicalSize | StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, null, null);
    var progress = new CapturedProgress();
    var result = source.Scan(storage, progress, CancellationToken.None);
    Check(result.Root.Logical == 9132, "Logical size and child aggregation");
    Check(result.Root.Children.Count == 2 && result.Root.Children.Single(x => x.Path.EndsWith("one")).Logical == 123, "Folder aggregation");
    Check(result.Root.LargestFiles.Count == 3 && result.Root.LargestFiles[0].Logical == 9000, "Largest files ordering");
    Check(progress.Items[0].Total is null && progress.Items.First(x => x.Total.HasValue) is { Completed: 0, Total: 3 }
        && progress.Items[^1] is { Completed: 3, Total: 3 }, "Scan counts top-level folders and root files");
    Check(result.Root.Allocated >= result.Root.Logical && !result.Root.AllocationUnknown, "Local allocation");
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    var stopped = source.Scan(storage, null, cancelled.Token);
    Check(stopped.Cancelled && stopped.Root.Partial, "Cancellation marked partial");
    bool linkTested = false;
    try { Directory.CreateSymbolicLink(Path.Combine(dir, "one", "loop"), dir); linkTested = true; }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.WriteLine($"SKIP: symbolic link creation unavailable — {e.GetType().Name}: {e.Message}"); }
    if (linkTested)
    {
        var linked = source.Scan(storage, null, CancellationToken.None);
        Check(linked.Root.Logical == 9132 && linked.Root.Partial && linked.Issues.Any(x => x.Path.EndsWith("loop")), "Link skipped and marked partial");
    }
    var missing = source.Scan(storage with { Id = Path.Combine(dir, "missing") }, null, CancellationToken.None);
    Check(missing.Root.Partial && missing.Issues.Count > 0, "Unavailable path marked partial");
    Console.WriteLine("PASS: sizes, allocation, folders, largest files, scan progress, cancellation, unavailable path" + (linkTested ? ", symbolic link" : ""));

    var files = Directory.CreateDirectory(Path.Combine(dir, "catalog-files")).FullName;
    byte[] bytes = [1, 3, 7, 11, 15];
    File.WriteAllBytes(Path.Combine(files, "Монтаж.MP4"), bytes);
    File.WriteAllBytes(Path.Combine(files, "copy.bin"), bytes);
    File.WriteAllBytes(Path.Combine(files, "different.bin"), [1, 3, 7, 11, 16]);
    var catalog = new Catalog(Path.Combine(dir, "catalog.sqlite"));
    var localStorage = storage with { Id = files };
    catalog.Scan(source, localStorage, null, CancellationToken.None);
    Check(catalog.Status().Single().Files == 3, "Index contains all files");

    var now = DateTime.UtcNow;
    string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    Check(Categories.Of(Path.Combine(profile, "Pictures", "a.jpg")) == "photos", "Pictures map to photos");
    Check(Categories.Of(@"D:\SteamLibrary\steamapps\common\Game\a.bin") == "games", "Steam library maps to games");
    Check(Categories.Of(Path.Combine(windows, "WinSxS", "x.dll")) == "system", "WinSxS maps to system");
    Check(Categories.Of(Path.Combine(profile, "AppData", "Local", "Temp", "x.tmp")) == "caches", "Temp maps to caches");
    Check(Categories.Of(@"D:\work\portal\node_modules\x.js") == "docs", "Project files stay documents");
    Check(Verdicts.Classify(@"D:\work\portal\node_modules\x.js", "x.js", "docs", null, now).Id == "junk", "node_modules is junk");
    Check(Verdicts.Classify(@"C:\pagefile.sys", "pagefile.sys", "system", null, now).Id == "system", "Page file is system");
    Check(Verdicts.Classify(Path.Combine(profile, "Downloads", "old.zip"), "old.zip", "docs",
        now.AddYears(-2).ToString("O"), now).Id == "unused", "Old downloaded archive is unused");
    var composition = catalog.Composition();
    Check(composition.Where(item => item.Source == files).Sum(item => item.Size) >= 15, "Composition covers the source");
    Check(composition.Where(item => item.Source == files).All(item => item.Category == "caches"), "Temp scan lands in caches");
    var categoryFiles = catalog.CategoryFiles("caches", files, 10);
    Check(categoryFiles.Count == 3 && categoryFiles.All(item => Verdicts.Classify(item.Path, item.Name, item.Category, item.Modified, now).Id == "junk"),
        "Category files and junk verdict");
    Console.WriteLine("PASS: categories, verdicts, composition");
    VerifyAiStorage(Path.Combine(dir, "ai-storage"));
    await VerifySqliteInterrupt();
    await VerifyLocalRefresh(Path.Combine(dir, "external-refresh"));

    var gameCatalog = new Catalog(Path.Combine(dir, "games.sqlite"));
    string[] gameRoots = [Path.Combine(dir, "first-library"), Path.Combine(dir, "second-library")];
    foreach (string gameRoot in gameRoots)
    {
        string game = Directory.CreateDirectory(Path.Combine(gameRoot, "steamapps", "common", "Fixture game")).FullName;
        string content = Directory.CreateDirectory(Path.Combine(game, "content")).FullName;
        File.WriteAllBytes(Path.Combine(game, "game.exe"), new byte[20]);
        File.WriteAllBytes(Path.Combine(content, "assets.bin"), new byte[40]);
        gameCatalog.Scan(source, storage with { Id = gameRoot, Name = gameRoot + Path.DirectorySeparatorChar }, null, CancellationToken.None);
    }
    var gameReport = gameCatalog.BuildCategoryReport(30);
    Check(gameReport.Objects["games"].Count == 2 && gameReport.Objects["games"].All(item => item.Name == "Fixture game" && item.Size == 60),
        "Health ranks each whole game installation once per source");
    Check(gameReport.Totals.Where(item => item.Category == "games").Sum(item => item.Size) ==
        gameReport.Objects["games"].Sum(item => item.Allocated ?? item.Size), "Game grouping preserves measured bytes");
    ProjectEntry[] links = [
        new(gameRoots[0], Path.Combine(gameRoots[0], "steamapps", "common", "Fixture game"), true),
        new(gameRoots[1], Path.Combine(gameRoots[1], "steamapps", "common", "Fixture game", "game.exe"), false)
    ];
    var library = gameCatalog.Browse("", "", false, 0, hidden: links, library: true);
    Check(library.Count == 1 && library[0].StorageId == gameRoots[1] && library[0].Size == 40 && library[0].Files == 1,
        "Unified library excludes project items and counts only ungrouped files");
    Check(gameCatalog.Browse(gameRoots[0], "", false, 0, hidden: links, library: true).Count == 0,
        "Unified source filter retains project exclusions");
    Check(gameCatalog.Search("", "", 0, within: links).Count == 3,
        "Project search includes linked folders and individual files across sources");
    Check(gameCatalog.Browse(gameRoots[0], links[0].Path + Path.DirectorySeparatorChar, false, 0).Count == 2,
        "Original location still shows every physical child");

    var reopenedGames = new Catalog(Path.Combine(dir, "games.sqlite"));
    var savedGames = reopenedGames.LoadSummary<CategoryReport>("health-category-report-v7-30", reopenedGames.SummaryVersion());
    Check(savedGames is not null && savedGames.Totals.SequenceEqual(gameReport.Totals), "Health summary survives reopening the catalog");
    var indexedGameFile = gameCatalog.Search("game.exe", "", 0, gameRoots[0]).Single();
    string movedGameFile = Path.Combine(gameRoots[1], "steamapps", "common", "Fixture game", "moved.exe");
    File.Move(indexedGameFile.Path, movedGameFile);
    gameCatalog.RecordMove(indexedGameFile.Id, movedGameFile, gameRoots[1]);
    Check(reopenedGames.Browse(gameRoots[0], links[0].Path + Path.DirectorySeparatorChar, false, 0).All(item => item.Name != "game.exe")
        && reopenedGames.Browse(gameRoots[1], Path.GetDirectoryName(movedGameFile) + Path.DirectorySeparatorChar, false, 0)
            .Any(item => item.Name == "moved.exe"), "Move updates persisted folder results on both sources");
    var updatedGames = reopenedGames.BuildCategoryReport(30);
    Check(updatedGames.Objects["games"].Select(item => item.Size).Order().SequenceEqual([40L, 80L]) &&
        reopenedGames.Status().Select(item => item.Files).Order().SequenceEqual([1L, 3L]), "Moving an indexed file invalidates cached Health totals and counts");
    reopenedGames.Remove(indexedGameFile.Id);
    Check(reopenedGames.BuildCategoryReport(30).Objects["games"].Select(item => item.Size).Order().SequenceEqual([40L, 60L]),
        "Removing an indexed file invalidates cached Health totals");
    Console.WriteLine("PASS: persisted Health summary and invalidation after moves and removals");

    Check(catalog.Search("МОНТАЖ", "Видео", 0).Single().Name == "Монтаж.MP4", "Unicode search and category");
    catalog.Scan(source, localStorage, null, cancelled.Token);
    Check(catalog.Search("", "", 0).Count == 3, "Cancelled reindex preserves prior rows");

    string hash = Convert.ToHexString(MD5.HashData(bytes));
    var remote = new FixtureCloud(new IndexedFile("drive:video.mp4", "video.mp4", bytes.Length, null, null,
        JsonSerializer.Serialize(new { MD5 = hash })), new IndexedFile("drive:unknown", "unknown", bytes.Length, null, null));
    var cloudStorage = new StorageInfo("rclone:drive", "drive:", StorageCapabilities.LogicalSize, QuotaKind.CloudAccount, null, null);
    catalog.Scan(remote, cloudStorage, null, CancellationToken.None);
    var results = Duplicates.Find(catalog, CancellationToken.None);
    Check(results.Groups.Single(group => group.LocalExact).Files.Count == 2, "Exact local matches ignore filename");
    Check(results.Groups.Single(group => !group.LocalExact).Files.Count == 3, "Comparable cloud MD5 matches local hashes");
    Check(results.SizeCandidatesWithoutSharedHash == 1, "Cloud size without matching checksum stays unverified");
    var local = results.Groups.Single(group => group.LocalExact);
    Check(Duplicates.Equal(local.Files[0], local.Files[1], CancellationToken.None), "Final byte comparison");
    File.WriteAllBytes(local.Files[1].Path, [1, 3, 7, 11, 16]);
    File.SetLastWriteTimeUtc(local.Files[1].Path, DateTime.UtcNow.AddDays(1));
    bool staleRejected = false;
    try { Duplicates.Equal(local.Files[0], local.Files[1], CancellationToken.None); }
    catch (IOException) { staleRejected = true; }
    Check(staleRejected, "Changed file rejected before cleanup");
    Console.WriteLine("PASS: SQLite index, Unicode search, categories, cancelled reindex, local and cloud duplicate evidence, stale file rejection");
    const long GiB = 1024L * 1024 * 1024;
    var one = cloudStorage with { Id = "first", Name = "first:", Backend = "drive", Free = 8 * GiB };
    var two = cloudStorage with { Id = "second", Name = "second:", Backend = "onedrive", Free = 5 * GiB, MaxFileSize = 5 * GiB };
    var allocation = Placement.MakePlan(
        [local.Files[0] with { Size = 10 * GiB }, local.Files[0] with { Size = 7 * GiB }, local.Files[1] with { Size = 4 * GiB }],
        [one, two], new Dictionary<string, string?>(), GiB);
    Check(allocation[0].Destination == null && allocation[1] is { Destination: "first:", Remaining: GiB }
        && allocation[2] is { Destination: "second:", Remaining: GiB }, "Placement keeps files whole and honors reserve");
    var maxRule = Placement.MakePlan([local.Files[0] with { Size = 6 * GiB }],
        [two with { Free = 9 * GiB }], new Dictionary<string, string?>(), GiB);
    Check(maxRule.Single().Destination == null, "Placement rejects a file above single-file limit");
    Console.WriteLine("PASS: placement, reserve, per-file limit");

    var browseRoot = Directory.CreateDirectory(Path.Combine(dir, "browser")).FullName + Path.DirectorySeparatorChar;
    var nestedPath = Directory.CreateDirectory(Path.Combine(browseRoot, "Видео")).FullName + Path.DirectorySeparatorChar;
    Directory.CreateDirectory(Path.Combine(browseRoot, "Пустая"));
    File.WriteAllBytes(Path.Combine(nestedPath, "монтаж.mp4"), new byte[231]);
    var nestedChild = Directory.CreateDirectory(Path.Combine(nestedPath, "подпапка"));
    File.WriteAllBytes(Path.Combine(nestedChild.FullName, "notes.txt"), new byte[17]);
    File.WriteAllBytes(Path.Combine(browseRoot, "монтаж.mp4"), new byte[232]);
    catalog.Scan(source, localStorage with { Id = browseRoot, Name = browseRoot }, null, CancellationToken.None);
    var directoryRows = catalog.Browse(browseRoot, browseRoot, false, 0);
    Check(directoryRows.First().Directory && directoryRows.Count == 3
        && directoryRows.Single(row => row.Name == "Пустая").Size == 0
        && directoryRows.Single(row => row.Name == "Видео") is { Size: 248, Files: 2, Allocated: >= 0 },
        "Browse folders and aggregate sizes and file counts across subfolders");
    Check(catalog.Browse(browseRoot, nestedPath, false, 0).Single(row => !row.Directory).Size == 231, "Navigate to a nested directory");
    Check(catalog.Search("МОНТАЖ", "Видео", 0, browseRoot, nestedPath).Single().Size == 231, "Search inside the selected directory");
    var largestVideo = catalog.LargestByCategory().Where(item => item.Kind == "Видео").ToList();
    Check(largestVideo.Count == 3 && largestVideo[0].Size == 232 && largestVideo[1].Size == 231, "Top files by category");
    Console.WriteLine("PASS: index browser, empty and nested directories, scoped search");

    string recyclePath = Directory.CreateDirectory(Path.Combine(browseRoot, "$RECYCLE.BIN")).FullName + Path.DirectorySeparatorChar;
    string recoveryPath = Directory.CreateDirectory(Path.Combine(browseRoot, "$WinREAgent")).FullName;
    File.WriteAllText(Path.Combine(recyclePath, "recycled.txt"), "fixture");
    Directory.CreateDirectory(Path.Combine(browseRoot, ".dio-test-tmp"));
    catalog.Scan(source, localStorage with { Id = browseRoot, Name = browseRoot }, null, CancellationToken.None);
    var defaultRows = catalog.Browse(browseRoot, "", false, 0, library: true);
    Check(defaultRows.All(row => row.Path != recyclePath && !row.Path.StartsWith(recoveryPath, StringComparison.OrdinalIgnoreCase))
        && defaultRows.Any(row => row.Name == ".dio-test-tmp"), "Default Files hides protected Windows folders without hiding ordinary dot-prefixed folders");
    Check(catalog.Browse(browseRoot, recyclePath, false, 0).Single().Name == "recycled.txt", "An explicit path still opens the indexed Recycle Bin");
    Check(catalog.Search("recycled.txt", "", 0, hideProtected: true).Count == 0
        && catalog.Search("recycled.txt", "", 0, browseRoot, recyclePath).Count == 1, "Default search excludes protected files before paging");

    var archivePath = Path.Combine(dir, "reports.sqlite");
    var archive = new ReportArchive(archivePath);
    var historicalIssues = new List<ScanIssue> { new(Path.Combine(dir, "denied"), "Доступ запрещён") };
    result.Root.Partial = true;
    long oldScan = archive.Save("scan", "C:", "Частичный", SavedScan.Capture(result.Root, historicalIssues, "Сканирование остановлено"));
    long savedDuplicates = archive.Save("duplicates", "Дубликаты", "Групп: 2", results);
    var persisted = new ReportArchive(archivePath);
    var archivedScan = persisted.Load<SavedScan>(oldScan, "scan");
    var restored = archivedScan.Restore();
    Check(restored.Partial && restored.Logical == 9132 && restored.Children.Count == 2 && restored.LargestFiles[0].Logical == 9000,
        "Scan report preserves folder tree and top files after reopening");
    Check(archivedScan.Issues.Single().Reason == "Доступ запрещён" &&
        persisted.Load<DuplicateReport>(savedDuplicates, "duplicates").Groups.Count == results.Groups.Count, "History preserves issues and duplicate evidence");

    var srcFile = catalog.Search("монтаж", "Видео", 0, browseRoot, nestedPath).Single();
    var checkPath = Path.Combine(dir, "target.mp4");
    var suggested = allocation[1] with { Path = srcFile.Path, SourceId = srcFile.StorageId, SourceRecordId = srcFile.Id,
        Size = srcFile.Size, Destination = "target", DestinationId = "target", DestinationPath = checkPath, DestinationCloud = false };
    var plan = new SavedPlacement(PlacementVerification.Capture([suggested], [srcFile], new Dictionary<string, string?>(), CancellationToken.None), false);
    long planId = archive.Save("plan", "План", "Ожидает проверки", plan);
    var probe = new RcloneSource();
    File.WriteAllBytes(checkPath, Enumerable.Repeat((byte)1, 231).ToArray());
    var wrongCopy = await PlacementVerification.CheckAsync(plan, probe, [], CancellationToken.None);
    Check(!wrongCopy.Items[0].Completed && wrongCopy.Items[0].Check == "Хеш файла отличается.", "Same-sized wrong file cannot satisfy plan");
    File.Copy(srcFile.Path, checkPath, overwrite: true);
    var bothPresent = await PlacementVerification.CheckAsync(plan, probe, [], CancellationToken.None);
    Check(!bothPresent.Items[0].Completed && bothPresent.Items[0].Check!.Contains("Исходник ещё на месте"), "Copy alone does not complete a move");
    File.Delete(srcFile.Path);
    var completed = await PlacementVerification.CheckAsync(plan, probe, [], CancellationToken.None);
    archive.Update(planId, "plan", "Выполнено: 1 из 1", completed);
    Check(persisted.Load<SavedPlacement>(planId, "plan").Items[0].Completed &&
        persisted.List(0).Select(entry => entry.Id).SequenceEqual([planId, savedDuplicates, oldScan]), "Plan verification persists without overwriting old reports");
    Check(persisted.CurrentPlan()?.Id == planId, "The latest legacy plan is available until a new plan is saved");
    var draft = new AgentPlan("", "organize", "Fixture plan", 0, [], []);
    long current = archive.SaveCurrentPlan(AgentPlans.Kind, draft.Goal, draft);
    var actions = new[] { new PlanApplicationAction("Move", srcFile.Path, checkPath, "Pending") };
    var application = new PlanApplication(current, "Move", actions);
    long firstRun = archive.BeginApplication(current, AgentPlans.Kind, draft with { Started = true }, application);
    actions[0] = actions[0] with { State = "Moved" };
    archive.UpdateApplication(current, AgentPlans.Kind, draft with { Started = true }, firstRun, "Complete", application);
    actions[0] = actions[0] with { State = "Pending" };
    long secondRun = archive.BeginApplication(current, AgentPlans.Kind, draft with { Started = true }, application);
    persisted.RecoverApplications();
    Check(persisted.CurrentPlan()?.Id == current && persisted.Load<AgentPlan>(current, AgentPlans.Kind).Started,
        "The current plan and status survive reopening the archive");
    long next = archive.SaveCurrentPlan("plan", "Next plan", plan);
    Check(next > secondRun && persisted.CurrentPlan() is { Kind: "plan" } slot && slot.Id == next
        && persisted.Find(current) is null && persisted.Find(planId) is not null,
        "Saving a new plan replaces the current slot and preserves legacy reports");
    Check(persisted.List(0, ReportArchive.ScanHistory).Select(entry => entry.Id).SequenceEqual([savedDuplicates, oldScan])
        && persisted.List(0, ReportArchive.ApplicationKind).Select(entry => entry.Id).SequenceEqual([secondRun, firstRun])
        && persisted.Load<PlanApplication>(firstRun, ReportArchive.ApplicationKind).Actions.Single().State == "Moved"
        && persisted.Load<PlanApplication>(secondRun, ReportArchive.ApplicationKind).Actions.Single().State == "Pending"
        && persisted.Find(secondRun)?.Status == "Interrupted",
        "Scan history includes both scan types and each application retains its own outcomes after replacement");
    Console.WriteLine("PASS: scan and duplicate archive, saved plans, exact hash verification and persisted completion");

    var unavailable = new RcloneSource(executablePath: Path.Combine(dir, "missing.exe"));
    try
    {
        unavailable.List();
        throw new Exception("Missing cloud component should report an error");
    }
    catch (IOException error)
    {
        Check(error.Message.StartsWith("Облачные подключения недоступны.") && error.InnerException != null,
            "Missing cloud component reports an actionable message and retains diagnostic details");
    }
    Check(unavailable.ReadQuota(cloudStorage, CancellationToken.None).State!.Contains("«Обновить подключения»"),
        "Failed quota check guides the user to refresh in DiskMaster");

    if (Environment.GetEnvironmentVariable("DISKMASTER_TEST_RCLONE") is string executable)
    {
        var config = Path.Combine(dir, "rclone-test.conf");
        File.WriteAllText(config, $"[fixture]\ntype = alias\nremote = {files}\n");
        var rclone = new RcloneSource(config, executable);
        var providers = rclone.Providers();
        Check(providers.Count is >= 10 and <= 40 && providers.All(item => item.Guided)
            && providers.Any(item => item.Name == "drive") && providers.All(item => item.Name != "s3"),
            "Provider list contains only backends supported by the wizard");
        var connection = rclone.List().Single();
        try
        {
            using var rejected = rclone.StartSetup("wizard-fixture", "s3", CancellationToken.None);
            throw new Exception("Non-guided provider must be rejected by the wizard");
        }
        catch (IOException error)
        {
            Check(error.Message.Contains("только провайдеры с входом через браузер"), "Wizard rejects providers without browser sign-in");
        }
        using (var setup = rclone.StartSetup("wizard-fixture", "drive", CancellationToken.None))
        {
            var token = CancellationToken.None;
            var question = setup.AdvanceAsync(null, token).GetAwaiter().GetResult();
            Check(question is { Name: "config_is_local", Default: "true", Exclusive: true }
                && question.Choices is [{ Value: "true" }], "Google Drive wizard goes straight to browser sign-in");
        }
        Check(rclone.List().Count == 1 && !File.Exists(Path.Combine(dir, "remote-wizard-fixture.conf")), "Cancel keeps existing remotes intact");
        Check(connection.Name == "fixture:" && connection.Backend == "alias", "List configured rclone remotes");
        Check(rclone.ReadQuota(connection, CancellationToken.None).Free is > 0, "Read rclone quota");
        var downloaded = new List<IndexedFile>();
        var cloud = rclone.Scan(connection, null, CancellationToken.None, downloaded.Add);
        Check(cloud.Root.Cloud && cloud.Root.Logical == 15 && downloaded.Count == 3 && downloaded.All(item => item.Hashes != null),
            "Read rclone sizes and hashes from fixture");
        var stat = await rclone.ReadFileAsync(connection, "fixture:copy.bin", CancellationToken.None);
        Check(stat is { Size: 5 } && Duplicates.ReadHashes(stat.Hashes).Any(), "Read a remote file at its exact path");
        using (var reference = new System.Diagnostics.Process
        {
            StartInfo = new(executable)
            {
                ArgumentList = { "hashsum", "quickxor", "--download", Path.Combine(files, "Монтаж.MP4"), "--config", config },
                RedirectStandardOutput = true, CreateNoWindow = true
            }
        })
        {
            reference.Start();
            string expected = reference.StandardOutput.ReadToEnd().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            reference.WaitForExit();
            Check(reference.ExitCode == 0, "rclone QuickXorHash reference");
            var oneDrive = new FixtureCloud(new IndexedFile("onedrive:video.mp4", "video.mp4", bytes.Length, null, null,
                JsonSerializer.Serialize(new { QuickXorHash = expected })));
            catalog.Scan(oneDrive, cloudStorage with { Id = "rclone:onedrive" }, null, CancellationToken.None);
            var hashes = Duplicates.Find(catalog, CancellationToken.None);
            Check(hashes.Groups.Any(group => group.Evidence.StartsWith("QUICKXOR") && group.Files.Count == 2), "OneDrive hash agrees with rclone");
        }
        var first = Directory.CreateDirectory(Path.Combine(files, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(files, "second")).FullName;
        Check(await rclone.ReadEntryAsync(connection, "fixture:", CancellationToken.None) is { Directory: true }
            && await rclone.ReadEntryAsync(connection, "fixture:first", CancellationToken.None) is { Directory: true }
            && await rclone.ReadEntryAsync(connection, "fixture:missing", CancellationToken.None) is null,
            "Remote stat distinguishes existing roots, folders and missing paths");
        File.WriteAllBytes(Path.Combine(first, "one.bin"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(second, "two.bin"), [1, 2, 3, 4]);
        File.AppendAllText(config, "\n[joined]\ntype = union\nupstreams = fixture:first fixture:second\n");
        var union = rclone.List().Single(item => item.Backend == "union");
        var joined = rclone.Scan(union, null, CancellationToken.None);
        Check(joined.Root.Logical == 7 && joined.Root.LargestFiles.Count == 2, "Union shows merged logical file sizes");
        Console.WriteLine("PASS: real rclone CLI listremotes, about and lsjson against a local fixture");
    }
    if (Environment.GetEnvironmentVariable("DISKMASTER_TEST_RECYCLE") == "1")
    {
        string throwaway = Path.Combine(dir, "Generated-DiskMaster-Recycle-Test.txt");
        File.WriteAllText(throwaway, "Synthetic fixture");
        Exception? failure = null;
        var sta = new Thread(() =>
        {
            try { WindowsRecycle.SendToBin(throwaway, IntPtr.Zero); }
            catch (Exception error) { failure = error; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (failure != null) throw failure;
        Check(!File.Exists(throwaway), "Shell recycled the generated fixture");
        Console.WriteLine("PASS: Windows recycle operation on a generated test file");
    }
}
finally { Directory.Delete(dir, true); }

sealed class CapturedProgress : IProgress<ScanProgress>
{
    public List<ScanProgress> Items { get; } = [];
    public void Report(ScanProgress value) => Items.Add(value);
}

sealed class FixtureCloud(params IndexedFile[] entries) : IStorageSource
{
    public IReadOnlyList<StorageInfo> List() => [];
    public ScanResult Scan(StorageInfo storage, IProgress<ScanProgress>? progress, CancellationToken cancellation,
        Action<IndexedFile>? index = null, UnchangedFile? unchanged = null)
    {
        foreach (var entry in entries) index?.Invoke(entry);
        return new(storage, new Folder(storage.Name) { Cloud = true }, [], false);
    }
}
