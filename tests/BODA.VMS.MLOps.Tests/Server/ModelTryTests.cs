using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Contracts.Datasets;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Server.Data;
using BODA.VMS.MLOps.Server.Data.Entities;
using BODA.VMS.MLOps.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using BODA.VMS.MLOps.Tests.TestAssets;
using FluentAssertions;
using SkiaSharp;
using static BODA.VMS.MLOps.Tests.Server.MlopsApiFactory;

namespace BODA.VMS.MLOps.Tests.Server;

/// <summary>
/// 모델 돌려 보기 (개발 문서 §5.5 3번) — 승격하는 사람이 사진 위의 결과를 보고 결정하게 한다.
/// 스텁 ONNX 는 상수 출력 그래프라 실제로 돈다 (분류 · 이상탐지 · RF-DETR 분할 스텁은 후처리를 값으로 확인하도록 출력을 정해 두었다). 그래서 경계와 응답 모양은 모델 파일 없이 확인하고,
/// 좌표가 맞는지는 진짜 모델이 있을 때(<see cref="ModelTryInferenceTests"/>) 본다.
/// </summary>
public class ModelTryTests : IClassFixture<MlopsApiFactory>
{
    private readonly MlopsApiFactory _f;
    public ModelTryTests(MlopsApiFactory f) => _f = f;

