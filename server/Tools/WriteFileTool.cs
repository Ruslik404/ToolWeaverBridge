using System.Text.Json;

namespace ToolWeaver.Tools;

public class WriteFileTool : ITool
{
    private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    public string Name => "WRITE_FILE";
    public string Description => "Создаёт или перезаписывает файл (автоматически создаёт нужные папки).";
    public object Parameters => new { filename = "string", content = "string (или передай через блок <code>...</code> после JSON)" };
    public bool RequiresConfirmation => true;

    public async Task<string> ExecuteAsync(string args)
    {
        try
        {
            var data = JsonSerializer.Deserialize<WriteFileData>(args, _jsonOptions);
            if (data == null || string.IsNullOrWhiteSpace(data.FileName))
                return "Ошибка: Неверный формат JSON или пустое имя файла.";

            var check = BridgeConfig.ResolveSafePath(data.FileName);
            if (!check.Allowed)
                return $"Ошибка: {check.Error}";

            string? directory = Path.GetDirectoryName(check.ResolvedPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            await File.WriteAllTextAsync(check.ResolvedPath, data.Content);
            return $"Успех: Файл '{data.FileName}' записан.";
        }
        catch (JsonException) { return "Ошибка формата: ожидался JSON с полями 'filename' и 'content'."; }
        catch (Exception ex) { return $"Ошибка: {ex.Message}"; }
    }
}

public class WriteFileData
{
    public string FileName { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
}
