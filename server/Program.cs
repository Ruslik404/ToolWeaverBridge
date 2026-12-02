using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using ToolWeaver;
using ToolWeaver.Tools;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.AllowAnyOrigin()
              .AllowAnyHeader()
              .AllowAnyMethod());
});

var app = builder.Build();
app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();

// 1. Автозагрузка всех инструментов ITool из папки Tools
var allTools = Assembly.GetExecutingAssembly()
    .GetTypes()
    .Where(t => typeof(ITool).IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract)
    .Select(t => (ITool)Activator.CreateInstance(t)!)
    .OrderBy(t => t.Name)
    .ToList();

var recentLogs = new ConcurrentQueue<LogEntry>();

void AddLog(string level, string toolName, string message, long? elapsedMs = null)
{
    recentLogs.Enqueue(new LogEntry(DateTime.Now.ToString("HH:mm:ss"), level, toolName, message, elapsedMs));
    while (recentLogs.Count > 40) recentLogs.TryDequeue(out _);
}

Console.ForegroundColor = ConsoleColor.Green;
Console.WriteLine($"[ToolWeaverBridge] Загружено инструментов: {allTools.Count}");
Console.ResetColor();

// 2. Динамическая генерация системного промпта (учитывает включённые инструменты и рабочую папку)
app.MapGet("/prompt", () =>
{
    var settings = BridgeConfig.Current;
    var activeTools = allTools.Where(t => !settings.DisabledTools.Contains(t.Name)).ToList();

    var toolsForAi = activeTools.Select(t => new
    {
        name = t.Name,
        description = t.Description,
        parameters = t.Parameters
    });
    string toolsJson = JsonSerializer.Serialize(toolsForAi, new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    string promptPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Prompts", "default.md");
    string basePrompt = File.Exists(promptPath) ? File.ReadAllText(promptPath) : "Ты ИИ-агент.";
    string fullPrompt = basePrompt.Replace("(Список инструментов генерируется автоматически)", toolsJson);

    string accessNote = settings.FullSystemAccess
        ? $"\n\n### КОНТЕКСТ СРЕДЫ\nТекущая дата: {DateTime.Now:yyyy-MM-dd}. Рабочая папка: `{settings.WorkingDirectory}`. Разрешён полный доступ к файловой системе."
        : $"\n\n### КОНТЕКСТ СРЕДЫ\nТекущая дата: {DateTime.Now:yyyy-MM-dd}. Рабочая папка: `{settings.WorkingDirectory}` (передавай относительные пути внутри неё без префикса Workspace/).";

    // Автоподстановка последней записи из папки diary/
    string diaryNote = string.Empty;
    string diaryDir = Path.Combine(settings.WorkingDirectory, "diary");
    if (Directory.Exists(diaryDir))
    {
        var latestDiary = new DirectoryInfo(diaryDir)
            .GetFiles("*.md")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault();

        if (latestDiary != null)
        {
            string content = File.ReadAllText(latestDiary.FullName);
            // Ограничиваем объём до 3000 символов, чтобы не перегружать стартовый промпт
            if (content.Length > 3000)
                content = content.Substring(content.Length - 3000);

            diaryNote = $"\n\n### ПАМЯТЬ ИЗ ПРОШЛОЙ СЕССИИ (`diary/{latestDiary.Name}`)\n{content}";
        }
    }

    return Results.Text(fullPrompt + accessNote + diaryNote, "text/plain; charset=utf-8");
});


// 3. API для веб-панели управления
app.MapGet("/api/settings", () =>
{
    var s = BridgeConfig.Current;
    var toolsInfo = allTools.Select(t => new
    {
        name = t.Name,
        description = t.Description,
        requiresConfirmation = t.RequiresConfirmation,
        enabled = !s.DisabledTools.Contains(t.Name)
    });

    return Results.Ok(new
    {
        confirmationMode = s.ConfirmationMode.ToString(),
        fullSystemAccess = s.FullSystemAccess,
        workingDirectory = s.WorkingDirectory,
        tools = toolsInfo
    });
});

app.MapPost("/api/settings", (UpdateSettingsRequest req) =>
{
    var current = BridgeConfig.Current;
    if (Enum.TryParse<ConfirmationMode>(req.ConfirmationMode, true, out var mode))
        current.ConfirmationMode = mode;

    current.FullSystemAccess = req.FullSystemAccess;
    if (!string.IsNullOrWhiteSpace(req.WorkingDirectory))
        current.WorkingDirectory = req.WorkingDirectory.Trim();

    current.DisabledTools = new HashSet<string>(req.DisabledTools ?? [], StringComparer.OrdinalIgnoreCase);
    BridgeConfig.Save(current);

    AddLog("INFO", "SYSTEM", "Настройки обновлены через веб-панель.");
    return Results.Ok(new { saved = true });
});

app.MapGet("/api/logs", () => Results.Ok(recentLogs.Reverse().ToList()));

// 4. Выполнение инструментов
app.MapPost("/execute", async (ExecuteRequest req) =>
{
    var parsed = TryParseToolCall(req.AiResponse);

    if (!parsed.Success)
    {
        if (req.AiResponse.Contains("\"tool\""))
        {
            AddLog("ERROR", "PARSER", "Неверный формат JSON от ИИ.");
            return Results.Ok(new ExecuteResponse(true, "System result: [Ошибка] Неверный формат JSON."));
        }
        return Results.Ok(new ExecuteResponse(false, null));
    }

    var settings = BridgeConfig.Current;
    var tool = allTools.FirstOrDefault(t => t.Name.Equals(parsed.ToolName, StringComparison.OrdinalIgnoreCase));
    if (tool == null)
    {
        AddLog("WARN", parsed.ToolName ?? "UNKNOWN", "Инструмент не найден.");
        return Results.Ok(new ExecuteResponse(true, $"System result: Инструмент '{parsed.ToolName}' не найден."));
    }

    if (settings.DisabledTools.Contains(tool.Name))
    {
        AddLog("WARN", tool.Name, "Вызов заблокирован (инструмент отключён в настройках).");
        return Results.Ok(new ExecuteResponse(true, $"System result: Инструмент '{tool.Name}' отключён пользователем в настройках."));
    }

    string args = parsed.ArgsJson ?? string.Empty;

    bool needConfirm = settings.ConfirmationMode switch
    {
        ConfirmationMode.AlwaysAsk => true,
        ConfirmationMode.NeverAsk => false,
        _ => tool.RequiresConfirmation
    };

    if (needConfirm)
    {
        AddLog("CONFIRM", tool.Name, $"Ожидание подтверждения: {args}");
        bool approved = await AskUserConfirmationAsync(tool.Name, args);
        if (!approved)
        {
            AddLog("DENIED", tool.Name, "Отклонено пользователем.");
            return Results.Ok(new ExecuteResponse(true, "System result: Пользователь отклонил выполнение команды."));
        }
    }

    var sw = Stopwatch.StartNew();
    string result = await tool.ExecuteAsync(args);
    sw.Stop();

    AddLog("DONE", tool.Name, $"{args} -> {result}", sw.ElapsedMilliseconds);
    return Results.Ok(new ExecuteResponse(true, $"System result: {result}"));
});

app.Run("http://localhost:5155");

static async Task<bool> AskUserConfirmationAsync(string toolName, string args)
{
    try
    {
        string safeArgs = args.Length > 500 ? args.Substring(0, 500) + "..." : args;
        var psi = new ProcessStartInfo
        {
            FileName = "zenity",
            ArgumentList =
            {
                "--question",
                "--title=ToolWeaver Security",
                $"--text=ИИ хочет выполнить команду:\n\nИнструмент: {toolName}\nПараметры: {safeArgs}\n\nРазрешить?",
                "--ok-label=Разрешить",
                "--cancel-label=Отклонить",
                "--width=460"
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        using var process = Process.Start(psi);
        if (process != null)
        {
            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
    }
    catch
    {
        Console.Write("[CONFIRM] Разрешить? (y/n): ");
        return Console.ReadLine()?.Trim().ToLower() == "y";
    }
    return false;
}

static ParsedToolCall TryParseToolCall(string text)
{
    string? extractedCode = null;
    int codeStart = text.IndexOf("<code>", StringComparison.OrdinalIgnoreCase);
    int codeEnd = text.LastIndexOf("</code>", StringComparison.OrdinalIgnoreCase);
    if (codeStart != -1 && codeEnd > codeStart)
    {
        extractedCode = text.Substring(codeStart + 6, codeEnd - (codeStart + 6)).Trim('\r', '\n');
        text = text.Substring(0, codeStart).Trim();
    }

    // Ищем с конца текста начало JSON-вызова {"tool"
    int toolKeyIdx = text.LastIndexOf("\"tool\"", StringComparison.OrdinalIgnoreCase);
    int start = toolKeyIdx != -1 ? text.LastIndexOf('{', toolKeyIdx) : text.LastIndexOf('{');
    int end = text.LastIndexOf('}');

    if (start == -1 || end == -1 || end <= start)
        return new ParsedToolCall { Success = false };

    string rawJson = text.Substring(start, end - start + 1);

    foreach (var candidate in new[] { rawJson, EscapeNewlinesInStrings(rawJson) })
    {
        try
        {
            using var doc = JsonDocument.Parse(candidate);
            var root = doc.RootElement;

            if (root.TryGetProperty("tool", out var toolProp) &&
                root.TryGetProperty("args", out var argsProp))
            {
                string? toolName = toolProp.GetString();
                string argsJson = argsProp.GetRawText();

                if (!string.IsNullOrEmpty(toolName))
                {
                    if (extractedCode != null)
                    {
                        var dict = JsonSerializer.Deserialize<Dictionary<string, object>>(argsJson) ?? new();
                        if (toolName.Equals("WRITE_FILE", StringComparison.OrdinalIgnoreCase))
                            dict["content"] = extractedCode;
                        else if (toolName.Equals("EDIT_FILE", StringComparison.OrdinalIgnoreCase))
                            dict["newText"] = extractedCode;
                        else if (toolName.Equals("CREATE_NEW_TOOL", StringComparison.OrdinalIgnoreCase))
                            dict["code"] = extractedCode;

                        argsJson = JsonSerializer.Serialize(dict);
                    }

                    return new ParsedToolCall
                    {
                        ToolName = toolName,
                        ArgsJson = argsJson,
                        Success = true
                    };
                }
            }
        }
        catch { }
    }

    return new ParsedToolCall { Success = false };
}


static string EscapeNewlinesInStrings(string input)
{
    var sb = new StringBuilder(input.Length);
    bool inString = false;
    bool escaped = false;

    foreach (char c in input)
    {
        if (escaped) { sb.Append(c); escaped = false; continue; }
        if (c == '\\') { sb.Append(c); escaped = true; continue; }
        if (c == '"') { inString = !inString; sb.Append(c); continue; }
        if (inString && c == '\n') { sb.Append("\\n"); continue; }
        if (inString && c == '\r') continue;
        sb.Append(c);
    }
    return sb.ToString();
}

record ExecuteRequest(string AiResponse);
record ExecuteResponse(bool HasToolCall, string? SystemReply);
record UpdateSettingsRequest(string ConfirmationMode, bool FullSystemAccess, string WorkingDirectory, List<string>? DisabledTools);
record LogEntry(string Time, string Level, string Tool, string Message, long? ElapsedMs);

class ParsedToolCall
{
    public string? ToolName { get; set; }
    public string? ArgsJson { get; set; }
    public bool Success { get; set; }
}
