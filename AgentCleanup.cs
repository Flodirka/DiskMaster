using System.Globalization;

namespace DiskMaster;

static class AgentCleanup
{
    public static AgentFileStamp Preview(CatalogFile file, AgentFileStamp? expected = null)
    {
        if (file.Cloud || file.Installation is not null || !AgentPaths.Within(file.Path, file.Source)
            || file.Category is "system" or "apps" or "games" or "dev"
            || file.Size is not long size || !DateTimeOffset.TryParse(file.Modified, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var modified))
            throw new IOException("Cleanup requires an exact local file outside managed software, with known size and timestamp.");
        AgentPaths.CheckPath(file.Path);
        if (new LauncherFolders(FileKinds.FindInstallations()).Find(file.Path) is not null
            || new AiStorage([]).Match(file.Path) is { Managed: true })
            throw new IOException("The current path belongs to managed software. Use the owning application's controls.");
        return AgentTransfer.Stamp(new(file.Id, file.Path, "", size, file.Allocated, modified.UtcDateTime,
            "Cleanup preview", Stamp: expected));
    }

    public static void Validate(AgentWorkspace workspace, PlanSupplement action)
    {
        if (action is not { Type: "recycle", State: AgentMoveState.Ready, File: { } file, Stamp: { } stamp }
            || workspace.Catalog.FindPath(file.StorageId, file.Path) is not { } current
            || !AgentPlanContract.SameFile(file, current))
            throw new IOException("The cleanup preview is stale. Request a new draft.");
        Preview(current, stamp);
    }
}
