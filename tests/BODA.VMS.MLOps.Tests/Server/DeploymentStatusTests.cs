using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BODA.VMS.MLOps.Contracts.Lines;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Server.Services;
using BODA.VMS.MLOps.Tests.TestAssets;
using FluentAssertions;
using static BODA.VMS.MLOps.Tests.Server.MlopsApiFactory;

namespace BODA.VMS.MLOps.Tests.Server;

/// <summary>
/// 배포 현황 — 라인이 실제로 무엇을 받아 갔는가. 사람이 적는 기록이 아니라 라인이 참조를 풀 때 남는 배포 기록에서 나온다.
/// 라인은 레시피를 열 때만 참조를 다시 풀므로, 승격한 뒤 라인이 따라왔는지 아직인지가 여기서 갈려야 한다.
/// </summary>
public class DeploymentStatusTests : IClassFixture<MlopsApiFactory>
{
    private readonly MlopsApiFactory _f;
    public DeploymentStatusTests(MlopsApiFactory f) => _f = f;

    private async Task<HttpClient> LineAsync(string lineId)
    {
        var admin = await _f.AdminAsync();
        var res = await admin.PostAsJsonAsync("/api/line-clients", new CreateLineClientRequest($"dep-{Guid.NewGuid():N}"[..18], lineId), Json);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var client = _f.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            (await res.Content.ReadFromJsonAsync<CreateLineClientResponse>(Json))!.Token);
        return client;
    }

    private static async Task<ModelVersionDto> UploadAsync(HttpClient eng, Guid modelId, string stub) =>
        (await (await UploadVersionAsync(eng, modelId, OnnxStubs.Bytes(stub), new VersionUploadMeta(Classes: ["good", "defect"])))
            .Content.ReadFromJsonAsync<ModelVersionDto>(Json))!;

    private static async Task PromoteAsync(HttpClient who, Guid versionId, ModelStage stage) =>
        (await who.PostAsJsonAsync($"/api/model-versions/{versionId}/promote", new PromoteRequest(stage), Json)).EnsureSuccessStatusCode();

    private static async Task<DeploymentRowDto?> RowAsync(HttpClient eng, string lineId, string asked) =>
        (await eng.GetFromJsonAsync<DeploymentReportDto>("/api/deployments", Json))!.Rows
            .SingleOrDefault(r => r.LineId == lineId && r.Asked == asked);

    [Fact]
    public async Task 운영_추종_라인은_승격을_레시피를_다시_열_때_따라온다()
    {
        var eng = await _f.EngineerAsync();
        var admin = await _f.AdminAsync();
        var lineId = $"DEP-{Guid.NewGuid():N}"[..12];
        var line = await LineAsync(lineId);
        var model = await CreateModelAsync(eng, $"dep-{Guid.NewGuid():N}"[..12], TaskType.Detection, ["good", "defect"]);
        var v1 = await UploadAsync(eng, model.Id, OnnxStubs.DeployWithMeta);
        var v2 = await UploadAsync(eng, model.Id, OnnxStubs.DeployNoMeta);
        await PromoteAsync(eng, v1.Id, ModelStage.Staging);
        await PromoteAsync(admin, v1.Id, ModelStage.Production);

        (await RowAsync(eng, lineId, "production")).Should().BeNull("아직 아무것도 받아 가지 않았다");

        // 라인이 레시피를 연다 — 참조를 풀고 파일을 받는다
        (await line.GetAsync($"/api/models/{model.Id}/resolve?stage=production")).EnsureSuccessStatusCode();
        (await line.GetAsync($"/api/model-versions/{v1.Id}/artifact")).EnsureSuccessStatusCode();
        var row = (await RowAsync(eng, lineId, "production"))!;
        row.State.Should().Be(DeploymentState.UpToDate);
        (row.DeliveredNumber, row.TargetNumber, row.ModelName).Should().Be((1, 1, model.Name));
        row.DownloadedAt.Should().NotBeNull();

        // v2 를 운영으로 올린다. 라인은 아직 레시피를 다시 열지 않았다 — v1 을 들고 있다
        await PromoteAsync(eng, v2.Id, ModelStage.Staging);
        await PromoteAsync(admin, v2.Id, ModelStage.Production);
        row = (await RowAsync(eng, lineId, "production"))!;
        row.State.Should().Be(DeploymentState.Behind);
        (row.DeliveredNumber, row.DeliveredStage, row.TargetNumber).Should().Be((1, ModelStage.Staging, 2));
        row.Detail.Should().Contain("레시피를 다시 열면");

        // 라인이 레시피를 다시 연다
        (await line.GetAsync($"/api/models/{model.Id}/resolve?stage=production")).EnsureSuccessStatusCode();
        row = (await RowAsync(eng, lineId, "production"))!;
        (row.State, row.DeliveredNumber).Should().Be((DeploymentState.UpToDate, 2));

        // 운영에서 내리기만 했다 — 라인이 다음에 물으면 받을 것이 없다
        await PromoteAsync(admin, v2.Id, ModelStage.Staging);
        row = (await RowAsync(eng, lineId, "production"))!;
        row.State.Should().Be(DeploymentState.WillBeRefused);
        row.TargetNumber.Should().BeNull();
        row.Detail.Should().Contain("운영 단계에 버전이 없습니다");

        // 라인이 실제로 물어 거절당했다
        (await line.GetAsync($"/api/models/{model.Id}/resolve?stage=production")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        row = (await RowAsync(eng, lineId, "production"))!;
        row.State.Should().Be(DeploymentState.Refused);
        row.RefusedAt.Should().NotBeNull();
        row.DeliveredNumber.Should().Be(2, "거절되기 전에 마지막으로 받아 간 것은 남겨 보여 준다 — 캐시에 있던 것이 무엇인지 알아야 한다");
    }

    [Fact]
    public async Task 버전을_고정한_라인은_그_버전의_단계를_따라_갈린다()
    {
        var eng = await _f.EngineerAsync();
        var lineId = $"PIN-{Guid.NewGuid():N}"[..12];
        var line = await LineAsync(lineId);
        var model = await CreateModelAsync(eng, $"pin-{Guid.NewGuid():N}"[..12], TaskType.Detection, ["good", "defect"]);
        var v1 = await UploadAsync(eng, model.Id, OnnxStubs.DeployWithMeta);

        // 후보를 고정한 레시피 — 서버가 내주지 않는다
        (await line.GetAsync($"/api/models/{model.Id}/resolve?version=1")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var row = (await RowAsync(eng, lineId, "v1"))!;
        row.State.Should().Be(DeploymentState.Refused);
        row.DeliveredNumber.Should().BeNull();
        row.Detail.Should().Contain("후보 단계라 내주지 않았습니다");

        // 스테이징으로 올리면 받을 수 있다 — 라인이 다시 묻기 전까지는 "거절됨" 이지만 무엇을 하면 되는지가 바뀐다
        await PromoteAsync(eng, v1.Id, ModelStage.Staging);
        (await RowAsync(eng, lineId, "v1"))!.Detail.Should().Contain("지금은 v1 이(가) 스테이징 단계라 받을 수 있습니다");

        (await line.GetAsync($"/api/models/{model.Id}/resolve?version=1")).EnsureSuccessStatusCode();
        row = (await RowAsync(eng, lineId, "v1"))!;
        (row.State, row.DeliveredNumber, row.TargetStage).Should().Be((DeploymentState.UpToDate, 1, ModelStage.Staging));

        // 후보로 내린다 — 라인이 다음에 레시피를 열면 못 받는다
        await PromoteAsync(eng, v1.Id, ModelStage.Candidate);
        row = (await RowAsync(eng, lineId, "v1"))!;
        row.State.Should().Be(DeploymentState.WillBeRefused);
        row.Detail.Should().Contain("고정한 v1 이(가) 후보 단계입니다");
    }

    [Fact]
    public async Task 배포_현황은_엔지니어_이상만_본다()
    {
        // 라인 토큰 하나로 다른 라인이 무엇을 쓰는지까지 보이면 안 된다
        var line = await LineAsync($"SCOPE-{Guid.NewGuid():N}"[..12]);
        (await line.GetAsync("/api/deployments")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await (await _f.ViewerAsync()).GetAsync("/api/deployments")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await (await _f.EngineerAsync()).GetAsync("/api/deployments")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("production", ModelStage.Production, null)]
    [InlineData("Staging", ModelStage.Staging, null)]
    [InlineData("v12", null, 12)]
    [InlineData("V3", null, 3)]
    [InlineData("v0", null, null)]
    [InlineData("vx", null, null)]
    [InlineData("", null, null)]
    public void 라인이_달라고_한_것을_읽는다(string asked, ModelStage? stage, int? number) =>
        DeploymentStatus.ParseAsked(asked).Should().Be((stage, number));

    [Fact]
    public void 상태_규칙()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        DeploymentStatus.Evaluate(false, a, a, ModelStage.Production).Should().Be(DeploymentState.UpToDate);
        DeploymentStatus.Evaluate(false, a, b, ModelStage.Production).Should().Be(DeploymentState.Behind);
        DeploymentStatus.Evaluate(false, a, null, null).Should().Be(DeploymentState.WillBeRefused);
        // 고정한 버전이 후보·폐기가 됐다 — 라인이 들고 있는 것과 같은 버전이어도 다음에는 못 받는다
        DeploymentStatus.Evaluate(false, a, a, ModelStage.Candidate).Should().Be(DeploymentState.WillBeRefused);
        DeploymentStatus.Evaluate(false, a, a, ModelStage.Retired).Should().Be(DeploymentState.WillBeRefused);
        DeploymentStatus.Evaluate(true, a, a, ModelStage.Production).Should().Be(DeploymentState.Refused);
    }
}
