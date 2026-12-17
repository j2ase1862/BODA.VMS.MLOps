using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using BODA.VMS.MLOps.Client.Shared;
using BODA.VMS.MLOps.Contracts.Datasets;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Evaluation;
using FluentAssertions;
using Xunit.Abstractions;
using static BODA.VMS.MLOps.Tests.Server.MlopsApiFactory;

namespace BODA.VMS.MLOps.Tests.Server;

/// <summary>
/// 인스턴스 분할 평가가 라인 런타임(VMS)과 같은 답을 내는지 — GS 시험자료의 RF-DETR-seg 모델(T · Y 피팅, 실촬영 10장 · 물체 36개).
///
/// <para>VMS 의 Fitting InstanceSeg 도구가 낸 인스턴스(<c>expected_results.csv</c>: 클래스 · 신뢰도 · [x,y,폭,높이] 픽셀)와
/// 평가가 남긴 인스턴스를 하나하나 견주고, 사람이 그린 윤곽(<c>labels\A_instances.json</c>)으로 채점한 결과가 README 의 기대
/// (36개 전부 1:1 대응 · 놓침 · 헛검출 0)와 같은지, 마스크가 그 윤곽과 실제로 겹치는지 본다.
/// 전처리(늘려 맞춘 리사이즈 · ImageNet 정규화) · 배경 열 · 마스크 확대가 어긋나면 여기서 드러난다 — 스텁으로는 볼 수 없다.</para>
///
/// 모델과 사진은 저장소에 없으므로 환경 변수로 줄 때만 돈다. 윤곽 파일은 그 옆 <c>..\labels\A_instances.json</c> 에서 읽는다.
/// <code>
/// set MLOPS_TEST_GS_INSTANCESEG=D:\GS_TestData\DeepLearning\InstanceSeg
/// </code>
/// </summary>
public class SegmentationAgainstLineTests(LargeModelFactory f, ITestOutputHelper output) : IClassFixture<LargeModelFactory>
{
    private const int Width = 2448, Height = 2048;
    private const double LineConfidence = 0.5;   // 레시피의 Confidence Threshold

    private static string[] Rows(string path) => File.ReadAllLines(path).Skip(1).Where(l => l.Length > 0).ToArray();

