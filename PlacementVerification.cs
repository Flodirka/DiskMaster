using System.Text.Json;

namespace DiskMaster;

static class PlacementVerification
{
    public static List<PlacementItem> Capture(List<PlacementItem> items, IReadOnlyList<CatalogFile> sources,
        IReadOnlyDictionary<string, string?> backends, CancellationToken token, bool english = false)
    {
        var filesById = sources.ToDictionary(file => file.Id);
        return items.Select(item =>
        {
            token.ThrowIfCancellationRequested();
            if (item.DestinationPath == null) return item;
            var original = filesById[item.SourceRecordId];
            try
            {
                if (original.Cloud)
                    return item with { Fingerprints = Duplicates.ReadHashes(original.Hashes).ToDictionary() };
                string[] extra = backends.GetValueOrDefault(item.DestinationId!) switch
                {
                    "drive" => ["md5"],
                    "onedrive" => ["quickxor", "sha1"],
                    "dropbox" => ["dropbox"],
                    "yandex" => ["md5"],
                    _ => []
                };
                using var input = Duplicates.Open(original);
                return item with { Fingerprints = Duplicates.Hash(input, extra, token) };
            }
            catch (Exception e) when (Unreadable(e))
            { return item with { Check = english ? "No verification hash is available for the source file." : "Для исходника нет проверочного хеша." }; }
        }).ToList();
    }

    public static async Task<SavedPlacement> CheckAsync(SavedPlacement plan, RcloneSource rclone,
        IReadOnlyList<StorageInfo> clouds, CancellationToken token, bool english = false)
    {
        var connections = clouds.ToDictionary(remote => remote.Id);
        var items = new List<PlacementItem>(plan.Items.Count);
        foreach (var item in plan.Items)
        {
            token.ThrowIfCancellationRequested();
            if (item.DestinationPath == null || item.DestinationId == null)
            {
                items.Add(item);
                continue;
            }
            var (completed, reason) = await CheckItemAsync(item, rclone, connections, token, english);
            items.Add(item with { Completed = completed, Check = reason });
        }
        return plan with { Items = items, CheckedAt = DateTimeOffset.UtcNow };
    }

    static async Task<(bool Completed, string Reason)> CheckItemAsync(PlacementItem item,
        RcloneSource rclone, IReadOnlyDictionary<string, StorageInfo> connections, CancellationToken token, bool english)
    {
        try
        {
            var path = item.DestinationPath!;
            IndexedFile? target = item.DestinationCloud
                ? await rclone.ReadFileAsync(Connection(item.DestinationId!, connections), path, token)
                : ReadLocal(path);
            if (target == null) return (false, Text("No file was found at the destination path.", "Файл по пути назначения не найден."));
            if (item.Size != target.Size) return (false, Text("The destination file has a different size.", "Размер файла в месте назначения отличается."));
            if (item.Fingerprints is not { Count: > 0 } expected) return (false, Text("Sizes match. The source hash is unavailable.", "Размер совпал. Нет хеша исходника."));

            Dictionary<string, string> actual;
            if (item.DestinationCloud) actual = Duplicates.ReadHashes(target.Hashes).ToDictionary();
            else
            {
                var file = new CatalogFile(0, item.DestinationId!, item.Destination!, false, path, target.Name, target.Size,
                    null, target.Modified?.ToString("O"), null, "", null, null);
                using var input = Duplicates.Open(file);
                actual = Duplicates.Hash(input, expected.Keys, token);
            }
            string[] common = expected.Keys.Where(actual.ContainsKey).ToArray();
            if (common.Length == 0) return (false, Text("Sizes match. No common hash is available.", "Размер совпал. Общего хеша нет."));
            if (common.Any(key => !string.Equals(expected[key], actual[key], StringComparison.OrdinalIgnoreCase)))
                return (false, Text("The file hash differs.", "Хеш файла отличается."));

            try
            {
                bool sourcePresent = item.SourceCloud
                    ? await rclone.ReadFileAsync(Connection(item.SourceId, connections), item.Path, token) != null
                    : LocalExists(item.Path);
                return sourcePresent ? (false, Text("Copy verified. The source file is still present.", "Копия проверена. Исходник ещё на месте."))
                    : (true, Text("The destination file is verified and the source path is clear.", "Файл найден в месте назначения. Исходника по прежнему пути нет."));
            }
            catch (Exception e) when (Unreadable(e)) { return (false, Text("Copy verified. The source storage is unavailable.", "Копия проверена. Исходное хранилище недоступно.")); }
        }
        catch (Exception e) when (Unreadable(e)) { return (false, Text("Could not verify the destination.", "Не удалось проверить место назначения.")); }

        string Text(string en, string ru) => english ? en : ru;
    }

    static StorageInfo Connection(string id, IReadOnlyDictionary<string, StorageInfo> connections)
        => connections.TryGetValue(id, out var connection) ? connection : throw new IOException("Подключение отсутствует.");

    static bool LocalExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // An unplugged disk also makes its files look missing.
            string? root = Path.GetPathRoot(path);
            if (root == null || !new DriveInfo(root).IsReady) throw new IOException("Диск недоступен.");
            return false;
        }
    }

    static IndexedFile? ReadLocal(string path)
    {
        if (!LocalExists(path)) return null;
        var info = new FileInfo(path);
        if ((info.Attributes & FileAttributes.Directory) != 0) return null;
        return new(path, info.Name, info.Length, null, info.LastWriteTimeUtc);
    }

    static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or System.Security.SecurityException
        or ArgumentException or JsonException or KeyNotFoundException or InvalidOperationException;
}
