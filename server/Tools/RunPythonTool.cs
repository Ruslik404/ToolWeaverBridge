using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Text.Encodings.Web;

namespace ToolWeaver.Tools;

public class RunPythonTool : ITool
{
    public string Name => "RUN_PYTHON";
    public string Description => "Выполняет переданный Python-код, создавая временный файл, запуская его и возвращая stdout/stderr.";
    public object Parameters => new { code = "string", timeout = 30 };
    public bool RequiresConfirmation => true;

    public async Task<string> ExecuteAsync(string args)
    {
        try
        {
            using var doc = JsonDocument.Parse(args);
            string code = doc.RootElement.GetProperty("code").GetString();
            int timeout = doc.RootElement.TryGetProperty("timeout", out var t) ? t.GetInt32() : 30;

            string tempFile = Path.Combine(Path.GetTempPath(), $"tw_py_{Guid.NewGuid():N}.py");
            await File.WriteAllTextAsync(tempFile, code);

            var psi = new ProcessStartInfo
            {
                FileName = "python3",
                Arguments = tempFile,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(timeout));
            var exitTask = process.WaitForExitAsync();

            if (await Task.WhenAny(exitTask, timeoutTask) == timeoutTask)
            {
                process.Kill();
                return JsonSerializer.Serialize(new { error = "Timeout" });
            }

            string stdout = await process.StandardOutput.ReadToEndAsync();
            string stderr = await process.StandardError.ReadToEndAsync();

            if (File.Exists(tempFile)) File.Delete(tempFile);

            return JsonSerializer.Serialize(
                new { stdout = stdout.Trim(), stderr = stderr.Trim(), exitCode = process.ExitCode },
                new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = ex.Message });
        }
    }
}