namespace DiskMaster;

enum CategoryTier { Safe, Review, Keep }

sealed record CategoryDef(string Id, string Name, string Color, CategoryTier Tier);

/// <summary>Folder-based categories for the storage composition, and the junk/unused verdict per object.</summary>
static class Categories
{
    public static readonly CategoryDef[] All =
    [
        new("apps", "Приложения", "#6E8BEF", CategoryTier.Review),
        new("games", "Игры", "#B07BD1", CategoryTier.Review),
        new("dev", "Разработка", "#3FA37A", CategoryTier.Review),
        new(AiStorage.Agents, "Агенты для кода", "#597BD0", CategoryTier.Review),
        new(AiStorage.Models, "Локальные модели", "#597BD0", CategoryTier.Review),
        new("photos", "Фото", "#EE8389", CategoryTier.Keep),
        new("videos", "Видео", "#EE9A3A", CategoryTier.Keep),
        new("docs", "Документы", "#C9BD9A", CategoryTier.Review),
        new("music", "Музыка", "#A6874A", CategoryTier.Keep),
        new("system", "Системные данные", "#6E6678", CategoryTier.Keep),
        new("caches", "Кэши", "#D9784F", CategoryTier.Safe),
        new("trash", "Корзина", "#E5544E", CategoryTier.Safe)
    ];

    static readonly (string Prefix, string Category)[] Roots = BuildRoots();

    static string Norm(string path) => path.Replace('/', '\\').TrimEnd('\\');
    static string Key(string path) => "\\" + Norm(path).ToLowerInvariant() + "\\";

