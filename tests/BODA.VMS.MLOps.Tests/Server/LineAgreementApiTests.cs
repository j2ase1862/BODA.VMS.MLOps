using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BODA.VMS.MLOps.Contracts.Datasets;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Tests.TestAssets;
using FluentAssertions;
using SkiaSharp;
using VMS.Core.Services;
using static BODA.VMS.MLOps.Tests.Server.MlopsApiFactory;

namespace BODA.VMS.MLOps.Tests.Server;

/// <summary>
/// 라인 판정과 사람 판정 견주기 — 라인이 올린 사진의 <c>verdict:</c> · <c>mv:</c> 태그와, 그 사진을 사람이 라벨링해 낸 판정.
///
/// <para>모니터링의 불량률은 정답률이 아니다. 사람이 라벨링한 사진에 대해서만 "라인이 틀렸다" 를 말할 수 있고,
/// 무엇을 사람 판정으로 읽는지(분류 · 이상탐지의 마친 라벨, 잘라 만든 사진의 라벨은 원본의 것)가 이 숫자의 뜻을 정한다.</para>
/// </summary>
public class LineAgreementApiTests : IClassFixture<MlopsApiFactory>
{
    private readonly MlopsApiFactory _f;
    public LineAgreementApiTests(MlopsApiFactory f) => _f = f;

