using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Contracts.Datasets;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Server.Data;
using BODA.VMS.MLOps.Server.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using static BODA.VMS.MLOps.Tests.Server.MlopsApiFactory;

namespace BODA.VMS.MLOps.Tests.Server;

/// <summary>
/// 굳은 분할 — 한 번 시험이면 계속 시험, 한 번 학습에 쓴 사진은 시험이 될 수 없다.
///
/// <para>모델을 채점하는 시험 사진은 그 모델이 학습 때 한 번도 보지 않은 것이어야 한다. 분할을 다시 나누거나
/// 사진을 뺐다 다시 담아 그 경계가 무너지면 점수가 실제보다 좋게 나오고, 오류는 나지 않는다.</para>
/// </summary>
public class SplitLockTests : IClassFixture<MlopsApiFactory>
{
    private readonly MlopsApiFactory _f;
    public SplitLockTests(MlopsApiFactory f) => _f = f;

    private static async Task<Guid[]> UploadAsync(HttpClient client, int count, int seed)
    {
        using var form = new MultipartFormDataContent();
        for (int i = 0; i < count; i++)
        {
            var part = new ByteArrayContent(DataManagementApiTests.MakePng(96, 72, SKColors.SlateGray, seed + i));
            part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(part, "files", $"lock-{Guid.NewGuid():N}.png");
        }
        var batch = (await (await client.PostAsync("/api/images", form)).Content.ReadFromJsonAsync<ImageUploadBatchDto>(Json))!;
        return batch.Results.Select(r => r.Image.Id).ToArray();
    }

    private static async Task<DatasetDto> DatasetAsync(HttpClient eng, TaskType task = TaskType.Detection, string[]? classes = null) =>
        (await (await eng.PostAsJsonAsync("/api/datasets",
            new CreateDatasetRequest($"lock-{Guid.NewGuid():N}"[..16], task, classes ?? ["defect"]), Json))
            .Content.ReadFromJsonAsync<DatasetDto>(Json))!;

    private static async Task<Dictionary<Guid, DatasetSplit>> SplitsAsync(HttpClient eng, Guid datasetId) =>
        (await eng.GetFromJsonAsync<ImagePageDto>($"/api/images?datasetId={datasetId}&inDataset=true&take=200", Json))!
            .Items.ToDictionary(i => i.Id, i => i.Split!.Value);

    /// <summary>라벨 없이도 담기게 떠서(검출의 배경 샘플) 라벨링 단계를 건너뛴다 — 여기서 보는 것은 분할이다</summary>
    private static async Task<HttpResponseMessage> SnapshotAsync(HttpClient eng, Guid datasetId) =>
        await eng.PostAsJsonAsync($"/api/datasets/{datasetId}/versions", new CreateSnapshotRequest(IncludeUnlabeled: true), Json);

    private static async Task<SetSplitResultDto> MoveAsync(HttpClient eng, Guid datasetId, DatasetSplit to, params Guid[] ids) =>
        (await (await eng.PostAsJsonAsync($"/api/datasets/{datasetId}/split", new SetSplitRequest(ids, to), Json))
            .Content.ReadFromJsonAsync<SetSplitResultDto>(Json))!;

    [Fact]
    public async Task 자동_분할은_시험을_남기고_판에_담긴_사진은_다시_나누지_않는다()
    {
        var eng = await _f.EngineerAsync();
        var dataset = await DatasetAsync(eng);
        var first = await UploadAsync(eng, 20, seed: 9000);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(first), Json);

        // 기본 비율은 70/15/15 — 시험이 0 이면 채점할 사진이 한 장도 없다
        var split = (await (await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/auto-split", new AutoSplitRequest(), Json))
            .Content.ReadFromJsonAsync<AutoSplitResultDto>(Json))!;
        (split.Train, split.Val, split.Test, split.Assigned, split.Locked).Should().Be((14, 3, 3, 20, 0));

        (await SnapshotAsync(eng, dataset.Id)).StatusCode.Should().Be(HttpStatusCode.Created);
        var frozen = await SplitsAsync(eng, dataset.Id);

        // 사진을 더 넣고 다시 나눈다 — 예전에는 전부를 다시 나눠 학습에 쓴 사진이 시험으로 갈 수 있었다
        var more = await UploadAsync(eng, 20, seed: 9100);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(more), Json);
        var again = (await (await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/auto-split", new AutoSplitRequest(), Json))
            .Content.ReadFromJsonAsync<AutoSplitResultDto>(Json))!;

        (again.Assigned, again.Locked).Should().Be((20, 20));
        (again.Train, again.Val, again.Test).Should().Be((28, 6, 6), "새 사진도 같은 비율로 나뉘어 전체 비율이 그대로다");
        var after = await SplitsAsync(eng, dataset.Id);
        foreach (var (id, was) in frozen) after[id].Should().Be(was, "판에 담긴 사진의 분할은 그대로여야 한다");
    }

