using System.Diagnostics;
using System.Text;
using MegaCopier.Engine.IO;
using MegaCopier.Engine.Remote;
using MegaCopier.Engine.Native;

namespace MegaCopier.Engine;

/// <summary>
/// Ejecuta un trabajo de copia (o de movimiento) completo sobre una lista viva de archivos (<see cref="Files"/>):
/// la interfaz puede reordenar, quitar o añadir archivos y saltar el actual mientras se copia.
/// Es reanudable sin estado propio: al volver a lanzar el mismo trabajo, los archivos ya terminados se reconocen
/// como idénticos y los grandes a medias continúan desde su journal.
/// </summary>
public sealed partial class CopyEngine
{
    private readonly CopyOptions _options;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string?> _volumeCache = new(StringComparer.OrdinalIgnoreCase);
    private ConflictAnswer? _conflictForAll;

    /// <summary>
    /// Un archivo individual en una copia nueva, o «Uno a uno» elegido en el aviso de carpeta: se pregunta también
    /// por los que parecen idénticos. Reanudar sigue omitiendo lo que ya terminó.
    /// </summary>
    private bool _askIdentical;

    private bool _skipAllErrors;

    /// <summary>Las preguntas de error van de una en una (los archivos pequeños se copian en paralelo).</summary>
    private readonly Lock _errorQuestion = new();
    private CancellationTokenSource? _currentFile;
    private ProgressTracker? _progress;
    private string _destinationRoot = "";

    public CopyEngine(CopyOptions? options = null)
    {
        _options = options ?? new CopyOptions();
        _options.Validate();
        Files.Changed += change =>
        {
            if (change.Kind is TransferListChangeKind.Added or TransferListChangeKind.Removed && _progress is { } progress)
            {
                var (bytes, files) = Files.Totals();
                progress.SetTotals(bytes, files);
            }
        };
    }

    public CopyController Controller { get; } = new();

    /// <summary>Opciones del trabajo. Algunas (verificar, desatendido, límite) se pueden cambiar en caliente.</summary>
    public CopyOptions Options => _options;

    /// <summary>La lista de archivos del trabajo.</summary>
    public TransferList Files { get; } = new();

    public event Action<CopyProgress>? ProgressChanged;

    /// <summary>Se dispara cada vez que un bloque queda confirmado en el disco (ruta destino, bytes confirmados del archivo).</summary>
    public event Action<string, long>? ChunkCommitted;

    /// <summary>Entradas del registro del trabajo (inicio, avisos, errores, resumen).</summary>
    public event Action<LogEntry>? Logged;

    /// <summary>
    /// Pregunta qué hacer cuando un destino ya existe (con <see cref="ConflictPolicy.Ask"/>). Se llama desde el hilo de
    /// copia y puede bloquear hasta que el usuario responda.
    /// </summary>
    public Func<ConflictInfo, CancellationToken, ConflictAnswer>? ConflictResolver { get; set; }

    /// <summary>Pregunta qué hacer con un archivo que sigue fallando (con OnError = Ask). Sin él, se omite.</summary>
    public Func<ErrorInfo, CancellationToken, ErrorDecision>? ErrorResolver { get; set; }

    /// <summary>
    /// Pregunta qué hacer cuando una carpeta de origen ya existe en el destino con algunos de sus archivos (con
    /// <see cref="FolderConflictPolicy.Ask"/>). Sin él, se mezcla como siempre.
    /// </summary>
    public Func<FolderConflictInfo, CancellationToken, FolderDecision>? FolderResolver { get; set; }

    /// <summary>
    /// Lo que se va a copiar no cabe en el destino: devuelve true para copiar igualmente (hasta llenar el disco y
    /// esperar a que haya sitio) o false para no copiar nada. Sin él, la copia falla con «no hay espacio».
    /// </summary>
    public Func<SpaceShortage, CancellationToken, bool>? SpaceResolver { get; set; }

    /// <summary>
    /// El usuario eligió copiar aunque no quepa: al llenarse el disco la copia espera a que haya sitio (aunque
    /// «esperar si falta espacio» esté desactivado) en lugar de dar el archivo por fallido.
    /// </summary>
    public bool SpaceForced { get; set; }

    /// <summary>Solo pruebas: cuánto espacio libre hay en una ruta (por defecto, lo que dice Windows).</summary>
    internal Func<string, long?> FreeBytes { get; set; } = TestFreeBytes() is { } fake ? _ => fake : Win32.GetFreeBytes;

    /// <summary>
    /// Solo en el modo de prueba de la aplicación (MEGACOPIER_TEST=1): MEGACOPIER_TEST_FREE_MB simula el espacio libre
    /// del destino, para probar el aviso de «no hay espacio» sin llenar un disco.
    /// </summary>
    private static long? TestFreeBytes() =>
        Environment.GetEnvironmentVariable("MEGACOPIER_TEST") == "1"
        && long.TryParse(Environment.GetEnvironmentVariable("MEGACOPIER_TEST_FREE_MB"), out long mb) ? mb << 20 : null;

    /// <summary>
    /// El usuario decidió qué hacer con las carpetas que ya existían: la regla de conflictos que queda y, si eligió
    /// renombrar, los nombres nuevos (para guardarlos en el trabajo y respetarlos al reanudar).
    /// </summary>
    public event Action<ConflictPolicy, IReadOnlyDictionary<string, string>>? FolderDecided;

    /// <summary>Velocidad por segundo desde el inicio (para la gráfica).</summary>
    public float[] SpeedHistory => _progress?.SpeedHistory() ?? [];

    /// <summary>Ruta del archivo de sumas guardado al terminar (si se pidió).</summary>
    public string? ChecksumFile { get; private set; }

    internal IFaultInjector? FaultInjector { get; set; }

    /// <summary>Solo pruebas: decide si dos rutas están en el mismo volumen.</summary>
    internal Func<string, string, bool>? SameVolumeOverride { get; set; }

