using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace DiskMaster;

record PlanCoverage(string Source, long Files, string Finding, string? EvidenceId = null);
record PlanInputAction(
    [property: Description("move, recycle, recycle_duplicate, or review")] string Type,
    [property: Description("Short reason based on the indexed evidence.")] string Reason,
    long? FileId = null, string? Source = null, string? Folder = null,
    long? KeepFileId = null, string? RelativePath = null, string? Procedure = null, string? Completion = null);
record PlanSubmission(
    [property: Description("Must be 3.")] int SchemaVersion,
    string CatalogRevision,
    [property: Description("space for cleanup, organize for reorganization. Use the requested mode.")] string Mode,
    string Goal, int ReserveGiB, PlanCoverage[] Coverage, PlanInputAction[] Actions, string[]? Findings = null);

record PlanSupplement(string Type, string Reason, CatalogFile? File, FolderKey? Folder, CatalogFile? Keeper,
    AgentMoveState State = AgentMoveState.Ready, string? Result = null, string? Procedure = null, string? Completion = null,
    AgentFileStamp? Stamp = null, long? IndexedFiles = null, long? IndexedBytes = null, long? IndexedAllocated = null);
record PlanObservation(string Id, string Source, string Path, string? Query, string? Category, long Files, bool Folder, bool Aggregate = false);
record PlanEvidence(int SchemaVersion, string CatalogRevision, PlanCoverage[] Coverage, PlanSupplement[] Actions,
    PlanObservation[]? Observations = null, string[]? Findings = null);
record SavedAgentDraft(long DraftId, int ProposedMoves, int RecycleActions, int ReviewActions);

static class AgentPlanContract
{
    public const int Version = 3;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        PropertyNameCaseInsensitive = false,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public static JsonElement Schema { get; } = ExportSchema();

    static JsonElement ExportSchema()
    {
        var schema = Json.GetJsonSchemaAsNode(typeof(PlanSubmission)).AsObject();
        schema["$schema"] = "https://json-schema.org/draft/2020-12/schema";
        var properties = schema["properties"]!;
        properties["schemaVersion"]!["const"] = Version;
        var coverage = properties["coverage"]!["items"]!;
        coverage["required"]!.AsArray().Add("evidenceId");
        properties["mode"]!["enum"] = new JsonArray("space", "organize");
        properties["reserveGiB"]!["minimum"] = 0;
        properties["reserveGiB"]!["maximum"] = 1024;
        properties["actions"]!["minItems"] = 0;
        properties["actions"]!["maxItems"] = AgentWorkspace.MaximumMoves;
        properties["actions"]!["items"]!["properties"]!["type"]!["enum"] = new JsonArray("move", "recycle", "recycle_duplicate", "review");
        properties["goal"]!["maxLength"] = 240;
        coverage["properties"]!["finding"]!["maxLength"] = 240;
        coverage["properties"]!["evidenceId"]!["pattern"] = "^[a-f0-9]{32}$";
        var action = properties["actions"]!["items"]!;
        action["properties"]!["reason"]!["maxLength"] = 240;
        action["properties"]!["procedure"]!["maxLength"] = 2000;
        action["properties"]!["completion"]!["maxLength"] = 1000;
        action["allOf"] = JsonNode.Parse("""
            [{"if":{"properties":{"type":{"const":"review"}}},"then":{"required":["procedure","completion"],
              "properties":{"procedure":{"type":"string","minLength":1},"completion":{"type":"string","minLength":1}}}}]
            """);
        properties["findings"]!["maxItems"] = 30;
        properties["findings"]!["items"]!["maxLength"] = 2000;
        return JsonSerializer.SerializeToElement(schema);
    }

    public static SavedAgentDraft Save(AgentWorkspace workspace, AgentScanRequest request, JsonElement json,
        Func<string, string, string, PlanObservation?> observed, CancellationToken token)
    {
        PlanSubmission input;
        try
        {
            input = json.Deserialize<PlanSubmission>(Json) ?? throw new JsonException("A JSON plan object is required.");
        }
        catch (JsonException error)
        {
            throw new IOException("Invalid plan JSON at " + (error.Path ?? "$") + ". Use diskmaster_plan_schema.", error);
        }
        var plan = Build(workspace, request, input, observed, token);
        long id = workspace.Archive.SaveCurrentPlan(AgentPlans.Kind, plan.Goal, plan);
        return new(id, plan.ProposedMoves?.Length ?? 0,
            plan.Evidence!.Actions.Count(item => item.Type is "recycle" or "recycle_duplicate"),
            plan.Evidence.Actions.Count(item => item.Type == "review"));
    }

