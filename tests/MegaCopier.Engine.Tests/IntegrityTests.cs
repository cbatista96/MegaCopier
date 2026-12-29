using System.Security.Cryptography;
using MegaCopier.Engine.Native;
using MegaCopier.Engine.Sync;
using Microsoft.Win32.SafeHandles;

namespace MegaCopier.Engine.Tests;

/// <summary>Casos en los que el resultado podía decir una cosa y los datos otra, o perderse la última copia buena.</summary>
public sealed class IntegrityTests : IDisposable
{
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private static CopyOptions Options() => new()
    {
        BlockSize = 64 * 1024,
        ChunkSize = 256 * 1024,
        ResumableThreshold = 512 * 1024,
        ProgressInterval = TimeSpan.Zero,
        RetryDelay = TimeSpan.Zero,
        RetryCount = 0,
        Conflict = ConflictPolicy.Overwrite,
    };

    private string Write(string relative, byte[] content, DateTime? modifiedUtc = null)
    {
        string path = _temp.Combine(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        if (modifiedUtc is { } when)
        {
            File.SetLastWriteTimeUtc(path, when);
        }

        return path;
    }

    private static byte[] Bytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static CopyEngine AcrossVolumes(CopyOptions options, IFaultInjector? faults = null) =>
        new(options) { FaultInjector = faults, SameVolumeOverride = (_, _) => false };

    /// <summary>Estropea lo escrito cada vez que se va a verificar, a partir de <paramref name="offset"/>.</summary>
    private sealed class LyingFastPath(long offset, string? onlyIfLongerThan = null) : IFaultInjector
    {
        private readonly CorruptBeforeVerify _corrupt = new(offset);

        public bool FastPaths => true;

        public Action<FaultPoint>? Observed { get; init; }

        public void Hit(FaultPoint at, long chunk, SafeFileHandle destination)
        {
            Observed?.Invoke(at);
            if (onlyIfLongerThan is null || RandomAccess.GetLength(destination) > long.Parse(onlyIfLongerThan))
            {
                _corrupt.Hit(at, chunk, destination);
            }
        }
    }

    // --- Verificación que falla: Delta y cifrado ---

    [Fact]
    public void Una_actualizacion_diferencial_que_no_verifica_devuelve_la_version_anterior()
    {
        byte[] old = Bytes(20 * 1024 * 1024, 1), fresh = (byte[])old.Clone();
        fresh[9_000_000] ^= 0xFF;
        string source = Write("src/disco.vhdx", fresh, DateTime.UtcNow.AddMinutes(5));
        string target = Write("dst/disco.vhdx", old);
        var options = Options();
        options.DeltaCopy = options.Verify = true;

        // El primer bloque no cambió, así que no está en el registro de deshacer: se estropea uno que sí.
        var result = new CopyEngine(options) { FaultInjector = new LyingFastPath(8 * 1024 * 1024) }
            .Run(new CopyJobRequest([source], _temp.Combine("dst")));

        Assert.Equal(FileErrorKind.HashMismatch, Assert.Single(result.Failures).Kind);
        Assert.True(File.ReadAllBytes(target).AsSpan().SequenceEqual(old));
        Assert.Empty(Directory.GetFiles(_temp.Combine("dst"), "*.mc*"));
    }

    [Theory]
    [InlineData(0)]    // cabecera
    [InlineData(4096)] // contenido
    public void Una_copia_cifrada_que_no_verifica_falla_sola_y_conserva_la_anterior(long offset)
    {
        Write("src/a.bin", Bytes(300_000, 1));
        Write("src/b.bin", Bytes(1_000, 2));
        byte[] previous = Bytes(500, 3);
        string target = Write("dst/src/a.bin.mcenc", previous);
        var options = Options();
        options.Encrypt = options.Verify = true;
        options.EncryptionPassword = "de-prueba";

        var result = new CopyEngine(options) { FaultInjector = new LyingFastPath(offset, onlyIfLongerThan: "100000") }
            .Run(new CopyJobRequest([_temp.Combine("src")], _temp.Combine("dst")));

        Assert.Equal(FileErrorKind.HashMismatch, Assert.Single(result.Failures).Kind);
        Assert.Equal(1, result.FilesCopied); // el otro archivo se copia igual
        Assert.Equal(previous, File.ReadAllBytes(target));
        Assert.True(File.Exists(_temp.Combine("dst/src/b.bin.mcenc")));
        Assert.Empty(Directory.GetFiles(_temp.Combine("dst"), "*.mcpart", SearchOption.AllDirectories));
    }

    // --- Copia diferencial: siempre se puede deshacer ---

    [Fact]
    public void El_registro_para_deshacer_existe_antes_de_que_el_archivo_pierda_su_nombre()
    {
        byte[] old = Bytes(17 * 1024 * 1024, 1);
        string target = Write("dst/disco.vhdx", old);
        string source = Write("src/disco.vhdx", Bytes(17 * 1024 * 1024, 2), DateTime.UtcNow.AddMinutes(5));
        var options = Options();
        options.DeltaCopy = true;
        long undoLength = -1;
        var faults = new LyingFastPath(0)
        {
            Observed = at =>
            {
                if (at == FaultPoint.DeltaStarted)
                {
                    // Un corte justo aquí: ¿hay con qué devolverle el nombre?
                    undoLength = new FileInfo(target + FileTransfer.UndoSuffix) is { Exists: true } undo ? undo.Length : -1;
                }
            },
        };

        Assert.True(new CopyEngine(options) { FaultInjector = faults }.Run(new CopyJobRequest([source], _temp.Combine("dst"))).Success);
        Assert.Equal(8, undoLength);
    }

    [Fact]
    public void Un_corte_entre_crear_el_registro_y_renombrar_no_pierde_el_archivo()
    {
        byte[] old = Bytes(1000, 1);
        string target = Write("dst/disco.vhdx", old);
        File.WriteAllBytes(target + FileTransfer.UndoSuffix, BitConverter.GetBytes((long)old.Length));

        FileTransfer.RestoreDelta(target);

        Assert.Equal(old, File.ReadAllBytes(target));
        Assert.False(File.Exists(target + FileTransfer.UndoSuffix));
    }

    [Fact]
    public void Se_puede_deshacer_una_actualizacion_con_mas_de_2_GB_cambiados()
    {
        const int block = 1024 * 1024;
        const int records = 2100;
        byte[] first = Bytes(block, 9);
        string target = _temp.Combine("disco.vhdx");
        File.WriteAllBytes(target + FileTransfer.PartialSuffix, new byte[block]);
        using (var undo = new FileStream(target + FileTransfer.UndoSuffix, FileMode.CreateNew, FileAccess.ReadWrite))
        {
            Assert.True(Win32.SetSparse(undo.SafeFileHandle)); // ocupa poco: los datos de los demás registros son huecos
            undo.Write(BitConverter.GetBytes((long)block));
            for (int i = 0; i < records; i++)
            {
                undo.Position = 8 + (i * (12L + block));
                undo.Write(BitConverter.GetBytes(0L));
                undo.Write(BitConverter.GetBytes(block));
                if (i == 0)
                {
                    undo.Write(first); // el más antiguo es el que manda: se deshace del último al primero
                }
            }

            undo.SetLength(8 + (records * (12L + block)));
        }

        Assert.True(FileTransfer.RestoreDelta(target));
        Assert.True(File.ReadAllBytes(target).AsSpan().SequenceEqual(first));
    }

    // --- Modo rescate y reanudación ---

    private sealed class DamagedDisk(long start, long end, long crashChunk) : IFaultInjector
    {
        public void Hit(FaultPoint point, long chunkIndex, SafeFileHandle destination)
        {
            if (point == FaultPoint.AfterJournalAppend && chunkIndex == crashChunk)
            {
                throw new SimulatedPowerLoss();
            }
        }

        public void BeforeRead(long offset, int length)
        {
            if (offset < end && offset + length > start)
            {
                throw new IOException("Error de datos (comprobación de redundancia cíclica).", unchecked((int)0x80070017));
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Reanudar_un_rescate_no_olvida_los_huecos_ni_borra_el_original(bool move, bool verify)
    {
        byte[] data = Bytes(3_000_000, 5);
        string source = Write("src/video.mp4", data);
        var options = Options();
        options.RescueMode = true;
        options.Move = move;
        options.Verify = verify;
        var request = new CopyJobRequest([source], _temp.Combine("dst"));
        Assert.Throws<SimulatedPowerLoss>(() => AcrossVolumes(options, new DamagedDisk(600_000, 601_000, crashChunk: 7)).Run(request));

        var result = AcrossVolumes(options, new DamagedDisk(600_000, 601_000, crashChunk: -1)).Run(request);

        Assert.Equal(FileErrorKind.PartlyUnreadable, Assert.Single(result.Failures).Kind);
        Assert.Equal(8 * options.ChunkSize, result.BytesResumed); // lo rescatado antes del corte no se vuelve a pedir al disco dañado
        Assert.True(File.Exists(source));
        byte[] copy = File.ReadAllBytes(_temp.Combine("dst/video.mp4"));
        const int badStart = 598_016, badEnd = 602_112; // el trozo de 4 KB que toca la zona dañada
        Assert.True(copy.AsSpan(0, badStart).SequenceEqual(data.AsSpan(0, badStart)));
        Assert.True(copy.AsSpan(badEnd).SequenceEqual(data.AsSpan(badEnd)));
        Assert.False(copy.AsSpan(badStart, badEnd - badStart).ContainsAnyExcept((byte)0));
    }

    [Fact]
    public void Si_el_origen_se_estropea_donde_ya_se_copio_se_aprovecha_lo_copiado()
    {
        byte[] data = Bytes(3_000_000, 5);
        string source = Write("src/video.mp4", data);
        var request = new CopyJobRequest([source], _temp.Combine("dst"));
        Assert.Throws<SimulatedPowerLoss>(() => AcrossVolumes(Options(), new CrashAt(FaultPoint.AfterJournalAppend, 7)).Run(request));

        // El disco empieza a fallar en un sector que ya estaba copiado y comprobado: la copia se puede completar.
        var result = AcrossVolumes(Options(), new DamagedDisk(600_000, 601_000, crashChunk: -1)).Run(request);

        Assert.Empty(result.Failures);
        Assert.True(File.ReadAllBytes(_temp.Combine("dst/video.mp4")).AsSpan().SequenceEqual(data));
    }

    // --- Mover: nunca se borra la última copia buena ---

    [Fact]
    public void Mover_no_borra_el_origen_si_el_destino_solo_coincide_en_tamano_y_fecha()
    {
        var when = new DateTime(2025, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        byte[] good = Bytes(700_000, 1), broken = (byte[])good.Clone();
        broken[350_000] ^= 0xFF;
        string source = Write("src/foto.raw", good, when);
        string same = Write("src/igual.raw", good, when);
        string target = Write("dst/src/foto.raw", broken, when);
        Write("dst/src/igual.raw", good, when);
        var options = Options();
        options.Move = true;

        var result = AcrossVolumes(options).Run(new CopyJobRequest([_temp.Combine("src")], _temp.Combine("dst")));

        Assert.True(File.Exists(source) || File.ReadAllBytes(target).AsSpan().SequenceEqual(good), "se perdió la única copia buena");
        Assert.Equal(Path.GetFullPath(source), Path.GetFullPath(Assert.Single(result.Failures).Source));
        Assert.False(File.Exists(same)); // el que sí era igual se da por movido
    }

    [Fact]
    public void Mover_con_el_origen_bloqueado_para_borrar_lo_dice_y_despues_termina()
    {
        byte[] data = Bytes(900_000, 1);
        string source = Write("src/a.bin", data);
        var options = Options();
        options.Move = options.Verify = true;
        var request = new CopyJobRequest([source], _temp.Combine("dst"));

        // Fallo después de confirmar el destino y antes de retirar el origen: hay dos copias buenas.
        using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failed = AcrossVolumes(options).Run(request);
            Assert.Equal(FileErrorKind.DeleteFailed, Assert.Single(failed.Failures).Kind);
        }

        Assert.Equal(data, File.ReadAllBytes(source));
        Assert.Equal(data, File.ReadAllBytes(_temp.Combine("dst/a.bin")));

        Assert.True(AcrossVolumes(options).Run(request with { Resumed = true }).Success);
        Assert.False(File.Exists(source));
        Assert.Equal(data, File.ReadAllBytes(_temp.Combine("dst/a.bin")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mover_cifrando_compara_el_contenido_antes_de_quitar_el_original(bool damaged)
    {
        var when = new DateTime(2025, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        string source = Write("src/a.bin", Bytes(2_500_000, 1), when);
        var options = Options();
        options.Encrypt = true;
        options.EncryptionPassword = "de-prueba";
        var request = new CopyJobRequest([_temp.Combine("src")], _temp.Combine("dst"));
        Assert.True(AcrossVolumes(options).Run(request).Success);
        string encrypted = _temp.Combine("dst/src/a.bin.mcenc");
        if (damaged)
        {
            using var stream = new FileStream(encrypted, FileMode.Open, FileAccess.ReadWrite);
            stream.Position = 1_500_000;
            stream.WriteByte((byte)(stream.ReadByte() ^ 0xFF));
        }

        File.SetLastWriteTimeUtc(encrypted, when);
        options.Move = true;

        var result = AcrossVolumes(options).Run(request);

        Assert.Equal(damaged, File.Exists(source));
        Assert.Equal(damaged ? 1 : 0, result.Failures.Count);
    }

    [Fact]
    public void Mover_conservando_ambos_compara_con_la_copia_que_coincide()
    {
        var when = new DateTime(2025, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        string source = Write("src/a.bin", Bytes(5_000, 1), when);
        Write("dst/src/a.bin", Bytes(7_000, 2), when);
        Write("dst/src/a (2).bin", Bytes(5_000, 1), when); // llegó antes de un corte
        var options = Options();
        options.Move = true;
        options.Conflict = ConflictPolicy.KeepBoth;

        Assert.Empty(AcrossVolumes(options).Run(new CopyJobRequest([_temp.Combine("src")], _temp.Combine("dst"))).Failures);

        Assert.False(File.Exists(source));
        Assert.Equal(2, Directory.GetFiles(_temp.Combine("dst/src")).Length);
    }

    [Fact]
    public void Volver_a_copiar_solo_del_original_no_cuenta_dos_veces_el_avance()
    {
        byte[] data = Bytes(70_000_000, 1), tampered = (byte[])data.Clone();
        tampered[30_000_000] ^= 0xFF;
        tampered[31_000_000] ^= 0xFF;
        var when = DateTime.UtcNow.AddDays(-3);
        Write("nas1/pelis/video.mkv", data, when);
        Write("nas2/pelis/video.mkv", tampered, when);
        var engine = new CopyEngine(new CopyOptions { AlternateSources = [_temp.Combine("nas2", "pelis")], Verify = true, ProgressInterval = TimeSpan.Zero });
        long most = 0;
        engine.ProgressChanged += p => most = Math.Max(most, p.CompletedBytes);

        Assert.Empty(engine.Run(new CopyJobRequest([_temp.Combine("nas1", "pelis")], _temp.Combine("destino"))).Failures);

        Assert.True(File.ReadAllBytes(_temp.Combine("destino/pelis/video.mkv")).AsSpan().SequenceEqual(data));
        Assert.True(most <= data.Length, $"el avance llegó a {most} de {data.Length}");
    }

    // --- Carpeta de versiones ---

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Al_mover_lo_reemplazado_tambien_se_guarda_en_versiones(bool sameVolume)
    {
        Write("src/informe.txt", "nuevo"u8.ToArray());
        Write("dst/src/informe.txt", "anterior"u8.ToArray());
        var options = Options();
        options.Move = true;
        options.VersionsFolder = ".versiones";
        var engine = new CopyEngine(options) { SameVolumeOverride = (_, _) => sameVolume };

        Assert.True(engine.Run(new CopyJobRequest([_temp.Combine("src")], _temp.Combine("dst"))).Success);

        Assert.Equal("nuevo", File.ReadAllText(_temp.Combine("dst/src/informe.txt")));
        string kept = Assert.Single(Directory.GetFiles(_temp.Combine("dst/.versiones"), "*", SearchOption.AllDirectories));
        Assert.Equal("anterior", File.ReadAllText(kept));
    }

    [Theory]
    [InlineData(200_000)]   // camino rápido
    [InlineData(3_000_000)] // por bloques
    public void Con_versiones_una_copia_fallida_deja_el_archivo_anterior_en_su_sitio(int length)
    {
        string source = Write("src/datos.bin", Bytes(length, 1));
        string target = Write("dst/datos.bin", "anterior"u8.ToArray());
        var options = Options();
        options.Verify = true;
        options.VersionsFolder = ".versiones";

        var result = new CopyEngine(options) { FaultInjector = new LyingRepair() }.Run(new CopyJobRequest([source], _temp.Combine("dst")));

        Assert.Single(result.Failures);
        Assert.True(File.Exists(target), "el archivo anterior desapareció de su sitio");
        Assert.Equal("anterior", File.ReadAllText(target));
    }

    /// <summary>Estropea lo escrito al verificar y hace fallar la reparación (el origen ya no se puede leer).</summary>
    private sealed class LyingRepair : IFaultInjector
    {
        private readonly CorruptBeforeVerify _corrupt = new(0);
        private bool _verifying;

        public bool FastPaths => true;

        public void Hit(FaultPoint at, long chunk, SafeFileHandle destination)
        {
            _corrupt.Hit(at, chunk, destination);
            _verifying |= at == FaultPoint.BeforeVerify;
        }

        public void BeforeRead(long offset, int length)
        {
            if (_verifying)
            {
                throw new IOException("Origen desconectado al reparar.");
            }
        }
    }

    [Fact]
    public void Un_destino_en_uso_con_versiones_no_detiene_los_demas()
    {
        Write("src/a.txt", "a nuevo"u8.ToArray());
        Write("src/b.txt", "b nuevo"u8.ToArray());
        string busy = Write("dst/src/a.txt", "a anterior"u8.ToArray());
        Write("dst/src/b.txt", "b anterior"u8.ToArray());
        var options = Options();
        options.VersionsFolder = ".versiones";

        CopyJobResult result;
        using (new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            result = new CopyEngine(options).Run(new CopyJobRequest([_temp.Combine("src")], _temp.Combine("dst")));
        }

        Assert.EndsWith("a.txt", Assert.Single(result.Failures).Source);
        Assert.Equal("a anterior", File.ReadAllText(busy));
        Assert.Equal("b nuevo", File.ReadAllText(_temp.Combine("dst/src/b.txt")));
    }

    // --- Varios orígenes ---

    [Fact]
    public void Si_una_copia_alternativa_falla_al_final_se_copia_solo_del_original()
    {
        byte[] data = RandomNumberGenerator.GetBytes(70_000_000);
        var when = DateTime.UtcNow.AddDays(-3);
        string source = Write("nas1/pelis/video.mkv", data, when);
        string other = Write("nas2/pelis/video.mkv", data, when);
        var options = new CopyOptions { AlternateSources = [_temp.Combine("nas2", "pelis")], RetryCount = 0, ProgressInterval = TimeSpan.Zero };
        var engine = new CopyEngine(options);

        // La otra copia bloquea un tramo cerca del final: sus trozos pendientes los tiene que hacer alguien.
        using var locked = new FileStream(other, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        locked.Lock(8 * 1024 * 1024, 8 * 1024 * 1024);
        locked.Lock(24 * 1024 * 1024, 40 * 1024 * 1024);

        var result = engine.Run(new CopyJobRequest([_temp.Combine("nas1", "pelis")], _temp.Combine("destino")));

        Assert.Empty(result.Failures);
        Assert.True(File.ReadAllBytes(_temp.Combine("destino/pelis/video.mkv")).AsSpan().SequenceEqual(data));
        Assert.True(File.Exists(source));
    }

    // --- Sincronizar con una carpeta que no se puede leer ---

    [Theory]
    [InlineData(SyncDirection.TwoWay)]
    [InlineData(SyncDirection.LeftToRight)]
    public void Una_subcarpeta_ilegible_no_se_toma_por_borrada(SyncDirection direction)
    {
        Write("izq/fotos/a.jpg", "a"u8.ToArray());
        Write("izq/suelto.txt", "s"u8.ToArray());
        Directory.CreateDirectory(_temp.Combine("der"));
        CopyJobResult Sync(bool unreadable) => new CopyEngine(new CopyOptions { Operation = JobOperation.Sync, SyncDirection = direction })
        {
            SyncStateFolder = _temp.Combine("estado"),
            SyncUseRecycleBin = false,
            SyncListFolder = folder => unreadable && folder.FullName == _temp.Combine("izq", "fotos")
                ? throw new UnauthorizedAccessException("Acceso denegado")
                : folder.EnumerateFileSystemInfos(),
        }.Run(new CopyJobRequest([_temp.Combine("izq")], _temp.Combine("der")));
        Assert.Empty(Sync(unreadable: false).Failures);
        Write("izq/suelto.txt", "s2"u8.ToArray(), DateTime.UtcNow.AddMinutes(5));

        var result = Sync(unreadable: true);

        Assert.True(File.Exists(_temp.Combine("der/fotos/a.jpg")), "se retiró del otro lado algo que no se borró");
        Assert.Equal(FileErrorKind.AccessDenied, Assert.Single(result.Failures).Kind);
        Assert.Equal("s2", File.ReadAllText(_temp.Combine("der/suelto.txt"))); // lo demás sí se sincroniza

        var again = Sync(unreadable: false);
        Assert.Empty(again.Failures);
        Assert.Equal(0, again.FilesCopied + again.FilesDeleted);
        Assert.True(File.Exists(_temp.Combine("izq/fotos/a.jpg")));
    }

    [Fact]
    public void Cancelar_una_sincronizacion_a_medias_no_se_interpreta_despues_como_un_borrado()
    {
        Write("izq/a.bin", Bytes(3_000_000, 1));
        Directory.CreateDirectory(_temp.Combine("der"));
        CopyEngine Engine() => new(new CopyOptions { Operation = JobOperation.Sync, SyncDirection = SyncDirection.TwoWay, ProgressInterval = TimeSpan.Zero, BlockSize = 64 * 1024, ChunkSize = 256 * 1024 })
        {
            SyncStateFolder = _temp.Combine("estado"),
            SyncUseRecycleBin = false,
        };
        var request = new CopyJobRequest([_temp.Combine("izq")], _temp.Combine("der"));
        Assert.Empty(Engine().Run(request).Failures);
        byte[] changed = Bytes(3_000_000, 2);
        Write("izq/a.bin", changed, DateTime.UtcNow.AddMinutes(5));

        using var cancellation = new CancellationTokenSource();
        var engine = Engine();
        engine.ProgressChanged += p =>
        {
            if (p.CompletedBytes > 1_000_000)
            {
                cancellation.Cancel();
            }
        };
        Assert.ThrowsAny<OperationCanceledException>(() => engine.Run(request, cancellation.Token));

        Assert.Empty(Engine().Run(request).Failures);
        Assert.Equal(changed, File.ReadAllBytes(_temp.Combine("izq/a.bin")));
        Assert.Equal(changed, File.ReadAllBytes(_temp.Combine("der/a.bin")));
    }

    // --- Dos trabajos hacia el mismo archivo ---

    [Theory]
    [InlineData(400_000)]
    [InlineData(6_000_000)]
    public void Dos_trabajos_al_mismo_destino_nunca_mezclan_contenidos(int length)
    {
        byte[] a = Bytes(length, 1), b = Bytes(length, 2), other = Bytes(length, 3);
        string sourceA = Write("a/datos.bin", a), sourceB = Write("b/datos.bin", b), sourceC = Write("c/otro.bin", other);
        for (int round = 0; round < 15; round++)
        {
            string destination = _temp.Combine("dst" + round);
            var results = new CopyJobResult[3];
            string[] sources = [sourceA, sourceB, sourceC];
            Parallel.For(0, 3, new ParallelOptions { MaxDegreeOfParallelism = 3 }, i =>
            {
                var options = Options();
                options.Verify = true;
                results[i] = new CopyEngine(options).Run(new CopyJobRequest([sources[i]], destination));
            });

            Assert.True(results[2].Success); // el independiente no se entera
            Assert.Equal(other, File.ReadAllBytes(Path.Combine(destination, "otro.bin")));
            Assert.True(results[0].Success || results[1].Success, string.Join(" | ", results.SelectMany(r => r.Failures).Select(f => f.Message)));
            byte[] final = File.ReadAllBytes(Path.Combine(destination, "datos.bin"));
            Assert.True((results[0].Success && final.AsSpan().SequenceEqual(a)) || (results[1].Success && final.AsSpan().SequenceEqual(b)), "contenido mezclado o de un trabajo que dijo que falló");
        }
    }

    // --- Cancelar en cada fase ---

    [Theory]
    [InlineData(CopyPhase.Copying, false)]
    [InlineData(CopyPhase.Copying, true)]
    [InlineData(CopyPhase.Verifying, false)]
    [InlineData(CopyPhase.Verifying, true)]
    [InlineData(CopyPhase.Validating, false)]
    public void Pausar_y_cancelar_en_cualquier_fase_conserva_lo_anterior_y_se_puede_retomar(CopyPhase phase, bool move)
    {
        byte[] data = Bytes(5_000_000, 1);
        string source = Write("src/a.bin", data);
        string target = Write("dst/a.bin", "anterior"u8.ToArray());
        var options = Options();
        options.Verify = true;
        options.Move = move;
        var request = new CopyJobRequest([source], _temp.Combine("dst"));
        if (phase == CopyPhase.Validating)
        {
            Assert.Throws<SimulatedPowerLoss>(() => AcrossVolumes(options, new CrashAt(FaultPoint.AfterJournalAppend, 10)).Run(request));
        }

        using var cancellation = new CancellationTokenSource();
        var engine = AcrossVolumes(options);
        int reached = 0;
        engine.ProgressChanged += p =>
        {
            if (p.Phase == phase && p.CompletedBytes >= (phase == CopyPhase.Copying ? 1_000_000 : 0) && Interlocked.Exchange(ref reached, 1) == 0)
            {
                engine.Controller.Pause();
                _ = Task.Run(async () =>
                {
                    await Task.Delay(30);
                    engine.Controller.Resume();
                    engine.Controller.Pause();
                    await Task.Delay(30);
                    cancellation.Cancel(); // cancelar estando en pausa
                });
            }
        };

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.ThrowsAny<OperationCanceledException>(() => engine.Run(request, cancellation.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal(1, reached);
        Assert.Equal("anterior", File.ReadAllText(target));
        Assert.Equal(data, File.ReadAllBytes(source));

        var result = AcrossVolumes(options).Run(request with { Resumed = true });
        Assert.True(result.Success);
        Assert.Equal(data, File.ReadAllBytes(target));
        Assert.Equal(!move, File.Exists(source));
        Assert.Empty(Directory.GetFiles(_temp.Combine("dst"), "*.mc*"));
    }

    // --- Lo que se anuncia al simular es lo que pasa ---

    [Theory]
    [InlineData(CopyMode.Copy, ConflictPolicy.Overwrite)]
    [InlineData(CopyMode.Copy, ConflictPolicy.Skip)]
    [InlineData(CopyMode.Copy, ConflictPolicy.KeepBoth)]
    [InlineData(CopyMode.Copy, ConflictPolicy.OverwriteIfNewer)]
    [InlineData(CopyMode.Copy, ConflictPolicy.OverwriteIfDifferentSize)]
    [InlineData(CopyMode.Mirror, ConflictPolicy.Overwrite)]
    [InlineData(CopyMode.UpdateExisting, ConflictPolicy.Overwrite)]
    public void La_simulacion_anuncia_lo_mismo_que_despues_ocurre(CopyMode mode, ConflictPolicy policy)
    {
        var old = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Write("src/nuevo.txt", Bytes(10, 1), old);
        Write("src/igual.txt", Bytes(20, 2), old);
        Write("src/mas-reciente.txt", Bytes(30, 3), old.AddDays(9));
        Write("src/mas-antiguo.txt", Bytes(40, 4), old);
        Write("src/sub/otro-tamano.txt", Bytes(50, 5), old);
        Write("dst/src/igual.txt", Bytes(20, 2), old);
        Write("dst/src/mas-reciente.txt", Bytes(30, 6), old);
        Write("dst/src/mas-antiguo.txt", Bytes(40, 7), old.AddDays(9));
        Write("dst/src/sub/otro-tamano.txt", Bytes(51, 8), old);
        Write("dst/src/sobra.txt", Bytes(5, 9), old);
        string[] Tree() => [.. Directory.GetFiles(_temp.Combine("dst"), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(f => f + "|" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))) + "|" + File.GetLastWriteTimeUtc(f).Ticks)];
        (CopyJobResult Result, string[] Actions) Run(bool dryRun)
        {
            var options = Options();
            options.Mode = mode;
            options.Conflict = policy;
            options.DryRun = dryRun;
            var engine = new CopyEngine(options);
            var result = engine.Run(new CopyJobRequest([_temp.Combine("src")], _temp.Combine("dst")));
            return (result, [.. engine.Files.Snapshot().Select(i => $"{Path.GetFileName(i.Source)}:{Simple(i.Action)}").Order(StringComparer.Ordinal)]);
        }

        // El motivo del reemplazo solo se detalla al simular; «conservar ambos» crea un archivo nuevo.
        static string Simple(PlannedAction action) => action switch
        {
            PlannedAction.ReplaceNewer or PlannedAction.ReplaceSize => nameof(PlannedAction.Replace),
            PlannedAction.KeepBoth => nameof(PlannedAction.Copy),
            _ => action.ToString(),
        };

        string[] before = Tree();
        var planned = Run(dryRun: true);
        Assert.Equal(before, Tree());
        var real = Run(dryRun: false);

        Assert.Equal(planned.Actions, real.Actions);
        Assert.Equal((planned.Result.FilesCopied, planned.Result.FilesSkipped, planned.Result.FilesDeleted), (real.Result.FilesCopied, real.Result.FilesSkipped, real.Result.FilesDeleted));
        Assert.Empty(real.Result.Failures);
    }
}
