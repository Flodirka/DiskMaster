using System.Text.Json;

namespace DiskMaster;

record ProjectEntry(string Source, string Path, bool Directory);
record StorageProject(string Id, string Name, ProjectEntry[] Entries);

sealed class ProjectLibrary(string dataDirectory)
{
    public StorageProject[] Read() => Read<StorageProject>("projects");
    public ProjectEntry[] CleanupMarks() => Read<ProjectEntry>("cleanup");
    public AiFolderRule[] AiFolders() => Read<AiFolderRule>("ai-folders");

    public void SetAiFolder(string path, string category) => Change<AiFolderRule>("ai-folders", items =>
    {
        var remaining = items.Where(item => !item.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        return category.Length == 0 ? remaining.ToArray() : [.. remaining, new(path, category)];
    });

    T[] Read<T>(string name)
    {
        try { return JsonSerializer.Deserialize<T[]>(File.ReadAllText(Path.Combine(dataDirectory, name + ".json"))) ?? []; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return []; }
    }

    public StorageProject Create(string name)
    {
        var project = new StorageProject(Guid.NewGuid().ToString("N"), Name(name), []);
        Change(items => [.. items, project]);
        return project;
    }

    public void Rename(string id, string name) => Update(id, project => project with { Name = Name(name) });

    public void Remove(string id) => Change(items => items.Where(project => project.Id != id).ToArray());

    public void Add(string id, ProjectEntry[] entries) => Update(id, project =>
        project with { Entries = project.Entries.Concat(entries).DistinctBy(Key).ToArray() });

    public void RemoveEntry(string id, ProjectEntry entry) => Update(id, project =>
        project with { Entries = project.Entries.Where(item => Key(item) != Key(entry)).ToArray() });

    public void SetCleanupMark(ProjectEntry entry, bool marked) => Change<ProjectEntry>("cleanup", items =>
        marked ? items.Append(entry).DistinctBy(Key).ToArray() : items.Where(item => Key(item) != Key(entry)).ToArray());

    public bool ReferencesFile(string path) =>
        Read().Any(project => project.Entries.Any(entry => IsFile(entry, path)));

    public void RecordMove(string oldPath, string newPath, string targetSource)
    {
        var target = new ProjectEntry(targetSource, newPath, false);
        if (ReferencesFile(oldPath))
            Change(items => items.Select(project => project with { Entries = UpdatePaths(project.Entries) }).ToArray());
        if (CleanupMarks().Any(entry => IsFile(entry, oldPath)))
            Change<ProjectEntry>("cleanup", UpdatePaths);

        ProjectEntry[] UpdatePaths(ProjectEntry[] entries) => entries
            .Select(entry => IsFile(entry, oldPath) ? target : entry)
            .DistinctBy(Key).ToArray();
    }

    static bool IsFile(ProjectEntry entry, string path) =>
        !entry.Directory && !entry.Source.StartsWith("rclone:", StringComparison.Ordinal)
        && entry.Path.Equals(path, StringComparison.OrdinalIgnoreCase);

    static (string, string) Key(ProjectEntry entry) => (entry.Source, entry.Source.StartsWith("rclone:", StringComparison.Ordinal)
        ? entry.Path : entry.Path.ToUpperInvariant());

    static string Name(string input)
    {
        string name = input.Trim();
        if (name.Length == 0 || name.Length > 80) throw new IOException("Введите имя проекта длиной до 80 символов.");
        return name;
    }

    void Update(string id, Func<StorageProject, StorageProject> update) => Change(items =>
    {
        int index = Array.FindIndex(items, project => project.Id == id);
        if (index < 0)
            throw new IOException("Проект не найден.");
        items[index] = update(items[index]);
        return items;
    });

    void Change(Func<StorageProject[], StorageProject[]> update)
        => Change("projects", update);

    void Change<T>(string name, Func<T[], T[]> update)
    {
        Directory.CreateDirectory(dataDirectory);
        using var lease = new FileStream(Path.Combine(dataDirectory, name + ".lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var changed = update(Read<T>(name));
        string temporary = Path.Combine(dataDirectory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(changed));
            File.Move(temporary, Path.Combine(dataDirectory, name + ".json"), overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
