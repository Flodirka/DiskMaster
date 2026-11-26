using System.Globalization;
using System.Text.Json.Serialization;

namespace DiskMaster;

[JsonConverter(typeof(JsonStringEnumConverter<AgentMoveState>))]
enum AgentMoveState { Ready, Blocked, Moving, Moved, Skipped, Copied, AlreadyAbsent, AlreadyMoved, Changed, Unavailable, Recycled, Completed }

record AgentMoveRequest(long FileId, int DestinationFolder, string Reason, string? RelativePath = null);
record AgentProposedMove(long FileId, string Path, long? Size, string? Modified, string Reason, string? RelativePath,
    string? SourceId = null, long? Allocated = null, AgentMoveState State = AgentMoveState.Ready, string? Result = null);

record AgentMove(long FileId, string Source, string Destination, long Size, long? Allocated, DateTime ModifiedUtc,
    string Reason, AgentMoveState State = AgentMoveState.Ready, string? Result = null, AgentFileStamp? Stamp = null);

record AgentFileStamp(uint Volume, uint IndexHigh, uint IndexLow, long ChangeTime);

record AgentPlanRequest(string Client, string? Project, string? Origin, string? Destination, string? ScanRequestId = null);
record AgentScanRequest(string Id, string Client, string Mode, string? Project, string? Origin, StorageInfo[] Volumes, bool English);
record AgentPlan(string Revision, string Mode, string Goal, long ReserveBytes, AgentMove[] Items, string[] Suggestions,
    string[]? LocalFolders = null, string[]? RequestedFolders = null, AgentPlanRequest? Request = null,
    AgentProposedMove[]? ProposedMoves = null, string[]? ScanSources = null, PlanEvidence? Evidence = null, bool Started = false,
    string[]? IncludedSteps = null, DateTimeOffset? CheckedAt = null, PlanCheck? Check = null);
record PlanCheck(int Ready, int Changed, int Unavailable, int Absent);

static class AgentPlans
{
    public const string Kind = "agent-plan";
    public const string HealthKind = "health-plan";
    const long GiB = 1024L * 1024 * 1024;

    public static AgentPlan PreviewScanMoves(AgentWorkspace workspace, AgentPlan draft, string destination)
    {
        if (draft.Request is not { ScanRequestId: not null } request || draft.ProposedMoves is not { Length: > 0 } moves
            || draft.Items.Any(item => item.State is AgentMoveState.Moving or AgentMoveState.Moved or AgentMoveState.Copied or AgentMoveState.AlreadyMoved))
            throw new IOException("В плане нет предложенных переносов.");
        var pending = moves.Where(move => move.State is AgentMoveState.Ready or AgentMoveState.Blocked).ToArray();
        if (pending.Length == 0) throw new IOException("В плане нет ожидающих переносов.");
        var resolved = pending.Select(move =>
        {
            var file = move.SourceId is null ? workspace.Catalog.Get(move.FileId) : workspace.Catalog.FindPath(move.SourceId, move.Path);
            if (file is not { Cloud: false } || file.Path != move.Path || file.Size != move.Size || file.Modified != move.Modified)
                throw new IOException("Обновите план по текущему индексу.");
            return (Move: move with { FileId = file.Id }, file.Source);
        }).ToArray();
        var roots = resolved.Select(item => item.Source).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var access = new AgentAccess("", [AgentPaths.Folder(destination)], roots);
        return Create(workspace, draft.Mode, draft.Goal,
            resolved.Select(item => new AgentMoveRequest(item.Move.FileId, 0, item.Move.Reason, item.Move.RelativePath)).ToArray(),
            draft.Suggestions, (int)(draft.ReserveBytes / GiB), access) with
        {
            Request = request with { Destination = access.Folders[0] },
            ProposedMoves = [.. resolved.Select(item => item.Move), .. moves.Except(pending)],
            Evidence = draft.Evidence, Started = draft.Started, IncludedSteps = draft.IncludedSteps,
            CheckedAt = draft.CheckedAt, Check = draft.Check
        };
    }

    static void Validate(string mode, string goal, int moves, string[] suggestions, int reserveGiB)
    {
        if (mode is not ("space" or "organize") || string.IsNullOrWhiteSpace(goal) || goal.Length > 500
            || moves > AgentWorkspace.MaximumMoves || suggestions.Length > 20
            || moves + suggestions.Length == 0 || reserveGiB is < 0 or > 1024)
            throw new IOException("Проверьте цель, число предложений и резерв места.");
        if (suggestions.Any(text => string.IsNullOrWhiteSpace(text) || text.Length > 500))
            throw new IOException("Сократите длинные предложения.");
    }

