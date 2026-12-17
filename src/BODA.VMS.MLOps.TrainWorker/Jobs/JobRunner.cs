using System.Globalization;
using BODA.VMS.MLOps.Contracts.Training;
using BODA.VMS.MLOps.Contracts.Workers;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Training;
using BODA.VMS.MLOps.TrainWorker.Agent;
using BODA.VMS.MLOps.TrainWorker.Environment;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VMS.Core.Services;

namespace BODA.VMS.MLOps.TrainWorker.Jobs;

/// <summary>
/// JobRunner (Phase 3 §5): Preparing(데이터셋·사전학습·스크립트·출력 폴더·디스크) → Running(TrainingProcessHost, 1/s 코얼레싱 보고)
/// → Exporting/Uploading(best.onnx 검증·아티팩트 업로드 재시도 3회) → finish(재현성 레코드).
/// 실패·취소로 끝낼 때도 train.log 는 올린다 (<see cref="EndWithLogAsync"/>).
/// CUDA OOM 은 batch_size 반감으로 1회 재실행, 취소는 하트비트 응답 또는 progress 응답으로 전달된다.
/// 같은 PC 의 VMS 가 검사를 시작하면 학습 프로세스를 끝내고 작업을 대기열로 돌려보낸다 (개발 문서 §5.6) —
/// GPU 를 쓰는 것은 학습 프로세스뿐이라, 준비(데이터셋 받기)와 업로드는 멈추지 않는다. 업로드 중에 멈추면 다 끝난 학습을 버린다.
/// </summary>
public sealed class JobRunner(
    ServerClient server, DatasetCache datasets, PretrainedCache pretrained, ScriptStore scripts, TrainingProcessHost host,
    IInspectionSignal inspection, PythonEnvironment python, IOptions<WorkerOptions> options, ILogger<JobRunner> logger)
{
    private readonly WorkerOptions _o = options.Value;

    public async Task RunAsync(JobAssignment a, WorkerCapabilities caps, string pythonExe, CancellationTokenSource cancelJob, CancellationToken shutdown)
    {
        var job = a.Job;
        var jobDir = Path.Combine(_o.JobsDir, job.Id.ToString("N"));
        var outputDir = Path.Combine(jobDir, "output");
        Directory.CreateDirectory(outputDir);
        var localLog = Path.Combine(jobDir, "train.log");
        await using var logWriter = new StreamWriter(localLog, append: true) { AutoFlush = true };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancelJob.Token, shutdown);
        var ct = linked.Token;
        var reporter = new ProgressReporter(server, job.Id, logger, cancelJob);

        string? datasetDir = null, scriptPath = null, pretrainedDir = null;
        var hyperparams = new Dictionary<string, string>(job.Hyperparams, StringComparer.Ordinal);

        try
        {
            await server.AckAsync(job.Id, ct);
            await logWriter.WriteLineAsync($"[worker] job {job.Id} ack · script {a.ScriptName} · dataset {a.DatasetManifestHash[..12]}");

            // ── Preparing ──
            if (!HyperparamWhitelist.ValidateNormalized(job.Script, hyperparams, out var hpErrors))
                throw new PrepareException("하이퍼파라미터 화이트리스트 위반: " + string.Join("; ", hpErrors));

            var free = _o.DiskFreeGB() * 1e9;
            if (free < a.DatasetSizeBytes * 3L)
                throw new PrepareException($"디스크 여유 부족: {free / 1e9:0.0}GB < 데이터셋 ×3 ({a.DatasetSizeBytes * 3 / 1e9:0.0}GB)");

            await NoteAsync(reporter, logWriter, JobLogLevel.Info, "데이터셋 준비 중", ct);
            datasetDir = await datasets.EnsureAsync(a, ct);
            pretrainedDir = await pretrained.EnsureAsync(a.PretrainedFiles, ct);
            scriptPath = await scripts.EnsureAsync(a.ScriptName, a.ScriptSha256, a.ScriptUrl, ct);

            // 스크립트마다 도는 venv 가 다르다 — OCR(paddle)은 첫 작업 때 venv-ocr 와 PaddleOCR 소스를 준비한다.
            // 실패하면 이 작업만 PrepareError 로 끝나고 워커는 다른 학습을 계속 받는다.
            var runPython = pythonExe;
            var packages = caps.Packages;
            Dictionary<string, string>? scriptEnv = null;
            if (job.Script.PythonEnv() == PythonEnv.Paddle)
            {
                try
                {
                    var ocr = await python.EnsureOcrAsync(text => NoteAsync(reporter, logWriter, JobLogLevel.Info, text, ct), ct);
                    runPython = ocr.PythonExe;
                    packages = ocr.Packages;
                    scriptEnv = new Dictionary<string, string> { ["PADDLEOCR_REPO_DIR"] = ocr.RepoDir };
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new PrepareException("OCR 학습 환경 준비 실패: " + ex.Message, ex);
                }
            }
            await NoteAsync(reporter, logWriter, JobLogLevel.Info, $"준비 완료 · dataset={datasetDir} · script={Path.GetFileName(scriptPath)}", ct);
            await reporter.FlushAsync(null, ct);

            // ── Running (OOM 시 batch 반감 1회) ──
            ProcessRunResult result;
            int localAttempt = 0;
            while (true)
            {
                // 준비하는 동안 검사가 시작됐을 수 있다. 띄운 뒤 감시에 걸리는 것보다 띄우지 않는 편이 GPU 를 덜 쓴다.
                if (inspection.IsActive())
                    throw new YieldException("학습을 시작하려는데 이 PC 에서 검사가 돌고 있어 대기열로 되돌렸습니다.");
                result = await RunOnceAsync(a, hyperparams, runPython, scriptPath, datasetDir, pretrainedDir, outputDir, scriptEnv, reporter, logWriter, ct);
                // 배치를 비워 둔 작업도 반으로 줄인다 — 스크립트가 쓴 값은 화이트리스트 기본값이다(argparse 와 같다는 것을 시험이 지킨다)
                var bs = hyperparams.TryGetValue("batch_size", out var given) ? given : HyperparamWhitelist.Find(job.Script, "batch_size")?.Default;
                if (result.OomDetected && !result.Cancelled && !result.Succeeded && localAttempt == 0
                    && int.TryParse(bs, out var b) && b > 1)
                {
                    localAttempt++;
                    hyperparams["batch_size"] = (b / 2).ToString(CultureInfo.InvariantCulture);
                    await NoteAsync(reporter, logWriter, JobLogLevel.Warn, $"CUDA OOM 감지 → batch_size {b} → {b / 2} 로 1회 재시도", ct);
                    continue;
                }
                break;
            }

            if (result.Cancelled || cancelJob.IsCancellationRequested)
            {
                await EndWithLogAsync(job.Id, TrainingJobState.Cancelled, "취소됨", null, logWriter, localLog, shutdown);
                return;
            }
            if (!result.Succeeded || !result.SawDone)
            {
                var kind = result.Stalled ? FailureKinds.Stalled : result.TimedOut ? FailureKinds.Timeout : result.OomDetected ? FailureKinds.Oom : FailureKinds.ScriptError;
                await EndWithLogAsync(job.Id, TrainingJobState.Failed, result.Error ?? "학습 실패", kind, logWriter, localLog, shutdown);
                return;
            }

            // ── Exporting / Uploading ──
            var onnx = ResolveOnnx(result.OnnxPath, outputDir)
                       ?? throw new UploadException("best.onnx 를 찾을 수 없습니다 ([ONNX] 경로·output/best.onnx 모두 없음)");
            await reporter.FlushAsync(TrainingJobState.Exporting, ct);

            await logWriter.FlushAsync(ct); // 업로드 전에 지금까지의 로그를 파일에 확정
            var files = CollectArtifacts(onnx, outputDir, localLog);
            var artifacts = await UploadWithRetryAsync(job.Id, files, ct);
            foreach (var w in artifacts.Warnings) logger.LogWarning("아티팩트 경고: {W}", w);

            var repro = new ReproducibilityRecord(a.DatasetManifestHash, a.ScriptSha256, packages, job.Seed,
                _o.Name, caps.GpuName, caps.PythonVersion, hyperparams);
            await FinishAsync(job.Id, TrainingJobState.Succeeded, null, null, repro, shutdown);
            logger.LogInformation("작업 {Job} 완료 → ModelVersion {V}", job.Id, artifacts.ModelVersionId);
        }
        catch (OperationCanceledException) when (cancelJob.IsCancellationRequested && !shutdown.IsCancellationRequested)
        {
            await EndWithLogAsync(job.Id, TrainingJobState.Cancelled, "취소됨", null, logWriter, localLog, shutdown);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            logger.LogWarning("워커 종료로 작업 {Job} 중단 — 서버가 하트비트 소실로 재큐한다", job.Id);
        }
        catch (YieldException ex) when (!shutdown.IsCancellationRequested)
        {
            logger.LogWarning("작업 {Job}: {Reason}", job.Id, ex.Message);
            // 되돌린 뒤에는 이 작업이 이 워커 것이 아니라 progress 가 거부된다 — 로그는 먼저 보낸다
            await NoteAsync(reporter, logWriter, JobLogLevel.Warn, ex.Message, CancellationToken.None);
            await reporter.FlushAsync(null, CancellationToken.None);
            await YieldAsync(job.Id, ex.Message, shutdown);
        }
        catch (PrepareException ex)
        {
            logger.LogError(ex, "준비 실패");
            await EndWithLogAsync(job.Id, TrainingJobState.Failed, ex.Message, FailureKinds.PrepareError, logWriter, localLog, shutdown);
        }
        catch (UploadException ex)
        {
            logger.LogError(ex, "업로드 실패");
            await EndWithLogAsync(job.Id, TrainingJobState.Failed, ex.Message, FailureKinds.UploadError, logWriter, localLog, shutdown);
        }
        catch (ServerApiException ex) when (ex.IsClientError)
        {
            logger.LogError(ex, "서버 거부");
            await EndWithLogAsync(job.Id, TrainingJobState.Failed, ex.Message, FailureKinds.UploadError, logWriter, localLog, shutdown);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "작업 실행 오류");
            await EndWithLogAsync(job.Id, TrainingJobState.Failed, ex.Message, FailureKinds.PrepareError, logWriter, localLog, shutdown);
        }
        finally
        {
            CleanupOldJobs();
        }
    }

    private async Task<ProcessRunResult> RunOnceAsync(JobAssignment a, Dictionary<string, string> hyperparams, string pythonExe, string scriptPath,
        string datasetDir, string? pretrainedDir, string outputDir, IReadOnlyDictionary<string, string>? scriptEnv,
        ProgressReporter reporter, StreamWriter logWriter, CancellationToken ct)
    {
        var job = a.Job;
        var args = TrainingArgumentList.Build(new TrainingArgumentList.Request(
            job.Script, scriptPath, datasetDir, outputDir, pretrainedDir ?? job.Backbone, job.Seed, hyperparams,
            ExportOnnx: true, Device: null));

        var env = new Dictionary<string, string>
        {
            ["HF_HUB_OFFLINE"] = "1",
            ["TRANSFORMERS_OFFLINE"] = "1",
            ["CUDA_VISIBLE_DEVICES"] = _o.GpuIndex.ToString(CultureInfo.InvariantCulture),
            ["OMP_NUM_THREADS"] = "4",
            ["VMS_JOB_ID"] = job.Id.ToString("N"),
        };
        if (scriptEnv is not null)
            foreach (var (k, v) in scriptEnv) env[k] = v;

        await reporter.FlushAsync(TrainingJobState.Running, ct);
        await logWriter.WriteLineAsync($"[worker] run: {pythonExe} {string.Join(' ', args)}");

        // 학습 프로세스가 도는 동안만 검사 신호를 본다. 켜지면 이 실행만 끊는다 — 사람의 취소(ct)와 갈라야
        // 끝난 뒤에 "취소됨" 이 아니라 "대기열로 되돌림" 으로 보고할 수 있다.
        using var yieldCts = new CancellationTokenSource();
        using var stopWatching = new CancellationTokenSource();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct, yieldCts.Token);
        var watcher = WatchInspectionAsync(yieldCts, stopWatching.Token);

        ProcessRunResult result;
        try
        {
            result = await host.RunAsync(
            new ProcessRunRequest(pythonExe, args, Path.GetDirectoryName(scriptPath)!, env,
                TimeSpan.FromMinutes(_o.MaxSilenceMinutes), TimeSpan.FromHours(_o.MaxDurationHours)),
            onProtocol: ev =>
            {
                reporter.Update(ev);
                return ev.Kind == TrainingOutputKind.Onnx ? reporter.FlushAsync(TrainingJobState.Exporting, ct) : reporter.MaybeFlushAsync(ct);
            },
            onLog: async (level, line) =>
            {
                await logWriter.WriteLineAsync(line);
                await reporter.LogAsync(level, line, ct);
            },
            cancel: run.Token);
        }
        finally
        {
            stopWatching.Cancel();
            await watcher;
        }

        await reporter.FlushAsync(null, CancellationToken.None);
        if (yieldCts.IsCancellationRequested && !ct.IsCancellationRequested)
            throw new YieldException($"이 PC 에서 검사가 시작되어 학습을 멈추고 대기열로 되돌렸습니다 (에폭 {result.Epoch}/{result.TotalEpochs}).");
        return result;
    }

    private async Task WatchInspectionAsync(CancellationTokenSource yieldCts, CancellationToken stop)
    {
        var period = TimeSpan.FromMilliseconds(Math.Max(100, _o.InspectionCheckMs));
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (inspection.IsActive())
                {
                    yieldCts.Cancel();   // TrainingProcessHost 가 200ms 안에 프로세스 트리를 끝낸다
                    return;
                }
                await Task.Delay(period, stop);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogWarning(ex, "검사 신호 확인 실패 — 이 실행 동안은 확인하지 않습니다"); }
    }

    private async Task YieldAsync(Guid jobId, string reason, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                await server.YieldAsync(jobId, new YieldJobRequest(reason), ct);
                return;
            }
            catch (ServerApiException ex) when (ex.IsClientError)
            {
                logger.LogWarning(ex, "yield 거부 — 서버가 이미 상태를 바꿨을 수 있음");
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 끝내 못 알리면 서버에는 이 워커에 배정된 채로 남는다. 다음 long-poll 이 같은 배정을 돌려주므로(재접속 멱등) 검사가 끝난 뒤 다시 돈다
                logger.LogWarning(ex, "yield 실패 (시도 {A}/5)", attempt);
                try { await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task<ArtifactsResponse> UploadWithRetryAsync(Guid jobId, IReadOnlyList<(string, string)> files, CancellationToken ct)
    {
        Exception? last = null;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try { return await server.UploadArtifactsAsync(jobId, files, ct); }
            catch (ServerApiException ex) when (ex.IsClientError) { throw new UploadException($"서버가 아티팩트를 거부: {ex.Error?.Code} {ex.Error?.Message}", ex); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = ex;
                logger.LogWarning(ex, "아티팩트 업로드 실패 (시도 {A}/3)", attempt);
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt) * 2), ct);
            }
        }
        throw new UploadException("아티팩트 업로드 3회 실패: " + last?.Message, last);
    }

    /// <summary>워커 안내 줄 — 화면(서버 로그)과 train.log 양쪽에 남긴다. train.log 가 서버 로그를 빠짐없이 품게 한다.</summary>
    private static async Task NoteAsync(ProgressReporter reporter, StreamWriter logWriter, JobLogLevel level, string text, CancellationToken ct)
    {
        await logWriter.WriteLineAsync($"[worker] {text}");
        await reporter.LogAsync(level, text, ct);
    }

    /// <summary>
    /// 실패·취소로 끝낼 때도 train.log 를 서버에 올린다 — 원인을 봐야 하는 건 대개 실패한 작업인데,
    /// 성공했을 때만 올리면 워커 PC 의 사본(JobRetentionHours 뒤 삭제)에만 남는다.
    /// 올리기는 한 번만 시도한다. 못 올려도 끝내기는 해야 하고, 서버는 자기 DB 의 로그 줄로 대신 보관한다.
    /// </summary>
    private async Task EndWithLogAsync(Guid jobId, TrainingJobState state, string? error, string? kind,
        StreamWriter logWriter, string localLog, CancellationToken shutdown)
    {
        try
        {
            await logWriter.WriteLineAsync($"[worker] {state}{(kind is null ? "" : $" ({kind})")}: {error}");
            await logWriter.FlushAsync(CancellationToken.None);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            await server.UploadArtifactsAsync(jobId, [("log", localLog)], timeout.Token);
        }
        catch (Exception ex) when (!shutdown.IsCancellationRequested)
        {
            logger.LogWarning(ex, "작업 {Job}: train.log 업로드 실패 — 서버가 자기 로그 줄로 대신 보관한다", jobId);
        }
        await FinishAsync(jobId, state, error, kind, null, shutdown);
    }

    private async Task FinishAsync(Guid jobId, TrainingJobState state, string? error, string? kind, ReproducibilityRecord? repro, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                await server.FinishAsync(jobId, new FinishJobRequest(state, error, kind, repro), ct);
                return;
            }
            catch (ServerApiException ex) when (ex.IsClientError)
            {
                logger.LogWarning(ex, "finish 거부 — 서버가 이미 상태를 바꿨을 수 있음");
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "finish 실패 (시도 {A}/5)", attempt);
                try { await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private static string? ResolveOnnx(string? reported, string outputDir)
    {
        if (!string.IsNullOrWhiteSpace(reported))
        {
            var p = Path.IsPathRooted(reported) ? reported : Path.Combine(outputDir, reported);
            if (File.Exists(p) && new FileInfo(p).Length > 0) return p;
        }
        var direct = Path.Combine(outputDir, "best.onnx");
        if (File.Exists(direct)) return direct;
        return Directory.Exists(outputDir)
            ? Directory.GetFiles(outputDir, "*.onnx", SearchOption.AllDirectories).OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc).FirstOrDefault()
            : null;
    }

    private static List<(string Field, string Path)> CollectArtifacts(string onnx, string outputDir, string localLog)
    {
        var list = new List<(string, string)> { ("onnx", onnx) };
        string? Find(params string[] names) => names.Select(n => Directory.GetFiles(outputDir, n, SearchOption.AllDirectories).FirstOrDefault()).FirstOrDefault(f => f is not null);
        if (Find("metrics.json") is { } m) list.Add(("metrics", m));
        if (Find("curves.png", "results.png", "training_curve.png") is { } c) list.Add(("curve", c));
        if (Find("vms_train_info.json") is { } t) list.Add(("train_info", t));
        if (File.Exists(localLog)) list.Add(("log", localLog));
        return list;
    }

    /// <summary>작업 폴더는 디버그용으로 보존 후 JobRetentionHours 뒤 정리</summary>
    private void CleanupOldJobs()
    {
        try
        {
            var cut = DateTime.UtcNow.AddHours(-_o.JobRetentionHours);
            foreach (var d in Directory.GetDirectories(_o.JobsDir))
                if (Directory.GetLastWriteTimeUtc(d) < cut) Directory.Delete(d, true);
        }
        catch (Exception ex) { logger.LogDebug(ex, "작업 폴더 정리 실패"); }
    }

    public sealed class PrepareException(string message, Exception? inner = null) : Exception(message, inner);
    public sealed class UploadException(string message, Exception? inner = null) : Exception(message, inner);
    /// <summary>검사에 GPU 를 내주고 작업을 돌려보낸다 — 실패가 아니다</summary>
    public sealed class YieldException(string message) : Exception(message);
}

