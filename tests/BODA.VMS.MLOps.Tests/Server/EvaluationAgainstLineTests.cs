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
}
