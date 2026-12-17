using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using BODA.VMS.MLOps.Contracts.Datasets;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using FluentAssertions;
using Xunit.Abstractions;
using static BODA.VMS.MLOps.Tests.Server.MlopsApiFactory;

namespace BODA.VMS.MLOps.Tests.Server;

/// <summary>
/// 평가가 내는 답이 라인 런타임(VMS)이 내는 답과 같은지 — 실제 분류 모델과 실촬영 사진으로 본다.
///
/// <para>평가를 서버(C#)에서 돌리는 이유가 이것이다: 여기서 나온 숫자가 라인에서 나올 숫자여야 한다.
/// GS 시험자료에는 VMS 의 Defect Classify 도구가 낸 사진별 클래스 · 신뢰도(<c>expected_results.csv</c>)가 있다.
/// 같은 모델 · 같은 사진을 평가로 돌려 장마다 견준다. 전처리(리사이즈 · ImageNet 정규화 · 채널 순서)가 어긋나면
/// 신뢰도가 먼저 벌어지고, 심하면 클래스가 바뀐다 — 스텁 모델로는 볼 수 없다.</para>
///
/// 도구는 ROI 안만 모델에 넣으므로, 같은 ROI 로 잘라 둔 사진을 시험 분할로 담는다.
/// 모델과 사진은 저장소에 없으므로 환경 변수로 줄 때만 돈다.
/// <code>
/// set MLOPS_TEST_GS_CLASSIFICATION=D:\GS_TestData\DeepLearning\Classification
/// </code>
/// </summary>
public class EvaluationAgainstLineTests(MlopsApiFactory f, ITestOutputHelper output) : IClassFixture<MlopsApiFactory>
{
    /// <summary>레시피의 ROI (520, 380, 1460×1260) — 원본 2448×2048</summary>
    private static readonly (double X, double Y, double W, double H) Roi = (520 / 2448d, 380 / 2048d, 1460 / 2448d, 1260 / 2048d);

    private static string[] Rows(string path) => File.ReadAllLines(path).Skip(1).Where(l => l.Length > 0).ToArray();

