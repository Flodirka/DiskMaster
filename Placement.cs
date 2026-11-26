namespace DiskMaster;

record PlacementItem(string Path, string Source, long? Size, string? Destination, long? Remaining, long? LocalGain, string Reason,
    long SourceRecordId, string SourceId, bool SourceCloud, string? DestinationId, string? DestinationPath, bool DestinationCloud,
    Dictionary<string, string>? Fingerprints = null, string? Check = null, bool Completed = false);
record SavedPlacement(List<PlacementItem> Items, bool StaleCloudQuota, DateTimeOffset? CheckedAt = null);

static class Placement
{
    public static List<PlacementItem> MakePlan(IReadOnlyList<CatalogFile> files, IReadOnlyList<StorageInfo> destinations,
        IReadOnlyDictionary<string, string?> backendById, long reserve, bool english = false)
    {
        var remaining = destinations.ToDictionary(volume => volume.Id, volume => volume.Free!.Value);
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return files.OrderByDescending(file => file.Size).Select(file =>
        {
            var target = file.Size is > 0 && file.Installation == null ? destinations
                .Where(volume => volume.Id != file.StorageId
                    && (volume.Backend == null || volume.Backend != backendById.GetValueOrDefault(file.StorageId))
                    && (volume.MaxFileSize == null || file.Size <= volume.MaxFileSize)
                    && TargetPath(file.Name, volume) is string path && !usedPaths.Contains(path)
                    && remaining[volume.Id] - reserve >= Budget(file.Size.Value, volume))
                .OrderByDescending(volume => remaining[volume.Id]).FirstOrDefault() : null;
            string? destinationPath = target == null ? null : TargetPath(file.Name, target);
            if (target != null)
            {
                remaining[target.Id] -= Budget(file.Size!.Value, target);
                usedPaths.Add(destinationPath!);
            }
            string reason = file.Installation != null
                ? Text("The file belongs to an installed application or game.", "Файл относится к установленной программе или игре.")
                : target is null ? Text("No destination meets the reserve and file size limits.", "Нет места с заданным резервом и подходящим лимитом размера.")
                : target.QuotaKind == QuotaKind.CloudAccount
                    ? Text("The last quota check shows enough space. Check write access before moving.", "Хватает квоты по последней проверке. Уточните доступ на запись перед переносом.")
                    : Text("Enough free space after the reserve.", "Хватает места с заданным резервом.");
            return new PlacementItem(file.Path, file.Source, file.Size, target?.Name, target is null ? null : remaining[target.Id],
                target is not null && !file.Cloud ? file.Allocated : null, reason, file.Id, file.StorageId, file.Cloud,
                target?.Id, destinationPath, target?.QuotaKind == QuotaKind.CloudAccount);
        }).ToList();

        string Text(string en, string ru) => english ? en : ru;
    }

    static long Budget(long size, StorageInfo target)
        => target.QuotaKind == QuotaKind.CloudAccount ? size : size > long.MaxValue - 65535 ? long.MaxValue : (size + 65535) / 65536 * 65536;

    static string? TargetPath(string name, StorageInfo target)
    {
        if (name.Length == 0 || name is "." or ".." || name.Contains('/')) return null;
        if (target.QuotaKind == QuotaKind.CloudAccount) return target.Name + name;
        return name.IndexOfAny(Path.GetInvalidFileNameChars()) == -1 && !name.EndsWith('.') && !name.EndsWith(' ')
            ? Path.Combine(target.Name, name) : null;
    }
}
