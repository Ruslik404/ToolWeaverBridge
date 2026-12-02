using System.Text.Json;
using System.Text.RegularExpressions;

namespace ToolWeaver.Tools;

public class EditFileTool : ITool
{
    private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    public string Name => "EDIT_FILE";
    public string Description => "Редактирует файл, заменяя старый текст на новый. " +
                                 "Передайте occurrenceNumber: 0 (заменить все) или 1, 2, 3... (заменить конкретное вхождение).";
    public object Parameters => new { filename = "string", oldText = "string", newText = "string", occurrenceNumber = "number" };
    public bool RequiresConfirmation => true;

    public async Task<string> ExecuteAsync(string args)
    {
        try
        {
            var data = JsonSerializer.Deserialize<EditFileData>(args, _jsonOptions);
            if (data == null || string.IsNullOrWhiteSpace(data.FileName) || string.IsNullOrEmpty(data.OldText))
                return "Ошибка: Неверные аргументы.";

            var check = BridgeConfig.ResolveSafePath(data.FileName);
            if (!check.Allowed)
                return $"Ошибка: {check.Error}";

            if (!File.Exists(check.ResolvedPath))
                return $"Ошибка: Файл '{data.FileName}' не найден.";

            string content = await File.ReadAllTextAsync(check.ResolvedPath);
            string pattern = Regex.Escape(data.OldText);
            int matchCount = 0;
            bool isReplaced = false;

            string newContent = Regex.Replace(content, pattern, m =>
            {
                matchCount++;
                if (data.OccurrenceNumber <= 0 || matchCount == data.OccurrenceNumber)
                {
                    isReplaced = true;
                    return data.NewText;
                }
                return m.Value;
            });

            if (!isReplaced)
                return $"Ошибка: Текст не найден. Всего совпадений в файле: {matchCount}.";

            await File.WriteAllTextAsync(check.ResolvedPath, newContent);
            return "Успех: Файл обновлён.";
        }
        catch (Exception ex) { return $"Ошибка: {ex.Message}"; }
    }
}

public class EditFileData
{
    public string FileName { get; set; } = string.Empty;
    public string OldText { get; set; } = string.Empty;
    public string NewText { get; set; } = string.Empty;
    public int OccurrenceNumber { get; set; } = 1;
}
