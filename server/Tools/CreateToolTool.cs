using System.Diagnostics;
using System.Text.Json;

namespace ToolWeaver.Tools;

public class CreateToolTool : ITool
{
    private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    public string Name => "CREATE_NEW_TOOL";
    public string Description => "Создать новый инструмент (C# класс) и проверить его компиляцию.";
    public object Parameters => new { className = "string", code = "string (лучше передать через блок <code>...</code> после JSON)" };
    public bool RequiresConfirmation => true;

    public async Task<string> ExecuteAsync(string args)
    {
        try
        {
            var data = JsonSerializer.Deserialize<CreateToolData>(args, _jsonOptions);
            if (data == null || string.IsNullOrWhiteSpace(data.ClassName) || string.IsNullOrWhiteSpace(data.Code))
                return "Ошибка: Имя класса и код не могут быть пустыми.";

            string fileName = data.ClassName.EndsWith(".cs") ? data.ClassName : $"{data.ClassName}.cs";
            string toolsFolder = Path.Combine(Directory.GetCurrentDirectory(), "Tools");
            if (!Directory.Exists(toolsFolder))
                return "Ошибка: Папка 'Tools' не найдена.";

            string filePath = Path.Combine(toolsFolder, fileName);
            if (File.Exists(filePath))
                return $"Ошибка: Файл {fileName} уже существует в папке Tools.";

            await File.WriteAllTextAsync(filePath, data.Code);

            // Проверяем компиляцию, чтобы не сломать сервер
            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = "build --no-restore",
                WorkingDirectory = Directory.GetCurrentDirectory(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            using var proc = Process.Start(psi);
            if (proc != null)
            {
                string stdout = await proc.StandardOutput.ReadToEndAsync();
                string stderr = await proc.StandardError.ReadToEndAsync();
                await proc.WaitForExitAsync();

                if (proc.ExitCode != 0)
                {
                    File.Delete(filePath); // Удаляем битый файл
                    return $"Ошибка компиляции C# (файл удалён, исправь код и повтори):\n{stdout}\n{stderr}".Trim();
                }
            }

            return $"Успех! Новый инструмент '{data.ClassName}' создан и скомпилирован. Перезапусти сервис (systemctl --user restart toolweaver.service), чтобы он появился в списке.";
        }
        catch (JsonException) { return "Ошибка формата: ожидался JSON с полями 'className' и 'code'."; }
        catch (Exception ex) { return $"Ошибка при создании инструмента: {ex.Message}"; }
    }
}

public class CreateToolData
{
    public string ClassName { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
}
