using System.Net;
using System.Net.Http.Json;
using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Contracts.Datasets;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Inference;
using BODA.VMS.MLOps.Core.Labeling;
using BODA.VMS.MLOps.Server.Data;
using BODA.VMS.MLOps.Server.Data.Entities;
using BODA.VMS.MLOps.Tests.TestAssets;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static BODA.VMS.MLOps.Tests.Server.MlopsApiFactory;

namespace BODA.VMS.MLOps.Tests.Server;

/// <summary>
/// 유형별 사전 라벨링 — 모델의 답이 어떤 초안이 되는가.
///
/// <para>초안은 라벨이 아니다: 채워진 사진은 '작업 중' 으로 남고 사람이 마쳐야 판에 담긴다.
/// 그래도 틀린 초안이 그럴듯하게 붙으면 사람이 그것을 승인한다. 그래서 규칙은 자신 없으면 비워 두는 쪽이다.</para>
///
/// <para>스텁 모델은 무엇을 넣어도 같은 답을 낸다 — 여기서 보는 것은 추론이 아니라 "답 → 초안" 이다.
/// 추론이 라인과 같은지는 돌려 보기 · 평가의 실제 모델 시험이 본다.</para>
/// </summary>
public class PrelabelByTaskTypeTests : IClassFixture<MlopsApiFactory>
{
    private readonly MlopsApiFactory _f;
    public PrelabelByTaskTypeTests(MlopsApiFactory f) => _f = f;

