using System.Text.Json;

namespace DiskMaster;

record AgentAccess(string Revision, string[] Folders, string[]? Sources = null);

sealed class AgentWorkspace(string dataDirectory)
{
    public const int MaximumFolders = 12;
    public const int MaximumMoves = 100;
    public static readonly string DefaultDirectory = AppContext.GetData("DiskMaster.DataDirectory") as string
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskMaster");
    public Catalog Catalog { get; } = new(Path.Combine(dataDirectory, "catalog.sqlite"));
    public ReportArchive Archive { get; } = new(Path.Combine(dataDirectory, "reports.sqlite"));
    public FolderIndexes FolderIndexes => new(Catalog, dataDirectory);
    public string DirectoryPath => dataDirectory;
    string AccessFile => Path.Combine(dataDirectory, "agent-folders.json");

    public AgentAccess Access()
    {
        try
        {
            return JsonSerializer.Deserialize<AgentAccess>(File.ReadAllText(AccessFile))
                ?? throw new IOException("Не удалось прочитать список папок для агента.");
        }
        catch (FileNotFoundException) { return new("", []); }
        catch (DirectoryNotFoundException) { return new("", []); }
    }

    public AgentAccess SetFolders(string[] folders)
    {
        if (folders.Length > MaximumFolders) throw new IOException($"Выберите до {MaximumFolders} папок.");
        var verified = folders.Select(AgentPaths.NormalizeFolder).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var access = new AgentAccess(Guid.NewGuid().ToString("N"), verified);
        Directory.CreateDirectory(dataDirectory);
        var temporary = Path.Combine(dataDirectory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(access));
            File.Move(temporary, AccessFile, overwrite: true);
        }
        finally { File.Delete(temporary); }
        return access;
    }

    public static string FolderAt(AgentAccess access, int folder)
    {
        if ((uint)folder >= (uint)access.Folders.Length) throw new IOException("Выберите папку в настройках агента DiskMaster.");
        return AgentPaths.Folder(access.Folders[folder]);
    }

    public IndexStatus? IndexFor(string folder) => Catalog.Status()
        .Where(index => !index.Cloud && AgentPaths.Within(folder, index.Name))
        .MaxBy(index => index.Name.Length);

    public static object Metadata(CatalogFile file, string folder) => new
    {
        file.Id,
        path = Path.GetRelativePath(folder, file.Path),
        file.Size,
        file.Allocated,
        file.Modified,
        file.Kind,
        installation = file.Installation is string program ? Path.GetFileName(program) : null
    };
}

static class AgentPaths
{
    static readonly string[] ProtectedFolders =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
    ];

    public static bool Within(string path, string folder) =>
        string.Equals(path, folder, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + '\\', StringComparison.OrdinalIgnoreCase);

    public static string NormalizeFolder(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' || path.AsSpan(2).Contains(':'))
            throw new IOException("Выберите папку на локальном диске.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static string Folder(string path)
    {
        string folder = NormalizeFolder(path);
        var drive = new DriveInfo(Path.GetPathRoot(folder)!);
        if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("Локальный диск недоступен.");
        CheckPath(folder);
        if (!Directory.Exists(folder)) throw new IOException("Папка недоступна.");
        return folder;
    }

    public static string Combine(string folder, string relative)
    {
        if (string.IsNullOrEmpty(relative) || relative.Length > 1024
            || relative.Split(['\\', '/']).Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')
                || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Reserved(part)))
            throw new IOException("Укажите относительный путь с допустимыми именами папок и файла.");
        string full = Path.GetFullPath(Path.Combine(folder, relative));
        if (!Within(full, folder) || full.Length > 32760) throw new IOException("Путь выходит за границу выбранной папки.");
        return full;
    }

    public static void CheckPath(string path)
    {
        if (ProtectedFolders.Any(folder => folder.Length > 0 && Within(path, folder)))
            throw new IOException("Эта системная папка защищена.");
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
        {
            string name = Path.GetFileName(current);
            if (name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)
                || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Эта папка защищена.");
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0
                    || (attributes & FileAttributes.System) != 0 && name.Length != 0)
                    throw new IOException("Путь содержит ссылку, системный файл или файл, доступный только онлайн.");
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }

    static bool Reserved(string name)
    {
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "123456789¹²³".Contains(stem[3]));
    }
}
