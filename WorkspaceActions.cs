using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DiskMaster;

sealed partial class WebForm
{
    readonly Catalog catalog = new(Path.Combine(AppData, "catalog.sqlite"));
    readonly ReportArchive archive = new(Path.Combine(AppData, "reports.sqlite"));
    readonly RcloneSource rclone = new();
    List<StorageInfo> cloudVolumes = [];
    DateTimeOffset quotaTime;
    CancellationTokenSource? workspace;
    bool stoppingWorkspace;
    DuplicateReport? duplicateReport;
    CategoryReport? categoryReport;
    string? categoryReportVersion;
    CancellationTokenSource? indexRead;
    CancellationTokenSource? healthRead;
    bool refreshingLocalIndex;
    bool warmingHealth;
    IReadOnlyList<StorageInfo> connectionSources = [];
    IReadOnlyList<StorageInfo> localVolumes = [];
    (ReportEntry Entry, string Status, Stack<Folder> Folders, List<ScanIssue> Issues)? historyScan;
    (ReportEntry Entry, DuplicateReport Report)? historyDuplicates;
    int historyRequest;
    RcloneSource.Setup? setup;

    async Task RefreshIndexStatusAsync(bool background = false)
    {
        try
        {
            var index = await Task.Run(() => new { version = catalog.SummaryVersion(), entries = catalog.Status() });
            if (IsDisposed || indexRefreshStop.IsCancellationRequested) return;
            localIndexRefresh.Synchronize(index.entries, AppData);
            Send(new { type = "indexStatus", index.version, background, entries = index.entries.Select(item => new
            {
                item.Id, item.Name, item.Cloud, item.Updated, item.Partial, item.Files,
                needsRefresh = localIndexRefresh.NeedsRefresh(item.Id)
            }) });
        }
        catch (Exception e) { Send(new { type = "workspaceError", text = Ui("The index is unavailable. ", "Индекс недоступен. ") + e.Message }); }
    }

    async Task RefreshLocalChangesAsync()
    {
        if (refreshingLocalIndex || warmingHealth || scan is not null || workspace is not null || loading) return;
        var refresh = localIndexRefresh.Prepare(catalog, AppData);
        if (refresh is null) { await WarmHealthAsync(); return; }
        refreshingLocalIndex = true;
        try
        {
            if (await Task.Run(() => refresh(indexRefreshStop.Token)))
                await RefreshIndexStatusAsync(background: true);
        }
        catch (Exception error) when (error is OperationCanceledException or SqliteException or IOException or UnauthorizedAccessException) { }
        finally { refreshingLocalIndex = false; }
        await WarmHealthAsync();
    }

    async Task WarmHealthAsync()
    {
        if (warmingHealth || refreshingLocalIndex || scan is not null || workspace is not null || loading || IsDisposed) return;
        warmingHealth = true;
        try
        {
            string version = await Task.Run(catalog.SummaryVersion);
            if (categoryReportVersion == version) return;
            var report = await Task.Run(() => catalog.BuildCategoryReport(30, indexRefreshStop.Token));
            if (IsDisposed || indexRefreshStop.IsCancellationRequested || version != await Task.Run(catalog.SummaryVersion)) return;
            categoryReport = report;
            categoryReportVersion = version;
            Send(new { type = "healthReady", version });
        }
        catch (Exception error) when (error is OperationCanceledException or SqliteException or IOException or UnauthorizedAccessException) { }
        finally { warmingHealth = false; }
    }

    async Task RefreshConnectionSourcesAsync()
    {
        try
        {
            connectionSources = await Task.Run(() => rclone.List().Select(volume =>
                catalog.LoadSummary<StorageInfo>("quota:" + volume.Id, "1") is { } quota
                    ? volume with { Total = quota.Total, Used = quota.Used, Free = quota.Free, State = quota.State }
                    : volume).ToList());
            Send(new { type = "connectionSources", entries = connectionSources });
        }
        catch (Exception e) when (e is IOException or JsonException or OperationCanceledException) { }
    }

    async Task RefreshProvidersAsync()
    {
        try { Send(new { type = "cloudProviders", providers = await Task.Run(() => rclone.Providers()) }); }
        catch (Exception e) when (e is IOException or JsonException or OperationCanceledException) { }
    }

