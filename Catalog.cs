using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace DiskMaster;

record CatalogFile(long Id, string StorageId, string Source, bool Cloud, string Path, string Name, long? Size,
    long? Allocated, string? Modified, string? Hashes, string Kind, string? Installation, string? InstallationKind, string? Category = null);
record IndexStatus(string Id, string Name, bool Cloud, string Updated, bool Partial, long Files);
record BrowseRow(string Name, string Path, bool Directory, long? Size, long? Allocated, string? Modified, string? Kind, long? Id, long? Files,
    string StorageId, bool Cloud, bool Partial);
record LargeFile(string Kind, string Path, string Source, long Size, long Id, string SourceId, bool Cloud, long? Allocated, bool Movable);
record LargeInstallation(string Name, string Kind, string Source, long Files, long? Size, long? Allocated, bool Partial, bool SourcePartial = false);
record CategoryTotal(string Source, string Category, long Size, long Files, long Measured = 0, bool AllocationUnknown = false);
record CategoryLocation(string Path, bool Directory, long Size, long? Allocated, string? Modified);
record CategoryObject(long Id, string Source, string Path, string Name, long Size, long? Allocated, string? Modified, string Category,
    bool Installation = false, bool Directory = false, string? AiOwner = null, bool Managed = false, CategoryLocation[]? Locations = null);
record CategoryReport(List<CategoryTotal> Totals, Dictionary<string, List<CategoryObject>> Objects, AiToolTotal[]? AiTools = null);
record RecycleSnapshot(long Bytes, long Items);
record CategoryFile(long Id, string Source, string Path, string Name, long Size, long? Allocated, string? Modified,
    string Kind, string Category, string? Installation, string? InstallationKind);

sealed partial class Catalog(string filename)
{
    const string SummaryVersionQuery = """
        SELECT (SELECT json_group_array(json_array(id,updated)) FROM (SELECT id,updated FROM sources ORDER BY id))
            || ':' || COALESCE((SELECT version FROM summaries WHERE kind='catalog-file-revision'),'')
        """;
    const string AdvanceSummaryVersion = """
        INSERT OR REPLACE INTO summaries(kind,version,payload)
        SELECT 'catalog-file-revision',hex(randomblob(16)),X'' WHERE changes() > 0;
        """;
    const string HealthCategories = "health-category-report-v7";
    const string SourceHealth = "health-source-v7:";
    readonly object initialization = new();
    volatile bool initialized;
    AiStorage AiRules() => new(new ProjectLibrary(Path.GetDirectoryName(filename)!).AiFolders());

    internal static CancellationTokenRegistration Interrupt(SqliteCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Each operation owns its connection. SQLite interrupts are connection-wide.
        return command.Connection?.Handle is { } handle
            ? token.Register(() => SQLitePCL.raw.sqlite3_interrupt(handle)) : default;
    }

    SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filename)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = filename, Pooling = false }.ToString());
        try
        {
            connection.Open();
            if (!initialized)
            {
                lock (initialization)
                    if (!initialized)
                    {
                        Initialize(connection);
                        initialized = true;
                    }
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    static void Initialize(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        if (Convert.ToInt64(command.ExecuteScalar()) >= 1) return;
        command.CommandText = "PRAGMA journal_mode=WAL";
        command.ExecuteScalar();
        using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS sources (
              id TEXT PRIMARY KEY, name TEXT NOT NULL, cloud INTEGER NOT NULL, updated TEXT NOT NULL, partial INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS files (
              id INTEGER PRIMARY KEY AUTOINCREMENT, source TEXT NOT NULL, path TEXT NOT NULL, name TEXT NOT NULL,
              size INTEGER, allocated INTEGER, modified TEXT, hashes TEXT, kind TEXT NOT NULL, category TEXT NOT NULL DEFAULT '',
              installation TEXT, installation_kind TEXT
            );
            CREATE INDEX IF NOT EXISTS by_source ON files(source);
            CREATE INDEX IF NOT EXISTS by_location ON files(source,path);
            CREATE INDEX IF NOT EXISTS by_size ON files(size);
            CREATE INDEX IF NOT EXISTS by_parent ON files(source,substr(path,1,length(path)-length(name)));
            CREATE TABLE IF NOT EXISTS directories (
              source TEXT NOT NULL, path TEXT NOT NULL, PRIMARY KEY (source,path)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS summaries (
              kind TEXT PRIMARY KEY, version TEXT NOT NULL, payload BLOB NOT NULL
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS browse_folders (
              source TEXT NOT NULL, filtered INTEGER NOT NULL, path TEXT NOT NULL, parent TEXT NOT NULL, name TEXT NOT NULL,
              size INTEGER, allocated INTEGER, files INTEGER NOT NULL, kind TEXT,
              PRIMARY KEY(source,filtered,path)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS browse_by_parent ON browse_folders(source,filtered,parent);
            CREATE TABLE IF NOT EXISTS browse_versions (
              source TEXT NOT NULL, filtered INTEGER NOT NULL, version TEXT NOT NULL,
              PRIMARY KEY(source,filtered)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS folder_revisions (
              source TEXT NOT NULL, path TEXT NOT NULL, revision TEXT NOT NULL,
              PRIMARY KEY(source,path)
            ) WITHOUT ROWID;
            """;
        command.ExecuteNonQuery();
        using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('files') WHERE name = 'category'";
            if (Convert.ToInt64(check.ExecuteScalar()) == 0)
            {
                using var alter = connection.CreateCommand();
                alter.Transaction = transaction;
                alter.CommandText = "ALTER TABLE files ADD COLUMN category TEXT NOT NULL DEFAULT ''";
                alter.ExecuteNonQuery();
            }
        }
        command.CommandText = "PRAGMA user_version=1";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public ScanResult Scan(IStorageSource source, StorageInfo storage, IProgress<ScanProgress>? progress, CancellationToken token)
    {
        var scanStarted = DateTimeOffset.UtcNow;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var previous = new Dictionary<ulong, (long Size, long Modified, long? Allocated)>();
        bool cloud = storage.QuotaKind == QuotaKind.CloudAccount;
        char separator = cloud ? '/' : '\\';
        var folders = new Dictionary<string, BrowseFolder>();
        var health = new HealthAccumulator(30);
        var aiRules = AiRules();
        if (!cloud)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT path,size,modified,allocated FROM files WHERE source = $id AND size IS NOT NULL AND modified IS NOT NULL";
            command.Parameters.AddWithValue("$id", storage.Id);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                if (!DateTimeOffset.TryParse(rows.GetString(2), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var modified)) continue;
                previous[PathKey(rows.GetString(0))] =
                    (rows.GetInt64(1), modified.UtcTicks, rows.IsDBNull(3) ? null : rows.GetInt64(3));
            }
        }
        UnchangedFile? reuse = cloud ? null : (string path, long size, DateTimeOffset modified, out long? allocated) =>
        {
            if (previous.TryGetValue(PathKey(path), out var saved)
                && saved.Size == size && saved.Modified == modified.UtcTicks)
            {
                allocated = saved.Allocated;
                return true;
            }
            allocated = null;
            return false;
        };
        using var clear = connection.CreateCommand();
        clear.Transaction = transaction;
        clear.CommandText = "DELETE FROM files WHERE source = $id; DELETE FROM directories WHERE source = $id";
        clear.Parameters.AddWithValue("$id", storage.Id);
        clear.ExecuteNonQuery();

        var installs = new LauncherFolders(cloud ? [] : FileKinds.FindInstallations());
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO files(source,path,name,size,allocated,modified,hashes,kind,category,installation,installation_kind)
            VALUES ($source,$path,$name,$size,$allocated,$modified,$hashes,$kind,$category,$installation,$installation_kind)
            RETURNING id
            """;
        insert.Parameters.AddWithValue("$source", storage.Id);
        foreach (string key in new[] { "$path", "$name", "$size", "$allocated", "$modified", "$hashes", "$kind", "$category", "$installation", "$installation_kind" })
            insert.Parameters.AddWithValue(key, DBNull.Value);
        insert.Prepare();
        string? previousDirectory = null;
        Installation? install = null;
        Action<IndexedFile> indexFile = file =>
        {
            if (!cloud)
            {
                string? directory = Path.GetDirectoryName(file.Path);
                if (directory != previousDirectory)
                {
                    previousDirectory = directory;
                    install = installs.Find(file.Path);
                }
            }
            Set("$path", file.Path);
            Set("$name", file.Name);
            Set("$size", file.Size);
            Set("$allocated", file.Allocated);
            string? modified = file.Modified?.ToUniversalTime().ToString("O");
            Set("$modified", modified);
            Set("$hashes", file.Hashes);
            Set("$kind", FileKinds.Classify(file.Name));
            string category = cloud ? Categories.OfCloud(file.Path) : Categories.Of(file.Path);
            var game = install;
            var ai = !cloud && category != "trash" ? aiRules.Match(file.Path) : null;
            if (ai is not null && (game is null || game.Kind == "Программы" && ai.Owner is not null)) { category = ai.Category; game = null; }
            else ai = null;
            Set("$category", game is null ? category : FileKinds.InstallationCategory(game));
            Set("$installation", install?.Name);
            Set("$installation_kind", install?.Kind);
            long id = (long)insert.ExecuteScalar()!;
            health.Add(storage.Id, cloud, category, file.Size ?? 0, file.Allocated, id, file.Path, file.Name, modified, game, ai);
            string parent = file.Path[..^file.Name.Length];
            if (parent != storage.Name)
                FolderFor(folders, parent).Add(file.Size, file.Allocated, 1, install?.Name, install?.Kind);
        };
        var result = source is LocalStorageSource local
            ? local.Scan(storage, progress, token, indexFile, reuse)
            : source.Scan(storage, progress, token, indexFile);
        // A cancelled or failed reindex leaves the previous index available.
        if (!result.Cancelled && !token.IsCancellationRequested)
        {
            using var directory = connection.CreateCommand();
            directory.Transaction = transaction;
            directory.CommandText = "INSERT OR IGNORE INTO directories VALUES ($id,$path)";
            directory.Parameters.AddWithValue("$id", storage.Id);
            var path = directory.Parameters.AddWithValue("$path", "");
            directory.Prepare();
            var pending = new Stack<Folder>(result.Root.Children);
            while (pending.TryPop(out var folder))
            {
                token.ThrowIfCancellationRequested();
                string folderPath = folder.Path.TrimEnd(separator) + separator;
                path.Value = folderPath;
                directory.ExecuteNonQuery();
                FolderFor(folders, folderPath);
                foreach (var child in folder.Children) pending.Push(child);
            }
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "INSERT OR REPLACE INTO sources VALUES ($id,$name,$cloud,$updated,$partial)";
            update.Parameters.AddWithValue("$id", storage.Id);
            update.Parameters.AddWithValue("$name", storage.Name);
            update.Parameters.AddWithValue("$cloud", cloud);
            string version = DateTimeOffset.UtcNow.ToString("O");
            update.Parameters.AddWithValue("$updated", version);
            update.Parameters.AddWithValue("$partial", result.Root.Partial);
            update.ExecuteNonQuery();
            WriteBrowseFolders(connection, transaction, storage.Id, storage.Name, separator, folders, false, version, token);
            using var summary = connection.CreateCommand();
            summary.Transaction = transaction;
            summary.CommandText = "INSERT OR REPLACE INTO summaries(kind,version,payload) VALUES ($kind,$version,$payload)";
            summary.Parameters.AddWithValue("$kind", SourceHealth + storage.Id);
            summary.Parameters.AddWithValue("$version", version);
            summary.Parameters.AddWithValue("$payload", JsonSerializer.SerializeToUtf8Bytes(health.Report()));
            summary.ExecuteNonQuery();
            if (!cloud)
            {
                summary.Parameters["$kind"].Value = "local-checkpoint:" + storage.Id;
                summary.Parameters["$payload"].Value = JsonSerializer.SerializeToUtf8Bytes(new LocalIndexCheckpoint(scanStarted));
                summary.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        return result;

        void Set(string key, object? value) => insert.Parameters[key].Value = value ?? DBNull.Value;
    }

    public List<IndexStatus> Status(CancellationToken token = default)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        using var interrupt = Interrupt(command, token);
        command.CommandText = $"""
            WITH totals AS (
                SELECT json_extract(entry.value,'$.Source') AS source,
                    SUM(json_extract(entry.value,'$.Files')) AS files
                FROM summaries, json_each(CAST(payload AS TEXT),'$.Totals') AS entry
                WHERE kind=$summary AND version=({SummaryVersionQuery})
                GROUP BY source
            )
            SELECT s.id,s.name,s.cloud,s.updated,s.partial,
                COALESCE(CAST(CAST(counts.payload AS TEXT) AS INTEGER),totals.files,
                    (SELECT COALESCE(SUM(json_extract(t.value,'$.Files')),0) FROM json_each(CAST(snapshot.payload AS TEXT),'$.Totals') t
                     WHERE snapshot.kind IS NOT NULL HAVING COUNT(*)>0),
                    (SELECT SUM(json_extract(t.value,'$.Files')) FROM json_each(CAST(legacy.payload AS TEXT),'$.Totals') t
                     WHERE legacy.kind IS NOT NULL),
                    (SELECT COUNT(*) FROM files WHERE source=s.id))
            FROM sources s LEFT JOIN totals ON totals.source = s.id
            LEFT JOIN summaries snapshot ON snapshot.kind=$sourceHealth||s.id AND snapshot.version=s.updated
            LEFT JOIN summaries counts ON counts.kind='file-count:'||s.id AND counts.version=s.updated
            LEFT JOIN summaries legacy ON legacy.kind='health-source-v2:'||s.id AND legacy.version=s.updated
            ORDER BY s.cloud,s.name
            """;
        command.Parameters.AddWithValue("$summary", HealthCategories + "-30");
        command.Parameters.AddWithValue("$sourceHealth", SourceHealth);
        var result = new List<IndexStatus>();
        using (var rows = command.ExecuteReader())
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetBoolean(2), rows.GetString(3), rows.GetBoolean(4), rows.GetInt64(5)));
        }
        foreach (var source in result)
        {
            token.ThrowIfCancellationRequested();
            command.CommandText = """
                INSERT OR REPLACE INTO summaries
                SELECT $count,$version,$payload WHERE NOT EXISTS(SELECT 1 FROM summaries WHERE kind=$count AND version=$version)
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$count", "file-count:" + source.Id);
            command.Parameters.AddWithValue("$version", source.Updated);
            command.Parameters.AddWithValue("$payload", JsonSerializer.SerializeToUtf8Bytes(source.Files));
            command.ExecuteNonQuery();
        }
        return result;
    }

    public List<CategoryTotal> Composition(CancellationToken token = default)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        using var interrupt = Interrupt(command, token);
        command.CommandText = """
            SELECT source,category,SUM(COALESCE(allocated,size)),COUNT(*)
            FROM files GROUP BY source,category
            """;
        using var rows = command.ExecuteReader();
        var result = new List<CategoryTotal>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(new(rows.GetString(0), rows.GetString(1), rows.IsDBNull(2) ? 0 : rows.GetInt64(2), rows.GetInt64(3)));
        }
        return result;
    }

    public List<CategoryFile> TopCategoryFiles(int limit, CancellationToken token = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        using var connection = Open();
        using var command = connection.CreateCommand();
        using var interrupt = Interrupt(command, token);
        command.CommandText = """
            SELECT id,source,path,name,size,allocated,modified,kind,category,installation,installation_kind
            FROM (
                SELECT id,source,path,name,size,allocated,modified,kind,category,installation,installation_kind,
                       row_number() OVER (PARTITION BY category ORDER BY COALESCE(allocated,size) DESC,id) AS rank
                FROM files WHERE category <> ''
            ) WHERE rank <= $limit ORDER BY category,rank
            """;
        command.Parameters.AddWithValue("$limit", limit);
        using var rows = command.ExecuteReader();
        var result = new List<CategoryFile>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(new(rows.GetInt64(0), rows.GetString(1), rows.GetString(2), rows.GetString(3),
                rows.IsDBNull(4) ? 0 : rows.GetInt64(4), rows.IsDBNull(5) ? null : rows.GetInt64(5),
                Text(rows, 6), rows.GetString(7), rows.GetString(8), Text(rows, 9), Text(rows, 10)));
        }
        return result;
    }

    public CategoryReport BuildCategoryReport(int limit, CancellationToken token = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        string kind = $"{HealthCategories}-{limit}";
        string version = SummaryVersion();
        if (LoadSummary<CategoryReport>(kind, version) is { } savedReport) return savedReport;
        token.ThrowIfCancellationRequested();
        using var connection = Open();
        var reports = new List<CategoryReport>();
        var missing = new List<(string Id, bool Cloud, string Updated)>();
        using (var sources = connection.CreateCommand())
        {
            sources.CommandText = """
                SELECT s.id,s.cloud,summary.payload,s.updated
                FROM sources s LEFT JOIN summaries summary ON summary.kind=$kind||s.id AND summary.version=s.updated AND $useCache
                """;
            sources.Parameters.AddWithValue("$kind", SourceHealth);
            sources.Parameters.AddWithValue("$useCache", limit == 30);
            using var rows = sources.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var snapshot = rows.IsDBNull(2) ? null : JsonSerializer.Deserialize<CategoryReport>((byte[])rows[2]);
                if (snapshot is null) missing.Add((rows.GetString(0), rows.GetBoolean(1), rows.GetString(3)));
                else reports.Add(snapshot);
            }
        }

        var installations = new Lazy<LauncherFolders>(() => new(FileKinds.FindInstallations()));
        var aiRules = AiRules();
        using var command = connection.CreateCommand();
        using var interrupt = Interrupt(command, token);
        command.CommandText = "SELECT id,path,name,size,allocated,modified,installation_kind,category FROM files WHERE source=$id";
        var id = command.Parameters.AddWithValue("$id", "");
        foreach (var source in missing)
        {
            var summary = new HealthAccumulator(limit);
            id.Value = source.Id;
            using (var files = command.ExecuteReader())
            while (files.Read())
            {
                token.ThrowIfCancellationRequested();
                string path = files.GetString(1);
                string category = files.GetString(7);
                if (category.Length == 0) category = source.Cloud ? Categories.OfCloud(path) : Categories.Of(path);
                Installation? game = source.Cloud ? null : installations.Value.Find(path);
                if (!source.Cloud && category == "games") category = Categories.Of(path);
                var ai = !source.Cloud && category != "trash" ? aiRules.Match(path) : null;
                if (!source.Cloud && AiStorage.IsCategory(category) && ai is null) category = Categories.Of(path);
                if (ai is not null && (game is null || game.Kind == "Программы" && ai.Owner is not null)) { category = ai.Category; game = null; }
                else ai = null;
                summary.Add(source.Id, source.Cloud, category, files.IsDBNull(3) ? 0 : files.GetInt64(3),
                    files.IsDBNull(4) ? null : files.GetInt64(4), files.GetInt64(0), path, files.GetString(2), Text(files, 5), game,
                    ai?.Category == category ? ai : null);
            }
            var snapshot = summary.Report();
            reports.Add(snapshot);
            if (limit == 30)
            {
                using var saveSource = connection.CreateCommand();
                using var stopSave = Interrupt(saveSource, token);
                saveSource.CommandText = $"""
                    INSERT OR REPLACE INTO summaries(kind,version,payload)
                    SELECT $kind,$updated,$payload WHERE $version=({SummaryVersionQuery})
                    """;
                saveSource.Parameters.AddWithValue("$kind", SourceHealth + source.Id);
                saveSource.Parameters.AddWithValue("$updated", source.Updated);
                saveSource.Parameters.AddWithValue("$payload", JsonSerializer.SerializeToUtf8Bytes(snapshot));
                saveSource.Parameters.AddWithValue("$version", version);
                saveSource.ExecuteNonQuery();
            }
        }

        var report = new CategoryReport(reports.SelectMany(item => item.Totals).ToList(), reports.SelectMany(item => item.Objects)
            .GroupBy(item => item.Key).ToDictionary(group => group.Key,
                group => group.SelectMany(item => item.Value).OrderByDescending(item => item.Allocated ?? item.Size).ToList()),
            reports.SelectMany(item => item.AiTools ?? []).ToArray());
        token.ThrowIfCancellationRequested();
        using var store = connection.CreateCommand();
        store.CommandText = $"""
            INSERT OR REPLACE INTO summaries(kind,version,payload)
            SELECT $kind,$version,$payload WHERE $version=({SummaryVersionQuery})
            """;
        store.Parameters.AddWithValue("$kind", kind);
        store.Parameters.AddWithValue("$version", version);
        store.Parameters.AddWithValue("$payload", JsonSerializer.SerializeToUtf8Bytes(report));
        using var stopStore = Interrupt(store, token);
        store.ExecuteNonQuery();
        return report;
    }

    public CategoryReport? CachedCategoryReport()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM summaries WHERE kind=$kind";
        command.Parameters.AddWithValue("$kind", HealthCategories + "-30");
        return command.ExecuteScalar() is byte[] payload ? JsonSerializer.Deserialize<CategoryReport>(payload) : null;
    }

    public Dictionary<string, RecycleSnapshot?> HealthRecycle(IEnumerable<StorageInfo> volumes) => volumes
        .Where(volume => volume.Total.HasValue).ToDictionary(volume => volume.Id,
            volume => LoadSummary<RecycleSnapshot>("recycle:" + volume.Id, "1"));

    public static List<CategoryTotal> HealthTotals(CategoryReport report, Dictionary<string, RecycleSnapshot?> recycle)
    {
        var totals = report.Totals.Where(item => item.Category != "trash" || recycle.GetValueOrDefault(item.Source) is null).ToList();
        foreach (var (id, usage) in recycle)
            if (usage is { } known) totals.Add(new(id, "trash", known.Bytes, known.Items, known.Bytes));
        return totals;
    }

    sealed class HealthAccumulator(int limit)
    {
        readonly Dictionary<(string Source, string Category), (long Size, long Files, long Measured, bool AllocationUnknown)> totals = [];
        readonly Dictionary<(string Source, string Category), List<CategoryObject>> top = [];
        readonly Dictionary<(string Source, string Category, string Path), CategoryObject> grouped = [];
        readonly Dictionary<(string Source, string Owner), (long Allocated, bool Unknown)> aiTools = [];

        public void Add(string source, bool cloud, string category, long size, long? allocated, long id, string path, string name,
            string? modified, Installation? game, AiStorageGroup? ai)
        {
            if (game is not null) category = FileKinds.InstallationCategory(game);
            long amount = allocated ?? size;
            var key = (source, category);
            var current = totals.GetValueOrDefault(key);
            totals[key] = (current.Size + amount, current.Files + 1, current.Measured + (cloud ? size : allocated ?? 0),
                current.AllocationUnknown || !cloud && allocated is null);
            if (category == AiStorage.Agents && ai?.Owner is { } owner)
            {
                var toolKey = (source, owner);
                var tool = aiTools.GetValueOrDefault(toolKey);
                aiTools[toolKey] = (tool.Allocated + (allocated ?? 0), tool.Unknown || allocated is null);
            }
            if (game is not null || ai?.Directory == true || ai?.Key is not null)
            {
                string folder = game?.Path ?? ai!.Path;
                bool directory = game is not null || ai!.Directory;
                var groupKey = (source, category, (ai?.Key ?? folder).ToUpperInvariant());
                var location = new CategoryLocation(folder, directory, size, allocated, modified);
                if (grouped.TryGetValue(groupKey, out var saved))
                {
                    var locations = saved.Locations!.ToList();
                    int index = locations.FindIndex(item => item.Path.Equals(folder, StringComparison.OrdinalIgnoreCase) && item.Directory == directory);
                    if (index < 0) locations.Add(location);
                    else locations[index] = locations[index] with
                    {
                        Size = locations[index].Size + size, Allocated = locations[index].Allocated + allocated,
                        Modified = string.CompareOrdinal(modified, locations[index].Modified) > 0 ? modified : locations[index].Modified
                    };
                    grouped[groupKey] = saved with
                    {
                        Size = saved.Size + size,
                        Allocated = saved.Allocated + allocated,
                        Modified = string.CompareOrdinal(modified, saved.Modified) > 0 ? modified : saved.Modified,
                        Locations = locations.ToArray()
                    };
                }
                else grouped[groupKey] = new(id, source, folder, game?.Name ?? ai?.Name ?? Path.GetFileName(folder), size, allocated, modified,
                    category, Installation: game is not null, Directory: true, AiOwner: ai?.Owner,
                    Managed: game is not null || ai?.Managed == true, Locations: [location]);
                return;
            }
            if (!top.TryGetValue(key, out var list)) top[key] = list = [];
            if (list.Count < limit || amount > (list[0].Allocated ?? list[0].Size))
                AddTop(list, new CategoryObject(id, source, path, ai?.Name ?? name, size, allocated, modified, category,
                    AiOwner: ai?.Owner, Managed: ai?.Managed == true));
        }

        public CategoryReport Report()
        {
            foreach (var item in grouped.Values)
            {
                var key = (item.Source, item.Category);
                if (!top.TryGetValue(key, out var list)) top[key] = list = [];
                AddTop(list, item);
            }
            return new(totals.Select(item => new CategoryTotal(item.Key.Source, item.Key.Category, item.Value.Size,
                item.Value.Files, item.Value.Measured, item.Value.AllocationUnknown)).ToList(),
                top.GroupBy(item => item.Key.Category).ToDictionary(group => group.Key,
                    group => group.SelectMany(item => item.Value).OrderByDescending(item => item.Allocated ?? item.Size).ToList()),
                aiTools.Select(entry => new AiToolTotal(entry.Key.Source, entry.Key.Owner, entry.Value.Allocated, entry.Value.Unknown)).ToArray());
        }

        void AddTop(List<CategoryObject> list, CategoryObject item)
        {
            long amount = item.Allocated ?? item.Size;
            if (list.Count < limit)
            {
                list.Add(item);
                list.Sort((left, right) => (left.Allocated ?? left.Size).CompareTo(right.Allocated ?? right.Size));
                return;
            }
            if (amount <= (list[0].Allocated ?? list[0].Size)) return;
            list[0] = item;
            list.Sort((left, right) => (left.Allocated ?? left.Size).CompareTo(right.Allocated ?? right.Size));
        }
    }

    public List<CategoryFile> CategoryFiles(string category, string source, int limit, CancellationToken token = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        using var connection = Open();
        using var command = connection.CreateCommand();
        using var interrupt = Interrupt(command, token);
        string filter = category == "other" ? "(category = '' OR category = 'other')" : "category = $category";
        command.CommandText = $"""
            SELECT id,source,path,name,size,allocated,modified,kind,category,installation,installation_kind
            FROM files
            WHERE {filter} AND ($source = '' OR source = $source)
            ORDER BY COALESCE(allocated,size) DESC,id
            LIMIT $limit
            """;
        if (category != "other") command.Parameters.AddWithValue("$category", category);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$limit", limit);
        using var rows = command.ExecuteReader();
        var result = new List<CategoryFile>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(new(rows.GetInt64(0), rows.GetString(1), rows.GetString(2), rows.GetString(3),
                rows.IsDBNull(4) ? 0 : rows.GetInt64(4), rows.IsDBNull(5) ? null : rows.GetInt64(5),
                Text(rows, 6), rows.GetString(7), rows.GetString(8), Text(rows, 9), Text(rows, 10)));
        }
        return result;
    }

    public string SummaryVersion()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = SummaryVersionQuery;
        return (string)command.ExecuteScalar()!;
    }

    public T? LoadSummary<T>(string kind, string version)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM summaries WHERE kind = $kind AND version = $version";
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$version", version);
        return command.ExecuteScalar() is byte[] payload
            ? JsonSerializer.Deserialize<T>(payload) : default;
    }

    public void SaveSummary<T>(string kind, string version, T value)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO summaries(kind,version,payload) VALUES ($kind,$version,$payload)";
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$version", version);
        command.Parameters.AddWithValue("$payload", JsonSerializer.SerializeToUtf8Bytes(value));
        command.ExecuteNonQuery();
    }

    public List<CatalogFile> Search(string query, string category, int offset, string source = "", string prefix = "", bool ignorePathCase = false,
        bool sortByAllocated = false, CancellationToken token = default, IReadOnlyList<ProjectEntry>? within = null, bool hideProtected = false)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        using var interrupt = Interrupt(command, token);
        // Windows and cloud paths may contain non-ASCII names. SQLite NOCASE is ASCII-only.
        connection.CreateFunction("contains_name", (string value, string term) => value.Contains(term, StringComparison.OrdinalIgnoreCase));
        string scope = ignorePathCase ? "starts_with_path(f.path,$prefix)" : "f.path >= $prefix AND f.path < $end";
        string sizeOrder = sortByAllocated ? "f.allocated DESC, f.size DESC" : "f.size DESC";
        if (ignorePathCase) connection.CreateFunction<string, string, bool>("starts_with_path", StartsWithPath, isDeterministic: true);
        if (within is not null) RegisterProjectLinks(connection, within);
        string project = within is null ? "" : "AND project_linked(f.source,f.path,s.cloud)";
        if (hideProtected) RegisterProtectedPaths(connection);
        string visible = hideProtected ? "AND NOT protected_path(s.name,f.path,s.cloud)" : "";
        command.CommandText = Select + $"""
            WHERE ($source = '' OR (f.source = $source AND ($prefix='' OR ({scope}))))
              AND ($query = '' OR contains_name(f.name,$query) OR contains_name(f.path,$query))
              AND ($category = '' OR f.kind = $category OR f.installation_kind = $category)
              {project} {visible}
            ORDER BY {sizeOrder},f.id LIMIT 101 OFFSET $offset
            """;
        command.Parameters.AddWithValue("$query", query);
        command.Parameters.AddWithValue("$category", category);
        command.Parameters.AddWithValue("$offset", offset);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$prefix", prefix);
        command.Parameters.AddWithValue("$end", End(prefix));
        using var rows = command.ExecuteReader();
        var result = new List<CatalogFile>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(Read(rows));
        }
        return result;
    }

    public List<BrowseRow> Browse(string source, string prefix, bool cloud, int offset, bool ignorePathCase = false,
        string orderBy = "name", bool descending = false, CancellationToken token = default,
        IReadOnlyList<ProjectEntry>? hidden = null, bool library = false)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        using var interrupt = Interrupt(command, token);
        bool exclude = hidden is { Count: > 0 };
        var links = (hidden ?? []).ToLookup(entry => entry.Source, StringComparer.Ordinal);
        if (exclude)
        {
            RegisterProjectLinks(connection, hidden!);
            connection.CreateFunction<string, bool>("project_scoped", links.Contains, isDeterministic: true);
            connection.CreateFunction<string, string>("prefix_end", End, isDeterministic: true);
        }
        if (library) RegisterProtectedPaths(connection);
        PrepareBrowseFolders(connection, source, links, token);
        string sorted = orderBy switch
        {
            "size" => "bytes",
            "allocated" => "on_disk",
            "modified" => "changed",
            "kind" => "category COLLATE NOCASE",
            _ => "label COLLATE NOCASE"
        };
        string direction = descending ? "DESC" : "ASC";
        string roots = library ? "SELECT *,name AS prefix FROM sources WHERE $source='' OR id=$source"
            : "SELECT *,$prefix AS prefix FROM sources WHERE id=$source";
        string parent = "substr(entry.path,1,length(entry.path)-length(entry.name))";
        if (ignorePathCase)
            connection.CreateFunction<string, string, bool>("same_parent", (path, target) => path.Equals(target, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
        string Match(string path) => ignorePathCase ? $"same_parent({path},root.prefix)" : $"{path}=+root.prefix";
        string folderScope = exclude ? "project_scoped(root.id)" : "0";
        string visible = library ? "WHERE NOT protected_path(root.name,entry.path,root.cloud)" : "";
        string visibleFile = exclude
            ? (library ? visible + " AND " : "WHERE ") + "NOT project_linked(root.id,entry.path,root.cloud)" : visible;
        command.CommandText = $"""
            WITH roots AS ({roots}), rows AS (
                SELECT entry.name AS label,entry.path AS location,1 AS directory,entry.size AS bytes,
                       entry.allocated AS on_disk,NULL AS changed,entry.kind AS category,
                       NULL AS id,entry.files,entry.source,root.cloud,root.partial
                FROM roots root CROSS JOIN browse_folders entry INDEXED BY browse_by_parent ON entry.source=root.id
                    AND entry.filtered={folderScope} AND {Match("entry.parent")} {visible}
                UNION ALL
                SELECT entry.name,entry.path,0,entry.size,entry.allocated,entry.modified,entry.kind,
                       entry.id,NULL,entry.source,root.cloud,root.partial
                FROM roots root CROSS JOIN files entry INDEXED BY by_parent ON entry.source=root.id AND {Match(parent)} {visibleFile}
            )
            SELECT * FROM rows ORDER BY directory DESC,{sorted} {direction} NULLS LAST,label COLLATE NOCASE,source,location
            LIMIT 101 OFFSET $offset
            """;
        command.Parameters.AddWithValue("$source", source);
        if (!library) command.Parameters.AddWithValue("$prefix", prefix);
        command.Parameters.AddWithValue("$offset", offset);
        using var rows = command.ExecuteReader();
        var result = new List<BrowseRow>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetBoolean(2),
                rows.IsDBNull(3) ? null : rows.GetInt64(3), rows.IsDBNull(4) ? null : rows.GetInt64(4),
                Text(rows, 5), Text(rows, 6), rows.IsDBNull(7) ? null : rows.GetInt64(7),
                rows.IsDBNull(8) ? null : rows.GetInt64(8), rows.GetString(9), rows.GetBoolean(10), rows.GetBoolean(11)));
        }
        return result;
    }

    sealed class BrowseFolder
    {
        public long? Size { get; private set; }
        public long? Allocated { get; private set; }
        public long Files { get; private set; }
        public string? Installation { get; private set; }
        public string? Kind { get; private set; }

        public void Add(long? size, long? allocated, long files, string? installation, string? kind)
        {
            if (files == 0) return;
            if (Files == 0) { Installation = installation; Kind = kind; }
            else if (Installation != installation) { Installation = null; Kind = null; }
            else if (kind is not null && (Kind is null || string.CompareOrdinal(kind, Kind) < 0)) Kind = kind;
            if (size.HasValue) Size = Size.GetValueOrDefault() + size.Value;
            if (allocated.HasValue) Allocated = Allocated.GetValueOrDefault() + allocated.Value;
            Files += files;
        }
    }

    static BrowseFolder FolderFor(Dictionary<string, BrowseFolder> folders, string path)
    {
        if (!folders.TryGetValue(path, out var folder)) folders[path] = folder = new();
        return folder;
    }

    static void WriteBrowseFolders(SqliteConnection connection, SqliteTransaction transaction, string source, string root,
        char separator, Dictionary<string, BrowseFolder> folders, bool filtered, string version, CancellationToken token)
    {
        foreach (string path in folders.Keys.ToArray())
        {
            string parent = Parent(path);
            while (parent.Length > root.Length && !folders.ContainsKey(parent))
            {
                FolderFor(folders, parent);
                parent = Parent(parent);
            }
        }
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$filtered", filtered);
        command.CommandText = "DELETE FROM browse_folders WHERE source=$source AND filtered=$filtered";
        command.ExecuteNonQuery();
        command.CommandText = """
            INSERT INTO browse_folders VALUES ($source,$filtered,$path,$parent,$name,$size,$allocated,$files,$kind);
            """;
        foreach (string key in new[] { "$path", "$parent", "$name", "$size", "$allocated", "$files", "$kind" })
            command.Parameters.AddWithValue(key, DBNull.Value);
        command.Prepare();
        foreach (var (path, folder) in folders.OrderByDescending(item => item.Key.Length))
        {
            token.ThrowIfCancellationRequested();
            if (path.Length <= root.Length || !path.StartsWith(root, StringComparison.Ordinal)) continue;
            string parent = Parent(path);
            if (folders.TryGetValue(parent, out var upper)) upper.Add(folder.Size, folder.Allocated, folder.Files, folder.Installation, folder.Kind);
            command.Parameters["$path"].Value = path;
            command.Parameters["$parent"].Value = parent;
            command.Parameters["$name"].Value = path[parent.Length..].Trim(separator);
            command.Parameters["$size"].Value = folder.Files == 0 ? 0L : (object?)folder.Size ?? DBNull.Value;
            command.Parameters["$allocated"].Value = folder.Files == 0 ? 0L : (object?)folder.Allocated ?? DBNull.Value;
            command.Parameters["$files"].Value = folder.Files;
            command.Parameters["$kind"].Value = folder.Installation is null ? DBNull.Value : (object?)folder.Kind ?? DBNull.Value;
            command.ExecuteNonQuery();
        }
        command.CommandText = "INSERT OR REPLACE INTO browse_versions VALUES ($source,$filtered,$version)";
        command.Parameters.AddWithValue("$version", version);
        command.ExecuteNonQuery();

        string Parent(string path) => path.Length <= root.Length ? root :
            path[..Math.Max(root.Length, path.LastIndexOf(separator, path.Length - 2) + 1)];
    }

    static void PrepareBrowseFolders(SqliteConnection connection, string source, ILookup<string, ProjectEntry> links, CancellationToken token)
    {
        using var state = connection.CreateCommand();
        using var interrupt = Interrupt(state, token);
        state.CommandText = """
            SELECT id,name,cloud,updated,b.version
            FROM sources s LEFT JOIN browse_versions b ON b.source=s.id AND b.filtered=0
            WHERE $source='' OR id=$source
            """;
        state.Parameters.AddWithValue("$source", source);
        var roots = new List<(string Id, string Name, bool Cloud, string Updated, string? Cached)>();
        using (var rows = state.ExecuteReader())
            while (rows.Read()) roots.Add((rows.GetString(0), rows.GetString(1), rows.GetBoolean(2), rows.GetString(3), Text(rows, 4)));
        foreach (var root in roots)
        {
            bool filtered = links.Contains(root.Id);
            if (!filtered && root.Cached == root.Updated) continue;
            string signature = filtered ? JsonSerializer.Serialize(links[root.Id].OrderBy(link => link.Path, StringComparer.Ordinal).ThenBy(link => link.Directory)) : "";
            using var versionCheck = connection.CreateCommand();
            versionCheck.CommandText = "SELECT version FROM browse_versions WHERE source=$id AND filtered=$filtered";
            versionCheck.Parameters.AddWithValue("$id", root.Id);
            versionCheck.Parameters.AddWithValue("$filtered", filtered);
            if (versionCheck.ExecuteScalar() as string == root.Updated + signature) continue;
            token.ThrowIfCancellationRequested();
            using var transaction = connection.BeginTransaction();
            versionCheck.Transaction = transaction;
            using var read = connection.CreateCommand();
            read.Transaction = transaction;
            using var stop = Interrupt(read, token);
            read.Parameters.AddWithValue("$id", root.Id);
            read.Parameters.AddWithValue("$cloud", root.Cloud);
            read.CommandText = "SELECT updated FROM sources WHERE id=$id";
            if (read.ExecuteScalar() is not string updated) continue;
            string version = updated + signature;
            if (versionCheck.ExecuteScalar() as string == version) continue;
            var folders = new Dictionary<string, BrowseFolder>();
            read.CommandText = """
                SELECT substr(path,1,length(path)-length(name)), size, allocated, installation, installation_kind
                FROM files WHERE source=$id
                """ + (filtered ? " AND NOT project_linked(source,path,$cloud)" : "");
            using (var files = read.ExecuteReader())
                while (files.Read())
                {
                    token.ThrowIfCancellationRequested();
                    string path = files.GetString(0);
                    if (path.Length > root.Name.Length)
                        FolderFor(folders, path).Add(files.IsDBNull(1) ? null : files.GetInt64(1),
                            files.IsDBNull(2) ? null : files.GetInt64(2), 1, Text(files, 3), Text(files, 4));
                }
            read.CommandText = "SELECT path FROM directories WHERE source=$id" + (filtered ? """
                 AND NOT project_linked(source,path,$cloud)
                 AND NOT EXISTS (SELECT 1 FROM files WHERE files.source=$id AND files.path>=directories.path AND files.path<prefix_end(directories.path))
                """ : "");
            using (var directories = read.ExecuteReader())
                while (directories.Read())
                {
                    token.ThrowIfCancellationRequested();
                    FolderFor(folders, directories.GetString(0));
                }
            WriteBrowseFolders(connection, transaction, root.Id, root.Name, root.Cloud ? '/' : '\\', folders, filtered, version, token);
            transaction.Commit();
        }
    }

    static void RegisterProtectedPaths(SqliteConnection connection) =>
        connection.CreateFunction<string, string, bool, bool>("protected_path", (root, path, cloud) =>
        {
            if (cloud || !path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
            var relative = path.AsSpan(root.Length).TrimStart('\\');
            int slash = relative.IndexOf('\\');
            var name = slash < 0 ? relative : relative[..slash];
            return name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)
                || name.Equals("$WinREAgent", StringComparison.OrdinalIgnoreCase)
                || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Recovery", StringComparison.OrdinalIgnoreCase)
                || name.Equals("$Windows.~BT", StringComparison.OrdinalIgnoreCase)
                || name.Equals("$Windows.~WS", StringComparison.OrdinalIgnoreCase);
        }, isDeterministic: true);

    static void RegisterProjectLinks(SqliteConnection connection, IReadOnlyList<ProjectEntry> entries)
    {
        var links = entries.ToLookup(entry => entry.Source, StringComparer.Ordinal);
        connection.CreateFunction<string, string, bool, bool>("project_linked", (id, path, isCloud) =>
        {
            var comparison = isCloud ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var separator = isCloud ? '/' : '\\';
            string normalized = path.TrimEnd(separator);
            return links[id].Any(link =>
            {
                string target = link.Path.TrimEnd(separator);
                return normalized.Equals(target, comparison) || (link.Directory &&
                    normalized.StartsWith(target.EndsWith(':') && isCloud ? target : target + separator, comparison));
            });
        }, isDeterministic: true);
    }

    public List<LargeFile> LargestByCategory(bool byStorage = false, CancellationToken token = default)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        using var interrupt = Interrupt(command, token);
        string grouping = byStorage ? "f.source,f.kind" : "COALESCE(f.installation_kind,f.kind)";
        string filesOnly = byStorage ? "AND f.installation IS NULL" : "";
        string rankBy = byStorage ? "COALESCE(f.allocated,f.size)" : "f.size";
        string orderBy = byStorage ? "COALESCE(allocated,size) DESC,id" : "category,rank";
        command.CommandText = $"""
            WITH ranked AS (
                SELECT COALESCE(f.installation_kind,f.kind) AS category,f.path,s.name,f.size,f.id,f.source,s.cloud,f.allocated,
                       s.cloud=0 AND f.installation IS NULL AND f.allocated>0 AND f.kind <> 'Системные' AS movable,
                       row_number() OVER (PARTITION BY {grouping} ORDER BY {rankBy} DESC,f.id) AS rank
                  FROM files f JOIN sources s ON s.id=f.source WHERE f.size > 0 {filesOnly}
            )
            SELECT category,path,name,size,id,source,cloud,allocated,movable FROM ranked
            WHERE rank <= 3 ORDER BY {orderBy}
            """;
        using var rows = command.ExecuteReader();
        var result = new List<LargeFile>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            string path = rows.GetString(1);
            bool movable = !rows.IsDBNull(8) && rows.GetBoolean(8);
            if (movable)
            {
                try { AgentPaths.CheckPath(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { movable = false; }
            }
            result.Add(new(rows.GetString(0), path, rows.GetString(2), rows.GetInt64(3),
                rows.GetInt64(4), rows.GetString(5), rows.GetBoolean(6), rows.IsDBNull(7) ? null : rows.GetInt64(7), movable));
        }
        return result;
    }

    public List<LargeInstallation> LargestInstallations(string[]? folders = null, CancellationToken token = default)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        using var interrupt = Interrupt(command, token);
        string scope = folders is null ? "" : "AND s.cloud = 0 AND allowed_installation(f.installation)";
        if (folders != null)
            connection.CreateFunction("allowed_installation", (string path) => folders.Any(folder => AgentPaths.Within(path, folder)));
        command.CommandText = $"""
            SELECT f.installation,f.installation_kind,s.name,count(*),sum(f.size),sum(f.allocated),
                   s.partial OR count(f.size) < count(*) OR count(f.allocated) < count(*),s.partial
            FROM files f JOIN sources s ON s.id=f.source WHERE f.installation IS NOT NULL {scope}
            GROUP BY f.source,f.installation_kind,f.installation
            ORDER BY sum(f.allocated) DESC,sum(f.size) DESC LIMIT 12
            """;
        using var rows = command.ExecuteReader();
        var result = new List<LargeInstallation>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetInt64(3),
                rows.IsDBNull(4) ? null : rows.GetInt64(4), rows.IsDBNull(5) ? null : rows.GetInt64(5), rows.GetBoolean(6), rows.GetBoolean(7)));
        }
        return result;
    }

    public (string Name, bool Cloud, bool Partial)? FindSource(string id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name,cloud,partial FROM sources WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        using var row = command.ExecuteReader();
        return row.Read() ? (row.GetString(0), row.GetBoolean(1), row.GetBoolean(2)) : null;
    }

    // Folder prefixes end in a separator or colon, so the next Unicode code point closes the range.
    static ulong PathKey(string path)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char c in path)
        {
            hash ^= (ulong)char.ToUpperInvariant(c);
            hash *= 1099511628211UL;
        }
        return hash;
    }

    static string End(string prefix) => prefix.Length == 0 ? "" : prefix[..^1] + (char)(prefix[^1] + 1);
    static bool StartsWithPath(string path, string prefix) => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    public List<long> DuplicateSizes(CancellationToken token)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        using var interrupt = Interrupt(command, token);
        command.CommandText = "SELECT size FROM files WHERE size > 0 GROUP BY size HAVING COUNT(*) > 1 ORDER BY size DESC";
        using var rows = command.ExecuteReader();
        var sizes = new List<long>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            sizes.Add(rows.GetInt64(0));
        }
        return sizes;
    }

    public IEnumerable<List<CatalogFile>> Candidates(List<long> sizes, CancellationToken token)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        using var interrupt = Interrupt(command, token);
        command.CommandText = Select + """
            WHERE f.size IN (SELECT value FROM json_each($sizes))
            ORDER BY f.size DESC,f.id
            """;
        var parameter = command.Parameters.AddWithValue("$sizes", "[]");
        foreach (var batch in sizes.Chunk(128))
        {
            token.ThrowIfCancellationRequested();
            parameter.Value = JsonSerializer.Serialize(batch);
            var groups = new List<List<CatalogFile>>();
            using (var rows = command.ExecuteReader())
            {
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    var entry = Read(rows);
                    if (groups.Count == 0 || groups[^1][0].Size != entry.Size) groups.Add([]);
                    groups[^1].Add(entry);
                }
            }
            foreach (var group in groups)
                if (group.Count > 1) yield return group;
        }
    }

    public void Remove(long id)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        MarkFileFolder(connection, transaction, id);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM browse_versions WHERE source=(SELECT source FROM files WHERE id=$id);
            DELETE FROM summaries WHERE kind=$sourceHealth||(SELECT source FROM files WHERE id=$id)
                OR kind='health-source-v2:'||(SELECT source FROM files WHERE id=$id)
                OR kind='file-count:'||(SELECT source FROM files WHERE id=$id);
            DELETE FROM files WHERE id=$id;
            """ + "\n" + AdvanceSummaryVersion;
        command.Parameters.AddWithValue("$sourceHealth", SourceHealth);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void RecordMove(long id, string path, string? destinationSource)
    {
        if (destinationSource == null) { Remove(id); return; }
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        MarkFileFolder(connection, transaction, id);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM browse_versions WHERE source=(SELECT source FROM files WHERE id=$id) OR source=$source;
            DELETE FROM summaries WHERE kind=$sourceHealth||(SELECT source FROM files WHERE id=$id) OR kind=$sourceHealth||$source
                OR kind='health-source-v2:'||(SELECT source FROM files WHERE id=$id) OR kind='health-source-v2:'||$source
                OR kind='file-count:'||(SELECT source FROM files WHERE id=$id) OR kind='file-count:'||$source;
            DELETE FROM files WHERE source=$source AND path=$path AND id<>$id AND EXISTS (SELECT 1 FROM files WHERE id=$id);
            UPDATE files SET source=$source,path=$path,name=$name,allocated=$allocated,category=$category,
                installation=NULL,installation_kind=NULL WHERE id=$id;
            """ + "\n" + AdvanceSummaryVersion;
        command.Parameters.AddWithValue("$sourceHealth", SourceHealth);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$source", destinationSource);
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$name", Path.GetFileName(path));
        command.Parameters.AddWithValue("$allocated", (object?)LocalStorageSource.Allocation(path) ?? DBNull.Value);
        string category = Categories.Of(path);
        command.Parameters.AddWithValue("$category", category == "trash" ? category : AiRules().Match(path)?.Category ?? category);
        command.ExecuteNonQuery();
        MarkFileFolder(connection, transaction, id);
        transaction.Commit();
    }

    public CatalogFile? Get(long id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = Select + "WHERE f.id = $id";
        command.Parameters.AddWithValue("$id", id);
        using var row = command.ExecuteReader();
        return row.Read() ? Read(row) : null;
    }

    const string Select = """
        SELECT f.id,f.source,s.name,s.cloud,f.path,f.name,f.size,f.allocated,f.modified,f.hashes,f.kind,f.installation,f.installation_kind,f.category
        FROM files f JOIN sources s ON s.id = f.source
        
        """;
    static CatalogFile Read(SqliteDataReader row) => new(
        row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetBoolean(3), row.GetString(4), row.GetString(5),
        row.IsDBNull(6) ? null : row.GetInt64(6), row.IsDBNull(7) ? null : row.GetInt64(7),
        Text(row, 8), Text(row, 9), row.GetString(10), Text(row, 11), Text(row, 12), Text(row, 13));

    private static string? Text(SqliteDataReader row, int index) => row.IsDBNull(index) ? null : row.GetString(index);
}

record Installation(string Path, string Name, string Kind);

static class FileKinds
{
    static readonly string[][] Extensions =
    [
        ["Аудио", ".mp3", ".wav", ".flac", ".ogg", ".m4a", ".aac", ".opus", ".wma", ".aiff"],
        ["Видео", ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".wmv", ".mts", ".mpeg"],
        ["Изображения", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".tif", ".tiff", ".heic", ".svg", ".raw", ".dng"],
        ["Документы", ".pdf", ".doc", ".docx", ".odt", ".rtf", ".txt", ".md", ".xls", ".xlsx", ".ppt", ".pptx", ".csv"],
        ["Архивы", ".zip", ".7z", ".rar", ".tar", ".gz", ".xz", ".bz2"],
        ["Исполняемые файлы", ".exe", ".msi", ".msix", ".appx", ".dll"]
    ];
    static readonly Dictionary<string, string> Kinds = Extensions.SelectMany(group => group.Skip(1).Select(ext => (ext, group[0])))
        .ToDictionary(item => item.ext, item => item.Item2, StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> SystemFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagefile.sys", "hiberfil.sys", "swapfile.sys", "ntuser.dat", "ntuser.dat.log", "bootmgr",
        "bootsect.bak", "bcd", "dumpstack.log.tmp", "win386.swp", "$mft", "$logfile", "$usnjrnl:$j"
    };

    public static string Classify(string name) => SystemFiles.Contains(name)
        ? "Системные" : Kinds.GetValueOrDefault(Path.GetExtension(name), "Прочее");

    public static List<Installation> FindInstallations()
    {
        var result = new List<Installation>();
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;
                foreach (string key in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = uninstall.OpenSubKey(key);
                        string? location = (entry?.GetValue("InstallLocation") as string)?.Trim().Trim('"');
                        if (entry?.GetValue("DisplayName") is not string name || string.IsNullOrWhiteSpace(location)
                            || !Path.IsPathFullyQualified(location)) continue;
                        location = Path.GetFullPath(location).TrimEnd('\\') + "\\";
                        if (!Directory.Exists(location) || location == Path.GetPathRoot(location)) continue;
                        string kind = key.StartsWith("Steam App ", StringComparison.OrdinalIgnoreCase) ? "Игры" : "Программы";
                        result.Add(new(location, name, kind));
                    }
                    catch (Exception e) when (Unavailable(e)) { }
                }
                using var rockstar = root.OpenSubKey(@"SOFTWARE\Rockstar Games");
                if (rockstar is not null)
                foreach (string game in rockstar.GetSubKeyNames())
                {
                    if (game.Contains("Launcher", StringComparison.OrdinalIgnoreCase)
                        || game.Contains("Social Club", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        using var entry = rockstar.OpenSubKey(game);
                        if (entry?.GetValue("InstallFolder") is not string folder || !Path.IsPathFullyQualified(folder)
                            || !Directory.Exists(folder)) continue;
                        folder = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
                        if (folder != Path.GetPathRoot(folder)) result.Add(new(folder, game, "Игры"));
                    }
                    catch (Exception e) when (Unavailable(e)) { }
                }
            }
            catch (Exception e) when (Unavailable(e)) { }
        }
        return [.. result.OrderByDescending(item => item.Path.Length).ThenByDescending(item => item.Kind == "Игры")];
    }

    public static Installation? FindInstallation(string path, List<Installation> installs)
        => installs.FirstOrDefault(item => path.StartsWith(item.Path, StringComparison.OrdinalIgnoreCase));

    public static string InstallationCategory(Installation installation) => installation.Kind switch
    {
        "Игры" => "games", "Разработка" => "dev", _ => "apps"
    };

    static readonly string[] GameLibraries = [@"\steamapps\workshop\content\", @"\steamapps\common\", @"\GOG Games\", @"\EA Games\", @"\XboxGames\"];

    public static Installation? GameFolder(string path)
    {
        const string workshop = @"\steamapps\workshop\";
        int manifestRoot = path.IndexOf(workshop, StringComparison.OrdinalIgnoreCase);
        if (manifestRoot >= 0)
        {
            string manifest = path[(manifestRoot + workshop.Length)..];
            const string prefix = "appworkshop_";
            if (manifest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && manifest.EndsWith(".acf", StringComparison.OrdinalIgnoreCase))
            {
                string appId = manifest[prefix.Length..^4];
                if (appId.Length > 0 && appId.All(char.IsAsciiDigit))
                    return new(path[..(manifestRoot + workshop.Length)] + "content\\" + appId + "\\", "Workshop · " + appId, "Игры");
            }
        }
        foreach (string library in GameLibraries)
        {
            int start = path.IndexOf(library, StringComparison.OrdinalIgnoreCase);
            if (start < 0) continue;
            start += library.Length;
            int end = path.IndexOf('\\', start);
            if (end > start)
            {
                string name = path[start..end];
                if (library.Contains("workshop"))
                {
                    if (!name.All(char.IsAsciiDigit)) return null;
                    name = "Workshop · " + name;
                }
                return new(path[..(end + 1)], name, "Игры");
            }
        }
        return null;
    }

    static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException;
}
