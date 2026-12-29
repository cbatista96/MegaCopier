using MegaCopier.Engine;

namespace MegaCopier.Engine.Tests;

/// <summary>La velocidad que se enseña corresponde a lo que está pasando: esperando no se copia nada.</summary>
public sealed class ProgressTrackerTests
{
    private static (ProgressTracker Tracker, Func<CopyProgress> Last) Copying()
    {
        CopyProgress last = default;
        var tracker = new ProgressTracker(p => last = p, TimeSpan.Zero);
        tracker.Start(100_000_000, 2);
        tracker.BeginFile("a.bin", 50_000_000);
        tracker.AddTransferred(10_000_000);
        Thread.Sleep(300);
        tracker.AddTransferred(10_000_000);
        Assert.True(last.BytesPerSecond > 0);
        return (tracker, () => last);
    }

    [Fact]
    public void Antes_de_un_reintento_la_velocidad_vuelve_a_cero()
    {
        var (tracker, last) = Copying();
        tracker.RestartFile();
        Assert.Equal(0, last().BytesPerSecond);
        Assert.Equal(0, last().CurrentFileBytes);
    }

    [Theory]
    [InlineData(CopyPhase.WaitingForDevice)]
    [InlineData(CopyPhase.WaitingForSpace)]
    [InlineData(CopyPhase.WaitingForUser)]
    public void Esperando_no_hay_velocidad(CopyPhase phase)
    {
        var (tracker, last) = Copying();
        tracker.SetPhase(phase);
        Assert.Equal(phase, last().Phase);
        Assert.Equal(0, last().BytesPerSecond);
    }
}
