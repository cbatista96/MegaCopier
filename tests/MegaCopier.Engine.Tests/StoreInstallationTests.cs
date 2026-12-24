using MegaCopier.Engine;
using MegaCopier.Engine.Ipc;
using System.IO.Pipes;

namespace MegaCopier.Engine.Tests;

public class StoreInstallationTests
{
    [Theory]
    [InlineData("CharlieTech.MegaCopier_z9rs643nc76fw", true)]
    [InlineData("CHARLIETECH.MEGACOPIER_Z9RS643NC76FW", true)]
    [InlineData("MegaCopier.ShellMenu_8wekyb3d8bbwe", false)]
    [InlineData("CharlieTech.MegaCopier_otherpublisher", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SoloLaFamiliaDeStoreActivaLaDistribucionStore(string? family, bool expected)
        => Assert.Equal(expected, StoreInstallation.IsStorePackage(family));

    [Fact]
    public void LaSimulacionRequiereElModoDePrueba()
    {
        Assert.False(StoreInstallation.ResolveMode(null, false, true));
        Assert.False(StoreInstallation.ResolveMode(null, true, false));
        Assert.True(StoreInstallation.ResolveMode(null, true, true));
    }

    [Fact]
    public void LasDosDistribucionesUsanCanalesIndependientes()
    {
        Assert.Equal("MegaCopier-S-1-5-21", IpcProtocol.PipeNameFor("S-1-5-21", false));
        Assert.Equal(@"LOCAL\MegaCopier-Store-S-1-5-21", IpcProtocol.PipeNameFor("S-1-5-21", true));
        Assert.NotEqual(IpcProtocol.MutexNameFor("usuario", false), IpcProtocol.MutexNameFor("usuario", true));
    }

    [Fact]
    public async Task LaTuberiaLocalPermiteEnviarDatosEntreClienteYServidor()
    {
        string name = IpcProtocol.PipeNameFor(Guid.NewGuid().ToString("N"), true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var wait = server.WaitForConnectionAsync(timeout.Token);
        await client.ConnectAsync(timeout.Token);
        await wait;
        byte[] read = new byte[1];
        var receive = server.ReadAsync(read, timeout.Token);
        await client.WriteAsync(new byte[] { 42 }, timeout.Token);
        Assert.Equal(1, await receive);
        Assert.Equal(42, read[0]);
    }
}