    async Task ReceiveWorkspaceAsync(JsonElement message)
    {
        string? kind = message.GetProperty("type").GetString();
        if (kind is "history" or "openHistory" or "historyFolder" or "historyUp" or "historyIssues" or "historyDuplicatePage" or "historyClose")
        {
            await ReceiveHistoryAsync(kind, message);
            return;
        }
        if (kind is "agentChatTest" or "agentChatSend" or "agentChatCancel" or "agentChatReset" or "agentChatHistory" or "agentChatOpen"
            or "agentChatModels" or "agentChatOpenDesktop" or "agentChatCheckNative" or "agentChatDisconnectApi")
        {
            await ReceiveAgentChatAsync(kind, message);
            return;
        }
        if (kind == "cancelWorkspace")
        {
            if (workspace is { IsCancellationRequested: false } && !stoppingWorkspace)
            {
                stoppingWorkspace = true;
                Send(new { type = "workspaceStatus", busy = true, stopping = true, text = Ui("Stopping…", "Завершаем операцию…") });
                workspace.Cancel();
            }
            return;
        }
        if (kind == "connectCancel")
        {
            if (workspace != null) workspace.Cancel();
            else ClearSetup();
            return;
        }
        if (kind == "agentFolders")
        {
            ShowAgentFolders(agent.Access());
            return;
        }
        bool readsIndex = kind is "browse" or "library" or "search" or "health";
        if (scan != null || (!readsIndex && (workspace != null || loading)))
        {
            if (kind is "browse" or "library" or "search")
                Send(new { type = "fileQuery", request = message.GetProperty("request").GetInt64(), cancelled = true });
            return;
        }
        switch (kind)
        {
            case "connections":
                await RefreshProvidersAsync();
                await WorkspaceAsync(Ui("Checking connections and quotas…", "Проверяем подключения и квоты…"), ReadConnectionsAsync);
                break;
            case "health":
                string requestedVersion = message.GetProperty("version").GetString() ?? "";
                await ReadHealthAsync(requestedVersion, async token =>
                {
                    CategoryReport report;
                    if (categoryReport is null || categoryReportVersion != requestedVersion)
                    {
                        report = await Task.Run(catalog.CachedCategoryReport, token).WaitAsync(token)
                            ?? new CategoryReport([], []);
                    }
                    else report = categoryReport;
                    var status = await Task.Run(() => catalog.Status(token), token).WaitAsync(token);
                    var recycle = await Task.Run(() => catalog.HealthRecycle(localVolumes), token).WaitAsync(token);
                    var cloudQuotas = await Task.Run(() => status.Where(item => item.Cloud)
                        .Select(item => catalog.LoadSummary<StorageInfo>("quota:" + item.Id, "1")).OfType<StorageInfo>().ToList(), token).WaitAsync(token);
                    token.ThrowIfCancellationRequested();
                    var totals = Catalog.HealthTotals(report, recycle);
                    var now = DateTime.UtcNow;
                    var categories = Categories.All.Select(def => new
                    {
                        id = def.Id,
                        name = def.Name,
                        color = def.Color,
                        tier = def.Tier.ToString().ToLowerInvariant(),
                        size = totals.Where(item => item.Category == def.Id).Sum(item => item.Size),
                        files = totals.Where(item => item.Category == def.Id).Sum(item => item.Files)
                    }).ToList();
                    var bySource = totals.Select(item => new
                    {
                        source = item.Source,
                        category = item.Category,
                        size = item.Size,
                        measured = item.Measured,
                        allocationUnknown = item.AllocationUnknown,
                        files = item.Files
                    }).ToList();
                    var clouds = status.Where(item => item.Cloud).Select(item => item.Id).ToHashSet();
                    var objects = new Dictionary<string, List<object>>();
                    foreach (var def in Categories.All)
                    {
                        objects[def.Id] = report.Objects.TryGetValue(def.Id, out var top)
                            ? top.Select(row =>
                            {
                                var verdict = Verdicts.Classify(row.Path, row.Name, row.Category, row.Modified, now, managed: row.Managed);
                                return (object)new
                                {
                                    id = row.Id,
                                    source = row.Source,
                                    path = row.Path,
                                    name = row.Name,
                                    size = row.Size,
                                    allocated = row.Allocated,
                                    modified = row.Modified,
                                    category = row.Category,
                                    installation = row.Installation,
                                    installationEvidence = row.Category == "games" && row.Installation
                                        ? InstallationStatus.Read(row.Path, status.First(item => item.Id == row.Source).Partial) : null,
                                    directory = row.Directory,
                                    aiOwner = row.AiOwner,
                                    managed = row.Managed,
                                    locations = row.Locations,
                                    verdict = verdict.Id,
                                    reason = verdict.Reason,
                                    reasonEnglish = Verdicts.Classify(row.Path, row.Name, row.Category, row.Modified, now, english: true, managed: row.Managed).Reason,
                                    tier = verdict.Tier.ToString().ToLowerInvariant(),
                                    cloud = clouds.Contains(row.Source)
                                };
                            }).ToList()
                            : [];
                    }
                    var duplicates = duplicateReport is null ? null : new
                    {
                        groups = duplicateReport.Groups.Count
                    };
                    Send(new { type = "health", version = requestedVersion, stale = categoryReportVersion != requestedVersion,
                        categories, bySource, objects, report.AiTools, duplicates, cloudQuotas,
                        recycle = recycle.Select(item => new { source = item.Key, known = item.Value is not null }),
                        lastScan = status.MaxBy(item => item.Updated)?.Updated });
                });
                break;
            case "connect":
                ClearSetup();
                string name = message.GetProperty("name").GetString() ?? "";
                string provider = message.GetProperty("provider").GetString() ?? "";
                await WorkspaceAsync(Ui("Preparing connection…", "Готовим подключение…"), async token =>
                {
                    setup = await Task.Run(() => rclone.StartSetup(name.Trim(), provider, token), token);
                    await AdvanceSetupAsync(null, token);
                });
                break;
            case "connectAnswer":
                await WorkspaceAsync(Ui("Waiting for sign-in or setup…", "Ожидаем завершения входа или настройки…"), token =>
                    AdvanceSetupAsync(message.GetProperty("answer").GetString(), token));
                break;
            case "scanCloud":
                await ScanAsync(message.GetProperty("ids").EnumerateArray().Select(item => item.GetString()).ToHashSet(), cloud: true);
                break;
            case "viewUnion":
                await ScanAsync([message.GetProperty("id").GetString()], cloud: true, union: true);
                break;
            case "search":
                string query = (message.GetProperty("query").GetString() ?? "").Trim();
                string category = message.GetProperty("category").GetString() ?? "";
                int offset = message.GetProperty("offset").GetInt32();
                if (query.Length > 500 || offset < 0 || offset > 10_000_000) return;
                string scope = message.TryGetProperty("source", out var sourceValue) ? sourceValue.GetString() ?? "" : "";
                string prefix = message.TryGetProperty("path", out var pathValue) ? pathValue.GetString() ?? "" : "";
                string? projectId = message.TryGetProperty("project", out var projectValue) ? projectValue.GetString() : null;
                long searchRequest = message.GetProperty("request").GetInt64();
                await ReadIndexAsync(searchRequest, async token =>
                {
                    var items = await Task.Run(() => catalog.Search(query, category, offset, scope, prefix, token: token,
                        within: projectId is null ? null : projects.Read().FirstOrDefault(item => item.Id == projectId)?.Entries ?? [],
                        hideProtected: projectId is null && prefix.Length == 0), token).WaitAsync(token);
                    token.ThrowIfCancellationRequested();
                    Send(new { type = "searchResults", request = searchRequest, items = items.Take(100), more = items.Count > 100, offset });
                });
                break;
            case "library":
            case "browse":
                bool library = kind == "library";
                string storage = message.GetProperty("source").GetString() ?? "";
                string path = message.GetProperty("path").GetString() ?? "";
                int start = message.GetProperty("offset").GetInt32();
                string order = message.TryGetProperty("orderBy", out var sortKey) ? sortKey.GetString() ?? "name" : "name";
                bool descending = message.TryGetProperty("descending", out var sortDirection) && sortDirection.GetBoolean();
                bool hideLinked = library || (message.TryGetProperty("hideLinked", out var hideValue) && hideValue.GetBoolean());
                string? key = message.TryGetProperty("key", out var keyValue) ? keyValue.GetString() : null;
                long browseRequest = message.GetProperty("request").GetInt64();
                if (storage.Length > 250 || path.Length > 32767 || start < 0 || start > 10_000_000) return;
                await ReadIndexAsync(browseRequest, async token =>
                {
                    var hidden = hideLinked ? projects.Read().SelectMany(item => item.Entries).ToArray() : null;
                    if (library)
                    {
                        var rows = await Task.Run(() => catalog.Browse(storage, "", false, start, orderBy: order,
                            descending: descending, token: token, hidden: hidden, library: true), token).WaitAsync(token);
                        token.ThrowIfCancellationRequested();
                        Send(new { type = "browseResults", request = browseRequest, key, source = "", path = "", indexed = true,
                            items = rows.Take(100), more = rows.Count > 100, offset = start });
                        return;
                    }
                    var index = await Task.Run(() => catalog.FindSource(storage), token).WaitAsync(token);
                    if (index is not { } root)
                    {
                        Send(new { type = "browseResults", request = browseRequest, key, source = storage, path, indexed = false, offset = start });
                        return;
                    }
                    if (!path.StartsWith(root.Name, StringComparison.Ordinal) ||
                         (path != root.Name && !path.EndsWith(root.Cloud ? '/' : '\\'))) return;
                    var entries = await Task.Run(() => catalog.Browse(storage, path, root.Cloud, start, orderBy: order,
                        descending: descending, token: token, hidden: hidden), token).WaitAsync(token);
                    token.ThrowIfCancellationRequested();
                    Send(new { type = "browseResults", request = browseRequest, key, source = storage, path, indexed = true, partial = root.Partial, items = entries.Take(100), more = entries.Count > 100, offset = start });
                });
                break;
            case "duplicates":
                duplicateReport = null;
                Send(new { type = "clearDuplicates" });
                await WorkspaceAsync(Ui("Comparing local files and cloud hashes…", "Проверяем локальные файлы и хеши облачных файлов…"), async (token, progress) =>
                {
                    duplicateReport = await Task.Run(() => Duplicates.Find(catalog, progress, token));
                    ShowDuplicatePage(0);
                    var result = duplicateReport;
                    string title = Ui("Duplicate check", "Проверка дубликатов");
                    string outcome = Ui($"Groups: {result.Groups.Count}", $"Групп: {result.Groups.Count}");
                    await Task.Run(() => archive.Save("duplicates", title, outcome, result));
                });
                break;
            case "duplicatePage":
                ShowDuplicatePage(message.GetProperty("page").GetInt32());
                break;
            case "recycle":
                await RecycleAsync(message.GetProperty("id").GetInt64(), message.GetProperty("keep").GetInt64());
                break;
            case "plan":
                var ids = message.GetProperty("ids").EnumerateArray().Take(100).Select(item => item.GetInt64()).Distinct().ToArray();
                long reserve = message.GetProperty("reserve").GetInt64();
                bool offline = message.GetProperty("offline").GetBoolean();
                if (reserve is < 0 or > 1024 || ids.Length == 0) return;
                await WorkspaceAsync(Ui("Checking available space and hashing files…", "Проверяем место и считаем хеши для сверки переноса…"), token => PlanAsync(ids, reserve * 1024 * 1024 * 1024, offline, token));
                break;
            case "checkPlan":
                long planId = message.GetProperty("id").GetInt64();
                await WorkspaceAsync(Ui("Checking file paths and hashes…", "Проверяем пути и хеши файлов по плану…"), token => VerifyPlanAsync(planId, token));
                break;
            case "agentAddFolder":
            case "agentRemoveFolder":
            case "agentConnect":
            case "agentOpen":
            case "agentApply":
            case "agentSelect":
            case "agentActivate":
            case "agentComplete":
            case "agentCleanup":
            case "agentRecycle":
            case "agentLocate":
            case "agentPreviewMoves":
            case "agentRequest":
            case "agentCheck":
            case "healthPlan":
                await ReceiveAgentAsync(kind, message);
                break;
            case "projects":
            case "projectCreate":
            case "projectRename":
            case "projectDelete":
            case "projectAddFiles":
            case "projectAddFolder":
            case "projectRemoveEntry":
                await ReceiveProjectAsync(kind, message);
                break;
            case "cleanupMark":
                try { ChangeCleanupMark(message); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { Send(new { type = "workspaceError", text = e.Message }); }
                break;
            case "aiFolder":
                try { ChangeAiFolder(message); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                { Send(new { type = "workspaceError", text = e.Message }); }
                break;
        }
    }

    async Task AdvanceSetupAsync(string? answer, CancellationToken token)
    {
        if (setup == null) return;
        try
        {
            var question = await setup.AdvanceAsync(answer, token);
            if (question != null)
            {
                Send(new { type = "setup", question });
                return;
            }
            ClearSetup();
            await ReadConnectionsAsync(token);
            Send(new { type = "workspaceNotice", text = Ui("Storage is connected and ready to index.", "Хранилище подключено. Теперь его можно индексировать.") });
        }
        catch
        {
            ClearSetup();
            throw;
        }
    }

    void ClearSetup()
    {
        setup?.Dispose();
        setup = null;
        Send(new { type = "setup", question = (SetupQuestion?)null });
    }

    async Task ReadIndexAsync(long request, Func<CancellationToken, Task> action)
    {
        indexRead?.Cancel();
        using var current = new CancellationTokenSource();
        indexRead = current;
        try { await action(current.Token); }
        catch (Exception) when (current.IsCancellationRequested)
        { Send(new { type = "fileQuery", request, cancelled = true }); }
        catch (Exception e) { Send(new { type = "fileQuery", request, error = e.Message }); }
        finally { if (indexRead == current) indexRead = null; }
    }

    async Task ReadHealthAsync(string version, Func<CancellationToken, Task> action)
    {
        healthRead?.Cancel();
        using var current = new CancellationTokenSource();
        healthRead = current;
        try { await action(current.Token); }
        catch (Exception) when (current.IsCancellationRequested) { }
        catch (Exception e) { Send(new { type = "healthError", version, error = e.Message }); }
        finally { if (healthRead == current) healthRead = null; }
    }

    async Task WorkspaceAsync(string text, Func<CancellationToken, IProgress<ScanProgress>, Task> action)
    {
        var progress = new Progress<ScanProgress>(value =>
            Send(new { type = "workspaceProgress", completed = value.Completed, total = value.Total, path = value.Path }));
        await WorkspaceAsync(text, token => action(token, progress));
    }

    async Task WorkspaceAsync(string text, Func<CancellationToken, Task> action)
    {
        using var cancellation = new CancellationTokenSource();
        workspace = cancellation;
        stoppingWorkspace = false;
        Send(new { type = "workspaceStatus", busy = true, stopping = false, text });
        try { await action(cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { Send(new { type = "workspaceError", text = Ui("Operation stopped.", "Операция остановлена.") }); }
        catch (Exception e) when (cancellation.IsCancellationRequested && e is SqliteException)
        { Send(new { type = "workspaceError", text = Ui("Operation stopped.", "Операция остановлена.") }); }
        catch (Exception e) { Send(new { type = "workspaceError", text = e.Message }); }
        finally
        {
            workspace = null;
            stoppingWorkspace = false;
            if (closing) Close();
            else Send(new { type = "workspaceStatus", busy = false, stopping = false, text = "" });
        }
    }

    async Task ReadConnectionsAsync(CancellationToken token)
    {
        cloudVolumes.Clear();
        quotaTime = default;
        Send(new { type = "connections", entries = cloudVolumes, confirmedFree = (long?)null, partial = true });
        var entries = await Task.Run(() =>
        {
            var list = rclone.List(token);
            return list.Select(volume => volume.Backend == "union" ? volume : rclone.ReadQuota(volume, token)).ToList();
        });
        token.ThrowIfCancellationRequested();
        cloudVolumes = entries;
        quotaTime = DateTimeOffset.UtcNow;
        var supported = entries.Where(volume => volume.Backend != "union").ToList();
        var confirmed = UniqueCloudQuotas().ToList();
        Send(new
        {
            type = "connections", entries, checkedAt = quotaTime,
            confirmedFree = confirmed.Count > 0 ? confirmed.Sum(volume => volume.Free) : null,
            partial = confirmed.Count != supported.Count
        });
    }

    IEnumerable<StorageInfo> UniqueCloudQuotas() => cloudVolumes.Where(volume => volume.Backend != "union").GroupBy(volume => volume.Backend)
        .Where(group => group.Count() == 1).Select(group => group.Single()).Where(volume => volume.Free.HasValue);

    void ShowDuplicatePage(int page)
    {
        if (duplicateReport is null || page < 0 || page > Math.Max(0, duplicateReport.Groups.Count - 1) / 20) return;
        Send(DuplicatePage(duplicateReport, page));
    }

    static object DuplicatePage(DuplicateReport report, int page, ReportEntry? archived = null) => new
    {
        type = "duplicates", page, total = report.Groups.Count, unknown = report.SizeCandidatesWithoutSharedHash, skipped = report.SkippedLocal,
        groups = report.Groups.Skip(page * 20).Take(20), archived
    };

    async Task RecycleAsync(long id, long keepId)
    {
        if (id == keepId || duplicateReport is null) return;
        var group = duplicateReport.Groups.FirstOrDefault(group => group.LocalExact
            && group.Files.Any(file => file.Id == id) && group.Files.Any(file => file.Id == keepId));
        if (group is null) return;
        var file = group.Files.Single(item => item.Id == id);
        var keep = group.Files.Single(item => item.Id == keepId);
        if (file.Cloud || keep.Cloud || file.Installation != null
            || new DriveInfo(Path.GetPathRoot(file.Path)!).DriveType != DriveType.Fixed
            || file.Path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\", StringComparison.OrdinalIgnoreCase))
        {
            Send(new { type = "workspaceError", text = Ui("This copy is in a system folder, an installed app, or on unsupported storage.", "Эта копия находится в системной папке, установленной программе или на неподдерживаемом носителе.") });
            return;
        }
        string projectNotice = projects.ReferencesFile(file.Path) ? Ui("\n\nProject links will point to the copy you keep.",
            "\n\nСсылки в проектах будут указывать на оставленную копию.") : "";
        var answer = MessageBox.Show(this, Ui($"Move to the Recycle Bin?\n\n{file.Path}\n\nKeep this copy:\n{keep.Path}{projectNotice}",
            $"Переместить в корзину?\n\n{file.Path}\n\nСохранить копию:\n{keep.Path}{projectNotice}"),
            Ui("Confirm cleanup", "Подтверждение очистки"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return;
        await WorkspaceAsync(Ui("Checking both copies again…", "Повторно сверяем обе копии…"), async token =>
        {
            await RecycleVerifiedCopyAsync(file, keep, token);
            Send(new { type = "workspaceNotice", text = Ui("Copy moved to the Recycle Bin.", "Копия перемещена в корзину.") });
            categoryReport = null;
            await RefreshIndexStatusAsync();
        });
    }

    async Task RecycleVerifiedCopyAsync(CatalogFile file, CatalogFile keep, CancellationToken token)
    {
        if (file.Cloud || keep.Cloud || file.Installation != null || file.Path.Equals(keep.Path, StringComparison.OrdinalIgnoreCase)
            || new DriveInfo(Path.GetPathRoot(file.Path)!).DriveType != DriveType.Fixed)
            throw new IOException(Ui("This copy is on unsupported storage or belongs to an installation.", "Эта копия находится на неподдерживаемом носителе или относится к установленной программе."));
        AgentPaths.CheckPath(file.Path);
        var current = await Task.Run(() => catalog.FindPath(file.StorageId, file.Path), token);
        if (current is null || !AgentPlanContract.SameFile(file, current)
            || !await Task.Run(() => Duplicates.Equal(file, keep, token), token))
            throw new IOException(Ui("The indexed copy or its content changed. Review the plan again.", "Копия в индексе или её содержимое изменилось. Сверьте план повторно."));
        token.ThrowIfCancellationRequested();
        using var surviving = Duplicates.Open(keep);
        using (Duplicates.Open(file)) { }
        WindowsRecycle.SendToBin(file.Path, Handle);
        if (AgentPlanReview.Observe(file) != AgentMoveState.AlreadyAbsent)
            throw new IOException(Ui("DiskMaster could not verify the file was removed.", "DiskMaster не смог подтвердить удаление файла."));
        await Task.Run(() => catalog.Remove(current.Id));
        if (projects.CleanupMarks().Any(entry => !entry.Directory && entry.Source == file.StorageId
            && entry.Path.Equals(file.Path, StringComparison.OrdinalIgnoreCase)))
        {
            projects.SetCleanupMark(new(file.StorageId, file.Path, false), false);
            ShowCleanupMarks();
        }
        if (projects.ReferencesFile(file.Path))
        {
            await Task.Run(() => projects.RecordMove(file.Path, keep.Path, keep.StorageId));
            ShowProjects();
        }
        if (duplicateReport is not null)
        {
            foreach (var group in duplicateReport.Groups)
                group.Files.RemoveAll(item => item.Path == file.Path);
            duplicateReport.Groups.RemoveAll(group => group.Files.Count < 2);
            ShowDuplicatePage(0);
        }
    }

    async Task PlanAsync(long[] ids, long reserve, bool offline, CancellationToken token)
    {
        var available = await Task.Run(source.List);
        token.ThrowIfCancellationRequested();
        bool fresh = DateTimeOffset.UtcNow - quotaTime <= TimeSpan.FromMinutes(5);
        var destinations = available.Where(volume => volume.Free.HasValue)
            .Concat(!offline && fresh ? UniqueCloudQuotas() : []).ToArray();
        var files = await Task.Run(() => ids.Select(catalog.Get).OfType<CatalogFile>().OrderByDescending(file => file.Size).ToList(), token);
        var backendById = cloudVolumes.ToDictionary(volume => volume.Id, volume => volume.Backend);
        bool useEnglish = english;
        var items = Placement.MakePlan(files, destinations, backendById, reserve, useEnglish);
        if (items.Count == 0) throw new IOException(Ui("The selected files are missing from the index.", "Выбранные файлы больше не найдены в индексе."));
        string title = Ui($"Placement plan · Files: {items.Count}", $"План размещения · файлов: {items.Count}");
        var saved = new SavedPlacement(await Task.Run(() => PlacementVerification.Capture(items, files, backendById, token, useEnglish), token), !offline && !fresh);
        long id = await Task.Run(() => archive.SaveCurrentPlan("plan", title, saved), token);
        ShowPlan(id, saved);
    }

    ReportEntry RequireCurrentPlan(long id)
        => archive.CurrentPlan() is { } entry && entry.Id == id ? entry
            : throw new IOException(Ui("The current plan changed. Open Plan again.", "Текущий план изменился. Откройте план заново."));

    async Task ShowCurrentPlanAsync()
    {
        long presentation = planPresentationVersion;
        try
        {
            var entry = await Task.Run(archive.CurrentPlan);
            if (entry is null) return;
            if (entry.Kind == "plan")
            {
                var saved = await Task.Run(() => archive.Load<SavedPlacement>(entry.Id, entry.Kind));
                if (presentation == planPresentationVersion) ShowPlan(entry.Id, saved, entry.Status == "InProgress");
            }
            else
            {
                var saved = await Task.Run(() => archive.Load<AgentPlan>(entry.Id, entry.Kind));
                if (presentation == planPresentationVersion) ShowAgentPlan(entry.Id, saved, entry.Kind);
            }
        }
        catch (Exception error) when (error is IOException or SqliteException or JsonException)
        {
            Send(new { type = "workspaceError", text = error.Message });
        }
    }

    async Task ReceiveHistoryAsync(string kind, JsonElement message)
    {
        int request = message.GetProperty("request").GetInt32();
        historyRequest = request;
        try
        {
            if (kind is "history" or "openHistory" or "historyClose")
            {
                historyScan = null;
                historyDuplicates = null;
            }
            if (kind == "historyClose") return;
            if (kind == "history")
            {
                int offset = message.GetProperty("offset").GetInt32();
                string filter = message.GetProperty("kind").GetString() == "plans" ? ReportArchive.ApplicationKind : ReportArchive.ScanHistory;
                var entries = await Task.Run(() => archive.List(offset, filter));
                Send(new { type = "historyList", request, entries = entries.Take(ReportArchive.PageSize), offset, more = entries.Count > ReportArchive.PageSize });
                return;
            }
            if (kind == "openHistory")
            {
                long id = message.GetProperty("id").GetInt64();
                var entry = await Task.Run(() => archive.Find(id)) ?? throw new IOException(Ui("Report not found.", "Отчёт не найден."));
                switch (entry.Kind)
                {
                    case "scan":
                        var (saved, folder) = await Task.Run(() =>
                        {
                            var snapshot = archive.Load<SavedScan>(id, "scan");
                            return (snapshot, snapshot.Restore());
                        });
                        if (historyRequest != request) return;
                        var folders = new Stack<Folder>();
                        folders.Push(folder);
                        historyScan = (entry, saved.Status, folders, saved.Issues);
                        Send(new { type = "historyDetails", request, entry, report = FolderReport(folders, saved.Status),
                            issues = IssueReport(saved.Issues, 0) });
                        break;
                    case "duplicates":
                        var duplicates = await Task.Run(() => archive.Load<DuplicateReport>(id, entry.Kind));
                        if (historyRequest != request) return;
                        historyDuplicates = (entry, duplicates);
                        Send(new { type = "historyDetails", request, entry, duplicates = DuplicatePage(duplicates, 0, entry) });
                        break;
                    case ReportArchive.ApplicationKind:
                        var application = await Task.Run(() => archive.Load<PlanApplication>(id, entry.Kind));
                        Send(new { type = "historyDetails", request, entry, application });
                        break;
                    default:
                        throw new IOException(Ui("Report not found.", "Отчёт не найден."));
                }
                return;
            }
            if (historyScan is { } scanReport)
            {
                if (kind == "historyFolder" && message.GetProperty("index").TryGetInt32(out int index)
                    && index >= 0 && index < scanReport.Folders.Peek().Children.Count)
                    scanReport.Folders.Push(scanReport.Folders.Peek().Children[index]);
                if (kind == "historyUp" && scanReport.Folders.Count > 1) scanReport.Folders.Pop();
                if (kind is "historyUp" or "historyFolder")
                    Send(new { type = "historyDetails", request, report = FolderReport(scanReport.Folders, scanReport.Status) });
                if (kind == "historyIssues" && message.GetProperty("page").TryGetInt32(out int page)
                    && page >= 0 && page <= scanReport.Issues.Count / IssuePageSize)
                    Send(new { type = "historyDetails", request, issues = IssueReport(scanReport.Issues, page) });
            }
            if (kind == "historyDuplicatePage" && historyDuplicates is { } duplicate
                && message.GetProperty("page").TryGetInt32(out int duplicatePage)
                && duplicatePage >= 0 && duplicatePage <= Math.Max(0, duplicate.Report.Groups.Count - 1) / 20)
                Send(new { type = "historyDetails", request, duplicates = DuplicatePage(duplicate.Report, duplicatePage, duplicate.Entry) });
        }
        catch (Exception error) when (error is IOException or SqliteException or JsonException)
        {
            Send(new { type = "historyError", request, text = error.Message });
        }
    }

    async Task VerifyPlanAsync(long id, CancellationToken token)
    {
        using var lease = archive.LockPlan();
        RequireCurrentPlan(id);
        var plan = await Task.Run(() => archive.Load<SavedPlacement>(id, "plan"), token);
        var application = new PlanApplication(id, "Verify", plan.Items.Where(item => item.DestinationPath != null)
            .Select(item => new PlanApplicationAction("Verify", item.Path, item.DestinationPath, "Pending")).ToArray());
        long run = archive.BeginApplication(id, "plan", plan, application);
        ShowPlan(id, plan, started: true);
        try
        {
            var updated = await CheckPlacementAsync(plan, token);
            int index = 0;
            foreach (var item in updated.Items.Where(item => item.DestinationPath != null))
            {
                var action = application.Actions[index];
                application.Actions[index++] = action with { State = item.Completed ? "Verified" : "Unverified", Result = item.Check };
            }
            archive.UpdateApplication(id, "plan", updated, run,
                application.Actions.All(item => item.State == "Verified") ? "Complete" : "Partial", application);
            ShowPlan(id, updated, started: true);
        }
        catch (Exception error)
        {
            archive.UpdateApplication(id, "plan", plan, run,
                error is OperationCanceledException && token.IsCancellationRequested ? "Interrupted" : "Failed", application);
            throw;
        }
    }

    async Task<SavedPlacement> CheckPlacementAsync(SavedPlacement plan, CancellationToken token)
    {
        IReadOnlyList<StorageInfo> remotes = [];
        if (plan.Items.Any(item => item.SourceCloud || item.DestinationCloud))
        {
            try { remotes = await Task.Run(() => rclone.List(token), token); }
            catch (Exception e) when (!token.IsCancellationRequested && e is IOException or JsonException or OperationCanceledException) { }
        }
        bool useEnglish = english;
        return await Task.Run(() => PlacementVerification.CheckAsync(plan, rclone, remotes, token, useEnglish), token);
    }

    void ShowPlan(long id, SavedPlacement plan, bool started = false)
    {
        planPresentationVersion++;
        Send(new { type = "plan", id, plan.Items, plan.StaleCloudQuota, plan.CheckedAt, started = started || plan.CheckedAt != null });
    }
}
