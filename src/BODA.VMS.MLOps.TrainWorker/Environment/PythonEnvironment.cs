using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Contracts.Workers;
using BODA.VMS.MLOps.Core.Hashing;
using BODA.VMS.MLOps.TrainWorker.Agent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BODA.VMS.MLOps.TrainWorker.Environment;

/// <summary>
/// 파이썬 venv 부트스트랩 + 자기진단 (Phase 3 §6).
/// 첫 시작: py -3.12 탐색 → venv 생성 → 허용 목록 패키지 설치(온라인 pip 또는 오프라인 wheel 번들) → worker_diag.py 실행.
/// </summary>
public sealed class PythonEnvironment(IOptions<WorkerOptions> options, ILogger<PythonEnvironment> logger)
{
    private readonly WorkerOptions _o = options.Value;

    public string PythonExe => !string.IsNullOrWhiteSpace(_o.PythonExe) ? _o.PythonExe! : Path.Combine(_o.VenvDir, "Scripts", "python.exe");
    public static string DiagScript => Path.Combine(WorkerOptions.BundledScriptsDir, "worker_diag.py");
    public static string RequirementsFile => Path.Combine(WorkerOptions.BundledScriptsDir, "requirements-allowlist.txt");
    public static string OcrRequirementsFile => Path.Combine(WorkerOptions.BundledScriptsDir, "requirements-ocr.txt");
    public static string PaddleOcrVersionFile => Path.Combine(WorkerOptions.BundledScriptsDir, "paddleocr-version.txt");

    private readonly SemaphoreSlim _ocrLock = new(1, 1);
    private OcrEnvironment? _ocr;

