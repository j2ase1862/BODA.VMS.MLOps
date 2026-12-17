namespace BODA.VMS.MLOps.Core.Domain;

/// <summary>검사 모델 작업 유형 — Dataset·Model 생성 후 불변 (개발 문서 §4)</summary>
public enum TaskType { Detection, Classification, Anomaly, Segmentation, Ocr }

/// <summary>ONNX 규약 (개발 문서 부록 B). Unknown 은 등록 허용하되 경고.</summary>
public enum ModelFormat { Unknown, DFine, Yolo, YoloSeg, Classifier, Anomaly, PpOcr, RfdetrSeg }

/// <summary>Candidate(등록 직후) → Staging(테스트 라인) → Production(운영) → Retired</summary>
public enum ModelStage { Candidate, Staging, Production, Retired }

public static class ModelStageExtensions
{
    /// <summary>
    /// 라인이 받아 갈 수 있는 단계인가 — <b>Staging 과 Production 뿐이다.</b>
    ///
    /// <para>학습이 끝나면 Candidate 가 사람 없이 생긴다. 라인이 그것을 받을 수 있으면
    /// (단계를 따라가든 <c>@7</c> 처럼 번호로 고정하든) 아무도 승격하지 않은 모델이 검사에 쓰이고,
    /// Production 을 Admin 만 올리게 한 권한도 그 길에서는 뜻이 없다. 그래서 라인으로 나가는 문은
    /// <b>사람이 한 번은 승격한 버전</b>에만 열린다. Staging 이 "라인에서 돌려 봐도 좋다" 는 결정이다.</para>
    /// <para>Retired 는 "이제 쓰지 말라" 다. 번호로 고정한 레시피에도 내주지 않는다.</para>
    /// </summary>
    public static bool IsDeployable(this ModelStage stage) => stage is ModelStage.Staging or ModelStage.Production;
}

/// <summary>ModelVersion 출처</summary>
public enum VersionSource { Upload, TrainingJob }

/// <summary>학습 작업 상태 (Phase 3 §3). 서버가 소유하고 워커 보고로만 진행한다.</summary>
public enum TrainingJobState
{
    Queued, Assigned, Preparing, Running, Exporting, Uploading, Succeeded, Failed, Cancelled
}

/// <summary>학습 스크립트 — 서버 scripts\ 폴더의 파일명과 1:1</summary>
public enum TrainingScript { TrainDfine, TrainYolo, TrainClassifier, TrainAnomaly, TrainPpocr, TrainRfdetrSeg }

public enum WorkerStatus { Online, Busy, Offline, Disabled }

public enum JobLogLevel { Info, Warn, Error, Stdout, Stderr }

public enum JobArtifactKind { Onnx, Metrics, Curve, TrainInfo, Log }

/// <summary>
/// 스크립트가 <c>--pretrained</c> 를 어떻게 다루는지. 하나로 묶을 수 없어 스크립트별로 갖는다.
///
/// <para>워커는 학습을 <b>항상 오프라인</b>으로 돌린다(<c>HF_HUB_OFFLINE=1</c>·<c>TRANSFORMERS_OFFLINE=1</c>).
/// 그래서 가중치를 받아 와야 하는 스크립트는 사전학습 미러가 없으면 반드시 실패하는데, 그 사실이
/// <b>작업이 워커에 배정되어 실제로 돌기 시작한 뒤에야</b> 드러났다. 제출 시점에 막는다.</para>
/// </summary>
public enum PretrainedRequirement
{
    /// <summary>미러가 없으면 돌 수 없다 — 제출 시점에 막는다.</summary>
    Required,
    /// <summary>있으면 쓰고 없으면 기본값으로 돈다.</summary>
    Optional,
    /// <summary>스크립트가 <c>--pretrained</c> 를 받지 못하거나 경로를 받지 못한다 — 주면 실행이 깨진다.</summary>
    NotSupported,
}

/// <summary>
/// 스크립트가 도는 파이썬 환경. 워커는 venv 를 둘 둔다 — torch 계열과 PaddlePaddle 은 CUDA 런타임·numpy·opencv 를
/// 각자 다른 판으로 끌고 와 한 venv 에 넣으면 어느 한쪽이 깨진다.
/// </summary>
public enum PythonEnv
{
    /// <summary>torch · transformers · anomalib · rfdetr (requirements-allowlist.txt). 워커가 시작할 때 만든다.</summary>
    Torch,
    /// <summary>
    /// paddlepaddle-gpu · paddle2onnx · PaddleOCR 소스 (requirements-ocr.txt). 첫 OCR 작업이 올 때 만든다 —
    /// OCR 을 쓰지 않는 워커가 몇 GB 를 더 받고, 그 설치가 실패해 다른 학습까지 막히는 일이 없게.
    /// </summary>
    Paddle,
}

public static class TrainingScriptExtensions
{
    /// <summary>스크립트가 도는 파이썬 환경</summary>
    public static PythonEnv PythonEnv(this TrainingScript s) =>
        s == TrainingScript.TrainPpocr ? Domain.PythonEnv.Paddle : Domain.PythonEnv.Torch;

    public static string FileName(this TrainingScript s) => s switch
    {
        TrainingScript.TrainDfine => "train_dfine.py",
        TrainingScript.TrainYolo => "train_yolo.py",
        TrainingScript.TrainClassifier => "train_classifier.py",
        TrainingScript.TrainAnomaly => "train_anomaly.py",
        TrainingScript.TrainPpocr => "train_ppocr.py",
        TrainingScript.TrainRfdetrSeg => "train_rfdetr_seg.py",
        _ => throw new ArgumentOutOfRangeException(nameof(s))
    };

