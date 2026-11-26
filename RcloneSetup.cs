using System.Text.Json;
using System.Text.RegularExpressions;

namespace DiskMaster;

record SetupChoice(string Value, string Label);
record SetupQuestion(string Name, string Prompt, string? Default, List<SetupChoice> Choices, bool Required, bool Exclusive);

sealed partial class RcloneSource
{
    static string ManagedConfigs => Path.Combine(AgentWorkspace.DefaultDirectory, "connections");

    public sealed class Setup(RcloneSource source, string name, string provider, string draft, string destination) : IDisposable
    {
        string? state;
        SetupQuestion? question;
        bool completed;
        string[] Defaults => provider switch
        {
            "drive" => ["scope=drive.readonly"],
            "onedrive" => ["access_scopes=Files.Read Files.Read.All User.Read offline_access", "disable_site_permission=true"],
            _ => []
        };

        public async Task<SetupQuestion?> AdvanceAsync(string? answer, CancellationToken token)
        {
            string[] args;
            if (state != null)
                args = ["config", "update", name, .. Defaults, "--continue", "--state", state, "--result", Validate(answer)];
            else
                args = ["config", "create", name, provider, .. Defaults, "--non-interactive"];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            string output = await source.ReadAsync(args, timeout.Token, draft);
            using var document = JsonDocument.Parse(output);
            var response = document.RootElement;
            state = Text(response, "State");
            if (string.IsNullOrEmpty(state))
            {
                if (!string.IsNullOrEmpty(Text(response, "Error")))
                    throw new IOException("Не удалось завершить подключение. Попробуйте подключить хранилище снова.");
                token.ThrowIfCancellationRequested();
                File.Move(draft, destination);
                completed = true;
                return null;
            }
            var option = response.GetProperty("Option");
            string optionName = Text(option, "Name") ?? "";
            if (IsTrue(option, "IsPassword") || optionName.Contains("token", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Этот способ входа недоступен. Повторите вход в браузере или выберите другое хранилище.");
            if (optionName == "config_is_local")
                return question = new(optionName, "Войдите в аккаунт в браузере.", "true", [new("true", "Войти в браузере")], true, true);
            if (optionName == "config_shared_client_id")
            {
                // Общий OAuth-клиент rclone — единственный поддерживаемый способ входа.
                // Продолжаем автоматически, чтобы не спрашивать пользователя о клиентских ключах.
                state = Text(response, "State");
                question = new(optionName, "Продолжаем с общим доступом к Google Диску.", "true", [new("true", "Да")], true, true);
                return await AdvanceAsync("true", token);
            }
            string? initial = Text(option, "Default");
            var choices = new List<SetupChoice>();
            if (option.TryGetProperty("Examples", out var examples) && examples.ValueKind == JsonValueKind.Array)
                foreach (var item in examples.EnumerateArray())
                    if (Text(item, "Value") is string value)
                    {
                        string label = value switch { "true" => "Да", "false" => "Нет", _ => Text(item, "Help") ?? value };
                        choices.Add(new(value, label));
                    }
            string prompt = optionName switch
            {
                "config_team_drive" => "Подключить общий диск Google Workspace?",
                "config_type" => "Какой диск OneDrive подключить?",
                _ => Text(option, "Help") ?? optionName
            };
            prompt = Brand(prompt);
            return question = new(optionName, prompt, initial, choices, IsTrue(option, "Required"), IsTrue(option, "Exclusive"));
        }

        string Validate(string? answer)
        {
            if (question == null || answer == null || answer.Length > 1000 || (question.Required && answer.Length == 0)
                || (question.Exclusive && question.Choices.Count > 0 && question.Choices.All(choice => choice.Value != answer)))
                throw new IOException("Выберите допустимый вариант подключения.");
            return answer;
        }

        public void Dispose()
        {
            if (completed) return;
            try { File.Delete(draft); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public Setup StartSetup(string name, string provider, CancellationToken token)
    {
        var selected = Providers(token).FirstOrDefault(item => item.Name == provider);
        if (selected is null || !selected.Guided)
            throw new IOException("Мастер подключения поддерживает только провайдеры с входом через браузер. Выберите другой сервис.");
        if (!Regex.IsMatch(name, @"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,39}\z"))
            throw new IOException("Введите имя из 1–40 латинских букв, цифр, дефисов или знаков подчёркивания. Начните с буквы или цифры.");
        if (List(token).Any(item => item.Name.Equals(name + ":", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Подключение с таким именем уже есть.");
        string directory = configPath == null ? ManagedConfigs : Path.GetDirectoryName(configPath)!;
        Directory.CreateDirectory(directory);
        return new(this, name, provider, Path.Combine(directory, Guid.NewGuid() + ".tmp"),
            Path.Combine(directory, "remote-" + name + ".conf"));
    }

    static string Brand(string text) => Regex.Replace(text, "rclone", "DiskMaster", RegexOptions.IgnoreCase);

    static bool IsTrue(JsonElement item, string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
    static string? Text(JsonElement item, string key)
        => item.TryGetProperty(key, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        } : null;
}