    static void Add(List<(string, string)> roots, string? path, string category)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        roots.Add((Key(path), category));
    }

    static (string, string)[] BuildRoots()
    {
        var roots = new List<(string, string)>();
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string publicRoot = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);

        // Broad roots first; the longest matching root wins.
        Add(roots, profile, "docs");
        Add(roots, Path.Combine(profile, "Documents"), "docs");
        Add(roots, Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "docs");
        Add(roots, Path.Combine(profile, "Downloads"), "docs");
        Add(roots, Environment.GetEnvironmentVariable("OneDrive"), "docs");
        Add(roots, publicRoot, "docs");

        Add(roots, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "apps");
        Add(roots, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "apps");
        Add(roots, common, "apps");
        Add(roots, local, "apps");
        Add(roots, roaming, "apps");
        Add(roots, Path.Combine(local, "Packages"), "apps");

        Add(roots, Path.Combine(profile, "Pictures"), "photos");
        Add(roots, Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "photos");
        Add(roots, Path.Combine(profile, "Videos"), "videos");
        Add(roots, Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "videos");
        Add(roots, Path.Combine(profile, "Music"), "music");
        Add(roots, Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "music");

        foreach (string name in new[]
        {
            ".cargo", ".rustup", ".gradle", ".m2", ".nuget", ".vscode", ".vscode-server", ".cursor",
            ".android", ".dotnet", ".deno", ".bun", ".ollama", ".lmstudio", ".conda", "miniconda3",
            "anaconda3", "go", ".platformio", ".espressif", ".vagrant.d", ".minikube", ".docker"
        })
            Add(roots, Path.Combine(profile, name), "dev");

        string systemRoot = Path.GetPathRoot(windows) ?? "C:\\";
        Add(roots, windows, "system");
        Add(roots, Path.Combine(windows, "WinSxS"), "system");
        Add(roots, Path.Combine(windows, "Temp"), "caches");
        Add(roots, Path.Combine(windows, "SoftwareDistribution", "Download"), "caches");
        Add(roots, Path.Combine(systemRoot, "Windows.old"), "system");
        Add(roots, Path.Combine(systemRoot, "$WinREAgent"), "system");
        Add(roots, Path.Combine(systemRoot, "Recovery"), "system");
        Add(roots, Path.Combine(systemRoot, "System Volume Information"), "system");

        Add(roots, Path.Combine(local, "Temp"), "caches");
        Add(roots, Path.Combine(local, "D3DSCache"), "caches");
        Add(roots, Path.Combine(local, "npm-cache"), "caches");
        Add(roots, Path.Combine(local, "pip", "Cache"), "caches");
        Add(roots, Path.Combine(local, "Docker"), "system");
        Add(roots, Path.Combine(profile, ".gradle", "caches"), "caches");
        Add(roots, Path.Combine(profile, ".npm"), "caches");
        Add(roots, Path.Combine(profile, ".cache"), "caches");

        return [.. roots.OrderByDescending(item => item.Item1.Length)];
    }

    public static string Of(string path)
    {
        string key = Key(path);
        string name = Path.GetFileName(Norm(path));
        string ext = Path.GetExtension(name).ToLowerInvariant();

        if (key.Contains("\\$recycle.bin\\")) return "trash";
        if (key.Contains("\\epic games\\ue_") || key.Contains("\\unrealengine\\")) return "dev";
        if (key.Contains("\\epic games\\launcher\\") || key.Contains("\\epic games\\epic online services\\")
            || key.Contains("\\epic games\\eosoverlay\\") || key.Contains("\\epic games\\directxredist\\")) return "apps";
        if (key.Contains("\\steamapps\\shadercache\\")) return "caches";
        if (key.Contains("\\steamapps\\common\\") || key.Contains("\\steamapps\\workshop\\")
            || key.Contains("\\steamapps\\downloading\\")) return key.Contains("\\downloading\\") ? "caches" : "games";
        if (key.Contains("\\gog games\\") || key.Contains("\\ea games\\") || key.Contains("\\xboxgames\\")) return "games";
        if (key.Contains("\\steamlibrary\\")) return "apps";
        if (key.Contains("\\localstate\\ext4.vhdx")) return "system";
        if (key.Contains("\\docker\\") && ext == ".vhdx") return "system";
        if (key.Contains("\\windows\\softwaredistribution\\download\\")) return "caches";
        if (key.Contains("\\windows\\temp\\") || key.Contains("\\appdata\\local\\temp\\")) return "caches";
        if (key.Contains("\\d3dscache\\") || key.Contains("\\thumbcache_")) return "caches";
        if (key.Contains("\\npm-cache\\") || key.Contains("\\pip\\cache\\")) return "caches";
        if ((key.Contains("\\google\\chrome\\user data\\") || key.Contains("\\microsoft\\edge\\user data\\")
            || key.Contains("\\brave-browser\\user data\\") || key.Contains("\\opera software\\")) && key.Contains("\\cache\\")) return "caches";
        if (key.Contains("\\mozilla\\firefox\\profiles\\") && (key.Contains("\\cache2\\") || key.Contains("\\startupcache\\"))) return "caches";
        if (key.Contains("\\winsxs\\")) return "system";
        if (name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase)
            || name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase)
            || name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase)) return "system";
        if (key.Contains("\\system volume information\\") || key.Contains("\\recovery\\")
            || key.Contains("\\$winreagent\\") || key.Contains("\\windows.old\\")) return "system";
        if (key.Contains("\\windows\\")) return "system";
        if (key.Contains("\\$windows.~bt\\") || key.Contains("\\$windows.~ws\\")) return "system";

        foreach (var root in Roots)
            if (key.StartsWith(root.Prefix, StringComparison.Ordinal)) return root.Category;

        if (key.Contains("\\pictures\\") || key.Contains("\\photos\\") || key.Contains("\\фото\\")
            || key.Contains("\\фотографии\\") || key.Contains("\\dcim\\")) return "photos";
        if (key.Contains("\\videos\\") || key.Contains("\\movies\\") || key.Contains("\\видео\\")) return "videos";
        if (key.Contains("\\music\\") || key.Contains("\\музыка\\")) return "music";
        if (key.Contains("\\games\\")) return "games";

        string rootPath = Path.GetPathRoot(Norm(path)) ?? "";
        string systemDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "C:\\";
        return string.Equals(rootPath, systemDrive, StringComparison.OrdinalIgnoreCase) ? "system" : "docs";
    }

    public static string OfFile(string path, string directoryCategory)
    {
        string key = Key(path);
        if (key.Contains("\\$recycle.bin\\")) return "trash";
        if (key.Contains("\\steamapps\\shadercache\\")) return "caches";
        if (key.Contains("\\steamapps\\common\\") || key.Contains("\\steamapps\\workshop\\")) return "games";
        if (key.Contains("\\steamapps\\downloading\\")) return "caches";
        if (key.Contains("\\windows\\softwaredistribution\\download\\")) return "caches";
        if (key.Contains("\\windows\\temp\\") || key.Contains("\\appdata\\local\\temp\\")) return "caches";
        if (key.Contains("\\localstate\\ext4.vhdx") || (key.Contains("\\docker\\") && key.EndsWith(".vhdx\\"))) return "system";
        return directoryCategory;
    }

    public static string OfCloud(string path)    {
        string key = Key(path);
        string ext = Path.GetExtension(Norm(path)).ToLowerInvariant();
        if (key.Contains("\\repos\\") || key.Contains("\\code\\") || key.Contains("\\projects\\")) return "dev";
        if (Images.Contains(ext)) return "photos";
        if (Videos.Contains(ext)) return "videos";
        if (Audio.Contains(ext)) return "music";
        return "docs";
    }

    static readonly HashSet<string> Images = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".tif", ".tiff", ".heic", ".raw", ".dng" };

    static readonly HashSet<string> Videos = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".wmv", ".mts", ".mpeg" };

    static readonly HashSet<string> Audio = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".wav", ".flac", ".ogg", ".m4a", ".aac", ".opus", ".wma", ".aiff" };
}

