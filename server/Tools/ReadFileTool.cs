using System.Text.Json;

namespace ToolWeaver.Tools;

public class ReadFileTool : ITool
{
    public string Name => "READ_FILE";
    public string Description => "Прочитать содержимое файла.";
    public object Parameters => new { path = "string" };
    public bool RequiresConfirmation => false;

    public async Task<string> ExecuteAsync(string args)
    {
        try
        {
            using var doc = JsonDocument.Parse(args);
            string fileName = doc.RootElement.GetProperty("path").GetString()?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(fileName))
                return "Ошибка: Путь к файлу не указан.";

            var check = BridgeConfig.ResolveSafePath(fileName);
            if (!check.Allowed)
                return $"Ошибка: {check.Error}";

            if (!File.Exists(check.ResolvedPath))
                return $"Ошибка: Файл '{fileName}' не найден.";

            return await File.ReadAllTextAsync(check.ResolvedPath);
        }
        catch (JsonException) { return "Ошибка формата: ожидался JSON с полем 'path'."; }
        catch (Exception ex) { return $"Ошибка: {ex.Message}"; }
    }
}
