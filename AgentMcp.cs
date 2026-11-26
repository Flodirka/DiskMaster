using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DiskMaster;

sealed class AgentMcp(AgentWorkspace workspace)
{
    public static async Task RunAsync(AgentWorkspace workspace, AgentScanRequest? request = null)
    {
        var tools = new AgentMcp(workspace);
        string skill = Path.Combine(AppContext.BaseDirectory, "skills", "diskmaster-plan", "SKILL.md");
        await using var server = McpServer.Create(
            new StreamServerTransport(Console.OpenStandardInput(), Console.OpenStandardOutput(), "DiskMaster"),
            new McpServerOptions
            {
                ServerInfo = new Implementation { Name = "DiskMaster", Version = "0.2.0" },
                ServerInstructions = request is null
                    ? "Read indexed metadata within the configured folder scope. Save proposals as drafts for review in DiskMaster."
                    : File.ReadAllText(skill),
                ToolCollection = request is { } scan ? new AgentScanMcp(workspace, scan).Tools() :
                [
                    Tool(tools.Scope, "diskmaster_scope", "List the user-approved local folders and their drive capacity."),
                    Tool(tools.FindFiles, "diskmaster_find_files", "Search one approved folder in the index by allocated disk space, largest first. Returns up to 50, with an offset for the next page."),
                    Tool(tools.Browse, "diskmaster_browse", "Read the indexed folders and files at one relative path. Useful for project structure."),
                    Tool(tools.Findings, "diskmaster_findings", "Read cleanup marks, confirmed local duplicate groups and large installations within the approved folders."),
                    Tool(tools.Project, "diskmaster_projects", "Get the approved part of the virtual project explicitly named by ID in the request."),
                    Tool(tools.SaveDraft, "diskmaster_save_draft", "Save a preview in DiskMaster. Space mode preserves structure. Organize mode accepts a file-relative destination. File changes require confirmation in DiskMaster.", readOnly: false)
                ]
            });
        await server.RunAsync();
    }

    static McpServerTool Tool(Delegate call, string name, string description, bool readOnly = true) => McpServerTool.Create(call, new()
    {
        Name = name, Description = description, ReadOnly = readOnly, Destructive = false, OpenWorld = false
    });

    object Scope()
    {
        var access = workspace.Access();
        var indexes = access.Folders.Length == 0 ? [] : workspace.Catalog.Status();
        var volumes = new LocalStorageSource().List().ToDictionary(volume => volume.Name, StringComparer.OrdinalIgnoreCase);
        return new
        {
            folders = access.Folders.Select((path, folder) =>
            {
                var index = indexes.Where(item => !item.Cloud && AgentPaths.Within(path, item.Name)).MaxBy(item => item.Name.Length);
                var volume = volumes.GetValueOrDefault(Path.GetPathRoot(path) ?? "");
                return new { folder, path, drive = volume?.Name, volume?.Free, volume?.Total, indexed = index != null, index?.Updated, index?.Partial };
            }).ToArray()
        };
    }

    object FindFiles(
        [Description("Folder number from diskmaster_scope.")] int folder,
        string query = "", string category = "", int offset = 0)
    {
        ValidatePage(query, category, offset);
        return Read(() =>
        {
            string root = AgentWorkspace.FolderAt(workspace.Access(), folder);
            var index = workspace.IndexFor(root) ?? throw new IOException("Для этой папки ещё нет индекса. Просканируйте диск в DiskMaster.");
            var rows = workspace.Catalog.Search(query, category, offset, index.Id, Prefix(root), ignorePathCase: true, sortByAllocated: true);
            return new { files = rows.Take(50).Select(file => AgentWorkspace.Metadata(file, root)).ToArray(), nextOffset = rows.Count > 50 ? (int?)(offset + 50) : null };
        });
    }

