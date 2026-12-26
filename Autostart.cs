using Microsoft.Win32;

namespace JitaWatch;

/// <summary>Запуск вместе с Windows: запись текущего пользователя, прав администратора не нужно.</summary>
public static class Autostart
{
    /// <summary>С этим ключом программа стартует тихо, в трей: страницу не открывает.</summary>
    public const string Flag = "--autostart";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "MK Jitawatch";

    private static string Command => $"\"{Environment.ProcessPath}\" {Flag}";

    /// <summary>Запись от другой папки включённой не считаем: при входе запустилась бы не эта программа.</summary>
    public static bool IsOn()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return string.Equals(key?.GetValue(ValueName) as string, Command, StringComparison.OrdinalIgnoreCase);
    }

    public static void Set(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on)
            key.SetValue(ValueName, Command);
        else
            key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
