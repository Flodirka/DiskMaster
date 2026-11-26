namespace DiskMaster;

record AiFolderRule(string Path, string Category);
record AiStorageGroup(string Category, string? Owner, string Path, bool Directory, string? Name = null, string? Key = null, bool Managed = false);
record AiToolTotal(string Source, string Name, long Allocated, bool AllocationUnknown);

sealed class AiStorage(AiFolderRule[] rules)
{
    public const string Agents = "ai-agents";
    public const string Models = "ai-models";

    readonly AiFolderRule[] custom = rules.OrderByDescending(rule => rule.Path.Length).ToArray();
    static readonly (string Path, string Category, string Owner, int Depth, bool File)[] Known = BuildRoots();
    static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public static bool IsCategory(string category) => category is Agents or Models;

    static (string, string, string, int, bool)[] BuildRoots()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string hfHome = Environment.GetEnvironmentVariable("HF_HOME") ?? Path.Combine(profile, ".cache", "huggingface");
        var roots = new (string? Path, string Category, string Owner, int Depth, bool File)[]
        {
            (Environment.GetEnvironmentVariable("CODEX_HOME"), Agents, "Codex", 0, false),
            (Path.Combine(profile, ".codex"), Agents, "Codex", 0, false),
            (Path.Combine(local, "Programs", "OpenAI", "Codex"), Agents, "Codex", 0, false),
            (Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"), Agents, "Claude Code", 0, false),
            (Path.Combine(profile, ".claude"), Agents, "Claude Code", 0, false),
            (Path.Combine(profile, ".claude.json"), Agents, "Claude Code", 0, true),
            (Path.Combine(profile, ".local", "share", "claude"), Agents, "Claude Code", 0, false),
            (Path.Combine(profile, ".local", "bin", "claude.exe"), Agents, "Claude Code", 0, true),
            (Environment.GetEnvironmentVariable("OLLAMA_MODELS"), Models, "Ollama", 0, false),
            (Path.Combine(profile, ".ollama", "models"), Models, "Ollama", 0, false),
            (Path.Combine(profile, ".lmstudio", "models"), Models, "LM Studio", 2, false),
            (Path.Combine(profile, ".lmstudio"), "apps", "LM Studio", 0, false),
            (Path.Combine(local, "Programs", "LM Studio"), "apps", "LM Studio", 0, false),
            (Path.Combine(profile, "AppData", "Local", "Programs", "LM Studio"), "apps", "LM Studio", 0, false),
            (Environment.GetEnvironmentVariable("HF_HUB_CACHE"), Models, "Hugging Face", 1, false),
            (Path.Combine(hfHome, "hub"), Models, "Hugging Face", 1, false),
        };
        return roots.Where(root => root.Path is not null && Path.IsPathFullyQualified(root.Path))
            .Select(root => (Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Path!)), root.Category, root.Owner, root.Depth, root.File))
            .Where(root => root.Item1 != Path.GetPathRoot(root.Item1))
            .OrderByDescending(root => root.Item1.Length).ToArray();
    }

    public AiStorageGroup? Match(string path)
    {
        if (Windows.Length > 0 && Inside(path, Windows)) return null;
        foreach (var rule in custom)
            if (Inside(path, rule.Path)) return new(rule.Category, "Custom folder", rule.Path, true);

        int hub = path.IndexOf("\\hub\\models--", StringComparison.OrdinalIgnoreCase);
        if (hub >= 0)
        {
            int end = path.IndexOf('\\', hub + 5);
            if (end > hub)
            {
                string root = path[..end];
                string name = Path.GetFileName(root)["models--".Length..].Replace("--", "/");
                return new(Models, "Hugging Face", root, true, name, Managed: true);
            }
        }

        foreach (var (root, category, owner, depth, file) in Known)
        {
            if (file)
            {
                if (path.Equals(root, StringComparison.OrdinalIgnoreCase))
                    return new(category, owner, path, false, owner, "tool:" + owner, true);
                continue;
            }
            if (!Inside(path, root)) continue;
            if (depth == 0) return new(category, owner, root, true, owner, "tool:" + owner, true);
            int end = root.Length;
            for (int level = 0; level < depth && end >= 0; level++) end = path.IndexOf('\\', end + 1);
            if (end < 0)
            {
                if (owner == "LM Studio" && Path.GetExtension(path).Equals(".gguf", StringComparison.OrdinalIgnoreCase))
                    return new(category, owner, path, false, Path.GetFileNameWithoutExtension(path), Managed: true);
                continue;
            }
            if (owner == "Hugging Face")
            {
                var repository = path.AsSpan(root.Length + 1, end - root.Length - 1);
                if (repository.Equals("blobs", StringComparison.OrdinalIgnoreCase) && ModelBlob(path))
                    return new(category, owner, path[..end], true);
                if (!repository.StartsWith("models--", StringComparison.OrdinalIgnoreCase)) continue;
            }
            return new(category, owner, path[..end], true, Managed: true);
        }

        foreach (var (part, owner) in ProjectRoots)
        {
            int offset = path.IndexOf(part, StringComparison.OrdinalIgnoreCase);
            if (offset >= 0) return new(Agents, owner, path[..(offset + part.Length - 1)], true, owner, "tool:" + owner, true);
        }
        int runtime = path.IndexOf("\\runtime\\models\\", StringComparison.OrdinalIgnoreCase);
        if (runtime > 0)
        {
            string project = Path.GetFileName(path[..runtime]);
            return new(Models, project, path[..(runtime + "\\runtime\\models".Length)], true, project + " models", Managed: true);
        }
        const string nemo = "\\NeMoSpeech\\models\\";
        int speech = path.IndexOf(nemo, StringComparison.OrdinalIgnoreCase);
        if (speech >= 0)
        {
            int publisher = path.IndexOf('\\', speech + nemo.Length);
            int model = publisher < 0 ? -1 : path.IndexOf('\\', publisher + 1);
            if (model > publisher)
                return new(Models, "NeMoSpeech", path[..model], true, path[(publisher + 1)..model], Managed: true);
        }
        if (!path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) return null;
        string filename = Path.GetFileNameWithoutExtension(path);
        if (filename.StartsWith("ggml-vocab-", StringComparison.OrdinalIgnoreCase)
            || filename.Equals("mmproj", StringComparison.OrdinalIgnoreCase)
            || filename.StartsWith("mmproj-", StringComparison.OrdinalIgnoreCase)
            || filename.StartsWith("tokenizer-", StringComparison.OrdinalIgnoreCase)) return null;
        return new(Models, null, path, false, filename, Managed: true);
    }

    static readonly (string Part, string Owner)[] ProjectRoots =
    [
        (@"\.claude\skills\", "Claude Code"),
        (@"\.claude\plugins\", "Claude Code"),
        (@"\.agents\skills\", "Shared project skills")
    ];

    static bool Inside(string path, string root) => path.Length > root.Length && path[root.Length] == '\\'
        && path.StartsWith(root, StringComparison.OrdinalIgnoreCase);

    static bool ModelBlob(string path)
    {
        string name = Path.GetFileName(path);
        if (name.Length != 64 || !name.All(char.IsAsciiHexDigit)) return false;
        try
        {
            var manifest = new FileInfo(path + ".refs");
            return (manifest.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) == 0
                && File.ReadLines(manifest.FullName).Any(line => line.StartsWith("models--", StringComparison.Ordinal));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