    [Fact]
    public async Task 학습에_쓴_사진은_시험이_될_수_없고_시험_사진은_계속_시험이다()
    {
        var eng = await _f.EngineerAsync();
        var dataset = await DatasetAsync(eng);
        var ids = await UploadAsync(eng, 4, seed: 9200);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids), Json);
        Guid learned = ids[0], validated = ids[1], held = ids[2], fresh = ids[3];
        await MoveAsync(eng, dataset.Id, DatasetSplit.Val, validated);
        await MoveAsync(eng, dataset.Id, DatasetSplit.Test, held);

        // 판에 담기 전에는 어디로든 옮길 수 있다
        (await MoveAsync(eng, dataset.Id, DatasetSplit.Test, fresh)).Changed.Should().Be(1);
        (await MoveAsync(eng, dataset.Id, DatasetSplit.Train, fresh)).Changed.Should().Be(1);
        // fresh 는 데이터셋에서 빼 둔다 — 판에 담기지 않은 사진으로 남기려고
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images/remove", new DeleteImagesRequest([fresh]), Json);

        (await SnapshotAsync(eng, dataset.Id)).StatusCode.Should().Be(HttpStatusCode.Created);

        // 한꺼번에 시험으로 — 학습 · 검증에 쓴 두 장은 남고, 이유별로 세어 돌려준다
        var toTest = await MoveAsync(eng, dataset.Id, DatasetSplit.Test, learned, validated, held);
        (toTest.Changed, toTest.KeptLearned, toTest.KeptHeldOut).Should().Be((0, 2, 0));

        // 시험 사진은 학습으로 못 간다
        var toTrain = await MoveAsync(eng, dataset.Id, DatasetSplit.Train, held);
        (toTrain.Changed, toTrain.KeptHeldOut).Should().Be((0, 1));

        // 학습 ↔ 검증은 오간다 — 둘 다 모델이 본 사진이다
        (await MoveAsync(eng, dataset.Id, DatasetSplit.Val, learned)).Changed.Should().Be(1);

        var splits = await SplitsAsync(eng, dataset.Id);
        (splits[learned], splits[validated], splits[held]).Should().Be((DatasetSplit.Val, DatasetSplit.Val, DatasetSplit.Test));
    }

    [Fact]
    public async Task 뺐다가_다시_담아도_굳은_쓰임을_따른다()
    {
        var eng = await _f.EngineerAsync();
        var dataset = await DatasetAsync(eng);
        var ids = await UploadAsync(eng, 2, seed: 9300);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids), Json);
        Guid learned = ids[0], held = ids[1];
        await MoveAsync(eng, dataset.Id, DatasetSplit.Test, held);
        (await SnapshotAsync(eng, dataset.Id)).StatusCode.Should().Be(HttpStatusCode.Created);

        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images/remove", new DeleteImagesRequest(ids), Json);
        // 학습에 쓴 사진을 시험으로, 시험 사진을 학습으로 다시 담으려 한다
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest([learned], DatasetSplit.Test), Json);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest([held], DatasetSplit.Train), Json);

        var splits = await SplitsAsync(eng, dataset.Id);
        (splits[learned], splits[held]).Should().Be((DatasetSplit.Train, DatasetSplit.Test));
    }

    [Fact]
    public async Task 규칙이_생기기_전에_뜬_판에서_쓰임을_채우고_어긋난_분할로는_판을_뜨지_못한다()
    {
        var eng = await _f.EngineerAsync();
        var dataset = await DatasetAsync(eng);
        var ids = await UploadAsync(eng, 3, seed: 9400);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids), Json);
        Guid learned = ids[0], held = ids[1], drifted = ids[2];
        await MoveAsync(eng, dataset.Id, DatasetSplit.Test, held);
        (await SnapshotAsync(eng, dataset.Id)).StatusCode.Should().Be(HttpStatusCode.Created);   // 판 1: drifted 는 학습

        using (var scope = _f.Services.CreateScope())
        {
            // 옛 서버의 모습으로 되돌린다 — 굳은 분할이 없고, 그 사이 누군가 다시 나눠 drifted 가 시험이 됐고, 그대로 판 2 를 떴다
            var db = scope.ServiceProvider.GetRequiredService<MlopsDbContext>();
            db.DatasetSplitLocks.RemoveRange(db.DatasetSplitLocks.Where(l => l.DatasetId == dataset.Id));
            await db.SaveChangesAsync();
        }
        (await MoveAsync(eng, dataset.Id, DatasetSplit.Test, drifted)).Changed.Should().Be(1);
        (await SnapshotAsync(eng, dataset.Id)).StatusCode.Should().Be(HttpStatusCode.Created);   // 판 2: drifted 는 시험
        using (var scope = _f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MlopsDbContext>();
            db.DatasetSplitLocks.RemoveRange(db.DatasetSplitLocks.Where(l => l.DatasetId == dataset.Id));
            await db.SaveChangesAsync();

            // 서버가 뜰 때 하는 일
            var filled = await scope.ServiceProvider.GetRequiredService<DatasetSnapshotService>().BackfillSplitLocksAsync(default);
            filled.Should().BeGreaterThanOrEqualTo(3);

            var locks = await db.DatasetSplitLocks.AsNoTracking().Where(l => l.DatasetId == dataset.Id)
                .ToDictionaryAsync(l => l.ImageId, l => l.HeldOut);
            locks[learned].Should().BeFalse();
            locks[held].Should().BeTrue("담긴 판마다 시험이었다");
            locks[drifted].Should().BeFalse("한 번이라도 학습에 쓰였으면 시험이 될 수 없다");

            // 두 번째부터는 할 일이 없다
            (await scope.ServiceProvider.GetRequiredService<DatasetSnapshotService>().BackfillSplitLocksAsync(default))
                .Should().Be(0);
        }

        // drifted 는 지금도 시험으로 지정돼 있다 — 그대로는 판을 뜨지 못하고, 이유를 말한다
        var blocked = await SnapshotAsync(eng, dataset.Id);
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorAsync(blocked))!.Message.Should().Contain("학습·검증에 쓴 사진 1장이 시험으로");

        // 되돌리면 뜬다
        (await MoveAsync(eng, dataset.Id, DatasetSplit.Train, drifted)).Changed.Should().Be(1);
        (await SnapshotAsync(eng, dataset.Id)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task OCR_내보내기는_시험_사진을_검증에_합치지_않고_따로_낸다()
    {
        // 합쳐 내던 동안은 OCR 에 채점용으로 떼어 둔 사진이 없었다 — 학습 스크립트가 검증 몫으로 다 읽었다
        var eng = await _f.EngineerAsync();
        var dataset = await DatasetAsync(eng, TaskType.Ocr, ["text"]);
        var ids = await UploadAsync(eng, 3, seed: 9500);
        await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/images", new AddImagesRequest(ids), Json);
        string[] texts = ["TRAIN-1", "VAL-2", "TEST-3"];
        for (int i = 0; i < 3; i++)
            (await eng.PutAsJsonAsync($"/api/datasets/{dataset.Id}/images/{ids[i]}/labels", new SaveLabelsRequest(
                [new AnnotationDto(AnnotationShape.Text, "text", 0.1, 0.1, 0.5, 0.3, Text: texts[i])], true), Json)).EnsureSuccessStatusCode();
        await MoveAsync(eng, dataset.Id, DatasetSplit.Val, ids[1]);
        await MoveAsync(eng, dataset.Id, DatasetSplit.Test, ids[2]);

        var version = (await (await eng.PostAsJsonAsync($"/api/datasets/{dataset.Id}/versions", new CreateSnapshotRequest(), Json))
            .Content.ReadFromJsonAsync<DatasetVersionDto>(Json))!;
        using var zip = new ZipArchive(new MemoryStream(
            await (await eng.GetAsync($"/api/dataset-versions/{version.Id}/export")).Content.ReadAsByteArrayAsync()));

        string Read(string name) { using var r = new StreamReader(zip.GetEntry(name)!.Open()); return r.ReadToEnd(); }
        Read("train_rec.txt").Should().Contain("TRAIN-1").And.NotContain("TEST-3");
        Read("val_rec.txt").Should().Contain("VAL-2").And.NotContain("TEST-3", "학습 스크립트가 검증으로 읽는 파일에 시험 사진이 섞이면 안 된다");
        Read("test_rec.txt").Should().Contain("TEST-3").And.StartWith("test_crops/");
        zip.Entries.Count(e => e.FullName.StartsWith("test_crops/")).Should().Be(1);
        // 문자 사전에는 시험 글자도 들어간다 — 사전은 모델이 낼 수 있는 글자의 목록이지 학습 데이터가 아니다
        Read("dict.txt").Should().Contain("S");
    }

    [Theory]
    [InlineData(null, DatasetSplit.Test, true)]
    [InlineData(null, DatasetSplit.Train, true)]
    [InlineData(true, DatasetSplit.Test, true)]
    [InlineData(true, DatasetSplit.Train, false)]
    [InlineData(true, DatasetSplit.Val, false)]
    [InlineData(false, DatasetSplit.Train, true)]
    [InlineData(false, DatasetSplit.Val, true)]
    [InlineData(false, DatasetSplit.Test, false)]
    public void 옮길_수_있는_곳(bool? heldOut, DatasetSplit to, bool allowed) =>
        SplitLock.CanMove(heldOut, to).Should().Be(allowed);
}
