using Microsoft.Win32;

namespace MegaCopier.Shell;

/// <summary>
/// Estado que comparten la app y la extensión del Explorador (HKCU\Software\MegaCopier).
/// La extensión lo lee en cada menú: desactivar MegaCopier hace desaparecer sus opciones al instante.
/// </summary>
public static class ShellState
{
    private const string Key = @"Software\MegaCopier";

    public static void SetEnabled(bool enabled, bool store = false) => SetValue("Enabled", enabled, store);

    public static void SetMenuEnabled(bool enabled) => SetValue("MenuEnabled", enabled, store: true);

    private static void SetValue(string name, bool enabled, bool store)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(store ? Key + "-Store" : Key);
            key.SetValue(name, enabled ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
