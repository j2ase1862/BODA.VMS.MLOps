using System.Net;
using System.Net.Http.Json;
using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Contracts.Datasets;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Tests.TestAssets;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static BODA.VMS.MLOps.Tests.Server.MlopsApiFactory;

namespace BODA.VMS.MLOps.Tests.Server;

/// <summary>
/// 평가 — 모델 버전을 굳은 판의 시험 사진에 돌려 정답과 견준다.
///
/// <para>스텁 모델은 무엇을 넣어도 같은 답을 낸다 (분류: 로짓 (2,0,1) → 첫 클래스, OCR: "AB 1" · 신뢰도 0.8).
/// 그래서 여기서 보는 것은 추론이 아니라 채점이다 — 어느 사진을, 어느 정답과, 어떻게 세는가.
/// 추론이 라인과 같은 답을 내는지는 실제 모델 시험(<c>PpOcrTryInferenceTests</c> 등)이 본다.</para>
/// </summary>
public class EvaluationApiTests : IClassFixture<MlopsApiFactory>
{
    private readonly MlopsApiFactory _f;
    public EvaluationApiTests(MlopsApiFactory f) => _f = f;

    private static async Task<ModelVersionDto> VersionAsync(HttpClient eng, string stub, TaskType task, string[] classes)
    {
        var model = await CreateModelAsync(eng, $"ev-{Guid.NewGuid():N}"[..14], task, classes);
        var upload = await UploadVersionAsync(eng, model.Id, OnnxStubs.Bytes(stub), new VersionUploadMeta(Classes: classes));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        return (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;
    }

    private static async Task<DatasetDto> DatasetAsync(HttpClient eng, TaskType task, string[] classes) =>
        (await (await eng.PostAsJsonAsync("/api/datasets", new CreateDatasetRequest($"ev-{Guid.NewGuid():N}"[..14], task, classes), Json))
            .Content.ReadFromJsonAsync<DatasetDto>(Json))!;

    private static async Task LabelAsync(HttpClient eng, Guid datasetId, Guid imageId, params AnnotationDto[] labels) =>
        (await eng.PutAsJsonAsync($"/api/datasets/{datasetId}/images/{imageId}/labels", new SaveLabelsRequest(labels, true), Json))
            .EnsureSuccessStatusCode();

    private static async Task SplitAsync(HttpClient eng, Guid datasetId, DatasetSplit to, params Guid[] ids) =>
        (await eng.PostAsJsonAsync($"/api/datasets/{datasetId}/split", new SetSplitRequest(ids, to), Json)).EnsureSuccessStatusCode();

    private static async Task<DatasetVersionDto> SnapshotAsync(HttpClient eng, Guid datasetId)
    {
        var res = await eng.PostAsJsonAsync($"/api/datasets/{datasetId}/versions", new CreateSnapshotRequest(), Json);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<DatasetVersionDto>(Json))!;
    }

    /// <summary>평가를 걸고 끝날 때까지 기다린다 — 서버 안의 대기열에서 돈다</summary>
    private static async Task<EvaluationDetailDto> EvaluateAsync(HttpClient eng, Guid versionId, Guid datasetVersionId, DatasetSplit split = DatasetSplit.Test)
    {
        var res = await eng.PostAsJsonAsync($"/api/model-versions/{versionId}/evaluations", new CreateEvaluationRequest(datasetVersionId, split), Json);
        res.StatusCode.Should().Be(HttpStatusCode.Accepted, await res.Content.ReadAsStringAsync());
        var queued = (await res.Content.ReadFromJsonAsync<EvaluationDto>(Json))!;
        return await WaitAsync(eng, queued.Id);
    }

    private static async Task<EvaluationDetailDto> WaitAsync(HttpClient eng, Guid runId)
    {
        for (int i = 0; i < 300; i++)
        {
            var detail = (await eng.GetFromJsonAsync<EvaluationDetailDto>($"/api/evaluations/{runId}", Json))!;
            if (detail.Run.State is EvaluationState.Succeeded or EvaluationState.Failed) return detail;
            await Task.Delay(100);
        }
        throw new TimeoutException("평가가 30초 안에 끝나지 않았습니다");
    }