sealed record FileVerdict(string Id, string Reason, CategoryTier Tier);

static class Verdicts
{
    static readonly HashSet<string> BuildCaches = new(StringComparer.OrdinalIgnoreCase)
    {
        ".next", ".nuxt", ".turbo", ".parcel-cache", ".svelte-kit", ".angular", ".expo",
        "__pycache__", ".pytest_cache", ".mypy_cache", ".ruff_cache", ".dart_tool"
    };

    static readonly HashSet<string> Installers = new(StringComparer.OrdinalIgnoreCase)
        { ".msi", ".msix", ".appx" };

    static readonly HashSet<string> Archives = new(StringComparer.OrdinalIgnoreCase)
        { ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".xz", ".bz2" };

    static string Norm(string path) => "\\" + path.Replace('/', '\\').Trim('\\').ToLowerInvariant() + "\\";

    static string Plural(int value, string one, string few, string many)
    {
        int lastTwo = value % 100, last = value % 10;
        if (lastTwo is >= 11 and <= 14) return many;
        return last switch { 1 => one, 2 or 3 or 4 => few, _ => many };
    }

    static string Age(TimeSpan span, bool english)
    {
        int days = Math.Max(0, (int)span.TotalDays);
        if (english)
        {
            if (days < 1) return "today";
            int count = days < 31 ? days : days < 365 ? (int)(days / 30.4) : days / 365;
            string unit = days < 31 ? "day" : days < 365 ? "month" : "year";
            return $"{count} {unit}{(count == 1 ? "" : "s")} ago";
        }
        if (days < 1) return "сегодня";
        if (days < 30) return days + " " + Plural(days, "день", "дня", "дней");
        int months = (int)(days / 30.4);
        if (months < 1) return days + " " + Plural(days, "день", "дня", "дней");
        if (months < 12) return months + " " + Plural(months, "месяц", "месяца", "месяцев");
        int years = days / 365;
        return years + " " + Plural(years, "год", "года", "лет");
    }

