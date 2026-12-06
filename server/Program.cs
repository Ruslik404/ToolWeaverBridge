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
var logsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
Directory.CreateDirectory(logsDir);
var logFilePath = Path.Combine(logsDir, "bridge.log");
if (File.Exists(logFilePath))
{
    try { foreach (var line in File.ReadLines(logFilePath).TakeLast(40)) { try { var e = JsonSerializer.Deserialize<LogEntry>(line); if (e != null) recentLogs.Enqueue(e); } catch { } } } catch { }
}

void AddLog(string level, string toolName, string message, long? elapsedMs = null)
{
    var entry0 = new LogEntry(DateTime.Now.ToString("HH:mm:ss"), level, toolName, message, elapsedMs); recentLogs.Enqueue(entry0);
    while (recentLogs.Count > 40) recentLogs.TryDequeue(out _);
    try { File.AppendAllText(logFilePath, JsonSerializer.Serialize(entry0) + Environment.NewLine); } catch { }
}

Console.ForegroundColor = ConsoleColor.Green;
Console.WriteLine($"[ToolWeaverBridge] Загружено инструментов (patched): {allTools.Count}");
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
    string lessonsNote = string.Empty;
    string lessonsPath = Path.Combine(settings.WorkingDirectory, "lessons.md");
    if (File.Exists(lessonsPath)) { try { string lc = File.ReadAllText(lessonsPath); if (!string.IsNullOrWhiteSpace(lc)) lessonsNote = Environment.NewLine + Environment.NewLine + "### LESSONS (lessons.md)" + Environment.NewLine + lc; } catch { } }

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

    return Results.Text(fullPrompt + accessNote + lessonsNote + diaryNote, "text/plain; charset=utf-8");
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
    if (result.Length > 2500) { string attName = "result_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt"; AddLog("DONE", tool.Name, args + " -> (длинный вывод прикреплён)", sw.ElapsedMilliseconds); return Results.Ok(new ExecuteResponse(true, "System result: вывод длинный (" + result.Length + " символов), прикреплён файлом " + attName, attName, result)); }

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
    var dsmlMatch = System.Text.RegularExpressions.Regex.Match(
        text,
        @"invoke\s+name=""([^""]+)"".*?parameter\s+name=""args""[^>]*>(\{.*?\})<",
        System.Text.RegularExpressions.RegexOptions.Singleline
    );
    if (dsmlMatch.Success)
    {
        return new ParsedToolCall
        {
            ToolName = dsmlMatch.Groups[1].Value,
            ArgsJson = dsmlMatch.Groups[2].Value,
            Success = true
        };
    }

    // 1. Вырезаем многострочный блок [[CODE]]...[[/CODE]] (браузер не съедает его как HTML-тег)
    string? extractedCode = null;
    const string openTag = "[[CODE]]";
    const string closeTag = "[[/CODE]]";

    int codeStart = text.IndexOf(openTag, StringComparison.OrdinalIgnoreCase);
    if (codeStart != -1) { int jsonEndPos = text.LastIndexOf('}', codeStart); if (jsonEndPos == -1) codeStart = -1; }
    int codeEnd = text.LastIndexOf(closeTag, StringComparison.OrdinalIgnoreCase);
    if (codeStart != -1 && codeEnd > codeStart)
    {
        extractedCode = text.Substring(codeStart + openTag.Length, codeEnd - (codeStart + openTag.Length)).Trim('\r', '\n');

        // Убираем обёртку ```csharp ... ``` внутри [[CODE]], если модель её добавила
        if (extractedCode.StartsWith("```"))
        {
            int firstNewLine = extractedCode.IndexOf('\n');
            if (firstNewLine != -1) extractedCode = extractedCode.Substring(firstNewLine + 1);
        }
        if (extractedCode.EndsWith("```"))
        {
            extractedCode = extractedCode.Substring(0, extractedCode.Length - 3).TrimEnd('\r', '\n');
        }

        text = text.Substring(0, codeStart).Trim();
    }


    // 2. Ищем все сбалансированные JSON-объекты {...} с учётом строк и экранирования
    foreach (string rawJson in ExtractBalancedJsonObjects(text))
    {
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
    }

    return new ParsedToolCall { Success = false };
}

static IEnumerable<string> ExtractBalancedJsonObjects(string text)
{
    int depth = 0;
    int startIdx = -1;
    bool inString = false;
    bool escaped = false;

    for (int i = 0; i < text.Length; i++)
    {
        char c = text[i];

        if (escaped) { escaped = false; continue; }
        if (c == '\\' && inString) { escaped = true; continue; }
        if (c == '"') { inString = !inString; continue; }
        if (inString) continue;

        if (c == '{')
        {
            if (depth == 0) startIdx = i;
            depth++;
        }
        else if (c == '}' && depth > 0)
        {
            depth--;
            if (depth == 0 && startIdx != -1)
            {
                yield return text.Substring(startIdx, i - startIdx + 1);
                startIdx = -1;
            }
        }
    }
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
record ExecuteResponse(bool HasToolCall, string? SystemReply, string? AttachmentName = null, string? AttachmentContent = null);
record UpdateSettingsRequest(string ConfirmationMode, bool FullSystemAccess, string WorkingDirectory, List<string>? DisabledTools);
record LogEntry(string Time, string Level, string Tool, string Message, long? ElapsedMs);

class ParsedToolCall
{
    public string? ToolName { get; set; }
    public string? ArgsJson { get; set; }
    public bool Success { get; set; }
}