    /// <summary>라인이 사진 한 장을 올린다 — VMS 의 LineNgImageUploader 가 보내는 것과 같은 꼴 (태그는 쉼표로 이어서)</summary>
    private static async Task<Guid> LineUploadAsync(HttpClient line, int seed, params string[] tags)
    {
        using var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(DataManagementApiTests.MakePng(96, 72, SKColors.DimGray, seed));
        part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(part, "files", $"line-{seed}.png");
        form.Add(new StringContent("LINE-A"), "lineId");
        form.Add(new StringContent(string.Join(",", tags)), "tags");
        var res = await line.PostAsync("/api/images/line-ng", form);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<ImageUploadBatchDto>(Json))!.Results.Single().Image.Id;
    }

    private static async Task<DatasetDto> DatasetAsync(HttpClient eng, TaskType task, string[] classes) =>
        (await (await eng.PostAsJsonAsync("/api/datasets", new CreateDatasetRequest($"la-{Guid.NewGuid():N}"[..14], task, classes), Json))
            .Content.ReadFromJsonAsync<DatasetDto>(Json))!;

    private static async Task LabelAsync(HttpClient eng, Guid datasetId, Guid imageId, bool done, params AnnotationDto[] labels) =>
        (await eng.PutAsJsonAsync($"/api/datasets/{datasetId}/images/{imageId}/labels", new SaveLabelsRequest(labels, done), Json))
            .EnsureSuccessStatusCode();

    private static AnnotationDto Class(string name) => new(AnnotationShape.Classification, name);

    [Fact]
    public async Task 라인이_올린_사진을_사람이_라벨링한_것과_견줘_모델_버전별로_과검과_미검을_센다()
    {
        var eng = await _f.EngineerAsync();
        var line = await _f.LineAsync();
        string[] classes = ["good", "defect", "other"];

        var model = await CreateModelAsync(eng, $"la-{Guid.NewGuid():N}"[..14], TaskType.Classification, classes);
        var upload = await UploadVersionAsync(eng, model.Id, OnnxStubs.Bytes(OnnxStubs.ClassifierStub), new VersionUploadMeta(Classes: classes));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        var version = (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;
        string mv = DlModelIdentity.ForVersion(version.Id);   // VMS 가 사진에 싣는 태그 그대로

        Guid overkill = await LineUploadAsync(line, 1, "verdict:ng", "recipe:P", mv);     // 사람이 보니 양품
        Guid caught = await LineUploadAsync(line, 2, "verdict:ng", "recipe:P", mv);       // 사람이 봐도 불량
        Guid unfinished = await LineUploadAsync(line, 3, "verdict:ng", mv);               // 라벨을 저장만 하고 마치지 않았다
        Guid unlabeled = await LineUploadAsync(line, 4, "verdict:ng", mv);
        Guid escaped = await LineUploadAsync(line, 5, "verdict:ok", mv);                  // 양품 표본 — 잘라서 보니 불량
        Guid okSample = await LineUploadAsync(line, 6, "verdict:ok", mv);
        Guid noModel = await LineUploadAsync(line, 7, "verdict:ng", "recipe:P");          // 모델 버전 태그가 없다 (옛 VMS)
        await LineUploadAsync(line, 8, "recipe:P");                                       // 판정 태그가 없다 — 세지 않는다

        var dataset = await DatasetAsync(eng, TaskType.Classification, classes);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images",
            new AddImagesRequest([overkill, caught, unfinished, okSample, noModel]), Json);
        await LabelAsync(eng, dataset.Id, overkill, done: true, Class("good"));
        await LabelAsync(eng, dataset.Id, caught, done: true, Class("defect"));
        await LabelAsync(eng, dataset.Id, unfinished, done: false, Class("good"));
        await LabelAsync(eng, dataset.Id, okSample, done: true, Class("good"));
        await LabelAsync(eng, dataset.Id, noModel, done: true, Class("good"));

        // 양품 표본을 ROI 로 잘라 라벨링했다 — 그 라벨이 원본 사진의 판정이다
        var crop = (await (await eng.PostAsJsonAsync("/api/images/crop",
            new CropImagesRequest([escaped], 0.1, 0.1, 0.5, 0.5, dataset.Id), Json)).Content.ReadFromJsonAsync<CropImagesResultDto>(Json))!;
        await LabelAsync(eng, dataset.Id, crop.Results.Single().Image!.Id, done: true, Class("defect"));

        // 검출 데이터셋의 상자는 판정으로 읽지 않는다 — 상자가 있다는 것이 불량인지 양품인지 라벨만으로는 알 수 없다
        var detection = await DatasetAsync(eng, TaskType.Detection, ["thing"]);
        await eng.PostAsJsonAsync($"/api/datasets/{detection.Id}/images", new AddImagesRequest([unlabeled]), Json);
        await LabelAsync(eng, detection.Id, unlabeled, done: true, new AnnotationDto(AnnotationShape.Box, "thing", 0.1, 0.1, 0.3, 0.3));

        var viewer = await _f.ViewerAsync();
        var report = (await viewer.GetFromJsonAsync<LineAgreementReportDto>("/api/monitoring/line-agreement", Json))!;

        (report.Days, report.MinOkSample).Should().Be((90, 30));
        // 같은 서버에 다른 시험이 올린 사진도 있다 — 줄은 버전으로 찾는다
        var row = report.Rows.Single(r => r.ModelVersionId == version.Id);
        (row.ModelVersionId, row.ModelId, row.ModelName, row.Number).Should().Be((version.Id, model.Id, model.Name, version.Number));
        (row.NgPhotos, row.NgLabeled, row.Overkill, row.OverkillRate).Should().Be((4, 2, 1, 0.5),
            "마치지 않은 라벨과 검출 데이터셋의 상자는 사람 판정이 아니다");
        (row.OkPhotos, row.OkLabeled, row.Escaped).Should().Be((2, 2, 1), "잘라 만든 사진의 라벨은 원본의 판정으로 읽는다");
        (row.EscapeKnown, row.EscapeRate, row.EscapeUpperBound).Should().Be((false, null, null));
        row.EscapeText.Should().StartWith("아직 모릅니다", "양품 표본 2장으로는 미검을 말하지 않는다 — 한 장이 나왔어도");
        row.OverkillText.Should().Contain("라벨링한 NG 사진 2장 가운데 1장");

        // 모델 버전 태그가 없는 사진은 따로 묶는다 (어느 버전의 숫자도 흐리지 않게) — 맨 아래 줄이다
        var unknown = report.Rows.Single(r => r.ModelVersionId is null);
        report.Rows[^1].Should().BeSameAs(unknown);
        (unknown.NgPhotos, unknown.NgLabeled, unknown.Overkill, unknown.OkPhotos).Should().Be((1, 1, 1, 0));

        // 판정에 불일치가 있어도 서버는 아무것도 하지 않는다 — 버전의 단계는 그대로다
        (await eng.GetFromJsonAsync<ModelVersionDto>($"/api/model-versions/{version.Id}", Json))!.Stage.Should().Be(ModelStage.Candidate);
    }

    [Fact]
    public async Task 한_사진에_라벨이_여럿이면_하나라도_불량이면_불량이다()
    {
        // 같은 양품 표본을 두 데이터셋에서 라벨링했고 한쪽이 불량이라고 했다 — 놓친 불량을 양품 라벨로 덮지 않는다
        var eng = await _f.EngineerAsync();
        var line = await _f.LineAsync();
        string[] classes = ["good", "defect"];
        string mv = DlModelIdentity.ForVersion(await VersionIdAsync(eng));
        Guid photo = await LineUploadAsync(line, 21, "verdict:ok", mv);

        foreach (var label in new[] { "good", "defect" })
        {
            var dataset = await DatasetAsync(eng, TaskType.Anomaly, classes);
            await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest([photo]), Json);
            await LabelAsync(eng, dataset.Id, photo, done: true, Class(label));
        }

        var report = (await eng.GetFromJsonAsync<LineAgreementReportDto>("/api/monitoring/line-agreement", Json))!;
        var row = report.Rows.Single(r => r.ModelVersionId == DlModelIdentity.TryReadVersionId(mv));
        (row.OkPhotos, row.OkLabeled, row.Escaped).Should().Be((1, 1, 1));
    }

    private static async Task<Guid> VersionIdAsync(HttpClient eng)
    {
        string[] classes = ["good", "defect"];
        var model = await CreateModelAsync(eng, $"la-{Guid.NewGuid():N}"[..14], TaskType.Anomaly, classes);
        var upload = await UploadVersionAsync(eng, model.Id, OnnxStubs.Bytes(OnnxStubs.AnomalyStub), new VersionUploadMeta(Classes: classes));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        return (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!.Id;
    }
}