    public static AgentPlan Create(AgentWorkspace workspace, string mode, string goal, AgentMoveRequest[] requests,
        string[] suggestions, int reserveGiB, AgentAccess? localAccess = null)
    {
        Validate(mode, goal, requests?.Length ?? 0, suggestions, reserveGiB);
        if (requests is null || requests.Select(request => request.FileId).Distinct().Count() != requests.Length)
            throw new IOException("У каждого файла должно быть одно назначение.");

        var access = localAccess ?? workspace.Access();
        if (access.Folders.Length == 0) throw new IOException("Выберите папки в настройках агента DiskMaster.");
        var items = new List<AgentMove>(requests.Length);
        var remaining = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long reserve = reserveGiB * GiB;
        foreach (var request in requests)
        {
            if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500)
                throw new IOException("Добавьте краткую причину к каждому переносу.");
            var file = workspace.Catalog.Get(request.FileId);
            string? from = file is not { Cloud: false } ? null : access.Sources is { } roots
                ? roots.FirstOrDefault(root => root.Equals(file.Source, StringComparison.OrdinalIgnoreCase) && AgentPaths.Within(file.Path, root))
                : access.Folders.Where(folder => AgentPaths.Within(file.Path, folder)).MaxBy(folder => folder.Length);
            if (file is null || from is null) throw new IOException("Один из файлов отсутствует в индексе выбранных папок.");
            string targetFolder = AgentWorkspace.FolderAt(access, request.DestinationFolder);
            string relative = Path.GetRelativePath(from, file.Path);
            if (mode == "space")
            {
                if (!string.IsNullOrEmpty(request.RelativePath))
                    throw new IOException("В режиме освобождения места DiskMaster сохраняет имена и структуру папок.");
                if (!Path.EndsInDirectorySeparator(from)) relative = Path.Combine(Path.GetFileName(from), relative);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(request.RelativePath))
                    throw new IOException("Укажите относительный путь к файлу в новой структуре.");
                relative = request.RelativePath;
            }
            string destination = AgentPaths.Combine(targetFolder, relative);
            if (!Path.GetExtension(destination).Equals(Path.GetExtension(file.Path), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Сохраните расширение исходного файла.");
            bool known = DateTimeOffset.TryParse(file.Modified, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var modified);
            var item = new AgentMove(file.Id, file.Path, destination, file.Size ?? 0, file.Allocated, modified.UtcDateTime, request.Reason);
            try
            {
                if (file.Installation != null) throw new IOException("Файл относится к установленной программе или игре.");
                if (file.Size is null || !known) throw new IOException("Обновите индекс исходной папки.");
                if (mode == "space" && SameDrive(item)) throw new IOException("Этот перенос не освободит место на исходном диске.");
                CheckMove(item, access, reserve);
                item = item with { Stamp = AgentTransfer.Stamp(item) };
                if (!destinations.Add(destination)) throw new IOException("В плане уже есть файл с этим целевым путём.");
                if (!SameDrive(item))
                {
                    string drive = Path.GetPathRoot(destination)!;
                    long free = remaining.TryGetValue(drive, out long previous) ? previous : new DriveInfo(drive).AvailableFreeSpace;
                    long needed = CopyBudget(item.Size);
                    if (free - reserve < needed) throw new IOException("На диске не хватит места для всего плана с заданным резервом.");
                    remaining[drive] = free - needed;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                item = item with { State = AgentMoveState.Blocked, Result = MoveError(error) };
            }
            items.Add(item);
        }
        return new(access.Revision, mode, goal.Trim(), reserve, items.ToArray(), suggestions, localAccess?.Folders, access.Folders,
            ScanSources: access.Sources);
    }

    public static void CheckMove(AgentMove item, AgentAccess access, long reserve)
    {
        if (!(access.Sources ?? access.Folders).Any(folder => AgentPaths.Within(item.Source, folder))
            || !access.Folders.Any(folder => AgentPaths.Within(item.Destination, folder)))
            throw new IOException("Путь больше не входит в выбранную область.");
        AgentPaths.CheckPath(item.Source);
        AgentPaths.CheckPath(item.Destination);
        var source = new FileInfo(item.Source);
        if (!source.Exists || source.Length != item.Size || source.LastWriteTimeUtc != item.ModifiedUtc)
            throw new IOException("Исходный файл изменился или недоступен. Обновите индекс.");
        if (PathExists(item.Destination)) throw new IOException("Целевой путь уже занят.");
        if (!SameDrive(item))
        {
            var destination = new DriveInfo(Path.GetPathRoot(item.Destination)!);
            if (new DriveInfo(Path.GetPathRoot(item.Source)!).DriveFormat != "NTFS" || destination.DriveFormat != "NTFS")
                throw new IOException("Перенос между дисками доступен для томов NTFS.");
            if (!destination.IsReady || destination.AvailableFreeSpace - reserve < CopyBudget(item.Size))
                throw new IOException("На целевом диске недостаточно места с заданным резервом.");
        }
    }

    public static bool SameDrive(AgentMove item) =>
        string.Equals(Path.GetPathRoot(item.Source), Path.GetPathRoot(item.Destination), StringComparison.OrdinalIgnoreCase);

    static bool PathExists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    static long CopyBudget(long size) => size > long.MaxValue - 65535 ? long.MaxValue : (size + 65535) / 65536 * 65536;

    public static string MoveError(Exception error) => error is UnauthorizedAccessException
        ? "Windows запретила доступ к файлу или папке."
        : error.Message;
}
