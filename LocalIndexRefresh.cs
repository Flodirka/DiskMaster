namespace DiskMaster;

record LocalIndexCheckpoint(DateTimeOffset Since, bool NeedsScan = false);

sealed class LocalIndexRefresh : IDisposable
{
    sealed class Watch(IndexStatus source) : IDisposable
    {
        public IndexStatus Source { get; } = source;
        public System.Collections.Concurrent.ConcurrentDictionary<string, byte> Pending { get; } = new(StringComparer.OrdinalIgnoreCase);
        public FileSystemWatcher? Listener { get; set; }
        public bool Initial { get; set; } = true;
        public volatile bool Overflow;
        public volatile bool NeedsScan;
        public void Dispose() => Listener?.Dispose();
    }

    readonly Dictionary<string, Watch> watches = new(StringComparer.Ordinal);
    const int MaxPending = 256;

    public void Synchronize(IEnumerable<IndexStatus> sources, string ignored)
    {
        foreach (var source in sources.Where(source => !source.Cloud))
        {
            if (watches.TryGetValue(source.Id, out var old))
            {
                if (old.Source.Updated == source.Updated) continue;
                old.Dispose();
            }
            var watch = new Watch(source);
            watches[source.Id] = watch;
            Attach(watch, ignored);
        }
    }

    static void Attach(Watch watch, string ignored)
    {
        FileSystemWatcher? listener = null;
        try
        {
            listener = new FileSystemWatcher(watch.Source.Name)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            listener.Created += (_, e) => Add(e.FullPath);
            listener.Changed += (_, e) => Add(e.FullPath);
            listener.Deleted += (_, e) => Add(e.FullPath);
            listener.Renamed += (_, e) => { Add(e.OldFullPath); Add(e.FullPath); };
            listener.Error += (_, _) => watch.Overflow = true;
            listener.EnableRaisingEvents = true;
            watch.Listener = listener;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { listener?.Dispose(); }

        void Add(string path)
        {
            if (watch.Overflow || watch.NeedsScan || AgentPaths.Within(path, ignored)) return;
            if (Path.GetDirectoryName(path) is { } parent)
            {
                watch.Pending.TryAdd(parent, 0);
                if (watch.Pending.Count > MaxPending) watch.Overflow = true;
            }
        }
    }

    public bool NeedsRefresh(string id) => watches.TryGetValue(id, out var watch)
        && (watch.NeedsScan || watch.Overflow || watch.Listener is null);

    public Func<CancellationToken, bool>? Prepare(Catalog catalog, string ignored)
    {
        var batch = watches.Values.Where(watch => watch.Initial || watch.Overflow && !watch.NeedsScan || !watch.Pending.IsEmpty).ToArray();
        if (batch.Length == 0) return null;
        return token =>
        {
            bool notify = false;
            foreach (var watch in batch)
            {
                token.ThrowIfCancellationRequested();
                var source = watch.Source;
                string checkpointKey = "local-checkpoint:" + source.Id;
                var checkpoint = catalog.LoadSummary<LocalIndexCheckpoint>(checkpointKey, source.Updated)
                    ?? new LocalIndexCheckpoint(DateTimeOffset.TryParse(source.Updated, out var scan) ? scan : DateTimeOffset.UtcNow);
                if (watch.NeedsScan || checkpoint.NeedsScan || watch.Overflow || watch.Listener is null)
                {
                    watch.Pending.Clear();
                    watch.Initial = false;
                    watch.NeedsScan = true;
                    if (!checkpoint.NeedsScan)
                        catalog.SaveLocalCheckpoint(source, checkpoint with { NeedsScan = true });
                    notify = true;
                    continue;
                }

                var paths = watch.Pending.Keys.Where(path => watch.Pending.TryRemove(path, out _)).ToArray();
                var now = DateTimeOffset.UtcNow;
                (bool Changed, bool Incomplete) result;
                try { result = catalog.RefreshLocalDirectories(source, paths, watch.Initial ? DateTimeOffset.MinValue : null, ignored, token); }
                catch (Microsoft.Data.Sqlite.SqliteException error) when (error.SqliteErrorCode is 5 or 6 && !token.IsCancellationRequested)
                {
                    foreach (string path in paths) watch.Pending.TryAdd(path, 0);
                    continue;
                }
                if (watch.Initial || result.Incomplete)
                    catalog.SaveLocalCheckpoint(source, result.Incomplete ? checkpoint with { NeedsScan = true } : checkpoint with { Since = now });
                watch.Initial = false;
                watch.NeedsScan = result.Incomplete;
                notify |= result.Changed || result.Incomplete;
            }
            return notify;
        };
    }

    public void Dispose()
    {
        foreach (var watch in watches.Values) watch.Dispose();
        watches.Clear();
    }
}
