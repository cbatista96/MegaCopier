using System.Runtime.InteropServices;

namespace MegaCopier.Engine;

/// <summary>Identifica solo la distribución completa de Microsoft Store, no el paquete disperso del menú.</summary>
public static partial class StoreInstallation
{
    public const string PackageFamily = "CharlieTech.MegaCopier_z9rs643nc76fw";

    public static bool IsCurrent { get; } = ResolveMode(CurrentPackageFamily(),
        Environment.GetEnvironmentVariable("MEGACOPIER_TEST") == "1",
        Environment.GetEnvironmentVariable("MEGACOPIER_TEST_STORE") == "1");

    internal static bool IsStorePackage(string? family) =>
        string.Equals(family, PackageFamily, StringComparison.OrdinalIgnoreCase);

    // Solo una ejecución explícitamente aislada de prueba puede simular la distribución de Store.
    internal static bool ResolveMode(string? family, bool test, bool simulateStore) =>
        IsStorePackage(family) || test && simulateStore;

    private static unsafe string? CurrentPackageFamily()
    {
        if (!OperatingSystem.IsWindows()) return null;
        // Windows limita el nombre de familia a bastante menos de 256 caracteres.
        Span<char> buffer = stackalloc char[256];
        uint length = (uint)buffer.Length;
        fixed (char* name = buffer)
        {
            return GetCurrentPackageFamilyName(ref length, name) == 0 && length > 0
                ? new string(name, 0, checked((int)length - 1)) : null;
        }
    }

    [LibraryImport("kernel32.dll")]
    private static unsafe partial int GetCurrentPackageFamilyName(ref uint packageFamilyNameLength, char* packageFamilyName);
}