    [Fact]
    public async Task Segmentation_evaluation_agrees_with_the_line_runtime_instance_by_instance()
    {
        var root = Environment.GetEnvironmentVariable("MLOPS_TEST_GS_INSTANCESEG");
        if (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, "expected", "expected_results.csv"))) return;
        var outlinesPath = Path.Combine(root, "..", "labels", "A_instances.json");
        if (!File.Exists(outlinesPath)) return;

        // 시험 파일 이름(INS01_…) → 촬영 파일 이름(DL_A_TEST_01.png) → 사람이 그린 윤곽
        var sourceOf = Rows(Path.Combine(root, "expected", "ground_truth.csv")).Select(l => l.Split(','))
            .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.First()[1]);
        using var outlines = JsonDocument.Parse(await File.ReadAllTextAsync(outlinesPath));
        var bySource = outlines.RootElement.GetProperty("images");
        var line = Rows(Path.Combine(root, "expected", "expected_results.csv")).ToDictionary(
            l => l.Split(',')[1],
            l => Regex.Matches(l, @"(\w+) ([\d.]+) \[(\d+),(\d+),(\d+),(\d+)\] mask=(\d+)").Select(m => (Class: m.Groups[1].Value,
                Score: double.Parse(m.Groups[2].Value), X: int.Parse(m.Groups[3].Value), Y: int.Parse(m.Groups[4].Value),
                W: int.Parse(m.Groups[5].Value), H: int.Parse(m.Groups[6].Value))).ToList());
        string[] classes = ["T", "Y"];

        var eng = await f.EngineerAsync();
        var model = await CreateModelAsync(eng, $"gs-seg-{Guid.NewGuid():N}"[..16], TaskType.Segmentation, classes);
        var upload = await UploadVersionAsync(eng, model.Id, await File.ReadAllBytesAsync(Directory.GetFiles(Path.Combine(root, "models"), "*.onnx").Single()),
            new VersionUploadMeta(Classes: classes));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        var version = (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;
        version.Format.Should().Be(ModelFormat.RfdetrSeg);

        var dataset = (await (await eng.PostAsJsonAsync("/api/datasets",
            new CreateDatasetRequest($"gs-seg-{Guid.NewGuid():N}"[..16], TaskType.Segmentation, classes), Json))
            .Content.ReadFromJsonAsync<DatasetDto>(Json))!;
        var fileOf = new Dictionary<Guid, string>();
        foreach (var chunk in sourceOf.Keys.Order().Chunk(4))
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
        fileOf.Should().HaveCount(sourceOf.Count);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(fileOf.Keys.ToArray(), DatasetSplit.Test), Json);
        foreach (var (id, name) in fileOf)
        {
            var labels = bySource.GetProperty(sourceOf[name]).GetProperty("instances").EnumerateArray().Select(i => new AnnotationDto(
                AnnotationShape.Polygon, i.GetProperty("cls").GetString()!,
                Points: i.GetProperty("polygon").EnumerateArray()
                    .Select(p => new[] { p[0].GetDouble() / Width, p[1].GetDouble() / Height }).ToArray())).ToArray();
            (await eng.PutAsJsonAsync($"/api/datasets/{dataset.Id}/images/{id}/labels", new SaveLabelsRequest(labels, true), Json))
                .EnsureSuccessStatusCode();
        }
        var frozen = (await (await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/versions", new CreateSnapshotRequest(), Json))
            .Content.ReadFromJsonAsync<DatasetVersionDto>(Json))!;

        var queued = (await (await eng.PostAsJsonAsync($"/api/model-versions/{version.Id}/evaluations",
            new CreateEvaluationRequest(frozen.Id), Json)).Content.ReadFromJsonAsync<EvaluationDto>(Json))!;
        EvaluationDetailDto detail;
        for (int i = 0; ; i++)
        {
            detail = (await eng.GetFromJsonAsync<EvaluationDetailDto>($"/api/evaluations/{queued.Id}", Json))!;
            if (detail.Run.State is EvaluationState.Succeeded or EvaluationState.Failed) break;
            if (i > 1500) throw new TimeoutException("평가가 5분 안에 끝나지 않았습니다");
            await Task.Delay(200);
        }
        detail.Run.State.Should().Be(EvaluationState.Succeeded, detail.Run.Error);
        output.WriteLine(detail.Run.Headline);

        // 1) 라인이 낸 인스턴스와 하나하나
        int compared = 0;
        double worstScore = 0, worstPixel = 0;
        foreach (var image in detail.Result!.Images!)
        {
            var ours = image.Found.Where(b => b.Score >= LineConfidence).ToList();
            var theirs = line[fileOf[image.ImageId]];
            ours.Should().HaveCount(theirs.Count, $"{fileOf[image.ImageId]} — 라인은 {theirs.Count}개를 냈다");
            foreach (var t in theirs)
            {
                var o = ours.OrderBy(b => Math.Abs(b.X * Width - t.X) + Math.Abs(b.Y * Height - t.Y)).First();
                o.ClassName.Should().Be(t.Class);
                worstScore = Math.Max(worstScore, Math.Abs(o.Score!.Value - t.Score));
                worstPixel = new[] { worstPixel, Math.Abs(o.X * Width - t.X), Math.Abs(o.Y * Height - t.Y),
                    Math.Abs(o.W * Width - t.W), Math.Abs(o.H * Height - t.H) }.Max();
                compared++;
            }
        }
        output.WriteLine($"라인과 견준 인스턴스 {compared}개 · 신뢰도 차이 최대 {worstScore:0.0000} · 좌표 차이 최대 {worstPixel:0.00}px");
        compared.Should().Be(36);
        worstScore.Should().BeLessThan(0.005, "기대 결과표가 소수 셋째 자리까지다");
        worstPixel.Should().BeLessThan(1.5, "상자는 정수 픽셀로 반올림한다 — 전처리가 같으면 같은 픽셀이다");

        // 2) 사람이 그린 윤곽으로 채점 — README 의 기대: 36개 전부 1:1 대응, 놓침 · 헛검출 0
        var report = DetectionMetrics.Build(classes, EvaluationView.ToEvalImages(detail.Result), LineConfidence);
        (report.Truth, report.Matched, report.Missed, report.False).Should().Be((36, 36, 0, 0));
        report.MeanIou.Should().BeGreaterThan(0.9, "README: 박스 IoU 최저 0.911");

        // 3) 마스크가 윤곽과 실제로 겹친다 — GS 사전 확인(eval_rfdetr_test.py)은 마스크 IoU 0.983 을 냈다.
        //    우리 마스크는 상자를 160 칸 안쪽으로 줄여 뜬 것이라 그보다 조금 거칠다.
        var overlaps = detail.Result.Images.SelectMany(i => i.Found.Where(b => b.Score >= LineConfidence)).Select(b => b.MaskIou).ToList();
        overlaps.Should().NotContainNulls();
        double mean = EvaluationView.MeanMaskIou(detail.Result, report)!.Value;
        output.WriteLine($"마스크 겹침 평균 {mean:0.000} · 최저 {overlaps.Min():0.000}");
        mean.Should().BeGreaterThan(0.95);
        overlaps.Min().Should().BeGreaterThan(0.9);
        detail.Run.Metrics["meanMaskIou"].Should().BeApproximately(mean, 1e-9, "대표 문턱과 레시피 문턱이 같은 0.5 다");
    }
}
