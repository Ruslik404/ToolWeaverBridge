using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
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

// 1. Автозагрузка всех инструментов ITool из папки Tools
var tools = Assembly.GetExecutingAssembly()
    .GetTypes()
    .Where(t => typeof(ITool).IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract)
    .Select(t => (ITool)Activator.CreateInstance(t)!)
    .ToList();

Console.ForegroundColor = ConsoleColor.Green;
Console.WriteLine($"[ToolWeaverBridge] Загружено инструментов: {tools.Count}");
Console.ResetColor();

// 2. Генерация системного промпта из Prompts/default.md
var toolsForAi = tools.Select(t => new
{
    name = t.Name,
    description = t.Description,
    parameters = t.Parameters
});
string toolsJson = JsonSerializer.Serialize(toolsForAi, new JsonSerializerOptions { WriteIndented = true });

string promptPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Prompts", "default.md");
string basePrompt = File.Exists(promptPath) ? File.ReadAllText(promptPath) : "Ты ИИ-агент.";
string fullPrompt = basePrompt.Replace("(Список инструментов генерируется автоматически)", toolsJson);

// Отдать готовый промпт для вставки в веб-чат
app.MapGet("/prompt", () => Results.Text(fullPrompt, "text/plain; charset=utf-8"));

// Принять ответ ИИ от расширения и выполнить инструмент
app.MapPost("/execute", async (ExecuteRequest req) =>
{
    var parsed = TryParseToolCall(req.AiResponse);

    if (!parsed.Success)
    {
        if (req.AiResponse.Contains('{'))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [PARSE ERROR] Не удалось распарсить JSON от ИИ.");
            Console.ResetColor();
            return Results.Ok(new ExecuteResponse(true, "System result: [Ошибка] Неверный формат JSON."));
        }

        return Results.Ok(new ExecuteResponse(false, null));
    }

    var tool = tools.FirstOrDefault(t => t.Name.Equals(parsed.ToolName, StringComparison.OrdinalIgnoreCase));
    if (tool == null)
        return Results.Ok(new ExecuteResponse(true, $"System result: Инструмент '{parsed.ToolName}' не найден."));

    string args = parsed.ArgsJson ?? string.Empty;

    // Всплывающее окно подтверждения (Zenity) + подробный лог
    if (tool.RequiresConfirmation)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"\n[{DateTime.Now:HH:mm:ss}] [CONFIRM] Запрос на выполнение: {tool.Name}");
        Console.WriteLine($"   Аргументы: {args}");
        Console.ResetColor();

        bool approved = await AskUserConfirmationAsync(tool.Name, args);
        if (!approved)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [DENIED] Пользователь отклонил {tool.Name}");
            Console.ResetColor();
            return Results.Ok(new ExecuteResponse(true, "System result: Пользователь отклонил выполнение команды."));
        }
    }

    // Цветные логи выполнения с замером времени
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine($"\n[{DateTime.Now:HH:mm:ss}] [EXEC] Инструмент: {tool.Name}");
    Console.ForegroundColor = ConsoleColor.DarkGray;
    Console.WriteLine($"   Аргументы: {args}");
    Console.ResetColor();

    var sw = Stopwatch.StartNew();
    string result = await tool.ExecuteAsync(args);
    sw.Stop();

    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [DONE] За {sw.ElapsedMilliseconds} мс -> {result}");
    Console.ResetColor();

    return Results.Ok(new ExecuteResponse(true, $"System result: {result}"));
});

app.Run("http://localhost:5155");

// --- Всплывающее окно подтверждения через Zenity (с откатом на консоль) ---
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

// --- Парсер с поддержкой многострочного кода из браузера ---
static ParsedToolCall TryParseToolCall(string text)
{
    int start = text.IndexOf('{');
    int end = text.LastIndexOf('}');
    if (start == -1 || end == -1 || end <= start)
        return new ParsedToolCall { Success = false };

    string rawJson = text.Substring(start, end - start + 1);
    string prefix = text.Substring(0, start).Replace(":", "").Trim();

    // Пробуем сначала как есть, затем с экранированием переносов строк внутри кавычек
    foreach (var candidate in new[] { rawJson, EscapeNewlinesInStrings(rawJson) })
    {
        try
        {
            using var doc = JsonDocument.Parse(candidate);
            var root = doc.RootElement;

            if (root.TryGetProperty("tool", out var toolProp) &&
                root.TryGetProperty("args", out var argsProp))
            {
                return new ParsedToolCall
                {
                    ToolName = toolProp.GetString(),
                    ArgsJson = argsProp.GetRawText(),
                    Success = true
                };
            }

            if (!string.IsNullOrEmpty(prefix))
            {
                return new ParsedToolCall
                {
                    ToolName = prefix,
                    ArgsJson = candidate,
                    Success = true
                };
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
        if (escaped)
        {
            sb.Append(c);
            escaped = false;
            continue;
        }
        if (c == '\\')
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
        {
            continue;
        }
        sb.Append(c);
    }

    return sb.ToString();
}

record ExecuteRequest(string AiResponse);
record ExecuteResponse(bool HasToolCall, string? SystemReply);

class ParsedToolCall
{
    public string? ToolName { get; set; }
    public string? ArgsJson { get; set; }
    public bool Success { get; set; }
}