/// <summary>
/// 진행률·로그를 1초 단위로 코얼레싱해 서버에 보고한다. 서버가 취소를 알리면 cancelJob 을 발동한다.
/// stdout·stderr 리더가 동시에 로그를 넣으므로, 보고 자체는 <see cref="_sending"/> 로 한 번에 하나만 나가게 한다.
/// (동시에 두 번 나가면 서버가 같은 LogSeq 를 두 번 쓰려다 실패한다.)
/// </summary>
public sealed class ProgressReporter(ServerClient server, Guid jobId, ILogger logger, CancellationTokenSource cancelJob)
{
    private readonly object _lock = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly List<LogChunkDto> _pending = new();
    private DateTime _lastFlush = DateTime.MinValue;
    private double _progress;
    private int _epoch, _total;
    private double? _loss, _metric;
    private bool _dirty;

    public void Update(TrainingLineEvent ev)
    {
        lock (_lock)
        {
            _progress = ev.Progress; _epoch = ev.CurrentEpoch; _total = ev.TotalEpochs;
            if (ev.Kind == TrainingOutputKind.Loss) _loss = ev.Loss;
            if (ev.Kind == TrainingOutputKind.Accuracy) _metric = ev.Metric;
            _dirty = true;
        }
    }

    public Task LogAsync(JobLogLevel level, string text, CancellationToken ct)
    {
        lock (_lock)
        {
            _pending.Add(new LogChunkDto(level, text, DateTime.UtcNow));
            _dirty = true;
        }
        return MaybeFlushAsync(ct);
    }

