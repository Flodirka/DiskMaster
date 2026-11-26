using System.Text.Json;

namespace DiskMaster;

sealed partial class WebForm
{
    readonly ProjectLibrary projects = new(AppData);

    void ShowProjects(string? selected = null, string? action = null) =>
        Send(new { type = "projects", items = projects.Read(), selected, action });

    void ShowCleanupMarks() => Send(new { type = "cleanupMarks", items = projects.CleanupMarks() });

    void ShowAiFolders() => Send(new { type = "aiFolders", items = projects.AiFolders() });

    void ChangeAiFolder(JsonElement message)
    {
        string sourceId = message.GetProperty("source").GetString() ?? "";
        string path = AgentPaths.NormalizeFolder(message.GetProperty("path").GetString() ?? "");
        string category = message.GetProperty("category").GetString() ?? "";
        var root = catalog.FindSource(sourceId);
        if ((category.Length != 0 && !AiStorage.IsCategory(category)) || root is not { Cloud: false }
            || !AgentPaths.Within(path, root.Value.Name) || path.Equals(Path.TrimEndingDirectorySeparator(root.Value.Name), StringComparison.OrdinalIgnoreCase))
            throw new IOException(Ui("Choose a folder in an indexed local drive.", "Выберите папку на проиндексированном диске."));
        if (category.Length != 0 && !Directory.Exists(path))
            throw new IOException(Ui("The folder is unavailable.", "Папка недоступна."));
        projects.SetAiFolder(path, category);
        ShowAiFolders();
        Send(new { type = "workspaceNotice", text = Ui("Scan this drive to apply the AI folder rule.", "Просканируйте диск, чтобы применить правило ИИ.") });
    }

    void ChangeCleanupMark(JsonElement message)
    {
        var entry = message.GetProperty("entry").Deserialize<ProjectEntry>(Json) ?? throw new IOException(Ui("Path not found.", "Путь не найден."));
        bool marked = message.GetProperty("marked").GetBoolean();
        if (marked)
        {
            var root = catalog.FindSource(entry.Source);
            if (root is not { Cloud: false } || !AgentPaths.Within(entry.Path, root.Value.Name)
                || entry.Path.Equals(root.Value.Name, StringComparison.OrdinalIgnoreCase)
                || entry.Path.Split('\\').Any(part => part is "." or ".."))
                throw new IOException(Ui("Choose a file or folder on an indexed drive.", "Выберите файл или папку на проиндексированном диске."));
        }
        projects.SetCleanupMark(entry, marked);
        ShowCleanupMarks();
    }

    async Task ReceiveProjectAsync(string kind, JsonElement message)
    {
        await WorkspaceAsync(Ui("Updating projects…", "Обновляем проекты…"), token =>
        {
            string id = message.TryGetProperty("id", out var value) ? value.GetString() ?? "" : "";
            switch (kind)
            {
                case "projectCreate":
                    id = projects.Create(message.GetProperty("name").GetString() ?? "").Id;
                    break;
                case "projectRename":
                    projects.Rename(id, message.GetProperty("name").GetString() ?? "");
                    break;
                case "projectDelete":
                    var project = projects.Read().FirstOrDefault(item => item.Id == id);
                    if (project != null && MessageBox.Show(this, Ui($"Delete the project \"{project.Name}\"? Its files will stay in their current locations.",
                        $"Удалить проект «{project.Name}»? Файлы останутся на своих местах."),
                        Ui("Delete project", "Удаление проекта"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                    {
                        projects.Remove(id);
                        id = "";
                    }
                    break;
                case "projectAddFiles":
                    var ids = message.GetProperty("files").EnumerateArray().Take(100).Select(item => item.GetInt64()).Distinct();
                    var entries = ids.Select(catalog.Get).OfType<CatalogFile>()
                        .Select(file => new ProjectEntry(file.StorageId, file.Path, false)).ToArray();
                    if (entries.Length == 0) throw new IOException(Ui("Refresh the list and select files.", "Обновите список и выберите файлы."));
                    projects.Add(id, entries);
                    Send(new { type = "workspaceNotice", text = Ui($"Files added to project: {entries.Length}.", $"Добавлено в проект: {entries.Length}.") });
                    break;
                case "projectAddFolder":
                    string source = message.GetProperty("source").GetString() ?? "";
                    string path = message.GetProperty("path").GetString() ?? "";
                    var root = catalog.FindSource(source);
                    if (root == null || !path.StartsWith(root.Value.Name, root.Value.Cloud ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
                        || !(path == root.Value.Name || path.EndsWith(root.Value.Cloud ? '/' : '\\'))
                        || path.Split(['\\', '/']).Any(part => part is "." or ".."))
                        throw new IOException(Ui("Choose a folder in an indexed source.", "Выберите папку проиндексированного хранилища."));
                    projects.Add(id, [new(source, path, true)]);
                    Send(new { type = "workspaceNotice", text = Ui("Added the folder to the project.", "Папка добавлена в проект.") });
                    break;
                case "projectRemoveEntry":
                    var entry = message.GetProperty("entry").Deserialize<ProjectEntry>(Json) ?? throw new IOException(Ui("Entry not found.", "Запись не найдена."));
                    projects.RemoveEntry(id, entry);
                    break;
            }
            ShowProjects(id, kind);
            return Task.CompletedTask;
        });
    }
}