    private async Task<(HttpClient Eng, ModelVersionDto Version)> VersionAsync(string stub, TaskType task = TaskType.Detection)
    {
        var eng = await _f.EngineerAsync();
        var model = await CreateModelAsync(eng, $"try-{Guid.NewGuid():N}"[..12], task, ["good", "defect"]);
        var upload = await UploadVersionAsync(eng, model.Id, OnnxStubs.Bytes(stub),
            new VersionUploadMeta(Classes: ["good", "defect"], License: "AGPL-3.0 확인함"));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        return (eng, (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!);
    }

    internal static async Task<Guid[]> UploadImagesAsync(HttpClient client, int count, int seed)
    {
        using var form = new MultipartFormDataContent();
        for (int i = 0; i < count; i++)
        {
            var part = new ByteArrayContent(DataManagementApiTests.MakePng(160, 120, SKColors.DarkSlateGray, seed + i));
            part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(part, "files", $"try-{Guid.NewGuid():N}.png");
        }
        var uploaded = (await (await client.PostAsync("/api/images", form)).Content.ReadFromJsonAsync<ImageUploadBatchDto>(Json))!;
        return uploaded.Results.Select(r => r.Image.Id).ToArray();
    }

    [Theory]
    [InlineData(OnnxStubs.YoloStub, ModelFormat.Yolo)]
    [InlineData(OnnxStubs.DeployWithMeta, ModelFormat.DFine)]
    public async Task Runs_on_the_chosen_images_in_order(string stub, ModelFormat format)
    {
        var (eng, version) = await VersionAsync(stub);
        version.Format.Should().Be(format);
        var ids = await UploadImagesAsync(eng, 3, seed: 700 + (int)format * 10);
        var missing = Guid.NewGuid();

        var res = await eng.PostAsJsonAsync($"/api/model-versions/{version.Id}/try", new TryModelRequest([ids[2], missing, ids[0], ids[1]]), Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var result = (await res.Content.ReadFromJsonAsync<TryModelResultDto>(Json))!;

        // 고른 순서 그대로 — 화면의 격자 순서와 같아야 겹쳐 그릴 때 사진이 엇갈리지 않는다
        result.Images.Select(i => i.ImageId).Should().Equal(ids[2], missing, ids[0], ids[1]);
        result.Images[1].Error.Should().NotBeNull("없는 사진은 그 자리에 이유를 남기고 나머지는 계속 돈다");
        result.Images.Where(i => i.ImageId != missing).Should().OnlyContain(i => i.Error == null);
        result.Classes.Should().Equal("good", "defect");
        result.ScoreFloor.Should().Be(ModelTryService.ScoreFloor);
        result.NmsIou.Should().Be(format == ModelFormat.Yolo ? ModelTryService.NmsIou : null);

        foreach (var d in result.Images.SelectMany(i => i.Detections))
        {
            d.Score.Should().BeGreaterThanOrEqualTo(ModelTryService.ScoreFloor);
            d.X.Should().BeInRange(0, 1);
            d.Y.Should().BeInRange(0, 1);
        }
    }

    [Fact]
    public async Task Refuses_what_it_cannot_run()
    {
        var (eng, version) = await VersionAsync(OnnxStubs.YoloStub);
        var ids = await UploadImagesAsync(eng, 1, seed: 760);

        (await eng.PostAsJsonAsync($"/api/model-versions/{Guid.NewGuid()}/try", new TryModelRequest(ids), Json))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        var empty = await eng.PostAsJsonAsync($"/api/model-versions/{version.Id}/try", new TryModelRequest([]), Json);
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var many = Enumerable.Range(0, ModelTryService.MaxImages + 1).Select(_ => Guid.NewGuid()).ToArray();
        var tooMany = await eng.PostAsJsonAsync($"/api/model-versions/{version.Id}/try", new TryModelRequest(many), Json);
        tooMany.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorAsync(tooMany))!.Message.Should().Contain($"{ModelTryService.MaxImages}장");

        // 서버 CPU 로 추론하므로 승격을 결정하는 Engineer 이상만
        var labeler = await _f.ClientAsAsync("labeler-try", "Labeler");
        (await labeler.PostAsJsonAsync($"/api/model-versions/{version.Id}/try", new TryModelRequest(ids), Json))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private async Task<(HttpClient Eng, ModelVersionDto Version)> TaskVersionAsync(string stub, TaskType task, string[] classes)
    {
        var eng = await _f.EngineerAsync();
        var model = await CreateModelAsync(eng, $"try-{task}-{Guid.NewGuid():N}"[..20], task, classes);
        var upload = await UploadVersionAsync(eng, model.Id, OnnxStubs.Bytes(stub), new VersionUploadMeta(Classes: classes));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        return (eng, (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!);
    }

    private static async Task<TryModelResultDto> TryAsync(HttpClient eng, Guid versionId, Guid[] ids)
    {
        var res = await eng.PostAsJsonAsync($"/api/model-versions/{versionId}/try", new TryModelRequest(ids), Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<TryModelResultDto>(Json))!;
    }

    private static SKBitmap DecodeDataUrl(string dataUrl)
    {
        dataUrl.Should().StartWith("data:image/png;base64,");
        return SKBitmap.Decode(Convert.FromBase64String(dataUrl["data:image/png;base64,".Length..]));
    }

    [Fact]
    public async Task Classifier_shows_class_probabilities()
    {
        var (eng, version) = await TaskVersionAsync(OnnxStubs.ClassifierStub, TaskType.Classification, ["good", "defect", "other"]);
        version.Format.Should().Be(ModelFormat.Classifier);
        var ids = await UploadImagesAsync(eng, 2, seed: 780);

        var result = await TryAsync(eng, version.Id, ids);

        result.TaskType.Should().Be(TaskType.Classification);
        result.Images.Should().HaveCount(2).And.OnlyContain(i => i.Error == null && i.Detections.Count == 0);
        var top = result.Images[0].TopClasses!;
        top.Select(t => t.ClassName).Should().Equal("good", "other", "defect");   // 로짓 (2, 0, 1)
        double sum = Math.Exp(2) + 1 + Math.Exp(1);
        top[0].Score.Should().BeApproximately(Math.Exp(2) / sum, 1e-4);
        result.Images[0].MaxScore.Should().Be(top[0].Score);
    }

    [Fact]
    public async Task Anomaly_shows_score_heatmap_and_the_models_threshold()
    {
        var (eng, version) = await TaskVersionAsync(OnnxStubs.AnomalyStub, TaskType.Anomaly, ["good", "defect"]);
        version.Format.Should().Be(ModelFormat.Anomaly);
        var ids = await UploadImagesAsync(eng, 1, seed: 790);

        var result = await TryAsync(eng, version.Id, ids);

        result.TaskType.Should().Be(TaskType.Anomaly);
        result.Threshold.Should().Be(0.5, "train_anomaly.py 가 메타에 새긴 문턱");
        var one = result.Images.Single();
        one.Error.Should().BeNull();
        one.MaxScore.Should().BeApproximately(0.7, 1e-4);
        using var heat = DecodeDataUrl(one.Heatmap!);
        (heat.Width, heat.Height).Should().Be((4, 4));
        // 1.7 은 1 로 잘려 JET 의 끝(진한 빨강), -0.3 은 0 으로 잘려 시작(진한 파랑)
        heat.GetPixel(2, 0).Should().Be(new SKColor(128, 0, 0));
        heat.GetPixel(3, 0).Should().Be(new SKColor(0, 0, 128));
    }

    [Fact]
    public async Task Rfdetr_segmentation_shows_instances_with_masks()
    {
        var (eng, version) = await TaskVersionAsync(OnnxStubs.RfdetrSegStub, TaskType.Segmentation, ["good", "defect"]);
        version.Format.Should().Be(ModelFormat.RfdetrSeg);
        var ids = await UploadImagesAsync(eng, 1, seed: 800);   // 160 × 120

        var result = await TryAsync(eng, version.Id, ids);

        result.TaskType.Should().Be(TaskType.Segmentation);
        result.NmsIou.Should().BeNull("RF-DETR 은 런타임도 NMS 를 걸지 않는다");
        var found = result.Images.Single().Detections;
        found.Select(d => d.ClassName).Should().Equal(["good", "defect"], "배경 열만 높은 질의는 물체가 아니다");
        found[0].Score.Should().BeApproximately(1 / (1 + Math.Exp(-3)), 1e-4);
        (found[0].X, found[0].Y, found[0].W, found[0].H).Should().Be((0.25, 0.25, 0.5, 0.5));
        found[1].Score.Should().BeApproximately(0.5, 1e-4);   // 바닥값까지 담아 보낸다 — 문턱은 화면이 건다
        using var mask = DecodeDataUrl(found[0].Mask!);
        (mask.Width, mask.Height).Should().Be((80, 60), "상자 크기 (160×0.5, 120×0.5)");
        mask.GetPixel(40, 30).Alpha.Should().Be(255);
    }

    [Fact]
    public async Task Refuses_yolo_seg_until_checked_with_a_real_model()
    {
        // 결과 처리를 확인할 실제 모델이 없다 — 그럴듯한 결과를 보여 주느니 거절한다. 거절은 모델 파일을 열기 전에.
        var eng = await _f.EngineerAsync();
        var ids = await UploadImagesAsync(eng, 1, seed: 810);
        foreach (var (task, format) in new[] { (TaskType.Segmentation, ModelFormat.YoloSeg) })
        {
            var model = await CreateModelAsync(eng, $"try-no-{Guid.NewGuid():N}"[..14], task, ["a", "b"]);
            var versionId = Guid.NewGuid();
            using (var scope = _f.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MlopsDbContext>();
                db.ModelVersions.Add(new ModelVersion
                {
                    Id = versionId, ModelId = model.Id, Number = 1, Sha256 = new string('c', 64), ArtifactKey = "models/none.onnx",
                    Format = format, ClassesJson = """["a","b"]""", CreatedBy = "test", CreatedAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync();
            }
            var refused = await eng.PostAsJsonAsync($"/api/model-versions/{versionId}/try", new TryModelRequest(ids), Json);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ErrorAsync(refused))!.Message.Should().Contain("아직 돌려 볼 수 없습니다");
        }
    }

    /// <summary>
    /// OCR — 인식 모델은 글자 줄 하나를 받는다. 읽을 자리는 사진을 고른 데이터셋의 글자 상자가 정하고,
    /// 읽은 글자를 그 라벨과 나란히 돌려준다 (화면이 같은지 다른지를 보여 준다).
    /// </summary>
    [Fact]
    public async Task Ocr_reads_each_labelled_box_and_returns_the_label_beside_it()
    {
        var eng = await _f.EngineerAsync();
        var model = await CreateModelAsync(eng, $"try-ocr-{Guid.NewGuid():N}"[..14], TaskType.Ocr, ["text"]);
        var upload = await UploadVersionAsync(eng, model.Id, OnnxStubs.Bytes(OnnxStubs.PpOcrRecReadsStub));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        var version = (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;
        version.Format.Should().Be(ModelFormat.PpOcr);

        var dataset = (await (await eng.PostAsJsonAsync("/api/datasets",
            new CreateDatasetRequest($"try-ocr-{Guid.NewGuid():N}"[..14], TaskType.Ocr, ["text"]), Json))
            .Content.ReadFromJsonAsync<DatasetDto>(Json))!;
        var ids = await UploadImagesAsync(eng, 2, seed: 830);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids), Json);
        (await eng.PutAsJsonAsync($"/api/datasets/{dataset.Id}/images/{ids[0]}/labels", new SaveLabelsRequest([
            new AnnotationDto(AnnotationShape.Text, "text", 0.1, 0.1, 0.6, 0.2, Text: "AB 1"),     // 스텁이 읽는 글자와 같다
            new AnnotationDto(AnnotationShape.Text, "text", 0.1, 0.6, 0.6, 0.2, Text: "AB 7"),     // 한 글자 다르다
        ], true), Json)).EnsureSuccessStatusCode();   // ids[1] 은 라벨이 없다

        var res = await eng.PostAsJsonAsync($"/api/model-versions/{version.Id}/try", new TryModelRequest(ids, dataset.Id), Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var result = (await res.Content.ReadFromJsonAsync<TryModelResultDto>(Json))!;
        result.TaskType.Should().Be(TaskType.Ocr);

        var labelled = result.Images.Single(i => i.ImageId == ids[0]);
        labelled.Error.Should().BeNull();
        labelled.Texts!.Select(t => (t.Text, t.Expected)).Should().Equal(("AB 1", "AB 1"), ("AB 1", "AB 7"));
        labelled.Texts![0].Confidence.Should().BeApproximately(0.8, 1e-4);
        (labelled.Texts[0].X, labelled.Texts[0].Y, labelled.Texts[0].W, labelled.Texts[0].H).Should().Be((0.1, 0.1, 0.6, 0.2));
        labelled.MaxScore.Should().BeApproximately(0.8, 1e-4, "가장 자신 없는 줄의 신뢰도 — 라인이 모니터링에 싣는 값과 같다");

        // 상자가 없는 사진은 사진 전체를 한 줄로 읽는다 (ROI 로 잘라 둔 사진). 견줄 라벨은 없다.
        var whole = result.Images.Single(i => i.ImageId == ids[1]);
        whole.Texts!.Should().ContainSingle();
        (whole.Texts![0].X, whole.Texts[0].Y, whole.Texts[0].W, whole.Texts[0].H).Should().Be((0d, 0d, 1d, 1d));
        whole.Texts[0].Text.Should().Be("AB 1");
        whole.Texts[0].Expected.Should().BeNull();

        // 데이터셋을 주지 않으면 라벨이 있는 사진도 전체를 한 줄로 읽는다
        var plain = (await (await eng.PostAsJsonAsync($"/api/model-versions/{version.Id}/try", new TryModelRequest([ids[0]]), Json))
            .Content.ReadFromJsonAsync<TryModelResultDto>(Json))!;
        plain.Images[0].Texts!.Should().ContainSingle().Which.Expected.Should().BeNull();
    }

    [Fact]
    public async Task Ocr_without_a_character_dictionary_is_refused_with_the_reason()
    {
        // 사전 없이 읽으면 글자가 통째로 어긋난 결과가 그럴듯하게 나온다 — 사진을 돌리기 전에 멈춘다
        var eng = await _f.EngineerAsync();
        var model = await CreateModelAsync(eng, $"try-ocr-{Guid.NewGuid():N}"[..14], TaskType.Ocr, ["text"]);
        var ids = await UploadImagesAsync(eng, 1, seed: 840);
        var versionId = Guid.NewGuid();
        using (var scope = _f.Services.CreateScope())
        {
            // 분류 스텁의 파일을 PP-OCR 버전으로 걸어 둔다 — metadata 에 character 가 없는 "PP-OCR" 이다
            var storage = scope.ServiceProvider.GetRequiredService<BODA.VMS.MLOps.Server.Storage.IArtifactStorage>();
            var key = $"models/no-dict-{versionId:N}.onnx";
            await storage.SaveAsync(key, new MemoryStream(OnnxStubs.Bytes(OnnxStubs.YoloStub)), default);
            var db = scope.ServiceProvider.GetRequiredService<MlopsDbContext>();
            db.ModelVersions.Add(new ModelVersion
            {
                Id = versionId, ModelId = model.Id, Number = 1, Sha256 = new string('d', 64), ArtifactKey = key,
                Format = ModelFormat.PpOcr, ClassesJson = """["text"]""", CreatedBy = "test", CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var refused = await eng.PostAsJsonAsync($"/api/model-versions/{versionId}/try", new TryModelRequest(ids), Json);

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorAsync(refused))!.Message.Should().Contain("문자 사전");
    }

    [Fact]
    public void Resize_matches_opencv_inter_linear()
    {
        // 같은 5×7 RGB 를 cv2.resize(INTER_LINEAR) 로 줄이고 키운 값 (opencv-python 5.0). 라인 런타임이 OpenCV 로 줄이므로
        // 비트까지 같아야 한다 — 1 씩만 달라도 RF-DETR 분할 점수가 0.92 → 0.88 로 움직였다 (ModelTryParityTests).
        byte[] src = [139, 74, 229, 241, 169, 65, 6, 160, 149, 106, 38, 175, 188, 205, 175, 229, 98, 249, 10, 148, 95, 86, 147, 198, 66, 39, 106, 213, 171, 45, 167, 57, 69, 81, 55, 14, 153, 178, 215, 76, 52, 39, 250, 72, 215, 50, 161, 223, 112, 172, 161, 233, 38, 17, 89, 1, 221, 6, 242, 127, 143, 6, 60, 210, 94, 25, 166, 33, 249, 189, 12, 204, 33, 57, 124, 30, 199, 149, 202, 119, 72, 220, 3, 209, 122, 136, 147, 77, 133, 82, 115, 87, 162, 230, 70, 71, 240, 62, 47, 184, 31, 34, 63, 65, 146];
        byte[] down = [106, 91, 132, 152, 52, 96, 134, 130, 166, 159, 74, 156, 82, 60, 111, 192, 71, 106];
        byte[] up = [139, 74, 229, 195, 126, 139, 182, 167, 86, 18, 160, 145, 71, 81, 166, 135, 96, 175, 190, 199, 179, 219, 125, 230, 130, 120, 179, 10, 148, 95, 116, 106, 215, 142, 109, 142, 147, 125, 88, 100, 162, 102, 120, 88, 120, 136, 79, 120, 144, 139, 111, 182, 134, 202, 125, 121, 160, 39, 106, 70, 96, 142, 199, 79, 90, 152, 100, 78, 98, 200, 165, 55, 183, 96, 61, 140, 54, 52, 85, 58, 36, 128, 149, 164, 115, 122, 133, 80, 49, 40, 199, 95, 210, 120, 110, 197, 77, 135, 171, 139, 169, 128, 188, 89, 65, 168, 35, 76, 85, 28, 156, 60, 171, 155, 83, 131, 109, 122, 20, 53, 237, 79, 156, 154, 102, 197, 99, 121, 217, 133, 122, 177, 158, 71, 94, 135, 50, 102, 70, 70, 194, 68, 168, 132, 112, 114, 108, 167, 5, 107, 212, 93, 37, 183, 64, 152, 165, 36, 236, 183, 23, 204, 94, 44, 147, 41, 102, 130, 41, 184, 150, 151, 142, 95, 201, 71, 131, 215, 3, 200, 160, 118, 93, 136, 102, 127, 124, 80, 161, 146, 56, 179, 145, 61, 124, 145, 84, 93, 150, 119, 90, 181, 83, 61, 165, 55, 106, 132, 38, 173, 122, 136, 147, 97, 134, 111, 86, 121, 102, 113, 89, 158, 190, 76, 103, 233, 67, 62, 237, 60, 46, 198, 39, 37, 129, 46, 84, 63, 65, 146];

        var rgba = new byte[5 * 7 * 4];
        for (int i = 0; i < 35; i++) { rgba[i * 4] = src[i * 3]; rgba[i * 4 + 1] = src[i * 3 + 1]; rgba[i * 4 + 2] = src[i * 3 + 2]; rgba[i * 4 + 3] = 255; }

        TaskInference.ResizeLinear(rgba, 7 * 4, 7, 5, 3, 2).Should().Equal(down);
        TaskInference.ResizeLinear(rgba, 7 * 4, 7, 5, 10, 8).Should().Equal(up);
        TaskInference.ResizeLinear(rgba, 7 * 4, 7, 5, 7, 5).Should().Equal(src, "같은 크기는 그대로");
    }

    [Fact]
    public void Yolo_letterbox_matches_vms()
    {
        // VMS YoloOnnxEngine 의 레터박스 — float 배율 · 줄인 크기 버림 · cv2.resize(INTER_LINEAR) · 회색 114 여백.
        // 29×17 을 16 으로 넣은 값 (opencv-python 5.0). 사전 라벨링 · 돌려 보기 · 새 사진 훑기가 이 입력을 쓴다.
        byte[] src = [139, 74, 229, 241, 169, 65, 6, 160, 149, 106, 38, 175, 188, 205, 175, 229, 98, 249, 10, 148, 95, 86, 147, 198, 66, 39, 106, 213, 171, 45, 167, 57, 69, 81, 55, 14, 153, 178, 215, 76, 52, 39, 250, 72, 215, 50, 161, 223, 112, 172, 161, 233, 38, 17, 89, 1, 221, 6, 242, 127, 143, 6, 60, 210, 94, 25, 166, 33, 249, 189, 12, 204, 33, 57, 124, 30, 199, 149, 202, 119, 72, 220, 3, 209, 122, 136, 147, 77, 133, 82, 115, 87, 162, 230, 70, 71, 240, 62, 47, 184, 31, 34, 63, 65, 146, 197, 142, 253, 81, 133, 240, 113, 30, 247, 103, 122, 31, 19, 42, 129, 141, 136, 33, 149, 161, 0, 178, 141, 107, 35, 107, 130, 72, 27, 217, 254, 99, 13, 195, 206, 59, 228, 235, 202, 183, 47, 69, 179, 82, 35, 71, 159, 110, 121, 77, 87, 3, 126, 44, 253, 233, 225, 90, 119, 137, 120, 30, 55, 33, 165, 87, 216, 229, 167, 3, 41, 109, 203, 129, 219, 63, 101, 207, 156, 27, 220, 93, 29, 143, 200, 63, 11, 11, 180, 219, 113, 190, 87, 34, 9, 133, 29, 61, 36, 244, 192, 207, 131, 254, 67, 99, 248, 47, 71, 89, 119, 137, 85, 246, 206, 214, 129, 203, 234, 113, 121, 206, 210, 200, 248, 20, 161, 52, 114, 255, 112, 206, 54, 157, 131, 133, 69, 42, 68, 243, 24, 51, 127, 8, 205, 30, 97, 79, 35, 93, 63, 131, 188, 69, 254, 233, 238, 4, 3, 167, 155, 225, 24, 84, 68, 65, 49, 124, 147, 17, 248, 94, 4, 41, 177, 159, 126, 192, 225, 86, 246, 90, 51, 34, 231, 145, 184, 128, 238, 153, 94, 63, 13, 48, 125, 47, 186, 244, 0, 105, 58, 23, 158, 13, 2, 126, 212, 229, 139, 231, 169, 235, 194, 138, 39, 29, 67, 167, 136, 85, 99, 129, 68, 235, 102, 3, 247, 178, 114, 93, 225, 31, 230, 172, 47, 136, 166, 129, 130, 134, 151, 147, 240, 170, 214, 222, 216, 17, 110, 58, 181, 22, 129, 196, 163, 116, 254, 199, 10, 104, 179, 228, 189, 201, 43, 56, 121, 135, 65, 108, 23, 236, 144, 150, 62, 199, 102, 136, 138, 180, 184, 14, 186, 124, 92, 253, 129, 18, 27, 234, 156, 238, 24, 16, 223, 213, 22, 159, 175, 38, 205, 123, 92, 48, 200, 171, 164, 77, 151, 34, 153, 232, 199, 180, 27, 154, 29, 43, 15, 24, 6, 0, 169, 116, 214, 59, 99, 50, 32, 44, 153, 142, 130, 178, 82, 44, 73, 196, 57, 76, 125, 115, 38, 91, 106, 175, 97, 178, 136, 251, 208, 174, 207, 167, 102, 97, 98, 35, 97, 30, 118, 76, 147, 170, 56, 143, 250, 189, 10, 106, 100, 18, 178, 9, 151, 30, 45, 130, 112, 118, 247, 228, 154, 184, 250, 25, 114, 113, 190, 83, 163, 68, 43, 18, 140, 218, 215, 43, 173, 15, 138, 238, 244, 42, 11, 154, 38, 215, 79, 199, 143, 37, 98, 184, 112, 16, 151, 165, 91, 85, 16, 84, 61, 39, 237, 96, 13, 227, 32, 10, 103, 73, 48, 127, 211, 120, 153, 193, 24, 129, 154, 246, 103, 67, 148, 195, 247, 170, 95, 147, 243, 44, 129, 10, 55, 202, 123, 241, 1, 60, 205, 248, 171, 138, 180, 166, 3, 153, 84, 232, 76, 190, 59, 63, 127, 17, 131, 195, 223, 131, 117, 197, 23, 180, 231, 134, 169, 170, 223, 116, 136, 248, 146, 177, 33, 145, 56, 122, 216, 106, 202, 86, 216, 83, 28, 146, 123, 147, 31, 232, 241, 110, 121, 91, 155, 51, 23, 103, 231, 18, 219, 232, 245, 51, 29, 217, 145, 127, 1, 230, 71, 16, 221, 60, 37, 244, 210, 22, 144, 160, 73, 69, 49, 53, 85, 14, 192, 25, 58, 139, 237, 23, 131, 213, 62, 201, 68, 101, 141, 29, 40, 150, 12, 68, 176, 56, 46, 147, 67, 142, 96, 120, 141, 81, 226, 121, 161, 49, 248, 19, 11, 62, 164, 189, 47, 93, 149, 229, 123, 215, 145, 67, 109, 132, 15, 78, 102, 84, 96, 129, 53, 187, 251, 136, 93, 52, 105, 89, 164, 155, 54, 64, 42, 79, 61, 204, 72, 159, 182, 81, 31, 190, 9, 229, 215, 43, 248, 52, 224, 79, 224, 40, 202, 73, 145, 224, 42, 189, 119, 39, 159, 237, 194, 6, 210, 49, 140, 168, 184, 40, 122, 111, 75, 121, 82, 9, 87, 93, 114, 119, 212, 86, 192, 246, 232, 26, 14, 88, 77, 115, 6, 96, 245, 107, 184, 181, 136, 71, 95, 112, 102, 193, 205, 113, 9, 197, 7, 154, 147, 62, 232, 87, 219, 117, 31, 242, 35, 114, 106, 217, 6, 151, 247, 73, 247, 198, 27, 216, 1, 99, 168, 201, 163, 86, 186, 145, 215, 159, 109, 36, 238, 58, 20, 235, 212, 19, 134, 216, 250, 239, 110, 158, 108, 112, 223, 65, 219, 169, 174, 181, 48, 30, 88, 36, 183, 219, 14, 80, 79, 29, 151, 6, 134, 147, 71, 104, 240, 5, 175, 13, 90, 35, 221, 180, 101, 252, 90, 72, 155, 67, 231, 110, 163, 227, 132, 150, 155, 228, 135, 164, 64, 231, 195, 234, 82, 4, 202, 187, 249, 191, 232, 230, 72, 202, 255, 119, 4, 172, 38, 210, 39, 160, 105, 195, 146, 244, 238, 179, 97, 194, 78, 243, 102, 83, 1, 120, 180, 121, 147, 56, 34, 195, 192, 207, 107, 60, 190, 180, 175, 126, 207, 242, 28, 211, 164, 8, 248, 2, 35, 227, 147, 221, 216, 8, 69, 61, 107, 173, 144, 239, 216, 171, 162, 180, 208, 150, 34, 109, 248, 212, 70, 167, 3, 252, 178, 189, 221, 216, 225, 226, 160, 154, 99, 63, 124, 52, 153, 3, 203, 70, 61, 196, 243, 234, 51, 84, 131, 229, 111, 100, 22, 131, 68, 209, 185, 107, 65, 12, 59, 173, 227, 246, 57, 15, 74, 98, 49, 46, 72, 210, 50, 221, 195, 243, 232, 72, 227, 245, 92, 183, 226, 45, 27, 173, 141, 237, 45, 215, 251, 16, 101, 131, 123, 151, 88, 92, 174, 101, 79, 44, 66, 184, 242, 114, 101, 215, 221, 215, 238, 197, 146, 62, 180, 134, 252, 107, 179, 14, 87, 26, 150, 55, 35, 50, 163, 130, 69, 230, 167, 220, 22, 45, 220, 184, 243, 213, 74, 15, 56, 238, 82, 201, 113, 153, 82, 195, 51, 128, 38, 251, 250, 10, 223, 118, 40, 44, 75, 249, 131, 140, 37, 87, 243, 183, 36, 107, 133, 43, 171, 32, 230, 4, 174, 131, 229, 56, 93, 152, 196, 105, 1, 38, 190, 152, 240, 156, 147, 132, 170, 165, 148, 95, 195, 211, 212, 225, 230, 56, 109, 190, 91, 29, 242, 103, 235, 208, 224, 240, 163, 216, 95, 95, 164, 97, 105, 143, 53, 226, 182, 185, 248, 57, 236, 219, 131, 181, 24, 78, 84, 151, 17, 245, 10, 133, 63, 59, 70, 20, 110, 50, 1, 169, 41, 89, 236, 254, 132, 136, 106, 146, 138, 130, 175, 112, 243, 147, 4, 235, 190, 147, 124, 65, 64, 130, 31, 87, 201, 224, 148, 88, 206, 29, 155, 9, 174, 112, 55, 45, 173, 26, 207, 92, 79, 27, 241, 146, 183, 1, 182, 130, 34, 92, 235, 46, 161, 176, 178, 203, 235, 220, 51, 184, 248, 12, 191, 86, 76, 179, 156, 42, 85, 139, 83, 118, 158, 23, 99, 245, 101, 210, 227, 41, 187, 75, 6, 242, 51, 188, 47, 66, 43, 227, 240, 250, 12, 221, 104, 47, 120, 198, 38, 129, 54, 197, 213, 174, 76, 238, 223, 91, 234, 117, 33, 117, 208, 184, 77, 21, 215, 4, 182, 223, 151, 103, 159, 198, 28, 42, 69, 39, 191, 31, 67, 145, 154, 150, 34, 165, 232, 25, 159, 172, 122, 180, 179, 83, 44, 134, 68, 61, 152, 26, 175, 195, 116, 48, 63, 198, 168, 107, 217, 46, 96, 132, 60, 129, 78, 233, 177, 3, 32, 198, 22, 27, 246, 53, 80, 73, 193, 227, 74, 65, 119, 45, 201, 2, 60, 182, 55, 203, 160, 37, 170, 130, 105, 229, 46, 158, 162, 137, 235, 29, 23, 32, 96, 19, 47, 42, 104, 40, 188, 123, 105, 214, 15, 171, 161, 119, 173, 162, 42, 89, 105, 89, 109, 210, 0, 211, 121, 151, 195, 202, 203, 37, 179, 7, 96, 178, 208, 115, 129, 61, 229, 78, 147, 224, 186, 119, 20, 80, 215, 240, 255, 250, 28, 145, 125, 31, 235, 203, 159, 209, 233, 21, 180, 175, 177, 232, 68, 82, 205, 133, 79, 197, 189, 163, 97, 176, 224, 222, 153, 173, 227, 206, 66, 247, 133, 132, 13, 254, 208, 120, 21, 103];
        byte[] letterboxed = [114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 141, 113, 141, 118, 104, 115, 185, 126, 115, 103, 135, 171, 86, 71, 185, 135, 103, 65, 120, 113, 50, 124, 91, 79, 68, 100, 216, 205, 120, 52, 115, 132, 153, 155, 68, 54, 140, 54, 170, 130, 133, 168, 142, 98, 82, 153, 136, 155, 126, 73, 133, 66, 82, 167, 112, 26, 173, 82, 153, 162, 117, 93, 99, 121, 142, 140, 119, 195, 68, 65, 118, 163, 140, 186, 99, 151, 188, 197, 170, 139, 82, 148, 133, 165, 101, 143, 64, 71, 120, 80, 86, 75, 118, 92, 182, 209, 183, 130, 158, 73, 183, 56, 97, 214, 178, 182, 187, 199, 108, 78, 114, 80, 139, 151, 139, 137, 103, 175, 117, 73, 47, 183, 141, 220, 156, 61, 182, 140, 73, 93, 143, 150, 87, 135, 196, 173, 36, 37, 24, 143, 107, 109, 44, 88, 101, 89, 85, 53, 222, 85, 12, 104, 94, 120, 141, 181, 159, 122, 96, 143, 157, 192, 162, 55, 147, 111, 220, 23, 159, 152, 168, 115, 161, 97, 155, 35, 94, 168, 197, 92, 169, 212, 147, 122, 128, 247, 144, 90, 97, 136, 173, 136, 46, 96, 120, 77, 116, 156, 135, 93, 56, 147, 59, 80, 148, 74, 125, 186, 47, 124, 169, 94, 200, 210, 50, 204, 45, 185, 129, 150, 49, 218, 121, 87, 144, 101, 52, 109, 112, 110, 130, 245, 227, 31, 93, 24, 92, 207, 124, 117, 204, 88, 133, 107, 163, 190, 223, 132, 171, 190, 105, 44, 199, 198, 234, 95, 104, 214, 86, 178, 87, 151, 216, 212, 104, 226, 100, 159, 93, 144, 123, 131, 153, 102, 166, 173, 223, 44, 194, 23, 31, 217, 58, 93, 102, 180, 192, 150, 132, 93, 154, 222, 205, 180, 93, 180, 154, 77, 107, 65, 93, 108, 109, 142, 135, 114, 190, 146, 177, 84, 192, 112, 79, 160, 83, 184, 41, 199, 104, 128, 104, 170, 121, 107, 110, 126, 104, 38, 183, 115, 159, 163, 102, 107, 144, 151, 70, 127, 138, 92, 183, 142, 134, 185, 32, 138, 217, 98, 174, 182, 198, 47, 179, 168, 111, 181, 127, 109, 89, 135, 139, 141, 193, 21, 183, 57, 90, 163, 157, 179, 62, 162, 174, 73, 175, 176, 101, 201, 106, 58, 157, 136, 161, 65, 123, 150, 112, 126, 54, 122, 120, 87, 118, 205, 19, 179, 175, 146, 91, 162, 77, 109, 134, 109, 163, 145, 164, 44, 188, 174, 123, 202, 108, 81, 176, 169, 128, 152, 100, 80, 137, 183, 119, 197, 143, 143, 213, 135, 162, 73, 73, 99, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114, 114];

        using var bitmap = new SKBitmap(new SKImageInfo(29, 17, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var rgba = new byte[29 * 17 * 4];
        for (int i = 0; i < 29 * 17; i++) { rgba[i * 4] = src[i * 3]; rgba[i * 4 + 1] = src[i * 3 + 1]; rgba[i * 4 + 2] = src[i * 3 + 2]; rgba[i * 4 + 3] = 255; }
        System.Runtime.InteropServices.Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);

        var box = BODA.VMS.MLOps.Core.Inference.LetterBox.For(29, 17, 16);
        (box.ScaledWidth, box.ScaledHeight, box.PadX, box.PadY).Should().Be((16, 9, 0, 3));
        var tensor = DetectionInference.LetterBoxTensor(bitmap, box).Buffer.ToArray();
        var expected = new float[3 * 16 * 16];
        for (int i = 0; i < 16 * 16; i++)
            for (int c = 0; c < 3; c++)
                expected[c * 256 + i] = letterboxed[i * 3 + c] * (1f / 255f);   // VMS 의 셈 순서 (값 · 1/255)
        tensor.Should().Equal(expected);
    }
}

/// <summary>
/// 진짜 검출 모델로 돌려 좌표가 그림 안에 있고 실제로 무언가를 찾는지 본다.
/// 모델과 사진은 저장소에 없으므로 환경 변수로 줄 때만 돈다 (PrelabelInferenceTests 와 같다).
/// <code>
/// set MLOPS_TEST_DETECTOR=D:\Repo\VMS\VMS.DeepLearning\best.onnx
/// set MLOPS_TEST_IMAGE=D:\Repo\VMS\VMS.DeepLearning\scripts\images\train\1.bmp
/// </code>
/// </summary>
public class ModelTryInferenceTests : IClassFixture<MlopsApiFactory>
{
    private readonly MlopsApiFactory _f;
    public ModelTryInferenceTests(MlopsApiFactory f) => _f = f;

    private static string? DetectorPath => Environment.GetEnvironmentVariable("MLOPS_TEST_DETECTOR");
    private static string? RealImagePath => Environment.GetEnvironmentVariable("MLOPS_TEST_IMAGE");

    /// <summary>
    /// train_dfine.py 가 낸 deploy 규약 D-FINE (images + orig_target_sizes(h, w) → labels · boxes(원본 픽셀 xyxy) · scores)
    /// 과 그 모델의 학습 사진. 크기 입력을 빠뜨리면 세션 실행이 실패한다 — 그 사실을 실제 모델로만 알 수 있었다.
    /// <code>
    /// set MLOPS_TEST_DFINE=…\best.onnx
    /// set MLOPS_TEST_DFINE_IMAGE=…\images\train\xxx.png
    /// </code>
    /// </summary>
    private static string? DFinePath => Environment.GetEnvironmentVariable("MLOPS_TEST_DFINE");
    private static string? DFineImagePath => Environment.GetEnvironmentVariable("MLOPS_TEST_DFINE_IMAGE");

    [Fact]
    public async Task Real_dfine_runs_with_its_size_input_and_boxes_land_inside_the_picture()
    {
        if (DFinePath is not { Length: > 0 } detector || !File.Exists(detector)) return;
        if (DFineImagePath is not { Length: > 0 } picture || !File.Exists(picture)) return;

        var eng = await _f.EngineerAsync();
        var probe = await UploadVersionAsync(eng, (await CreateModelAsync(eng, "try-dfine-probe", TaskType.Detection, ["x"])).Id,
            await File.ReadAllBytesAsync(detector));
        // 클래스 이름은 모델 메타에서 읽힌다 — 실패 응답이 알려 주는 이름으로 계열을 만든다
        var names = (await ErrorAsync(probe))?.Details?.FirstOrDefault(d => d.StartsWith("onnx:"))?[5..].Trim(' ', '[', ']')
            .Split(',', StringSplitOptions.TrimEntries) ?? [];
        names.Should().NotBeEmpty("모델 메타의 names 를 읽어 계열을 맞춘다");

        var model = await CreateModelAsync(eng, "try-real-dfine", TaskType.Detection, names);
        var upload = await UploadVersionAsync(eng, model.Id, await File.ReadAllBytesAsync(detector));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        var version = (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;
        version.Format.Should().Be(ModelFormat.DFine);

        using var form = new MultipartFormDataContent();
        var real = new ByteArrayContent(await File.ReadAllBytesAsync(picture));
        real.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(real, "files", $"dfine-{Guid.NewGuid():N}{Path.GetExtension(picture)}");
        var image = (await (await eng.PostAsync("/api/images", form)).Content.ReadFromJsonAsync<ImageUploadBatchDto>(Json))!.Results[0].Image;

        var res = await eng.PostAsJsonAsync($"/api/model-versions/{version.Id}/try", new TryModelRequest([image.Id]), Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var result = (await res.Content.ReadFromJsonAsync<TryModelResultDto>(Json))!;
        var one = result.Images.Single();

        one.Error.Should().BeNull("D-FINE 은 orig_target_sizes 를 함께 넣어야 돈다");
        result.NmsIou.Should().BeNull("D-FINE 은 서버가 NMS 를 걸지 않는다 — 화면이 런타임처럼 클래스별 NMS 를 건다");
        foreach (var d in one.Detections)
        {
            names.Should().Contain(d.ClassName);
            d.W.Should().BeGreaterThan(0);
            (d.X + d.W).Should().BeLessThanOrEqualTo(1.0001);
            (d.Y + d.H).Should().BeLessThanOrEqualTo(1.0001);
        }

        // 같은 추론을 쓰는 사전 라벨링도 D-FINE 에서 사진을 건너뛰지 않는다 (크기 입력이 빠졌을 때는 전부 Skipped 였다)
        var dataset = (await (await eng.PostAsJsonAsync("/api/datasets",
            new CreateDatasetRequest($"dfine-pre-{Guid.NewGuid():N}"[..16], TaskType.Detection, names), Json))
            .Content.ReadFromJsonAsync<DatasetDto>(Json))!;
        (await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest([image.Id]), Json)).EnsureSuccessStatusCode();
        var pre = await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/prelabel", new PrelabelRequest(version.Id, Confidence: 0.05), Json);
        pre.StatusCode.Should().Be(HttpStatusCode.OK, await pre.Content.ReadAsStringAsync());
        var prelabel = (await pre.Content.ReadFromJsonAsync<PrelabelResultDto>(Json))!;
        prelabel.Skipped.Should().Be(0);
        prelabel.Inferred.Should().Be(1);
    }

    [Fact]
    public async Task Real_detector_finds_something_inside_the_picture()
    {
        if (DetectorPath is not { Length: > 0 } detector || !File.Exists(detector)) return;
        if (RealImagePath is not { Length: > 0 } picture || !File.Exists(picture)) return;

        var eng = await _f.EngineerAsync();
        var model = await CreateModelAsync(eng, "try-real-detector", TaskType.Detection, ["object", "logo"]);
        var upload = await UploadVersionAsync(eng, model.Id, await File.ReadAllBytesAsync(detector),
            new VersionUploadMeta(Classes: ["object", "logo"], License: "AGPL-3.0 확인함"));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        var version = (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;

        using var form = new MultipartFormDataContent();
        var real = new ByteArrayContent(await File.ReadAllBytesAsync(picture));
        real.Headers.ContentType = new MediaTypeHeaderValue("image/bmp");
        form.Add(real, "files", $"real-{Guid.NewGuid():N}{Path.GetExtension(picture)}");
        var image = (await (await eng.PostAsync("/api/images", form)).Content.ReadFromJsonAsync<ImageUploadBatchDto>(Json))!.Results[0].Image;

        var res = await eng.PostAsJsonAsync($"/api/model-versions/{version.Id}/try", new TryModelRequest([image.Id]), Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var one = (await res.Content.ReadFromJsonAsync<TryModelResultDto>(Json))!.Images.Single();

        // 이 모델의 최고 확신도는 자기 학습 사진에서도 0.16 정도라 기본 문턱(0.25)으로는 아무것도 안 나온다.
        // 바닥값까지 담아 보내므로 화면이 문턱을 낮춰 볼 수 있어야 한다.
        one.Error.Should().BeNull();
        one.Detections.Should().NotBeEmpty("그 모델이 찾아내는 사진이다 — 0 이면 아래 좌표 검사가 헛돈다");
        one.MaxScore.Should().Be(one.Detections.Max(d => d.Score));
        one.Detections.Should().BeInDescendingOrder(d => d.Score);
        foreach (var d in one.Detections)
        {
            new[] { "object", "logo" }.Should().Contain(d.ClassName);
            d.W.Should().BeGreaterThan(0);
            (d.X + d.W).Should().BeLessThanOrEqualTo(1.0001);
            (d.Y + d.H).Should().BeLessThanOrEqualTo(1.0001);
        }
    }
}
