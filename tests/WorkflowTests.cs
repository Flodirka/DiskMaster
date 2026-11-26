using DiskMaster;
using System.Text.Json;

static class WorkflowTests
{
    public static void SeedCleanup(string data, string root)
    {
        root = Path.GetFullPath(root);
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "recycle.txt"), "Disposable cleanup fixture");
        File.WriteAllText(Path.Combine(root, "retain.txt"), "Retained cleanup fixture");
        var workspace = new AgentWorkspace(data);
        string source = Path.GetFullPath(root) + "\\";
        workspace.Catalog.Scan(new LocalStorageSource(), new(source, source, StorageCapabilities.LocalAllocation,
            QuotaKind.LocalVolume, null, null), null, CancellationToken.None);
        string revision = workspace.Catalog.SummaryVersion();
        var observations = workspace.Catalog.Status().ToDictionary(item => item.Id, item =>
        {
            var report = workspace.Catalog.Analyze(item.Id);
            return new PlanObservation(Guid.NewGuid().ToString("N"), item.Id, report.Scope.Path, null, null, report.Files, true, true);
        });
        var coverage = workspace.Catalog.Status().Select(item => new PlanCoverage(item.Id, item.Files,
            "Isolated UI fixture", observations[item.Id].Id)).ToArray();
        var target = workspace.Catalog.FindPath(source, Path.Combine(root, "recycle.txt"))!;
        var input = new PlanSubmission(AgentPlanContract.Version, revision, "space", "Fixture cleanup", 0, coverage,
            [new("recycle", "Disposable fixture file", FileId: target.Id)], ["Only the selected fixture file is proposed."]);
        AgentPlanContract.Save(workspace, new("ui-cleanup", "fixture", "space", null, null, [], true),
            JsonSerializer.SerializeToElement(input, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            (id, _, evidence) => observations[id].Id == evidence ? observations[id] : null, CancellationToken.None);
    }

    public static void Run()
    {
        string fixture = Path.Combine(Environment.CurrentDirectory, ".diskmaster-workflow-" + Guid.NewGuid().ToString("N"));
        try
        {
            string root = Directory.CreateDirectory(Path.Combine(fixture, "files")).FullName + "\\";
            var workspace = new AgentWorkspace(Path.Combine(fixture, "data"));
            var storage = new StorageInfo(root, root, StorageCapabilities.LocalAllocation, QuotaKind.LocalVolume, null, null);
            var time = DateTimeOffset.UtcNow;
            var indexed = Enumerable.Range(0, 130).Select(i => new IndexedFile(Path.Combine(root, "group" + i, "item.bin"),
                "item.bin", i + 1, i == 0 ? null : i + 1, time)).ToList();
            string target = Path.Combine(root, "z-final", "large.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, new byte[8192]);
            indexed.Add(new(target, "large.bin", 8192, 8192, File.GetLastWriteTimeUtc(target)));
            workspace.Catalog.Scan(new FixtureSource(indexed, true), storage, null, CancellationToken.None);
            var report = workspace.Catalog.Analyze(root);
            Check(report.Files == 131 && report.Bytes == 8192 + 130 * 131 / 2 && report.UnknownAllocation == 1
                && report.Scope.Partial && report.Groups[0].Name.Contains("z-final") && report.NextOffset == 50,
                "Whole-source analysis counts all rows, ranks late targets and preserves incomplete coverage and unknown allocation");
            Check(workspace.Catalog.Page(report.Revision, 0, root).Files.All(file => file.Path != target)
                && report.Largest[0].Path == target, "Analysis finds a candidate outside the first file page");
            var second = workspace.Catalog.Analyze(root, offset: 50, expectedRevision: report.Revision);
            Check(second.Groups.All(group => !report.Groups.Any(first => first.Name == group.Name))
                && workspace.Catalog.Analyze(root, groupBy: "category").Groups.Sum(group => group.Files) == 131,
                "Aggregate pages are stable and category totals cover the source");
            var request = new AgentScanRequest("workflow", "fixture", "space", null, null, [], true);
            string evidence = Guid.NewGuid().ToString("N");
            var submission = new PlanSubmission(AgentPlanContract.Version, report.Revision, "space", "Analyze storage", 0,
                [new(root, 131, "One large unassigned file; allocation is incomplete.", evidence)], [],
                ["The source index is partial. No use or deletion intent is established."]);
            SavedAgentDraft Save(PlanSubmission input, bool aggregate = true) => AgentPlanContract.Save(workspace, request,
                JsonSerializer.SerializeToElement(input, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                (_, _, _) => new(evidence, root, report.Scope.Path, null, null, 131, true, aggregate), CancellationToken.None);
            Reject(() => Save(submission, false), "A sample cannot certify source coverage");
            long assessment = Save(submission).DraftId;
            Check(workspace.Archive.Load<AgentPlan>(assessment, AgentPlans.Kind).Evidence!.Actions.Length == 0,
                "No safe cleanup can be reported without fabricated review tasks");
            var file = workspace.Catalog.FindPath(root, target)!;
            Reject(() => Save(submission with { Actions = [new("review", "Inspect this folder", FileId: file.Id)] }),
                "Generic reviews need a concrete procedure and completion condition");
            var manual = submission with { Actions = [new("review", "Determine whether the export is retained", FileId: file.Id,
                Procedure: "Open the exact file in its owning application. Confirm the retained export is readable before deciding on removal.",
                Completion: "Record the retention decision after opening the export.")] };
            long manualId = Save(manual).DraftId;
            var plan = workspace.Archive.Load<AgentPlan>(manualId, AgentPlans.Kind);
            Reject(() => AgentPlanSteps.CompleteManual(plan, 0), "Manual steps require activation");
            Reject(() => AgentPlanSteps.Select(plan, [], true), "An empty selection cannot activate a plan");
            var selected = AgentPlanSteps.Select(plan, ["action:0"], true);
            workspace.Archive.Update(manualId, AgentPlans.Kind, "Active", selected);
            var reloaded = workspace.Archive.Load<AgentPlan>(manualId, AgentPlans.Kind);
            Check(reloaded.Started && reloaded.IncludedSteps!.SequenceEqual(["action:0"]), "Activation and selection survive reopening");
            var checkedPlan = AgentPlanReview.RefreshAsync(workspace, reloaded, CancellationToken.None).GetAwaiter().GetResult();
            Check(checkedPlan.CheckedAt is not null && checkedPlan.Check?.Ready == 1
                && checkedPlan.Evidence!.Actions[0].State == AgentMoveState.Ready, "Checking presence produces visible feedback without completing a manual task");
            var completed = AgentPlanSteps.CompleteManual(checkedPlan, 0);
            Check(AgentPlanReview.RefreshAsync(workspace, completed, CancellationToken.None).GetAwaiter().GetResult()
                .Evidence!.Actions[0].State == AgentMoveState.Completed, "Review preserves explicit manual completion");
            long cleanupId = Save(submission with { Actions = [new("recycle", "Disposable fixture output", FileId: file.Id)] }).DraftId;
            var cleanup = workspace.Archive.Load<AgentPlan>(cleanupId, AgentPlans.Kind).Evidence!.Actions.Single();
            AgentCleanup.Validate(workspace, cleanup);
            DateTime original = File.GetLastWriteTimeUtc(target);
            File.WriteAllBytes(target, new byte[8192]);
            File.SetLastWriteTimeUtc(target, original);
            Reject(() => AgentCleanup.Validate(workspace, cleanup), "File change time rejects same-length edits with restored modification time");
            string unindexed = Path.Combine(Path.GetDirectoryName(target)!, "unindexed.txt");
            File.WriteAllText(unindexed, "Not part of the indexed cleanup target");
            long folderDraft = Save(submission with { Actions = [new("recycle", "Disposable indexed output", Source: root,
                Folder: Path.GetDirectoryName(target))] }).DraftId;
            Check(workspace.Archive.Load<AgentPlan>(folderDraft, AgentPlans.Kind).Evidence!.Actions is [{ File.Path: var expanded }]
                && expanded == target && File.Exists(unindexed), "Folder cleanup expands exact indexed files and leaves unindexed contents untouched");
            Check(AgentPlanReview.RefreshAsync(workspace, new("", "space", "Check cleanup", 0, [], [],
                Evidence: new(AgentPlanContract.Version, report.Revision, [], [cleanup])), CancellationToken.None).GetAwaiter().GetResult()
                .Check?.Changed == 1, "Review detects stale cleanup identity and reports it visibly");
            Reject(() => AgentCleanup.Preview(file with { Cloud = true }), "Cloud data is not eligible for local recycling");
            Reject(() => AgentCleanup.Preview(file with { Installation = root }), "Managed application files are not generic cleanup targets");
            VerifyInstallation(fixture);
            var empty = new StorageInfo("vault:", "vault:", StorageCapabilities.LogicalSize, QuotaKind.CloudAccount, null, null);
            workspace.Catalog.Scan(new FixtureSource([], true), empty, null, CancellationToken.None);
            var emptyReport = workspace.Catalog.Analyze(empty.Id);
            Check(emptyReport.Files == 0 && emptyReport.Scope.Cloud && emptyReport.Scope.Partial
                && emptyReport.Groups.Length == 0, "Empty partial cloud indexes remain unknown coverage rather than absent storage");
            Console.WriteLine("PASS: full-source analysis, ranked drill-down, no-action assessment, concrete procedures, persisted step lifecycle and stale cleanup identity");
        }
        finally { if (Directory.Exists(fixture)) Directory.Delete(fixture, true); }
    }

    static void VerifyInstallation(string fixture)
    {
        string steam = Directory.CreateDirectory(Path.Combine(fixture, "steamapps")).FullName;
        string root = Directory.CreateDirectory(Path.Combine(steam, "common", "Fixture Game")).FullName;
        string manifest = Path.Combine(steam, "appmanifest_123.acf");
        File.WriteAllText(manifest, "\"installdir\" \"Fixture Game\"\n\"StateFlags\" \"4\"\n\"BytesToDownload\" \"100\"\n\"BytesDownloaded\" \"40\"");
        Check(InstallationStatus.Read(root, false) is { LauncherState: "download-incomplete", IndexPartial: false, Integrity: "unverified" },
            "Incomplete launcher download is separate from complete index coverage");
        File.WriteAllText(manifest, "\"installdir\" \"Fixture Game\"\n\"StateFlags\" \"4\"\n\"BytesToDownload\" \"100\"\n\"BytesDownloaded\" \"100\"");
        Check(InstallationStatus.Read(root, true) is { LauncherState: "launcher-recorded", IndexPartial: true, Integrity: "unverified" },
            "Launcher state does not certify game integrity or index completeness");
        File.Delete(manifest);
        Check(InstallationStatus.Read(root, false).LauncherState == "manifest-not-found", "Folder recognition does not establish a launcher installation");
    }

    sealed class FixtureSource(List<IndexedFile> files, bool partial) : IStorageSource
    {
        public IReadOnlyList<StorageInfo> List() => [];
        public ScanResult Scan(StorageInfo storage, IProgress<ScanProgress>? progress, CancellationToken cancellation,
            Action<IndexedFile>? index = null, UnchangedFile? unchanged = null)
        {
            foreach (var file in files) index?.Invoke(file);
            return new(storage, new Folder(storage.Id) { Partial = partial }, [], false);
        }
    }

    static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    static void Reject(Action action, string message)
    {
        try { action(); } catch (IOException) { return; }
        throw new Exception(message);
    }
}
