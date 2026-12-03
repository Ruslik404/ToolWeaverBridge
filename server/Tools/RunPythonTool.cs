using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ToolWeaver.Tools;

public class RunPythonTool : ITool
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string Name => "RUN_PYTHON";
    public string Description => "Выполняет переданный Python-код в рабочей директории и возвращает stdout/stderr.";
    public object Parameters => new { code = "string", timeout = 30 };
    public bool RequiresConfirmation => true;

    public async Task<string> ExecuteAsync(string args)
    {
        try
        {
            using var doc = JsonDocument.Parse(args);
            string code = doc.RootElement.GetProperty("code").GetString() ?? string.Empty;
            int timeout = doc.RootElement.TryGetProperty("timeout", out var t) ? t.GetInt32() : 30;

            string workDir = BridgeConfig.Current.WorkingDirectory;
            Directory.CreateDirectory(workDir);

            string tempFile = Path.Combine(Path.GetTempPath(), $"tw_py_{Guid.NewGuid():N}.py");
            await File.WriteAllTextAsync(tempFile, code);

            var psi = new ProcessStartInfo
            {
                FileName = "python3",
                WorkingDirectory = workDir,
                ArgumentList = { tempFile },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process == null)
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
                return JsonSerializer.Serialize(new { error = "Не удалось запустить python3" }, _jsonOptions);
            }

            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(timeout));
            var exitTask = process.WaitForExitAsync();

            if (await Task.WhenAny(exitTask, timeoutTask) == timeoutTask)
            {
                process.Kill();
                if (File.Exists(tempFile)) File.Delete(tempFile);
                return JsonSerializer.Serialize(new { error = "Timeout" }, _jsonOptions);
            }

            string stdout = await process.StandardOutput.ReadToEndAsync();
            string stderr = await process.StandardError.ReadToEndAsync();

            if (File.Exists(tempFile)) File.Delete(tempFile);

            return JsonSerializer.Serialize(
                new { stdout = stdout.Trim(), stderr = stderr.Trim(), exitCode = process.ExitCode },
                _jsonOptions
            );
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = ex.Message }, _jsonOptions);
        }
    }
}