    public static FileVerdict Classify(string path, string name, string category, string? modified, DateTime now, bool english = false, bool managed = false)
    {
        string L(string en, string ru) => english ? en : ru;
        string key = Norm(path);
        string ext = Path.GetExtension(name).ToLowerInvariant();
        TimeSpan? age = null;
        if (DateTimeOffset.TryParse(modified, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var changed))
            age = now - changed.UtcDateTime;
        string Unchanged(TimeSpan value) => L("last changed ", "не изменялся ") + Age(value, english);
        string idle = age is { } value ? " · " + Unchanged(value) : "";

        if (category == "trash") return new("junk", L("already in the Recycle Bin", "уже в корзине"), CategoryTier.Safe);
        if (AiStorage.IsCategory(category))
            return new("yours", category == AiStorage.Agents
                ? L("coding agent files", "файлы агента для кода")
                : L("local model files", "файлы локальной модели"), CategoryTier.Review);
        if (managed && category != "system") return new("managed", L("managed software or tool storage · manage through its owner",
            "файлы программы или инструмента · управление через владельца"), CategoryTier.Keep);
        if (key.Contains("\\node_modules\\"))
            return new("junk", L("can be restored with npm install", "пересоберётся через npm install") + idle, CategoryTier.Safe);
        foreach (string cache in BuildCaches)
            if (key.Contains("\\" + cache + "\\"))
                return new("junk", L("build cache · recreated automatically", "кэш сборки · создастся сам") + idle, CategoryTier.Safe);
        if (key.Contains("\\steamapps\\shadercache\\"))
            return new("junk", L("shader cache · Steam recreates it", "кэш шейдеров · Steam создаст заново"), CategoryTier.Safe);
        if (key.Contains("\\windows\\softwaredistribution\\download\\"))
            return new("junk", L("Windows Update downloads · use Windows Disk Cleanup", "загрузки Центра обновления · очистка диска Windows"), CategoryTier.Safe);
        if (Installers.Contains(ext))
            return new("junk", L("installer · typically unused after installation", "установщик · после установки не нужен") + idle, CategoryTier.Safe);
        if (category == "caches")
            return new("junk", L("cache · the app recreates it", "кэш · приложение создаст его заново"), CategoryTier.Safe);

        if (key.Contains("\\winsxs\\"))
            return new("system", L("Windows component store · DISM /StartComponentCleanup", "компонентное хранилище · DISM /StartComponentCleanup"), CategoryTier.Keep);
        if (key.Contains("\\system volume information\\"))
            return new("system", L("restore points · vssadmin", "точки восстановления · vssadmin"), CategoryTier.Keep);
        if (key.Contains("\\localstate\\ext4.vhdx") || (key.Contains("\\docker\\") && ext == ".vhdx"))
            return new("system", L("managed by WSL or Docker · move through settings", "управляет WSL или Docker · перенос через настройки"), CategoryTier.Keep);
        if (key.Contains("\\.ollama\\models\\"))
            return new("system", L("local models · ollama rm", "локальные модели · ollama rm"), CategoryTier.Keep);
        if (name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase)
            || name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase)
            || name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase))
            return new("system", name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase)
                ? L("hibernation file · powercfg /h off", "файл гибернации · powercfg /h off") : L("managed by Windows", "управляет Windows"), CategoryTier.Keep);

        if (key.Contains("\\windows.old\\"))
            return new("unused", L("previous Windows installation · use Disk Cleanup", "прошлая установка Windows · очистка диска"), CategoryTier.Review);
        if (key.Contains("\\target\\") || key.Contains("\\dist\\") || key.Contains("\\build\\") || key.Contains("\\out\\"))
            return new("unused", L("build output · can be rebuilt from source", "результат сборки · пересоберётся из исходников") + idle, CategoryTier.Review);
        if (key.Contains("\\.venv\\") || key.Contains("\\venv\\") || key.Contains("\\env\\"))
            return new("unused", L("Python environment · can be recreated", "окружение Python · создастся заново") + idle, CategoryTier.Review);
        if (key.Contains("\\downloads\\") && Archives.Contains(ext))
            return new("unused", L("downloaded archive", "скачанный архив") + idle, CategoryTier.Review);
        if (age is { } shot && shot.TotalDays > 14
            && (name.Contains("screenshot", StringComparison.OrdinalIgnoreCase)
                || name.Contains("screen recording", StringComparison.OrdinalIgnoreCase)
                || name.Contains("снимок экрана", StringComparison.OrdinalIgnoreCase)
                || name.Contains("скриншот", StringComparison.OrdinalIgnoreCase)))
            return new("unused", L("screenshot from ", "снимок экрана от ") + Age(shot, english), CategoryTier.Review);

        if (category == "system")
            return new("system", L("managed by Windows", "управляет Windows"), CategoryTier.Keep);
        return age is { } current
            ? new("yours", L("modified ", "изменён ") + Age(current, english), CategoryTier.Keep)
            : new("yours", "", CategoryTier.Keep);
    }
}
