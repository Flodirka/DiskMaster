using System.Text.Json;
using System.Text.RegularExpressions;

namespace DiskMaster;

sealed class LauncherFolders
{
    readonly List<Installation> installations;
    readonly Dictionary<string, Installation?> directories = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (bool Engine, bool Game)> rootEvidence = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (List<Installation> Games, Dictionary<string, string> Names)> steam = new(StringComparer.OrdinalIgnoreCase);

    public LauncherFolders(List<Installation> registered)
    {
        installations = registered.Select(item => item with { Kind = Kind(item) }).ToList();
        string manifests = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        try
        {
            if (Directory.Exists(manifests))
                foreach (string file in Directory.EnumerateFiles(manifests, "*.item"))
                {
                    try
                    {
                        using var json = JsonDocument.Parse(File.ReadAllText(file));
                        var entry = json.RootElement;
                        if (!entry.TryGetProperty("InstallLocation", out var location) || location.GetString() is not { } path
                            || !Path.IsPathFullyQualified(path) || !Directory.Exists(path)) continue;
                        string name = entry.TryGetProperty("DisplayName", out var display) ? display.GetString() ?? Path.GetFileName(path) : Path.GetFileName(path);
                        var install = new Installation(path.TrimEnd('\\') + "\\", name, "Игры");
                        installations.Add(install with { Kind = Kind(install) });
                    }
                    catch (Exception error) when (Unavailable(error) || error is JsonException) { }
                }
        }
        catch (Exception error) when (Unavailable(error)) { }
        installations = installations.GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => item.Kind == "Разработка").ThenBy(item => item.Name.Length).First())
            .OrderByDescending(item => item.Path.Length).ToList();
    }

    public Installation? Find(string path)
    {
        string directory = Path.GetDirectoryName(path) ?? "";
        bool workshopManifest = Path.GetFileName(path).StartsWith("appworkshop_", StringComparison.OrdinalIgnoreCase);
        if (!workshopManifest && directories.TryGetValue(directory, out var saved)) return saved;
        var registered = FileKinds.FindInstallation(path, installations);
        var layout = FileKinds.GameFolder(path);
        int libraryEnd = path.IndexOf("\\steamapps\\", StringComparison.OrdinalIgnoreCase);
        if (libraryEnd >= 0)
        {
            string library = path[..(libraryEnd + 11)];
            var manifests = Steam(library);
            var game = FileKinds.FindInstallation(path, manifests.Games);
            if (game is not null)
            {
                layout = game;
                if (registered is not null && game.Path.Length >= registered.Path.Length) registered = game;
            }
            else if (layout is not null && layout.Name.StartsWith("Workshop · ", StringComparison.Ordinal))
            {
                string appId = Path.GetFileName(layout.Path.TrimEnd('\\'));
                if (manifests.Names.TryGetValue(appId, out var name)) layout = layout with { Name = "Workshop · " + name };
            }
        }
        Installation? result = registered;
        if (layout is not null && (registered is null || layout.Path.Length > registered.Path.Length)) result = layout;
        foreach (var (marker, name) in new[]
        {
            ("\\UnrealEngine\\Common\\", "Unreal Engine shared data"),
            ("\\.rustup\\toolchains\\", "Rust toolchain"),
            ("\\AppData\\Local\\Programs\\", "Application"),
            ("\\.cargo\\", "Cargo storage")
        })
        {
            int offset = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (offset < 0) continue;
            int end = offset + marker.Length;
            string title = name;
            if (name is "Rust toolchain" or "Application")
            {
                end = path.IndexOf('\\', end);
                if (end < 0) continue;
                title = name == "Application" ? Path.GetFileName(path[..end]) : title + " · " + Path.GetFileName(path[..end]);
                end++;
            }
            if (result is null || end > result.Path.Length)
            {
                result = new(path[..end], title, name == "Application" ? "Программы" : "Разработка");
                if (name == "Application") result = SoftwareRoot(result, path);
            }
        }
        if (result is null && Categories.Of(path) is not ("caches" or "trash" or "system"))
        foreach (string marker in new[] { "\\AppData\\Local\\Packages\\", "\\AppData\\Local\\", "\\AppData\\Roaming\\", "\\Program Files\\", "\\Program Files (x86)\\" })
        {
            int offset = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (offset < 0) continue;
            int end = path.IndexOf('\\', offset + marker.Length);
            if (end < 0) continue;
            string name = Path.GetFileName(path[..end]);
            if (marker.Contains("Packages")) name = name.Split('_')[0];
            if (marker.Contains("AppData")) name += " data";
            result = new(path[..(end + 1)], name, "Программы");
            if (marker.Contains("Program Files", StringComparison.OrdinalIgnoreCase))
                result = SoftwareRoot(result, path);
            break;
        }
        int engine = path.IndexOf("\\Engine\\", StringComparison.OrdinalIgnoreCase);
        if (engine > 0 && Engine(path[..(engine + 1)]))
        {
            string root = path[..(engine + 1)];
            bool bundledPlugin = path.IndexOf("\\Engine\\Plugins\\", StringComparison.OrdinalIgnoreCase) == engine;
            if (result is null || result.Kind != "Игры" && (root.Length >= result.Path.Length || bundledPlugin))
                result = new(root, Path.GetFileName(root.TrimEnd('\\')), "Разработка");
        }
        if (result?.Kind == "Разработка" && Path.GetFileName(result.Path.TrimEnd('\\')) is { } version
            && version.StartsWith("UE_", StringComparison.OrdinalIgnoreCase))
            result = result with { Name = "Unreal Engine " + version[3..] };
        if (result is not null && (Categories.Of(path) == "trash"
            || path.Contains("\\steamapps\\shadercache\\", StringComparison.OrdinalIgnoreCase)
            || path.Contains("\\steamapps\\downloading\\", StringComparison.OrdinalIgnoreCase))) result = null;
        if (!workshopManifest) directories[directory] = result;
        return result;
    }

    Installation SoftwareRoot(Installation root, string path)
    {
        root = root with { Kind = Kind(root) };
        int productEnd = path.IndexOf('\\', root.Path.Length);
        if (root.Kind == "Программы" && productEnd > root.Path.Length)
        {
            var product = new Installation(path[..(productEnd + 1)], Path.GetFileName(path[..productEnd]), "Программы");
            if (Kind(product) == "Игры") return product with { Kind = "Игры" };
        }
        return root;
    }

    bool Engine(string root) => Evidence(root).Engine;

    string Kind(Installation item)
    {
        if (Engine(item.Path) && (item.Kind != "Игры" || item.Name.StartsWith("Unreal Engine", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(item.Path.TrimEnd('\\')).StartsWith("UE_", StringComparison.OrdinalIgnoreCase))) return "Разработка";
        if (item.Kind == "Игры") return item.Kind;
        return Evidence(item.Path).Game ? "Игры" : "Программы";
    }

    (bool Engine, bool Game) Evidence(string root)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        if (rootEvidence.TryGetValue(root, out var saved)) return saved;
        bool engine = File.Exists(Path.Combine(root, "Engine", "Build", "Build.version"));
        bool game = false;
        try
        {
            game = File.Exists(Path.Combine(root, ".build.info"))
                || File.Exists(Path.Combine(root, "__Installer", "installerdata.xml"))
                || Directory.EnumerateFiles(root, "goggame-*.info").Any()
                || File.Exists(Path.Combine(root, "UnityPlayer.dll"))
                    && new[] { "BattlEye", "EasyAntiCheat", "EasyAntiCheat_EOS" }.Any(name => Directory.Exists(Path.Combine(root, name)))
                    && Directory.EnumerateDirectories(root, "*_Data").Any(data =>
                        File.Exists(Path.Combine(root, Path.GetFileName(data)[..^5] + ".exe")))
                || Directory.Exists(Path.Combine(root, "Paz")) && Directory.Exists(Path.Combine(root, "bin64"))
                    && Directory.EnumerateFiles(Path.Combine(root, "Paz"), "*.paz").Any()
                    && Directory.EnumerateFiles(Path.Combine(root, "bin64"), "*.exe").Any();
        }
        catch (Exception error) when (Unavailable(error)) { }
        return rootEvidence[root] = (engine, game);
    }

    (List<Installation> Games, Dictionary<string, string> Names) Steam(string library)
    {
        if (steam.TryGetValue(library, out var saved)) return saved;
        var games = new List<Installation>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (Directory.Exists(library))
            foreach (string file in Directory.EnumerateFiles(library, "appmanifest_*.acf"))
            {
                try
                {
                    string text = File.ReadAllText(file);
                    string Value(string key) => Regex.Match(text, "\"" + key + "\"\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase).Groups[1].Value;
                    string name = Value("name"), folder = Value("installdir");
                    string appId = Path.GetFileNameWithoutExtension(file)["appmanifest_".Length..];
                    if (name.Length == 0 || folder.Length == 0) continue;
                    string common = Path.Combine(library, "common") + "\\";
                    string root = Path.GetFullPath(Path.Combine(common, folder)).TrimEnd('\\') + "\\";
                    if (!root.StartsWith(common, StringComparison.OrdinalIgnoreCase) || root == common) continue;
                    games.Add(new(root, name, "Игры"));
                    names[appId] = name;
                }
                catch (Exception error) when (Unavailable(error)) { }
            }
        }
        catch (Exception error) when (Unavailable(error)) { }
        var result = (games.OrderByDescending(item => item.Path.Length).ToList(), names);
        steam[library] = result;
        return result;
    }

    static bool Unavailable(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException
        or System.Security.SecurityException;
}
