using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
    try
    {
        foreach (var line in File.ReadLines(logFilePath).TakeLast(40))
        {
            try
            {
                var e = JsonSerializer.Deserialize<LogEntry>(line);
                if (e != null) recentLogs.Enqueue(e);
            }
            catch { }
        }
    }
    catch { }
}

void AddLog(string level, string toolName, string message, long? elapsedMs = null)
{
    var entry = new LogEntry(DateTime.Now.ToString("HH:mm:ss"), level, toolName, message, elapsedMs);
    recentLogs.Enqueue(entry);
    while (recentLogs.Count > 40) recentLogs.TryDequeue(out _);
    try { File.AppendAllText(logFilePath, JsonSerializer.Serialize(entry) + Environment.NewLine); } catch { }
}

Console.ForegroundColor = ConsoleColor.Green;
Console.WriteLine($"[ToolWeaverBridge] Загружено инструментов: {allTools.Count}");
Console.ResetColor();

var relaxedJsonOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
};

var compactJsonOptions = new JsonSerializerOptions
{
    WriteIndented = false,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
};

// 2. Динамическая генерация системного промпта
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
    string toolsJson = JsonSerializer.Serialize(toolsForAi, relaxedJsonOptions);

    string promptPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Prompts", "default.md");
    string basePrompt = File.Exists(promptPath) ? File.ReadAllText(promptPath) : "Ты ИИ-агент.";
    string fullPrompt = basePrompt.Replace("(Список инструментов генерируется автоматически)", toolsJson);

    string accessNote = settings.FullSystemAccess
        ? $"\n\n### КОНТЕКСТ СРЕДЫ\nТекущая дата: {DateTime.Now:yyyy-MM-dd}. Рабочая папка: `{settings.WorkingDirectory}`. Разрешён полный доступ к файловой системе."
        : $"\n\n### КОНТЕКСТ СРЕДЫ\nТекущая дата: {DateTime.Now:yyyy-MM-dd}. Рабочая папка: `{settings.WorkingDirectory}` (передавай относительные пути внутри неё без префикса Workspace/).";

    string lessonsNote = string.Empty;
    string lessonsPath = Path.Combine(settings.WorkingDirectory, "lessons.md");
    if (File.Exists(lessonsPath))
    {
        try
        {
            string lc = File.ReadAllText(lessonsPath);
            if (!string.IsNullOrWhiteSpace(lc))
                lessonsNote = "\n\n### LESSONS (lessons.md)\n" + lc;
        }
        catch { }
    }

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
    var parsed = ToolCallParser.Parse(req.AiResponse, compactJsonOptions);

    if (!parsed.Success)
    {
        if (parsed.LooksLikeToolCall)
        {
            AddLog("ERROR", "PARSER", $"Ошибка разбора вызова: {parsed.ErrorReason}");
            return Results.Ok(new ExecuteResponse(true, $"System result: [Ошибка парсера] {parsed.ErrorReason}"));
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

    string args = parsed.ArgsJson ?? "{}";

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

    if (result.Length > 2500)
    {
        string attName = "result_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt";
        AddLog("DONE", tool.Name, args + " -> (длинный вывод прикреплён)", sw.ElapsedMilliseconds);
        return Results.Ok(new ExecuteResponse(true, $"System result: вывод длинный ({result.Length} символов), прикреплён файлом {attName}", attName, result));
    }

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

static class ToolCallParser
{
    private const string OpenCodeTag = "[[CODE]]";
    private const string CloseCodeTag = "[[/CODE]]";
    private static readonly string TripleBacktick = new string('`', 3);

    public static ParsedToolCall Parse(string rawText, JsonSerializerOptions jsonOptions)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return new ParsedToolCall { Success = false };

        // Нормализуем только CRLF -> LF, сохраняя все внутренние переносы и пустые строки
        string text = rawText.Replace("\r\n", "\n");

        // 1. Попытка разбора внутреннего DSML-формата DeepSeek (<｜DSML｜invoke ...>)
        var dsmlResult = TryParseDsml(text, jsonOptions);
        if (dsmlResult != null)
            return dsmlResult;

        // 2. Извлекаем блок [[CODE]]...[[/CODE]] до парсинга JSON
        string? extractedCode = ExtractCodeBlock(text, out string textWithoutCode, out bool hasUnclosedCode);

        if (hasUnclosedCode)
        {
            return new ParsedToolCall
            {
                Success = false,
                LooksLikeToolCall = true,
                ErrorReason = "Обнаружен открывающий тег [[CODE]], но отсутствует закрывающий [[/CODE]]. Повтори вызов целиком."
            };
        }

        // 3. Ищем сбалансированный JSON с полем "tool"
        foreach (var rawJson in ExtractBalancedJsonObjects(textWithoutCode))
        {
            if (TryBuildFromJson(rawJson, extractedCode, jsonOptions, out var parsed))
                return parsed;

            string repairedJson = EscapeRawNewlinesInJsonStrings(rawJson);
            if (repairedJson != rawJson && TryBuildFromJson(repairedJson, extractedCode, jsonOptions, out parsed))
                return parsed;
        }

        bool looksLikeTool = text.Contains("\"tool\"", StringComparison.OrdinalIgnoreCase) ||
                             text.Contains("DSML", StringComparison.OrdinalIgnoreCase);

        return new ParsedToolCall
        {
            Success = false,
            LooksLikeToolCall = looksLikeTool,
            ErrorReason = looksLikeTool ? "Не удалось распарсить JSON-объект вызова инструмента. Проверь кавычки и скобки." : null
        };
    }

    private static string? ExtractCodeBlock(string text, out string textWithoutCode, out bool hasUnclosedCode)
    {
        hasUnclosedCode = false;
        textWithoutCode = text;

        int startIdx = text.IndexOf(OpenCodeTag, StringComparison.OrdinalIgnoreCase);
        if (startIdx == -1)
            return null;

        int contentStart = startIdx + OpenCodeTag.Length;
        int endIdx = text.IndexOf(CloseCodeTag, contentStart, StringComparison.OrdinalIgnoreCase);

        if (endIdx == -1)
        {
            //hasUnclosedCode = true;
            return null;
        }

        string code = text.Substring(contentStart, endIdx - contentStart);

        // Убираем ТОЛЬКО один разделительный перевод строки сразу после [[CODE]] и перед [[/CODE]]
        if (code.StartsWith('\n'))
            code = code.Substring(1);
        if (code.EndsWith('\n'))
            code = code.Substring(0, code.Length - 1);

        // Если модель всё же обернула код в тройные кавычки Markdown, аккуратно снимаем внешнюю обёртку
        if (code.StartsWith(TripleBacktick))
        {
            int firstNl = code.IndexOf('\n');
            if (firstNl != -1 && code.EndsWith(TripleBacktick))
            {
                code = code.Substring(firstNl + 1, code.Length - (firstNl + 1) - TripleBacktick.Length);
                if (code.EndsWith('\n'))
                    code = code.Substring(0, code.Length - 1);
            }
        }

        textWithoutCode = text.Remove(startIdx, (endIdx + CloseCodeTag.Length) - startIdx);
        return code;
    }

    private static bool TryBuildFromJson(string jsonCandidate, string? extractedCode, JsonSerializerOptions jsonOptions, out ParsedToolCall result)
    {
        result = new ParsedToolCall { Success = false };
        try
        {
            var node = JsonNode.Parse(jsonCandidate, documentOptions: new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            if (node is not JsonObject rootObj)
                return false;

            if (!rootObj.TryGetPropertyValue("tool", out var toolNode) || toolNode == null)
                return false;

            string? toolName = toolNode.GetValue<string>()?.Trim();
            if (string.IsNullOrEmpty(toolName))
                return false;

            JsonObject argsObj;
            if (rootObj.TryGetPropertyValue("args", out var argsNode) && argsNode is JsonObject existingArgs)
            {
                argsObj = existingArgs;
            }
            else
            {
                argsObj = new JsonObject();
            }

            if (extractedCode != null)
            {
                InjectCodeIntoArgs(toolName, argsObj, extractedCode);
            }

            result = new ParsedToolCall
            {
                ToolName = toolName,
                ArgsJson = argsObj.ToJsonString(jsonOptions),
                Success = true
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void InjectCodeIntoArgs(string toolName, JsonObject argsObj, string code)
    {
        if (toolName.Equals("WRITE_FILE", StringComparison.OrdinalIgnoreCase))
            argsObj["content"] = code;
        else if (toolName.Equals("EDIT_FILE", StringComparison.OrdinalIgnoreCase))
            argsObj["newText"] = code;
        else if (toolName.Equals("CREATE_NEW_TOOL", StringComparison.OrdinalIgnoreCase) ||
                 toolName.Equals("RUN_PYTHON", StringComparison.OrdinalIgnoreCase))
            argsObj["code"] = code;
    }

    private static ParsedToolCall? TryParseDsml(string text, JsonSerializerOptions jsonOptions)
    {
        var invokeMatch = Regex.Match(
            text,
            @"<[\s｜|]*DSML[\s｜|]*:?invoke\s+name=""([^""]+)""[^>]*>(.*?)</[\s｜|]*DSML[\s｜|]*:?invoke>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase
        );


        if (!invokeMatch.Success)
            return null;

        string toolName = invokeMatch.Groups[1].Value.Trim();
        string innerBody = invokeMatch.Groups[2].Value;
        var argsObj = new JsonObject();

        var paramMatches = Regex.Matches(
            innerBody,
            @"<[\s｜|]*DSML[\s｜|]*:?parameter\s+name=""([^""]+)""[^>]*>(.*?)</[\s｜|]*DSML[\s｜|]*:?parameter>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase
        );


        foreach (Match pm in paramMatches)
        {
            string pName = pm.Groups[1].Value.Trim();
            string pVal = pm.Groups[2].Value;

            if (pName.Equals("args", StringComparison.OrdinalIgnoreCase) && pVal.TrimStart().StartsWith("{"))
            {
                try
                {
                    if (JsonNode.Parse(pVal.Trim()) is JsonObject parsedArgs)
                    {
                        argsObj = parsedArgs;
                        break;
                    }
                }
                catch { }
            }

            argsObj[pName] = pVal;
        }

        return new ParsedToolCall
        {
            ToolName = toolName,
            ArgsJson = argsObj.ToJsonString(jsonOptions),
            Success = true
        };
    }

    private static IEnumerable<string> ExtractBalancedJsonObjects(string text)
    {
        int depth = 0;
        int startIdx = -1;
        bool inString = false;
        bool escaped = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];

            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (c == '\\' && inString)
            {
                escaped = true;
                continue;
            }

            if (c == '"')
            {
                inString = !inString;
                continue;
            }

            if (inString)
                continue;

            if (c == '{')
            {
                if (depth == 0)
                    startIdx = i;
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

    private static string EscapeRawNewlinesInJsonStrings(string input)
    {
        var sb = new StringBuilder(input.Length + 16);
        bool inString = false;
        bool escaped = false;

        foreach (char c in input)
        {
            if (escaped)
            {
                sb.Append(c);
                escaped = false;
                continue;
            }

            if (c == '\\' && inString)
            {
                sb.Append(c);
                escaped = true;
                continue;
            }

            if (c == '"')
            {
                inString = !inString;
                sb.Append(c);
                continue;
            }

            if (inString && c == '\n')
            {
                sb.Append("\\n");
                continue;
            }

            if (inString && c == '\r')
                continue;

            sb.Append(c);
        }

        return sb.ToString();
    }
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
    public bool LooksLikeToolCall { get; set; }
    public string? ErrorReason { get; set; }
}