    [Fact]
    public async Task 분류는_시험_사진만_판에_굳은_라벨로_채점한다()
    {
        var eng = await _f.EngineerAsync();
        string[] classes = ["good", "defect", "other"];
        var version = await VersionAsync(eng, OnnxStubs.ClassifierStub, TaskType.Classification, classes);   // 언제나 "good"
        var dataset = await DatasetAsync(eng, TaskType.Classification, classes);
        var ids = await ModelTryTests.UploadImagesAsync(eng, 6, seed: 9600);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids), Json);
        // 학습 2 (둘 다 defect — 채점에 섞이면 정확도가 떨어진다) · 검증 1 (defect) · 시험 3 (good · good · defect)
        string[] truth = ["defect", "defect", "defect", "good", "good", "defect"];
        for (int i = 0; i < ids.Length; i++)
            await LabelAsync(eng, dataset.Id, ids[i], new AnnotationDto(AnnotationShape.Classification, truth[i]));
        await SplitAsync(eng, dataset.Id, DatasetSplit.Val, ids[2]);
        await SplitAsync(eng, dataset.Id, DatasetSplit.Test, ids[3], ids[4], ids[5]);
        var frozen = await SnapshotAsync(eng, dataset.Id);

        // 판을 뜬 뒤 라벨을 고친다 — 그 판의 정답은 그대로여야 한다 (같은 판은 언제 돌려도 같은 답)
        await LabelAsync(eng, dataset.Id, ids[5], new AnnotationDto(AnnotationShape.Classification, "good"));

        var detail = await EvaluateAsync(eng, version.Id, frozen.Id);

        detail.Run.State.Should().Be(EvaluationState.Succeeded, detail.Run.Error);
        (detail.Run.Total, detail.Run.Done, detail.Run.Split, detail.Run.TaskType).Should().Be((3, 3, DatasetSplit.Test, TaskType.Classification));
        detail.Run.Metrics["accuracy"].Should().BeApproximately(2 / 3d, 1e-9);
        detail.Run.Metrics["recall:defect"].Should().Be(0, "시험의 불량 1장을 good 이라고 했다");
        detail.Run.Metrics["recall:good"].Should().Be(1);
        detail.Run.Headline.Should().Contain("2/3장");

        var result = detail.Result!;
        result.Classes.Should().Equal(classes);
        result.Confusion![0].Should().Equal(2, 0, 0);
        result.Confusion[1].Should().Equal(1, 0, 0);
        result.PerClass!.Single(c => c.Name == "defect").Precision.Should().BeNull();
        result.Items.Should().HaveCount(3);
        // 틀린 것이 맨 앞
        result.Items[0].Should().Match<EvaluationItemDto>(i => i.ImageId == ids[5] && i.Expected == "defect" && i.Predicted == "good" && !i.Correct);
        result.Items[0].Score.Should().BeApproximately(Math.Exp(2) / (Math.Exp(2) + 1 + Math.Exp(1)), 1e-3);

        // 검증으로도 돌릴 수 있다 — 그 숫자는 모델이 본 사진의 것이다
        var val = await EvaluateAsync(eng, version.Id, frozen.Id, DatasetSplit.Val);
        (val.Run.Total, val.Run.Metrics["accuracy"]).Should().Be((1, 0d));

        // 목록은 새것이 위
        var list = (await eng.GetFromJsonAsync<List<EvaluationDto>>($"/api/model-versions/{version.Id}/evaluations", Json))!;
        list.Select(r => r.Split).Should().BeEquivalentTo([DatasetSplit.Val, DatasetSplit.Test]);
        list.Should().OnlyContain(r => r.DatasetVersionName == frozen.Name && r.ModelVersionNumber == version.Number);
    }

    [Fact]
    public async Task OCR_은_글자_상자마다_읽어_줄_정확도와_글자_오류율을_낸다()
    {
        var eng = await _f.EngineerAsync();
        var version = await VersionAsync(eng, OnnxStubs.PpOcrRecReadsStub, TaskType.Ocr, ["text"]);   // 언제나 "AB 1"
        var dataset = await DatasetAsync(eng, TaskType.Ocr, ["text"]);
        var ids = await ModelTryTests.UploadImagesAsync(eng, 3, seed: 9700);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids), Json);
        await LabelAsync(eng, dataset.Id, ids[0], new AnnotationDto(AnnotationShape.Text, "text", 0.1, 0.1, 0.6, 0.2, Text: "ZZZZ"));   // 학습
        await LabelAsync(eng, dataset.Id, ids[1],
            new AnnotationDto(AnnotationShape.Text, "text", 0.1, 0.1, 0.6, 0.2, Text: "AB 1"),
            new AnnotationDto(AnnotationShape.Text, "text", 0.1, 0.6, 0.6, 0.2, Text: "AB 7"));
        await LabelAsync(eng, dataset.Id, ids[2], new AnnotationDto(AnnotationShape.Text, "text", 0.2, 0.2, 0.5, 0.3, Text: "AB 1"));
        await SplitAsync(eng, dataset.Id, DatasetSplit.Test, ids[1], ids[2]);
        var frozen = await SnapshotAsync(eng, dataset.Id);

        var detail = await EvaluateAsync(eng, version.Id, frozen.Id);

        detail.Run.State.Should().Be(EvaluationState.Succeeded, detail.Run.Error);
        detail.Run.Total.Should().Be(2, "진행은 사진 수로 센다");
        detail.Run.Metrics["lines"].Should().Be(3);
        detail.Run.Metrics["lineAccuracy"].Should().BeApproximately(2 / 3d, 1e-9);
        detail.Run.Metrics["charErrorRate"].Should().BeApproximately(1 / 12d, 1e-9);
        detail.Run.Headline.Should().Contain("2/3줄");

        var result = detail.Result!;
        result.CharPairs.Should().Equal(new EvaluationCharPairDto("7", "1", 1));
        var wrong = result.Items[0];
        (wrong.ImageId, wrong.Expected, wrong.Predicted, wrong.Correct).Should().Be((ids[1], "AB 7", "AB 1", false));
        (wrong.X, wrong.Y, wrong.W, wrong.H).Should().Be((0.1, 0.6, 0.6, 0.2));
        wrong.Score.Should().BeApproximately(0.8, 1e-4);
        result.Items.Skip(1).Should().OnlyContain(i => i.Correct);
    }

    [Fact]
    public async Task 검출은_판에_굳은_상자와_짝을_지어_놓침과_헛검출을_센다()
    {
        // 스텁은 어떤 사진에도 같은 상자를 낸다. 먼저 한 번 돌려 그 상자를 알아내고, 그것으로 정답을 만들어 채점이 맞는지 본다.
        var eng = await _f.EngineerAsync();
        string[] classes = ["good", "defect"];
        var version = await VersionAsync(eng, OnnxStubs.DeployWithMeta, TaskType.Detection, classes);
        version.Format.Should().Be(ModelFormat.DFine);
        var ids = await ModelTryTests.UploadImagesAsync(eng, 3, seed: 9950);

        async Task<EvaluationDetailDto> RunAsync(Func<Guid, Task> label)
        {
            var dataset = await DatasetAsync(eng, TaskType.Detection, classes);
            await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids, DatasetSplit.Test), Json);
            await label(dataset.Id);
            // 라벨이 없는 사진도 담는다 (배경 샘플) — 거기서 나온 상자는 전부 헛검출이어야 한다
            var res = await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/versions", new CreateSnapshotRequest(IncludeUnlabeled: true), Json);
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            var detail = await EvaluateAsync(eng, version.Id, (await res.Content.ReadFromJsonAsync<DatasetVersionDto>(Json))!.Id);
            detail.Run.State.Should().Be(EvaluationState.Succeeded, detail.Run.Error);
            return detail;
        }

        // 1) 정답 하나를 모델이 아무것도 내지 않는 구석에 둔다 — 그 하나는 놓침, 모델 상자는 전부 헛검출
        var first = await RunAsync(ds => LabelAsync(eng, ds, ids[0], new AnnotationDto(AnnotationShape.Box, "good", 0.97, 0.97, 0.02, 0.02)));
        var result = first.Result!;
        (result.Confidence, result.ScoreFloor, result.NmsIou).Should().Be((0.25, 0.05, 0.45));
        result.Images.Should().HaveCount(3);
        result.Images!.SelectMany(i => i.Found).Should().OnlyContain(b => b.Score >= 0.05 && b.X >= 0 && b.X + b.W <= 1.0001);
        var stub = result.Images!.First(i => i.ImageId == ids[0]).Found.Where(b => b.Score >= 0.25).ToList();
        stub.Should().NotBeEmpty("스텁이 문턱 위의 상자를 내야 이 시험이 뜻이 있다");
        int k = stub.Count;
        (first.Run.Metrics["objects"], first.Run.Metrics["missed"], first.Run.Metrics["false"]).Should().Be((1d, 1d, 3d * k));
        (first.Run.Metrics["imagesWithMiss"], first.Run.Metrics["imagesWithFalse"], first.Run.Metrics["recall"]).Should().Be((1d, 3d, 0d));
        first.Run.Metrics["mAP50"].Should().Be(0);
        first.Run.Headline.Should().Contain("물체 1개 중 놓침 1개").And.Contain($"헛검출 {3 * k}개");
        result.Images![0].ImageId.Should().Be(ids[0], "놓친 것이 있는 사진이 맨 앞");
        result.Images[0].Truth.Should().ContainSingle().Which.Score.Should().BeNull("정답 상자에는 점수가 없다");

        // 2) 모델이 낸 그대로를 정답으로 — 첫 장은 전부 맞고, 둘째 장은 상자 하나의 클래스만 바꾼다, 셋째 장은 정답 없음
        AnnotationDto Box(EvaluationBoxDto b, string? cls = null) => new(AnnotationShape.Box, cls ?? b.ClassName, b.X, b.Y, b.W, b.H);
        string Other(string cls) => cls == "good" ? "defect" : "good";
        var second = await RunAsync(async ds =>
        {
            await LabelAsync(eng, ds, ids[0], stub.Select(b => Box(b)).ToArray());
            await LabelAsync(eng, ds, ids[1], stub.Select((b, i) => Box(b, i == 0 ? Other(b.ClassName) : null)).ToArray());
        });
        (second.Run.Metrics["objects"], second.Run.Metrics["missed"], second.Run.Metrics["false"]).Should().Be((2d * k, 1d, 1d + k),
            "클래스가 틀리면 자리가 맞아도 정답은 놓침 · 상자는 헛검출이고, 정답 없는 사진의 상자는 전부 헛검출이다");
        second.Run.Metrics["recall"].Should().BeApproximately((2d * k - 1) / (2 * k), 1e-9);
        second.Run.Metrics["meanIou"].Should().BeGreaterThan(0.99);
        second.Run.Metrics.Should().ContainKey("mAP50");

        // 화면은 결과에 남은 상자로 문턱을 움직여 다시 센다 — 같은 문턱이면 서버가 낸 대표 숫자와 같아야 한다
        var again = BODA.VMS.MLOps.Core.Evaluation.DetectionMetrics.Build(classes,
            BODA.VMS.MLOps.Client.Shared.EvaluationView.ToEvalImages(second.Result!), second.Result!.Confidence!.Value);
        (again.Missed, again.False).Should().Be(((int)second.Run.Metrics["missed"], (int)second.Run.Metrics["false"]));
        again.MeanAveragePrecision.Should().Be(second.Run.Metrics["mAP50"]);
    }

    [Fact]
    public async Task 이상탐지는_정상_클래스가_아니면_이상으로_보고_놓침과_과검을_센다()
    {
        // 스텁은 어떤 사진에도 점수 0.7 을 낸다 (모델에 새긴 문턱 0.5) — 전부 "이상" 이다
        var eng = await _f.EngineerAsync();
        string[] classes = ["good", "scratch", "dent"];
        var version = await VersionAsync(eng, OnnxStubs.AnomalyStub, TaskType.Anomaly, classes);
        var dataset = await DatasetAsync(eng, TaskType.Anomaly, classes);
        var ids = await ModelTryTests.UploadImagesAsync(eng, 5, seed: 9970);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids), Json);
        string[] truth = ["good", "good", "good", "scratch", "dent"];
        for (int i = 0; i < ids.Length; i++)
            await LabelAsync(eng, dataset.Id, ids[i], new AnnotationDto(AnnotationShape.Classification, truth[i]));
        await SplitAsync(eng, dataset.Id, DatasetSplit.Test, ids[1], ids[2], ids[3], ids[4]);   // ids[0] 은 학습
        var frozen = await SnapshotAsync(eng, dataset.Id);

        var detail = await EvaluateAsync(eng, version.Id, frozen.Id);

        detail.Run.State.Should().Be(EvaluationState.Succeeded, detail.Run.Error);
        var m = detail.Run.Metrics;
        (m["threshold"], m["normals"], m["anomalies"], m["missed"], m["overkill"]).Should().Be((0.5, 2d, 2d, 0d, 2d));
        (m["recall"], m["overkillRate"], m["auroc"]).Should().Be((1d, 1d, 0.5), "점수가 전부 같으면 정상과 이상을 가르지 못한다");
        detail.Run.Headline.Should().Contain("이상 2장 중 놓침 0장").And.Contain("정상 2장 중 과검 2장");

        var result = detail.Result!;
        result.Threshold.Should().Be(0.5);
        result.Items.Should().HaveCount(4).And.OnlyContain(i => i.Predicted == "anomaly" && Math.Abs(i.Score - 0.7) < 1e-4);
        result.Items.Take(2).Should().OnlyContain(i => i.Expected == "good" && !i.Correct, "틀린 것(과검)이 앞에 온다");
        result.Items.Skip(2).Should().OnlyContain(i => i.Correct);

        // 화면은 문턱을 움직여 같은 식으로 다시 센다 — 0.7 을 넘기면 전부 정상으로 뒤집힌다
        var raised = BODA.VMS.MLOps.Core.Evaluation.AnomalyMetrics.Build(result.Items.Select(i => (i.Expected, i.Score)), 0.71);
        (raised.Missed, raised.Overkill).Should().Be((2, 0));
    }

    [Fact]
    public async Task 분할은_윤곽을_감싼_상자로_짝을_짓고_마스크_겹침을_따로_낸다()
    {
        // 스텁: good 0.95 (상자 = 가운데 절반, 마스크 = 가운데) · defect 0.5 (왼쪽 위) · 배경만 높은 질의 하나 (물체가 아니다)
        var eng = await _f.EngineerAsync();
        string[] classes = ["good", "defect"];
        var version = await VersionAsync(eng, OnnxStubs.RfdetrSegStub, TaskType.Segmentation, classes);
        version.Format.Should().Be(ModelFormat.RfdetrSeg);
        var dataset = await DatasetAsync(eng, TaskType.Segmentation, classes);
        var ids = await ModelTryTests.UploadImagesAsync(eng, 1, seed: 9990);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids, DatasetSplit.Test), Json);
        // 사람이 그린 윤곽: 가운데 절반을 덮는 네모 (good). defect 는 그리지 않았다 — 모델이 내면 헛검출이다
        await LabelAsync(eng, dataset.Id, ids[0], new AnnotationDto(AnnotationShape.Polygon, "good",
            Points: [[0.25, 0.25], [0.75, 0.25], [0.75, 0.75], [0.25, 0.75]]));
        var frozen = await SnapshotAsync(eng, dataset.Id);

        var detail = await EvaluateAsync(eng, version.Id, frozen.Id);

        detail.Run.State.Should().Be(EvaluationState.Succeeded, detail.Run.Error);
        var m = detail.Run.Metrics;
        (m["confidence"], m["objects"], m["missed"], m["false"]).Should().Be((0.5, 1d, 0d, 1d), "defect 0.5 는 문턱(0.5)과 같아 인스턴스다");
        m["meanIou"].Should().BeApproximately(1, 1e-3);
        m["meanMaskIou"].Should().BeInRange(0.2, 1, "마스크는 상자보다 작다 — 상자가 맞아도 겹침은 1 이 아니다");
        detail.Run.Headline.Should().Contain("마스크 겹침");

        var image = detail.Result!.Images!.Single();
        detail.Result.NmsIou.Should().BeNull("RF-DETR 은 런타임도 겹친 것을 거르지 않는다");
        image.Truth.Should().ContainSingle().Which.Should().Match<EvaluationBoxDto>(b => b.ClassName == "good" && b.X == 0.25 && b.W == 0.5);
        image.Found.Select(b => b.ClassName).Should().Equal("good", "defect");
        image.Found[0].MaskIou.Should().Be(Math.Round(m["meanMaskIou"], 4));
        image.Found[1].MaskIou.Should().BeNull("짝이 없는 인스턴스는 견줄 윤곽이 없다");

        // 화면의 식으로 문턱을 올려 다시 세면 defect 가 빠진다
        var raised = BODA.VMS.MLOps.Core.Evaluation.DetectionMetrics.Build(classes,
            BODA.VMS.MLOps.Client.Shared.EvaluationView.ToEvalImages(detail.Result), 0.6);
        (raised.Missed, raised.False).Should().Be((0, 0));
        BODA.VMS.MLOps.Client.Shared.EvaluationView.MeanMaskIou(detail.Result, raised).Should().Be(image.Found[0].MaskIou);
    }

    /// <summary>
    /// "AB 1" 을 읽는 스텁의 마지막 시간 칸을 '1'(칸 3)에서 'B'(칸 2)로 옮긴 것 — "AB B" 라고 읽는다.
    /// 상수 텐서의 마지막 줄(0, 0, 0, 1, 0)을 (0, 0, 1, 0, 0)으로 바꾼다. 길이가 같아 그래프는 그대로다.
    /// </summary>
    private static byte[] ReadsLastAsB()
    {
        var onnx = OnnxStubs.Bytes(OnnxStubs.PpOcrRecReadsStub);
        byte[] row = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x80, 0x3F, 0, 0, 0, 0];
        int at = -1;
        for (int i = 0; i + row.Length <= onnx.Length; i++)
            if (onnx.AsSpan(i, row.Length).SequenceEqual(row)) at = i;
        at.Should().BeGreaterThan(0, "스텁의 상수 텐서에서 마지막 줄을 찾아야 한다");
        (onnx[at + 8], onnx[at + 9], onnx[at + 10], onnx[at + 11]) = (0, 0, 0x80, 0x3F);
        (onnx[at + 12], onnx[at + 13], onnx[at + 14], onnx[at + 15]) = (0, 0, 0, 0);
        return onnx;
    }

    [Fact]
    public async Task 운영_버전과_같은_판으로_견줘_운영은_맞혔는데_이_버전이_틀린_것을_센다()
    {
        // v1(운영) 은 언제나 "AB 1" 이라고 읽고, v2(후보) 는 마지막 글자를 B 로 읽는다 ("AB B")
        var eng = await _f.EngineerAsync();
        var admin = await _f.AdminAsync();
        var model = await CreateModelAsync(eng, $"ev-cmp-{Guid.NewGuid():N}"[..14], TaskType.Ocr, ["text"]);
        async Task<ModelVersionDto> UploadAsync(byte[] onnx)
        {
            var res = await UploadVersionAsync(eng, model.Id, onnx);
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            return (await res.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;
        }
        var production = await UploadAsync(OnnxStubs.Bytes(OnnxStubs.PpOcrRecReadsStub));
        var candidate = await UploadAsync(ReadsLastAsB());

        var dataset = await DatasetAsync(eng, TaskType.Ocr, ["text"]);
        var ids = await ModelTryTests.UploadImagesAsync(eng, 1, seed: 9995);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids, DatasetSplit.Test), Json);
        await LabelAsync(eng, dataset.Id, ids[0],
            new AnnotationDto(AnnotationShape.Text, "text", 0.1, 0.1, 0.6, 0.2, Text: "AB 1"),    // 운영은 맞히고 후보는 틀린다
            new AnnotationDto(AnnotationShape.Text, "text", 0.1, 0.4, 0.6, 0.2, Text: "AB B"),    // 운영은 틀리고 후보는 맞힌다
            new AnnotationDto(AnnotationShape.Text, "text", 0.1, 0.7, 0.6, 0.2, Text: "AB 7"));   // 둘 다 틀린다
        var frozen = await SnapshotAsync(eng, dataset.Id);

        Task<EvaluationComparisonDto?> CompareAsync(Guid runId) => eng.GetFromJsonAsync<EvaluationComparisonDto>($"/api/evaluations/{runId}/comparison", Json);
        Task<EvaluationSummaryDto?> SummaryAsync(Guid versionId) => eng.GetFromJsonAsync<EvaluationSummaryDto>($"/api/model-versions/{versionId}/evaluation-summary", Json);

        // 평가한 적이 없는 버전 — 승격 창은 그 사실을 알려 준다 (막지는 않는다)
        (await SummaryAsync(candidate.Id))!.Latest.Should().BeNull();

        var mine = await EvaluateAsync(eng, candidate.Id, frozen.Id);
        mine.Run.State.Should().Be(EvaluationState.Succeeded, mine.Run.Error);
        mine.Run.Metrics["lineAccuracy"].Should().BeApproximately(1 / 3d, 1e-9);

        // 운영 버전이 아직 없다 — 견줄 대상이 없다
        (await CompareAsync(mine.Run.Id))!.BaselineVersionNumber.Should().BeNull();

        (await eng.PostAsJsonAsync($"/api/model-versions/{production.Id}/promote", new PromoteRequest(ModelStage.Staging), Json)).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync($"/api/model-versions/{production.Id}/promote", new PromoteRequest(ModelStage.Production), Json)).EnsureSuccessStatusCode();

        // 운영 버전은 있는데 같은 판으로 평가한 적이 없다 — 대상만 알려 준다. 서버가 알아서 돌리지 않는다
        var pending = (await CompareAsync(mine.Run.Id))!;
        (pending.BaselineVersionId, pending.BaselineVersionNumber, pending.BaselineRun, pending.Compared).Should().Be((production.Id, production.Number, null, 0));
        (await eng.GetFromJsonAsync<List<EvaluationDto>>($"/api/model-versions/{production.Id}/evaluations", Json))!.Should().BeEmpty();

        var theirs = await EvaluateAsync(eng, production.Id, frozen.Id);
        theirs.Run.Metrics["lineAccuracy"].Should().BeApproximately(1 / 3d, 1e-9, "줄 정확도는 두 버전이 같다 — 점수만 보면 차이가 없다");

        var compared = (await CompareAsync(mine.Run.Id))!;
        compared.BaselineRun!.Id.Should().Be(theirs.Run.Id);
        (compared.Compared, compared.Regressed, compared.Fixed, compared.BothWrong).Should().Be((3, 1, 1, 1));
        var regressed = compared.RegressedItems.Should().ContainSingle().Subject;
        (regressed.ImageId, regressed.Candidate, regressed.Baseline).Should().Be((ids[0], "정답 AB 1 → AB B", "정답 AB 1 → AB 1"));

        // 승격 창의 한 줄에 같은 것이 담긴다
        var summary = (await SummaryAsync(candidate.Id))!;
        summary.Latest!.Id.Should().Be(mine.Run.Id);
        summary.Comparison!.Regressed.Should().Be(1);
        BODA.VMS.MLOps.Client.Shared.EvaluationView.PromotionNote(summary).Should().Match<(bool Warn, string Text)>(n =>
            n.Warn && n.Text.Contains("운영은 맞혔는데 이 버전이 틀린 것 1개"));

        // 운영 버전 자신은 견줄 대상이 없다
        (await CompareAsync(theirs.Run.Id))!.BaselineVersionNumber.Should().BeNull();

        // 그 한 줄이 있어도 승격은 된다 — 막지 않는다
        (await eng.PostAsJsonAsync($"/api/model-versions/{candidate.Id}/promote", new PromoteRequest(ModelStage.Staging), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var labeler = await _f.ClientAsAsync("labeler-cmp", "Labeler");
        (await labeler.GetAsync($"/api/evaluations/{mine.Run.Id}/comparison")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await labeler.GetAsync($"/api/model-versions/{candidate.Id}/evaluation-summary")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task 채점할_수_없는_요청은_이유를_말하며_거절한다()
    {
        var eng = await _f.EngineerAsync();
        string[] classes = ["good", "defect", "other"];
        var version = await VersionAsync(eng, OnnxStubs.ClassifierStub, TaskType.Classification, classes);
        var dataset = await DatasetAsync(eng, TaskType.Classification, classes);
        var ids = await ModelTryTests.UploadImagesAsync(eng, 2, seed: 9800);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids), Json);
        foreach (var id in ids) await LabelAsync(eng, dataset.Id, id, new AnnotationDto(AnnotationShape.Classification, "good"));
        var noTest = await SnapshotAsync(eng, dataset.Id);   // 둘 다 학습

        async Task<string> RefusedAsync(Guid versionId, CreateEvaluationRequest req, HttpStatusCode code = HttpStatusCode.BadRequest)
        {
            var res = await eng.PostAsJsonAsync($"/api/model-versions/{versionId}/evaluations", req, Json);
            res.StatusCode.Should().Be(code, await res.Content.ReadAsStringAsync());
            return (await ErrorAsync(res))!.Message;
        }

        // 시험 사진이 없는 판 — 어떻게 만드는지까지 말한다
        (await RefusedAsync(version.Id, new CreateEvaluationRequest(noTest.Id))).Should().Contain("시험 사진이 없습니다").And.Contain("자동 분할");
        // 학습 사진으로는 채점하지 않는다
        (await RefusedAsync(version.Id, new CreateEvaluationRequest(noTest.Id, DatasetSplit.Train))).Should().Contain("학습 사진으로는 채점하지 않습니다");
        // 유형이 다른 판
        var ocr = await DatasetAsync(eng, TaskType.Ocr, ["text"]);
        var ocrIds = await ModelTryTests.UploadImagesAsync(eng, 1, seed: 9810);
        await eng.PostAsJsonAsync($"/api/datasets/{ocr.Id}/images", new AddImagesRequest(ocrIds, DatasetSplit.Test), Json);
        await LabelAsync(eng, ocr.Id, ocrIds[0], new AnnotationDto(AnnotationShape.Text, "text", 0.1, 0.1, 0.6, 0.2, Text: "A"));
        var ocrVersion = await SnapshotAsync(eng, ocr.Id);
        (await RefusedAsync(version.Id, new CreateEvaluationRequest(ocrVersion.Id))).Should().Contain("Ocr");
        // 밖에서 올린 판 — 사진별 정답이 서버에 없다
        var uploaded = await UploadDatasetAsync(eng, $"ev-up-{Guid.NewGuid():N}"[..14], TaskType.Classification, "imagefolder");
        (await RefusedAsync(version.Id, new CreateEvaluationRequest(uploaded.Id))).Should().Contain("밖에서 올린");
        // 아직 채점을 확인하지 않은 규약 (YOLO 분할) — 그럴듯한 숫자를 내느니 거절한다. 거절은 모델 파일을 열기 전에
        var segModel = await CreateModelAsync(eng, $"ev-yseg-{Guid.NewGuid():N}"[..14], TaskType.Segmentation, ["a", "b"]);
        var unsupported = new { Id = Guid.NewGuid() };
        using (var scope = _f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BODA.VMS.MLOps.Server.Data.MlopsDbContext>();
            db.ModelVersions.Add(new BODA.VMS.MLOps.Server.Data.Entities.ModelVersion
            {
                Id = unsupported.Id, ModelId = segModel.Id, Number = 1, Sha256 = new string('e', 64), ArtifactKey = "models/none.onnx",
                Format = ModelFormat.YoloSeg, ClassesJson = """["a","b"]""", CreatedBy = "test", CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        (await RefusedAsync(unsupported.Id, new CreateEvaluationRequest(noTest.Id))).Should().Contain("아직 평가할 수 없습니다");
        // 없는 것
        await RefusedAsync(Guid.NewGuid(), new CreateEvaluationRequest(noTest.Id), HttpStatusCode.NotFound);
        await RefusedAsync(version.Id, new CreateEvaluationRequest(Guid.NewGuid()), HttpStatusCode.NotFound);

        // 평가는 승격을 정하는 사람이 돌린다
        var labeler = await _f.ClientAsAsync("labeler-ev", "Labeler");
        (await labeler.PostAsJsonAsync($"/api/model-versions/{version.Id}/evaluations", new CreateEvaluationRequest(noTest.Id), Json))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await labeler.GetAsync($"/api/model-versions/{version.Id}/evaluations")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task 평가는_판을_붙잡고_모델_버전을_지우면_함께_지워진다()
    {
        var eng = await _f.EngineerAsync();
        string[] classes = ["good", "defect", "other"];
        var version = await VersionAsync(eng, OnnxStubs.ClassifierStub, TaskType.Classification, classes);
        var dataset = await DatasetAsync(eng, TaskType.Classification, classes);
        var ids = await ModelTryTests.UploadImagesAsync(eng, 2, seed: 9900);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids, DatasetSplit.Test), Json);
        foreach (var id in ids) await LabelAsync(eng, dataset.Id, id, new AnnotationDto(AnnotationShape.Classification, "good"));
        var frozen = await SnapshotAsync(eng, dataset.Id);
        var first = await EvaluateAsync(eng, version.Id, frozen.Id);
        var second = await EvaluateAsync(eng, version.Id, frozen.Id);
        first.Run.Metrics["accuracy"].Should().Be(1);

        // 판이 없어지면 그 점수가 어느 사진으로 나온 것인지 되짚을 수 없다
        var blocked = await eng.DeleteAsync($"/api/dataset-versions/{frozen.Id}");
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorAsync(blocked))!.Message.Should().Contain("평가");

        // 평가 하나를 지운다
        (await eng.DeleteAsync($"/api/evaluations/{first.Run.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await eng.GetAsync($"/api/evaluations/{first.Run.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await eng.DeleteAsync($"/api/dataset-versions/{frozen.Id}")).StatusCode.Should().Be(HttpStatusCode.Conflict, "하나가 더 남았다");

        // 모델 버전을 지우면 남은 평가도 함께 가고, 판이 풀린다
        (await eng.DeleteAsync($"/api/model-versions/{version.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await eng.GetAsync($"/api/evaluations/{second.Run.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await eng.DeleteAsync($"/api/dataset-versions/{frozen.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
