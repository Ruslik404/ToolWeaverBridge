using System.Text.Json;

namespace ToolWeaver;

public enum ConfirmationMode
{
    Default,      // Как указано в ITool.RequiresConfirmation
    AlwaysAsk,    // Спрашивать подтверждение на любой инструмент
    NeverAsk      // Авто-режим без всплывающих окон zenity
}

public class BridgeSettings
{
    public ConfirmationMode ConfirmationMode { get; set; } = ConfirmationMode.Default;
    public bool FullSystemAccess { get; set; } = false;
    public string WorkingDirectory { get; set; } = Path.Combine(Directory.GetCurrentDirectory(), "Workspace");
    public HashSet<string> DisabledTools { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public static class BridgeConfig
{
    private static readonly string ConfigPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "bridge-settings.json");
    private static readonly object LockObj = new();
    public static BridgeSettings Current { get; private set; } = Load();

    private static BridgeSettings Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var loaded = JsonSerializer.Deserialize<BridgeSettings>(json);
                if (loaded != null) return loaded;
            }
        }
        catch { }
        return new BridgeSettings();
    }

    public static void Save(BridgeSettings updated)
    {
        lock (LockObj)
        {
            Current = updated;
            string json = JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigPath, json);
        }
    }

    // Вспомогательный метод для файловых инструментов: проверяет права доступа и резолвит путь
    public static (bool Allowed, string ResolvedPath, string Error) ResolveSafePath(string inputPath)
    {
        string baseDir = Path.GetFullPath(Current.WorkingDirectory);
        Directory.CreateDirectory(baseDir);

        // Убираем случайный дублирующий префикс Workspace/, если модель его дописала
        string clean = inputPath.Trim();
        if (clean.StartsWith("Workspace/", StringComparison.OrdinalIgnoreCase))
            clean = clean.Substring("Workspace/".Length);

        string targetPath = Path.IsPathRooted(clean)
            ? Path.GetFullPath(clean)
            : Path.GetFullPath(Path.Combine(baseDir, clean));

        if (!Current.FullSystemAccess && !targetPath.StartsWith(baseDir, StringComparison.Ordinal))
        {
            return (false, targetPath, $"Доступ запрещён: путь '{targetPath}' выходит за пределы рабочей директории '{baseDir}'. Включите полный доступ в веб-панели http://localhost:5155.");
        }

        return (true, targetPath, string.Empty);
    }
}