    object Browse(
        [Description("Folder number from diskmaster_scope.")] int folder,
        [Description("Relative folder path. An empty value opens the approved folder.")] string relativePath = "", int offset = 0)
    {
        ValidatePage("", "", offset);
        return Read(() =>
        {
            string root = AgentWorkspace.FolderAt(workspace.Access(), folder);
            string path = relativePath.Length == 0 ? root : AgentPaths.Combine(root, relativePath);
            var index = workspace.IndexFor(root) ?? throw new IOException("Для этой папки ещё нет индекса. Просканируйте диск в DiskMaster.");
            var rows = workspace.Catalog.Browse(index.Id, Prefix(path), cloud: false, offset, ignorePathCase: true);
            return new
            {
                items = rows.Take(50).Select(row => new { path = Path.GetRelativePath(root, row.Path), row.Directory, row.Size, row.Allocated, row.Modified, row.Kind, row.Id, row.Files }).ToArray(),
                nextOffset = rows.Count > 50 ? (int?)(offset + 50) : null
            };
        });
    }

    object Findings() => Read(() =>
    {
        var access = workspace.Access();
        if (access.Folders.Length == 0) throw new IOException("Выберите папки в настройках агента DiskMaster.");
        var report = workspace.Archive.Latest("duplicates");
        var groups = report == null ? [] : workspace.Archive.Load<DuplicateReport>(report.Id, "duplicates").Groups;
        var duplicates = groups.Where(group => group.LocalExact).Select(group => new
        {
            group.Size,
            files = group.Files.Where(file => !file.Cloud && access.Folders.Any(folder => AgentPaths.Within(file.Path, folder)))
                .Select(file => new { file.Id, file.Path, file.Modified, file.Kind }).ToArray()
        }).Where(group => group.files.Length > 1).Take(30).ToArray();
        return new
        {
            duplicatesCheckedAt = report?.Created,
            duplicates,
            cleanupMarks = new ProjectLibrary(workspace.DirectoryPath).CleanupMarks()
                .Where(entry => !entry.Source.StartsWith("rclone:", StringComparison.Ordinal)
                    && access.Folders.Any(folder => AgentPaths.Within(entry.Path, folder)))
                .Select(entry => new { entry.Path, entry.Directory }).Take(100).ToArray(),
            installations = workspace.Catalog.LargestInstallations(access.Folders)
                .Select(item => new { name = Path.GetFileName(item.Name), item.Kind, item.Source, item.Size, item.Allocated,
                    indexIncompleteOrUnknownSize = item.Partial,
                    installationEvidence = item.Kind == "Игры" ? InstallationStatus.Read(item.Name, item.SourcePartial) : null }).ToArray()
        };
    });

    object Project([Description("The virtual project ID supplied by the DiskMaster request.")] string id) => Read(() =>
    {
        var project = new ProjectLibrary(workspace.DirectoryPath).Read().FirstOrDefault(item => item.Id == id)
            ?? throw new IOException("Проект не найден.");
        var access = workspace.Access();
        var entries = project.Entries.Where(entry => !entry.Source.StartsWith("rclone:", StringComparison.Ordinal))
            .SelectMany(entry => access.Folders.Select((path, folder) => (path, folder)).Where(scope =>
                AgentPaths.Within(entry.Path, scope.path) || (entry.Directory && AgentPaths.Within(scope.path, entry.Path)))
                .Select(scope =>
                {
                    string fullPath = AgentPaths.Within(entry.Path, scope.path) ? entry.Path : scope.path;
                    return new { scope.folder, relativePath = Path.GetRelativePath(scope.path, fullPath), entry.Directory };
                })).Distinct().ToArray();
        if (entries.Length == 0) throw new IOException("У агента нет доступа к папкам этого проекта.");
        return new { project.Name, entries };
    });

    object SaveDraft(
        [Description("Either space or organize.")] string mode,
        [Description("User's goal and constraints.")] string goal,
        [Description("Indexed file IDs, approved folder numbers, optional relative file paths in organize mode, and reasons.")] AgentMoveRequest[] moves,
        [Description("Additional recommendations in the user's language, including uncertain files and findings. These stay as suggestions.")] string[]? suggestions = null,
        [Description("Minimum free space to leave on each destination disk, in GiB.")] int reserveGiB = 1) => Read(() =>
    {
        var draft = AgentPlans.Create(workspace, mode, goal, moves, suggestions ?? [], reserveGiB);
        long id = workspace.Archive.SaveCurrentPlan(AgentPlans.Kind, draft.Goal, draft);
        return new { draftId = id, files = draft.Items.Length, blocked = draft.Items.Count(item => item.State == AgentMoveState.Blocked) };
    });

