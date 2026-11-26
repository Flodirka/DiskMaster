using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DiskMaster;

record InstallationEvidence(string Recognition, string LauncherState, string Integrity, bool IndexPartial,
    string? Manifest = null, string? StateFlags = null, long? Downloaded = null, long? DownloadTotal = null,
    long? Staged = null, long? StageTotal = null);

static class InstallationStatus
{
    public static InstallationEvidence Read(string path, bool indexPartial)
    {
        var unknown = new InstallationEvidence("recognized-game-data", "unknown", "unverified", indexPartial);
        int marker = path.IndexOf("\\steamapps\\", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return Epic(path, unknown);
        string library = path[..(marker + 11)];
        try
        {
            foreach (string manifest in Directory.EnumerateFiles(library, "appmanifest_*.acf"))
            {
                string text = File.ReadAllText(manifest);
                string Value(string key) => Regex.Match(text, "\"" + key + "\"\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase).Groups[1].Value;
                string folder = Value("installdir");
                if (folder.Length == 0) continue;
                string root = Path.GetFullPath(Path.Combine(library, "common", folder));
                if (!AgentPaths.Within(root, Path.Combine(library, "common"))
                    || !AgentPaths.Within(path, root) && !AgentPaths.Within(root, path)) continue;
                long? Number(string key) => long.TryParse(Value(key), NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value : null;
                long? downloaded = Number("BytesDownloaded"), total = Number("BytesToDownload");
                long? staged = Number("BytesStaged"), stageTotal = Number("BytesToStage");
                string state = downloaded < total || staged < stageTotal ? "download-incomplete" : "launcher-recorded";
                string appId = Path.GetFileNameWithoutExtension(manifest)["appmanifest_".Length..];
                if (state == "launcher-recorded" && Directory.Exists(Path.Combine(library, "downloading", appId)))
                    state = "pending-download-data";
                return new("steam-manifest", state, "unverified", indexPartial, manifest, Value("StateFlags"), downloaded, total, staged, stageTotal);
            }
            return unknown with { LauncherState = "manifest-not-found" };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { return unknown with { LauncherState = "manifest-unavailable" }; }
    }

    static InstallationEvidence Epic(string path, InstallationEvidence unknown)
    {
        string manifests = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        try
        {
            if (!Directory.Exists(manifests)) return unknown;
            foreach (string manifest in Directory.EnumerateFiles(manifests, "*.item"))
            {
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(manifest));
                    var entry = json.RootElement;
                    if (!entry.TryGetProperty("InstallLocation", out var location) || location.GetString() is not { } root
                        || !Path.IsPathFullyQualified(root) || !AgentPaths.Within(path, root)) continue;
                    bool incomplete = entry.TryGetProperty("bIsIncompleteInstall", out var flag) && flag.ValueKind == JsonValueKind.True;
                    return unknown with { Recognition = "epic-manifest", Manifest = manifest,
                        LauncherState = incomplete ? "launcher-incomplete" : "launcher-recorded" };
                }
                catch (JsonException) { }
            }
            return unknown;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { return unknown with { LauncherState = "manifest-unavailable" }; }
    }
}
