using System.Runtime.CompilerServices;
using MegaCopier.Engine.Jobs;

namespace MegaCopier.Engine.Tests;

public sealed class QueueMemoryTests : IDisposable
{
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    /// <summary>MegaCopier puede estar abierto semanas: una copia que sale de la lista no puede seguir en memoria.</summary>
    [Fact]
    public void Una_copia_quitada_de_la_lista_se_libera()
    {
        var queue = new CopyQueue(new JobStore(_temp.Combine("trabajos")));
        var weak = CopyAndClear(queue);
        for (int i = 0; i < 50 && weak.IsAlive; i++)
        {
            Thread.Sleep(20);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.Empty(queue.Jobs);
        Assert.False(weak.IsAlive);
        GC.KeepAlive(queue);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference CopyAndClear(CopyQueue queue)
    {
        string source = _temp.Combine("a.txt");
        File.WriteAllText(source, "hola");
        var job = queue.Submit([source], Directory.CreateDirectory(_temp.Combine("destino")).FullName, new CopyOptions());
        Assert.True(SpinWait.SpinUntil(() => job.State == CopyJobState.Completed, TimeSpan.FromSeconds(20)));
        queue.Clear(job);
        return new WeakReference(job);
    }
}
