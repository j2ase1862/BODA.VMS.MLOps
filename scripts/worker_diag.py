"""
워커 자기진단 (MLOps Phase 3 §6). stdout 에 JSON 한 덩어리를 출력한다.
  python_version · cuda_available · gpu_name · gpu_mem_mb · cuda_version · packages{name: version}
  onnxruntime_providers[] · failures[]  (failures 가 비어 있지 않으면 서버가 워커를 Disabled 로 표시)
의존성 없이 동작해야 하므로 모든 import 는 try/except 로 감싼다.

--paddle: OCR venv(requirements-ocr.txt) 진단. 같은 모양의 JSON 을 내지만 서버에 보내지 않는다 —
워커가 첫 OCR 작업 때 돌리고, 실패하면 그 작업만 실패한다(워커는 Disabled 가 되지 않는다).
"""
import json
import platform
import sys


def diagnose_paddle():
    out = {
        "python_version": platform.python_version(),
        "cuda_available": False,
        "gpu_name": None,
        "packages": {},
        "failures": [],
    }
    try:
        import paddle  # noqa
        out["packages"]["paddlepaddle"] = paddle.__version__
        if paddle.is_compiled_with_cuda() and paddle.device.cuda.device_count() > 0:
            out["cuda_available"] = True
            try:
                out["gpu_name"] = paddle.device.cuda.get_device_name(0)
            except Exception:  # noqa
                pass
        elif not paddle.is_compiled_with_cuda():
            out["failures"].append(f"paddle 이 CUDA 빌드가 아닙니다 ({paddle.__version__}) — paddlepaddle-gpu 를 paddle 의 cu126 인덱스에서 받아야 합니다")
    except Exception as e:  # noqa
        out["failures"].append(f"paddle import 실패: {type(e).__name__}: {e}")
    # paddle2onnx 는 paddle 의 common.dll 을 함께 불러, 판이 어긋나면 여기서 죽는다 (2.1.0 ↔ paddle 3.1.x 만)
    for mod, dist in (("paddle2onnx", "paddle2onnx"), ("onnx", "onnx"), ("onnxruntime", "onnxruntime"), ("cv2", "opencv-python")):
        try:
            m = __import__(mod)
            out["packages"][dist] = getattr(m, "__version__", "?")
        except Exception as e:  # noqa
            hint = " — paddle2onnx 2.1.0 은 paddle 3.1.x 하고만 동작합니다" if mod == "paddle2onnx" else ""
            out["failures"].append(f"{mod} import 실패: {type(e).__name__}: {e}{hint}")
    return out


if "--paddle" in sys.argv[1:]:
    print(json.dumps(diagnose_paddle(), ensure_ascii=False))
    sys.exit(0)

result = {
    "python_version": platform.python_version(),
    "cuda_available": False,
    "gpu_name": None,
    "gpu_mem_mb": 0,
    "cuda_version": None,
    "packages": {},
    "onnxruntime_providers": [],
    "failures": [],
}

if sys.version_info < (3, 10):
    result["failures"].append(f"python >= 3.10 필요 (현재 {platform.python_version()})")

try:
    import torch  # noqa
    result["packages"]["torch"] = torch.__version__
    result["cuda_available"] = bool(torch.cuda.is_available())
    if result["cuda_available"]:
        result["gpu_name"] = torch.cuda.get_device_name(0)
        result["gpu_mem_mb"] = int(torch.cuda.get_device_properties(0).total_memory // (1024 * 1024))
        result["cuda_version"] = torch.version.cuda
    elif torch.version.cuda is None:
        # CPU 빌드(예: 2.7.1+cpu)가 깔린 것 — 드라이버 문제가 아니라 pip 가 PyPI 의 CPU wheel 을 고른 것이다.
        # requirements-allowlist.txt 의 cu124 인덱스·torch 버전 범위를 확인하라 (2026-09-10 실증: <2.8 이면 CPU 빌드가 이긴다).
        result["failures"].append(f"torch 가 CUDA 빌드가 아닙니다 ({torch.__version__}) — wheel 인덱스/버전 범위 확인")
except Exception as e:  # noqa
    result["failures"].append(f"torch import 실패: {e}")

try:
    import transformers  # noqa
    result["packages"]["transformers"] = transformers.__version__
    major, minor = (int(x) for x in transformers.__version__.split(".")[:2])
    if (major, minor) < (4, 52):
        result["failures"].append(f"transformers >= 4.52 필요 (현재 {transformers.__version__})")
except Exception as e:  # noqa
    result["failures"].append(f"transformers import 실패: {e}")

try:
    import onnxruntime as ort  # noqa
    result["packages"]["onnxruntime"] = ort.__version__
    result["onnxruntime_providers"] = list(ort.get_available_providers())
except Exception as e:  # noqa
    result["failures"].append(f"onnxruntime import 실패: {e}")

for name in ("torchvision", "onnx", "numpy", "pyyaml", "torchmetrics", "pycocotools", "anomalib", "paddleocr", "safetensors"):
    try:
        from importlib.metadata import version
        result["packages"][name] = version(name if name != "pyyaml" else "PyYAML")
    except Exception:  # noqa
        pass

print(json.dumps(result, ensure_ascii=False))
