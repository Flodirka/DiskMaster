using System.Globalization;

namespace DiskMaster;

static class AgentPlanReview
{
    public static async Task<AgentPlan> RefreshAsync(AgentWorkspace workspace, AgentPlan plan, CancellationToken token,
        Func<string, string, CancellationToken, Task<(bool Directory, IndexedFile? File)?>>? readCloud = null)
    {
        var catalog = workspace.Catalog;
        var proposals = plan.ProposedMoves?.ToArray();
        var items = plan.Items.ToArray();
        var actions = plan.Evidence?.Actions.ToArray();
        for (int proposalIndex = 0; proposalIndex < (proposals?.Length ?? 0); proposalIndex++)
        {
            token.ThrowIfCancellationRequested();
            var proposal = proposals![proposalIndex];
            int itemIndex = Array.FindIndex(items, item => item.FileId == proposal.FileId);
            AgentMove? preview = itemIndex < 0 ? null : items[itemIndex];
            if (!DateTimeOffset.TryParse(proposal.Modified, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var modified)
                || proposal.Size is not long size) continue;
            var live = Observe(proposal.Path, size, modified.UtcDateTime);
            var indexed = proposal.SourceId is null ? catalog.Get(proposal.FileId) : catalog.FindPath(proposal.SourceId, proposal.Path);
            bool same = indexed is not null && indexed.Path == proposal.Path && indexed.Size == proposal.Size && indexed.Modified == proposal.Modified;
            if (preview?.State is AgentMoveState.Moved or AgentMoveState.AlreadyMoved)
            {
                var destination = Observe(preview.Destination, preview.Size, preview.ModifiedUtc);
                if (destination is not AgentMoveState.Ready)
                    items[itemIndex] = preview with { State = destination, Result = "The verified destination has changed." };
                else if (same && live == AgentMoveState.AlreadyAbsent)
                    catalog.RecordMove(indexed!.Id, preview.Destination, workspace.IndexFor(Path.GetDirectoryName(preview.Destination)!)?.Id);
                continue;
            }
            if (live == AgentMoveState.Ready && (!same || preview?.Stamp is not null && !VerifiedIdentity(preview.Source, preview, includeChangeTime: true)))
                live = AgentMoveState.Changed;
            if (live == AgentMoveState.AlreadyAbsent)
            {
                if (preview is not null && VerifiedIdentity(preview.Destination, preview, includeChangeTime: false))
                {
                    live = AgentMoveState.AlreadyMoved;
                    if (same) catalog.RecordMove(indexed!.Id, preview.Destination,
                        workspace.IndexFor(Path.GetDirectoryName(preview.Destination)!)?.Id);
                }
                else if (same) catalog.Remove(indexed!.Id);
            }
            string? result = Message(live);
            proposals![proposalIndex] = proposal with { State = live, Result = result };
            if (preview is not null && live != AgentMoveState.Ready)
                items[itemIndex] = preview with { State = live, Result = result };
        }
        if (actions is not null)
        {
            for (int index = 0; index < actions.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var action = actions[index];
                if (action.State is AgentMoveState.Recycled or AgentMoveState.Completed) continue;
                AgentMoveState live;
                if (action.Folder is { } folder)
                {
                    live = folder.Cloud ? (await ObserveCloud(folder.Source, folder.Path.TrimEnd('/'), null, token)).State
                        : ObserveFolder(folder.Path);
                    // Missing roots may be disconnected; keep their index available until the source is scanned.
                    if (live == AgentMoveState.AlreadyAbsent && folder.Path == folder.Root) live = AgentMoveState.Unavailable;
                    if (live == AgentMoveState.AlreadyAbsent) catalog.RemoveMissingFolder(folder);
                }
                else if (action.File is { } file)
                {
                    var indexed = catalog.FindPath(file.StorageId, file.Path);
                    bool same = indexed is not null && AgentPlanContract.SameFile(file, indexed)
                        && (!file.Cloud || file.Hashes == indexed.Hashes);
                    if (file.Cloud)
                    {
                        var observed = await ObserveCloud(file.StorageId, file.Path, file, token);
                        live = observed.State;
                        if (same && live == AgentMoveState.Changed && observed.File is { } changed)
                            catalog.RecordRemoteMetadata(indexed!, changed);
                    }
                    else live = Observe(file);
                    if (live == AgentMoveState.Ready && !same) live = AgentMoveState.Changed;
                    if (live == AgentMoveState.Ready && action.Type == "recycle")
                    {
                        try { AgentCleanup.Validate(workspace, action); }
                        catch (IOException) { live = AgentMoveState.Changed; }
                        catch (UnauthorizedAccessException) { live = AgentMoveState.Unavailable; }
                    }
                    if (live == AgentMoveState.AlreadyAbsent && same) catalog.Remove(indexed!.Id);
                }
                else continue;
                actions[index] = action with { State = live, Result = action.Folder is null ? Message(live) : live switch
                {
                    AgentMoveState.Ready => "The folder is present at its indexed path.",
                    AgentMoveState.AlreadyAbsent => "The folder is absent at its indexed path.",
                    AgentMoveState.Changed => "The indexed path now points to a file.",
                    _ => Message(live)
                } };
            }
        }
        var states = AgentPlanSteps.States(plan with { ProposedMoves = proposals, Items = items,
            Evidence = plan.Evidence is null ? null : plan.Evidence with { Actions = actions! } }).Values;
        return plan with { ProposedMoves = proposals, Items = items, CheckedAt = DateTimeOffset.UtcNow,
            Check = new(states.Count(state => state == AgentMoveState.Ready), states.Count(state => state == AgentMoveState.Changed),
                states.Count(state => state is AgentMoveState.Unavailable or AgentMoveState.Blocked), states.Count(state => state == AgentMoveState.AlreadyAbsent)),
            Evidence = plan.Evidence is null ? null : plan.Evidence with { Actions = actions! } };

        async Task<(AgentMoveState State, IndexedFile? File)> ObserveCloud(string source, string path, CatalogFile? file, CancellationToken cancellation)
        {
            if (readCloud is null) return (AgentMoveState.Unavailable, null);
            try
            {
                var entry = await readCloud(source, path, cancellation);
                if (entry is null) return (AgentMoveState.AlreadyAbsent, null);
                if (file is null) return (entry.Value.Directory ? AgentMoveState.Ready : AgentMoveState.Changed, null);
                if (entry.Value.File is not { } actual) return (AgentMoveState.Changed, null);
                if (file.Size is long size && actual.Size is long length && size != length) return (AgentMoveState.Changed, actual);
                var hashes = Duplicates.ReadHashes(actual.Hashes).ToDictionary();
                var expectedHashes = Duplicates.ReadHashes(file.Hashes).Where(pair => hashes.ContainsKey(pair.Key)).ToArray();
                if (expectedHashes.Any(pair => !string.Equals(pair.Value, hashes[pair.Key], StringComparison.OrdinalIgnoreCase)))
                    return (AgentMoveState.Changed, actual);
                if (actual.Modified is { } modified && DateTimeOffset.TryParse(file.Modified, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var expected))
                    return (modified == expected ? AgentMoveState.Ready : AgentMoveState.Changed, actual);
                return (expectedHashes.Length > 0 ? AgentMoveState.Ready : AgentMoveState.Unavailable, actual);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                or KeyNotFoundException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { return (AgentMoveState.Unavailable, null); }
        }
    }

    static AgentMoveState ObserveFolder(string path)
    {
        try
        {
            path = Path.TrimEndingDirectorySeparator(path);
            string? root = Path.GetPathRoot(path);
            if (root is null || !new DriveInfo(root).IsReady) return AgentMoveState.Unavailable;
            AgentPaths.CheckPath(path);
            return (File.GetAttributes(path) & FileAttributes.Directory) != 0 ? AgentMoveState.Ready : AgentMoveState.Changed;
        }
        catch (FileNotFoundException) { return AgentMoveState.AlreadyAbsent; }
        catch (DirectoryNotFoundException) { return AgentMoveState.AlreadyAbsent; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return AgentMoveState.Unavailable; }
    }

    public static AgentMoveState Observe(CatalogFile file) =>
        DateTimeOffset.TryParse(file.Modified, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time) && file.Size is long size
            ? Observe(file.Path, size, time.UtcDateTime) : AgentMoveState.Unavailable;

    public static AgentMoveState Observe(string path, long size, DateTime modified)
    {
        try
        {
            string? root = Path.GetPathRoot(path);
            if (root is null || !new DriveInfo(root).IsReady) return AgentMoveState.Unavailable;
            AgentPaths.CheckPath(path);
            var attributes = File.GetAttributes(path);
            var file = new FileInfo(path);
            return (attributes & FileAttributes.Directory) == 0 && file.Length == size && file.LastWriteTimeUtc == modified
                ? AgentMoveState.Ready : AgentMoveState.Changed;
        }
        catch (FileNotFoundException) { return AgentMoveState.AlreadyAbsent; }
        catch (DirectoryNotFoundException) { return AgentMoveState.AlreadyAbsent; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return AgentMoveState.Unavailable; }
    }

    static bool VerifiedIdentity(string path, AgentMove move, bool includeChangeTime)
    {
        if (move.Stamp is not { } expected || Observe(path, move.Size, move.ModifiedUtc) != AgentMoveState.Ready)
            return false;
        try
        {
            var actual = AgentTransfer.Stamp(move with { Source = path, Stamp = null });
            return actual.Volume == expected.Volume && actual.IndexHigh == expected.IndexHigh && actual.IndexLow == expected.IndexLow
                && (!includeChangeTime || actual.ChangeTime == expected.ChangeTime);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    static string? Message(AgentMoveState state) => state switch
    {
        AgentMoveState.AlreadyAbsent => "The file is absent at its original location.",
        AgentMoveState.AlreadyMoved => "File identity verified at the destination.",
        AgentMoveState.Changed => "The file differs from the indexed evidence.",
        AgentMoveState.Unavailable => "DiskMaster could not check the location.",
        _ => null
    };
}
