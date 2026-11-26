using DiskMaster;
using Microsoft.Data.Sqlite;

static class RefinementTests
{
    public static void Run()
    {
        Check(Categories.Of(@"D:\Epic Games\UE_5.9\Engine\Binaries\engine.dll") == "dev", "Unreal Engine is development storage");
        Check(Categories.Of(@"D:\Epic Games\Launcher\Portal\EOSOverlay.dll") == "apps", "Epic launcher components are applications");
        Check(Categories.Of(@"D:\SteamLibrary\steam.exe") == "apps", "A Steam library ancestor does not classify its client as a game");
        Check(FileKinds.GameFolder(@"D:\SteamLibrary\steamapps\workshop\content\123\456\asset.bin")?.Path ==
            @"D:\SteamLibrary\steamapps\workshop\content\123\", "Workshop packages group by app ID");

        string fixture = Path.Combine(Path.GetTempPath(), "DiskMaster-refinement-" + Guid.NewGuid());
        try
        {
            VerifyLauncherGroups(fixture);
            VerifyProjectRefresh(fixture);
            string root = Directory.CreateDirectory(Path.Combine(fixture, "files")).FullName + "\\";
            string data = Directory.CreateDirectory(Path.Combine(fixture, "data")).FullName;
            string nested = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
            string file = Path.Combine(nested, "edit.txt");
            File.WriteAllText(file, "before");
            var catalog = new Catalog(Path.Combine(data, "catalog.sqlite"));
            var storage = new StorageInfo(root, root, StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, null, null);
            catalog.Scan(new LocalStorageSource(), storage, null, CancellationToken.None);
            long id = catalog.FindPath(root, file)!.Id;
            DateTime directoryTime = Directory.GetLastWriteTimeUtc(nested);
            File.WriteAllText(file, "changed while closed");
            Directory.SetLastWriteTimeUtc(nested, directoryTime);
            catalog.RefreshLocalDirectories(catalog.Status().Single(), [], DateTimeOffset.MinValue, data, CancellationToken.None);
            Check(catalog.FindPath(root, file) is { Size: 20 } updated && updated.Id == id,
                "Reconciliation catches offline content edits and preserves file IDs");
            using var connection = new SqliteConnection("Data Source=" + Path.Combine(data, "catalog.sqlite") + ";Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM browse_versions WHERE filtered=0";
            Check((long)command.ExecuteScalar()! == 1, "A changed directory retains the source browse cache");
            Check(catalog.Browse(root, root, false, 0).Single().Size == 20, "Ancestor totals update after a content edit");
            File.Delete(file);
            catalog.RefreshLocalDirectories(catalog.Status().Single(), [nested], null, data, CancellationToken.None);
            Check(catalog.Browse(root, root, false, 0).Single().Files == 0, "An empty folder survives incremental deletion");
            Check(catalog.Status().Single().Files == 0, "File count follows incremental deletion");
            File.WriteAllText(file, "reconciled");
            var reconciliation = catalog.ReconcileLocal(storage, data, null, CancellationToken.None);
            Check(reconciliation.Root.LargestFiles.Single().Logical == 10
                && reconciliation.Root.Children.Single().LargestFiles.Single().Logical == 10,
                "Reconciliation reports preserve source and nested largest-file lists");
            long kept = catalog.FindPath(root, file)!.Id;
            string confirmed = catalog.Status().Single().Updated;
            catalog.ReconcileLocal(storage, data, null, CancellationToken.None);
            Check(catalog.FindPath(root, file)!.Id == kept && catalog.Status().Single().Updated != confirmed,
                "Repeated scans preserve IDs and advance the confirmed scan time");
            File.WriteAllText(file, "cancel this change");
            using var stop = new CancellationTokenSource();
            try { catalog.ReconcileLocal(storage, data, new CancelProgress(stop), stop.Token); }
            catch (OperationCanceledException) { }
            Check(catalog.FindPath(root, file)!.Size == 10, "Canceled reconciliation keeps the previous committed file record");
        }
        finally { if (Directory.Exists(fixture)) Directory.Delete(fixture, true); }
        Console.WriteLine("PASS: launcher categories, Workshop groups, offline edits, stable IDs and incremental folder totals");
    }

    static void VerifyProjectRefresh(string fixture)
    {
        string data = Directory.CreateDirectory(Path.Combine(fixture, "project-data")).FullName;
        string root = Directory.CreateDirectory(Path.Combine(fixture, "project-files")).FullName + "\\";
        string folder = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
        string linked = Path.Combine(folder, "linked.txt"), visible = Path.Combine(folder, "visible.txt");
        File.WriteAllText(linked, "linked");
        File.WriteAllText(visible, "visible");
        var catalog = new Catalog(Path.Combine(data, "catalog.sqlite"));
        catalog.Scan(new LocalStorageSource(), new(root, root, StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, null, null), null, CancellationToken.None);
        var projects = new ProjectLibrary(data);
        var project = projects.Create("Fixture");
        ProjectEntry[] entries = [new(root, linked, false)];
        projects.Add(project.Id, entries);
        Check(catalog.Browse(root, "", false, 0, hidden: entries, library: true).Single().Size == 7, "Project-linked files are excluded from library totals");
        var status = catalog.Status().Single();
        File.AppendAllText(visible, "!");
        catalog.RefreshLocalDirectories(status, [folder], null, data, CancellationToken.None);
        using var db = new SqliteConnection("Data Source=" + Path.Combine(data, "catalog.sqlite") + ";Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM browse_versions WHERE filtered=1";
        Check((long)command.ExecuteScalar()! == 1, "An ordinary edit retains the project-filtered browse cache");
        Check(catalog.Browse(root, "", false, 0, hidden: entries, library: true).Single().Size == 8, "Filtered folder totals update incrementally");
        File.Delete(visible);
        catalog.RefreshLocalDirectories(status, [folder], null, data, CancellationToken.None);
        Check(catalog.Browse(root, "", false, 0, hidden: entries, library: true).Count == 0, "A branch containing only linked files disappears from the library");
        File.Delete(linked);
        catalog.RefreshLocalDirectories(status, [folder], null, data, CancellationToken.None);
        Check(catalog.Browse(root, "", false, 0, hidden: entries, library: true).Single().Files == 0, "Physical empty folders remain visible");
        Check(catalog.Status().Single().Files == 0, "Successive batches use the current cached file count");
    }

    static void VerifyLauncherGroups(string fixture)
    {
        string library = Directory.CreateDirectory(Path.Combine(fixture, "SteamLibrary", "steamapps")).FullName;
        File.WriteAllText(Path.Combine(library, "appmanifest_123.acf"), "\"AppState\" { \"name\" \"Fixture title\" \"installdir\" \"GameFolder\" }");
        string game = Directory.CreateDirectory(Path.Combine(library, "common", "GameFolder")).FullName;
        string workshop = Directory.CreateDirectory(Path.Combine(library, "workshop", "content", "123")).FullName;
        foreach (string package in new[] { "456", "789" })
        {
            string content = Directory.CreateDirectory(Path.Combine(workshop, package)).FullName;
            File.WriteAllBytes(Path.Combine(content, "asset.bin"), new byte[13]);
        }
        File.WriteAllBytes(Path.Combine(game, "game.exe"), new byte[17]);
        string workshopManifest = Path.Combine(library, "workshop", "appworkshop_123.acf");
        File.WriteAllText(workshopManifest, "metadata");
        string engine = Directory.CreateDirectory(Path.Combine(fixture, "custom-engine")).FullName;
        string build = Directory.CreateDirectory(Path.Combine(engine, "Engine", "Build")).FullName;
        File.WriteAllText(Path.Combine(build, "Build.version"), "{}");
        var folders = new LauncherFolders([]);
        Check(folders.Find(Path.Combine(game, "game.exe"))?.Name == "Fixture title", "Steam manifest resolves a custom installation name");
        var first = folders.Find(Path.Combine(workshop, "456", "asset.bin"));
        var second = folders.Find(Path.Combine(workshop, "789", "asset.bin"));
        Check(first == second && first?.Name == "Workshop · Fixture title", "Workshop packages share one named app root");
        Check(folders.Find(workshopManifest) == first, "The Workshop manifest belongs to the same app object");
        Check(folders.Find(Path.Combine(build, "Build.version"))?.Kind == "Разработка", "Custom engine metadata confirms its root");
        var sharedGame = new LauncherFolders([new(engine + "\\", "Fortnite", "Игры")]);
        Check(sharedGame.Find(Path.Combine(build, "Build.version"))?.Kind == "Игры", "Engine metadata inside a registered game does not reclassify the shared installation");
        foreach (var (name, marker) in new[] { ("Battle.net game", ".build.info"), ("EA game", "__Installer/installerdata.xml"), ("GOG game", "goggame-123.info") })
        {
            string root = Directory.CreateDirectory(Path.Combine(fixture, name)).FullName;
            string metadata = Path.Combine(root, marker);
            Directory.CreateDirectory(Path.GetDirectoryName(metadata)!);
            File.WriteAllText(metadata, "fixture");
            var registered = new LauncherFolders([new(root + "\\", name, "Программы")]);
            Check(registered.Find(metadata)?.Kind == "Игры", name + " uses installation metadata");
        }
        var catalog = new Catalog(Path.Combine(fixture, "launcher-catalog", "catalog.sqlite"));
        string source = Path.Combine(fixture, "SteamLibrary") + "\\";
        catalog.Scan(new LocalStorageSource(), new(source, source, StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, null, null), null, CancellationToken.None);
        var report = catalog.BuildCategoryReport(30);
        var groups = report.Objects["games"];
        Check(groups.Count == 2 && groups.Single(item => item.Name.StartsWith("Workshop")).Size == 34,
            "Health keeps the game and its combined Workshop content separate");
        Check(report.Totals.Where(item => item.Category == "games").Sum(item => item.Size) == groups.Sum(item => item.Allocated ?? item.Size),
            "Grouping preserves category allocation totals");
    }

    sealed class CancelProgress(CancellationTokenSource stop) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => stop.Cancel();
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