    static string Prefix(string folder) => Path.EndsInDirectorySeparator(folder) ? folder : folder + '\\';

    static void ValidatePage(string query, string category, int offset)
    {
        if (query is null || category is null || query.Length > 200 || category.Length > 40 || offset is < 0 or > 1_000_000)
            throw new McpException("Уменьшите поисковый запрос или номер страницы.");
    }

    static object Read(Func<object> action)
    {
        try { return action(); }
        catch (IOException error) { throw new McpException(error.Message); }
        catch (ArgumentException) { throw new McpException("Проверьте путь и параметры запроса."); }
        catch (UnauthorizedAccessException) { throw new McpException("DiskMaster не удалось открыть выбранную папку или индекс."); }
    }

    internal sealed class AgentScanMcp(AgentWorkspace workspace, AgentScanRequest request)
    {
        readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Revision, PlanObservation Observed)> observations = new();

        public McpServerPrimitiveCollection<McpServerTool> Tools()
        {
            var result = new McpServerPrimitiveCollection<McpServerTool>();
            foreach (var tool in Functions()) result.Add(McpServerTool.Create(tool, new()
            {
                ReadOnly = tool.Name != "diskmaster_save_draft", Destructive = false, OpenWorld = false
            }));
            return result;
        }

        public AIFunction[] Functions() =>
        [
            Function(Health, "diskmaster_health", "Read the Health scan summary across all indexed local and cloud sources, including capacities, partial scans, and Recycle Bin totals."),
            Function(HealthObjects, "diskmaster_health_objects", "Read the largest objects displayed in Health for a category. For full coverage use catalog queries."),
            Function(Analyze, "diskmaster_analyze", "Aggregate every indexed file in a source or folder. Rank folders, categories or owners and the largest files across the entire scope. Page groups with nextOffset. An unfiltered source-root call supplies full source coverage evidence, including empty sources. Indexed totals do not establish use, installation integrity or safe deletion."),
            Function(FindScanFiles, "diskmaster_find_files", "Query the catalog by source, folder, category or name. Returns at most 50 files ordered by ID. Continue with the revision and ID cursor. This sample does not certify source coverage; use diskmaster_analyze."),
            Function(BrowseScan, "diskmaster_browse", "Open a linked folder index and page its child folders. Use diskmaster_analyze for ranked aggregates and source coverage."),
            Function(ScanFindings, "diskmaster_findings", "Read Health duplicate evidence, cleanup marks, and the largest installations. Returns 30 groups or marks per page."),
            Function(ScanProject, "diskmaster_projects", "Read the virtual project named in the request, if any."),
            Function(PlanSchema, "diskmaster_plan_schema", "Read the current JSON Schema and rules for both plan modes."),
            Function(SaveScanDraft, "diskmaster_save_draft", "Submit a plan object from diskmaster_plan_schema. DiskMaster validates the source evidence and every indexed target. Saving a draft performs no file operations.")
        ];

        static AIFunction Function(Delegate method, string name, string description) => AIFunctionFactory.Create(method, name, description);

