namespace MegaCopier.Engine.Tests;

public sealed class ResumeTests : IDisposable
{
    // Tamaños pequeños para que las pruebas sean rápidas pero recorran muchos bloques.
    private const int Block = 64 * 1024;
    private const long Chunk = 256 * 1024;
    private const long FileLength = (3 * 1024 * 1024) + 1234; // 13 bloques, el último incompleto y sin alinear

    private readonly TempDir _temp = new();
    private readonly string _source;
    private readonly string _destinationDir;
    private readonly string _destination;

    public ResumeTests()
    {
        _source = _temp.Combine("origen.bin");
        _destinationDir = _temp.Combine("destino");
        _destination = Path.Combine(_destinationDir, "origen.bin");
        Directory.CreateDirectory(_destinationDir);
        TestFiles.Create(_source, FileLength, seed: 42);
    }

    public void Dispose() => _temp.Dispose();

    private static CopyOptions Options(bool unbuffered = true, bool verify = false) => new()
    {
        BlockSize = Block,
        ChunkSize = Chunk,
        ReadQueueDepth = 3,
        WriteQueueDepth = 3,
        ResumableThreshold = 512 * 1024,
        UseUnbufferedIo = unbuffered,
        Verify = verify,
        RetryDelay = TimeSpan.Zero,
    };

    private CopyJobResult Run(CopyOptions options, IFaultInjector? faults = null)
    {
        var engine = new CopyEngine(options) { FaultInjector = faults };
        return engine.Run(new CopyJobRequest([_source], _destinationDir));
    }

    private void Crash(FaultPoint point, long chunk, CopyOptions? options = null) =>
        Assert.Throws<SimulatedPowerLoss>(() => Run(options ?? Options(), new CrashAt(point, chunk)));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Copia_completa_identica(bool unbuffered)
    {
        var result = Run(Options(unbuffered));

        Assert.True(result.Success);
        Assert.Equal(FileLength, result.BytesTransferred);
        TestFiles.AssertSameContent(_source, _destination);
        Assert.False(File.Exists(_destination + ".mcpart"));
        Assert.False(File.Exists(_destination + ".mcjournal"));
        Assert.Equal(File.GetLastWriteTimeUtc(_source), File.GetLastWriteTimeUtc(_destination));
    }

