using System.Diagnostics;
using System.Text.Json;

namespace ToolWeaver.Tools;

public class RunFishTool : ITool
{
    public string Name => "RUN_FISH";
    public string Description => "Запускает команду или скрипт через fish -c и возвращает вывод терминала.";
    public object Parameters => new { command = "string" };
    public bool RequiresConfirmation => true;

    public async Task<string> ExecuteAsync(string args)
    {
        try
        {
            using var doc = JsonDocument.Parse(args);
            if (!doc.RootElement.TryGetProperty("command", out var cmdProp) || string.IsNullOrWhiteSpace(cmdProp.GetString()))
                return "Ошибка: параметр 'command' не указан.";

            string command = cmdProp.GetString()!;

            var psi = new ProcessStartInfo
            {
                FileName = "fish",
                ArgumentList = { "-c", command },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process == null)
                return "Ошибка: не удалось запустить процесс fish.";

            string output = await process.StandardOutput.ReadToEndAsync();
            string error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            if (!string.IsNullOrWhiteSpace(error))
                return $"Вывод:\n{output}\nОшибки:\n{error}".Trim();

            return string.IsNullOrWhiteSpace(output)
                ? "Команда выполнена успешно (нет вывода)."
                : output.Trim();
        }
        catch (Exception ex)
        {
            return $"Ошибка выполнения: {ex.Message}";
        }
    }
}
