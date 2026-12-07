using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BODA.VMS.MLOps.Contracts.Datasets;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using SkiaSharp;
using Xunit.Abstractions;
using static BODA.VMS.MLOps.Tests.Server.MlopsApiFactory;

namespace BODA.VMS.MLOps.Tests.Server;

/// <summary>
/// 돌려 보기 결과가 라인 런타임(VMS)과 같은지 — 같은 모델 · 같은 사진으로 VMS 가 낸 배치 결과(expected CSV)와 대조한다.
/// 다르면 "돌려 보기에서는 합격인데 라인에서는 불합격" 이 생긴다.
/// 모델과 사진은 저장소에 없으므로 환경 변수로 줄 때만 돈다 (GS 시험자료 폴더).
/// <code>
/// set MLOPS_TEST_GS_DL=D:\GS_TestData\DeepLearning
/// </code>
/// 폴더 규약: <c>{Classification,Anomaly,InstanceSeg,Detection}\models\*.onnx</c> · <c>images\*.png</c> · <c>expected\batch_step1_*.csv</c>.
/// </summary>
public class ModelTryParityTests : IClassFixture<LargeModelFactory>
{
    private readonly LargeModelFactory _f;
    private readonly ITestOutputHelper _out;
    public ModelTryParityTests(LargeModelFactory f, ITestOutputHelper output) { _f = f; _out = output; }

    private static string? Root => Environment.GetEnvironmentVariable("MLOPS_TEST_GS_DL") is { Length: > 0 } r && Directory.Exists(r) ? r : null;