    [Fact]
    public void Corte_tras_confirmar_un_bloque_continua_desde_el_siguiente()
    {
        Crash(FaultPoint.AfterJournalAppend, chunk: 5);

        Assert.False(File.Exists(_destination), "El archivo final no debe existir a medio copiar.");
        Assert.True(File.Exists(_destination + ".mcpart"));

        var result = Run(Options());

        Assert.Equal(6 * Chunk, result.BytesResumed);
        Assert.Equal(FileLength - (6 * Chunk), result.BytesTransferred);
        Assert.Equal(1, result.FilesResumed);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Fact]
    public void Corte_entre_vaciado_y_journal_no_cuenta_el_bloque_sin_anotar()
    {
        Crash(FaultPoint.AfterChunkFlush, chunk: 5);

        var result = Run(Options());

        Assert.Equal(5 * Chunk, result.BytesResumed);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Fact]
    public void Corte_a_mitad_de_bloque_reanuda_desde_el_ultimo_confirmado()
    {
        Crash(FaultPoint.AfterBlockWrite, chunk: 7);

        var result = Run(Options());

        Assert.Equal(7 * Chunk, result.BytesResumed);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Fact]
    public void Datos_perdidos_en_el_ultimo_bloque_se_detectan_y_se_recopian()
    {
        Crash(FaultPoint.AfterJournalAppend, chunk: 5);

        // El disco "mintió": el bloque 5 figura como confirmado pero contiene basura.
        using (var stream = new FileStream(_destination + ".mcpart", FileMode.Open, FileAccess.Write))
        {
            stream.Position = (5 * Chunk) + 100;
            stream.Write(new byte[500]);
        }

        var result = Run(Options());

        Assert.Equal(1, result.ChunksRejectedOnResume);
        Assert.Equal(5 * Chunk, result.BytesResumed);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    public void Un_byte_alterado_en_un_bloque_confirmado_antiguo_se_detecta_con_o_sin_verificar(bool verify, int chunk)
    {
        Crash(FaultPoint.AfterJournalAppend, chunk: 5, Options(verify: verify));

        // Mismo tamaño, identidad y fecha: solo cambia un byte de un bloque confirmado que no es de los últimos.
        using (var stream = new FileStream(_destination + ".mcpart", FileMode.Open, FileAccess.Write))
        {
            stream.Position = (chunk * Chunk) + 777;
            stream.WriteByte(0xA5);
        }

        var result = Run(Options(verify: verify));

        Assert.Equal(6 - chunk, result.ChunksRejectedOnResume);
        Assert.Equal(chunk * Chunk, result.BytesResumed);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Parcial_truncado_a_tres_bloques_y_con_un_byte_alterado_no_publica_datos_incorrectos(bool verify)
    {
        Crash(FaultPoint.AfterJournalAppend, chunk: 5, Options(verify: verify));
        File.WriteAllBytes(_destination, [9, 9, 9]); // destino anterior
        byte[] previous = File.ReadAllBytes(_destination);

        using (var stream = new FileStream(_destination + ".mcpart", FileMode.Open, FileAccess.Write))
        {
            stream.SetLength(3 * Chunk);
            stream.Position = 777;
            stream.WriteByte(0xA5);
        }

        var options = Options(verify: verify);
        var result = Run(options);

        Assert.True(result.Success);
        Assert.Equal(0, result.BytesResumed);
        Assert.NotEqual(previous, File.ReadAllBytes(_destination));
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    public void Un_byte_cambiado_en_el_origen_dentro_de_un_bloque_confirmado_se_recopia_desde_ese_bloque(bool verify, int chunk)
    {
        Crash(FaultPoint.AfterJournalAppend, chunk: 5, Options(verify: verify));

        // Mismo tamaño, fecha e índice de archivo: el diario aún tiene los hashes de los datos antiguos.
        var date = File.GetLastWriteTimeUtc(_source);
        using (var stream = new FileStream(_source, FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Position = (chunk * Chunk) + 777;
            int old = stream.ReadByte();
            stream.Position = (chunk * Chunk) + 777;
            stream.WriteByte((byte)(old ^ 0xFF));
        }

        File.SetLastWriteTimeUtc(_source, date);

        var result = Run(Options(verify: verify));

        Assert.Equal(chunk * Chunk, result.BytesResumed);
        TestFiles.AssertSameContent(_source, _destination);
    }

    public static TheoryData<int, int, bool> Cortes()
    {
        var data = new TheoryData<int, int, bool>();
        foreach (var point in new[] { FaultPoint.AfterBlockWrite, FaultPoint.AfterChunkFlush, FaultPoint.AfterJournalAppend })
        {
            foreach (int chunk in new[] { 0, 6, 12 }) // primero, mitad y último (incompleto)
            {
                data.Add((int)point, chunk, false);
                data.Add((int)point, chunk, true);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cortes))]
    public void Dos_cortes_seguidos_en_cualquier_punto_no_duplican_ni_saltan_bytes(int point, int chunk, bool verify)
    {
        Crash((FaultPoint)point, chunk, Options(verify: verify));

        Assert.False(File.Exists(_destination));
        Assert.True(File.Exists(_destination + ".mcpart"));
        Assert.True(File.Exists(_destination + ".mcjournal"));

        long committed = (FaultPoint)point == FaultPoint.AfterJournalAppend ? Math.Min((chunk + 1) * Chunk, FileLength) : chunk * Chunk;
        if (chunk + 2 <= 11)
        {
            Crash(FaultPoint.AfterJournalAppend, chunk + 2, Options(verify: verify));
            committed = (chunk + 3) * Chunk;
            Assert.False(File.Exists(_destination));
        }

        var result = Run(Options(verify: verify));

        Assert.True(result.Success);
        Assert.Equal(committed, result.BytesResumed);
        Assert.Equal(FileLength, result.BytesResumed + result.BytesTransferred);
        TestFiles.AssertSameContent(_source, _destination);
        Assert.False(File.Exists(_destination + ".mcpart"));
        Assert.False(File.Exists(_destination + ".mcjournal"));
    }

    [Fact]
    public void Basura_al_final_del_journal_se_ignora()
    {
        Crash(FaultPoint.AfterJournalAppend, chunk: 5);

        using (var stream = new FileStream(_destination + ".mcjournal", FileMode.Append))
        {
            stream.Write(new byte[20] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20 });
        }

        var result = Run(Options());

        Assert.Equal(6 * Chunk, result.BytesResumed);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Fact]
    public void Registro_roto_por_el_apagon_se_descarta()
    {
        Crash(FaultPoint.AfterJournalAppend, chunk: 5);

        // Rompe el CRC del último registro (el del bloque 5).
        using (var stream = new FileStream(_destination + ".mcjournal", FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Position = 512 + (5 * 32) + 30;
            stream.WriteByte(0xFF);
        }

        var result = Run(Options());

        Assert.Equal(5 * Chunk, result.BytesResumed);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Fact]
    public void Si_el_origen_cambio_se_empieza_de_cero()
    {
        Crash(FaultPoint.AfterJournalAppend, chunk: 5);

        TestFiles.Create(_source, FileLength, seed: 7);
        File.SetLastWriteTimeUtc(_source, DateTime.UtcNow.AddMinutes(1));

        var result = Run(Options());

        Assert.Equal(0, result.BytesResumed);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Fact]
    public void Cabecera_del_journal_danada_empieza_de_cero()
    {
        Crash(FaultPoint.AfterJournalAppend, chunk: 5);

        using (var stream = new FileStream(_destination + ".mcjournal", FileMode.Open, FileAccess.Write))
        {
            stream.Position = 10;
            stream.WriteByte(0x55);
        }

        var result = Run(Options());

        Assert.Equal(0, result.BytesResumed);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Fact]
    public void Varios_cortes_seguidos_terminan_bien()
    {
        Crash(FaultPoint.AfterJournalAppend, chunk: 2);
        Crash(FaultPoint.AfterBlockWrite, chunk: 6);
        Crash(FaultPoint.AfterChunkFlush, chunk: 10);

        var result = Run(Options());

        Assert.Equal(10 * Chunk, result.BytesResumed);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Fact]
    public void Verificacion_detecta_y_repara_un_bloque_danado()
    {
        var result = Run(Options(verify: true), new CorruptBeforeVerify(3 * Chunk));

        Assert.Equal(1, result.ChunksRepaired);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 8)]
    [InlineData(8, 1)]
    [InlineData(6, 6)]
    public void Cualquier_profundidad_de_cola_copia_y_reanuda_bien(int reads, int writes)
    {
        var options = Options();
        options.ReadQueueDepth = reads;
        options.WriteQueueDepth = writes;

        Crash(FaultPoint.AfterBlockWrite, chunk: 4, options);
        var result = Run(options);

        Assert.Equal(4 * Chunk, result.BytesResumed);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Verificacion_repara_varios_bloques_danados(bool unbuffered)
    {
        var result = Run(Options(unbuffered, verify: true), new CorruptBeforeVerify(0, 2 * Chunk, 12 * Chunk));

        Assert.Equal(3, result.ChunksRepaired);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Fact]
    public async Task Pausar_detiene_la_copia_y_reanudar_la_termina()
    {
        var engine = new CopyEngine(Options());
        long committedWhilePaused = -1;
        using var paused = new ManualResetEventSlim();
        engine.ChunkCommitted += (_, bytes) =>
        {
            if (bytes == 2 * Chunk)
            {
                engine.Controller.Pause();
                paused.Set();
            }
        };

        var task = engine.RunAsync(new CopyJobRequest([_source], _destinationDir));
        Assert.True(paused.Wait(TimeSpan.FromSeconds(10)));

        // Durante la pausa no se confirma nada más.
        long before = new FileInfo(_destination + ".mcjournal").Length;
        await Task.Delay(300);
        committedWhilePaused = new FileInfo(_destination + ".mcjournal").Length - before;
        Assert.False(task.IsCompleted);

        engine.Controller.Resume();
        var result = await task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, committedWhilePaused);
        Assert.True(result.Success);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Fact]
    public void Cancelar_conserva_lo_copiado_y_se_puede_continuar()
    {
        using var cancellation = new CancellationTokenSource();
        var engine = new CopyEngine(Options());
        engine.ChunkCommitted += (_, bytes) =>
        {
            if (bytes >= 4 * Chunk)
            {
                cancellation.Cancel();
            }
        };

        Assert.ThrowsAny<OperationCanceledException>(() => engine.Run(new CopyJobRequest([_source], _destinationDir), cancellation.Token));
        Assert.True(File.Exists(_destination + ".mcjournal"));

        var result = Run(Options());

        Assert.True(result.BytesResumed >= 4 * Chunk);
        TestFiles.AssertSameContent(_source, _destination);
    }

    [Fact]
    public void Archivo_pequeno_cortado_se_recopia_entero()
    {
        string small = _temp.Combine("pequeno.bin");
        TestFiles.Create(small, 300 * 1024, seed: 3);
        var options = Options();

        Assert.Throws<SimulatedPowerLoss>(() =>
            new CopyEngine(options) { FaultInjector = new CrashAt(FaultPoint.AfterBlockWrite, 0) }
                .Run(new CopyJobRequest([small], _destinationDir)));

        var target = Path.Combine(_destinationDir, "pequeno.bin");
        Assert.False(File.Exists(target));

        var result = new CopyEngine(options).Run(new CopyJobRequest([small], _destinationDir));

        Assert.Equal(0, result.BytesResumed);
        TestFiles.AssertSameContent(small, target);
        Assert.False(File.Exists(target + ".mcpart"));
    }

    [Fact]
    public void Archivo_vacio_se_copia()
    {
        string empty = _temp.Combine("vacio.txt");
        File.WriteAllBytes(empty, []);

        var result = new CopyEngine(Options()).Run(new CopyJobRequest([empty], _destinationDir));

        Assert.True(result.Success);
        Assert.Equal(0, new FileInfo(Path.Combine(_destinationDir, "vacio.txt")).Length);
    }

    private string HashOfSource(FileHashAlgorithm algorithm)
    {
        var hasher = FileHasher.Create(algorithm)!;
        hasher.Append(File.ReadAllBytes(_source));
        return hasher.Finish();
    }

    private TransferItem ResumeAndGetItem(CopyOptions options)
    {
        var engine = new CopyEngine(options);
        var result = engine.Run(new CopyJobRequest([_source], _destinationDir));
        Assert.True(result.Success);
        Assert.True(result.BytesResumed > 0);
        TestFiles.AssertSameContent(_source, _destination);
        return Assert.Single(engine.Files.Snapshot());
    }

    [Theory]
    [InlineData(true, FileHashAlgorithm.XxHash3, 2)]
    [InlineData(false, FileHashAlgorithm.XxHash3, 2)]
    [InlineData(true, FileHashAlgorithm.Sha256, 6)]
    [InlineData(false, FileHashAlgorithm.Sha256, 11)]
    [InlineData(true, FileHashAlgorithm.XxHash3, 11)] // falta solo el último bloque, el incompleto
    public void Al_reanudar_con_verificacion_el_hash_es_el_del_archivo_entero(bool unbuffered, FileHashAlgorithm algorithm, long chunk)
    {
        var options = Options(unbuffered, verify: true);
        options.HashAlgorithm = algorithm;
        Crash(FaultPoint.AfterJournalAppend, chunk, options);

        var item = ResumeAndGetItem(options);

        Assert.Equal(HashOfSource(algorithm), item.SourceHash);
        Assert.Equal(item.SourceHash, item.DestinationHash);
        Assert.Equal(FileState.Verified, item.State);
    }

    [Fact]
    public void Al_reanudar_sin_nada_que_use_el_hash_no_se_relee_lo_copiado()
    {
        Crash(FaultPoint.AfterJournalAppend, chunk: 8);

        var item = ResumeAndGetItem(Options());

        Assert.Null(item.SourceHash); // ni verificar ni sumas: el hash no se calcula y la copia sigue al instante
    }

    [Fact]
    public void Sin_reanudar_el_hash_se_sigue_calculando_al_copiar()
    {
        var engine = new CopyEngine(Options());
        engine.Run(new CopyJobRequest([_source], _destinationDir));

        Assert.Equal(HashOfSource(FileHashAlgorithm.XxHash3), Assert.Single(engine.Files.Snapshot()).SourceHash);
    }

    [Fact]
    public void Al_reanudar_el_archivo_de_sumas_y_la_suma_guardada_tienen_el_hash_entero()
    {
        var options = Options();
        options.SaveChecksumFile = true;
        options.SaveHashStream = true;
        options.HashAlgorithm = FileHashAlgorithm.Sha256;
        Crash(FaultPoint.AfterJournalAppend, chunk: 4, options);

        var engine = new CopyEngine(options);
        Assert.True(engine.Run(new CopyJobRequest([_source], _destinationDir)).Success);

        string expected = HashOfSource(FileHashAlgorithm.Sha256);
        Assert.Equal(expected, Assert.Single(engine.Files.Snapshot()).SourceHash);
        Assert.Contains(expected, File.ReadAllText(engine.ChecksumFile!), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Al_reanudar_en_pausa_el_hash_espera_y_sale_bien()
    {
        var options = Options(verify: true);
        Crash(FaultPoint.AfterJournalAppend, chunk: 3, options);

        // Pausa al confirmar el primer bloque de la reanudación, con la tarea del hash leyendo aún lo ya copiado.
        var engine = new CopyEngine(options);
        int paused = 0;
        engine.ChunkCommitted += (_, _) =>
        {
            if (Interlocked.Exchange(ref paused, 1) == 0)
            {
                engine.Controller.Pause();
                Task.Delay(200).ContinueWith(_ => engine.Controller.Resume());
            }
        };
        Assert.True(engine.Run(new CopyJobRequest([_source], _destinationDir)).Success);
        Assert.Equal(1, paused);

        Assert.Equal(HashOfSource(FileHashAlgorithm.XxHash3), Assert.Single(engine.Files.Snapshot()).SourceHash);
    }
}