    static AgentPlan Build(AgentWorkspace workspace, AgentScanRequest request, PlanSubmission input,
        Func<string, string, string, PlanObservation?> observed, CancellationToken token)
    {
        var catalog = workspace.Catalog;
        if (input.SchemaVersion != Version || (request.Mode is "space" or "organize" && input.Mode != request.Mode)
            || input.Mode is not ("space" or "organize")
            || !Short(input.Goal) || input.ReserveGiB is < 0 or > 1024
            || input.Actions.Length > AgentWorkspace.MaximumMoves
            || input.Findings is { Length: > 30 } || input.Findings?.Any(text => string.IsNullOrWhiteSpace(text) || text.Length > 2000) == true)
            throw new IOException("Check the schema version, requested mode, goal, reserve and number of actions.");
        if (catalog.SummaryVersion() != input.CatalogRevision)
            throw new IOException("The catalog changed. Read diskmaster_health and update the assessment.");
        var sources = catalog.Status(token);
        const string coverageError = "For every source, include its indexed file count, a concrete finding and an evidenceId from an unfiltered source-root diskmaster_analyze at this revision. Samples are not source coverage.";
        if (sources.Count == 0 || input.Coverage.Length != sources.Count) throw new IOException(coverageError);
        var observations = new List<PlanObservation>();
        foreach (var source in sources)
        {
            var entries = input.Coverage.Where(entry => entry?.Source == source.Id).ToArray();
            if (entries is not [{ EvidenceId: { Length: 32 } evidenceId } entry] || entry.Files != source.Files
                || !Short(entry.Finding) || observed(source.Id, input.CatalogRevision, evidenceId) is not { Aggregate: true } observation
                || observation.Files != source.Files || observation.Path != catalog.GetFolderKey(source.Id, "").Path
                || !string.IsNullOrEmpty(observation.Category) || !string.IsNullOrEmpty(observation.Query))
                throw new IOException(coverageError);
            observations.Add(observation);
        }

        var moves = new List<AgentProposedMove>();
        var supplements = new List<PlanSupplement>();
        var mutations = new HashSet<long>();
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DuplicateReport? duplicates = null;
        foreach (var action in input.Actions)
        {
            token.ThrowIfCancellationRequested();
            if (action is null || !Short(action.Reason))
                throw new IOException("Every action requires a short reason.");
            bool folderAction = action.FileId is null && action.Source is { Length: > 0 } && action.Folder is { Length: > 0 };
            bool fileAction = action.FileId > 0 && action.Source is null && action.Folder is null;
            if (!folderAction && !fileAction) throw new IOException("Use an indexed file ID or a source and folder.");
            var file = fileAction ? catalog.Get(action.FileId!.Value) ?? throw new IOException("A file ID is stale.") : null;
            var folder = folderAction ? catalog.GetFolderKey(action.Source!, action.Folder!) : null;
            if (folder is not null && folder.Path != folder.Root
                && !workspace.FolderIndexes.Open(folder.Source, folder.Path, token).Exists)
                throw new IOException("A folder is not in the index.");

            switch (action.Type)
            {
                case "review" when action.KeepFileId is null && action.RelativePath is null:
                    if (string.IsNullOrWhiteSpace(action.Procedure) || action.Procedure.Length > 2000
                        || string.IsNullOrWhiteSpace(action.Completion) || action.Completion.Length > 1000)
                        throw new IOException("A manual review requires exact procedure and observable completion, including the application to use when relevant.");
                    var measure = folder is null ? null : catalog.Analyze(folder.Source, folder.Path, token: token);
                    supplements.Add(new("review", action.Reason, file, folder, null, Procedure: action.Procedure, Completion: action.Completion,
                        IndexedFiles: measure?.Files, IndexedBytes: measure?.Bytes,
                        IndexedAllocated: measure?.UnknownAllocation == 0 ? measure.Allocated : null));
                    break;
                case "recycle" when action.KeepFileId is null && action.RelativePath is null:
                    if (file is not null) AddRecycle(file, action);
                    else
                    {
                        if (folder!.Cloud || folder.Path == folder.Root) throw new IOException("Choose an indexed local subfolder.");
                        var analysis = catalog.Analyze(folder.Source, folder.Path, token: token);
                        if (analysis.Files is < 1 or > AgentWorkspace.MaximumMoves)
                            throw new IOException("Folder cleanup expands to 1–100 exact indexed files. Choose a smaller scope.");
                        long? next = 0;
                        while (next is long after)
                        {
                            var page = catalog.Page(input.CatalogRevision, after, folder.Source, folder.Path, token: token);
                            foreach (var entry in page.Files) AddRecycle(entry, action);
                            next = page.Next;
                        }
                    }
                    break;
                case "recycle_duplicate" when file is { Cloud: false, Installation: null } && action.KeepFileId > 0
                    && action.RelativePath is null && action.KeepFileId != file.Id:
                    duplicates ??= workspace.Archive.Latest("duplicates") is { } report
                        ? workspace.Archive.Load<DuplicateReport>(report.Id, "duplicates") : new([], 0, 0);
                    var keeper = catalog.Get(action.KeepFileId.Value);
                    if (keeper is not { Cloud: false } || !duplicates.Groups.Any(group => group.LocalExact
                        && group.Files.Any(candidate => SameFile(file, candidate)) && group.Files.Any(candidate => SameFile(keeper, candidate))))
                        throw new IOException("Recycling requires a verified local duplicate and a valid copy to keep.");
                    AddMutation(file.Id);
                    supplements.Add(new("recycle_duplicate", action.Reason, file, null, keeper));
                    break;
                case "move" when action.KeepFileId is null && (input.Mode == "space" ? action.RelativePath is null : action.RelativePath is { Length: > 0 }):
                    if (file is not null) AddMove(file, action.RelativePath, action.Reason);
                    else
                    {
                        var scope = folder!;
                        if (scope.Cloud || scope.Path == scope.Root) throw new IOException("Choose an indexed local subfolder.");
                        int first = moves.Count;
                        long? next = 0;
                        while (next is long after)
                        {
                            var page = catalog.Page(input.CatalogRevision, after, scope.Source, scope.Path, token: token);
                            foreach (var entry in page.Files)
                            {
                                string? target = action.RelativePath is null ? null
                                    : Path.Combine(action.RelativePath, Path.GetRelativePath(scope.Path, entry.Path));
                                AddMove(entry, target, action.Reason);
                            }
                            next = page.Next;
                        }
                        if (moves.Count == first)
                            throw new IOException("Select a folder with indexed files.");
                    }
                    break;
                default:
                    throw new IOException("The action type and its target, destination or retained copy do not match.");
            }
        }
        if (supplements.Any(action => action.Keeper is { } keep && mutations.Contains(keep.Id)))
            throw new IOException("A copy to keep cannot be moved or recycled in the same plan.");
        if (catalog.SummaryVersion() != input.CatalogRevision)
            throw new IOException("The catalog changed while validating the plan.");
        return new("", input.Mode, input.Goal.Trim(), (long)input.ReserveGiB << 30, [], [],
            Request: new(request.Client, request.Project, request.Origin, null, request.Id),
            ProposedMoves: moves.ToArray(),
            Evidence: new(input.SchemaVersion, input.CatalogRevision, input.Coverage, supplements.ToArray(), observations.ToArray(), input.Findings));

        void AddRecycle(CatalogFile target, PlanInputAction action)
        {
            var stamp = AgentCleanup.Preview(target);
            AddMutation(target.Id);
            supplements.Add(new("recycle", action.Reason, target, null, null, Procedure: action.Procedure,
                Completion: "The exact file is absent after Windows confirms recycling.", Stamp: stamp));
        }

        void AddMutation(long id)
        {
            if (!mutations.Add(id)) throw new IOException("Each indexed file can be changed once per plan.");
            if (mutations.Count > AgentWorkspace.MaximumMoves)
                throw new IOException("This plan contains more than 100 file operations. Use smaller folder scopes.");
        }

        void AddMove(CatalogFile file, string? relative, string reason)
        {
            if (file is not { Cloud: false, Installation: null } || !AgentPaths.Within(file.Path, file.Source))
                throw new IOException("A move requires indexed local files outside installed applications.");
            if (relative is not null)
            {
                string full = AgentPaths.Combine(file.Source, relative);
                if (!Path.GetExtension(full).Equals(Path.GetExtension(file.Path), StringComparison.OrdinalIgnoreCase)
                    || !destinations.Add(relative.Replace('/', '\\')))
                    throw new IOException("Preserve file extensions and supply a unique destination for every file.");
            }
            AddMutation(file.Id);
            moves.Add(new(file.Id, file.Path, file.Size, file.Modified, reason, relative, file.StorageId, file.Allocated));
        }
    }

    public static bool SameFile(CatalogFile a, CatalogFile b) =>
        a.StorageId == b.StorageId && a.Path == b.Path && a.Size == b.Size && a.Modified == b.Modified;

    static bool Short(string? text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 240;
}
