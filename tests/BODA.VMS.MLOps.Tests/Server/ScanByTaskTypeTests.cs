using System.Net;
using System.Net.Http.Json;
using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Contracts.Datasets;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Tests.TestAssets;
using FluentAssertions;
using static BODA.VMS.MLOps.Tests.Server.MlopsApiFactory;

namespace BODA.VMS.MLOps.Tests.Server;

/// <summary>
/// 유형별 새 사진 훑기 — 무엇이 "모델이 자신 없어 한 사진" 인가.
///
/// <para>검출 · 분할은 후보가 없거나 최고 점수가 낮은 사진, 분류는 1위 확률이 낮은 사진, 이상탐지는 점수가 문턱에 가까운 사진이다.
/// OCR 은 훑지 않는다. 훑기는 어느 유형에서도 아무것도 담지 않는다 — 사람이 골라 담는다.</para>
/// </summary>
public class ScanByTaskTypeTests : IClassFixture<MlopsApiFactory>
{
    private readonly MlopsApiFactory _f;
    public ScanByTaskTypeTests(MlopsApiFactory f) => _f = f;

    private async Task<(HttpClient Eng, DatasetDto Dataset, ModelVersionDto Version, Guid[] Pool)> ArrangeAsync(
        string stub, TaskType task, string[] classes, int seed)
    {
        var eng = await _f.EngineerAsync();
        var model = await CreateModelAsync(eng, $"sc-{Guid.NewGuid():N}"[..14], task, classes);
        var upload = await UploadVersionAsync(eng, model.Id, OnnxStubs.Bytes(stub), new VersionUploadMeta(Classes: classes));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        var version = (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;
        var dataset = (await (await eng.PostAsJsonAsync("/api/datasets",
            new CreateDatasetRequest($"sc-{Guid.NewGuid():N}"[..14], task, classes), Json)).Content.ReadFromJsonAsync<DatasetDto>(Json))!;
        // 수집 사진 두 장 — 데이터셋에는 담지 않는다
        var pool = await ModelTryTests.UploadImagesAsync(eng, 2, seed: 13000 + seed);
        return (eng, dataset, version, pool);
    }

    private static async Task<ActiveLearningScanResultDto> ScanAsync(HttpClient eng, Guid datasetId, Guid versionId)
    {
        var res = await eng.PostAsJsonAsync($"/api/datasets/{datasetId}/active-learning/scan", new ActiveLearningScanRequest(versionId), Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<ActiveLearningScanResultDto>(Json))!;
    }

    [Fact]
    public async Task 분류는_1위_확률이_낮을수록_애매하고_모델의_답을_한_줄로_보여_준다()
    {
        // 스텁: good 0.665 · other 0.245 · defect 0.090
        var (eng, dataset, version, pool) = await ArrangeAsync(OnnxStubs.ClassifierStub, TaskType.Classification, ["good", "defect", "other"], 0);

        var result = await ScanAsync(eng, dataset.Id, version.Id);

        result.TaskType.Should().Be(TaskType.Classification);
        var item = result.Items.First(i => i.Image.Id == pool[0]);
        item.Detections.Should().BeEmpty("분류는 상자가 없다");
        item.Verdict.Should().Be("good 0.67 · other 0.24");
        item.MaxScore.Should().BeApproximately(0.665, 0.001);
        item.Uncertainty.Should().BeApproximately(0.335, 0.001);

        // 훑기는 아무것도 담지 않는다
        ((await eng.GetFromJsonAsync<DatasetDto>($"/api/datasets/{dataset.Id}", Json))!.Stats?.ImageCount ?? 0).Should().Be(0);

        // 고른 사진만 담고, 그것만 미리 채운다
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest([pool[0]]), Json);
        var filled = (await (await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/prelabel",
            new PrelabelRequest(version.Id, 0.5, 1, [pool[0]]), Json)).Content.ReadFromJsonAsync<PrelabelResultDto>(Json))!;
        (filled.Filled, filled.Annotations).Should().Be((1, 1));
    }

    [Fact]
    public async Task 이상탐지는_점수가_문턱에_가까울수록_애매하다()
    {
        // 스텁: 점수 0.7 · 문턱 0.5
        var (eng, dataset, version, pool) = await ArrangeAsync(OnnxStubs.AnomalyStub, TaskType.Anomaly, ["good", "defect"], 10);

        var result = await ScanAsync(eng, dataset.Id, version.Id);

        var item = result.Items.First(i => i.Image.Id == pool[0]);
        item.Verdict.Should().Be("점수 0.700 → 이상 (문턱 0.50)");
        item.MaxScore.Should().BeApproximately(0.7, 0.001);
        item.Uncertainty.Should().BeApproximately(0.6, 0.001, "문턱에서 0.2 떨어져 있다 — 사전 라벨과 같은 식");
    }

    [Fact]
    public async Task 분할은_검출처럼_상자로_보여_주고_마스크는_싣지_않는다()
    {
        // 스텁: good 0.95 · defect 0.5 · 배경만 높은 질의 하나
        var (eng, dataset, version, pool) = await ArrangeAsync(OnnxStubs.RfdetrSegStub, TaskType.Segmentation, ["good", "defect"], 20);

        var result = await ScanAsync(eng, dataset.Id, version.Id);

        var item = result.Items.First(i => i.Image.Id == pool[0]);
        item.Detections.Select(d => d.ClassName).Should().Equal("good", "defect");
        item.Detections.Should().OnlyContain(d => d.Mask == null, "고르는 화면이라 상자면 충분하다 — 60장의 마스크는 응답을 몇십 MB 로 만든다");
        item.Verdict.Should().BeNull("상자로 말한다");
        item.Uncertainty.Should().BeApproximately(1 - 0.9526, 0.001);
    }

    [Fact]
    public async Task OCR_은_훑지_않고_이유를_말한다()
    {
        var (eng, dataset, version, _) = await ArrangeAsync(OnnxStubs.PpOcrRecReadsStub, TaskType.Ocr, ["text"], 30);

        var res = await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/active-learning/scan", new ActiveLearningScanRequest(version.Id), Json);

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorAsync(res))!.Message.Should().Contain("읽을 자리가 정해져 있지 않습니다");
        ModelTrySupport.SupportsScan(TaskType.Ocr, ModelFormat.PpOcr).Should().BeFalse();
        ModelTrySupport.SupportsPrelabel(TaskType.Ocr, ModelFormat.PpOcr).Should().BeTrue("사전 라벨링은 한다 — 사람이 ROI 로 잘라 담은 사진이 대상이다");
    }
}