    /// <summary>실행 가능한 파이썬 경로를 보장한다 (없으면 venv 부트스트랩)</summary>
    public async Task<string> EnsureAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_o.PythonExe))
        {
            if (!File.Exists(_o.PythonExe)) throw new FileNotFoundException("Worker:PythonExe 가 없습니다.", _o.PythonExe);
            return _o.PythonExe;
        }
        return await EnsureVenvAsync(_o.VenvDir, RequirementsFile, refreshFailureIsFatal: false, onInstall: null, ct);
    }

    /// <summary>
    /// venv 하나를 보장한다 — 없거나 반쪽이면 만들고, requirements 가 바뀌었으면 다시 맞춘다. 반환은 그 venv 의 python.exe.
    /// <paramref name="refreshFailureIsFatal"/>: 갱신 실패를 올릴지. torch venv 는 옛 패키지로도 다른 학습이 도니 삼키고,
    /// OCR venv 는 paddle 짝이 어긋난 채로 돌면 몇십 분 학습 뒤 변환에서 죽으므로 올린다.
    /// </summary>
    private async Task<string> EnsureVenvAsync(string venvDir, string requirementsFile, bool refreshFailureIsFatal,
        Func<string, Task>? onInstall, CancellationToken ct)
    {
        var python = Path.Combine(venvDir, "Scripts", "python.exe");
        // 완료 마커가 있어야 "만들어진 venv" 다. pip 도중 실패한 venv 를 완성품으로 믿으면 다음 재시도가 진단(torch import 실패)으로
        // 넘어가 Disabled 에 갇힌다 (2026-09-10 MSI 실증: 3.14 로 만든 venv 에 torch 설치 실패 → 반쪽 venv 잔류).
        var marker = Path.Combine(venvDir, ".complete");
        if (File.Exists(python) && File.Exists(marker))
        {
            // 허용 목록(requirements)이 venv 를 만든 뒤 바뀌었으면 기존 venv 에 다시 설치해 맞춘다. 마커에 해시가 없는
            // 예전 venv 도 한 번은 맞춘다. 종전에는 venv 를 처음 한 번만 만들어, 새 MSI 로 허용 목록이 바뀌어도
            // (예: anomalib 짝 패키지 pandas<3 · matplotlib<3.10) 기존 워커는 옛 패키지로 학습하다 실패했다 (2026-10-14).
            var reqHash = File.Exists(requirementsFile) ? Sha256Util.HashFile(requirementsFile) : null;
            if (reqHash != null && NeedsRequirementsRefresh(await File.ReadAllTextAsync(marker, ct), reqHash))
            {
                logger.LogInformation("허용 목록이 바뀌어 venv 패키지를 다시 맞춥니다: {Dir}", venvDir);
                try
                {
                    if (onInstall is not null) await onInstall($"패키지 목록이 바뀌어 {Path.GetFileName(venvDir)} 를 다시 맞춥니다");
                    await InstallRequirementsAsync(python, requirementsFile, ct);
                    var basePy = (await File.ReadAllLinesAsync(marker, ct)).FirstOrDefault() ?? "";
                    await File.WriteAllTextAsync(marker, MarkerText(basePy, reqHash), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !refreshFailureIsFatal)
                {
                    // 갱신 실패는 venv 를 버리지 않는다 — 옛 패키지로도 다른 학습은 돈다. 다음 시작 때 다시 시도한다.
                    logger.LogWarning(ex, "venv 패키지 갱신 실패 — 기존 venv 로 계속합니다 (다음 시작 때 재시도)");
                }
            }
            return python;
        }
        if (Directory.Exists(venvDir))
        {
            logger.LogWarning("완료되지 않은 venv 를 지우고 다시 만듭니다: {Dir}", venvDir);
            Directory.Delete(venvDir, recursive: true);
        }

        logger.LogInformation("venv 부트스트랩 시작: {Dir}", venvDir);
        if (onInstall is not null) await onInstall($"{Path.GetFileName(venvDir)} 를 처음 만듭니다 — 패키지 설치에 몇 분 걸립니다");
        var basePython = await FindBasePythonAsync(ct) ?? throw new InvalidOperationException(
            $"기반 파이썬 {_o.BasePythonVersion}(또는 3.11)을 찾을 수 없습니다. 서비스 계정은 사용자 전용 설치(HKCU)와 사용자 PATH 를 보지 못합니다 — " +
            "Python 3.12 를 \"모든 사용자용\" 으로 설치하거나 configure --python <python.exe> 로 지정하세요.");
        await RunAsync(basePython, ["-m", "venv", venvDir], null, ct, throwOnError: true);

        string? hash = null;
        if (File.Exists(requirementsFile))
        {
            await InstallRequirementsAsync(python, requirementsFile, ct);
            hash = Sha256Util.HashFile(requirementsFile);
        }
        else
        {
            logger.LogWarning("{File} 이 없어 패키지 설치를 건너뜁니다: {Path}", Path.GetFileName(requirementsFile), requirementsFile);
        }
        await File.WriteAllTextAsync(marker, MarkerText(basePython, hash), ct);
        return python;
    }

    /// <summary>허용 목록 검사 후 venv 에 requirements 설치 (온라인 pip 또는 오프라인 wheel 번들).</summary>
    private async Task InstallRequirementsAsync(string python, string requirementsFile, CancellationToken ct)
    {
        var disallowed = PackageAllowlist.FindDisallowed(await File.ReadAllLinesAsync(requirementsFile, ct));
        if (disallowed.Count > 0)
            throw new InvalidOperationException("허용 목록 밖 패키지가 requirements 에 있습니다: " + string.Join(", ", disallowed));

        var pip = new List<string> { "-m", "pip", "install", "--disable-pip-version-check" };
        if (!string.IsNullOrWhiteSpace(_o.WheelBundleDir))
            pip.AddRange(["--no-index", "--find-links", _o.WheelBundleDir]);
        pip.AddRange(["-r", requirementsFile]);
        try
        {
            await RunAsync(python, pip, null, ct, throwOnError: true);
        }
        catch (InvalidOperationException ex)
        {
            // pip 의 끝줄만으로는 "왜" 가 안 보인다 — 폐쇄망 PC 에 온라인용 MSI 만 깐 경우가 대표적이다.
            throw new InvalidOperationException(ex.Message + " — " + PipFailureHint(_o.WheelBundleDir), ex);
        }
    }

    /// <summary>
    /// 패키지 설치(pip)가 실패했을 때 로그에 덧붙이는 다음 할 일.
    /// wheel 폴더가 없으면 pip 는 인터넷으로 나가므로, 폐쇄망 PC 에서 MSI 만 실행한 설치는 여기서 60초마다 되풀이해 실패한다.
    /// </summary>
    public static string PipFailureHint(string? wheelBundleDir) => string.IsNullOrWhiteSpace(wheelBundleDir)
        ? "오프라인 wheel 폴더가 지정되지 않아 인터넷(pip)에서 패키지를 받으려 했습니다. 인터넷이 없는 PC 라면 " +
          "오프라인 배포 폴더의 install-offline.cmd 로 다시 설치하거나, wheels 폴더를 이 PC 로 옮긴 뒤 " +
          "configure --server <서버 주소> --token <워커 토큰> --wheels <wheels 폴더> 로 다시 설정하고 서비스를 다시 시작하세요."
        : $"오프라인 wheel 폴더만으로 설치했습니다: {wheelBundleDir} — 폴더가 그대로 있는지, " +
          "이 워커 버전과 함께 만든 번들인지 확인하세요.";

    private const string ReqHashPrefix = "requirements-sha256=";

    /// <summary>완료 마커 내용: 기반 파이썬 · 시각 · requirements 해시(있을 때).</summary>
    public static string MarkerText(string basePython, string? requirementsHash) =>
        $"{basePython}\n{DateTime.UtcNow:O}\n" + (requirementsHash != null ? $"{ReqHashPrefix}{requirementsHash}\n" : "");

    /// <summary>마커에 적힌 requirements 해시가 현재와 다르면(또는 해시가 없는 예전 마커면) true.</summary>
    public static bool NeedsRequirementsRefresh(string markerText, string currentRequirementsHash)
    {
        var line = markerText.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(ReqHashPrefix, StringComparison.Ordinal));
        return line == null || !string.Equals(line[ReqHashPrefix.Length..], currentRequirementsHash, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>worker_diag.py 실행 → WorkerCapabilities. 실패 항목이 있으면 DiagnosticFailures 에 담긴다 (서버가 Disabled 처리).</summary>
    public async Task<WorkerCapabilities> DiagnoseAsync(string pythonExe, string scriptsHash, CancellationToken ct)
    {
        var failures = new List<string>();
        string? gpuName = null, cudaVersion = null, pyVersion = null;
        int gpuMem = 0;
        bool cuda = false;
        var packages = new Dictionary<string, string>();
        string[]? providers = null;

        if (_o.SkipDiagnostics)
        {
            pyVersion = "skipped";
            cuda = true;
        }
        else if (!File.Exists(DiagScript))
        {
            failures.Add($"진단 스크립트 없음: {DiagScript}");
        }
        else
        {
            var (code, stdout, stderr) = await RunAsync(pythonExe, [DiagScript], null, ct, throwOnError: false, timeout: TimeSpan.FromMinutes(5));
            if (code != 0)
                failures.Add($"진단 스크립트 종료 코드 {code}: {Tail(stderr)}");
            else
            {
                try
                {
                    using var doc = JsonDocument.Parse(stdout);
                    var r = doc.RootElement;
                    pyVersion = r.TryGetProperty("python_version", out var pv) ? pv.GetString() : null;
                    cuda = r.TryGetProperty("cuda_available", out var ca) && ca.ValueKind == JsonValueKind.True;
                    gpuName = r.TryGetProperty("gpu_name", out var gn) ? gn.GetString() : null;
                    gpuMem = r.TryGetProperty("gpu_mem_mb", out var gm) && gm.TryGetInt32(out var gmi) ? gmi : 0;
                    cudaVersion = r.TryGetProperty("cuda_version", out var cv) ? cv.GetString() : null;
                    if (r.TryGetProperty("packages", out var pk) && pk.ValueKind == JsonValueKind.Object)
                        foreach (var p in pk.EnumerateObject()) packages[p.Name] = p.Value.GetString() ?? "";
                    if (r.TryGetProperty("onnxruntime_providers", out var op) && op.ValueKind == JsonValueKind.Array)
                        providers = op.EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
                    if (r.TryGetProperty("failures", out var fl) && fl.ValueKind == JsonValueKind.Array)
                        failures.AddRange(fl.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0));
                }
                catch (JsonException ex)
                {
                    failures.Add($"진단 결과 파싱 실패: {ex.Message} / {Tail(stdout)}");
                }
            }
            if (!cuda && !_o.AllowCpuOnly) failures.Add("torch.cuda.is_available() == False (Worker:AllowCpuOnly 로 CPU 전용 허용 가능)");
        }

        return new WorkerCapabilities(gpuName, gpuMem, cudaVersion, cuda, pyVersion, packages, scriptsHash,
            _o.DiskFreeGB(), ServerClient.WorkerVersion, providers, failures.Count == 0 ? null : failures.ToArray());
    }

    // ───────────────────────── OCR(paddle) 환경 ─────────────────────────

    /// <summary>
    /// venv 폴더 경로의 상한. paddle·onnx wheel 안의 가장 깊은 파일이 venv 밑으로 약 150자라, 그 위가 100자를 넘으면
    /// Windows 의 260자 제한에 걸려 pip 이 설치 도중 OSError 로 죽는다 (2026-12-16 실증 — 사용자 임시 폴더 밑에서 실패).
    /// 기본 위치(%ProgramData%\BODA VMS TrainWorker\venv-ocr)는 40자 남짓이다.
    /// </summary>
    public const int MaxVenvDirLength = 100;

    /// <summary>venv 경로가 너무 길면 이유를, 괜찮으면 null. 시스템이 긴 경로를 켜 두었으면 길이를 따지지 않는다.</summary>
    public static string? VenvPathProblem(string venvDir, bool longPathsEnabled) =>
        !longPathsEnabled && Path.GetFullPath(venvDir).Length > MaxVenvDirLength
            ? $"venv 경로가 너무 깁니다 ({Path.GetFullPath(venvDir).Length}자 > {MaxVenvDirLength}자): {venvDir} — paddle 설치가 Windows 경로 길이 제한(260자)에 걸립니다. " +
              "configure --cache 로 짧은 캐시 폴더(예: D:\\bvw)를 주거나 Windows 의 LongPathsEnabled 를 켜세요."
            : null;

    private static bool LongPathsEnabled()
    {
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\FileSystem");
            return key?.GetValue("LongPathsEnabled") is int v && v == 1;
        }
        catch { return false; }
    }

    /// <summary>
    /// OCR 학습 환경을 보장한다 — venv-ocr(requirements-ocr.txt) · PaddleOCR 소스 · 진단. 첫 OCR 작업 때 부르고, 성공하면 프로세스가 끝날 때까지 기억한다.
    /// 실패는 예외로 올린다 — 그 작업만 실패하고, 워커는 다른 학습을 계속 받는다.
    /// </summary>
    public async Task<OcrEnvironment> EnsureOcrAsync(Func<string, Task>? note, CancellationToken ct)
    {
        if (_ocr is not null) return _ocr;
        await _ocrLock.WaitAsync(ct);
        try
        {
            if (_ocr is not null) return _ocr;

            string python;
            if (!string.IsNullOrWhiteSpace(_o.OcrPythonExe))
            {
                if (!File.Exists(_o.OcrPythonExe)) throw new FileNotFoundException("Worker:OcrPythonExe 가 없습니다.", _o.OcrPythonExe);
                python = _o.OcrPythonExe;
            }
            else
            {
                if (VenvPathProblem(_o.OcrVenvDir, LongPathsEnabled()) is { } problem) throw new InvalidOperationException(problem);
                if (!File.Exists(OcrRequirementsFile)) throw new FileNotFoundException("requirements-ocr.txt 가 없습니다 — 워커 설치본이 OCR 을 지원하지 않는 판입니다.", OcrRequirementsFile);
                python = await EnsureVenvAsync(_o.OcrVenvDir, OcrRequirementsFile, refreshFailureIsFatal: true, note, ct);
            }

            var repo = await EnsurePaddleOcrSourceAsync(note, ct);
            var (packages, failures) = await DiagnosePaddleAsync(python, ct);
            if (failures.Count > 0)
                throw new InvalidOperationException("OCR 환경 진단 실패: " + string.Join("; ", failures));

            logger.LogInformation("OCR 환경 준비 완료: {Python} · PaddleOCR {Repo} · {Packages}", python, repo,
                string.Join(", ", packages.OrderBy(p => p.Key).Select(p => $"{p.Key} {p.Value}")));
            return _ocr = new OcrEnvironment(python, repo, packages);
        }
        finally
        {
            _ocrLock.Release();
        }
    }

    /// <summary>paddleocr-version.txt 의 태그 (# 주석·빈 줄 제외 첫 줄). 경로와 URL 에 들어가므로 모양을 검사한다.</summary>
    public static string ReadPaddleOcrTag(string versionFile)
    {
        var tag = File.ReadAllLines(versionFile).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'))
                  ?? throw new InvalidOperationException($"PaddleOCR 판이 적혀 있지 않습니다: {versionFile}");
        if (!System.Text.RegularExpressions.Regex.IsMatch(tag, @"^v?\d+\.\d+(\.\d+)?$"))
            throw new InvalidOperationException($"PaddleOCR 판 모양이 이상합니다: '{tag}' ({versionFile})");
        return tag;
    }

    /// <summary>PaddleOCR 소스 압축본의 이름 — 오프라인 번들(wheels 폴더)에 이 이름으로 둔다 (make-wheel-bundle.ps1)</summary>
    public static string PaddleOcrZipName(string tag) => $"PaddleOCR-{tag}.zip";

    public static string PaddleOcrDownloadUrl(string tag) => $"https://github.com/PaddlePaddle/PaddleOCR/archive/refs/tags/{tag}.zip";

    private async Task<string> EnsurePaddleOcrSourceAsync(Func<string, Task>? note, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_o.PaddleOcrRepoDir))
        {
            if (!File.Exists(Path.Combine(_o.PaddleOcrRepoDir, "tools", "train.py")))
                throw new DirectoryNotFoundException($"Worker:PaddleOcrRepoDir 에 tools\\train.py 가 없습니다: {_o.PaddleOcrRepoDir}");
            return _o.PaddleOcrRepoDir;
        }

        var tag = ReadPaddleOcrTag(PaddleOcrVersionFile);
        var target = Path.Combine(_o.PaddleOcrRoot, tag);
        if (File.Exists(Path.Combine(target, ".complete"))) return target;

        Directory.CreateDirectory(_o.PaddleOcrRoot);
        var bundled = string.IsNullOrWhiteSpace(_o.WheelBundleDir) ? null : Path.Combine(_o.WheelBundleDir, PaddleOcrZipName(tag));
        if (bundled is not null && File.Exists(bundled))
        {
            if (note is not null) await note($"PaddleOCR {tag} 소스를 오프라인 번들에서 풉니다");
            ExtractPaddleOcrSource(bundled, target);
            return target;
        }
        if (!string.IsNullOrWhiteSpace(_o.WheelBundleDir))
            throw new FileNotFoundException($"오프라인 wheel 폴더에 PaddleOCR 소스가 없습니다: {bundled} — make-wheel-bundle.ps1 로 만든 번들인지 확인하세요.", bundled);

        var url = PaddleOcrDownloadUrl(tag);
        if (note is not null) await note($"PaddleOCR {tag} 소스를 받습니다: {url}");
        var tmp = Path.Combine(_o.PaddleOcrRoot, $"{tag}.download");
        try
        {
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) })
            using (var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                res.EnsureSuccessStatusCode();
                await using var file = File.Create(tmp);
                await res.Content.CopyToAsync(file, ct);
            }
            ExtractPaddleOcrSource(tmp, target);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"PaddleOCR 소스를 받지 못했습니다 ({url}): {ex.Message} — 인터넷이 없는 PC 라면 오프라인 번들로 설치하세요.", ex);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
        return target;
    }

    /// <summary>학습에 쓰는 폴더만 푼다. 저장소 전체(문서·그림)는 수백 MB 지만 학습·내보내기는 이것들만 import 한다.</summary>
    private static readonly string[] PaddleOcrKeep = ["ppocr/", "tools/", "configs/"];
    private static readonly string[] PaddleOcrKeepFiles = ["LICENSE", "requirements.txt"];

    /// <summary>
    /// PaddleOCR 저장소 압축본을 <paramref name="target"/> 에 푼다. GitHub 태그 압축본은 맨 위에 'PaddleOCR-3.8.0/' 같은 폴더가 하나 있다 — 그것을 벗긴다.
    /// 임시 폴더에 다 푼 뒤 옮기고 <c>.complete</c> 를 남긴다. 반쯤 풀린 폴더를 완성품으로 믿지 않게.
    /// </summary>
    public static void ExtractPaddleOcrSource(string zipPath, string target)
    {
        var staging = target + ".partial";
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        var stagingFull = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;

        using (var zip = ZipFile.OpenRead(zipPath))
        {
            var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
            var first = names.FirstOrDefault(n => n.Contains('/'))?.Split('/')[0];
            var prefix = first is not null && names.All(n => n.StartsWith(first + "/", StringComparison.Ordinal)) ? first + "/" : "";

            foreach (var entry in zip.Entries)
            {
                var rel = entry.FullName.Replace('\\', '/');
                if (!rel.StartsWith(prefix, StringComparison.Ordinal)) continue;
                rel = rel[prefix.Length..];
                if (rel.Length == 0 || rel.EndsWith('/')) continue;
                if (!PaddleOcrKeep.Any(k => rel.StartsWith(k, StringComparison.Ordinal)) && !PaddleOcrKeepFiles.Contains(rel)) continue;

                var dest = Path.GetFullPath(Path.Combine(staging, rel));
                if (!dest.StartsWith(stagingFull, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"압축본 항목이 대상 폴더 밖을 가리킵니다: {entry.FullName}");
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: true);
            }
        }

        if (!File.Exists(Path.Combine(staging, "tools", "train.py")))
        {
            Directory.Delete(staging, recursive: true);
            throw new InvalidOperationException($"PaddleOCR 압축본에 tools/train.py 가 없습니다: {zipPath}");
        }
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        Directory.Move(staging, target);
        File.WriteAllText(Path.Combine(target, ".complete"), $"{Path.GetFileName(zipPath)}\n{DateTime.UtcNow:O}\n");
    }

    /// <summary>worker_diag.py --paddle → (패키지 판, 실패 항목). paddle2onnx 가 paddle 판과 어긋나면 여기서 import 가 실패한다.</summary>
    private async Task<(Dictionary<string, string> Packages, List<string> Failures)> DiagnosePaddleAsync(string python, CancellationToken ct)
    {
        var packages = new Dictionary<string, string>();
        var failures = new List<string>();
        if (_o.SkipDiagnostics) return (packages, failures);
        if (!File.Exists(DiagScript)) { failures.Add($"진단 스크립트 없음: {DiagScript}"); return (packages, failures); }

        var (code, stdout, stderr) = await RunAsync(python, [DiagScript, "--paddle"], null, ct, throwOnError: false, timeout: TimeSpan.FromMinutes(5));
        if (code != 0) { failures.Add($"OCR 진단 스크립트 종료 코드 {code}: {Tail(stderr)}"); return (packages, failures); }
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var r = doc.RootElement;
            var cuda = r.TryGetProperty("cuda_available", out var ca) && ca.ValueKind == JsonValueKind.True;
            if (r.TryGetProperty("packages", out var pk) && pk.ValueKind == JsonValueKind.Object)
                foreach (var p in pk.EnumerateObject()) packages[p.Name] = p.Value.GetString() ?? "";
            if (r.TryGetProperty("failures", out var fl) && fl.ValueKind == JsonValueKind.Array)
                failures.AddRange(fl.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0));
            if (!cuda && !_o.AllowCpuOnly) failures.Add("paddle 이 GPU 를 쓰지 못합니다 (Worker:AllowCpuOnly 로 CPU 전용 허용 가능)");
        }
        catch (JsonException ex)
        {
            failures.Add($"OCR 진단 결과 파싱 실패: {ex.Message} / {Tail(stdout)}");
        }
        return (packages, failures);
    }

    /// <summary>로컬 scripts\ 폴더의 train_*.py 해시를 합친 값 (서버 매니페스트 대조용 요약)</summary>
    public static string ScriptsHash(string dir)
    {
        if (!Directory.Exists(dir)) return "";
        var parts = Directory.GetFiles(dir, "train_*.py").OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => Path.GetFileName(f) + ":" + Sha256Util.HashFile(f));
        return Sha256Util.HashString(string.Join("\n", parts));
    }

    private async Task<string?> FindBasePythonAsync(CancellationToken ct)
    {
        // 1) PEP 514 레지스트리 — 서비스(LocalSystem)는 사용자 PATH 를 보지 못하므로 py 런처보다 먼저 본다.
        //    HKLM = "모든 사용자" 설치, HKCU = 설치한 사용자 전용(서비스 계정에서는 대개 비어 있다).
        if (OperatingSystem.IsWindows())
        {
            foreach (var ver in new[] { _o.BasePythonVersion, "3.11" })
            foreach (var root in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
            {
                try
                {
                    using var key = root.OpenSubKey($@"Software\Python\PythonCore\{ver}\InstallPath");
                    var exe = key?.GetValue("ExecutablePath") as string;
                    if (string.IsNullOrWhiteSpace(exe) && key?.GetValue(null) is string dir) exe = Path.Combine(dir, "python.exe");
                    if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe)) { logger.LogInformation("기반 파이썬(레지스트리 {Ver}): {Exe}", ver, exe); return exe; }
                }
                catch (Exception ex) { logger.LogDebug(ex, "레지스트리 파이썬 탐색 실패 {Ver}", ver); }
            }
        }

        // 2) py 런처 / PATH 의 python — 버전을 확인한다. PATH 의 python 이 3.14 같은 다른 버전이면 venv 는 만들어지지만
        //    torch wheel 이 없어 pip 에서 "No matching distribution for torch" 로 실패한다 (2026-09-10 MSI 실증). 그 오류보다 여기서 막는 편이 읽기 쉽다.
        const string probe = "import sys;print(sys.executable);print('%d.%d' % sys.version_info[:2])";
        var accepted = new[] { _o.BasePythonVersion, "3.11" };
        var rejected = new List<string>();
        foreach (var (exe, args) in new (string, string[])[]
                 {
                     ("py", [$"-{_o.BasePythonVersion}", "-c", probe]),
                     ("py", ["-3.11", "-c", probe]),
                     ("python", ["-c", probe]),
                 })
        {
            try
            {
                var (code, stdout, _) = await RunAsync(exe, args, null, ct, throwOnError: false, timeout: TimeSpan.FromSeconds(20));
                var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (code != 0 || lines.Length < 2 || !File.Exists(lines[0])) continue;
                if (accepted.Contains(lines[1])) return lines[0];
                rejected.Add($"{lines[0]} ({lines[1]})");
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug(ex, "{Exe} 탐색 실패", exe); }
        }
        if (rejected.Count > 0)
            logger.LogWarning("버전이 맞지 않는 파이썬은 건너뜁니다 (필요: {Want}): {Found}", string.Join("/", accepted), string.Join(", ", rejected));
        return null;
    }

    public async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(string exe, IReadOnlyList<string> args, string? workDir,
        CancellationToken ct, bool throwOnError, TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = workDir ?? System.Environment.CurrentDirectory,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUTF8"] = "1";

        logger.LogInformation("실행: {Exe} {Args}", exe, string.Join(' ', args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"프로세스 시작 실패: {exe}");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is not null) cts.CancelAfter(timeout.Value);
        var outTask = p.StandardOutput.ReadToEndAsync(cts.Token);
        var errTask = p.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            // 리더 태스크를 정리하지 않고 나가면 Process 가 dispose 된 뒤 fault 가 관측되지 않은 채로 남는다
            await Task.WhenAll(outTask, errTask).ContinueWith(_ => { }, TaskScheduler.Default);
            throw;
        }
        var stdout = await outTask;
        var stderr = await errTask;
        if (throwOnError && p.ExitCode != 0)
            throw new InvalidOperationException($"{exe} {args.FirstOrDefault()} 실패 (exit {p.ExitCode}): {Tail(stderr)}");
        return (p.ExitCode, stdout, stderr);
    }

    private static string Tail(string s, int max = 800) => s.Length <= max ? s.Trim() : "…" + s[^max..].Trim();
}

/// <summary>OCR 학습 환경 — train_ppocr.py 를 돌릴 파이썬, PADDLEOCR_REPO_DIR 로 넘길 저장소, 재현성 레코드에 남길 패키지 판</summary>
public sealed record OcrEnvironment(string PythonExe, string RepoDir, Dictionary<string, string> Packages);
