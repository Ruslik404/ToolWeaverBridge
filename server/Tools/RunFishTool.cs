using System.Diagnostics;
using System.Text.Json;

namespace ToolWeaver.Tools;

public class RunFishTool : ITool
{
    public string Name => "RUN_FISH";
    public string Description => "Выполнить команду в оболочке fish внутри рабочей директории.";
    public object Parameters => new { command = "string" };
    public bool RequiresConfirmation => true;

    // Стоп-лист критически опасных паттернов (блокируется всегда, даже в авто-режиме)
    private static readonly string[] BlockedPatterns =
    {
        "rm -rf /",
        "rm -rf ~",
        "rm -rf *",
        "rm -fr /",
        "rm -fr ~",
        "mkfs",
        "dd if=",
        ":(){ :|:& };:",
        "chmod -r 777 /",
        "shutdown",
        "reboot",
        "poweroff",
        "systemctl stop",
        "systemctl disable",
        "passwd",
        "visudo",
        "/etc/",
        "~/.ssh",
        ".ssh/"
    };

    public async Task<string> ExecuteAsync(string args)
    {
        try
        {
            using var doc = JsonDocument.Parse(args);
            string command = doc.RootElement.GetProperty("command").GetString()?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(command))
                return "Ошибка: Команда не может быть пустой.";

            string lowerCmd = command.ToLowerInvariant();
            foreach (var blocked in BlockedPatterns)
            {
                if (lowerCmd.Contains(blocked))
                    return $"[BLOCKED] Выполнение заблокировано политикой безопасности (обнаружен запрещённый паттерн '{blocked}').";
            }

            string workDir = BridgeConfig.Current.WorkingDirectory;
            Directory.CreateDirectory(workDir);

            var psi = new ProcessStartInfo
            {
                FileName = "fish",
                WorkingDirectory = workDir,
                ArgumentList = { "-c", command },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            using var process = Process.Start(psi);
            if (process == null)
                return "Ошибка: Не удалось запустить fish.";

            string stdout = await process.StandardOutput.ReadToEndAsync();
            string stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            var result = stdout.Trim();
            if (!string.IsNullOrWhiteSpace(stderr))
                result += $"\n\nОшибки:\n{stderr.Trim()}";

            return string.IsNullOrWhiteSpace(result)
                ? $"Команда выполнена успешно (код {process.ExitCode})."
                : result;
        }
        catch (JsonException) { return "Ошибка формата: ожидался JSON с полем 'command'."; }
        catch (Exception ex) { return $"Ошибка выполнения fish: {ex.Message}"; }
    }
}