    public Task<CopyJobResult> RunAsync(CopyJobRequest request, CancellationToken cancellationToken = default) =>
        Task.Factory.StartNew(
            () => Run(request, cancellationToken),
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    /// <summary>Salta el archivo que se está copiando ahora (lo copiado de él se descarta).</summary>
    public void SkipCurrent()
    {
        // En pausa, el archivo se descarta y la copia sigue en pausa, ya en el siguiente: arranca al pulsar Continuar.
        lock (_lock)
        {
            _currentFile?.Cancel();
        }
    }

    /// <summary>La regla de conflictos cambió en caliente: olvidar el «hacer lo mismo con todos» que se eligió antes.</summary>
    public void ForgetConflictAnswer() => Volatile.Write(ref _conflictForAll, null);

    /// <summary>
    /// Añade más orígenes al trabajo en curso (arrastrados a la ventana, o una copia nueva al mismo disco que se suma a
    /// esta): a su carpeta de destino o, si se indica, a otra.
    /// </summary>
    public int AddSources(IReadOnlyList<string> sources, int? beforeId = null, string? destination = null)
    {
        var plan = ApplyExtras(CopyPlanner.Build(sources, destination ?? _destinationRoot, _options.Filter, _options.Links, allowDriveRoot: !_options.Move), destination ?? _destinationRoot, sources);
        foreach (var directory in plan.Directories)
        {
            Directory.CreateDirectory(directory.Destination);
        }

        // Soltados en una posición concreta de la lista: se insertan ahí, en su orden.
        foreach (var file in plan.Files)
        {
            Files.Insert(file.Source, file.Destination, file.Length, file.LastWriteUtc, beforeId);
        }

        Log(LogLevel.Info, Texts.F("E_Added", plan.Files.Count, FormatBytes(plan.TotalBytes)));
        return plan.Files.Count;
    }

    /// <summary>Solo pruebas: probar el modo copia de seguridad (abrir con FILE_FLAG_BACKUP_SEMANTICS) sin ser administrador.</summary>
    internal bool SkipBackupPrivilegeCheck { get; set; }

    public CopyJobResult Run(CopyJobRequest request, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var startedUtc = DateTime.UtcNow;
        if (_options.Forensic && _options.Operation == JobOperation.Copy)
        {
            // Con valor de prueba: SHA-256 de cada archivo, en el origen y en la copia releída.
            _options.HashAlgorithm = FileHashAlgorithm.Sha256;
            _options.Verify = true;
        }

        if (_options.BackupMode && !SkipBackupPrivilegeCheck && !Native.BackupPrivileges.Enable())
        {
            throw new CopyPlanException(Texts.Get("E_BackupNeedsAdmin"));
        }

        if (_options.Operation == JobOperation.Copy && IsRemoteJob(request))
        {
            return request.Sources.Any(RemotePath.IsRemote) ? RunMtpImport(request, stopwatch, cancellationToken) : RunMtpExport(request, stopwatch, cancellationToken);
        }

        switch (_options.Operation)
        {
            case JobOperation.Test:
                return RunTest(request, stopwatch, cancellationToken);
            case JobOperation.Delete:
                return RunDelete(request, stopwatch, cancellationToken);
            case JobOperation.Hash:
                return RunHash(request, stopwatch, cancellationToken);
            case JobOperation.Send:
                return RunSend(request, stopwatch, cancellationToken);
            case JobOperation.Sync:
                return RunSync(request, stopwatch, cancellationToken);
            case JobOperation.Decrypt:
                return RunDecrypt(request, stopwatch, cancellationToken);
            case JobOperation.Repair:
                return RunRepair(request, stopwatch, cancellationToken);
            case JobOperation.Snapshot:
                return RunSnapshot(request, stopwatch, cancellationToken);
            case JobOperation.Restore:
                return RunRestore(request, stopwatch, cancellationToken);
            case JobOperation.Copy when _options.Zip:
                return RunZip(request, stopwatch, cancellationToken);
        }

        RunBeforeCommand(cancellationToken);
        _destinationRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Destination));
        _resumed = request.Resumed;
        _conflictForAll = null;
        _askIdentical = !request.Resumed && request.Sources.Count == 1 && request.ExtraTargets.Count == 0
            && File.Exists(request.Sources[0]);

        // Al reanudar un movimiento, un origen que ya no existe pero cuyo destino sí, es que ya se movió entero.
        var extra = request.ExtraTargets.Where(e => !_options.Move || File.Exists(e.Key) || Directory.Exists(e.Key) || !TargetExists(e.Key, e.Value)).ToList();
        if (_options.Move)
        {
            var pending = request.Sources.Where(s => File.Exists(s) || Directory.Exists(s) || !TargetExists(s, request.Destination)).ToList();
            if (pending.Count == 0 && extra.Count == 0)
            {
                return new CopyJobResult { Elapsed = stopwatch.Elapsed };
            }

            request = request with { Sources = pending };
        }

