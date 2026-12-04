using TranscodeEngine.Api.Bluray;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;

namespace TranscodeEngine.Api.Transcoding;

/// <summary>
/// ffmpeg-backed <see cref="ITranscodeEngine"/> and hosted service. Owns a bounded set of worker loops
/// that drain a job queue, spawn ffmpeg per job (VAAPI or software), parse its <c>-progress</c> stream into
/// live snapshots, and raise the start/complete/fail transitions a consumer cares about.
/// </summary>
public sealed partial class FfmpegTranscodeEngine : ITranscodeEngine, IHostedService, IDisposable
{
    // A job is killed if ffmpeg emits no -progress line for this long: a hung VAAPI init, a stalled NFS
    // read, or a special file (FIFO) that never returns would otherwise block its worker — and, at the
    // default MAX_CONCURRENT_JOBS=1, the whole engine — indefinitely.
    private static readonly TimeSpan NoProgressTimeout = TimeSpan.FromMinutes(5);

    // Hard cap on the ffprobe duration probe so the same kind of special/blocked file can't hang CreateAsync.
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    // Hard cap on the one-shot Main 10 capability encode. Generous, because it pays for the first VAAPI
    // device init of the process, but bounded so a wedged driver downgrades the job instead of hanging it.
    private static readonly TimeSpan CapabilityProbeTimeout = TimeSpan.FromSeconds(20);

    // Terminal jobs are kept this long (and at most this many) so a late GET /jobs poll still sees them,
    // then evicted — otherwise the in-memory dictionary (and the SSE snapshot list) grows without bound.
    private static readonly TimeSpan TerminalJobRetention = TimeSpan.FromHours(1);
    private const int MaxRetainedTerminalJobs = 500;

    // How often the background sweep evicts aged-out terminal jobs. A periodic sweep (not just a post-job
    // one) is what ages out jobs that reach a terminal state without a worker finishing — notably a job
    // cancelled while still queued — so they don't linger when the engine then goes idle.
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(60);

    // The queue is bounded so a flood of POST /jobs can't grow it (and the job dictionary) without limit;
    // a full queue is surfaced to the caller instead of silently consuming memory.
    private const int MaxQueuedJobs = 1024;

    private readonly TranscodeEngineSettings _settings;
    private readonly ILogger<FfmpegTranscodeEngine> _logger;
    private readonly ConcurrentDictionary<string, TranscodeJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<TranscodeJob> _queue = Channel.CreateBounded<TranscodeJob>(
        new BoundedChannelOptions(MaxQueuedJobs) { FullMode = BoundedChannelFullMode.Wait });

    // Whether this host's VAAPI encoder can actually do HEVC Main 10, established once by a throwaway
    // encode. Lazy so a host that never runs a 10-bit job never spawns it, and cached because the answer is
    // a property of the driver, not of the job.
    private readonly Lazy<bool> _vaapiTenBitSupported;
    private readonly Lazy<Task<bool>> _videoProgressSupported;

    private CancellationTokenSource? _cts;
    private Task[] _workers = [];

    public FfmpegTranscodeEngine(TranscodeEngineSettings settings, ILogger<FfmpegTranscodeEngine> logger)
    {
        _settings = settings;
        _logger = logger;
        _vaapiTenBitSupported = new Lazy<bool>(ProbeVaapiTenBitSupport, LazyThreadSafetyMode.ExecutionAndPublication);
        _videoProgressSupported = new Lazy<Task<bool>>(ProbeVideoProgressSupportAsync);
    }

