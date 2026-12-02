using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ToolWeaver;

namespace ToolWeaver.Tools;

public class AskUserTool : ITool
{
private static readonly JsonSerializerOptions _json = new() { PropertyNameCaseInsensitive = true };

public string Name => "ASK_USER";
public string Description => "Задаёт пользователю интерактивный вопрос с вариантами ответа через GUI-диалог (zenity/kdialog/wofi/rofi) и возвращает выбор.";
public object Parameters => new
{
title = "string",
question = "string",
options = "string[]",
multi = "bool (optional)",
allowCustom = "bool (optional)",
timeout = "int (optional, сек)"
};
public bool RequiresConfirmation => false;

public async Task<string> ExecuteAsync(string args)
{
try
{
var data = JsonSerializer.Deserialize<AskData>(args, _json);
if (data == null || string.IsNullOrWhiteSpace(data.Question))
return "Ошибка: не указан question.";
var opts = data.Options ?? new List<string>();
if (opts.Count == 0)
return "Ошибка: пустой список options.";

int timeout = data.Timeout > 0 ? data.Timeout : 120;
string title = string.IsNullOrWhiteSpace(data.Title) ? "ToolWeaver" : data.Title;

if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
return "Ошибка: нет ни DISPLAY, ни WAYLAND_DISPLAY — GUI-диалог невозможен.";

// 1) zenity — GTK, нативно работает под Wayland/Hyprland
if (Has("zenity"))
{
var r = await RunWithTimeout("zenity", BuildZenity(title, data.Question, opts, data.Multi, data.AllowCustom), timeout);
if (r.timedOut || r.exitCode == 5) return "TIMEOUT: пользователь не ответил за " + timeout + " сек.";
if (r.exitCode == 1) return "CANCELLED: пользователь закрыл диалог.";
if (r.ok) return Format(r.stdout, data.Multi);
}

// 2) kdialog — Qt, тоже Wayland-friendly
if (Has("kdialog"))
{
var r = await RunWithTimeout("kdialog", BuildKdialog(title, data.Question, opts, data.Multi), timeout);
if (r.timedOut) return "TIMEOUT: пользователь не ответил.";
if (r.exitCode == 1) return "CANCELLED: пользователь закрыл диалог.";
if (r.ok) return Format(r.stdout, data.Multi);
}

// 3) wofi — нативный Wayland-лаунчер (Hyprland)
if (Has("wofi"))
{
var r = await RunWithTimeout("wofi", new[] { "--dmenu", "--prompt", data.Question, "--cache-file", "/dev/null" }, timeout,
stdinText: string.Join("\n", opts));
if (r.timedOut) return "TIMEOUT: пользователь не ответил.";
if (r.ok && !string.IsNullOrWhiteSpace(r.stdout)) return Format(r.stdout, false);
return "CANCELLED: пользователь закрыл диалог.";
}

// 4) rofi — через XWayland
if (Has("rofi"))
{
var r = await RunWithTimeout("rofi", new[] { "-dmenu", "-p", data.Question }, timeout, stdinText: string.Join("\n", opts));
if (r.timedOut) return "TIMEOUT: пользователь не ответил.";
if (r.ok && !string.IsNullOrWhiteSpace(r.stdout)) return Format(r.stdout, false);
return "CANCELLED: пользователь закрыл диалог.";
}

return "Ошибка: не найдено ни одной GUI-утилиты (zenity/kdialog/wofi/rofi).";
}
catch (JsonException)
{
return "Ошибка формата: ожидался JSON с полями title, question, options.";
}
catch (Exception ex)
{
return "Ошибка: " + ex.Message;
}
}

private static bool Has(string cmd)
{
try
{
using var p = Process.Start(new ProcessStartInfo("which", cmd)
{ RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
if (p == null) return false;
p.WaitForExit(2000);
return p.ExitCode == 0;
}
catch { return false; }
}

private static string[] BuildZenity(string title, string question, List<string> opts, bool multi, bool allowCustom)
{
var a = new List<string>
{
"--list", "--title", title, "--text", question,
"--width=520", "--height=340", "--hide-header"
};
if (multi) { a.Add("--checklist"); a.Add("--separator"); a.Add(","); }
else a.Add("--radiolist");
a.Add("--column"); a.Add("");
a.Add("--column"); a.Add("Вариант");
if (allowCustom) a.Add("--editable");
if (multi)
{
foreach (var o in opts) { a.Add("FALSE"); a.Add(o); }
}
else
{
for (int i = 0; i < opts.Count; i++) { a.Add(i == 0 ? "TRUE" : "FALSE"); a.Add(opts[i]); }
}
return a.ToArray();
}

private static string[] BuildKdialog(string title, string question, List<string> opts, bool multi)
{
var a = new List<string> { "--title", title };
if (multi) { a.Add("--checklist"); a.Add("--separate-output"); }
else a.Add("--radiolist");
a.Add(question);
for (int i = 0; i < opts.Count; i++)
{
a.Add(opts[i]); // tag
a.Add(opts[i]); // label
a.Add(multi ? "off" : (i == 0 ? "on" : "off"));
}
return a.ToArray();
}

private static string Format(string stdout, bool multi)
{
var s = (stdout ?? "").Trim();
if (s.Length == 0) return "CANCELLED: пустой ответ.";
if (multi) s = s.Replace("|", "\n").Replace(",", "\n");
var lines = s.Split('\n', StringSplitOptions.RemoveEmptyEntries)
.Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
return "ВЫБРАНО:\n" + string.Join("\n", lines);
}

private static async Task<(bool ok, int exitCode, string stdout, bool timedOut)> RunWithTimeout(
string file, string[] args, int timeoutSec, string? stdinText = null)
{
var psi = new ProcessStartInfo(file)
{
RedirectStandardOutput = true,
RedirectStandardError = true,
RedirectStandardInput = stdinText != null,
UseShellExecute = false
};
foreach (var a in args) psi.ArgumentList.Add(a);

using var p = new Process { StartInfo = psi };
if (!p.Start()) return (false, -1, "", false);
if (stdinText != null) { await p.StandardInput.WriteAsync(stdinText); p.StandardInput.Close(); }

var outTask = p.StandardOutput.ReadToEndAsync();
var waitTask = p.WaitForExitAsync();
var done = await Task.WhenAny(waitTask, Task.Delay(timeoutSec * 1000));
if (done != waitTask)
{
try { p.Kill(true); } catch { }
return (false, -1, "", true);
}
await p.WaitForExitAsync();
string stdout = await outTask;
return (p.ExitCode == 0, p.ExitCode, stdout, false);
}
}

public class AskData
{
public string Title { get; set; } = "";
public string Question { get; set; } = "";
public List<string> Options { get; set; } = new();
public bool Multi { get; set; } = false;
public bool AllowCustom { get; set; } = false;
public int Timeout { get; set; } = 120;
}