    /// <summary>스크립트가 산출하는 작업 유형</summary>
    public static TaskType TaskType(this TrainingScript s) => s switch
    {
        TrainingScript.TrainDfine or TrainingScript.TrainYolo => Domain.TaskType.Detection,
        TrainingScript.TrainClassifier => Domain.TaskType.Classification,
        TrainingScript.TrainAnomaly => Domain.TaskType.Anomaly,
        TrainingScript.TrainPpocr => Domain.TaskType.Ocr,
        TrainingScript.TrainRfdetrSeg => Domain.TaskType.Segmentation,
        _ => throw new ArgumentOutOfRangeException(nameof(s))
    };

    /// <summary>워커·WPF 가 같은 데이터셋 내보내기 형식을 읽는다 (개발 문서 §5.2)</summary>
    public static string DatasetExportFormat(this TrainingScript s) => s switch
    {
        TrainingScript.TrainDfine or TrainingScript.TrainYolo => "yolo",
        TrainingScript.TrainClassifier => "imagefolder",
        TrainingScript.TrainAnomaly => "mvtec",
        TrainingScript.TrainPpocr => "ppocr",
        TrainingScript.TrainRfdetrSeg => "coco",
        _ => throw new ArgumentOutOfRangeException(nameof(s))
    };

    /// <summary>
    /// 사전학습 미러(<c>PretrainedRef</c>) 요구 — 스크립트의 실제 <c>--pretrained</c> 계약에서 나온다.
    ///
    /// <list type="bullet">
    /// <item><b>TrainDfine</b> — <c>DFineForObjectDetection.from_pretrained(&lt;HF id 또는 로컬 폴더&gt;)</c>.
    /// 워커가 <c>TRANSFORMERS_OFFLINE=1</c> 로 돌리므로 로컬 폴더가 없으면 <b>반드시</b> 실패한다 → Required.</item>
    /// <item><b>TrainRfdetrSeg</b> — <c>preview/small/…</c> 는 인터넷에서 받아 오고, 경로를 주면 그 체크포인트를 쓴다.
    /// 폐쇄망 워커에서는 경로가 있어야 한다 → Required.</item>
    /// <item><b>TrainClassifier</b> — <c>--pretrained</c> 에 아키텍처 이름(백본 칸)을 주면 torchvision 이 ImageNet
    /// 가중치를 인터넷에서 받고(HF 오프라인 설정과 무관), 미러 폴더를 주면 그 안의 torchvision 가중치 파일
    /// (<c>resnet18-f37072fd.pth</c> — 파일 이름에서 아키텍처를 읽는다)을 쓴다. 인터넷이 있는 워커면 미러 없이도
    /// 돌고, 폐쇄망 워커는 미러가 있어야 한다 → Optional.</item>
    /// <item><b>TrainAnomaly</b> — anomalib 이 백본(timm)을 Hugging Face 에서 받는다. 오프라인 워커에서는
    /// <c>LocalEntryNotFoundError</c> 로 반드시 죽으므로, 미러의 timm 가중치 파일(예: resnet18.a1_in1k 의
    /// model.safetensors)을 <c>--pretrained</c> 로 준다 → Required. 미러 가중치는 <c>backbone</c> 과 같은 구조여야 한다.</item>
    /// <item><b>TrainYolo</b> — ultralytics 가 <c>yolov8n.pt</c> 를 GitHub 에서 받는다(HF 오프라인 설정과 무관).
    /// 인터넷이 있는 워커면 미러 없이도 돈다 → Optional.</item>
    /// <item><b>TrainPpocr</b> — 없으면 PaddleOCR 이 처음부터 학습한다(아무것도 받아 오지 않으니 폐쇄망에서도 돈다) → Optional.
    /// 다만 사진이 적으면 인식률이 크게 떨어지므로 스크립트가 [WARN] 을 낸다. PP-OCRv4 인식 사전학습 가중치
    /// (<c>en_PP-OCRv4_mobile_rec_pretrained.pdparams</c>)를 미러로 두는 것이 정상 경로다.</item>
    /// </list>
    /// </summary>
    public static PretrainedRequirement PretrainedRequirement(this TrainingScript s) => s switch
    {
        TrainingScript.TrainDfine or TrainingScript.TrainRfdetrSeg or TrainingScript.TrainAnomaly => Domain.PretrainedRequirement.Required,
        _ => Domain.PretrainedRequirement.Optional,
    };

    /// <summary>스크립트가 산출하는 ONNX 규약 (아티팩트 등록 시 판별 결과와 대조)</summary>
    public static ModelFormat ExpectedFormat(this TrainingScript s) => s switch
    {
        TrainingScript.TrainDfine => ModelFormat.DFine,
        TrainingScript.TrainYolo => ModelFormat.Yolo,
        TrainingScript.TrainClassifier => ModelFormat.Classifier,
        TrainingScript.TrainAnomaly => ModelFormat.Anomaly,
        TrainingScript.TrainPpocr => ModelFormat.PpOcr,
        TrainingScript.TrainRfdetrSeg => ModelFormat.RfdetrSeg,
        _ => ModelFormat.Unknown
    };
}

/// <summary>평가(채점) 한 번의 상태. 서버 안에서 차례로 돈다 — 학습 작업과 달리 워커로 가지 않는다.</summary>
public enum EvaluationState { Queued, Running, Succeeded, Failed }
