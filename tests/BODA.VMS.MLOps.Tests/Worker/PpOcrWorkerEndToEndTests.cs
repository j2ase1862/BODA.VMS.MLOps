using System.IO.Compression;
using System.Net.Http.Json;
using System.Text.Json;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Contracts.Training;
using BODA.VMS.MLOps.Contracts.Workers;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Tests.Server;
using BODA.VMS.MLOps.TrainWorker;
using BODA.VMS.MLOps.TrainWorker.Agent;
using BODA.VMS.MLOps.TrainWorker.Environment;
using BODA.VMS.MLOps.TrainWorker.Jobs;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static BODA.VMS.MLOps.Tests.Server.MlopsApiFactory;

namespace BODA.VMS.MLOps.Tests.Worker;

/// <summary>
/// PP-OCR 실제 학습 한 바퀴 — 인메모리 서버 + 실제 JobRunner + 실제 train_ppocr.py + OCR venv(paddle).
/// 작업 제출 → 워커가 OCR 환경을 고름 → ppocr 내보내기 받기 → 학습 → paddle2onnx → 메타데이터 → 업로드 → PpOcr 로 등록.
///
/// paddle 환경과 데이터가 있는 PC 에서만 돈다 (나머지는 그냥 통과):
/// <code>
/// set MLOPS_TEST_PPOCR_PYTHON=D:\bvw-test\venv-ocr\Scripts\python.exe    (paddle 3.1.x + paddle2onnx 2.1.0)
/// set MLOPS_TEST_PPOCR_DATA=D:\ppocr-spike\data                         (ppocr 형식 폴더: train_rec.txt · val_rec.txt · dict.txt)
/// set MLOPS_TEST_PPOCR_REPO=D:\bvw-test\paddleocr\v3.8.0                (선택 — 없으면 워커가 GitHub 에서 받는다)
/// set MLOPS_TEST_PPOCR_PRETRAINED=D:\ppocr-spike\pretrained\en_PP-OCRv4_mobile_rec_pretrained.pdparams   (선택)
/// </code>
/// 2에폭 · 학습 400줄이라 GPU 로 몇 분이다. 정확도는 보지 않는다 — 길이 끝까지 통하는지와 규약을 본다.
/// </summary>
public class PpOcrWorkerEndToEndTests : IClassFixture<PpOcrWorkerEndToEndTests.LargeUploadFactory>, IDisposable
{
    /// <summary>PP-OCRv4 인식 사전학습 가중치는 약 69MB 라 기본 시험 서버의 업로드 상한(64MB)을 넘는다</summary>
    public sealed class LargeUploadFactory : MlopsApiFactory
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Mlops:MaxModelBytes", (512L * 1024 * 1024).ToString());
        }
    }

    private readonly MlopsApiFactory _f;
    private readonly string _cache = Path.Combine(Path.GetTempPath(), "mlops-ocr-" + Guid.NewGuid().ToString("N")[..8]);

    public PpOcrWorkerEndToEndTests(LargeUploadFactory f) => _f = f;
    public void Dispose() { try { Directory.Delete(_cache, true); } catch { } }

    private static string? Env(string name, bool directory = false) =>
        System.Environment.GetEnvironmentVariable(name) is { Length: > 0 } v && (directory ? Directory.Exists(v) : File.Exists(v)) ? v : null;

    [Fact]
    public async Task Ppocr_job_trains_exports_and_registers_as_ppocr()
    {
        if (Env("MLOPS_TEST_PPOCR_PYTHON") is not { } python || Env("MLOPS_TEST_PPOCR_DATA", directory: true) is not { } data) return;
        var repo = Env("MLOPS_TEST_PPOCR_REPO", directory: true);
        var pretrained = Env("MLOPS_TEST_PPOCR_PRETRAINED");

        var eng = await _f.EngineerAsync();
        var admin = await _f.AdminAsync();
        // 서버는 이 리포의 실제 스크립트를 내준다 (팩토리는 다른 스크립트 자리에 train_fake.py 를 둔다).
        // 스크립트 폴더는 서버가 뜰 때 생기므로 클라이언트를 만든 뒤에 넣는다.
        File.Copy(Path.Combine(RepoScriptsDir(), "train_ppocr.py"), Path.Combine(_f.ScriptsRoot, "train_ppocr.py"), overwrite: true);
        string? pretrainedRef = null;
        if (pretrained is not null)
        {
            pretrainedRef = "ppocrv4-en-mobile-rec-test";
            await EnsurePretrainedAsync(admin, pretrainedRef);
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(pretrained)), "file", Path.GetFileName(pretrained));
            (await admin.PostAsync($"/api/pretrained/{pretrainedRef}/files", form)).EnsureSuccessStatusCode();
        }

        var model = await CreateModelAsync(eng, "ocr-e2e", TaskType.Ocr, ["text"]);
        var ds = await UploadDatasetAsync(eng, "ocr-e2e-ds", TaskType.Ocr, "ppocr", zip: SubsetZip(data, train: 400, val: 100));
        var res = await eng.PostAsJsonAsync("/api/training-jobs", new CreateTrainingJobRequest(ds.Id, model.Id, TrainingScript.TrainPpocr,
            PretrainedRef: pretrainedRef, Hyperparams: JsonDocument.Parse("""{"epochs": 2, "batch_size": 32}""").RootElement, Seed: 1, Priority: 100), Json);
        res.EnsureSuccessStatusCode();
        var job = (await res.Content.ReadFromJsonAsync<TrainingJobDto>(Json))!;

        var options = new WorkerOptions
        {
            ServerUrl = "http://localhost", Token = (await _f.CreateWorkerAsync(admin, "ocr-worker", [TaskType.Ocr])).Token, Name = "ocr-worker",
            CacheRoot = _cache, OcrPythonExe = python, PaddleOcrRepoDir = repo, AllowCpuOnly = true,
            MaxSilenceMinutes = 15, MaxDurationHours = 2, InspectionCheckMs = 1000,
        };
        options.EnsureDirectories();
        var opt = Options.Create(options);
        var client = new ServerClient(_f.CreateClient(), opt, NullLogger<ServerClient>.Instance);
        var runner = new JobRunner(client,
            new DatasetCache(client, opt, NullLogger<DatasetCache>.Instance),
            new PretrainedCache(client, opt, NullLogger<PretrainedCache>.Instance),
            new ScriptStore(client, opt, NullLogger<ScriptStore>.Instance),
            new TrainingProcessHost(NullLogger<TrainingProcessHost>.Instance),
            new NoInspection(),
            new PythonEnvironment(opt, NullLogger<PythonEnvironment>.Instance),
            opt, NullLogger<JobRunner>.Instance);

        (await client.RegisterAsync(new RegisterWorkerRequest("ocr-worker", "PC", OkCapabilities(), [TaskType.Ocr], ServerClient.WorkerVersion), CancellationToken.None))
            .Status.Should().Be(WorkerStatus.Online);
        var assignment = await client.NextJobAsync(0, CancellationToken.None);
        assignment!.Job.Id.Should().Be(job.Id);

        // torch 파이썬을 넘겨도 OCR 작업은 OCR 환경으로 돈다
        using var cancel = new CancellationTokenSource();
        await runner.RunAsync(assignment, OkCapabilities(), PythonLocator.Path ?? "python-not-used.exe", cancel, CancellationToken.None);

        var done = await eng.GetFromJsonAsync<TrainingJobDto>($"/api/training-jobs/{job.Id}", Json);
        done!.State.Should().Be(TrainingJobState.Succeeded, done.Error);
        done.Reproducibility!.Packages.Should().ContainKey("paddlepaddle").WhoseValue.Should().StartWith("3.1.");
        done.Reproducibility.Packages.Should().NotContainKey("torch");

        var version = await eng.GetFromJsonAsync<ModelVersionDto>($"/api/model-versions/{done.ResultModelVersionId}", Json);
        version!.Format.Should().Be(ModelFormat.PpOcr);
        version.Metadata["model_format"].Should().Be("ppocr");
        version.Classes.Should().Equal("text");
        var dict = File.ReadAllLines(Path.Combine(data, "dict.txt"));
        JsonSerializer.Deserialize<string[]>(version.Metadata["character"]).Should().Equal(dict);
        version.Metrics.Should().ContainKey("onnx_val_line_acc");

        var logs = await eng.GetFromJsonAsync<JobLogPage>($"/api/training-jobs/{job.Id}/logs?take=5000", Json);
        logs!.Lines.Should().Contain(l => l.Text.Contains("[EPOCH] 2/2"));
        logs.Lines.Should().Contain(l => l.Text.Contains("[DONE]"));
    }

    private sealed class NoInspection : IInspectionSignal
    {
        public bool IsActive() => false;
    }

    /// <summary>ppocr 폴더에서 앞의 몇 줄만 골라 같은 모양의 zip 을 만든다 (사전은 그대로)</summary>
    private static byte[] SubsetZip(string root, int train, int val)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (split, take) in new[] { ("train", train), ("val", val) })
            {
                var rows = File.ReadLines(Path.Combine(root, $"{split}_rec.txt")).Where(l => l.Contains('\t')).Take(take).ToList();
                foreach (var row in rows)
                {
                    var rel = row.Split('\t')[0];
                    zip.CreateEntryFromFile(Path.Combine(root, rel), rel.Replace('\\', '/'));
                }
                using var w = new StreamWriter(zip.CreateEntry($"{split}_rec.txt").Open());
                w.Write(string.Join("\n", rows) + "\n");
            }
            foreach (var name in new[] { "dict.txt", "ppocr_keys_v1.txt" })
                if (File.Exists(Path.Combine(root, name)))
                    zip.CreateEntryFromFile(Path.Combine(root, name), name);
        }
        return ms.ToArray();
    }

    private static string RepoScriptsDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "scripts");
            if (File.Exists(Path.Combine(candidate, "train_ppocr.py")) && Directory.Exists(Path.Combine(dir.FullName, "src")))
                return candidate;
        }
        throw new DirectoryNotFoundException("리포 루트의 scripts 폴더를 찾지 못했습니다");
    }
}