    [Fact]
    public async Task Classification_evaluation_agrees_with_the_line_runtime_image_by_image()
    {
        var root = Environment.GetEnvironmentVariable("MLOPS_TEST_GS_CLASSIFICATION");
        if (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, "expected", "expected_results.csv"))) return;

        var truth = Rows(Path.Combine(root, "expected", "ground_truth.csv")).Select(l => l.Split(','))
            .ToDictionary(p => p[0], p => p[2]);
        var line = Rows(Path.Combine(root, "expected", "expected_results.csv"))
            .Select(l => Regex.Match(l, @"^\d+,([^,]+),.*ClassName=([^;]+); Confidence=([\d.]+)"))
            .ToDictionary(m => m.Groups[1].Value, m => (Class: m.Groups[2].Value, Confidence: double.Parse(m.Groups[3].Value)));
        string[] classes = ["OK", "cap", "pen", "tape"];

        var eng = await f.EngineerAsync();
        var model = await CreateModelAsync(eng, $"gs-cls-{Guid.NewGuid():N}"[..16], TaskType.Classification, classes);
        var onnx = Directory.GetFiles(Path.Combine(root, "models"), "*.onnx").Single();
        var upload = await UploadVersionAsync(eng, model.Id, await File.ReadAllBytesAsync(onnx));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        var version = (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;
        version.Classes.Should().Equal(classes, "클래스 순서는 모델 메타데이터에서 읽는다");

        var dataset = (await (await eng.PostAsJsonAsync("/api/datasets",
            new CreateDatasetRequest($"gs-cls-{Guid.NewGuid():N}"[..16], TaskType.Classification, classes), Json))
            .Content.ReadFromJsonAsync<DatasetDto>(Json))!;

        var originals = new Dictionary<Guid, string>();
        foreach (var chunk in truth.Keys.Chunk(6))
        {
            using var form = new MultipartFormDataContent();
            foreach (var name in chunk)
            {
                var part = new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(root, "images", name)));
                part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(part, "files", name);
            }
            var batch = (await (await eng.PostAsync("/api/images", form)).Content.ReadFromJsonAsync<ImageUploadBatchDto>(Json))!;
            foreach (var r in batch.Results) originals[r.Image.Id] = r.Image.FileName;
        }

        var crop = (await (await eng.PostAsJsonAsync("/api/images/crop",
            new CropImagesRequest(originals.Keys.ToArray(), Roi.X, Roi.Y, Roi.W, Roi.H, dataset.Id, DatasetSplit.Test), Json))
            .Content.ReadFromJsonAsync<CropImagesResultDto>(Json))!;
        crop.Failed.Should().Be(0);
        var sourceOf = crop.Results.ToDictionary(r => r.Image!.Id, r => r.SourceFileName);
        foreach (var (id, source) in sourceOf)
            (await eng.PutAsJsonAsync($"/api/datasets/{dataset.Id}/images/{id}/labels",
                new SaveLabelsRequest([new AnnotationDto(AnnotationShape.Classification, truth[source])], true), Json)).EnsureSuccessStatusCode();
        var frozen = (await (await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/versions", new CreateSnapshotRequest(), Json))
            .Content.ReadFromJsonAsync<DatasetVersionDto>(Json))!;

        var queued = (await (await eng.PostAsJsonAsync($"/api/model-versions/{version.Id}/evaluations",
            new CreateEvaluationRequest(frozen.Id), Json)).Content.ReadFromJsonAsync<EvaluationDto>(Json))!;
        EvaluationDetailDto detail;
        for (int i = 0; ; i++)
        {
            detail = (await eng.GetFromJsonAsync<EvaluationDetailDto>($"/api/evaluations/{queued.Id}", Json))!;
            if (detail.Run.State is EvaluationState.Succeeded or EvaluationState.Failed) break;
            if (i > 600) throw new TimeoutException("평가가 2분 안에 끝나지 않았습니다");
            await Task.Delay(200);
        }
        detail.Run.State.Should().Be(EvaluationState.Succeeded, detail.Run.Error);
        output.WriteLine(detail.Run.Headline);

        double worst = 0;
        foreach (var item in detail.Result!.Items)
        {
            var expected = line[sourceOf[item.ImageId]];
            item.Predicted.Should().Be(expected.Class, $"{sourceOf[item.ImageId]} — 라인은 {expected.Class} 라고 했다");
            worst = Math.Max(worst, Math.Abs(item.Score - expected.Confidence));
        }
        output.WriteLine($"라인과 같은 클래스 {detail.Result.Items.Count}/{line.Count}장 · 신뢰도 차이 최대 {worst:0.0000}");
        detail.Result.Items.Should().HaveCount(line.Count);
        // 기대 결과표가 소수 셋째 자리까지라 반올림 몫(0.0005)에 여유를 조금 둔다
        worst.Should().BeLessThan(0.005, "전처리가 라인과 같으면 신뢰도도 같다");
        detail.Run.Metrics["accuracy"].Should().Be(1, "GS 기대 결과: 22장 모두 정답 클래스와 일치");
    }

    /// <summary>
    /// 검출 — GS 시험자료의 D-FINE 모델(T · Y 피팅, 실촬영 12장: 물체 36개 + 대상 없는 2장).
    /// VMS 의 Fitting Detection 도구가 낸 상자(<c>expected_results.csv</c>: 클래스 · 신뢰도 · [x,y,폭,높이] 픽셀)와
    /// 평가가 남긴 상자를 하나하나 견주고, 사람이 그린 정답(<c>ground_truth.csv</c>)으로 채점한 결과가 README 의 기대와 같은지 본다.
    /// <code>
    /// set MLOPS_TEST_GS_DETECTION=D:\GS_TestData\DeepLearning\Detection
    /// </code>
    /// </summary>
    [Fact]
    public async Task Detection_evaluation_agrees_with_the_line_runtime_box_by_box()
    {
        var root = Environment.GetEnvironmentVariable("MLOPS_TEST_GS_DETECTION");
        if (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, "expected", "expected_results.csv"))) return;
        const int width = 2448, height = 2048;
        const double lineConfidence = 0.5;   // 레시피의 Confidence Threshold

        var truth = Rows(Path.Combine(root, "expected", "ground_truth.csv")).Select(l => l.Split(',')).Where(p => p.Length >= 8 && p[3].Length > 0)
            .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.Select(p => (Class: p[3],
                X: double.Parse(p[4]), Y: double.Parse(p[5]), W: double.Parse(p[6]), H: double.Parse(p[7]))).ToList());
        var line = Rows(Path.Combine(root, "expected", "expected_results.csv")).ToDictionary(
            l => l.Split(',')[1],
            l => Regex.Matches(l, @"(\w+) ([\d.]+) \[(\d+),(\d+),(\d+),(\d+)\]").Select(m => (Class: m.Groups[1].Value,
                Score: double.Parse(m.Groups[2].Value), X: int.Parse(m.Groups[3].Value), Y: int.Parse(m.Groups[4].Value),
                W: int.Parse(m.Groups[5].Value), H: int.Parse(m.Groups[6].Value))).ToList());
        var files = Directory.GetFiles(Path.Combine(root, "images"), "*.png").Select(Path.GetFileName).OfType<string>().Order().ToList();
        string[] classes = ["T", "Y"];

        var eng = await f.EngineerAsync();
        var model = await CreateModelAsync(eng, $"gs-det-{Guid.NewGuid():N}"[..16], TaskType.Detection, classes);
        var upload = await UploadVersionAsync(eng, model.Id, await File.ReadAllBytesAsync(Directory.GetFiles(Path.Combine(root, "models"), "*.onnx").Single()));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        var version = (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;
        version.Format.Should().Be(ModelFormat.DFine);
        version.Classes.Should().Equal(classes);

        var dataset = (await (await eng.PostAsJsonAsync("/api/datasets",
            new CreateDatasetRequest($"gs-det-{Guid.NewGuid():N}"[..16], TaskType.Detection, classes), Json))
            .Content.ReadFromJsonAsync<DatasetDto>(Json))!;
        var fileOf = new Dictionary<Guid, string>();
        foreach (var chunk in files.Chunk(4))
        {
            using var form = new MultipartFormDataContent();
            foreach (var name in chunk)
            {
                var part = new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(root, "images", name)));
                part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(part, "files", name);
            }
            var batch = (await (await eng.PostAsync("/api/images", form)).Content.ReadFromJsonAsync<ImageUploadBatchDto>(Json))!;
            foreach (var r in batch.Results) fileOf[r.Image.Id] = r.Image.FileName;
        }
        fileOf.Should().HaveCount(files.Count);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(fileOf.Keys.ToArray(), DatasetSplit.Test), Json);
        foreach (var (id, name) in fileOf)
            if (truth.TryGetValue(name, out var boxes))
                (await eng.PutAsJsonAsync($"/api/datasets/{dataset.Id}/images/{id}/labels", new SaveLabelsRequest(
                    boxes.Select(b => new AnnotationDto(AnnotationShape.Box, b.Class, b.X / width, b.Y / height, b.W / width, b.H / height)).ToArray(),
                    true), Json)).EnsureSuccessStatusCode();
        // 대상 없는 2장은 라벨 없이 담는다 — 거기서 상자가 나오면 헛검출이다
        var frozen = (await (await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/versions", new CreateSnapshotRequest(IncludeUnlabeled: true), Json))
            .Content.ReadFromJsonAsync<DatasetVersionDto>(Json))!;

        var queued = (await (await eng.PostAsJsonAsync($"/api/model-versions/{version.Id}/evaluations",
            new CreateEvaluationRequest(frozen.Id), Json)).Content.ReadFromJsonAsync<EvaluationDto>(Json))!;
        EvaluationDetailDto detail;
        for (int i = 0; ; i++)
        {
            detail = (await eng.GetFromJsonAsync<EvaluationDetailDto>($"/api/evaluations/{queued.Id}", Json))!;
            if (detail.Run.State is EvaluationState.Succeeded or EvaluationState.Failed) break;
            if (i > 900) throw new TimeoutException("평가가 3분 안에 끝나지 않았습니다");
            await Task.Delay(200);
        }
        detail.Run.State.Should().Be(EvaluationState.Succeeded, detail.Run.Error);
        output.WriteLine(detail.Run.Headline);

        // 1) 라인이 낸 상자와 하나하나 — 같은 클래스, 신뢰도와 픽셀이 같아야 한다
        int compared = 0;
        double worstScore = 0, worstPixel = 0;
        foreach (var image in detail.Result!.Images!)
        {
            var ours = image.Found.Where(b => b.Score >= lineConfidence).ToList();
            var theirs = line[fileOf[image.ImageId]];
            ours.Should().HaveCount(theirs.Count, $"{fileOf[image.ImageId]} — 라인은 {theirs.Count}개를 냈다");
            foreach (var t in theirs)
            {
                var o = ours.OrderBy(b => Math.Abs(b.X * width - t.X) + Math.Abs(b.Y * height - t.Y)).First();
                o.ClassName.Should().Be(t.Class);
                worstScore = Math.Max(worstScore, Math.Abs(o.Score!.Value - t.Score));
                worstPixel = new[] { worstPixel, Math.Abs(o.X * width - t.X), Math.Abs(o.Y * height - t.Y),
                    Math.Abs(o.W * width - t.W), Math.Abs(o.H * height - t.H) }.Max();
                compared++;
            }
        }
        output.WriteLine($"라인과 견준 상자 {compared}개 · 신뢰도 차이 최대 {worstScore:0.0000} · 좌표 차이 최대 {worstPixel:0.00}px");
        compared.Should().Be(36);
        worstScore.Should().BeLessThan(0.005, "기대 결과표가 소수 셋째 자리까지다");
        worstPixel.Should().BeLessThan(1.5, "D-FINE 상자는 정수 픽셀로 반올림한다 — 전처리가 같으면 같은 픽셀이다");

        // 2) 사람이 그린 정답으로 채점 — README 의 기대: 36개 전부 1:1 대응, 놓침 · 헛검출 0
        var report = BODA.VMS.MLOps.Core.Evaluation.DetectionMetrics.Build(classes,
            BODA.VMS.MLOps.Client.Shared.EvaluationView.ToEvalImages(detail.Result), lineConfidence);
        (report.Truth, report.Matched, report.Missed, report.False).Should().Be((36, 36, 0, 0));
        report.MeanIou.Should().BeGreaterThan(0.98);
        detail.Run.Metrics["objects"].Should().Be(36);
        detail.Run.Metrics["mAP50"].Should().BeGreaterThan(0.99);
        output.WriteLine($"정답 36개 · 대표 문턱 {detail.Run.Metrics["confidence"]:0.00} 에서 놓침 {detail.Run.Metrics["missed"]} · 헛검출 {detail.Run.Metrics["false"]} · 평균 IoU {report.MeanIou:0.000}");
    }

    /// <summary>
    /// 이상탐지 — GS 시험자료의 PatchCore 모델(실촬영 22장: 정상 10 · 불량 12, 칸 영역으로 미리 잘라 둔 사진).
    /// VMS 의 Fitting Anomaly 도구가 낸 사진별 점수(<c>expected_results.csv</c>)와 평가가 남긴 점수를 장마다 견주고,
    /// 레시피의 문턱(0.545 — 도구의 [자동 산출] 결과)에서 22장 모두 정답과 같은지 본다.
    /// <code>
    /// set MLOPS_TEST_GS_ANOMALY=D:\GS_TestData\DeepLearning\Anomaly
    /// </code>
    /// </summary>
    [Fact]
    public async Task Anomaly_evaluation_agrees_with_the_line_runtime_score_by_score()
    {
        var root = Environment.GetEnvironmentVariable("MLOPS_TEST_GS_ANOMALY");
        if (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, "expected", "expected_results.csv"))) return;
        const double lineThreshold = 0.545;

        var truth = Rows(Path.Combine(root, "expected", "ground_truth.csv")).Select(l => l.Split(','))
            .ToDictionary(p => p[0], p => p[2] == "normal" ? "good" : "defect");
        var line = Rows(Path.Combine(root, "expected", "expected_results.csv"))
            .Select(l => Regex.Match(l, @"^\d+,([^,]+),.*AnomalyScore=([\d.]+)"))
            .ToDictionary(m => m.Groups[1].Value, m => double.Parse(m.Groups[2].Value));
        string[] classes = ["good", "defect"];

        var eng = await f.EngineerAsync();
        var model = await CreateModelAsync(eng, $"gs-ano-{Guid.NewGuid():N}"[..16], TaskType.Anomaly, classes);
        // 이 모델은 names 메타데이터가 없던 때 내보낸 것이라 클래스를 함께 보낸다
        var upload = await UploadVersionAsync(eng, model.Id, await File.ReadAllBytesAsync(Directory.GetFiles(Path.Combine(root, "models"), "*.onnx").Single()),
            new VersionUploadMeta(Classes: classes));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        var version = (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;
        version.Format.Should().Be(ModelFormat.Anomaly);

        var dataset = (await (await eng.PostAsJsonAsync("/api/datasets",
            new CreateDatasetRequest($"gs-ano-{Guid.NewGuid():N}"[..16], TaskType.Anomaly, classes), Json))
            .Content.ReadFromJsonAsync<DatasetDto>(Json))!;
        var fileOf = new Dictionary<Guid, string>();
        foreach (var chunk in truth.Keys.Chunk(6))
        {
            using var form = new MultipartFormDataContent();
            foreach (var name in chunk)
            {
                var part = new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(root, "images", name)));
                part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(part, "files", name);
            }
            var batch = (await (await eng.PostAsync("/api/images", form)).Content.ReadFromJsonAsync<ImageUploadBatchDto>(Json))!;
            foreach (var r in batch.Results) fileOf[r.Image.Id] = r.Image.FileName;
        }
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(fileOf.Keys.ToArray(), DatasetSplit.Test), Json);
        foreach (var (id, name) in fileOf)
            (await eng.PutAsJsonAsync($"/api/datasets/{dataset.Id}/images/{id}/labels",
                new SaveLabelsRequest([new AnnotationDto(AnnotationShape.Classification, truth[name])], true), Json)).EnsureSuccessStatusCode();
        var frozen = (await (await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/versions", new CreateSnapshotRequest(), Json))
            .Content.ReadFromJsonAsync<DatasetVersionDto>(Json))!;

        var queued = (await (await eng.PostAsJsonAsync($"/api/model-versions/{version.Id}/evaluations",
            new CreateEvaluationRequest(frozen.Id), Json)).Content.ReadFromJsonAsync<EvaluationDto>(Json))!;
        EvaluationDetailDto detail;
        for (int i = 0; ; i++)
        {
            detail = (await eng.GetFromJsonAsync<EvaluationDetailDto>($"/api/evaluations/{queued.Id}", Json))!;
            if (detail.Run.State is EvaluationState.Succeeded or EvaluationState.Failed) break;
            if (i > 900) throw new TimeoutException("평가가 3분 안에 끝나지 않았습니다");
            await Task.Delay(200);
        }
        detail.Run.State.Should().Be(EvaluationState.Succeeded, detail.Run.Error);
        output.WriteLine(detail.Run.Headline);

        double worst = 0;
        string worstFile = "";
        foreach (var item in detail.Result!.Items)
        {
            double diff = Math.Abs(item.Score - line[fileOf[item.ImageId]]);
            if (diff > worst) { worst = diff; worstFile = $"{fileOf[item.ImageId]} 우리 {item.Score} · 라인 {line[fileOf[item.ImageId]]}"; }
        }
        output.WriteLine($"라인과 견준 사진 {detail.Result.Items.Count}장 · 점수 차이 최대 {worst:0.0000} ({worstFile})");
        detail.Result.Items.Should().HaveCount(22);
        worst.Should().BeLessThan(0.005, "전처리가 라인과 같으면 점수도 같다 (기대 결과표는 소수 셋째 자리까지)");

        // 레시피의 문턱에서 — README 의 기대: 정상 10장 OK · 불량 12장 NG
        var report = BODA.VMS.MLOps.Core.Evaluation.AnomalyMetrics.Build(detail.Result.Items.Select(i => (i.Expected, i.Score)), lineThreshold);
        (report.Normals, report.Anomalies, report.Missed, report.Overkill).Should().Be((10, 12, 0, 0));
        report.Separable.Should().BeTrue();
        report.Auroc.Should().Be(1);
        output.WriteLine($"문턱 {lineThreshold} 에서 놓침 {report.Missed} · 과검 {report.Overkill} · 정상 최고 {report.MaxNormalScore} · 이상 최저 {report.MinAnomalyScore}" +
                         $" · 모델에 새긴 문턱 {detail.Result.Threshold}");
    }
}