    public event EventHandler<string>? JobStarted;
    public event EventHandler<string>? JobCompleted;
    public event EventHandler<string>? JobFailed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_settings.AppDataDir);
        foreach (var root in _settings.MediaRoots.Values)
        {
            Directory.CreateDirectory(root);
        }

        RestoreJoins();
        RestoreBlurays();
        RestoreClientJobs();
        _cts = new CancellationTokenSource();
        var workerCount = Math.Max(1, _settings.MaxConcurrentJobs);
        var tasks = Enumerable.Range(0, workerCount)
            .Select(_ => Task.Run(() => WorkerLoopAsync(_cts.Token)))
            .ToList();
        // A background sweep so terminal jobs are evicted on a timer, not only when the next job finishes.
        tasks.Add(Task.Run(() => MaintenanceLoopAsync(_cts.Token)));
        _workers = tasks.ToArray();

        _logger.LogInformation(
            "Transcode engine started with {Workers} worker(s); default hwaccel {Hardware}, vaapi device {Device}.",
            workerCount, _settings.DefaultHardware, _settings.VaapiDevice);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Writer.TryComplete();
        _cts?.Cancel();

        foreach (var job in _jobs.Values)
        {
            job.CancelRequested = true;
            TryKill(job);
        }

        try
        {
            await Task.WhenAll(_workers).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            // Best-effort shutdown.
        }
    }

    private readonly SemaphoreSlim _creationGate = new(1, 1);
    // A terminal state may be visible before the worker finishes scratch cleanup and persistence.
    // Keep that admission owned until the worker has completely left its output paths.
    private readonly HashSet<TranscodeJob> _activeWriters = [];

    public async Task<JobDescriptor> CreateAsync(TranscodeJobRequest request, CancellationToken cancellationToken)
    {
        if (QualityLevels.EncoderQualityError(request.EncoderQuality, request.CopyVideo || request.IsExtraction || request.IsJoin || request.Bluray is not null,
                request.VideoCodec, request.HardwareAcceleration, request.QualityLevel) is { } qualityError)
            throw new ArgumentException(qualityError);
        if (request.ClientJobId is { } clientId && (!Guid.TryParseExact(clientId, "N", out var parsedId) || parsedId == Guid.Empty))
            throw new ArgumentException("clientJobId must be a nonempty UUID in N format.");
        if (request.ClientJobId is not null)
            request = request with { ClientJobId = CanonicalJobId(request.ClientJobId) };
        ValidateJoinRequest(request);
        await _creationGate.WaitAsync(cancellationToken);
        try
        {
            lock (_joinJournalGate)
            {
                RestoreJob(request.ClientJobId);
                if ((FindExistingClientJob(request) ?? FindExistingBluray(request) ?? FindExistingJoin(request)) is { } previous) return previous;
                RequireOutputAvailable(request);
            }
        }
        finally { _creationGate.Release(); }

        // Probing external files must not serialize unrelated submissions. Recheck admission after
        // probing so concurrent retries and writers still insert at most one job for an id/output.
        return await CreateCoreAsync(request, cancellationToken);
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static void ValidateJoinRequest(TranscodeJobRequest request)
    {
        if (!request.IsJoin) return;
        if (request.JoinPaths!.Count != 2 || request.JoinPaths.Any(string.IsNullOrWhiteSpace) ||
            request.JoinPaths.Select(Path.GetFullPath).Distinct(PathComparer).Count() != 2)
            throw new ArgumentException("Choose two different video files.");
        if (string.IsNullOrWhiteSpace(request.OutputPath) ||
            !request.OutputPath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A join requires a Matroska (.mkv) output.");
        if (request.JoinPaths.Select(Path.GetFullPath).Contains(Path.GetFullPath(request.OutputPath), PathComparer))
            throw new ArgumentException("Both inputs and the output must be different files.");
        if (request.ClientJobId is { } id && (!Guid.TryParseExact(id, "N", out var guid) || guid == Guid.Empty))
            throw new ArgumentException("clientJobId must be a nonempty UUID in N format.");
    }

    private JobDescriptor? FindExistingJoin(TranscodeJobRequest request)
    {
        if (!request.IsJoin || request.ClientJobId is not { } id) return null;
        if (!_jobs.ContainsKey(id)) RestoreJoins(id);
        if (!_jobs.TryGetValue(id, out var previous)) return null;
        if (!previous.Request.IsJoin || !PathComparer.Equals(previous.Request.OutputPath, request.OutputPath) ||
            !(previous.Request.JoinPaths ?? []).SequenceEqual(request.JoinPaths!, PathComparer))
            throw new ArgumentException("This clientJobId already identifies a different join.");
        return new JobDescriptor(id, request.InputPath, request.OutputPath,
            previous.JoinParts?.Sum(part => part.Duration), null, previous.OutputPaths);
    }

    private void RequireOutputAvailable(TranscodeJobRequest request)
    {
        if ((request.IsJoin || request.Bluray is not null || IsClientJob(request)) && File.Exists(request.OutputPath))
            throw new ArgumentException("The output already exists; choose another filename.");
        if (_jobs.Values.Any(job => !job.IsTerminal && (job.Request.IsJoin || request.IsJoin || job.Request.Bluray is not null || request.Bluray is not null || IsClientJob(job.Request) || IsClientJob(request)) &&
            job.OutputPaths.Select(Path.GetFullPath).Intersect(request.OutputPaths.Select(Path.GetFullPath), PathComparer).Any()))
            throw new ArgumentException("Another job is already writing this output.");
    }

    private async Task<JobDescriptor> CreateCoreAsync(TranscodeJobRequest request, CancellationToken cancellationToken)
    {
        var source = request.IsJoin || request.Bluray is not null ? default : await ProbeSourceAsync(request.InputPath, cancellationToken, request.VideoStreamIndex);
        if (request.VideoStreamIndex is not null)
        {
            var selectionStreams = await ProbeStreamsAsync(request.InputPath, cancellationToken);
            if (VideoSelectionError(request, selectionStreams) is { } selectionError)
                throw new ArgumentException(selectionError);
        }
        var duration = source.DurationSeconds;
        var inputSize = TryFileLength(request.InputPath);

        // An extraction names streams by absolute index, and getting one wrong is only discovered by ffmpeg
        // after it has read the whole container — an expensive way to learn about a typo on a job that is
        // disk-bound by nature. A probe that cannot answer skips the check rather than refusing the job: the
        // same degradation the duration probe already makes, and the job still fails honestly if it was wrong.
        if (request.IsExtraction &&
            await ProbeStreamsAsync(request.InputPath, cancellationToken) is { Count: > 0 } streams &&
            ExtractionOutputError(streams, request.Outputs ?? []) is { } error)
        {
            // No paramName: this message is served to an API caller verbatim, and ArgumentException would
            // append "(Parameter 'request')" to it — an internal detail in a message about their request.
            throw new ArgumentException(error);
        }

        // A Dolby Vision conversion only means anything on a dual-layer profile 7 source, and that is a fact
        // about the input the endpoint cannot see. Refused here for the reason an extraction's stream check
        // is: the input is already probed, and a job that would run three tools over the whole file before
        // discovering the metadata was never there is an expensive way to learn it.
        if (request.ConvertsDolbyVision && DolbyVisionConversionError(source) is { } dolbyVisionError)
        {
            throw new ArgumentException(dolbyVisionError);
        }

        JoinMediaInfo[]? joinParts = null;
        if (request.IsJoin)
        {
            joinParts = [await ProbeJoinAsync(request.JoinPaths![0], cancellationToken),
                         await ProbeJoinAsync(request.JoinPaths[1], cancellationToken)];
            JoinMediaInfo.Validate(joinParts[0], joinParts[1]);
            duration = joinParts.Sum(part => part.Duration);
            inputSize = request.JoinPaths.Sum(path => new FileInfo(path).Length);
        }
        BlurayPlaylist? discPlaylist = null;
        if (request.Bluray is { } selection)
        {
            if (!request.CopyVideo || request.IsJoin || request.IsExtraction || request.ConvertsDolbyVision || request.AdditionalInputs is { Count: > 0 })
                throw new ArgumentException("Disc jobs copy the selected playlist; unsupported transformations must be applied to the resulting MKV.");
            if (!DolbyVisionTooling.Describe(_settings).BlurayImport)
                throw new ArgumentException("Blu-ray MKV creation requires MKVToolNix 81 or newer.");
            var inspection = await new BlurayInspector(_settings).InspectAsync(request.InputPath, selection.PlaylistId, cancellationToken);
            if (inspection.Revision != selection.Revision) throw new ArgumentException("The disc changed; inspect it again.");
            discPlaylist = inspection.Playlists.Single(p => p.Id == selection.PlaylistId);
            ValidateBluraySelection(selection, discPlaylist);
            duration = discPlaylist.DurationSeconds;
            inputSize = inspection.SizeBytes;
        }
        var jobId = request.ClientJobId ?? Guid.NewGuid().ToString("n");
        var job = new TranscodeJob(jobId, request, duration, source.VideoPixelFormat, source) { JoinParts = joinParts, BlurayPlaylist = discPlaylist };
        await _creationGate.WaitAsync(cancellationToken);
        try
        {
            lock (_joinJournalGate)
            {
                RestoreJob(request.ClientJobId);
                if ((FindExistingClientJob(request) ?? FindExistingBluray(request) ?? FindExistingJoin(request)) is { } previous) return previous;
                RequireOutputAvailable(request);
                SaveJoinCore(job, admitting: true);
                _jobs[jobId] = job;
                if (!_queue.Writer.TryWrite(job))
                {
                    _jobs.TryRemove(jobId, out _);
                    if (IsClientJob(request)) File.Delete(ClientJournalPath(jobId));
                    if (request.IsJoin) File.Delete(JoinJournalPath(jobId));
                    if (request.Bluray is not null) File.Delete(BlurayJournalPath(jobId));
                    throw new InvalidOperationException(
                        "The transcode engine cannot accept the job (the queue is full or the engine is shutting down).");
                }
                return new JobDescriptor(jobId, request.InputPath, request.OutputPath, duration, inputSize, job.OutputPaths);
            }
        }
        finally { _creationGate.Release(); }
    }

    public Task CancelAsync(string jobId, CancellationToken cancellationToken)
    {
        lock (_joinJournalGate)
        {
            RestoreJob(jobId);
            if (_jobs.TryGetValue(jobId, out var job))
            {
                job.CancelRequested = true;
                TryKill(job);
                // Claimed workers finish cancellation and scratch cleanup before releasing ownership.
                if (job.State is JobState.Queued && !_activeWriters.Contains(job))
                {
                    job.Complete(JobState.Cancelled);
                    SaveJoinCore(job);
                }
            }
        }

        return Task.CompletedTask;
    }

    public Task RemoveAsync(string jobId, bool deleteOutput, CancellationToken cancellationToken)
    {
        lock (_joinJournalGate)
        {
            RestoreJob(jobId);
            if (_jobs.TryGetValue(jobId, out var active) &&
                (active.Request.Bluray is not null || active.Request.ClientJobId is not null) &&
                (_activeWriters.Contains(active) || !active.IsTerminal))
                throw new InvalidOperationException("Cancel the job and wait for completion before removing it.");
            // Do not forget a client-owned job if its durable record could not be removed.
            if (active is not null && IsClientJob(active.Request)) File.Delete(ClientJournalPath(active.JobId));
            if (_jobs.TryRemove(jobId, out var job))
            {
                if (job.Request.IsJoin) TryDeleteOutput(JoinJournalPath(job.JobId));
                if (job.Request.Bluray is not null) TryDeleteOutput(BlurayJournalPath(job.JobId));
                job.CancelRequested = true;
                TryKill(job);
                // A failed no-overwrite publication may have found somebody else's destination.
                if (deleteOutput && (!IsClientJob(job.Request) || job.State == JobState.Completed))
                    foreach (var path in job.OutputPaths) TryDeleteOutput(path);
            }
        }
        return Task.CompletedTask;
    }

    public JobSnapshot? GetSnapshot(string jobId)
    {
        RestoreJob(jobId);
        return _jobs.TryGetValue(jobId, out var job) ? job.ToSnapshot() : null;
    }

    public IReadOnlyList<JobSnapshot> GetAllSnapshots() =>
        _jobs.Values.Select(job => job.ToSnapshot()).ToList();

    private async Task WorkerLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var job in _queue.Reader.ReadAllAsync(cancellationToken))
            {
                lock (_joinJournalGate)
                {
                    if (!_jobs.TryGetValue(job.JobId, out var current) || !ReferenceEquals(current, job) ||
                        job.CancelRequested || job.State != JobState.Queued || !_activeWriters.Add(job)) continue;
                }
                try { await RunJobAsync(job, cancellationToken); }
                finally
                {
                    lock (_joinJournalGate)
                    {
                        // All runners, including staged Dolby Vision, persist before releasing ownership.
                        try { SaveJoinCore(job); }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        { _logger.LogError(exception, "Could not persist terminal job {JobId}.", job.JobId); }
                        _activeWriters.Remove(job);
                        PruneTerminalJobs();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task MaintenanceLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(MaintenanceInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                PruneTerminalJobs();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task RunJobAsync(TranscodeJob job, CancellationToken cancellationToken)
    {
        // The job can be cancelled between being dequeued and reaching here; don't spawn ffmpeg for it.
        if (job.CancelRequested)
        {
            job.Complete(JobState.Cancelled);
            return;
        }

        var request = job.Request;
        var explicitQuality = request.EncoderQuality is not null;
        var hardware = explicitQuality ? request.HardwareAcceleration : ResolveHardware(request.HardwareAcceleration);
        if (explicitQuality && !HardwareProbe.IsEncoderAvailable(HardwareProbe.Detect(_settings), hardware))
        {
            FailEncoderSelection(job, $"The selected {HardwareLabel(hardware)} encoder is unavailable.");
            return;
        }

        if (hardware == TranscodeHardware.None || request.CopyVideo || request.IsExtraction || request.IsJoin)
        {
            await RunJobWithEncoderAsync(job, hardware, cancellationToken);
            return;
        }

        try { await _hardwareDiscoveryGate.WaitAsync(cancellationToken); }
        catch (OperationCanceledException)
        {
            job.Complete(JobState.Cancelled);
            return;
        }
        Interlocked.Increment(ref _activeHardwareJobs);
        _hardwareDiscoveryGate.Release();
        try
        {
            if (job.CancelRequested)
                job.Complete(JobState.Cancelled);
            else
                await RunJobWithEncoderAsync(job, hardware, cancellationToken);
        }
        finally { Interlocked.Decrement(ref _activeHardwareJobs); }
    }

    private async Task RunJobWithEncoderAsync(TranscodeJob job, TranscodeHardware hardware, CancellationToken cancellationToken)
    {
        // A VAAPI render node may expose a Main-only HEVC encoder. Check Main 10 before encoding a
        // 10-bit source. Preset jobs can switch to software to keep the input depth.
        if (NeedsVaapiTenBit(job.Request, hardware, job.SourcePixelFormat) && !_vaapiTenBitSupported.Value)
        {
            if (job.Request.EncoderQuality is not null)
            {
                FailEncoderSelection(job, "The selected VAAPI encoder does not support HEVC Main 10 for this source.");
                return;
            }

            _logger.LogWarning(
                "Job {JobId}: VAAPI is available but its HEVC encoder cannot do Main 10, and the source is " +
                "{PixelFormat}; falling back to software so the encode keeps its bit depth.",
                job.JobId, job.SourcePixelFormat);
            hardware = TranscodeHardware.None;
        }

        job.Start(hardware);
        JobStarted?.Invoke(this, job.JobId);

        // A Dolby Vision conversion is a copy job that runs as several tool stages rather than one ffmpeg
        // invocation; it shares the state transitions above and takes its own path from here.
        if (job.Request.Bluray is not null)
        {
            await RunBlurayJobAsync(job, cancellationToken);
            return;
        }

        if (job.Request.ConvertsDolbyVision)
        {
            await RunDolbyVisionJobAsync(job, hardware, cancellationToken);
            return;
        }

        // Make the actually-selected encoder visible: a *_vaapi / *_videotoolbox encoder that then completes
        // means hardware encoding really happened (ffmpeg errors out if it can't init the device — it never
        // silently falls back to software mid-run).
        _logger.LogInformation(
            "Job {JobId}: encoding with {Encoder} ({Acceleration}).",
            job.JobId, EncoderName(job.Request.VideoCodec, hardware), HardwareLabel(hardware));

        // Write to a temp file beside each destination and only rename them onto the real outputs on a clean
        // exit — so a failed, cancelled, or interrupted run can never truncate/destroy a pre-existing file at
        // an output path (ffmpeg's -y truncates its target the moment it starts).
        var outputPaths = job.OutputPaths;
        var tempPaths = outputPaths.Select(path => TempOutputPath(path, job.JobId)).ToList();

        // With more than one muxer, ffmpeg's total_size reports one output's bytes rather than the run's, so
        // the job measures its own files instead.
        if (tempPaths.Count > 1)
        {
            job.TrackOutputSizes(tempPaths);
        }

        var psi = new ProcessStartInfo(_settings.FfmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var directory in outputPaths.Select(path => Path.GetDirectoryName(path) ?? ".").Distinct(StringComparer.Ordinal))
        {
            Directory.CreateDirectory(directory);
        }

        var stderrTail = new StderrTail();
        try
        {
            var request = job.Request;
            var trackVideoProgress = !request.CopyVideo && !request.IsExtraction && !request.IsJoin &&
                await _videoProgressSupported.Value.WaitAsync(cancellationToken);
            foreach (var arg in BuildArguments(job, hardware, tempPaths, trackVideoProgress))
            {
                psi.ArgumentList.Add(arg);
            }

            if (job.Request.IsJoin)
            {
                var parts = job.JoinParts!;
                foreach (var part in parts) part.RequireUnchanged();
                await File.WriteAllTextAsync(job.JoinListPath, JoinMediaInfo.ConcatList(job.Request.JoinPaths!, parts), cancellationToken);
                await File.WriteAllTextAsync(job.JoinMetadataPath, JoinMediaInfo.Metadata(parts), cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (job.CancelRequested)
            {
                job.Complete(JobState.Cancelled);
                return;
            }

            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

            // Watchdog: reset on every progress line; if ffmpeg goes silent for NoProgressTimeout the linked
            // token cancels the wait and we kill it. Linked to the worker token so shutdown still cancels too.
            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var elapsed = new Stopwatch();
            process.ErrorDataReceived += (_, e) => stderrTail.Append(e.Data);
            process.OutputDataReceived += (_, e) =>
            {
                job.ApplyProgressLine(e.Data, elapsed.Elapsed.TotalSeconds);
                if (e.Data is not null)
                {
                    try { watchdog.CancelAfter(NoProgressTimeout); }
                    catch (ObjectDisposedException) { /* The wait already returned; nothing to extend. */ }
                }
            };

            elapsed.Start();
            if (!process.Start())
            {
                throw new InvalidOperationException("ffmpeg failed to start.");
            }

            job.AttachProcess(process);
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            watchdog.CancelAfter(NoProgressTimeout);

            // A cancel that arrived during start (before the process was attached) would have been a no-op;
            // now that the process is attached, honour it.
            if (job.CancelRequested)
            {
                TryKill(job);
            }

            try
            {
                await process.WaitForExitAsync(watchdog.Token);
            }
            catch (OperationCanceledException)
            {
                // The wait can be cancelled three ways: a user cancel, engine shutdown, or the no-progress
                // watchdog. Kill ffmpeg, then classify — a cancel (either kind) must report Cancelled even if
                // the watchdog token happened to be the one that fired (a killed-but-slow-to-exit process
                // still emits no progress), and only a genuine watchdog trip is a Failed.
                TryKill(job);
                if (ClassifyInterruptedWait(job.CancelRequested, cancellationToken.IsCancellationRequested) == JobState.Cancelled)
                {
                    job.Complete(JobState.Cancelled);
                    _logger.LogInformation("Job {JobId} cancelled.", job.JobId);
                }
                else
                {
                    // Watchdog: ffmpeg produced no progress for NoProgressTimeout (hung device init, stalled
                    // read, a special file that never returns) — fail the job rather than block the worker.
                    job.Fail();
                    JobFailed?.Invoke(this, job.JobId);
                    _logger.LogWarning(
                        "Job {JobId} killed: ffmpeg made no progress for {Timeout}. {Tail}",
                        job.JobId, NoProgressTimeout, stderrTail.Text);
                }

                return;
            }

            // WaitForExitAsync doesn't guarantee the async stdout/stderr callbacks have drained; the blocking
            // overload does, so the failure tail below carries ffmpeg's real last lines.
            process.WaitForExit();

            if (process.ExitCode == 0 && job.Request.IsJoin && !job.CancelRequested)
            {
                var produced = await ProbeJoinAsync(tempPaths[0], cancellationToken);
                JoinMediaInfo.ValidateOutput(job.JoinParts!, produced);
            }
            if (job.CancelRequested)
            {
                job.Complete(JobState.Cancelled);
                _logger.LogInformation("Job {JobId} cancelled.", job.JobId);
            }
            else if (process.ExitCode == 0 && TryPublishOutputs(job, tempPaths, outputPaths, stderrTail))
            {
                job.Complete(JobState.Completed);
                // Shared finalization persists this result without letting journal I/O reverse publication.
                JobCompleted?.Invoke(this, job.JobId);
                _logger.LogInformation("Job {JobId} completed.", job.JobId);
            }
            else if (process.ExitCode != 0)
            {
                job.Fail(stderrTail.Text);
                JobFailed?.Invoke(this, job.JobId);
                _logger.LogWarning("Job {JobId} failed (ffmpeg exit {Code}). {Tail}", job.JobId, process.ExitCode, stderrTail.Text);
            }
            // else: ffmpeg exited 0 but the rename failed — TryPublishOutput already marked the job Failed.
        }
        catch (Exception exception)
        {
            if (job.CancelRequested || cancellationToken.IsCancellationRequested)
            {
                job.Complete(JobState.Cancelled);
                _logger.LogInformation("Job {JobId} cancelled.", job.JobId);
            }
            else
            {
                job.Fail(exception.Message);
                JobFailed?.Invoke(this, job.JobId);
                _logger.LogError(exception, "Job {JobId} errored. {Tail}", job.JobId, stderrTail.Text);
            }
        }
        finally
        {
            // The Process is disposed as the using scope exits; drop the reference so a later cancel/shutdown
            // kill is a no-op instead of touching a disposed object.
            job.DetachProcess();

            // Only ever discard the temp files — a pre-existing file at an output path is never touched on
            // failure/cancel. A completed job has already renamed its temps onto the outputs.
            if (job.State is JobState.Cancelled or JobState.Failed)
            {
                foreach (var tempPath in tempPaths)
                {
                    TryDeleteOutput(tempPath);
                }
            }

            if (job.Request.IsJoin)
            {
                TryDeleteOutput(job.JoinListPath);
                TryDeleteOutput(job.JoinMetadataPath);
            }
        }
    }

    /// <summary>
    /// Renames each finished temp onto its real output path (replacing any existing file — the successful
    /// run is the new good result). Returns false, and marks the job failed, if any rename can't be done, so
    /// a broken publish is never reported as a success.
    /// <para>
    /// A run writing several files publishes them in order, and the set is <b>not</b> atomic. A failure
    /// partway through is reported with the paths that did land, rather than rolled back: the files already
    /// published are files the caller asked for, and deleting them to restore tidiness would destroy the
    /// result of work that succeeded. The consumer's contract matches — it records what exists and treats
    /// the job as failed.
    /// </para></summary>
    internal bool TryPublishOutputs(
        TranscodeJob job,
        IReadOnlyList<string> tempPaths,
        IReadOnlyList<string> outputPaths,
        StderrTail stderrTail)
    {
        if (tempPaths.Count != outputPaths.Count)
        {
            // The caller builds both from one list, so this cannot happen from the worker — but the method is
            // reachable on its own, and an index out of range here would surface as an unexplained job
            // failure rather than as the programming error it is.
            throw new ArgumentException(
                $"A job has {tempPaths.Count} temp path(s) for {outputPaths.Count} output(s).", nameof(tempPaths));
        }

        var published = new List<string>(outputPaths.Count);
        for (var index = 0; index < outputPaths.Count; index++)
        {
            try
            {
                File.Move(tempPaths[index], outputPaths[index], overwrite: !job.Request.IsJoin && !IsClientJob(job.Request));
                published.Add(outputPaths[index]);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                job.Fail($"Could not publish the output: {exception.Message}");
                JobFailed?.Invoke(this, job.JobId);
                _logger.LogError(
                    exception,
                    "Job {JobId}: ffmpeg succeeded but publishing the output {Output} failed. {Published} {Tail}",
                    job.JobId,
                    outputPaths[index],
                    published.Count > 0
                        ? $"These outputs were published and are left in place: {string.Join(", ", published)}."
                        : "Nothing was published.",
                    stderrTail.Text);
                return false;
            }
        }

        return true;
    }

    /// <summary>The in-progress encode target: a hidden temp file beside the real output that preserves its
    /// extension — ffmpeg picks the muxer from it — and is renamed onto the output only on success.</summary>
    private static string TempOutputPath(string outputPath, string jobId)
    {
        var directory = Path.GetDirectoryName(outputPath) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(outputPath);
        var extension = Path.GetExtension(outputPath);
        return Path.Combine(directory, $".{stem}.{jobId}.part{extension}");
    }

    /// <summary>Evicts terminal jobs once they age past the retention window, and caps how many are kept, so
    /// the in-memory job dictionary and the SSE snapshot list stay bounded no matter how many jobs have run.
    /// Called after each job finishes.</summary>
    private void PruneTerminalJobs()
    {
        lock (_joinJournalGate)
        {
            var terminal = _jobs.Values
                .Where(job => job.IsTerminal && !_activeWriters.Contains(job))
                .Select(job => (job.JobId, job.CompletedAt))
                .ToList();
            foreach (var jobId in SelectTerminalJobsToEvict(terminal, DateTimeOffset.UtcNow, TerminalJobRetention, MaxRetainedTerminalJobs))
                _jobs.TryRemove(jobId, out _);
        }
    }

    /// <summary>Chooses which terminal jobs to evict: any older than <paramref name="retention"/>, plus — if
    /// more than <paramref name="maxRetained"/> survive that cut — the oldest of the rest, so retention is
    /// bounded by both age and count. Pure so the policy can be unit-tested directly.</summary>
    internal static IReadOnlyList<string> SelectTerminalJobsToEvict(
        IReadOnlyCollection<(string JobId, DateTimeOffset? CompletedAt)> terminalJobs,
        DateTimeOffset now,
        TimeSpan retention,
        int maxRetained)
    {
        var evict = new List<string>();
        var survivors = new List<(string JobId, DateTimeOffset? CompletedAt)>();
        foreach (var job in terminalJobs)
        {
            if (job.CompletedAt is { } completedAt && now - completedAt > retention)
            {
                evict.Add(job.JobId);
            }
            else
            {
                survivors.Add(job);
            }
        }

        if (survivors.Count > maxRetained)
        {
            foreach (var job in survivors
                .OrderBy(job => job.CompletedAt ?? DateTimeOffset.MinValue)
                .Take(survivors.Count - maxRetained))
            {
                evict.Add(job.JobId);
            }
        }

        return evict;
    }

    /// <summary>Classifies why the exit wait was cancelled: a user cancel or engine shutdown is a
    /// <see cref="JobState.Cancelled"/> — even if the no-progress watchdog token is the one that fired, since
    /// a killed-but-slow-to-exit process still emits no progress; only a wait cancelled with neither pending
    /// is a genuine watchdog trip, reported as <see cref="JobState.Failed"/>.</summary>
    internal static JobState ClassifyInterruptedWait(bool cancelRequested, bool shutdownRequested) =>
        cancelRequested || shutdownRequested ? JobState.Cancelled : JobState.Failed;

    /// <summary>Builds the ffmpeg argument list. The video is either copied (remux) or re-encoded: VAAPI uses
    /// the proven software-decode → <c>hwupload</c> → hardware-encode chain (most compatible across arbitrary
    /// inputs); VideoToolbox (native macOS) maps straight to the platform encoder; AMF (native Windows + AMD)
    /// hardware-decodes on the VCN via D3D11VA (the decoder downloads the surfaces to system memory) and
    /// hardware-encodes with the <c>*_amf</c> encoders; software uses libx264/libx265. Every path carries the
    /// rate control its family expresses the job's quality level in.
    /// An optional downscale is applied with the GPU scaler on VAAPI and the CPU <c>scale</c> filter
    /// elsewhere. Audio and (for Matroska outputs) subtitle/attachment
    /// streams are copied — all of them, or the explicitly selected subset — so nothing is silently dropped.</summary>
    internal List<string> BuildArguments(
        TranscodeJob job, TranscodeHardware hardware, IReadOnlyList<string>? destinations = null, bool trackVideoProgress = false)
    {
        var request = job.Request;
        if (request.IsJoin)
            return ["-hide_banner", "-nostdin", "-y", "-f", "concat", "-safe", "0", "-i", job.JoinListPath,
                "-f", "ffmetadata", "-i", job.JoinMetadataPath, "-map", "0", "-map_metadata", "0",
                "-map_chapters", "1", "-c", "copy", "-progress", "pipe:1", "-nostats",
                destinations is { Count: > 0 } ? destinations[0] : request.OutputPath!];

        // An extraction composes nothing: it maps no video, runs no encoder, and writes one file per stream.
        // None of the argument construction below applies to it.
        if (request.IsExtraction)
        {
            return BuildExtractionArguments(request, destinations);
        }

        // The muxer is inferred from the destination's extension; the temp path preserves it, so the
        // keepSubtitles (.mkv) decision below is unaffected whether we write the temp or the final path.
        var output = destinations is { Count: > 0 } ? destinations[0] : request.OutputPath!;
        var args = new List<string> { "-hide_banner", "-nostdin", "-y" };

        // Hardware decode setup only matters when we actually re-encode; a video copy never touches the GPU.
        if (!request.CopyVideo)
        {
            if (hardware == TranscodeHardware.Vaapi)
            {
                args.Add("-vaapi_device");
                args.Add(_settings.VaapiDevice);
            }
            else if (hardware == TranscodeHardware.Amf)
            {
                // Hardware-decode on the AMD VCN (D3D11VA); the *_amf encoders want system-memory frames, so
                // the decoded surfaces have to come back off the GPU.
                //
                // -hwaccel_output_format is deliberately left unset. That is the only setting where ffmpeg
                // downloads each surface into *its own* software format: the transfer is
                // av_hwframe_transfer_data, which copies but cannot convert, and with no format requested it
                // takes the first format the surface offers (its sw_format — nv12 for 8-bit, p010 for 10-bit).
                // Both alternatives break on one depth or the other:
                //   * nv12  — pins the transfer to nv12, so every 10-bit (P010) source dies with EINVAL
                //             ("Failed to transfer data to output frame: -22").
                //   * d3d11 — keeps the surfaces on the GPU and needs an hwdownload filter, but the filter
                //             graph negotiates its format up front, before it can know what the frames carry;
                //             even `hwdownload,format=nv12|p010` settles on the first candidate and 10-bit
                //             sources die with "Invalid output format nv12 for hwframe download".
                // ffmpeg then converts to whatever the encoder advertises: hevc_amf takes p010 straight
                // through (10-bit preserved), h264_amf is 8-bit only and gets an inserted nv12 conversion.
                args.Add("-hwaccel");
                args.Add("d3d11va");
            }
        }

        args.Add("-i");
        args.Add(request.InputPath);

        // A merge names further files whose streams join the output; their ffmpeg input ordinals follow the
        // primary's, so the first additional input is 1.
        var additional = request.AdditionalInputs ?? [];
        foreach (var input in additional)
        {
            args.Add("-i");
            args.Add(input.Path);
        }

        // Map the primary video stream (0:v:0, never a bare 0:v — that would also grab attached cover-art
        // "video" streams the hardware encoders reject), then the selected audio and subtitle streams.
        //
        // A Dolby Vision conversion is the exception: its ffmpeg stage composes everything *but* the picture,
        // which the tool stages rewrite and mkvmerge adds back (see FfmpegTranscodeEngine.DolbyVision.cs), so
        // mapping the video here would only copy fifty gigabytes into a file about to be discarded. -vn says
        // so explicitly: should the maps below select nothing, ffmpeg falls back to automatic stream
        // selection, and without -vn that would *re-encode* the picture into the discarded file. The runner
        // skips this stage altogether when nothing is selected (TracksStageMapsAnything); -vn is the guard
        // for the case it cannot foresee.
        if (request.ConvertsDolbyVision)
        {
            args.Add("-vn");
        }
        else
        {
            args.Add("-map");
            args.Add(request.VideoStreamIndex is { } videoIndex ? $"0:{videoIndex}" : "0:v:0");
        }

        // Subtitles (and the attachment fonts that ASS subs render with) only when the output is Matroska:
        // mkv carries any subtitle/attachment codec, so a stream copy always works. Other containers (e.g.
        // mp4) reject most subtitle codecs on copy, which would fail the whole job, so we omit them there.
        var keepSubtitles = request.OutputPath?.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) == true;

        // The ordered list of mapped streams per type. Output positions are assigned in map order, so this
        // is what turns an (input, absolute index) pair into the position -disposition and -metadata want.
        var audio = MappedStreams(request.AudioStreamIndexes, additional, input => input.AudioStreamIndexes);
        var subtitles = keepSubtitles
            ? MappedStreams(request.SubtitleStreamIndexes, additional, input => input.SubtitleStreamIndexes)
            : [];

        AddStreamMaps(args, "a", audio);
        if (keepSubtitles && AddStreamMaps(args, "s", subtitles))
        {
            args.Add("-map");
            args.Add("0:t?");
        }

        // Video: copy (remux, lossless, HDR-safe) or re-encode with the selected encoder + optional downscale.
        // A Dolby Vision conversion mapped no video above, so it names no video codec either.
        if (request.ConvertsDolbyVision)
        {
            // Nothing to say: the picture is not in this output.
        }
        else if (request.CopyVideo)
        {
            args.Add("-c:v");
            args.Add("copy");
        }
        else
        {
            AddVideoEncode(args, request, hardware, job.SourcePixelFormat);
        }

        AddAudioCodecs(args, audio, request.AudioTargets);
        if (keepSubtitles)
        {
            args.Add("-c:s");
            args.Add("copy");
        }

        if (request.VideoStreamIndex is not null)
        {
            // An explicit no-op preserves copied dispositions and disables ffmpeg's automatic default
            // assignment when the selected subset omits the input's default track.
            if (!request.ConvertsDolbyVision) args.AddRange(["-disposition:v", "+0"]);
            if (audio.Count > 0) args.AddRange(["-disposition:a", "+0"]);
            if (keepSubtitles && subtitles.Count > 0) args.AddRange(["-disposition:s", "+0"]);
        }
        AddDefaultDisposition(args, "a", audio, request.DefaultAudioStreamIndex);
        if (keepSubtitles)
        {
            AddDefaultDisposition(args, "s", subtitles, request.DefaultSubtitleStreamIndex);
        }

        if (!request.ConvertsDolbyVision && request.VideoStreamIndex is { } videoIndexForMetadata)
            AddMetadataOverrides(args, "v", [new MappedStream(0, videoIndexForMetadata)], request.MetadataOverrides);
        AddMetadataOverrides(args, "a", audio, request.MetadataOverrides);
        if (keepSubtitles)
        {
            AddMetadataOverrides(args, "s", subtitles, request.MetadataOverrides);
        }

        // Overall mux progress can trail the video by minutes when a copied subtitle track is sparse.
        if (trackVideoProgress && !request.CopyVideo)
        {
            args.AddRange(["-stats_mux_pre:v:0", "pipe:1", "-stats_mux_pre_fmt:v:0", "video_time={t}"]);
        }

        args.Add("-progress");
        args.Add("pipe:1");
        args.Add("-nostats");
        args.Add(output);
        return args;
    }

    /// <summary>
    /// Builds the arguments for an extraction: one input, one output group per named stream, and none of the
    /// three things every composed job emits — no <c>-map 0:v:0</c>, no <c>-c:v</c>, and no hardware decode
    /// setup, since nothing is decoded or encoded.
    /// <para>
    /// <c>-progress</c> and <c>-nostats</c> are global options, so unlike the composed path (where they sit
    /// just before the single output, which reads the same) they have to precede the <b>first</b> output.
    /// Everything after that is per-output and is emitted ahead of the file it belongs to;
    /// <c>-metadata:s:0</c> addresses that output's only stream, which is what one-stream-per-file buys.
    /// </para></summary>
    private static List<string> BuildExtractionArguments(TranscodeJobRequest request, IReadOnlyList<string>? destinations)
    {
        var outputs = request.Outputs ?? [];

        // Destinations line up with the outputs one for one, or there are none and each output writes to its
        // own final path (which is what the argument tests do). A shorter list is a caller error, and reading
        // past its end would silently write one output over another's destination.
        if (destinations is not null && destinations.Count != outputs.Count)
        {
            throw new ArgumentException(
                $"An extraction has {destinations.Count} destination(s) for {outputs.Count} output(s).", nameof(destinations));
        }

        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-i", request.InputPath, "-progress", "pipe:1", "-nostats" };

        for (var index = 0; index < outputs.Count; index++)
        {
            var output = outputs[index];
            args.Add("-map");
            args.Add($"0:{output.StreamIndex.ToString(CultureInfo.InvariantCulture)}");

            if (output.Codec is ExtractionCodec.Copy)
            {
                args.Add("-c");
                args.Add("copy");
            }
            else
            {
                // Only ever a subtitle: the endpoint refuses a text codec on anything else.
                args.Add("-c:s");
                args.Add(SubtitleEncoder(output.Codec));
            }

            // A field the request left null is not emitted, so the source stream's own tag survives into the
            // extracted file — the same rule a composed job's metadata overrides follow.
            if (output.Language is { Length: > 0 } language)
            {
                args.Add("-metadata:s:0");
                args.Add($"language={language}");
            }

            if (output.Title is { Length: > 0 } title)
            {
                args.Add("-metadata:s:0");
                args.Add($"title={title}");
            }

            args.Add(destinations is not null ? destinations[index] : output.Path);
        }

        return args;
    }

    private static string SubtitleEncoder(ExtractionCodec codec) => codec switch
    {
        ExtractionCodec.Srt => "srt",
        ExtractionCodec.Ass => "ass",
        ExtractionCodec.WebVtt => "webvtt",
        _ => throw new ArgumentOutOfRangeException(nameof(codec)),
    };

    /// <summary>Validates explicit selections against the probed input stream types and dispositions.</summary>
    internal static string? VideoSelectionError(TranscodeJobRequest request, IReadOnlyList<ProbedStream> streams)
    {
        if (request.VideoStreamIndex is not { } index) return null;
        if (request.IsExtraction || request.IsJoin || request.Bluray is not null)
            return "Explicit video selection is only supported for composed jobs.";
        if (!streams.Any(s => s.Index == index && s.Kind == "video" && !s.AttachedPicture))
            return "The selected video stream could not be verified in the input.";
        if (request.AudioStreamIndexes?.Any(i => !streams.Any(s => s.Index == i && s.Kind == "audio")) == true ||
            request.SubtitleStreamIndexes?.Any(i => !streams.Any(s => s.Index == i && s.Kind == "subtitle")) == true)
            return "Selected audio/subtitle indexes must match their stream types in the input.";
        return null;
    }

    /// <summary>One stream of the input as the create-time probe reports it. <see cref="Kind"/> is ffprobe's
    /// <c>codec_type</c> (<c>video</c>/<c>audio</c>/<c>subtitle</c>) and <see cref="Codec"/> its
    /// <c>codec_name</c>.</summary>
    internal sealed record ProbedStream(int Index, string Kind, string Codec, bool AttachedPicture = false);

    /// <summary>Subtitle codecs that are pictures rather than text. They cannot become an <c>.srt</c> by any
    /// route ffmpeg offers — turning one into text is OCR, a different mechanism with a different dependency
    /// — so aiming one at a text file is refused up front instead of failing the job after it has read the
    /// whole container.</summary>
    private static readonly HashSet<string> BitmapSubtitleCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle", "xsub",
    };

    /// <summary>Extensions that hold subtitles as text, and therefore cannot carry a bitmap subtitle.</summary>
    private static readonly HashSet<string> TextSubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt",
    };

    /// <summary>
    /// Checks every extraction output against the input's real streams. Pure, so the rules can be tested
    /// without ffmpeg. Returns the first problem as a message, or null when every output is extractable.
    /// </summary>
    internal static string? ExtractionOutputError(
        IReadOnlyList<ProbedStream> streams,
        IReadOnlyList<ExtractionOutput> outputs)
    {
        foreach (var output in outputs)
        {
            var stream = streams.FirstOrDefault(candidate => candidate.Index == output.StreamIndex);
            if (stream is null)
            {
                return $"the input has no stream {output.StreamIndex.ToString(CultureInfo.InvariantCulture)}.";
            }

            // Video is deliberately not extractable: nothing has asked for it, and a raw elementary video
            // stream is a different problem from a track that is already a file elsewhere.
            if (stream.Kind is not ("audio" or "subtitle"))
            {
                return $"stream {output.StreamIndex.ToString(CultureInfo.InvariantCulture)} is {stream.Kind}; only audio and subtitle streams can be extracted.";
            }

            if (output.Codec is not ExtractionCodec.Copy && stream.Kind is not "subtitle")
            {
                return $"stream {output.StreamIndex.ToString(CultureInfo.InvariantCulture)} is {stream.Kind}; a text subtitle codec applies only to a subtitle stream.";
            }

            if (TextSubtitleExtensions.Contains(Path.GetExtension(output.Path)) &&
                BitmapSubtitleCodecs.Contains(stream.Codec))
            {
                return $"stream {output.StreamIndex.ToString(CultureInfo.InvariantCulture)} is {stream.Codec}, a picture-based subtitle, and cannot be written as text to '{Path.GetFileName(output.Path)}'.";
            }
        }

        return null;
    }

    /// <summary>
    /// Chooses what happens to each mapped audio track. With no targets this stays the blanket
    /// <c>-c:a copy</c> it has always been — which is also the only form that works alongside a "copy every
    /// stream of this type" mapping, since that has no addressable positions. Naming even one target switches
    /// to per-position arguments, so the untargeted tracks keep being copied explicitly rather than by
    /// omission.
    /// <para>
    /// No channel argument is emitted. The encoders advertise the layouts they accept and ffmpeg negotiates a
    /// downmix into the filter graph, so a 7.1 source lands as 5.1 on its own; forcing <c>-ac</c> here would
    /// also upmix a stereo track, which is the opposite of what anyone asked for.
    /// </para></summary>
    private static void AddAudioCodecs(
        List<string> args,
        IReadOnlyList<MappedStream> mapped,
        IReadOnlyList<AudioTarget>? targets)
    {
        if (targets is null || targets.Count == 0)
        {
            args.Add("-c:a");
            args.Add("copy");
            return;
        }

        for (var position = 0; position < mapped.Count; position++)
        {
            var stream = mapped[position];
            var target = stream.Index is { } index
                ? targets.FirstOrDefault(entry => entry.Input == stream.Input && entry.StreamIndex == index)
                : null;

            args.Add($"-c:a:{position.ToString(CultureInfo.InvariantCulture)}");
            if (target is null)
            {
                args.Add("copy");
                continue;
            }

            args.Add(AudioEncoder(target.Codec));
            if (target.BitrateKbps is { } kbps)
            {
                args.Add($"-b:a:{position.ToString(CultureInfo.InvariantCulture)}");
                args.Add($"{kbps.ToString(CultureInfo.InvariantCulture)}k");
            }
        }
    }

    private static string AudioEncoder(TranscodeAudioCodec codec) => codec switch
    {
        TranscodeAudioCodec.Ac3 => "ac3",
        _ => "eac3",
    };

    /// <summary>One mapped stream: which input file it comes from and its absolute index inside that file.
    /// A null <see cref="Index"/> is the "copy every stream of this type" selection, which has no single
    /// index and therefore no addressable output position.</summary>
    private readonly record struct MappedStream(int Input, int? Index);

    /// <summary>
    /// The ordered mapped streams of one type: the primary input's selection first, then each additional
    /// input's, which is the order ffmpeg assigns output positions in. A null primary selection stays a
    /// single "all of this type" entry — the endpoint rejects the combinations where that would leave a
    /// disposition or a metadata override unable to name a position.
    /// </summary>
    private static List<MappedStream> MappedStreams(
        IReadOnlyList<int>? primary,
        IReadOnlyList<AdditionalInput> additional,
        Func<AdditionalInput, IReadOnlyList<int>?> select)
    {
        var mapped = primary is null
            ? [new MappedStream(0, null)]
            : primary.Select(index => new MappedStream(0, index)).ToList();

        for (var ordinal = 0; ordinal < additional.Count; ordinal++)
        {
            foreach (var index in select(additional[ordinal]) ?? [])
            {
                mapped.Add(new MappedStream(ordinal + 1, index));
            }
        }

        return mapped;
    }

    /// <summary>Adds <c>-map</c> entries for one stream type. The "all of this type" entry becomes
    /// <c>0:a?</c> / <c>0:s?</c> (optional, so a missing type doesn't fail the job); every other entry maps
    /// one absolute index of its input. Returns whether any stream of the type is kept.</summary>
    private static bool AddStreamMaps(List<string> args, string kind, IReadOnlyList<MappedStream> mapped)
    {
        foreach (var stream in mapped)
        {
            args.Add("-map");
            args.Add(stream.Index is { } index ? $"{stream.Input}:{index}" : $"{stream.Input}:{kind}?");
        }

        return mapped.Count > 0;
    }

    /// <summary>Adds the video encoder, its rate control and an optional downscale for the resolved hardware.
    /// VAAPI scales on the GPU (<c>scale_vaapi</c> inside the hwupload chain); the other paths hand the
    /// encoder system-memory frames, so a plain CPU <c>scale</c> fits. The caller omits
    /// <see cref="TranscodeJobRequest.MaxHeight"/> when the source is already at or below the target, so this
    /// never upscales.
    /// <para>
    /// Every family gets rate control, which is what lets a job actually shrink a file. Each expresses the
    /// same <see cref="TranscodeQualityLevel"/> in its own dialect — a CRF, a constant quantiser, or
    /// VideoToolbox's inverted 1–100 quality — and <see cref="QualityLevels"/> owns the translation. Emitting
    /// nothing (the previous behaviour on every hardware path) left the driver to pick, which meant a
    /// consumer could not ask for a smaller file at all.
    /// </para>
    /// <para>
    /// <paramref name="sourcePixelFormat"/> is the decoded source's depth, which only the VAAPI path reads:
    /// the format it uploads becomes the surface's <c>sw_format</c>, so it decides whether the encoder is
    /// handed 10-bit or truncated 8-bit frames.
    /// </para></summary>
    private void AddVideoEncode(
        List<string> args,
        TranscodeJobRequest request,
        TranscodeHardware hardware,
        string? sourcePixelFormat)
    {
        var height = request.MaxHeight;
        var level = request.QualityLevel ?? QualityLevels.Default;
        var codec = request.VideoCodec;
        var explicitValue = request.EncoderQuality?.ToString(CultureInfo.InvariantCulture);
        var explicitMain10 = explicitValue is not null && codec == TranscodeVideoCodec.Hevc &&
            SourceBitDepth(sourcePixelFormat) > 8;
        switch (hardware)
        {
            case TranscodeHardware.Vaapi:
                // The upload format is the surface's sw_format, and therefore the depth the encoder sees: a
                // hardcoded nv12 converts every 10-bit source to 8 bit in software *before* hwupload, which
                // is invisible in the output except as banding on the gradients HDR material is full of.
                var tenBit = UsesTenBitVaapiUpload(codec, sourcePixelFormat);
                var upload = tenBit ? "p010" : "nv12";
                args.Add("-vf");
                args.Add(height is { } h
                    ? $"format={upload},hwupload,scale_vaapi=w=-2:h={h.ToString(CultureInfo.InvariantCulture)}"
                    : $"format={upload},hwupload");
                args.Add("-c:v");
                args.Add(VaapiEncoder(codec));
                args.Add("-rc_mode");
                args.Add("CQP");
                args.Add("-qp");
                args.Add(explicitValue ?? Number(QualityLevels.HardwareQp(level, codec)));
                if (tenBit)
                {
                    // vaapi_encode derives the profile from the surface format, but naming it keeps a driver
                    // that would rather offer Main from quietly winning the negotiation.
                    args.Add("-profile:v");
                    args.Add("main10");
                }

                break;
            case TranscodeHardware.VideoToolbox:
                AddCpuScale(args, height);
                args.Add("-c:v");
                args.Add(VideoToolboxEncoder(codec));
                // -q:v is VideoToolbox's constant-quality mode and is not available on every host (notably
                // Intel Macs). Where it is missing ffmpeg fails to open the encoder and the job fails with
                // that message, which is the intended outcome: silently encoding at the driver default would
                // hand back a file the requested level says nothing about.
                args.Add("-q:v");
                args.Add(explicitValue ?? Number(QualityLevels.VideoToolboxQuality(level, codec)));
                if (explicitValue is not null)
                    args.AddRange(["-allow_sw", "0"]);
                if (explicitMain10)
                    args.AddRange(["-pix_fmt", "p010le", "-profile:v", "main10"]);
                break;
            case TranscodeHardware.Amf:
                // The decoder already hands back system-memory frames (see the -hwaccel setup), so no
                // hwdownload filter — just the optional CPU downscale.
                AddCpuScale(args, height);
                args.Add("-c:v");
                args.Add(AmfEncoder(codec));
                // CQP is the only quality-style mode AMF offers here: qvbr, hqvbr, vbr_peak+VBAQ and CQP
                // with pre-analysis all fail encoder init with AMF_NOT_SUPPORTED. H.264 exposes a separate
                // B-frame parameter, so an explicit value applies there as well as to I and P frames.
                var qp = explicitValue ?? Number(QualityLevels.HardwareQp(level, codec));
                args.Add("-rc");
                args.Add("cqp");
                args.Add("-qp_i");
                args.Add(qp);
                args.Add("-qp_p");
                args.Add(qp);
                if (explicitValue is not null && codec == TranscodeVideoCodec.H264)
                    args.AddRange(["-qp_b", qp]);
                if (explicitMain10)
                    args.AddRange(["-pix_fmt", "p010le", "-profile:v", "main10"]);
                break;
            default:
                AddCpuScale(args, height);
                args.Add("-c:v");
                args.Add(SoftwareEncoder(codec));
                args.Add("-crf");
                args.Add(explicitValue ?? Number(QualityLevels.SoftwareCrf(level, codec)));
                break;
        }
    }

    /// <summary>
    /// Whether the VAAPI chain uploads <c>p010</c> (10-bit surfaces) rather than <c>nv12</c>. True only for a
    /// deeper-than-8-bit source encoded to HEVC: no shipping VAAPI driver exposes an H.264 High 10 *encode*
    /// entrypoint, so uploading p010 for H.264 would turn today's working (if 8-bit) job into a hard
    /// "no usable encoding profile" failure. An unreadable or unrecognised source format keeps nv12 — the
    /// behaviour every input had before, which is the safe direction to be wrong in.
    /// </summary>
    internal static bool UsesTenBitVaapiUpload(TranscodeVideoCodec codec, string? sourcePixelFormat) =>
        codec == TranscodeVideoCodec.Hevc && SourceBitDepth(sourcePixelFormat) > 8;

    /// <summary>Whether this job would ask the VAAPI encoder for Main 10 — the only case whose capability the
    /// render-node check cannot answer, and so the only one that needs the pre-flight probe. A remux never
    /// touches the encoder, and every 8-bit or H.264 job stays on the nv12 path every driver supports.</summary>
    internal static bool NeedsVaapiTenBit(
        TranscodeJobRequest request,
        TranscodeHardware hardware,
        string? sourcePixelFormat) =>
        hardware == TranscodeHardware.Vaapi &&
        !request.CopyVideo &&
        UsesTenBitVaapiUpload(request.VideoCodec, sourcePixelFormat);

    private async Task<bool> ProbeVideoProgressSupportAsync()
    {
        // Older FFmpeg binaries reject the stats flags, so check the configured executable once.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(_settings.FfmpegPath)
            {
                ArgumentList = { "-hide_banner", "-h", "long" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };
        try
        {
            if (!process.Start())
            {
                return false;
            }

            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token));
            var help = await stdout;
            return process.ExitCode == 0 &&
                help.Contains("-stats_mux_pre_fmt", StringComparison.Ordinal) &&
                (help.Contains("-stats_mux_pre[", StringComparison.Ordinal) ||
                 help.Contains("-stats_mux_pre ", StringComparison.Ordinal));
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            _logger.LogDebug(exception, "Could not check whether FFmpeg reports per-video progress.");
        }

        return false;
    }

    /// <summary>
    /// Asks the host's own VAAPI encoder whether it can do HEVC Main 10, by encoding a few frames of
    /// generated video through the exact chain a real job would use and checking that ffmpeg exits cleanly.
    /// A driver self-report (<c>vainfo</c>) would be cheaper but less conclusive; this fails exactly when the
    /// job would have failed. Anything other than a clean exit — a Main-only encoder, a wedged device, an
    /// ffmpeg that will not start, a probe that outruns its timeout — reads as "no Main 10", which costs
    /// speed (the job runs in software) but never correctness.
    /// </summary>
    private bool ProbeVaapiTenBitSupport()
    {
        var device = _settings.VaapiDevice;
        try
        {
            var psi = new ProcessStartInfo(_settings.FfmpegPath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var arg in new[]
            {
                "-hide_banner", "-nostdin", "-loglevel", "error",
                "-vaapi_device", device,
                // 256x256 clears the minimum dimensions VAAPI HEVC encoders impose; three frames is enough
                // to get past encoder init, which is where a Main-only driver refuses.
                "-f", "lavfi", "-i", "color=black:s=256x256:r=25:d=0.12",
                "-vf", "format=p010,hwupload",
                "-c:v", "hevc_vaapi", "-profile:v", "main10",
                "-f", "null", "-",
            })
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            // Drain both pipes before waiting: a probe that fills one would otherwise block forever.
            var stderr = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit((int)CapabilityProbeTimeout.TotalMilliseconds))
            {
                TryKillProcess(process);
                _logger.LogWarning(
                    "The VAAPI Main 10 capability probe on {Device} did not finish within {Timeout}; " +
                    "treating the encoder as 8-bit only.", device, CapabilityProbeTimeout);
                return false;
            }

            var supported = process.ExitCode == 0;
            if (supported)
            {
                _logger.LogInformation("VAAPI on {Device} encodes HEVC Main 10; 10-bit sources keep their depth.", device);
            }
            else
            {
                var error = string.Join(" | ", stderr.Result
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .TakeLast(3));
                _logger.LogInformation(
                    "VAAPI on {Device} cannot encode HEVC Main 10 (ffmpeg exit {Code}); 10-bit sources will " +
                    "run in software. {Error}",
                    device, process.ExitCode, error);
            }

            return supported;
        }
        catch (Exception exception)
        {
            // Best-effort, exactly like the other host probes: never let this crash a job.
            _logger.LogWarning(exception, "The VAAPI Main 10 capability probe on {Device} failed; treating the encoder as 8-bit only.", device);
            return false;
        }
    }

    /// <summary>
    /// Bits per component of an ffmpeg pixel format name. The depth is the digit run right after the last
    /// <c>p</c> (the planar marker), with the endianness suffix stripped first: <c>yuv420p10le</c> → 10,
    /// <c>p010le</c> → 10, <c>yuv420p</c> → 8. Anything without that shape — <c>nv12</c>, <c>rgb24</c>,
    /// <c>yuyv422</c>, whose digits are a subsampling/packing code rather than a depth — reads as 8, so a
    /// format this does not model can only ever keep the pre-existing nv12 path, never mis-select p010.
    /// </summary>
    internal static int SourceBitDepth(string? pixelFormat)
    {
        if (pixelFormat is not { Length: > 0 } name)
        {
            return 8;
        }

        var trimmed = name.EndsWith("le", StringComparison.OrdinalIgnoreCase) ||
                      name.EndsWith("be", StringComparison.OrdinalIgnoreCase)
            ? name[..^2]
            : name;

        var planar = trimmed.LastIndexOf('p');
        if (planar < 0)
        {
            return 8;
        }

        var end = planar + 1;
        while (end < trimmed.Length && char.IsAsciiDigit(trimmed[end]))
        {
            end++;
        }

        return end > planar + 1 &&
               int.TryParse(trimmed[(planar + 1)..end], NumberStyles.Integer, CultureInfo.InvariantCulture, out var depth)
            ? depth
            : 8;
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Adds a CPU <c>scale=-2:H</c> downscale (aspect kept, width snapped to an even number) when a
    /// target height is set.</summary>
    private static void AddCpuScale(List<string> args, int? maxHeight)
    {
        if (maxHeight is { } height)
        {
            args.Add("-vf");
            args.Add($"scale=-2:{height.ToString(CultureInfo.InvariantCulture)}");
        }
    }

    /// <summary>Forces exactly one mapped track of a type to be the container default. Needs the explicit
    /// index list to translate the chosen absolute index into the output-relative position ffmpeg's
    /// <c>-disposition:&lt;kind&gt;:&lt;pos&gt;</c> expects; with no list (copy-all) or no chosen default the
    /// source dispositions are left untouched.</summary>
    private static void AddDefaultDisposition(List<string> args, string kind, IReadOnlyList<MappedStream> mapped, int? defaultIndex)
    {
        // The chosen default is an absolute index in the primary input. Only act when it is actually one of
        // the mapped tracks: without this guard a stray index (the endpoint rejects it, but this stays
        // correct in isolation) would clear every default of the type.
        if (defaultIndex is null || !mapped.Any(stream => stream is { Input: 0, Index: { } index } && index == defaultIndex.Value))
        {
            return;
        }

        for (var position = 0; position < mapped.Count; position++)
        {
            args.Add($"-disposition:{kind}:{position}");
            args.Add(mapped[position] is { Input: 0, Index: { } index } && index == defaultIndex.Value ? "default" : "0");
        }
    }

    /// <summary>
    /// Writes the requested language/title onto the output positions their streams landed in. A field the
    /// request left null is not emitted at all, so the source stream's own tag survives — an operator who
    /// renames one track must not silently freeze the rest.
    /// </summary>
    private static void AddMetadataOverrides(
        List<string> args,
        string kind,
        IReadOnlyList<MappedStream> mapped,
        IReadOnlyList<StreamMetadataOverride>? overrides)
    {
        if (overrides is null || overrides.Count == 0)
        {
            return;
        }

        for (var position = 0; position < mapped.Count; position++)
        {
            if (mapped[position].Index is not { } index)
            {
                continue;
            }

            var input = mapped[position].Input;
            // At most one override per stream: the endpoint rejects duplicates, so there is nothing to
            // choose between here and no instruction of the caller's is silently dropped.
            var match = overrides.FirstOrDefault(o => o.Input == input && o.StreamIndex == index);
            if (match is null)
            {
                continue;
            }

            if (match.Language is { Length: > 0 } language)
            {
                args.Add($"-metadata:s:{kind}:{position}");
                args.Add($"language={language}");
            }

            if (match.Title is { } title)
            {
                args.Add($"-metadata:s:{kind}:{position}");
                args.Add($"title={title}");
            }
        }
    }

    /// <summary>Resolves <see cref="TranscodeHardware.Auto"/> to VideoToolbox on a native macOS host, AMF on
    /// a native Windows host with the AMD AMF runtime, VAAPI when a Linux render device is present, otherwise
    /// software. An explicit hardware choice the host cannot satisfy falls back to software with a warning
    /// rather than failing the job.</summary>
    internal TranscodeHardware ResolveHardware(TranscodeHardware requested)
    {
        var effective = requested == TranscodeHardware.Auto ? _settings.DefaultHardware : requested;
        // Probe the host once: Detect touches the filesystem (/dev/dri enumeration + AMF runtime check), and
        // both auto-detection and the post-resolution fallback checks below need a consistent view of it.
        var probe = HardwareProbe.Detect(_settings);
        if (effective is TranscodeHardware.Auto)
        {
            // The .NET process only reports its real OS when running natively (the docker runtime is Linux),
            // which is exactly where the platform encoders are reachable: VideoToolbox on macOS, AMF on a
            // Windows host whose AMD driver ships the runtime.
            if (OperatingSystem.IsMacOS())
            {
                effective = TranscodeHardware.VideoToolbox;
            }
            else if (OperatingSystem.IsWindows() && probe.AmfAvailable)
            {
                effective = TranscodeHardware.Amf;
            }
            else
            {
                effective = probe.VaapiAvailable ? TranscodeHardware.Vaapi : TranscodeHardware.None;
            }
        }

        if (effective == TranscodeHardware.Vaapi && !probe.VaapiAvailable)
        {
            _logger.LogWarning("VAAPI requested but no render device is available; falling back to software.");
            return TranscodeHardware.None;
        }

        if (effective == TranscodeHardware.VideoToolbox && !OperatingSystem.IsMacOS())
        {
            _logger.LogWarning("VideoToolbox requested but the engine is not running natively on macOS; falling back to software.");
            return TranscodeHardware.None;
        }

        if (effective == TranscodeHardware.Amf && !probe.AmfAvailable)
        {
            _logger.LogWarning("AMF requested but the AMD AMF runtime is not available (native Windows + AMD driver required); falling back to software.");
            return TranscodeHardware.None;
        }

        return effective;
    }

    private static string VaapiEncoder(TranscodeVideoCodec codec) => codec switch
    {
        TranscodeVideoCodec.H264 => "h264_vaapi",
        TranscodeVideoCodec.Hevc => "hevc_vaapi",
        _ => throw new ArgumentOutOfRangeException(nameof(codec)),
    };

    private static string VideoToolboxEncoder(TranscodeVideoCodec codec) => codec switch
    {
        TranscodeVideoCodec.H264 => "h264_videotoolbox",
        TranscodeVideoCodec.Hevc => "hevc_videotoolbox",
        _ => throw new ArgumentOutOfRangeException(nameof(codec)),
    };

    private static string AmfEncoder(TranscodeVideoCodec codec) => codec switch
    {
        TranscodeVideoCodec.H264 => "h264_amf",
        TranscodeVideoCodec.Hevc => "hevc_amf",
        _ => throw new ArgumentOutOfRangeException(nameof(codec)),
    };

    private static string SoftwareEncoder(TranscodeVideoCodec codec) => codec switch
    {
        TranscodeVideoCodec.H264 => "libx264",
        TranscodeVideoCodec.Hevc => "libx265",
        _ => throw new ArgumentOutOfRangeException(nameof(codec)),
    };

    private static string EncoderName(TranscodeVideoCodec codec, TranscodeHardware hardware) => hardware switch
    {
        TranscodeHardware.Vaapi => VaapiEncoder(codec),
        TranscodeHardware.VideoToolbox => VideoToolboxEncoder(codec),
        TranscodeHardware.Amf => AmfEncoder(codec),
        _ => SoftwareEncoder(codec),
    };

    private static string HardwareLabel(TranscodeHardware hardware) => hardware switch
    {
        TranscodeHardware.Vaapi => "vaapi",
        TranscodeHardware.VideoToolbox => "videotoolbox",
        TranscodeHardware.Amf => "amf",
        _ => "software",
    };

    /// <summary>What the create-time ffprobe learns about the input: the duration progress percentages are
    /// computed from, and the primary video stream's pixel format, which decides the bit depth the VAAPI
    /// chain uploads at. Either field is null when ffprobe could not report it (an audio-only merge source
    /// has no <c>pix_fmt</c>); both callers degrade rather than fail.
    /// <para>
    /// The rest serves a Dolby Vision conversion: the video's frame rate as ffprobe's rational
    /// (<c>24000/1001</c>), its language and title tags, and the Dolby Vision configuration record — the same
    /// 24 bytes the container holds, which is what tells a dual-layer profile 7 from a single-layer 8.1.
    /// </para></summary>
    internal readonly record struct SourceProbe(
        double? DurationSeconds,
        string? VideoPixelFormat,
        string? VideoFrameRate = null,
        string? VideoLanguage = null,
        string? VideoTitle = null,
        DolbyVisionRecord? DolbyVision = null,
        bool HasVideoStream = false,
        bool? VideoDefault = null,
        bool? VideoForced = null)
    {
        /// <summary>Whether ffprobe answered at all. A probe that timed out or could not read the file
        /// reports nothing, and a check that cannot be made must not fail a job; a probe that answered and
        /// found no video is a different thing, and says so.</summary>
        public bool Probed => DurationSeconds is not null || HasVideoStream;
    }

    /// <summary>A stream's Dolby Vision configuration record as ffprobe reports it: profile, level, the
    /// layer flags and the base-layer compatibility id (1 is the HDR10 of profile 8.1; 6 the HDR10 a UHD
    /// Blu-ray carries under profile 7).</summary>
    internal readonly record struct DolbyVisionRecord(
        int Profile,
        int Level,
        int CompatibilityId,
        bool RpuPresent,
        bool ElPresent,
        bool BlPresent);

    private async Task<SourceProbe> ProbeSourceAsync(string inputPath, CancellationToken cancellationToken, int? videoStreamIndex = null)
    {
        // Bound the probe so a FIFO/special file or a blocked read can't hang CreateAsync forever.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ProbeTimeout);
        var probeToken = timeoutCts.Token;
        try
        {
            var psi = new ProcessStartInfo(_settings.FfprobePath)
            {
                RedirectStandardOutput = true,
                // stderr is silenced by -v quiet and never read; leaving it un-redirected avoids a full
                // stderr pipe deadlocking ffprobe.
                RedirectStandardError = false,
                UseShellExecute = false,
            };
            foreach (var arg in new[]
            {
                "-v", "quiet",
                // Probe the explicitly selected video, or the legacy first video; -select_streams does not
                // touch the format section, so the duration still comes back. Beside pix_fmt, the frame rate,
                // the language/title tags and the Dolby Vision record serve a conversion, which rebuilds the
                // video track from an elementary stream that carries none of them.
                "-select_streams", videoStreamIndex?.ToString(CultureInfo.InvariantCulture) ?? "v:0",
                "-show_entries",
                "format=duration:stream=codec_type,pix_fmt,r_frame_rate:stream_tags=language,title:stream_disposition=default,forced:" +
                "stream_side_data=dv_profile,dv_level,rpu_present_flag,el_present_flag,bl_present_flag,dv_bl_signal_compatibility_id",
                // Keys are kept (no nokey=1): the entries live in different sections, so the output is parsed
                // by name rather than by line order. Tags arrive as TAG:language=...; side data keys as they are.
                "-of", "default=noprint_wrappers=1",
                inputPath,
            })
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return default;
            }

            try
            {
                var stdout = await process.StandardOutput.ReadToEndAsync(probeToken);
                await process.WaitForExitAsync(probeToken);
                return ParseSourceProbe(stdout);
            }
            catch (OperationCanceledException)
            {
                // Don't leave ffprobe running when the create request is cancelled or the probe times out.
                TryKillProcess(process);
                throw;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Our own timeout fired (not a client cancel) — fall back to byte-only progress rather than
            // hanging or failing the create.
            _logger.LogWarning("Probing {Input} timed out after {Timeout}; progress will be byte-only.", inputPath, ProbeTimeout);
            return default;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Could not probe {Input}; progress will be byte-only.", inputPath);
            return default;
        }
    }

    /// <summary>Reads ffprobe's <c>key=value</c> lines. A key ffprobe did not emit stays null — an
    /// audio-only input reports no <c>pix_fmt</c>, and a stream-less file reports no <c>duration</c>. The
    /// Dolby Vision record exists only when a <c>dv_profile</c> was printed; its other fields default to
    /// zero and false, which is what an absent flag means.</summary>
    internal static SourceProbe ParseSourceProbe(string stdout)
    {
        double? duration = null;
        string? pixelFormat = null;
        string? frameRate = null;
        string? language = null;
        string? title = null;
        int? dvProfile = null;
        var dvLevel = 0;
        var dvCompatibility = 0;
        var rpu = false;
        var el = false;
        var bl = false;
        var hasVideo = false;
        bool? videoDefault = null;
        bool? videoForced = null;
        foreach (var line in stdout.Split('\n'))
        {
            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            switch (key)
            {
                case "duration" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds):
                    duration = seconds;
                    break;
                case "DISPOSITION:default": videoDefault = value == "1"; break;
                case "DISPOSITION:forced": videoForced = value == "1"; break;
                case "pix_fmt" when value.Length > 0 && value != "unknown":
                    pixelFormat = value;
                    break;
                // Printed only when v:0 exists: -select_streams v:0 leaves an audio-only file with no stream
                // section at all, which is how "no video" is told from "could not read".
                case "codec_type":
                    hasVideo = value == "video";
                    break;
                // 0/0 is ffprobe's "unknown" rational, and no use as a default duration.
                case "r_frame_rate" when value.Length > 0 && value != "0/0":
                    frameRate = value;
                    break;
                case "TAG:language" when value.Length > 0 && !value.Equals("und", StringComparison.OrdinalIgnoreCase):
                    language = value;
                    break;
                case "TAG:title" when value.Length > 0:
                    title = value;
                    break;
                case "dv_profile" when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var profile):
                    dvProfile = profile;
                    break;
                case "dv_level" when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var level):
                    dvLevel = level;
                    break;
                case "dv_bl_signal_compatibility_id" when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var compatibility):
                    dvCompatibility = compatibility;
                    break;
                case "rpu_present_flag":
                    rpu = value == "1";
                    break;
                case "el_present_flag":
                    el = value == "1";
                    break;
                case "bl_present_flag":
                    bl = value == "1";
                    break;
            }
        }

        return new SourceProbe(
            duration,
            pixelFormat,
            frameRate,
            language,
            title,
            dvProfile is { } dv ? new DolbyVisionRecord(dv, dvLevel, dvCompatibility, rpu, el, bl) : null,
            hasVideo, videoDefault, videoForced);
    }

    /// <summary>
    /// Lists the input's streams for an extraction's create-time check. A second ffprobe rather than an
    /// extension of <see cref="ProbeSourceAsync"/>: that one asks about <c>v:0</c> only and every composed
    /// job depends on its exact shape, while this runs on the rare extraction path where one more probe
    /// costs nothing. Returns an empty list when the input cannot be read, which the caller reads as "cannot
    /// check" rather than "no streams" — degrading like every other probe here, never failing the create.
    /// </summary>
    private async Task<IReadOnlyList<ProbedStream>> ProbeStreamsAsync(string inputPath, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ProbeTimeout);
        var probeToken = timeoutCts.Token;
        try
        {
            var psi = new ProcessStartInfo(_settings.FfprobePath)
            {
                RedirectStandardOutput = true,
                // As in ProbeSourceAsync: -v quiet silences stderr and nothing reads it, so leaving it
                // un-redirected avoids a full pipe deadlocking ffprobe.
                RedirectStandardError = false,
                UseShellExecute = false,
            };
            foreach (var arg in new[]
            {
                "-v", "quiet",
                "-show_entries", "stream=index,codec_type,codec_name:stream_disposition=attached_pic",
                // JSON rather than the flat key=value form the duration probe uses: with several streams the
                // flat output gives no reliable boundary between them.
                "-of", "json",
                inputPath,
            })
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return [];
            }

            try
            {
                var stdout = await process.StandardOutput.ReadToEndAsync(probeToken);
                await process.WaitForExitAsync(probeToken);
                return ParseProbedStreams(stdout);
            }
            catch (OperationCanceledException)
            {
                TryKillProcess(process);
                throw;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Listing the streams of {Input} timed out after {Timeout}; the extraction's stream selection goes unchecked.",
                inputPath, ProbeTimeout);
            return [];
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception, "Could not list the streams of {Input}; the extraction's stream selection goes unchecked.", inputPath);
            return [];
        }
    }

    /// <summary>Reads ffprobe's JSON stream list. A malformed document or an entry without an index yields
    /// nothing for that entry rather than throwing — this feeds a validation check, and failing to parse must
    /// not be worse than not having probed at all.</summary>
    internal static IReadOnlyList<ProbedStream> ParseProbedStreams(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("streams", out var streams) ||
                streams.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<ProbedStream>(streams.GetArrayLength());
            foreach (var stream in streams.EnumerateArray())
            {
                if (stream.ValueKind != JsonValueKind.Object ||
                    !stream.TryGetProperty("index", out var index) ||
                    index.ValueKind != JsonValueKind.Number)
                {
                    continue;
                }

                var attachedPicture = stream.TryGetProperty("disposition", out var disposition) && disposition.ValueKind == JsonValueKind.Object &&
                    disposition.TryGetProperty("attached_pic", out var attached) && attached.ValueKind == JsonValueKind.Number && attached.GetInt32() != 0;
                result.Add(new ProbedStream(index.GetInt32(), Text(stream, "codec_type"), Text(stream, "codec_name"), attachedPicture));
            }

            return result;
        }
        catch (JsonException)
        {
            return [];
        }

        static string Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : string.Empty;
    }

    private static long? TryFileLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void TryKill(TranscodeJob job) => TryKillProcess(job.Process);

    private static void TryKillProcess(Process? process)
    {
        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or ObjectDisposedException or Win32Exception)
        {
            // Process already gone or disposed, or the kill raced the OS teardown (notably Windows/AMF,
            // which surfaces as a Win32Exception) — either way there is nothing left to kill.
        }
    }

    private void TryDeleteOutput(string outputPath)
    {
        try
        {
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Could not delete output {Output}.", outputPath);
        }
    }

    public void Dispose()
    {
        // The same instance is registered three ways (FfmpegTranscodeEngine, ITranscodeEngine, and the hosted
        // service), so the DI container can dispose it more than once. Take the CTS atomically so Dispose is
        // idempotent — a second pass must not Cancel/Dispose an already-disposed source.
        if (Interlocked.Exchange(ref _cts, null) is { } cts)
        {
            cts.Cancel();
            cts.Dispose();
        }

        foreach (var job in _jobs.Values)
        {
            job.Process?.Dispose();
        }
    }

    /// <summary>Keeps the last few stderr lines so a failure can be logged with ffmpeg's own message.</summary>
    internal sealed class StderrTail
    {
        private const int MaxLines = 20;
        private readonly Queue<string> _lines = new();

        public void Append(string? line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return;
            }

            lock (_lines)
            {
                _lines.Enqueue(line);
                while (_lines.Count > MaxLines)
                {
                    _lines.Dequeue();
                }
            }
        }

        public string Text
        {
            get
            {
                lock (_lines)
                {
                    return string.Join(" | ", _lines);
                }
            }
        }
    }
}
