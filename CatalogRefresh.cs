namespace DiskMaster;

sealed partial class Catalog
{
    public void SaveLocalCheckpoint(IndexStatus source, LocalIndexCheckpoint checkpoint)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO summaries(kind,version,payload)
            SELECT $kind,$version,$payload WHERE EXISTS(SELECT 1 FROM sources WHERE id=$source AND updated=$version)
            """;
        command.Parameters.AddWithValue("$source", source.Id);
        command.Parameters.AddWithValue("$kind", "local-checkpoint:" + source.Id);
        command.Parameters.AddWithValue("$version", source.Updated);
        command.Parameters.AddWithValue("$payload", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(checkpoint));
        command.ExecuteNonQuery();
    }

    public void RecordRemoteMetadata(CatalogFile file, IndexedFile observed)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE files SET size=$size,modified=$modified,hashes=$hashes
            WHERE id=$id AND source=$source AND path=$path AND size IS $oldSize AND modified IS $oldModified AND hashes IS $oldHashes
            """;
        command.Parameters.AddWithValue("$id", file.Id);
        command.Parameters.AddWithValue("$source", file.StorageId);
        command.Parameters.AddWithValue("$path", file.Path);
        command.Parameters.AddWithValue("$size", (object?)observed.Size ?? DBNull.Value);
        command.Parameters.AddWithValue("$modified", (object?)observed.Modified?.ToUniversalTime().ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$hashes", (object?)observed.Hashes ?? DBNull.Value);
        command.Parameters.AddWithValue("$oldSize", (object?)file.Size ?? DBNull.Value);
        command.Parameters.AddWithValue("$oldModified", (object?)file.Modified ?? DBNull.Value);
        command.Parameters.AddWithValue("$oldHashes", (object?)file.Hashes ?? DBNull.Value);
        if (command.ExecuteNonQuery() == 0) return;
        command.CommandText = """
            DELETE FROM browse_versions WHERE source=$source;
            DELETE FROM summaries WHERE kind=$health||$source;
            INSERT OR REPLACE INTO summaries VALUES ('catalog-file-revision',hex(randomblob(16)),X'');
            """;
        command.Parameters.AddWithValue("$health", SourceHealth);
        command.ExecuteNonQuery();
        MarkFileFolder(connection, transaction, file.Id);
        transaction.Commit();
    }

