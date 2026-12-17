using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Contracts.Datasets;
using BODA.VMS.MLOps.Contracts.Auth;
using BODA.VMS.MLOps.Contracts.Lines;
using BODA.VMS.MLOps.Contracts.Members;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Contracts.Pretrained;
using BODA.VMS.MLOps.Contracts.Training;
using BODA.VMS.MLOps.Contracts.Workers;
using BODA.VMS.MLOps.Core.Domain;

namespace BODA.VMS.MLOps.Client.Services;

/// <summary>서버가 돌려준 ApiError 를 그대로 들고 있는 예외 — 화면이 code 별로 안내를 다르게 낸다</summary>
public sealed class MlopsApiException(HttpStatusCode status, ApiError error) : Exception(error.Message)
{
    public HttpStatusCode Status { get; } = status;
    public ApiError Error { get; } = error;
    public string Code => Error.Code;

    /// <summary>details 까지 붙인 사용자용 한 줄</summary>
    public string Describe() =>
        Error.Details is { Count: > 0 } d ? $"{Error.Message} ({string.Join("; ", d)})" : Error.Message;
}

/// <summary>MLOps 서버 API 클라이언트. 같은 오리진의 /api 를 호출한다.</summary>
public sealed class MlopsApi(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = MlopsJson.Options;

    // ───────────── 모델 ─────────────

    public Task<List<ModelDto>> ModelsAsync(TaskType? taskType = null, bool archived = false)
    {
        var q = $"/api/models?archived={archived.ToString().ToLowerInvariant()}";
        if (taskType is not null) q += $"&taskType={Camel(taskType.Value)}";
        return GetAsync<List<ModelDto>>(q);
    }

    public Task<ModelDto> ModelAsync(Guid id) => GetAsync<ModelDto>($"/api/models/{id}");
    public Task<ModelDto> CreateModelAsync(CreateModelRequest req) => PostAsync<CreateModelRequest, ModelDto>("/api/models", req);
    public Task<ModelDto> UpdateModelAsync(Guid id, UpdateModelRequest req) => SendJsonAsync<UpdateModelRequest, ModelDto>(HttpMethod.Patch, $"/api/models/{id}", req);
    /// <summary>계열 삭제 — 버전·작업이 걸려 있으면 409. 쓰던 계열을 치우는 것은 보관(UpdateModelAsync)이다.</summary>
    public Task DeleteModelAsync(Guid id) => SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/models/{id}"));
    public Task<List<ModelVersionDto>> VersionsAsync(Guid modelId) => GetAsync<List<ModelVersionDto>>($"/api/models/{modelId}/versions");
    public Task<ModelVersionDto> VersionAsync(Guid id) => GetAsync<ModelVersionDto>($"/api/model-versions/{id}");
    /// <summary>버전 삭제 — Staging·Production 은 409, Retired 는 Admin 만.</summary>
    public Task DeleteModelVersionAsync(Guid id) => SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/model-versions/{id}"));
    /// <summary>고른 사진에 그 버전을 돌린다 (검출 · Engineer 이상). 신뢰도 문턱은 화면이 결과에서 바로 거른다.</summary>
    /// <param name="datasetId">사진을 고른 데이터셋 — OCR 은 그 데이터셋의 글자 상자마다 읽고 라벨과 견준다</param>
    public Task<TryModelResultDto> TryModelAsync(Guid versionId, Guid[] imageIds, Guid? datasetId = null) =>
        PostAsync<TryModelRequest, TryModelResultDto>($"/api/model-versions/{versionId}/try", new TryModelRequest(imageIds, datasetId));
    // 평가 — 굳은 판의 시험 사진에 돌려 정답과 견준다 (Engineer 이상). 서버 안에서 차례로 돌므로 만들면 곧바로 돌아온다.
    public Task<List<EvaluationDto>> EvaluationsAsync(Guid versionId) => GetAsync<List<EvaluationDto>>($"/api/model-versions/{versionId}/evaluations");
    public Task<EvaluationDto> CreateEvaluationAsync(Guid versionId, CreateEvaluationRequest req) =>
        PostAsync<CreateEvaluationRequest, EvaluationDto>($"/api/model-versions/{versionId}/evaluations", req);
    public Task<EvaluationDetailDto> EvaluationAsync(Guid id) => GetAsync<EvaluationDetailDto>($"/api/evaluations/{id}");
    public Task<EvaluationComparisonDto> EvaluationComparisonAsync(Guid id) => GetAsync<EvaluationComparisonDto>($"/api/evaluations/{id}/comparison");
    public Task<EvaluationSummaryDto> EvaluationSummaryAsync(Guid versionId) => GetAsync<EvaluationSummaryDto>($"/api/model-versions/{versionId}/evaluation-summary");
    public Task DeleteEvaluationAsync(Guid id) => SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/evaluations/{id}"));
    public Task<ModelVersionDto> PromoteAsync(Guid versionId, PromoteRequest req) => PostAsync<PromoteRequest, ModelVersionDto>($"/api/model-versions/{versionId}/promote", req);
    /// <summary>라인 배포 이력 — 어느 라인이 어느 버전을 언제 받아 갔는지 (Engineer 이상).</summary>
    public Task<List<ModelDeliveryDto>> DeliveriesAsync(Guid modelId, Guid? versionId = null, int take = 100) =>
        GetAsync<List<ModelDeliveryDto>>($"/api/models/{modelId}/deliveries?take={take}"
            + (versionId is { } v ? $"&versionId={v}" : ""));

    public static string ArtifactUrl(Guid versionId) => $"/api/model-versions/{versionId}/artifact";

    /// <summary>ONNX 업로드 — file 파트 + meta(json) 파트</summary>
    public async Task<ModelVersionDto> UploadVersionAsync(Guid modelId, string fileName, Stream content, VersionUploadMeta meta, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        form.Add(new StringContent(JsonSerializer.Serialize(meta, Json), Encoding.UTF8, "application/json"), "meta");
        using var res = await http.PostAsync($"/api/models/{modelId}/versions", form, ct);
        return await ReadAsync<ModelVersionDto>(res);
    }

    // ───────────── 배포 현황 ─────────────

    /// <summary>라인마다 어느 모델 참조로 어느 버전을 받아 갔고, 그 참조가 지금 무엇을 가리키는지 (Engineer 이상).</summary>
    public Task<DeploymentReportDto> DeploymentsAsync() => GetAsync<DeploymentReportDto>("/api/deployments");

    /// <summary>감사 로그 (Admin). 기간은 UTC — to 는 그 시각을 넣지 않는다.</summary>
    public Task<BODA.VMS.MLOps.Contracts.Audit.AuditLogPageDto> AuditAsync(DateTime? fromUtc, DateTime? toUtc,
        string? category, string? action, string? actor, int skip, int take)
    {
        var q = $"/api/audit?skip={skip}&take={take}";
        if (fromUtc is { } f) q += $"&from={Uri.EscapeDataString(f.ToString("O"))}";
        if (toUtc is { } t) q += $"&to={Uri.EscapeDataString(t.ToString("O"))}";
        if (!string.IsNullOrWhiteSpace(category)) q += $"&category={Uri.EscapeDataString(category)}";
        if (!string.IsNullOrWhiteSpace(action)) q += $"&action={Uri.EscapeDataString(action.Trim())}";
        if (!string.IsNullOrWhiteSpace(actor)) q += $"&actor={Uri.EscapeDataString(actor.Trim())}";
        return GetAsync<BODA.VMS.MLOps.Contracts.Audit.AuditLogPageDto>(q);
    }


    // ───────────── 워커 ─────────────

    public Task<List<WorkerDto>> WorkersAsync() => GetAsync<List<WorkerDto>>("/api/workers");
    public Task<CreateWorkerResponse> CreateWorkerAsync(CreateWorkerRequest req) => PostAsync<CreateWorkerRequest, CreateWorkerResponse>("/api/workers", req);
    public Task<CreateWorkerResponse> RotateWorkerTokenAsync(Guid id) => PostAsync<object?, CreateWorkerResponse>($"/api/workers/{id}/rotate-token", null);
    public Task<WorkerDto> DisableWorkerAsync(Guid id, string? reason) => PostAsync<object, WorkerDto>($"/api/workers/{id}/disable", new { reason });
    public Task<WorkerDto> EnableWorkerAsync(Guid id) => PostAsync<object?, WorkerDto>($"/api/workers/{id}/enable", null);
    public Task<ScriptsManifest> ScriptsAsync() => GetAsync<ScriptsManifest>("/api/workers/scripts");

    // ───────────── 학습 작업 ─────────────

    public Task<List<TrainingJobDto>> JobsAsync(TrainingJobState? state = null, Guid? modelId = null, int take = 100)
    {
        var q = $"/api/training-jobs?take={take}";
        if (state is not null) q += $"&state={Camel(state.Value)}";
        if (modelId is not null) q += $"&modelId={modelId}";
        return GetAsync<List<TrainingJobDto>>(q);
    }

    public Task<TrainingJobDto> JobAsync(Guid id) => GetAsync<TrainingJobDto>($"/api/training-jobs/{id}");
    public Task<TrainingJobDto> CreateJobAsync(CreateTrainingJobRequest req) => PostAsync<CreateTrainingJobRequest, TrainingJobDto>("/api/training-jobs", req);
    public Task<TrainingJobDto> CancelJobAsync(Guid id, string? reason) => PostAsync<CancelJobRequest, TrainingJobDto>($"/api/training-jobs/{id}/cancel", new CancelJobRequest(reason));
    /// <summary>끝난 작업 삭제 — 로그·아티팩트가 함께 간다. 결과 모델 버전이 있으면 409.</summary>
    public Task DeleteJobAsync(Guid id) => SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/training-jobs/{id}"));
    public Task<TrainingJobDto> RetryJobAsync(Guid id) => PostAsync<object?, TrainingJobDto>($"/api/training-jobs/{id}/retry", null);
    public Task<JobLogPage> JobLogsAsync(Guid id, long from = 0, int take = 500) => GetAsync<JobLogPage>($"/api/training-jobs/{id}/logs?from={from}&take={take}");
    public Task<List<JobArtifactDto>> JobArtifactsAsync(Guid id) => GetAsync<List<JobArtifactDto>>($"/api/training-jobs/{id}/artifacts");

    /// <summary>아티팩트 본문 (Bearer 로 받아 화면에 인라인으로 보일 때 — &lt;img src&gt; 는 Authorization 헤더를 못 붙인다). 없으면 null.</summary>
    public async Task<byte[]?> JobArtifactBytesAsync(Guid id, JobArtifactKind kind)
    {
        // 라우트의 열거형은 응답 JSON 과 같은 camelCase 다 (EnumBinding.Parse)
        var name = char.ToLowerInvariant(kind.ToString()[0]) + kind.ToString()[1..];
        using var res = await http.GetAsync($"/api/training-jobs/{id}/artifacts/{name}");
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        if (!res.IsSuccessStatusCode) throw await ToExceptionAsync(res);
        return await res.Content.ReadAsByteArrayAsync();
    }

    /// <summary>로그 한 벌(머리말 + 워커 train.log, 없으면 서버 로그 줄) 받기 링크. 파일 이름은 서버가 정한다.</summary>
    public static string JobLogUrl(Guid id) => $"/api/training-jobs/{id}/log";

    /// <summary>서버의 학습 로그 보관 폴더 (Mlops:LogArchiveDir)</summary>
    public Task<LogArchiveInfo> LogArchiveAsync() => GetAsync<LogArchiveInfo>("/api/training/log-archive");

    public sealed record HyperparamSpecDto(string Key, string Type, double? Min, double? Max, string[]? Choices, string? Default);
    public Task<List<HyperparamSpecDto>> HyperparamsAsync(TrainingScript script) => GetAsync<List<HyperparamSpecDto>>($"/api/training/hyperparams/{Camel(script)}");

    /// <summary>이 서버에서 쓸 수 있는 학습 스크립트. 워커에 프레임워크가 없는 것은 빠져 있다.</summary>
    public Task<List<string>> EnabledScriptsAsync() => GetAsync<List<string>>("/api/training/scripts");

    // ───────────── 데이터셋 (라벨링 대상 묶음) ─────────────

    public Task<List<DatasetDto>> DatasetListAsync(TaskType? taskType = null, bool archived = false)
    {
        var q = $"/api/datasets?archived={archived.ToString().ToLowerInvariant()}";
        if (taskType is not null) q += $"&taskType={Camel(taskType.Value)}";
        return GetAsync<List<DatasetDto>>(q);
    }

    public Task<DatasetDto> DatasetAsync(Guid id) => GetAsync<DatasetDto>($"/api/datasets/{id}");
    public Task<DatasetDto> CreateDatasetAsync(CreateDatasetRequest req) => PostAsync<CreateDatasetRequest, DatasetDto>("/api/datasets", req);
    public Task<DatasetDto> UpdateDatasetAsync(Guid id, UpdateDatasetRequest req) => SendJsonAsync<UpdateDatasetRequest, DatasetDto>(HttpMethod.Patch, $"/api/datasets/{id}", req);
    public Task DeleteDatasetAsync(Guid id) => SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/datasets/{id}"));

    private sealed record CountResponse(int Added, int Removed, int Changed);

    public Task<object> AddImagesAsync(Guid datasetId, Guid[] imageIds, DatasetSplit split) =>
        PostAsync<AddImagesRequest, object>($"/api/datasets/{datasetId}/images", new AddImagesRequest(imageIds, split));
    public Task<object> RemoveImagesAsync(Guid datasetId, Guid[] imageIds) =>
        PostAsync<DeleteImagesRequest, object>($"/api/datasets/{datasetId}/images/remove", new DeleteImagesRequest(imageIds));
    /// <summary>고른 사진의 분할을 바꾼다. 판에 담겨 굳은 사진은 옮기지 않고 몇 장인지 돌려준다.</summary>
    public Task<SetSplitResultDto> SetSplitAsync(Guid datasetId, Guid[] imageIds, DatasetSplit split) =>
        PostAsync<SetSplitRequest, SetSplitResultDto>($"/api/datasets/{datasetId}/split", new SetSplitRequest(imageIds, split));
    /// <summary>아직 굳지 않은 사진만 비율로 나눈다 (기본 학습 70 · 검증 15 · 시험 15).</summary>
    public Task<AutoSplitResultDto> AutoSplitAsync(Guid datasetId) =>
        PostAsync<AutoSplitRequest, AutoSplitResultDto>($"/api/datasets/{datasetId}/auto-split", new AutoSplitRequest());

    public Task<DatasetVersionDto> CreateSnapshotAsync(Guid datasetId, CreateSnapshotRequest req) =>
        PostAsync<CreateSnapshotRequest, DatasetVersionDto>($"/api/datasets/{datasetId}/versions", req);

    // ───────────── 이미지 풀 ─────────────

    public Task<ImagePageDto> ImagesAsync(Guid? datasetId = null, bool? inDataset = null, ImageSource? source = null,
        string? tag = null, string? search = null, LabelStatus? labelStatus = null, int skip = 0, int take = 60)
    {
        var q = $"/api/images?skip={skip}&take={take}";
        if (datasetId is not null) q += $"&datasetId={datasetId}";
        if (inDataset is not null) q += $"&inDataset={inDataset.Value.ToString().ToLowerInvariant()}";
        if (source is not null) q += $"&source={Camel(source.Value)}";
        if (labelStatus is not null) q += $"&labelStatus={Camel(labelStatus.Value)}";
        if (!string.IsNullOrWhiteSpace(tag)) q += $"&tag={Uri.EscapeDataString(tag)}";
        if (!string.IsNullOrWhiteSpace(search)) q += $"&search={Uri.EscapeDataString(search)}";
        return GetAsync<ImagePageDto>(q);
    }

    public Task<ImageDto> ImageAsync(Guid id) => GetAsync<ImageDto>($"/api/images/{id}");

    /// <summary>여러 장을 한 번에 올린다. 잘못된 파일이 섞여도 나머지는 등록된다.</summary>
    public async Task<ImageUploadBatchDto> UploadImagesAsync(
        IReadOnlyList<(string Name, Stream Content)> files, ImageSource source, string? lineId, string[] tags, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        foreach (var (name, content) in files)
        {
            var part = new StreamContent(content);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(part, "files", name);
        }
        form.Add(new StringContent(Camel(source)), "source");
        if (!string.IsNullOrWhiteSpace(lineId)) form.Add(new StringContent(lineId), "lineId");
        if (tags.Length > 0) form.Add(new StringContent(string.Join(',', tags)), "tags");

        using var res = await http.PostAsync("/api/images", form, ct);
        return await ReadAsync<ImageUploadBatchDto>(res);
    }

    public Task TagImagesAsync(Guid[] imageIds, string[] add, string[] remove) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/images/tags")
        { Content = JsonContent.Create(new TagImagesRequest(imageIds, add, remove), options: Json) });

    private sealed record DeletedResponse(int Deleted);

    /// <summary>풀에서 영구 삭제 — 데이터셋 버전(스냅샷)에 들어간 사진이 섞여 있으면 409 로 전부 막힌다.</summary>
    public Task<CropImagesResultDto> CropImagesAsync(CropImagesRequest request) =>
        PostAsync<CropImagesRequest, CropImagesResultDto>("/api/images/crop", request);

    public async Task<int> DeleteImagesAsync(Guid[] imageIds) =>
        (await PostAsync<DeleteImagesRequest, DeletedResponse>("/api/images/delete", new DeleteImagesRequest(imageIds))).Deleted;

    public Task<List<DuplicateGroupDto>> DuplicatesAsync(int take = 500) =>
        GetAsync<List<DuplicateGroupDto>>($"/api/images/duplicates?take={take}");

    // ───────────── 라벨링 ─────────────

    public Task<ImageLabelsDto> LabelsAsync(Guid datasetId, Guid imageId) =>
        GetAsync<ImageLabelsDto>($"/api/datasets/{datasetId}/images/{imageId}/labels");

    public Task<ImageLabelsDto> SaveLabelsAsync(Guid datasetId, Guid imageId, SaveLabelsRequest req) =>
        SendJsonAsync<SaveLabelsRequest, ImageLabelsDto>(HttpMethod.Put, $"/api/datasets/{datasetId}/images/{imageId}/labels", req);

    public Task<ImageLabelsDto> LockImageAsync(Guid datasetId, Guid imageId) =>
        PostAsync<object?, ImageLabelsDto>($"/api/datasets/{datasetId}/images/{imageId}/lock", null);

    public Task UnlockImageAsync(Guid datasetId, Guid imageId) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/api/datasets/{datasetId}/images/{imageId}/unlock"));

    public Task<ImageLabelsDto> ReviewAsync(Guid datasetId, Guid imageId, bool approved) =>
        PostAsync<ReviewRequest, ImageLabelsDto>($"/api/datasets/{datasetId}/images/{imageId}/review", new ReviewRequest(approved));
    public Task<ApproveImagesResultDto> ApproveImagesAsync(Guid datasetId, Guid[] imageIds) =>
        PostAsync<ApproveImagesRequest, ApproveImagesResultDto>($"/api/datasets/{datasetId}/images/approve", new ApproveImagesRequest(imageIds));

    public Task<NextImageDto> NextToLabelAsync(Guid datasetId, Guid? after) =>
        GetAsync<NextImageDto>($"/api/datasets/{datasetId}/next-to-label{(after is null ? "" : $"?after={after}")}");

    public Task<LabelQueueDto> LabelQueueAsync(Guid datasetId, Guid? current, IReadOnlyList<Guid>? scope = null) =>
        scope is null
            ? GetAsync<LabelQueueDto>($"/api/datasets/{datasetId}/label-queue{(current is null ? "" : $"?current={current}")}")
            : PostAsync<LabelQueueRequest, LabelQueueDto>($"/api/datasets/{datasetId}/label-queue", new LabelQueueRequest(current, scope));

    /// <summary>후보 모델로 미라벨 이미지를 훑어 초기 라벨과 불확실도를 채운다 (§5.4 Active Learning)</summary>
    public Task<PrelabelResultDto> PrelabelAsync(Guid datasetId, PrelabelRequest req) =>
        PostAsync<PrelabelRequest, PrelabelResultDto>($"/api/datasets/{datasetId}/prelabel", req);

    /// <summary>새 사진 훑기 — 데이터셋에 없는 수집 사진을 후보 모델로 훑는다. 아무것도 담지 않는다 (Engineer 이상).</summary>
    public Task<ActiveLearningScanResultDto> ScanActiveLearningAsync(Guid datasetId, ActiveLearningScanRequest req) =>
        PostAsync<ActiveLearningScanRequest, ActiveLearningScanResultDto>($"/api/datasets/{datasetId}/active-learning/scan", req);

    // ───────────── 라인 PC 서비스 계정 ─────────────

    public Task<List<LineClientDto>> LineClientsAsync() => GetAsync<List<LineClientDto>>("/api/line-clients");

    public Task<CreateLineClientResponse> CreateLineClientAsync(string name, string lineId) =>
        PostAsync<CreateLineClientRequest, CreateLineClientResponse>("/api/line-clients",
            new CreateLineClientRequest(name, lineId));

    public Task<CreateLineClientResponse> RotateLineTokenAsync(Guid id) =>
        PostAsync<object?, CreateLineClientResponse>($"/api/line-clients/{id}/rotate-token", null);

    public Task<LineClientDto> DisableLineClientAsync(Guid id, string? reason) =>
        PostAsync<DisableLineClientRequest, LineClientDto>($"/api/line-clients/{id}/disable",
            new DisableLineClientRequest(reason));

    public Task<LineClientDto> EnableLineClientAsync(Guid id) =>
        PostAsync<object?, LineClientDto>($"/api/line-clients/{id}/enable", null);

    public Task DeleteLineClientAsync(Guid id) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/line-clients/{id}"));

    // ───────────── SAM 보조 라벨링 ─────────────

    /// <summary>모델이 없으면 Available=false 로 돌아온다 — 화면은 SAM 버튼을 숨긴다.</summary>
    public async Task<SamStatusDto> SamStatusAsync()
    {
        try { return await GetAsync<SamStatusDto>("/api/sam/status"); }
        catch (MlopsApiException ex) { return new SamStatusDto(false, false, ex.Message); }
    }

    /// <summary>
    /// 라인에 나간 모델의 상태. 못 볼 상황이면 available=false 와 이유가 온다 —
    /// 조용히 빈 목록을 주면 사람이 "다 괜찮구나" 로 읽는다.
    /// </summary>
    /// <summary>라인 판정과 사람 판정을 견준 과검 · 미검 — 운영 웹과 무관하게 나온다</summary>
    public Task<LineAgreementReportDto> LineAgreementAsync() => GetAsync<LineAgreementReportDto>("/api/monitoring/line-agreement");

    public async Task<ModelMonitorReportDto> MonitorModelsAsync()
    {
        try { return await GetAsync<ModelMonitorReportDto>("/api/monitoring/models"); }
        catch (MlopsApiException ex)
        {
            return new ModelMonitorReportDto(false, ex.Message, DateTime.UtcNow, [], 0);
        }
    }

    /// <summary>이미지를 열 때 임베딩을 미리 만들게 한다. 실패해도 클릭할 때 다시 만들면 되므로 조용히 넘긴다.</summary>
    public async Task SamPrepareAsync(Guid imageId)
    {
        try { await PostAsync<SamPrepareRequest, object?>("/api/sam/prepare", new SamPrepareRequest(imageId)); }
        catch (MlopsApiException) { }
    }

    public Task<SamPredictResponse> SamPredictAsync(Guid imageId, IReadOnlyList<SamPointDto> points, int? preferIndex = null) =>
        PostAsync<SamPredictRequest, SamPredictResponse>("/api/sam/predict", new SamPredictRequest(imageId, points, preferIndex));

    // ───────────── 데이터셋 버전·사전학습 ─────────────

    public Task<List<DatasetVersionDto>> DatasetsAsync() => GetAsync<List<DatasetVersionDto>>("/api/dataset-versions");
    public Task DeleteDatasetVersionAsync(Guid id) => SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/dataset-versions/{id}"));

    public async Task<DatasetVersionDto> UploadDatasetAsync(string fileName, Stream zip, DatasetVersionUploadMeta meta, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(zip);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        form.Add(file, "file", fileName);
        form.Add(new StringContent(JsonSerializer.Serialize(meta, Json), Encoding.UTF8, "application/json"), "meta");
        using var res = await http.PostAsync("/api/dataset-versions", form, ct);
        return await ReadAsync<DatasetVersionDto>(res);
    }

    public Task<List<PretrainedAssetDto>> PretrainedAsync() => GetAsync<List<PretrainedAssetDto>>("/api/pretrained");
    public Task<PretrainedAssetDto> CreatePretrainedAsync(CreatePretrainedAssetRequest req) => PostAsync<CreatePretrainedAssetRequest, PretrainedAssetDto>("/api/pretrained", req);
    public Task DeletePretrainedAsync(string @ref) => SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/pretrained/{Uri.EscapeDataString(@ref)}"));

    public async Task<PretrainedAssetDto> UploadPretrainedFileAsync(string @ref, string fileName, Stream content, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        using var res = await http.PostAsync($"/api/pretrained/{Uri.EscapeDataString(@ref)}/files", form, ct);
        return await ReadAsync<PretrainedAssetDto>(res);
    }

    // ───────────── 인증 ─────────────

    public sealed record MeResponse(string Name, string[] Roles, Guid? WorkerId);
    public Task<MeResponse> MeAsync() => GetAsync<MeResponse>("/api/auth/me");

    /// <summary>
    /// 이미지 요청용 쿠키를 받아 둔다. 브라우저의 img 태그는 Authorization 헤더를 붙일 수 없어,
    /// 이것이 없으면 썸네일과 캔버스 이미지가 전부 401 이 된다.
    /// </summary>
    public async Task EnsureImageCookieAsync()
    {
        try { await SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/auth/image-cookie")); }
        catch (MlopsApiException) { /* 조회 권한이 없으면 어차피 이미지도 못 본다 */ }
    }

    public async Task ClearImageCookieAsync()
    {
        try { await SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/auth/image-cookie/clear")); }
        catch (MlopsApiException) { }
    }

    public sealed record DevTokenResponse(string Token, string[] Roles);

    /// <summary>개발 서버에서만 열려 있다 (Auth:EnableDevTokens). 닫혀 있으면 404 라 화면이 조용히 숨긴다.</summary>
    public async Task<DevTokenResponse?> DevTokenAsync(string user, string[] roles)
    {
        using var res = await http.PostAsJsonAsync("/api/auth/dev-token", new { user, roles }, Json);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        return await ReadAsync<DevTokenResponse>(res);
    }

    // ───────────── 로그인 ─────────────

    /// <summary>이 서버가 사람을 어떻게 들이는지 (Web: 운영 웹이 인증 · Local: 자체 계정). 로그인 전이라 익명이다.</summary>
    public Task<AuthModeInfo> AuthModeAsync() => GetAsync<AuthModeInfo>("/api/auth/mode");

    public Task<WebLoginInfo> WebLoginInfoAsync() => GetAsync<WebLoginInfo>("/api/auth/web-login");

    public Task<WebReachability> WebReachableAsync() => GetAsync<WebReachability>("/api/auth/web-reachable");

    /// <summary>자체 계정 로그인. 이쪽은 우리 서버가 확인한다 — 운영 웹 모드의 로그인과 달리 브라우저가 밖으로 나가지 않는다.</summary>
    public Task<LocalLoginResponse> LocalLoginAsync(string username, string password) =>
        SendJsonAsync<LocalLoginRequest, LocalLoginResponse>(HttpMethod.Post, "/api/auth/login",
            new LocalLoginRequest(username, password));

    /// <summary>비밀번호 바꾸기. 새 토큰이 나오고, 다른 자리에 남아 있던 세션은 그 즉시 끊긴다.</summary>
    public Task<LocalLoginResponse> ChangePasswordAsync(string current, string next) =>
        SendJsonAsync<ChangePasswordRequest, LocalLoginResponse>(HttpMethod.Post, "/api/auth/change-password",
            new ChangePasswordRequest(current, next));

    // ───────────── 사용자 역할 ─────────────

    public Task<List<MemberDto>> MembersAsync() => GetAsync<List<MemberDto>>("/api/members");

    public Task<MemberPolicyDto> MemberPolicyAsync() => GetAsync<MemberPolicyDto>("/api/members/policy");
    /// <summary>[역할 주기] 에서 고를 운영 웹 계정. 받지 못하면 Available=false 와 이유가 온다.</summary>
    public Task<WebAccountListDto> WebAccountsAsync() => GetAsync<WebAccountListDto>("/api/members/web-accounts");

    public Task<MemberDto> GrantMemberAsync(GrantMemberRequest req) =>
        SendJsonAsync<GrantMemberRequest, MemberDto>(HttpMethod.Put, "/api/members", req);

    public Task RevokeMemberAsync(Guid id) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/members/{id}"));

    /// <summary>임시 비밀번호를 새로 내준다 (자체 계정 모드에서만). 값은 이 응답에서 한 번만 나온다.</summary>
    public Task<TemporaryPasswordResponse> ResetMemberPasswordAsync(Guid id) =>
        SendJsonAsync<object, TemporaryPasswordResponse>(HttpMethod.Post, $"/api/members/{id}/reset-password", new { });

    /// <summary>계정을 쓰지 못하게 하거나 되살린다. 살아 있는 토큰도 다음 요청부터 막힌다.</summary>
    public Task SetMemberDisabledAsync(Guid id, bool disabled) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/api/members/{id}/disabled")
        {
            Content = JsonContent.Create(new SetMemberDisabledRequest(disabled), options: Json),
        });

    // ───────────── 하부 ─────────────

    private async Task<T> GetAsync<T>(string url)
    {
        using var res = await http.GetAsync(url);
        return await ReadAsync<T>(res);
    }

    private async Task<TRes> PostAsync<TReq, TRes>(string url, TReq? body)
    {
        using var res = body is null
            ? await http.PostAsync(url, new StringContent("{}", Encoding.UTF8, "application/json"))
            : await http.PostAsJsonAsync(url, body, Json);
        return await ReadAsync<TRes>(res);
    }

    private async Task<TRes> SendJsonAsync<TReq, TRes>(HttpMethod method, string url, TReq body)
    {
        using var req = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body, options: Json) };
        using var res = await http.SendAsync(req);
        return await ReadAsync<TRes>(res);
    }

    private async Task SendAsync(HttpRequestMessage request)
    {
        using var res = await http.SendAsync(request);
        if (!res.IsSuccessStatusCode) throw await ToExceptionAsync(res);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage res)
    {
        if (!res.IsSuccessStatusCode) throw await ToExceptionAsync(res);
        var value = await res.Content.ReadFromJsonAsync<T>(Json);
        return value ?? throw new MlopsApiException(res.StatusCode, new ApiError("EmptyResponse", "서버가 빈 응답을 보냈습니다."));
    }

    private static async Task<MlopsApiException> ToExceptionAsync(HttpResponseMessage res)
    {
        ApiError? error = null;
        try
        {
            var text = await res.Content.ReadAsStringAsync();
            if (!string.IsNullOrWhiteSpace(text)) error = JsonSerializer.Deserialize<ApiError>(text, Json);
        }
        catch (JsonException) { /* JSON 이 아닌 오류 본문 */ }

        error ??= res.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new ApiError("Unauthorized", "로그인이 필요합니다."),
            HttpStatusCode.Forbidden => new ApiError(ErrorCodes.Forbidden, "권한이 없습니다."),
            HttpStatusCode.NotFound => new ApiError(ErrorCodes.NotFound, "대상을 찾을 수 없습니다."),
            _ => new ApiError("HttpError", $"요청 실패 ({(int)res.StatusCode})"),
        };
        return new MlopsApiException(res.StatusCode, error);
    }

    /// <summary>열거형을 API 가 쓰는 camelCase 로 (라우트·쿼리는 대소문자를 무시하지만 응답과 형태를 맞춘다)</summary>
    private static string Camel<T>(T value) where T : struct, Enum
    {
        var s = value.ToString()!;
        return char.ToLowerInvariant(s[0]) + s[1..];
    }
}