        object Health() => Read(() =>
        {
            string revision = workspace.Catalog.SummaryVersion();
            var status = workspace.Catalog.Status();
            var report = workspace.Catalog.BuildCategoryReport(30);
            var recycle = workspace.Catalog.HealthRecycle(request.Volumes);
            var scan = workspace.Archive.Latest("scan");
            if (workspace.Catalog.SummaryVersion() != revision) throw new IOException("The catalog changed. Read Health again.");
            return new
            {
                revision,
                mode = request.Mode is "space" or "organize" ? request.Mode : null,
                request.Project,
                sources = status,
                localVolumes = request.Volumes,
                cloudQuotas = status.Where(item => item.Cloud)
                    .Select(item => workspace.Catalog.LoadSummary<StorageInfo>("quota:" + item.Id, "1")).OfType<StorageInfo>().ToArray(),
                categories = Categories.All.Select(category => new { category.Id, category.Name, tier = category.Tier.ToString() }).ToArray(),
                bySource = Catalog.HealthTotals(report, recycle),
                recycle = recycle.Select(entry => new { source = entry.Key, known = entry.Value is not null }).ToArray(),
                lastScan = scan is null ? null : new { scan.Created, scan.Status }
            };
        });

        object HealthObjects([Description("Category ID from diskmaster_health.")] string category) => Read(() =>
        {
            var report = workspace.Catalog.BuildCategoryReport(30);
            var now = DateTime.UtcNow;
            var objects = report.Objects.GetValueOrDefault(category) ?? [];
            return new
            {
                category,
                objects = objects.Select(item => new
                {
                    item.Id, item.Source, item.Path, item.Size, item.Allocated, item.Modified, item.Installation, item.Managed, item.Locations,
                    installationEvidence = item.Category == "games" && item.Installation
                        ? InstallationStatus.Read(item.Path, workspace.Catalog.FindSource(item.Source)?.Partial ?? true) : null,
                    verdict = Verdicts.Classify(item.Path, item.Name, item.Category, item.Modified, now, request.English, item.Managed)
                }).ToArray()
            };
        });

        object Analyze(string source, string folder = "", string category = "", string groupBy = "folder", int offset = 0,
            string? revision = null, CancellationToken token = default) => Read(() =>
        {
            var report = workspace.Catalog.Analyze(source, folder, category, groupBy, offset, revision, token);
            var game = report.Scope.Cloud ? null : new LauncherFolders([]).Find(report.Scope.Path);
            return new
            {
                report,
                installationEvidence = game?.Kind == "Игры" ? InstallationStatus.Read(game.Path, report.Scope.Partial) : null,
                evidenceId = Observe(report.Revision, new(Guid.NewGuid().ToString("N"), source, report.Scope.Path,
                    null, category, report.Files, true, true)),
                limitations = "All rows in this indexed scope are aggregated. Ranked lists are samples, ordered by allocation with logical-size fallback. Category and owner groups use stored classifications; Health may apply newer grouping rules. Source partial means index coverage is incomplete. Installation integrity and current use are unverified. Allocation is a measured subtotal when unknownAllocation is nonzero."
            };
        });

        object FindScanFiles(string query = "", [Description("Source ID from diskmaster_health. Omit to search all sources.")] string source = "",
            string folder = "", string category = "", string? revision = null, long after = 0, CancellationToken token = default) => Read(() =>
            {
                var page = workspace.Catalog.Page(revision, after, source, folder, category, query, token);
                return new
                {
                    page.Revision,
                    evidenceId = source.Length > 0 && page.Files.Count > 0
                        ? Observe(page.Revision, new(Guid.NewGuid().ToString("N"), source, folder.Length > 0 ? folder : page.Files[0].Source,
                            query, category, page.Files.Count, false)) : null,
                    files = page.Files.Select(file => new
                    {
                        file.Id, source = file.StorageId, file.Path, file.Size, file.Allocated, file.Modified,
                        file.Kind, file.Cloud, file.Installation
                    }).ToArray(),
                    next = page.Next
                };
            });

        object BrowseScan([Description("Source ID from diskmaster_health.")] string source,
            [Description("Indexed folder path. Omit to browse the source root.")] string path = "",
            string? revision = null, string after = "", CancellationToken token = default) =>
            Read(() =>
            {
                string catalogRevision = workspace.Catalog.SummaryVersion();
                var page = workspace.FolderIndexes.Page(source, path, revision, after, token);
                if (catalogRevision != workspace.Catalog.SummaryVersion())
                    throw new IOException("The catalog changed. Open the folder again.");
                return new { page.Folder, page.Files, page.Size, page.Allocated, page.Folders, page.Next,
                    catalogRevision, evidenceId = Observe(catalogRevision,
                        new(Guid.NewGuid().ToString("N"), source, page.Folder.Path, null, null, page.Files, true)) };
            });