        if (_options.DuplicateInPlace)
        {
            if (_options.Move) throw new ArgumentException("An in-place duplicate cannot move its source.");
            var names = new Dictionary<string, string>(request.RenamedFolders, StringComparer.OrdinalIgnoreCase);
            var reserved = new HashSet<string>(names.Values, StringComparer.OrdinalIgnoreCase);
            string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Destination));
            foreach (string raw in request.Sources)
            {
                string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
                if (names.ContainsKey(source) || !string.Equals(Path.GetDirectoryName(source), parent, StringComparison.OrdinalIgnoreCase)) continue;
                bool folder = Directory.Exists(source);
                string extension = folder ? "" : Path.GetExtension(source);
                string stem = folder ? Path.GetFileName(source) : Path.GetFileNameWithoutExtension(source);
                for (int n = 2; ; n++)
                {
                    string name = $"{stem} ({n}){extension}";
                    string target = Path.Combine(parent, name);
                    if (reserved.Contains(name) || Path.Exists(target)) continue;
                    names[source] = name;
                    reserved.Add(name);
                    break;
                }
            }
            request = request with { RenamedFolders = names };
            FolderDecided?.Invoke(_options.Conflict, names);
        }
        var plan = request.Sources.Count > 0 ? CopyPlanner.Build(request.Sources, request.Destination, _options.Filter, _options.Links,
            _options.DuplicateInPlace ? request.RenamedFolders : null, _options.BackupMode, allowDriveRoot: !_options.Move) : new CopyPlan([], [], [], []);
        plan = ApplyExtras(plan, request.Destination, request.Sources);

        // Lo sumado a esta copia hacia otras carpetas del disco va detrás de lo suyo.
        foreach (var group in extra.GroupBy(e => e.Value, StringComparer.OrdinalIgnoreCase))
        {
            var more = ApplyExtras(CopyPlanner.Build([.. group.Select(e => e.Key)], group.Key, _options.Filter, _options.Links, backupMode: _options.BackupMode, allowDriveRoot: !_options.Move), group.Key, [.. group.Select(e => e.Key)]);
            plan = new CopyPlan([.. plan.Files, .. more.Files], [.. plan.Directories, .. more.Directories], [.. plan.Links, .. more.Links], [.. plan.Warnings, .. more.Warnings]);
        }
        foreach (string warning in plan.Warnings)
        {
            Log(LogLevel.Warning, warning);
        }

        var excluded = new HashSet<string>(request.Excluded, StringComparer.OrdinalIgnoreCase);
        if (_options.FolderConflict == FolderConflictPolicy.Skip && !request.Resumed && !_options.DuplicateInPlace)
        {
            plan = SkipExistingFolders(request, plan);
        }

        if (!_options.DuplicateInPlace && request.RenamedFolders.Count > 0)
        {
            plan = RenameFolders(plan, request.RenamedFolders);
        }
        else if (!_options.DuplicateInPlace && _options.FolderConflict == FolderConflictPolicy.Ask && !request.Resumed && FolderResolver is not null && !_options.Unattended && !_options.DryRun)
        {
            plan = AskExistingFolders(request, plan, cancellationToken);
        }

        (plan, var staged) = StageFolders(request, plan);
        if (_options.RansomwareShield && !_options.DryRun && _options.Conflict is not (ConflictPolicy.Skip or ConflictPolicy.KeepBoth or ConflictPolicy.Fail))
        {
            ShieldAgainstRansomware(plan.Files.Where(f => !excluded.Contains(f.Source)).Select(f => (f.Source, f.Destination)), cancellationToken);
        }

        if (_options.Mode == CopyMode.OrganizeByDate)
        {
            plan = OrganizeByDate(plan);
        }

        if (_options.Encrypt && _options.EncryptionPassword.Length == 0)
        {
            throw new CopyPlanException(Texts.Get("E_NeedPassword"));
        }

        if (_options.Encrypt)
        {
            plan = plan with { Files = [.. plan.Files.Select(f => f with { Destination = f.Destination + EncryptedFile.Extension })] };
        }

        var progress = new ProgressTracker(p => ProgressChanged?.Invoke(p), _options.ProgressInterval);
        var result = new CopyJobResult();

        // Mover dentro del mismo volumen: cada elemento de primer nivel se renombra de una vez, sin copiar nada.
        // (Con cifrado nunca: renombrar dejaría los archivos sin cifrar.)
        var renamed = _options.Move && !_options.DryRun && !_options.Encrypt ? RenameWholeSources(request, plan, result) : [];

        if (_options.CheckFreeSpace && !_options.DryRun && _options.Mode != CopyMode.FoldersOnly)
        {
            EnsureFreeSpace(plan, request.Destination, renamed, cancellationToken);
        }

        Log(LogLevel.Info, Texts.F(_options.Move ? "E_LogMove" : "E_LogCopy", plan.Files.Count, FormatBytes(plan.TotalBytes), request.Destination));

        Files.FolderCount = plan.Directories.Count;
        var renamedItems = new List<TransferItem>();
        // El orden que el usuario eligió arrastrando (se guarda en el trabajo) se respeta al reanudar.
        var files = plan.Files.Where(f => !excluded.Contains(f.Source) && _options.Mode != CopyMode.FoldersOnly);
        if (request.Order.Count > 0)
        {
            var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < request.Order.Count; i++)
            {
                rank.TryAdd(request.Order[i], i);
            }

            files = files.Select((f, i) => (f, i)).OrderBy(x => rank.GetValueOrDefault(x.f.Source, int.MaxValue)).ThenBy(x => x.i).Select(x => x.f);
        }

        foreach (var file in files)
        {
            var item = Files.Add(file.Source, file.Destination, file.Length, file.LastWriteUtc);
            if (renamed.Contains(file.Source))
            {
                renamedItems.Add(item);
            }
        }

        var (totalBytes, totalFiles) = Files.Totals();
        progress.Start(totalBytes, totalFiles);
        _progress = progress;

        foreach (var item in renamedItems)
        {
            progress.BeginFile(item.Destination, item.Length);
            Files.Update(item, FileState.Copied);
            progress.EndFile();
        }

        Preflight(request.Destination, result);

        if (!_options.DryRun)
        {
            Directory.CreateDirectory(request.Destination);
            foreach (var directory in plan.Directories.Where(d => !renamed.Contains(d.Source) && (_options.Mode != CopyMode.UpdateExisting || Directory.Exists(d.Destination))))
            {
                Directory.CreateDirectory(directory.Destination);
            }

            if (_options.Mode != CopyMode.FoldersOnly)
            {
                CreateLinks(plan.Links.Where(l => !renamed.Contains(l.Source)), result);
            }
        }

        using (var pool = new BufferPool(_options.BlockSize, FileTransfer.RequiredBuffers(_options)))
        {
            var transfer = new FileTransfer(_options, pool, Controller, progress, FaultInjector, (path, bytes) => ChunkCommitted?.Invoke(path, bytes));
            transfer.Alternates = AlternatesFor(request);
            using var helpers = new SmallFileHelpers(this, progress, result, cancellationToken);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                helpers.ThrowIfFailed();
                if (Files.TakeNext() is not { } item)
                {
                    // La lista se vació: se espera a los hilos de archivos pequeños (pueden devolver alguno al final).
                    helpers.WaitIdle();
                    if (Files.HasPending())
                    {
                        continue;
                    }

                    break;
                }

                // Primero se muestra cuál toca: en pausa (o tras saltar uno en pausa) se ve el siguiente que espera.
                progress.BeginFile(item.Destination, item.Length);
                Controller.WaitIfPaused(cancellationToken);
                if (_options.DryRun)
                {
                    SimulateFile(item, result);
                }
                else
                {
                    ProcessFile(transfer, progress, item, result, cancellationToken);
                }

                progress.EndFile();
            }

            helpers.Stop();
        }

        if (_options.Mode == CopyMode.Mirror)
        {
            MirrorExtras(request, plan, result, cancellationToken);
        }

        if (_options.DryRun)
        {
            progress.Finish();
            result.Elapsed = stopwatch.Elapsed;
            Log(LogLevel.Info, Texts.F("E_DryRunSummary", result.FilesCopied, result.FilesSkipped, result.FilesDeleted));
            return result;
        }

        // Las fechas de las carpetas se aplican al final (crear archivos dentro las cambia), de la más profunda a la raíz.
        foreach (var directory in plan.Directories.Where(d => !renamed.Contains(d.Source)).OrderByDescending(d => d.Depth))
        {
            CopyDirectoryMetadata(directory);
        }

        PublishStaged(staged, result);
        FinishExtras();

        // Al mover, las carpetas de origen que quedaron vacías desaparecen (si algo se omitió, se conservan).
        if (_options.Move)
        {
            foreach (var directory in plan.Directories.Where(d => !renamed.Contains(d.Source)).OrderByDescending(d => d.Depth))
            {
                TryDeleteEmptyDirectory(directory.Source);
            }
        }

        if (_options.SaveChecksumFile && _options.HashAlgorithm != FileHashAlgorithm.None)
        {
            SaveChecksumFile();
        }

        PruneVersions();
        CreateRecoveryData(progress, cancellationToken);
        WriteForensicManifest(request, startedUtc);

        progress.Finish();
        result.Elapsed = stopwatch.Elapsed;
        Log(
            result.Success ? LogLevel.Info : LogLevel.Warning,
            Texts.F("E_DoneCopy", result.Elapsed.ToString(@"hh\:mm\:ss"), result.FilesCopied, result.FilesSkipped, result.Failures.Count));
        return result;
    }

    /// <summary>Borra los .mcpart / .mcjournal que un trabajo descartado dejó en el destino.</summary>
    public static int DeletePartialFiles(CopyJobRequest request)
    {
        CopyPlan plan;
        try
        {
            plan = CopyPlanner.Build(request.Sources, request.Destination, targetNames: request.RenamedFolders);
            foreach (var group in request.ExtraTargets.GroupBy(e => e.Value, StringComparer.OrdinalIgnoreCase))
            {
                plan = plan with { Files = [.. plan.Files, .. CopyPlanner.Build([.. group.Select(e => e.Key)], group.Key).Files] };
            }
        }
        catch (CopyPlanException)
        {
            return 0;
        }

        int deleted = 0;
        foreach (var file in plan.Files)
        {
            deleted += DeletePartials(file.Destination);
        }

        return deleted;
    }

    private static int DeletePartials(string destination)
    {
        int deleted = 0;

        // Una actualización diferencial a medias se deshace (vuelve el archivo anterior), no se borra.
        if (FileTransfer.RestoreDelta(destination))
        {
            deleted++;
        }

        foreach (string path in (string[])[destination + FileTransfer.PartialSuffix, destination + FileTransfer.JournalSuffix])
        {
            try
            {
                if (File.Exists(path))
                {
                    IoHelpers.DeleteIfExists(path);
                    deleted++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Si no se puede borrar ahora, no impide continuar.
            }
        }

        return deleted;
    }

    private void ProcessFile(FileTransfer transfer, ProgressTracker progress, TransferItem item, CopyJobResult result, CancellationToken cancellationToken)
    {
        if (_options.SkipDuplicates && FindDuplicate(item) is { } duplicate)
        {
            result.FilesSkipped++;
            item.Action = PlannedAction.SkipDuplicate;
            Files.Update(item, FileState.Skipped, Texts.F("E_DuplicateInDestination", duplicate));
            return;
        }

        var file = new PlannedFile(item.Source, item.Destination, item.Length, item.LastWriteUtc);
        Resolution resolution;
        try
        {
            resolution = ResolveTarget(file, progress, cancellationToken);
        }
        catch (IOException ex)
        {
            Fail(item, result, ex.Message, FileErrors.Classify(ex));
            return;
        }

        if (resolution.Target is not { } target)
        {
            result.FilesSkipped++;
            item.Action = resolution.Skip;
            Files.Update(item, FileState.Skipped, SkipText(resolution.Skip));

            if (resolution.Identical && _options.VerifySkipped)
            {
                VerifySkippedFile(item, file);
            }

            // Al mover, un destino idéntico significa que el archivo ya llegó (por ejemplo, antes de un corte): falta borrar
            // el origen. Pero mismo tamaño y fecha no prueba que el contenido sea el mismo (un corte puede dejar el destino
            // con la fecha buena y los datos sin escribir): antes de quitar el original se comparan los dos.
            if (_options.Move && resolution.Identical && item.State == FileState.Skipped)
            {
                progress.SetPhase(CopyPhase.Verifying);
                bool same = SameContent(item.Source, resolution.Same ?? file.Destination, cancellationToken);
                progress.SetPhase(CopyPhase.Copying);
                if (same)
                {
                    TryDeleteSource(item, result);
                }
                else
                {
                    result.FilesSkipped--;
                    Fail(item, result, Texts.Get("E_MoveNotSame"), FileErrorKind.HashMismatch);
                }
            }

            return;
        }

        if (!string.Equals(target, item.Destination, StringComparison.OrdinalIgnoreCase))
        {
            item.Destination = target; // "nombre (2).ext"
            Files.Update(item, item.State);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        // Para "Deshacer": lo que reemplazó a otro archivo no se borra al deshacer (se perdería el anterior).
        item.Action = resolution.Existed ? PlannedAction.Replace : PlannedAction.Copy;

        if (_options.Move && !_options.Encrypt && SameVolume(item.Source, target))
        {
            MoveByRename(item, target, result);
            return;
        }

        // Lo que se va a reemplazar se guarda en la carpeta de versiones cuando la copia nueva ya está completa.
        transfer.Replacing = _options.VersionsFolder.Length > 0 ? KeepVersion : null;

        // Enlaces duros: si este archivo es el mismo que otro ya copiado, se enlaza en lugar de copiarlo otra vez.
        if (_options.PreserveHardLinks && TryHardLink(item, target, result))
        {
            return;
        }

        using var fileCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!t_helper)
        {
            lock (_lock)
            {
                _currentFile = fileCancellation;
            }
        }

        try
        {
            if (CopyWithRetry(transfer, progress, item, target, result, fileCancellation.Token) is not { } outcome)
            {
                return;
            }

            item.SourceHash = outcome.SourceHash;
            item.DestinationHash = outcome.DestinationHash;
            foreach (string warning in outcome.Warnings)
            {
                Log(LogLevel.Warning, warning, item.Source);
            }

            // Modo rescate: la copia queda en el destino (es todo lo que se pudo salvar), pero no cuenta como buena y, al
            // mover, el original no se borra.
            if (outcome.UnreadableBytes > 0)
            {
                Fail(item, result, Texts.F("E_RescuedZeros", FormatBytes(outcome.UnreadableBytes)), FileErrorKind.PartlyUnreadable);
                return;
            }

            if (outcome.ChunksRepaired > 0)
            {
                Log(LogLevel.Warning, Texts.F("E_Repaired", outcome.ChunksRepaired), item.Source);
            }

            if (outcome.Delta)
            {
                Log(LogLevel.Info, Texts.F("E_DeltaCopy", FormatBytes(outcome.BytesTransferred), FormatBytes(outcome.BytesUnchanged)), item.Source);
            }

            if (outcome.Cloned)
            {
                Log(LogLevel.Info, Texts.Get("E_Cloned"), item.Source);
            }

            if (outcome.SystemCopied)
            {
                Log(LogLevel.Info, Texts.Get(_options.SmbCompression ? "E_SmbCompressed" : "E_ServerSide"), item.Source);
            }

            if (outcome.BytesResumed > 0)
            {
                Log(LogLevel.Info, Texts.F("E_Resumed", FormatBytes(outcome.BytesResumed)), item.Source);
            }

            bool verified = outcome.DestinationHash is not null;
            if (verified && outcome.SourceHash != outcome.DestinationHash)
            {
                Fail(item, result, Texts.Get("E_HashMismatch"), FileErrorKind.HashMismatch);
                return;
            }

            // Verificación completa: también se relee el origen (detecta una lectura defectuosa del disco de origen).
            if (verified && _options.VerifySource && outcome.SourceHash is { } expected && HashFile(item.Source) != expected)
            {
                Fail(item, result, Texts.Get("E_SourceChanged"), FileErrorKind.HashMismatch);
                return;
            }

            if (_options.SaveHashStream && outcome.SourceHash is { } hash)
            {
                WriteHashStream(target, hash, item.LastWriteUtc);
            }

            RememberHardLink(item, target);
            RememberForDuplicates(item, target);

            Files.Update(item, verified ? FileState.Verified : FileState.Copied);

            // El original solo se borra cuando su copia está completa (y verificada, si se pidió).
            if (_options.Move)
            {
                TryDeleteSource(item, result);
            }
        }
        catch (OperationCanceledException) when (fileCancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Saltado por el usuario: se descarta lo copiado de este archivo.
            DeletePartials(target);
            result.FilesSkipped++;
            item.Action = PlannedAction.SkipByUser;
            Files.Update(item, FileState.Skipped, Texts.Get("E_SkippedByUser"));
            Log(LogLevel.Info, Texts.Get("E_SkippedByUserLog"), item.Source);
        }
        finally
        {
            if (!t_helper)
            {
                lock (_lock)
                {
                    _currentFile = null;
                }
            }
        }
    }

    /// <summary>
    /// Compara dos archivos byte a byte (con copias cifradas, descifrando la del destino). Lo que no se puede leer no es
    /// igual: ante la duda no se borra nada.
    /// </summary>
    private bool SameContent(string source, string destination, CancellationToken cancellationToken)
    {
        void Check()
        {
            Controller.WaitIfPaused(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (!_options.Encrypt)
        {
            return Sync.FolderSync.SameContent(source, destination, Check);
        }

        try
        {
            using var original = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            using var encrypted = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            byte[] expected = new byte[1 << 20];
            bool same = true;
            long length = EncryptedFile.Decrypt(encrypted, Stream.Null, _options.EncryptionPassword, (block, count) =>
            {
                Check();
                if (expected.Length < count)
                {
                    expected = new byte[count];
                }

                same &= original.ReadAtLeast(expected.AsSpan(0, count), count, throwOnEndOfStream: false) == count
                    && expected.AsSpan(0, count).SequenceEqual(block.AsSpan(0, count));
            }, cancellationToken);
            return same && length == original.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    private void VerifySkippedFile(TransferItem item, PlannedFile file)
    {
        try
        {
            string? sourceHash = HashFile(file.Source);
            string? destinationHash = HashFile(file.Destination);
            item.SourceHash = sourceHash;
            item.DestinationHash = destinationHash;
            if (sourceHash != destinationHash)
            {
                Files.Update(item, FileState.Failed, Texts.Get("E_ExistingDiffers"));
                Log(LogLevel.Error, Texts.Get("E_ExistingDiffersLog"), item.Source);
            }
            else
            {
                Files.Update(item, FileState.Skipped, Texts.Get("E_IdenticalVerified"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log(LogLevel.Warning, Texts.F("E_SkippedNotVerified", ex.Message), item.Source);
        }
    }

    private string? HashFile(string path)
    {
        var hasher = FileHasher.Create(_options.HashAlgorithm == FileHashAlgorithm.None ? FileHashAlgorithm.XxHash3 : _options.HashAlgorithm);
        if (hasher is null)
        {
            return null;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        byte[] buffer = new byte[1024 * 1024];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            hasher.Append(buffer.AsSpan(0, read));
        }

        return hasher.Finish();
    }

    private void SaveChecksumFile()
    {
        var items = Files.Snapshot().Where(i => i.SourceHash is not null && i.State is FileState.Copied or FileState.Verified).ToList();
        if (items.Count == 0)
        {
            return;
        }

        string path = Path.Combine(_destinationRoot, $"MegaCopier_{DateTime.Now:yyyyMMdd_HHmmss}.{FileHasher.Extension(_options.HashAlgorithm)}");
        var text = new StringBuilder();
        foreach (var item in items)
        {
            string relative = Path.GetRelativePath(_destinationRoot, item.Destination);
            text.Append(_options.HashAlgorithm == FileHashAlgorithm.Crc32
                ? $"{relative} {item.SourceHash!.ToUpperInvariant()}\n"   // formato .sfv
                : $"{item.SourceHash} *{relative}\n");                     // formato de sha256sum y compañía
        }

        File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
        ChecksumFile = path;
        Log(LogLevel.Info, Texts.F("E_ChecksumSaved", path));
    }

    private void Fail(TransferItem item, CopyJobResult result, string message, FileErrorKind kind = FileErrorKind.Other)
    {
        result.Failures.Add(new FileFailure(item.Source, message, kind));
        Files.Update(item, FileState.Failed, message, kind);
        Log(LogLevel.Error, message, item.Source);
    }

    private void Log(LogLevel level, string message, string? path = null) =>
        Logged?.Invoke(new LogEntry(DateTime.Now, level, message, path));

    /// <summary>Renombra de una vez cada origen de primer nivel que esté en el mismo volumen y no choque con nada.</summary>
    private HashSet<string> RenameWholeSources(CopyJobRequest request, CopyPlan plan, CopyJobResult result)
    {
        var renamed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Destination));
        if (request.Excluded.Count > 0)
        {
            return renamed; // con archivos excluidos hay que mover uno a uno
        }

        foreach (string raw in request.Sources)
        {
            string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            if (CopyPlanner.IsDriveRoot(source))
            {
                continue; // una unidad entera no se mueve (el plan lo rechaza con su aviso)
            }

            string target = Path.Combine(destination, Path.GetFileName(source));
            bool isDirectory = Directory.Exists(source);

            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase)
                || File.Exists(target) || Directory.Exists(target) || File.Exists(target + FileTransfer.PartialSuffix)
                || !SameVolume(source, destination))
            {
                continue;
            }

            try
            {
                Directory.CreateDirectory(destination);
                if (isDirectory)
                {
                    Directory.Move(source, target);
                }
                else
                {
                    File.Move(source, target);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue; // se moverá archivo por archivo
            }

            renamed.Add(source);
            foreach (var file in plan.Files.Where(f => IsSameOrInside(f.Source, source)))
            {
                renamed.Add(file.Source);
                result.FilesCopied++;
            }

            foreach (var directory in plan.Directories.Where(d => IsSameOrInside(d.Source, source)))
            {
                renamed.Add(directory.Source);
            }
        }

        return renamed;
    }

    private void MoveByRename(TransferItem item, string target, CopyJobResult result)
    {
        try
        {
            ClearReadOnly(target);
            if (_options.VersionsFolder.Length > 0 && File.Exists(target))
            {
                KeepVersion(target);
            }

            File.Move(item.Source, target, overwrite: true);
            result.FilesCopied++;
            Files.Update(item, FileState.Copied);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail(item, result, ex.Message, FileErrors.Classify(ex));
        }
    }

    private void TryDeleteSource(TransferItem item, CopyJobResult result)
    {
        try
        {
            ClearReadOnly(item.Source);
            if (_options.WipeSource)
            {
                Wipe(item.Source, new byte[CopyOptions.MiB], new ProgressTracker(null, TimeSpan.FromSeconds(1)), CancellationToken.None);
            }
            else
            {
                File.Delete(item.Source);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail(item, result, ex.Message, FileErrorKind.DeleteFailed);
        }
    }

    private static void ClearReadOnly(string path)
    {
        if (File.Exists(path))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }
    }

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Si no se puede borrar, la carpeta vacía se queda: no se pierde nada.
        }
    }

    private bool SameVolume(string a, string b)
    {
        if (SameVolumeOverride is { } decide)
        {
            return decide(a, b);
        }

        string? rootA = CachedVolumeRoot(a);
        string? rootB = CachedVolumeRoot(b);
        return rootA is not null && string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>El volumen se resuelve por carpeta: miles de archivos de la misma carpeta cuestan una sola consulta.</summary>
    private string? CachedVolumeRoot(string path)
    {
        string key = Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path;
        lock (_volumeCache)
        {
            if (!_volumeCache.TryGetValue(key, out string? root))
            {
                root = Win32.VolumeRoot(key);
                _volumeCache[key] = root;
            }

            return root;
        }
    }

    private static bool TargetExists(string source, string destination)
    {
        string target = Path.Combine(destination, SourceNames.TargetName(Path.GetFullPath(source)));
        return File.Exists(target) || Directory.Exists(target);
    }

    private static bool IsSameOrInside(string path, string folder) =>
        string.Equals(path, folder, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private FileTransferResult? CopyWithRetry(FileTransfer transfer, ProgressTracker progress, TransferItem item, string target, CopyJobResult result, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var outcome = transfer.Copy(item.Source, target, cancellationToken, item.Length, delta: _options.DeltaCopy && !_options.Move && _options.VersionsFolder.Length == 0 && item.Action == PlannedAction.Replace);
                result.FilesCopied++;
                result.BytesTransferred += outcome.BytesTransferred;
                result.BytesResumed += outcome.BytesResumed;
                result.ChunksRejectedOnResume += outcome.ChunksRejectedOnResume;
                result.ChunksRepaired += outcome.ChunksRepaired;
                if (outcome.Sources > 1)
                {
                    Log(LogLevel.Info, Texts.F("E_MultiSourceUsed", outcome.Sources), item.Source);
                }

                if (outcome.BytesResumed > 0)
                {
                    result.FilesResumed++;
                }

                return outcome;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !cancellationToken.IsCancellationRequested)
            {
                // Red o unidad desconectada, o disco lleno: se espera a que se arregle sin gastar reintentos.
                var kind = FileErrors.Classify(ex);
                if (WaitForRecovery(kind, item, target, progress, cancellationToken))
                {
                    attempt--;
                    progress.RestartFile();
                    continue;
                }

                if (attempt >= _options.RetryCount)
                {
                    if (_options.OnError == ErrorPolicy.Ask && !_skipAllErrors && ErrorResolver is { } askError)
                    {
                        ErrorDecision decision = ErrorDecision.SkipAll;
                        lock (_errorQuestion)
                        {
                            // Mientras esperaba su turno, otra pregunta pudo contestarse con «omitir todos».
                            if (!_skipAllErrors)
                            {
                                progress.SetPhase(CopyPhase.WaitingForUser);
                                try
                                {
                                    decision = askError(new ErrorInfo(item.Source, target, ex.Message, kind), cancellationToken);
                                }
                                finally
                                {
                                    progress.SetPhase(CopyPhase.Copying);
                                }

                                _skipAllErrors |= decision == ErrorDecision.SkipAll; // dentro del turno: nadie más pregunta
                            }
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        switch (decision)
                        {
                            case ErrorDecision.Retry:
                                attempt = -1; // vuelve a empezar los reintentos, desde el journal
                                progress.RestartFile();
                                continue;
                            case ErrorDecision.Stop:
                                throw;
                        }

                        Fail(item, result, ex.Message, kind);
                        return null;
                    }

                    if (_options.OnError == ErrorPolicy.Stop)
                    {
                        throw;
                    }

                    // "Al final de la cola": se vuelve a intentar una vez cuando acabe todo lo demás.
                    if (_options.OnError == ErrorPolicy.MoveToEnd && Requeue(item.Id))
                    {
                        Log(LogLevel.Warning, Texts.F("E_RetryAtEnd", ex.Message), item.Source);
                        Files.Requeue(item);
                        return null;
                    }

                    Fail(item, result, ex.Message, kind);
                    return null;
                }

                // Un reintento continúa desde el journal (útil si se desconectó un USB o la red un momento).
                Log(LogLevel.Warning, Texts.F("E_LogRetry", attempt + 1, _options.RetryCount, ex.Message), item.Source);
                progress.RestartFile();
                cancellationToken.WaitHandle.WaitOne(_options.RetryDelay);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    private readonly record struct Resolution(string? Target, PlannedAction Skip = PlannedAction.None, bool Existed = false)
    {
        /// <summary>El archivo del destino que ya es igual, si no es el del nombre original («nombre (2).ext»).</summary>
        public string? Same { get; init; }

        public bool Identical => Skip == PlannedAction.SkipIdentical;
    }

    private readonly HashSet<int> _requeued = [];
    private bool _resumed;
    private readonly Lock _askLock = new();

    /// <summary>Hilo de archivos pequeños (no es el del archivo "actual": el botón Saltar no le afecta).</summary>
    [ThreadStatic]
    private static bool t_helper;

    private bool Requeue(int id)
    {
        lock (_requeued)
        {
            return _requeued.Add(id);
        }
    }

    /// <summary>Una pregunta cada vez, aunque copien varios hilos; "para todos" vale para los demás.</summary>
    private ConflictAnswer AskOnce(PlannedFile file, FileInfo existing, ProgressTracker progress, CancellationToken cancellationToken)
    {
        lock (_askLock)
        {
            return _conflictForAll ?? AskUser(file, existing, progress, cancellationToken);
        }
    }

    /// <summary>Decide el nombre final del archivo, o ninguno si hay que omitirlo.</summary>
    private Resolution ResolveTarget(PlannedFile file, ProgressTracker progress, CancellationToken cancellationToken)
    {
        if (string.Equals(file.Source, file.Destination, StringComparison.OrdinalIgnoreCase))
        {
            return new Resolution(null, PlannedAction.SkipSamePath);
        }

        var existing = new FileInfo(file.Destination);
        if (!existing.Exists && _resumed && FileTransfer.RestoreDelta(file.Destination))
        {
            existing.Refresh(); // un apagón cortó una actualización diferencial: vuelve el archivo anterior
        }

        if (!existing.Exists)
        {
            // "Solo actualizar los existentes": lo que no está en el destino no se añade.
            return _options.Mode == CopyMode.UpdateExisting
                ? new Resolution(null, PlannedAction.SkipNotInDestination)
                : new Resolution(file.Destination);
        }

        var policy = _options.Conflict;
        if (!_options.ForceRecopy && !(_askIdentical && policy == ConflictPolicy.Ask) && IsIdentical(existing, file))
        {
            return new Resolution(null, PlannedAction.SkipIdentical);
        }

        if (policy == ConflictPolicy.Ask)
        {
            // Desatendido: nunca se pregunta y lo dudoso se omite.
            var answer = _options.Unattended
                ? new ConflictAnswer(ConflictDecision.Skip, ApplyToAll: false)
                : AskOnce(file, existing, progress, cancellationToken);
            policy = answer.Decision switch
            {
                ConflictDecision.Replace => ConflictPolicy.Overwrite,
                ConflictDecision.KeepBoth => ConflictPolicy.KeepBoth,
                ConflictDecision.RenameExisting => ConflictPolicy.RenameExisting,
                _ => ConflictPolicy.Skip,
            };
        }

        return policy switch
        {
            ConflictPolicy.Overwrite => new Resolution(file.Destination, Existed: true),
            ConflictPolicy.Skip => new Resolution(null, PlannedAction.SkipExists),
            ConflictPolicy.OverwriteIfNewer => IsNewer(file.LastWriteUtc, existing.LastWriteTimeUtc) ? new Resolution(file.Destination, Existed: true) : new Resolution(null, PlannedAction.SkipOlder),
            ConflictPolicy.OverwriteIfDifferentSize => file.Length != existing.Length ? new Resolution(file.Destination, Existed: true) : new Resolution(null, PlannedAction.SkipSameSize),
            ConflictPolicy.KeepBoth => UniqueTarget(file),
            ConflictPolicy.RenameExisting => RenameExisting(file),
            ConflictPolicy.Fail => throw new IOException(Texts.F("E_DestinationExists", file.Destination)),
            _ => throw new ArgumentOutOfRangeException(nameof(file)),
        };
    }

    /// <summary>Aparta el archivo que ya estaba con el patrón de nombres y deja libre el nombre original.</summary>
    private Resolution RenameExisting(PlannedFile file)
    {
        string renamed = FreeName(file.Destination, path => !File.Exists(path) && !Directory.Exists(path));
        File.Move(file.Destination, renamed);
        Log(LogLevel.Info, Texts.F("E_ExistingRenamed", Path.GetFileName(renamed)), file.Destination);
        return new Resolution(file.Destination);
    }

    private ConflictAnswer AskUser(PlannedFile file, FileInfo existing, ProgressTracker progress, CancellationToken cancellationToken)
    {
        if (ConflictResolver is not { } resolver)
        {
            return new ConflictAnswer(ConflictDecision.Skip, ApplyToAll: false);
        }

        progress.SetPhase(CopyPhase.WaitingForUser);
        try
        {
            var answer = resolver(
                new ConflictInfo(file.Source, file.Destination, file.Length, file.LastWriteUtc, existing.Length, existing.LastWriteTimeUtc),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (answer.ApplyToAll)
            {
                _conflictForAll = answer;
            }

            return answer;
        }
        finally
        {
            progress.SetPhase(CopyPhase.Copying);
        }
    }

    /// <summary>"nombre (2).ext", "nombre (3).ext"... reutilizando uno a medias o ya idéntico (para que reanudar no duplique).</summary>
    private Resolution UniqueTarget(PlannedFile file)
    {
        string? reuse = null;
        string? identical = null;
        FreeName(file.Destination, candidate =>
        {
            if (File.Exists(candidate + FileTransfer.PartialSuffix))
            {
                reuse = candidate;
                return true;
            }

            var info = new FileInfo(candidate);
            if (!info.Exists)
            {
                reuse = candidate;
                return true;
            }

            if (IsIdentical(info, file))
            {
                identical = candidate;
                return true;
            }

            return false;
        });
        return identical is not null ? new Resolution(null, PlannedAction.SkipIdentical) { Same = identical } : new Resolution(reuse);
    }

    /// <summary>
    /// Primer nombre del patrón ({name}, {n}, {ext}, {date}) que <paramref name="accept"/> acepta, empezando por n = 2.
    /// </summary>
    private string FreeName(string path, Func<string, bool> accept)
    {
        string directory = Path.GetDirectoryName(path)!;
        string name = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        string pattern = string.IsNullOrWhiteSpace(_options.KeepBothPattern) ? CopyOptions.DefaultKeepBothPattern : _options.KeepBothPattern;
        if (!pattern.Contains("{n}", StringComparison.Ordinal))
        {
            pattern = pattern.Replace("{ext}", " ({n}){ext}", StringComparison.Ordinal);
            if (!pattern.Contains("{n}", StringComparison.Ordinal))
            {
                pattern += " ({n})";
            }
        }

        string date = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        for (int n = 2; ; n++)
        {
            string fileName = pattern
                .Replace("{name}", name, StringComparison.Ordinal)
                .Replace("{ext}", extension, StringComparison.Ordinal)
                .Replace("{date}", date, StringComparison.Ordinal)
                .Replace("{n}", n.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
            foreach (char invalid in Path.GetInvalidFileNameChars())
            {
                fileName = fileName.Replace(invalid, '_');
            }

            string candidate = Path.Combine(directory, fileName);
            if (accept(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>Mismo tamaño y fecha (con la tolerancia de FAT/exFAT/NAS, que guardan la hora con menos precisión).</summary>
    private bool IsIdentical(FileInfo existing, PlannedFile file) =>
        existing.Length == (_options.Encrypt && _options.Operation == JobOperation.Copy ? EncryptedFile.EncryptedLength(file.Length) : file.Length)
        && SameTime(existing.LastWriteTimeUtc, file.LastWriteUtc);

    private void EnsureFreeSpace(CopyPlan plan, string destination, HashSet<string> renamed, CancellationToken cancellationToken)
    {
        long? free = FreeBytes(Path.GetFullPath(destination));
        if (free is null || SpaceForced)
        {
            return;
        }

        long needed = BytesNeeded(plan, destination, renamed);
        if (needed > free)
        {
            ResolveShortage(new SpaceShortage(destination, needed, free.Value), cancellationToken, beforeStart: true);
        }
    }

    /// <summary>
    /// No cabe: se pregunta (si se puede preguntar). «Forzar» copia hasta llenar el disco y luego espera a que haya
    /// sitio; «Cancelar» antes de empezar no copia nada. Sin quien responda, la copia falla como siempre.
    /// </summary>
    private void ResolveShortage(SpaceShortage shortage, CancellationToken cancellationToken, bool beforeStart)
    {
        string message = Texts.F("E_NoSpace", shortage.Needed / (double)(1L << 30), shortage.Free / (double)(1L << 30));
        if (SpaceResolver is null || _options.Unattended)
        {
            throw new CopyPlanException(message);
        }

        if (!SpaceResolver(shortage, cancellationToken))
        {
            throw beforeStart ? new SpaceCancelledException() : new CopyPlanException(message);
        }

        SpaceForced = true;
        Log(LogLevel.Warning, message + " " + Texts.Get("E_SpaceForced"), shortage.Destination);
    }

    /// <summary>
    /// ¿Caben también estos orígenes (que se quieren añadir a la copia en marcha)? Cuenta lo que falta por copiar de
    /// la lista más lo nuevo. Devuelve null si cabe (o si ya se eligió copiar aunque no quepa).
    /// </summary>
    public SpaceShortage? CheckSpaceFor(IReadOnlyList<string> sources, string? destination = null)
    {
        if (SpaceForced || !_options.CheckFreeSpace || _options.DryRun || _destinationRoot.Length == 0
            || FreeBytes(_destinationRoot) is not { } free)
        {
            return null;
        }

        long pending = Files.Snapshot().Where(i => i.State == FileState.Pending).Sum(i => i.Length);
        var plan = ApplyExtras(CopyPlanner.Build(sources, destination ?? _destinationRoot, _options.Filter, _options.Links, allowDriveRoot: !_options.Move), destination ?? _destinationRoot, sources);
        long needed = pending + BytesNeeded(plan, destination ?? _destinationRoot, []);
        return needed > free ? new SpaceShortage(_destinationRoot, needed, free) : null;
    }

    /// <summary>Los orígenes nuevos se copiarán aunque no quepan (al llenarse el disco, la copia espera).</summary>
    public void ForceSpace() => SpaceForced = true;

    private long BytesNeeded(CopyPlan plan, string destination, HashSet<string> renamed)
    {
        long needed = 0;
        var folders = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in plan.Files)
        {
            if (renamed.Contains(file.Source) || (_options.Move && SameVolume(file.Source, destination)))
            {
                continue; // mover en el mismo volumen no ocupa espacio
            }

            // Carpeta de destino nueva: nada de lo de dentro existe todavía (sin preguntar archivo por archivo).
            string folder = Path.GetDirectoryName(file.Destination) ?? "";
            if (!folders.TryGetValue(folder, out bool exists))
            {
                folders[folder] = exists = Directory.Exists(folder);
            }

            if (!exists)
            {
                needed += file.Length;
                continue;
            }

            var existing = new FileInfo(file.Destination);
            if (existing.Exists && IsIdentical(existing, file))
            {
                continue;
            }

            // Un .mcpart ya tiene reservado su tamaño completo.
            var partial = new FileInfo(file.Destination + FileTransfer.PartialSuffix);
            needed += partial.Exists ? Math.Max(0, file.Length - partial.Length) : file.Length;
        }

        return needed;
    }

    private void CopyDirectoryMetadata(PlannedDirectory directory)
    {
        if (CopyPlanner.IsDriveRoot(directory.Source))
        {
            // La raíz de una unidad es oculta y de sistema, con permisos y fechas propios del disco: su carpeta en el
            // destino se queda como una carpeta normal (Robocopy la deja oculta).
            return;
        }

        try
        {
            if (_options.CopySecurity != SecurityParts.None)
            {
                FileMetadata.CopySecurity(directory.Source, directory.Destination, _options.CopySecurity);
            }

            // Las carpetas pueden llevar sus propias preferencias (Opciones › Más): si no, como los archivos.
            if (_options.Extras.FolderAttributes ?? _options.PreserveAttributes)
            {
                var attributes = File.GetAttributes(directory.Source) & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly);
                if (attributes != 0)
                {
                    File.SetAttributes(directory.Destination, File.GetAttributes(directory.Destination) | attributes);
                }
            }

            if (_options.Extras.FolderTimestamps ?? _options.PreserveTimestamps)
            {
                Directory.SetCreationTimeUtc(directory.Destination, Directory.GetCreationTimeUtc(directory.Source));
                Directory.SetLastWriteTimeUtc(directory.Destination, Directory.GetLastWriteTimeUtc(directory.Source));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log(LogLevel.Warning, Texts.F("E_LogFolder", ex.Message), directory.Source);
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F2} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):F1} MB",
        >= 1L << 10 => $"{bytes / 1024.0:F0} KB",
        _ => $"{bytes} B",
    };
}