    public (bool Changed, bool Incomplete) RefreshLocalDirectories(IndexStatus source, string[] paths, DateTimeOffset? since,
        string ignored, CancellationToken token, IProgress<ScanProgress>? progress = null, bool confirm = false)
    {
        string root = FolderPath(source.Name, false);
        if (source.Cloud || !Directory.Exists(root)) return (false, true);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        using var interrupt = Interrupt(command, token);
        command.Parameters.AddWithValue("$source", source.Id);
        command.CommandText = "SELECT updated FROM sources WHERE id=$source AND cloud=0";
        if (command.ExecuteScalar() as string != source.Updated) return (false, false);
        command.CommandText = "SELECT path FROM directories WHERE source=$source";
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [root] = root };
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                string path = reader.GetString(0);
                known[path] = path;
            }
        var children = known.Values.Where(path => path != root).ToLookup(Parent, StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        var queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool incomplete = false;
        bool changed = false;
        command.CommandText = "SELECT CAST(CAST(payload AS TEXT) AS INTEGER) FROM summaries WHERE kind='file-count:'||$source";
        long fileCount = command.ExecuteScalar() is long count ? count : source.Files;

        foreach (string input in paths)
        {
            string path = FolderPath(input, false);
            while (AgentPaths.Within(path, root) && !known.ContainsKey(path)) path = Parent(path);
            if (known.TryGetValue(path, out var existing)) Enqueue(existing);
        }
        if (since is { } checkpoint)
        {
            foreach (string folder in known.Values)
            {
                token.ThrowIfCancellationRequested();
                if (AgentPaths.Within(folder, ignored)) continue;
                try
                {
                    if (Directory.GetLastWriteTimeUtc(folder) >= checkpoint.UtcDateTime) Enqueue(folder);
                    else if (!Directory.Exists(folder) && folder != root) Enqueue(Parent(folder));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { incomplete = true; }
            }
        }

        if (pending.Count == 0 && !confirm) return (false, incomplete);
        var aiRules = AiRules();
        var installs = new Lazy<LauncherFolders>(() => new(FileKinds.FindInstallations()));
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removed = new List<string>();
        var reporting = System.Diagnostics.Stopwatch.StartNew();
        int completed = 0;
        var folderParameter = command.Parameters.AddWithValue("$folder", "");
        var endParameter = command.Parameters.AddWithValue("$end", "");
        while (pending.TryDequeue(out string? folder))
        {
            token.ThrowIfCancellationRequested();
            if (removed.Any(path => folder.StartsWith(path, StringComparison.Ordinal))) continue;
            if (completed++ == 0 || reporting.ElapsedMilliseconds >= 150)
            {
                progress?.Report(new(folder, completed, null));
                reporting.Restart();
            }
            try
            {
                FileAttributes attr;
                try { attr = File.GetAttributes(folder); }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                {
                    if (folder != root && Directory.Exists(root)) RemoveTree(folder);
                    else incomplete = true;
                    continue;
                }
                if ((attr & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                {
                    if (folder != root) RemoveTree(folder);
                    else incomplete = true;
                    continue;
                }
                var entries = new DirectoryInfo(folder).GetFileSystemInfos();
                var subfolders = entries.Where(item =>
                    (item.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
                    .Select(item => FolderPath(item.FullName, false)).ToHashSet(StringComparer.Ordinal);
                foreach (string old in children[folder])
                    if (!subfolders.Contains(old) && !AgentPaths.Within(old, ignored)) RemoveTree(old);
                foreach (string child in subfolders)
                {
                    if (AgentPaths.Within(child, ignored) || known.TryGetValue(child, out var original) && original == child) continue;
                    folderParameter.Value = child;
                    command.CommandText = "INSERT OR IGNORE INTO directories VALUES ($source,$folder)";
                    if (command.ExecuteNonQuery() > 0) { touched.Add(child); changed = true; }
                    Enqueue(child);
                }

                folderParameter.Value = folder;
                command.CommandText = Select + "WHERE f.source=$source AND substr(f.path,1,length(f.path)-length(f.name))=$folder";
                var files = new Dictionary<string, CatalogFile>(StringComparer.Ordinal);
                using (var rows = command.ExecuteReader())
                    while (rows.Read()) { var file = Read(rows); files[file.Path] = file; }
                foreach (var entry in entries.OfType<FileInfo>())
                {
                    token.ThrowIfCancellationRequested();
                    if (AgentPaths.Within(entry.FullName, ignored) || (entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    files.Remove(entry.FullName, out var old);
                    long size = entry.Length;
                    bool unchanged = old?.Size == size && DateTimeOffset.TryParse(old.Modified, out var timestamp)
                        && timestamp.UtcDateTime == entry.LastWriteTimeUtc;
                    var install = installs.Value.Find(entry.FullName);
                    string category = Categories.Of(entry.FullName);
                    if (install is not null) category = FileKinds.InstallationCategory(install);
                    var ai = category != "trash" ? aiRules.Match(entry.FullName) : null;
                    if (ai is not null && (install is null || install.Kind == "Программы" && ai.Owner is not null)) category = ai.Category;
                    if (unchanged && old!.Category == category && old.Installation == install?.Name && old.InstallationKind == install?.Kind) continue;
                    using var update = connection.CreateCommand();
                    update.Transaction = transaction;
                    update.CommandText = old is null
                        ? """
                            INSERT INTO files(source,path,name,size,allocated,modified,kind,category,installation,installation_kind)
                            VALUES ($source,$path,$name,$size,$allocated,$modified,$kind,$category,$installation,$installationKind)
                            """
                        : """
                            UPDATE files SET size=$size,allocated=$allocated,modified=$modified,hashes=$hashes,kind=$kind,
                                category=$category,installation=$installation,installation_kind=$installationKind WHERE id=$id
                            """;
                    update.Parameters.AddWithValue("$source", source.Id);
                    update.Parameters.AddWithValue("$path", entry.FullName);
                    update.Parameters.AddWithValue("$name", entry.Name);
                    update.Parameters.AddWithValue("$id", old?.Id ?? 0);
                    update.Parameters.AddWithValue("$size", size);
                    long? allocated = unchanged ? old!.Allocated : (entry.Attributes & FileAttributes.Offline) == 0 ? LocalStorageSource.Allocation(entry.FullName) : null;
                    update.Parameters.AddWithValue("$allocated", (object?)allocated ?? DBNull.Value);
                    update.Parameters.AddWithValue("$hashes", unchanged ? (object?)old!.Hashes ?? DBNull.Value : DBNull.Value);
                    update.Parameters.AddWithValue("$modified", new DateTimeOffset(entry.LastWriteTimeUtc).ToString("O"));
                    update.Parameters.AddWithValue("$kind", FileKinds.Classify(entry.Name));
                    update.Parameters.AddWithValue("$category", category);
                    update.Parameters.AddWithValue("$installation", (object?)install?.Name ?? DBNull.Value);
                    update.Parameters.AddWithValue("$installationKind", (object?)install?.Kind ?? DBNull.Value);
                    update.ExecuteNonQuery();
                    if (old is null) fileCount++;
                    changed = true;
                    touched.Add(folder);
                }
                foreach (var old in files.Values)
                {
                    if (AgentPaths.Within(old.Path, ignored)) continue;
                    using var remove = connection.CreateCommand();
                    remove.Transaction = transaction;
                    remove.CommandText = "DELETE FROM files WHERE id=$id";
                    remove.Parameters.AddWithValue("$id", old.Id);
                    fileCount -= remove.ExecuteNonQuery();
                    changed = true;
                    touched.Add(folder);
                }
            }
            catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException)
            {
                // An entry disappeared during enumeration. Mark this source for reconciliation.
                if (folder != root && Directory.Exists(Parent(folder))) Enqueue(Parent(folder));
                incomplete = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { incomplete = true; }
        }

        if (changed)
        {
            command.CommandText = """
                DELETE FROM summaries WHERE kind=$health||$source;
                INSERT OR REPLACE INTO summaries VALUES ('catalog-file-revision',hex(randomblob(16)),X'');
                """;
            command.Parameters.AddWithValue("$health", SourceHealth);
            command.ExecuteNonQuery();
            UpdateBrowseFolders(connection, transaction, source, touched, removed, token);
            command.CommandText = "INSERT OR REPLACE INTO summaries VALUES ($count,$version,$payload)";
            command.Parameters.AddWithValue("$count", "file-count:" + source.Id);
            command.Parameters.AddWithValue("$version", source.Updated);
            command.Parameters.AddWithValue("$payload", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(fileCount));
            command.ExecuteNonQuery();
            foreach (string path in touched)
                MarkFolderRevisions(connection, transaction, source.Id, path, root, '\\');
        }
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(root)) return (false, true);
        if (confirm)
        {
            string updated = DateTimeOffset.UtcNow.ToString("O");
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$source", source.Id);
            command.Parameters.AddWithValue("$updated", updated);
            command.Parameters.AddWithValue("$partial", source.Partial || incomplete);
            command.Parameters.AddWithValue("$old", source.Updated);
            command.Parameters.AddWithValue("$health", SourceHealth + source.Id);
            command.Parameters.AddWithValue("$count", "file-count:" + source.Id);
            command.CommandText = """
                UPDATE sources SET updated=$updated,partial=$partial WHERE id=$source;
                UPDATE browse_versions SET version=$updated||substr(version,length($old)+1)
                    WHERE source=$source AND substr(version,1,length($old))=$old;
                UPDATE summaries SET version=$updated WHERE kind IN ($health,$count);
                INSERT OR REPLACE INTO summaries VALUES ($count,$updated,$files);
                INSERT OR REPLACE INTO summaries VALUES ($checkpoint,$updated,$payload);
                """;
            command.Parameters.AddWithValue("$files", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(fileCount));
            command.Parameters.AddWithValue("$checkpoint", "local-checkpoint:" + source.Id);
            command.Parameters.AddWithValue("$payload", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new LocalIndexCheckpoint(DateTimeOffset.UtcNow, incomplete)));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return (changed, incomplete);

        string Parent(string folder) => FolderPath(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder)) ?? root, false);

        void Enqueue(string folder)
        {
            if (!AgentPaths.Within(folder, ignored) && queued.Add(folder)) pending.Enqueue(folder);
        }

        void RemoveTree(string folder)
        {
            removed.Add(folder);
            folderParameter.Value = folder;
            endParameter.Value = End(folder);
            command.CommandText = "DELETE FROM files WHERE source=$source AND path >= $folder AND path < $end";
            int deleted = command.ExecuteNonQuery();
            fileCount -= deleted;
            command.CommandText = "DELETE FROM directories WHERE source=$source AND path >= $folder AND path < $end";
            if (command.ExecuteNonQuery() + deleted > 0)
            {
                touched.Add(folder);
                changed = true;
            }
        }
    }

    public ScanResult ReconcileLocal(StorageInfo storage, string ignored, IProgress<ScanProgress>? progress, CancellationToken token)
    {
        var previous = Status(token).SingleOrDefault(item => item.Id == storage.Id);
        if (previous is null) return Scan(new LocalStorageSource(), storage, progress, token);
        var result = RefreshLocalDirectories(previous, [], DateTimeOffset.MinValue, ignored, token, progress, confirm: true);
        token.ThrowIfCancellationRequested();
        Browse(storage.Id, FolderPath(storage.Name, false), false, 0, token: token);
        var key = GetFolderKey(storage.Id, storage.Name);
        var totals = DescribeFolder(key, token);
        var root = new Folder(storage.Name)
        {
            Logical = totals.Size, Allocated = totals.Allocated ?? 0,
            AllocationUnknown = totals.Allocated is null, Partial = previous.Partial || result.Incomplete
        };
        var issues = new List<ScanIssue>();
        if (result.Incomplete) issues.Add(new(storage.Name, "Some paths could not be reconciled. Previous indexed entries were retained."));
        // The persisted browse tree provides report details without rereading file metadata.
        using var connection = Open();
        using var command = connection.CreateCommand();
        using var interrupt = Interrupt(command, token);
        command.CommandText = "SELECT path,parent,size,allocated FROM browse_folders WHERE source=$source AND filtered=0 ORDER BY length(path)";
        command.Parameters.AddWithValue("$source", storage.Id);
        var folders = new Dictionary<string, Folder>(StringComparer.Ordinal) { [FolderPath(storage.Name, false)] = root };
        using (var rows = command.ExecuteReader())
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var folder = new Folder(rows.GetString(0))
            {
                Logical = rows.IsDBNull(2) ? 0 : rows.GetInt64(2), Allocated = rows.IsDBNull(3) ? 0 : rows.GetInt64(3),
                AllocationUnknown = rows.IsDBNull(3), Partial = root.Partial
            };
            folders[folder.Path] = folder;
            if (folders.TryGetValue(rows.GetString(1), out var parent)) parent.Children.Add(folder);
        }
        progress?.Report(new(storage.Name, 0, null));
        command.CommandText = "SELECT path,size,allocated FROM files WHERE source=$source";
        using (var files = command.ExecuteReader())
        while (files.Read())
        {
            token.ThrowIfCancellationRequested();
            string path = files.GetString(0);
            var file = new FileItem(path, files.IsDBNull(1) ? 0 : files.GetInt64(1), files.IsDBNull(2) ? null : files.GetInt64(2));
            string parent = FolderPath(Path.GetDirectoryName(path) ?? storage.Name, false);
            while (folders.TryGetValue(parent, out var folder))
            {
                folder.LargestFiles.Add(file);
                if (folder.LargestFiles.Count > 200) folder.TrimFiles();
                folder.AllocationUnknown |= file.Allocated is null;
                if (parent == FolderPath(storage.Name, false)) break;
                parent = FolderPath(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(parent)) ?? storage.Name, false);
            }
        }
        foreach (var folder in folders.Values) folder.TrimFiles();
        return new(storage, root, issues, false);
    }

    void UpdateBrowseFolders(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction,
        IndexStatus source, HashSet<string> touched, List<string> removed, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        using var interrupt = Interrupt(command, token);
        string root = FolderPath(source.Name, false);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (string folder in touched)
        {
            string path = folder;
            while (path.Length > root.Length)
            {
                paths.Add(path);
                path = Parent(path);
            }
        }
        var entries = new ProjectLibrary(Path.GetDirectoryName(filename)!).Read().SelectMany(project => project.Entries)
            .Where(entry => entry.Source == source.Id).ToArray();
        RegisterProjectLinks(connection, entries);
        foreach (int filtered in new[] { 0, 1 })
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$source", source.Id);
            command.Parameters.AddWithValue("$filtered", filtered);
            string signature = filtered == 0 ? "" : System.Text.Json.JsonSerializer.Serialize(
                entries.OrderBy(entry => entry.Path, StringComparer.Ordinal).ThenBy(entry => entry.Directory));
            command.Parameters.AddWithValue("$version", source.Updated + signature);
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM browse_versions WHERE source=$source AND filtered=$filtered AND version=$version)";
            if (!Convert.ToBoolean(command.ExecuteScalar())) continue;
            var location = command.Parameters.AddWithValue("$path", "");
            command.Parameters.AddWithValue("$end", "");
            foreach (string path in removed)
            {
                location.Value = path;
                command.Parameters["$end"].Value = End(path);
                command.CommandText = "DELETE FROM browse_folders WHERE source=$source AND filtered=$filtered AND path >= $path AND path < $end";
                command.ExecuteNonQuery();
            }
            foreach (string path in paths.OrderByDescending(path => path.Length))
            {
                token.ThrowIfCancellationRequested();
                if (removed.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal))) continue;
                location.Value = path;
                command.Parameters["$end"].Value = End(path);
                command.CommandText = """
                    SELECT SUM(size),SUM(allocated),COALESCE(SUM(files),0),MIN(kind) FROM (
                        SELECT size,allocated,1 AS files,installation_kind AS kind FROM files INDEXED BY by_parent
                        WHERE source=$source AND substr(path,1,length(path)-length(name))=$path
                            AND ($filtered=0 OR NOT project_linked(source,path,0))
                        UNION ALL
                        SELECT size,allocated,files,kind FROM browse_folders INDEXED BY browse_by_parent
                        WHERE source=$source AND filtered=$filtered AND parent=$path
                    )
                    """;
                object size, allocated, count, kind;
                using (var row = command.ExecuteReader())
                {
                    row.Read();
                    size = row[0]; allocated = row[1]; count = row[2]; kind = row[3];
                }
                command.Parameters.AddWithValue("$files", count);
                bool hidden = false;
                if (filtered == 1)
                {
                    command.CommandText = """
                        SELECT project_linked($source,$path,0) OR ($files=0 AND EXISTS(
                            SELECT 1 FROM files WHERE source=$source AND path >= $path AND path < $end))
                        """;
                    hidden = Convert.ToBoolean(command.ExecuteScalar());
                }
                if (hidden)
                    command.CommandText = "DELETE FROM browse_folders WHERE source=$source AND filtered=$filtered AND path=$path";
                else
                {
                    command.CommandText = """
                        INSERT OR REPLACE INTO browse_folders VALUES ($source,$filtered,$path,$parent,$name,$size,$allocated,$files,$kind)
                        """;
                    command.Parameters.AddWithValue("$parent", Parent(path));
                    command.Parameters.AddWithValue("$name", Path.GetFileName(Path.TrimEndingDirectorySeparator(path)));
                    command.Parameters.AddWithValue("$size", (long)count == 0 ? 0L : size);
                    command.Parameters.AddWithValue("$allocated", (long)count == 0 ? 0L : allocated);
                    command.Parameters.AddWithValue("$kind", kind);
                }
                command.ExecuteNonQuery();
                foreach (string key in new[] { "$parent", "$name", "$size", "$allocated", "$files", "$kind" })
                    if (command.Parameters.Contains(key)) command.Parameters.RemoveAt(key);
            }
        }
        string Parent(string path) => FolderPath(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? root, false);
    }
}