    private async Task<(HttpClient Eng, DatasetDto Dataset, ModelVersionDto Version, Guid[] Images)> ArrangeAsync(
        string stub, TaskType task, string[] modelClasses, string[]? datasetClasses = null, int images = 2, int seed = 0)
    {
        var eng = await _f.EngineerAsync();
        var model = await CreateModelAsync(eng, $"pl-{Guid.NewGuid():N}"[..14], task, modelClasses);
        var upload = await UploadVersionAsync(eng, model.Id, OnnxStubs.Bytes(stub), new VersionUploadMeta(Classes: modelClasses));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        var version = (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;
        var dataset = (await (await eng.PostAsJsonAsync("/api/datasets",
            new CreateDatasetRequest($"pl-{Guid.NewGuid():N}"[..14], task, datasetClasses ?? modelClasses), Json))
            .Content.ReadFromJsonAsync<DatasetDto>(Json))!;
        var ids = await ModelTryTests.UploadImagesAsync(eng, images, seed: 12000 + seed);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids), Json);
        return (eng, dataset, version, ids);
    }

    private static async Task<PrelabelResultDto> PrelabelAsync(HttpClient eng, Guid datasetId, Guid versionId, double confidence = 0.25)
    {
        var res = await eng.PostAsJsonAsync($"/api/datasets/{datasetId}/prelabel", new PrelabelRequest(versionId, confidence), Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<PrelabelResultDto>(Json))!;
    }

    private static async Task<ImageLabelsDto> LabelsAsync(HttpClient eng, Guid datasetId, Guid imageId) =>
        (await eng.GetFromJsonAsync<ImageLabelsDto>($"/api/datasets/{datasetId}/images/{imageId}/labels", Json))!;

    private async Task<double?> UncertaintyAsync(Guid datasetId, Guid imageId)
    {
        using var scope = _f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MlopsDbContext>();
        return db.ImageLabelStates.Where(s => s.DatasetId == datasetId && s.ImageId == imageId).Select(s => s.Uncertainty).FirstOrDefault();
    }

    [Fact]
    public async Task 분류는_1위_클래스를_초안으로_붙이고_자신_없으면_비워_둔다()
    {
        // 스텁: good 0.665 · other 0.245 · defect 0.090
        var (eng, dataset, version, ids) = await ArrangeAsync(OnnxStubs.ClassifierStub, TaskType.Classification, ["good", "defect", "other"]);

        // 문턱을 1위 점수보다 높게 — 붙이지 않는다. 그래도 얼마나 애매했는지는 남아 큐의 앞에 온다
        var strict = await PrelabelAsync(eng, dataset.Id, version.Id, confidence: 0.9);
        (strict.Inferred, strict.Annotations).Should().Be((2, 0));
        (await LabelsAsync(eng, dataset.Id, ids[0])).Annotations.Should().BeEmpty();
        (await UncertaintyAsync(dataset.Id, ids[0])).Should().BeApproximately(1 - 0.665, 0.001);

        var filled = await PrelabelAsync(eng, dataset.Id, version.Id, confidence: 0.5);
        (filled.Inferred, filled.Filled, filled.Annotations).Should().Be((2, 2, 2));
        var labels = await LabelsAsync(eng, dataset.Id, ids[0]);
        labels.Annotations.Should().ContainSingle().Which.Should().Match<AnnotationDto>(a => a.Shape == AnnotationShape.Classification && a.ClassName == "good");
        labels.Status.Should().Be(LabelStatus.InProgress, "초안은 사람이 마쳐야 라벨이 된다");

        // 이미 채운 사진은 다시 건드리지 않는다
        (await PrelabelAsync(eng, dataset.Id, version.Id, confidence: 0.5)).Considered.Should().Be(0);
    }

    [Fact]
    public async Task 이상탐지는_정상에만_초안을_붙이고_불량은_종류를_모르면_비워_둔다()
    {
        // 스텁: 점수 0.7 · 문턱 0.5 — 어떤 사진이든 "이상" 이다
        string[] model = ["good", "defect"];

        // 불량 클래스가 여럿 — 어떤 불량인지 모델은 모른다. 비워 둔다
        var (eng, many, version, ids) = await ArrangeAsync(OnnxStubs.AnomalyStub, TaskType.Anomaly, model, ["good", "defect", "scratch"], seed: 10);
        (await PrelabelAsync(eng, many.Id, version.Id)).Annotations.Should().Be(0);
        (await LabelsAsync(eng, many.Id, ids[0])).Annotations.Should().BeEmpty();
        (await UncertaintyAsync(many.Id, ids[0])).Should().BeApproximately(0.6, 0.001, "문턱 0.5 에서 0.2 떨어져 있다 — 1 − 0.2/0.5");

        // 불량 클래스가 하나뿐 — 그것을 붙인다
        var (eng2, single, version2, ids2) = await ArrangeAsync(OnnxStubs.AnomalyStub, TaskType.Anomaly, model, seed: 20);
        (await PrelabelAsync(eng2, single.Id, version2.Id)).Annotations.Should().Be(2);
        (await LabelsAsync(eng2, single.Id, ids2[0])).Annotations.Single().ClassName.Should().Be("defect");
    }

    [Fact]
    public async Task OCR_은_사진_전체를_한_줄로_읽어_사진_전체_상자에_붙인다()
    {
        // 스텁: 언제나 "AB 1" · 신뢰도 0.8
        var (eng, dataset, version, ids) = await ArrangeAsync(OnnxStubs.PpOcrRecReadsStub, TaskType.Ocr, ["text"], seed: 40);

        (await PrelabelAsync(eng, dataset.Id, version.Id, confidence: 0.9)).Annotations.Should().Be(0, "문턱에 못 미치는 읽기는 붙이지 않는다");
        (await UncertaintyAsync(dataset.Id, ids[0])).Should().BeApproximately(0.2, 0.001);

        var filled = await PrelabelAsync(eng, dataset.Id, version.Id, confidence: 0.5);
        filled.Annotations.Should().Be(2);
        filled.Message.Should().BeNull("OCR 은 클래스가 겹치는지를 따지지 않는다");
        var label = (await LabelsAsync(eng, dataset.Id, ids[0])).Annotations.Single();
        (label.Shape, label.ClassName, label.Text).Should().Be((AnnotationShape.Text, "text", "AB 1"));
        (label.X, label.Y, label.W, label.H).Should().Be((0d, 0d, 1d, 1d));
    }

    [Fact]
    public async Task 분할은_인스턴스마다_마스크의_윤곽을_폴리곤으로_붙인다()
    {
        // 스텁: good 0.95 (상자 = 가운데 절반) · defect 0.5 (왼쪽 위) · 배경만 높은 질의 하나
        var (eng, dataset, version, ids) = await ArrangeAsync(OnnxStubs.RfdetrSegStub, TaskType.Segmentation, ["good", "defect"], images: 1, seed: 50);

        var filled = await PrelabelAsync(eng, dataset.Id, version.Id, confidence: 0.6);

        filled.Annotations.Should().Be(1, "문턱 0.6 을 넘는 것은 good 하나다");
        var label = (await LabelsAsync(eng, dataset.Id, ids[0])).Annotations.Single();
        (label.Shape, label.ClassName).Should().Be((AnnotationShape.Polygon, "good"));
        label.Points!.Length.Should().BeGreaterThanOrEqualTo(3);
        label.Points.Should().OnlyContain(p => p[0] >= 0.25 - 1e-6 && p[0] <= 0.75 + 1e-6 && p[1] >= 0.25 - 1e-6 && p[1] <= 0.75 + 1e-6,
            "윤곽은 인스턴스의 상자(가운데 절반) 안에 있다 — 상자 안의 격자 좌표를 사진 좌표로 옮겨야 한다");
    }

    [Fact]
    public async Task YOLO_분할은_결과_처리를_확인하지_않아_거절한다()
    {
        var eng = await _f.EngineerAsync();
        var model = await CreateModelAsync(eng, $"pl-yseg-{Guid.NewGuid():N}"[..14], TaskType.Segmentation, ["a", "b"]);
        var versionId = Guid.NewGuid();
        using (var scope = _f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MlopsDbContext>();
            db.ModelVersions.Add(new ModelVersion
            {
                Id = versionId, ModelId = model.Id, Number = 1, Sha256 = new string('f', 64), ArtifactKey = "models/none.onnx",
                Format = ModelFormat.YoloSeg, ClassesJson = """["a","b"]""", CreatedBy = "test", CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var dataset = (await (await eng.PostAsJsonAsync("/api/datasets",
            new CreateDatasetRequest($"pl-yseg-{Guid.NewGuid():N}"[..14], TaskType.Segmentation, ["a", "b"]), Json))
            .Content.ReadFromJsonAsync<DatasetDto>(Json))!;

        var refused = await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/prelabel", new PrelabelRequest(versionId), Json);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorAsync(refused))!.Message.Should().Contain("YoloSeg");
    }

    // ───────────── 규칙 (순수 계산) ─────────────

    private static readonly string[] Classes = ["good", "defect", "other"];

    [Fact]
    public void 분류_초안은_데이터셋에_없는_이름이면_붙이지_않는다()
    {
        ClassScore[] top = [new(1, 0.9), new(0, 0.1)];
        PrelabelRules.Classification(top, Classes, ["good", "defect"], 0.5).Labels.Single().ClassName.Should().Be("defect");
        // 이름이 다른 모델을 잘못 골랐을 때 조용히 엉뚱한 라벨이 붙지 않게
        PrelabelRules.Classification(top, Classes, ["good", "scratch"], 0.5).Labels.Should().BeEmpty();
        PrelabelRules.Classification([], Classes, Classes, 0.5).Should().Match<PrelabelDraft>(d => d.Labels.Count == 0 && d.Uncertainty == 1);
    }

    [Fact]
    public void 이상탐지_초안은_문턱_아래면_정상이고_문턱에_가까울수록_애매하다()
    {
        var clear = PrelabelRules.Anomaly(0.1, 0.5, ["good", "cap", "pen"]);
        clear.Labels.Single().ClassName.Should().Be("good");
        clear.Uncertainty.Should().BeApproximately(0.2, 1e-9);

        // 문턱 바로 아래 — 정상 초안이 붙지만 큐의 맨 앞에 와야 한다. 놓친 불량이 정상 초안을 달고 있을 수 있는 자리다
        var near = PrelabelRules.Anomaly(0.49, 0.5, ["good", "cap", "pen"]);
        near.Labels.Single().ClassName.Should().Be("good");
        near.Uncertainty.Should().BeGreaterThan(0.95);

        // 문턱과 같으면 이상이다 (라인 도구와 같은 쪽) — 불량 종류가 여럿이면 비워 둔다
        PrelabelRules.Anomaly(0.5, 0.5, ["good", "cap", "pen"]).Labels.Should().BeEmpty();
        PrelabelRules.Anomaly(0.9, 0.5, ["정상", "불량"]).Labels.Single().ClassName.Should().Be("불량");
        // 정상 클래스의 이름은 데이터셋의 것을 쓴다
        PrelabelRules.Anomaly(0.1, 0.5, ["OK", "NG"]).Labels.Single().ClassName.Should().Be("OK");
    }

    [Fact]
    public void OCR_초안은_못_읽었으면_비우고_가장_애매한_것으로_둔다()
    {
        PrelabelRules.Ocr(null, "text", 0.4).Should().Match<PrelabelDraft>(d => d.Labels.Count == 0 && d.Uncertainty == 1);
        PrelabelRules.Ocr(new OcrLine("  ", 0.9), "text", 0.4).Labels.Should().BeEmpty();
        var read = PrelabelRules.Ocr(new OcrLine(" SN-0012 ", 0.93), "text", 0.4);
        read.Labels.Single().Should().Match<LabelAnnotation>(a => a.Text == "SN-0012" && a.Box == new NormBox(0, 0, 1, 1));
        read.Uncertainty.Should().BeApproximately(0.07, 1e-9);
    }

    [Fact]
    public void 분할_초안의_윤곽은_상자_안의_격자에서_사진_좌표로_옮겨진다()
    {
        // 상자 (0.5, 0.25, 0.4, 0.5) 를 20×20 칸으로 — 왼쪽 절반만 찬 마스크
        var mask = new bool[400];
        for (int y = 0; y < 20; y++)
            for (int x = 0; x < 10; x++) mask[y * 20 + x] = true;
        var instance = new SegInstance(new NormBox(0.5, 0.25, 0.4, 0.5), 0, 0.9, mask, 20, 20);

        var draft = PrelabelRules.Segmentation([instance, instance with { ClassIndex = 2 }], Classes, ["good"]);

        draft.Labels.Should().ContainSingle("데이터셋에 없는 클래스(other)의 인스턴스는 버린다");
        var polygon = draft.Labels[0].Polygon!;
        polygon.Min(p => p.X).Should().BeApproximately(0.5, 0.03);
        polygon.Max(p => p.X).Should().BeApproximately(0.7, 0.03, "마스크는 상자의 왼쪽 절반이다");
        polygon.Min(p => p.Y).Should().BeApproximately(0.25, 0.03);
        polygon.Max(p => p.Y).Should().BeApproximately(0.75, 0.03);
        draft.Uncertainty.Should().BeApproximately(0.1, 1e-9);

        PrelabelRules.Segmentation([], Classes, Classes).Uncertainty.Should().Be(1, "아무것도 못 찾은 사진이 가장 애매하다");
    }
}