        string Observe(string revision, PlanObservation observation)
        {
            observations[observation.Id] = (revision, observation);
            return observation.Id;
        }

        object ScanFindings(int offset = 0) => Read(() =>
        {
            ValidatePage("", "", offset);
            var report = workspace.Archive.Latest("duplicates");
            var duplicates = report is null ? null : workspace.Archive.Load<DuplicateReport>(report.Id, "duplicates");
            var marks = new ProjectLibrary(workspace.DirectoryPath).CleanupMarks();
            return new
            {
                duplicatesCheckedAt = report?.Created,
                duplicates?.SizeCandidatesWithoutSharedHash,
                duplicates?.SkippedLocal,
                duplicates = (duplicates?.Groups ?? []).Skip(offset).Take(30).Select(group => new
                {
                    group.Size, group.Evidence, group.LocalExact,
                    files = group.Files.Select(file => new { file.Id, source = file.StorageId, file.Path, file.Cloud, file.Modified }).ToArray()
                }).ToArray(),
                cleanupMarks = marks.Skip(offset).Take(30).ToArray(),
                installations = offset == 0 ? workspace.Catalog.LargestInstallations().Select(item => new
                {
                    item.Name, item.Kind, item.Source, item.Files, item.Size, item.Allocated,
                    indexIncompleteOrUnknownSize = item.Partial,
                    installationEvidence = item.Kind == "Игры" ? InstallationStatus.Read(item.Name, item.SourcePartial) : null
                }).ToArray() : [],
                nextOffset = Math.Max(duplicates?.Groups.Count ?? 0, marks.Length) > offset + 30 ? (int?)(offset + 30) : null
            };
        });

        object ScanProject() => Read(() =>
        {
            if (request.Project is null) throw new IOException("Проект не выбран для этого запроса.");
            return new ProjectLibrary(workspace.DirectoryPath).Read().FirstOrDefault(item => item.Id == request.Project)
                ?? throw new IOException("Проект не найден.");
        });

        object PlanSchema() => new
        {
            schema = AgentPlanContract.Schema,
            mode = request.Mode is "space" or "organize" ? request.Mode : null,
            rules = new[]
            {
                "Use Health's revision and file counts. Call diskmaster_analyze at every source root without filters, and include its evidenceId and a concrete finding for source coverage. Drill into ranked folders and category/owner aggregates. A file sample is not full source coverage. Repeat evidence queries if the revision changes or in a new turn.",
                "When no mode is set, use space to preserve structure and free space, or organize to change the folder structure, based on the user's request.",
                "Each action uses fileId, or source and folder from the index. The reason and goal each have a 240-character limit.",
                "For move, omit relativePath in space mode. In organize mode give a relative destination including the file name, or the destination folder for a folder target.",
                "recycle_duplicate requires fileId and keepFileId in a verified local duplicate group. A retained copy cannot be changed in the same plan.",
                "recycle accepts an eligible local file or subfolder. Folders expand into at most 100 exact indexed file actions; unindexed files and directories remain untouched. Protected paths and managed software are blocked. Each target is revalidated before confirmation and execution.",
                "review requires an exact indexed target, procedure with the application and concrete steps, and an observable completion condition. Presence is not completion. Use findings for analysis and uncertainty, not generic review tasks. An empty actions array is valid when no supported action is justified. Never invent a cleanup task to fill a plan."
            }
        };

        object SaveScanDraft([Description("Validated plan object from diskmaster_plan_schema.")] JsonElement plan,
            CancellationToken token = default) => Read(() => AgentPlanContract.Save(workspace, request, plan,
                (source, revision, id) => observations.TryGetValue(id, out var observation)
                    && observation.Revision == revision && observation.Observed.Source == source ? observation.Observed : null, token));
    }
}