    public Task MaybeFlushAsync(CancellationToken ct) =>
        (DateTime.UtcNow - _lastFlush) >= TimeSpan.FromSeconds(1) ? FlushAsync(null, ct) : Task.CompletedTask;

    public async Task FlushAsync(TrainingJobState? state, CancellationToken ct)
    {
        // 보고는 한 번에 하나만. 이미 나가는 중이면 이번 호출은 접고, 쌓인 내용은 다음 보고에 실린다.
        if (!await _sending.WaitAsync(state is null ? 0 : Timeout.Infinite, CancellationToken.None)) return;
        try
        {
            ProgressReport report;
            lock (_lock)
            {
                if (!_dirty && state is null) return;
                var chunks = _pending.Count == 0 ? null : _pending.ToList();
                _pending.Clear();
                _dirty = false;
                _lastFlush = DateTime.UtcNow;
                report = new ProgressReport(state, _progress, _epoch, _total, _loss, _metric, chunks);
            }
            try
            {
                if (await server.ProgressAsync(jobId, report, ct) && !cancelJob.IsCancellationRequested)
                {
                    logger.LogWarning("서버 취소 요청 수신 — 작업 {Job}", jobId);
                    cancelJob.Cancel();
                }
            }
            catch (ServerApiException ex) when (ex.IsClientError)
            {
                // 서버가 작업을 재큐/취소했으면(409/403) 로컬 실행을 중단한다
                logger.LogWarning(ex, "progress 거부 → 작업 중단");
                cancelJob.Cancel();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "progress 보고 실패 (다음 주기에 재시도)");
                lock (_lock) { _dirty = true; if (report.LogChunks is not null) _pending.InsertRange(0, report.LogChunks); }
            }
        }
        finally
        {
            _sending.Release();
        }
    }
}