    private async Task<(HttpClient Eng, Guid VersionId, Dictionary<string, Guid> Images, Dictionary<string, Dictionary<string, string>> Expected)>
        PrepareAsync(string folder, TaskType task, string[] classes, SKRectI? roi = null)
    {
        var dir = Path.Combine(Root!, folder);
        var eng = await _f.EngineerAsync();
        var model = await CreateModelAsync(eng, $"parity-{folder}-{Guid.NewGuid():N}"[..24], task, classes);
        var upload = await UploadVersionAsync(eng, model.Id, await File.ReadAllBytesAsync(Directory.GetFiles(Path.Combine(dir, "models"), "*.onnx").Single()),
            new VersionUploadMeta(Classes: classes));
        upload.StatusCode.Should().Be(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync());
        var version = (await upload.Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;

        var expected = ReadCsv(Directory.GetFiles(Path.Combine(dir, "expected"), "batch_step1_*.csv").Single())
            .ToDictionary(r => Path.GetFileName(r["image_path"]));
        var files = expected.Keys.Take(ModelTryService_MaxImages).ToList();
        var images = new Dictionary<string, Guid>();
        foreach (var name in files)
        {
            using var form = new MultipartFormDataContent();
            var bytes = await File.ReadAllBytesAsync(Path.Combine(dir, "images", name));
            if (roi is { } r) bytes = Crop(bytes, r);   // 레시피의 ROI — VMS 는 그 영역만 모델에 넣는다
            var part = new ByteArrayContent(bytes);
            part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(part, "files", $"{Guid.NewGuid():N}-{name}");   // 같은 사진을 다른 시험에서 올려도 겹치지 않게
            var batch = (await (await eng.PostAsync("/api/images", form)).Content.ReadFromJsonAsync<ImageUploadBatchDto>(Json))!;
            images[name] = batch.Results[0].Image.Id;
        }
        return (eng, version.Id, images, expected);
    }

    private const int ModelTryService_MaxImages = BODA.VMS.MLOps.Server.Services.ModelTryService.MaxImages;

    private static async Task<Dictionary<Guid, TryImageResultDto>> TryAsync(HttpClient eng, Guid versionId, IEnumerable<Guid> ids)
    {
        var res = await eng.PostAsJsonAsync($"/api/model-versions/{versionId}/try", new TryModelRequest(ids.ToArray()), Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var result = (await res.Content.ReadFromJsonAsync<TryModelResultDto>(Json))!;
        result.Images.Should().OnlyContain(i => i.Error == null);
        return result.Images.ToDictionary(i => i.ImageId);
    }

    private static double D(string s) => double.Parse(s, CultureInfo.InvariantCulture);

    /// <summary>점수 허용 차이 — 응답은 소수 넷째 자리로 반올림된다. 전처리가 한 단계만 달라도 0.04 까지 벌어졌다.</summary>
    private const double Close = 0.001;

    [Fact]
    public async Task Classifier_matches_vms()
    {
        if (Root is null) return;
        // 레시피 ROI (520, 380, 1460×1260) — Classification\README.md
        var (eng, versionId, images, expected) = await PrepareAsync("Classification", TaskType.Classification, ["OK", "cap", "pen", "tape"],
            SKRectI.Create(520, 380, 1460, 1260));
        var got = await TryAsync(eng, versionId, images.Values);

        double worst = 0;
        foreach (var (name, id) in images)
        {
            var vms = expected[name];
            var top = got[id].TopClasses![0];
            double diff = Math.Abs(top.Score - D(vms["Defect Classify.Confidence"]));
            worst = Math.Max(worst, diff);
            _out.WriteLine($"{name}: VMS {vms["Defect Classify.ClassName"]} {vms["Defect Classify.Confidence"]} · 돌려 보기 {top.ClassName} {top.Score:0.000000}");
            top.ClassName.Should().Be(vms["Defect Classify.ClassName"], name);
            diff.Should().BeLessThan(Close, name);
        }
        _out.WriteLine($"확률 최대 차이 {worst:0.000000}");
    }

    [Fact]
    public async Task Anomaly_matches_vms()
    {
        if (Root is null) return;
        var (eng, versionId, images, expected) = await PrepareAsync("Anomaly", TaskType.Anomaly, ["good", "defect"]);
        var got = await TryAsync(eng, versionId, images.Values);

        double worst = 0;
        foreach (var (name, id) in images)
        {
            var vms = expected[name];
            double vmsScore = D(vms["Fitting Anomaly.AnomalyScore"]), threshold = D(vms["Fitting Anomaly.Threshold"]);
            double score = got[id].MaxScore!.Value;
            worst = Math.Max(worst, Math.Abs(score - vmsScore));
            _out.WriteLine($"{name}: VMS {vmsScore:0.000000} · 돌려 보기 {score:0.000000} (문턱 {threshold:0.000})");
            (score < threshold).Should().Be(vmsScore < threshold, $"{name} 의 정상/이상 판정이 같아야 한다");
            score.Should().BeApproximately(vmsScore, Close, name);
            got[id].Heatmap.Should().StartWith("data:image/png;base64,");
        }
        _out.WriteLine($"점수 최대 차이 {worst:0.000000}");
    }

    [Fact]
    public async Task Rfdetr_segmentation_matches_vms()
    {
        if (Root is null) return;
        var (eng, versionId, images, expected) = await PrepareAsync("InstanceSeg", TaskType.Segmentation, ["T", "Y"]);
        var got = await TryAsync(eng, versionId, images.Values);
        const string p = "Fitting InstanceSeg.";
        const double vmsThreshold = 0.5;   // 레시피 ConfidenceThreshold
        // 전처리를 비트까지 맞췄으므로 상자는 반올림(1 px), 점수는 응답의 소수 넷째 자리까지만 다를 수 있다
        const double Tolerance = 1;

        foreach (var (name, id) in images)
        {
            var vms = expected[name];
            using var picture = SKBitmap.Decode(Path.Combine(Root!, "InstanceSeg", "images", name));
            int w = picture.Width, h = picture.Height;
            var mine = got[id].Detections.Where(d => d.Score >= vmsThreshold).ToList();
            int count = int.Parse(vms[p + "InstanceCount"]);
            _out.WriteLine($"{name}: VMS {count}개 · 돌려 보기 {mine.Count}개");
            mine.Should().HaveCount(count, name);

            for (int i = 0; i < Math.Min(count, 10); i++)
            {
                string k = $"{p}Inst{i}_";
                double x = D(vms[k + "X"]), y = D(vms[k + "Y"]), bw = D(vms[k + "Width"]), bh = D(vms[k + "Height"]);
                var match = mine.Where(d => d.ClassName == vms[k + "ClassName"])
                    .OrderBy(d => Math.Abs(d.X * w - x) + Math.Abs(d.Y * h - y)).FirstOrDefault();
                match.Should().NotBeNull($"{name} 인스턴스 {i}");
                _out.WriteLine($"  {vms[k + "ClassName"]} VMS {vms[k + "Score"]} ({x},{y} {bw}×{bh}, 마스크 {vms[k + "MaskPixels"]}) · " +
                               $"돌려 보기 {match!.Score:0.000000} ({match.X * w:0},{match.Y * h:0} {match.W * w:0}×{match.H * h:0})");
                match.Score.Should().BeApproximately(D(vms[k + "Score"]), Close, name);
                (match.X * w).Should().BeApproximately(x, Tolerance, name);
                (match.Y * h).Should().BeApproximately(y, Tolerance, name);
                (match.W * w).Should().BeApproximately(bw, Tolerance, name);
                (match.H * h).Should().BeApproximately(bh, Tolerance, name);

                // 마스크는 화면용으로 줄여 보내므로 덮은 비율로 본다
                using var mask = SKBitmap.Decode(Convert.FromBase64String(match.Mask!["data:image/png;base64,".Length..]));
                double on = 0;
                for (int my = 0; my < mask.Height; my++)
                    for (int mx = 0; mx < mask.Width; mx++)
                        if (mask.GetPixel(mx, my).Alpha > 0) on++;
                double ratio = on / (mask.Width * mask.Height), vmsRatio = D(vms[k + "MaskPixels"]) / (bw * bh);
                ratio.Should().BeApproximately(vmsRatio, 0.02, $"{name} 인스턴스 {i} 마스크");
            }
        }
    }

    [Fact]
    public async Task Dfine_detection_matches_vms()
    {
        if (Root is null) return;
        var (eng, versionId, images, expected) = await PrepareAsync("Detection", TaskType.Detection, ["T", "Y"]);
        var got = await TryAsync(eng, versionId, images.Values);
        const string p = "Fitting Detection.";
        // 레시피 Confidence · IoU (Detection\README.md) — 화면이 같은 값으로 거르는 규칙(DetectionOverlay)까지 거친다
        const double vmsConfidence = 0.5, vmsIou = 0.45;
        // 입력 픽셀 · 상자 반올림까지 같으므로 상자는 같은 정수 픽셀이어야 한다 (전에는 1 px 남짓 달랐다)
        const double Tolerance = 1e-6;
        string[] classes = ["T", "Y"];

        double worst = 0;
        foreach (var (name, id) in images)
        {
            var vms = expected[name];
            using var picture = SKBitmap.Decode(Path.Combine(Root!, "Detection", "images", name));
            int w = picture.Width, h = picture.Height;
            var mine = BODA.VMS.MLOps.Client.Shared.DetectionOverlay.Visible(got[id].Detections, vmsConfidence, vmsIou);
            int count = int.Parse(vms[p + "DetectionCount"]);
            _out.WriteLine($"{name}: VMS {count}개 · 돌려 보기 {mine.Count}개");
            mine.Should().HaveCount(count, name);

            for (int i = 0; i < Math.Min(count, 4); i++)
            {
                string k = $"{p}Det{i}_";
                string cls = classes[int.Parse(vms[k + "Class"])];
                double x = D(vms[k + "X"]), y = D(vms[k + "Y"]), bw = D(vms[k + "Width"]), bh = D(vms[k + "Height"]);
                var match = mine.Where(d => d.ClassName == cls)
                    .OrderBy(d => Math.Abs(d.X * w - x) + Math.Abs(d.Y * h - y)).FirstOrDefault();
                match.Should().NotBeNull($"{name} 객체 {i}");
                double diff = Math.Abs(match!.Score - D(vms[k + "Confidence"]));
                worst = Math.Max(worst, diff);
                _out.WriteLine($"  {cls} VMS {vms[k + "Confidence"]} ({x},{y} {bw}×{bh}) · " +
                               $"돌려 보기 {match.Score:0.000000} ({match.X * w:0.0},{match.Y * h:0.0} {match.W * w:0.0}×{match.H * h:0.0})");
                diff.Should().BeLessThan(Close, name);
                (match.X * w).Should().BeApproximately(x, Tolerance, name);
                (match.Y * h).Should().BeApproximately(y, Tolerance, name);
                (match.W * w).Should().BeApproximately(bw, Tolerance, name);
                (match.H * h).Should().BeApproximately(bh, Tolerance, name);
            }
        }
        _out.WriteLine($"점수 최대 차이 {worst:0.000000}");
    }

    private static byte[] Crop(byte[] png, SKRectI roi)
    {
        using var source = SKBitmap.Decode(png);
        using var cropped = new SKBitmap(roi.Width, roi.Height, source.ColorType, source.AlphaType);
        source.ExtractSubset(cropped, roi).Should().BeTrue();
        using var image = SKImage.FromBitmap(cropped);
        return image.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    /// <summary>따옴표 칸을 다루는 작은 CSV 읽기 (BOM 포함)</summary>
    private static List<Dictionary<string, string>> ReadCsv(string path)
    {
        var lines = File.ReadAllLines(path).Where(l => l.Length > 0).ToList();
        var header = Split(lines[0].TrimStart('\uFEFF'));
        return lines.Skip(1).Select(l =>
        {
            var cells = Split(l);
            return header.Select((h, i) => (h, v: i < cells.Count ? cells[i] : "")).ToDictionary(x => x.h, x => x.v);
        }).ToList();

        static List<string> Split(string line)
        {
            var cells = new List<string>();
            var cur = new System.Text.StringBuilder();
            bool quoted = false;
            foreach (char c in line)
            {
                if (c == '"') quoted = !quoted;
                else if (c == ',' && !quoted) { cells.Add(cur.ToString()); cur.Clear(); }
                else cur.Append(c);
            }
            cells.Add(cur.ToString());
            return cells;
        }
    }
}

/// <summary>GS 인스턴스 분할 모델은 138MB — 시험 서버 기본 상한(64MB)을 넘는다. 운영 기본값은 2GB.</summary>
public class LargeModelFactory : MlopsApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Mlops:MaxModelBytes", (512L * 1024 * 1024).ToString());
    }
}
