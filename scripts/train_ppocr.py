#!/usr/bin/env python3
"""
VMS PaddleOCR 인식(rec) 파인튜닝 학습 스크립트.

PaddleOCR 소스 저장소의 tools/train.py · tools/export_model.py 를 그대로 부른다. pip 의 paddleocr 패키지는
추론 래퍼라 학습 코드(ppocr · tools)가 없다. 저장소는 워커가 고정 판(scripts/paddleocr-version.txt)을 풀어 두고
PADDLEOCR_REPO_DIR 로 알려 준다 — 실행 중에 git clone 하지 않는다(폐쇄망에서 실패한다).

환경 (워커의 두 번째 venv, scripts/requirements-ocr.txt):
    paddlepaddle-gpu 3.1.x + paddle2onnx 2.1.0. 이 짝은 고정이다 — paddle2onnx 2.1.0 은 Windows 에서
    paddle 3.1.x 하고만 import 되고(3.2+ 는 common.dll 프로시저가 없다), 3.3 이 내보낸 모델은 변환하지 못한다 (2026-12-16 실증).

stdout 프로토콜 (라인 prefix):
    [EPOCH] cur/total
    [LOSS] value
    [ACC] value          (검증 정확도 — 줄 전체가 맞은 비율)
    [PROGRESS] 0~100
    [ONNX] absolute_path
    [DONE]
    [ERROR] message

데이터셋 (MLOps 내보내기 ppocr 형식, DatasetExport.WritePpOcr):
    dataset/
      train_crops/...jpg
      val_crops/...jpg
      train_rec.txt    (image_path<TAB>label)
      val_rec.txt
      dict.txt
      ppocr_keys_v1.txt

사용 예:
    set PADDLEOCR_REPO_DIR=D:\\PaddleOCR
    python train_ppocr.py --target recognition --dataset ./data --output ./out --epochs 20 --export_onnx
"""

import argparse
import json
import math
import os
import re
import shutil
import subprocess
import sys
import traceback
import yaml


DEFAULT_REC_BASE = ("rec", "PP-OCRv4", "en_PP-OCRv4_mobile_rec.yml")
DEFAULT_DET_BASE = ("det", "PP-OCRv4", "PP-OCRv4_mobile_det.yml")

# GPU 메모리 상한을 걸 때 남겨 두는 몫(MB). 상한이 없으면 VRAM 이 찰 때 Windows 가 공유 메모리로 넘겨
# 오류 없이 수십 배 느려진다(8GB 에서 배치 32=0.33초, 96=20초/배치). 상한을 걸면 그 자리가
# "Out of memory error on GPU" 오류가 되고, 워커가 배치를 반으로 줄여 다시 돌린다 (2026-12-17 실증).
GPU_MEMORY_HEADROOM_MB = 600

# 검증은 학습 전체에서 이 정도 횟수만 돌린다. 매 100걸음마다 돌리던 동안 20에폭 학습의 3분의 1 이상이 검증이었다.
TARGET_EVAL_COUNT = 10


def parse_args():
    p = argparse.ArgumentParser(description="VMS PaddleOCR Fine-tuning")
    p.add_argument("--target", choices=["recognition", "detection"], default="recognition")
    p.add_argument("--dataset", required=True, help="MLOps ppocr 내보내기 폴더")
    p.add_argument("--output", required=True, help="학습 결과 저장 폴더")
    p.add_argument("--pretrained", default="", help="(선택) 사전학습 가중치 — .pdparams 파일, 그 prefix, 또는 그것 하나가 든 폴더")
    p.add_argument("--epochs", type=int, default=20)
    p.add_argument("--lr", type=float, default=0.001)
    p.add_argument("--batch_size", type=int, default=32)
    p.add_argument("--base_config", default="", help="(선택) 베이스 YAML 절대 경로")
    p.add_argument("--export_onnx", action="store_true")
    return p.parse_args()


def emit(tag: str, value=""):
    print(f"[{tag}] {value}".rstrip(), flush=True)


def resolve_pretrained_prefix(path: str) -> str:
    """PaddleOCR 의 pretrained_model 은 확장자를 뺀 prefix 다. 폴더(MLOps 워커가 넘기는 사전학습 미러)면
    그 안의 .pdparams 하나를 찾아 prefix 로 바꾸고, .pdparams 까지 붙은 경로면 확장자를 뗀다.
    폴더를 그대로 넘기던 동안 미러를 고르면 '<폴더>.pdparams' 를 찾다 가중치 없이 돌거나 실패했다 (ML-22)."""
    if not path:
        return ""
    if os.path.isdir(path):
        files = sorted(f for f in os.listdir(path) if f.lower().endswith(".pdparams"))
        if len(files) != 1:
            emit("ERROR", f"사전학습 폴더에 .pdparams 파일이 하나만 있어야 합니다: {path} → {files or '없음'}")
            sys.exit(1)
        path = os.path.join(path, files[0])
    if path.lower().endswith(".pdparams"):
        path = path[: -len(".pdparams")]
    # 워커는 미러가 없으면 백본 칸의 글자를 그대로 넘긴다. PaddleOCR 은 그것을 받아 학습 시작 뒤 AssertionError 로 죽으므로 여기서 말한다
    if not os.path.exists(path + ".pdparams"):
        emit("ERROR", f"사전학습 가중치를 찾지 못했습니다: {path}.pdparams — PP-OCR 은 백본 이름이 아니라 .pdparams 파일(사전학습 미러)을 받습니다")
        sys.exit(1)
    return path


def check_deps(export_onnx: bool):
    """학습은 paddle 하나면 된다(저장소 소스로 돈다). 변환까지 하면 paddle2onnx·onnx·onnxruntime 도 본다 —
    paddle2onnx 는 paddle 과 판이 어긋나면 import 에서 DLL 오류로 죽으므로, 몇십 분 학습한 뒤가 아니라 지금 알린다."""
    mods = ["paddle"] + (["paddle2onnx", "onnx", "onnxruntime"] if export_onnx else [])
    problems = []
    for mod in mods:
        try:
            __import__(mod)
        except Exception as e:  # noqa — DLL 로드 실패는 ImportError 가 아닐 수 있다
            problems.append(f"{mod} ({type(e).__name__}: {e})")
    if problems:
        emit("ERROR", "필수 패키지를 불러오지 못했습니다: " + "; ".join(problems)
             + " — 워커의 OCR venv(requirements-ocr.txt: paddlepaddle-gpu 3.1.x + paddle2onnx 2.1.0)인지 확인하세요")
        sys.exit(1)


def get_repo_dir() -> str:
    """PaddleOCR 소스 저장소 (tools/train.py 가 있는 곳). 워커는 PADDLEOCR_REPO_DIR 로 준다.
    손으로 돌릴 때를 위해 파이썬 옆의 ../PaddleOCR 도 본다."""
    candidates = []
    env = os.environ.get("PADDLEOCR_REPO_DIR")
    if env:
        candidates.append(env)
    candidates.append(os.path.join(os.path.dirname(sys.executable), "..", "PaddleOCR"))
    for c in candidates:
        full = os.path.abspath(c)
        if os.path.exists(os.path.join(full, "tools", "train.py")):
            return full
    emit("ERROR", "PaddleOCR 소스 저장소를 찾지 못했습니다 (tools/train.py). "
                  f"PADDLEOCR_REPO_DIR={env or '(없음)'} — 워커는 첫 OCR 작업 때 저장소를 풀어 두고 이 값을 넘깁니다")
    sys.exit(1)


def find_base_config(repo_dir: str, args) -> str:
    """모델별 기본 YAML 경로 결정. --base_config로 override 가능."""
    if args.base_config and os.path.exists(args.base_config):
        return args.base_config

    sub = DEFAULT_REC_BASE if args.target == "recognition" else DEFAULT_DET_BASE
    path = os.path.join(repo_dir, "configs", *sub)
    if not os.path.exists(path):
        raise FileNotFoundError(f"베이스 config를 찾을 수 없습니다: {path}")
    return path


def read_labels(path: str):
    """'경로<TAB>글자' 줄들. 탭이 없는 줄은 PaddleOCR 도 건너뛴다."""
    if not os.path.exists(path):
        return []
    rows = []
    with open(path, encoding="utf-8") as f:
        for line in f:
            line = line.rstrip("\r\n")
            if "\t" in line:
                rows.append(tuple(line.split("\t", 1)))
    return rows


def read_dict(path: str):
    """PaddleOCR 의 BaseRecLabelDecode 와 같은 규칙으로 읽는다 — 한 줄이 한 글자, 줄 끝 개행만 뗀다."""
    with open(path, "rb") as f:
        return [line.decode("utf-8").strip("\n").strip("\r\n") for line in f.readlines()]


def set_all(node, key, value):
    """YAML 트리 어디에 있든 같은 이름의 값을 모두 바꾼다 (max_text_length 는 Global·증강·라벨 인코더 여러 곳에 있다)."""
    if isinstance(node, dict):
        for k, v in node.items():
            if k == key:
                node[k] = value
            else:
                set_all(v, key, value)
    elif isinstance(node, list):
        for v in node:
            set_all(v, key, value)


def find_first(node, key):
    if isinstance(node, dict):
        for k, v in node.items():
            if k == key:
                return v
            found = find_first(v, key)
            if found is not None:
                return found
    elif isinstance(node, list):
        for v in node:
            found = find_first(v, key)
            if found is not None:
                return found
    return None


def build_runtime_yaml(args, base_yaml_path: str) -> dict:
    """베이스 YAML을 로드해 사용자 파라미터로 덮어쓴 runtime config를 output_dir에 저장. 반환: 이후 단계가 쓸 정보."""
    with open(base_yaml_path, "r", encoding="utf-8") as f:
        cfg = yaml.safe_load(f)

    dataset_dir = os.path.abspath(args.dataset)
    output_dir = os.path.abspath(args.output)
    os.makedirs(output_dir, exist_ok=True)

    try:
        import paddle
        use_gpu = paddle.is_compiled_with_cuda() and paddle.device.cuda.device_count() > 0
    except Exception:
        use_gpu = False

    train_rows = read_labels(os.path.join(dataset_dir, "train_rec.txt"))
    val_rows = read_labels(os.path.join(dataset_dir, "val_rec.txt"))
    if not train_rows:
        raise RuntimeError(f"학습 라벨이 없습니다: {os.path.join(dataset_dir, 'train_rec.txt')}")
    if not val_rows:
        raise RuntimeError(f"검증 라벨이 없습니다: {os.path.join(dataset_dir, 'val_rec.txt')} — 데이터셋 판에 검증 몫이 있어야 합니다")

    g = cfg.setdefault("Global", {})
    g["use_gpu"] = use_gpu
    g["epoch_num"] = args.epochs
    g["save_model_dir"] = output_dir
    g["save_inference_dir"] = os.path.join(output_dir, "inference")
    g["pretrained_model"] = resolve_pretrained_prefix(args.pretrained)
    g["save_epoch_step"] = max(1, args.epochs // 5)
    g["use_visualdl"] = False

    # 검증 주기 — 한 에폭의 걸음 수를 어림해 학습 전체에서 TARGET_EVAL_COUNT 번쯤 돌게 한다.
    # MultiScaleSampler 는 배치를 이미지 높이에 따라 줄이므로 실제 걸음은 이보다 조금 많다.
    steps_per_epoch = max(1, math.ceil(len(train_rows) / max(1, args.batch_size)))
    every_epochs = max(1, math.ceil(args.epochs / TARGET_EVAL_COUNT))
    g["eval_batch_step"] = [0, steps_per_epoch * every_epochs]

    # 사전 — MLOps 내보내기가 dict.txt 와 ppocr_keys_v1.txt 를 같은 내용으로 낸다
    dict_path = next((p for p in (os.path.join(dataset_dir, n) for n in ("dict.txt", "ppocr_keys_v1.txt"))
                      if os.path.exists(p)), None)
    if dict_path is None:
        raise RuntimeError(f"문자 사전(dict.txt)이 없습니다: {dataset_dir}")
    characters = read_dict(dict_path)
    g["character_dict_path"] = dict_path
    # 사전에 공백 줄이 이미 있으면 공백 칸을 하나 더 붙이지 않는다 — 같은 글자가 두 칸이 된다
    use_space_char = " " not in characters
    g["use_space_char"] = use_space_char

    # 라벨 길이 — max_text_length 보다 긴 라벨은 PaddleOCR 이 오류 없이 그 샘플을 버린다.
    # 긴 S/N 이 학습에서 조용히 빠지지 않게 데이터에 맞춰 늘린다.
    longest = max(len(t) for _, t in train_rows + val_rows)
    max_len = max(int(g.get("max_text_length") or 25), longest)
    set_all(cfg, "max_text_length", max_len)

    unknown = sorted({c for _, t in train_rows + val_rows for c in t} - set(characters) - ({" "} if use_space_char else set()))
    if unknown:
        emit("WARN", f"사전에 없는 글자가 라벨에 있습니다 — 학습에서 그 글자는 빠집니다: {''.join(unknown)!r}")

    if "Optimizer" in cfg and "lr" in cfg["Optimizer"]:
        cfg["Optimizer"]["lr"]["learning_rate"] = args.lr

    # 라벨 파일에 'train_crops/xxx.jpg' 처럼 하위 폴더가 이미 붙어 있으므로 data_dir 는 데이터셋 루트다
    if "Train" in cfg and "dataset" in cfg["Train"]:
        cfg["Train"]["dataset"]["data_dir"] = dataset_dir
        cfg["Train"]["dataset"]["label_file_list"] = [os.path.join(dataset_dir, "train_rec.txt")]
        if "loader" in cfg["Train"]:
            cfg["Train"]["loader"]["batch_size_per_card"] = args.batch_size
        # PP-OCRv4 rec 는 MultiScaleSampler 를 쓰고, 그 샘플러는 loader 의 배치가 아니라 first_bs 를 본다.
        # 이것을 놓친 동안 --batch_size 가 무시되고 설정 파일의 96 이 쓰였다 (2026-12-16 실증)
        sampler = cfg["Train"].get("sampler")
        if isinstance(sampler, dict) and "first_bs" in sampler:
            sampler["first_bs"] = args.batch_size

    if "Eval" in cfg and "dataset" in cfg["Eval"]:
        cfg["Eval"]["dataset"]["data_dir"] = dataset_dir
        cfg["Eval"]["dataset"]["label_file_list"] = [os.path.join(dataset_dir, "val_rec.txt")]
        if "loader" in cfg["Eval"]:
            cfg["Eval"]["loader"]["batch_size_per_card"] = args.batch_size

    runtime_yaml = os.path.join(output_dir, "runtime_config.yml")
    with open(runtime_yaml, "w", encoding="utf-8") as f:
        yaml.safe_dump(cfg, f, allow_unicode=True, sort_keys=False)

    image_shape = None
    for t in (cfg.get("Eval", {}).get("dataset", {}).get("transforms") or []):
        if isinstance(t, dict) and "RecResizeImg" in t:
            image_shape = (t["RecResizeImg"] or {}).get("image_shape")
    return {
        "runtime_yaml": runtime_yaml,
        "characters": characters,
        "use_space_char": use_space_char,
        "image_shape": image_shape or [3, 48, 320],
        "dataset_dir": dataset_dir,
        "val_rows": val_rows,
        "use_gpu": use_gpu,
        "pretrained": g["pretrained_model"],
        "base_config": os.path.basename(base_yaml_path),
        "model_name": g.get("model_name") or "",
        "steps_per_epoch": steps_per_epoch,
        "max_text_length": max_len,
    }


def gpu_memory_limit_mb():
    """학습 프로세스에 걸 GPU 메모리 상한(MB). nvidia-smi 로 지금 비어 있는 만큼에서 여유를 뺀다.
    paddle 을 이 부모 프로세스에서 불러 재면 학습 내내 CUDA 컨텍스트 하나를 더 쥐고 있게 되므로 쓰지 않는다."""
    smi = shutil.which("nvidia-smi") or os.path.join(os.environ.get("SystemRoot", r"C:\Windows"), "System32", "nvidia-smi.exe")
    if not os.path.exists(smi) and not shutil.which("nvidia-smi"):
        return None, "nvidia-smi 없음"
    visible = (os.environ.get("CUDA_VISIBLE_DEVICES") or "0").split(",")[0].strip() or "0"
    try:
        r = subprocess.run([smi, "--query-gpu=memory.total,memory.used", "--format=csv,noheader,nounits", "-i", visible],
                           capture_output=True, text=True, timeout=20)
        total, used = (int(float(x)) for x in r.stdout.strip().splitlines()[0].split(","))
    except Exception as e:  # noqa
        return None, f"nvidia-smi 읽기 실패: {e}"
    limit = total - used - GPU_MEMORY_HEADROOM_MB
    if limit < 1024:
        return None, f"GPU 여유 메모리가 너무 적습니다 (전체 {total}MB, 사용 중 {used}MB)"
    return limit, f"GPU {visible}: 전체 {total}MB, 다른 프로세스 사용 {used}MB"


_EPOCH_RE = re.compile(r"epoch:\s*\[\s*(\d+)\s*/\s*(\d+)\s*\]", re.IGNORECASE)
# 'CTCLoss: ..., NRTRLoss: ..., loss: ...' — 앞의 둘에 걸리지 않게 단어 경계를 본다
_LOSS_RE = re.compile(r"(?<![A-Za-z_])loss:\s*([-\d.]+)", re.IGNORECASE)
_EVAL_RE = re.compile(r"cur metric, acc:\s*([-\d.]+)(?:.*?norm_edit_dis:\s*([-\d.]+))?", re.IGNORECASE)
_BEST_RE = re.compile(r"best metric, acc:\s*([-\d.]+).*?best_epoch:\s*(\d+)", re.IGNORECASE)


def run_training(repo_dir: str, info: dict, args) -> dict:
    """tools/train.py 실행. 줄마다 파싱해 [EPOCH]/[LOSS]/[ACC] 프로토콜로 바꾼다. 반환: 최고 검증 정확도 등."""
    train_script = os.path.join(repo_dir, "tools", "train.py")
    cmd = [sys.executable, train_script, "-c", info["runtime_yaml"]]
    print(f"학습 명령: {' '.join(cmd)}", flush=True)
    emit("PROGRESS", "10")

    env = os.environ.copy()
    env["PYTHONPATH"] = repo_dir + os.pathsep + env.get("PYTHONPATH", "")
    if info["use_gpu"] and "FLAGS_gpu_memory_limit_mb" not in env:
        limit, why = gpu_memory_limit_mb()
        if limit:
            env["FLAGS_gpu_memory_limit_mb"] = str(limit)
            print(f"GPU 메모리 상한 {limit}MB ({why}) — 넘으면 느려지는 대신 메모리 부족 오류로 끝난다", flush=True)
        else:
            emit("WARN", f"GPU 메모리 상한을 걸지 못했습니다 ({why}) — 배치가 크면 오류 없이 크게 느려질 수 있습니다")

    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                            text=True, encoding="utf-8", errors="replace",
                            bufsize=1, env=env, cwd=repo_dir)
    last_epoch = (0, 0)
    best = {}
    for line in proc.stdout:
        line = line.rstrip()
        if not line:
            continue
        print(line, flush=True)

        m = _EPOCH_RE.search(line)
        if m:
            cur, total = int(m.group(1)), int(m.group(2))
            if (cur, total) != last_epoch:
                emit("EPOCH", f"{cur}/{total}")
                if total > 0:
                    emit("PROGRESS", f"{10 + cur / total * 75:.1f}")
                last_epoch = (cur, total)
            m = _LOSS_RE.search(line)
            if m:
                emit("LOSS", m.group(1))

        m = _EVAL_RE.search(line)
        if m:
            emit("ACC", m.group(1))
        m = _BEST_RE.search(line)
        if m:
            best = {"val_acc": float(m.group(1)), "best_epoch": int(m.group(2))}

    proc.wait()
    if proc.returncode != 0:
        emit("ERROR", f"학습 종료 (exit={proc.returncode})")
        sys.exit(proc.returncode)
    emit("PROGRESS", "85")
    return best


def export_inference(repo_dir: str, info: dict, args) -> str:
    """tools/export_model.py 로 inference 모델(PIR: inference.json + inference.pdiparams)을 낸다.
    예전에는 구 포맷(pdmodel)을 강제했는데 paddle 3.x 에서는 그 경로가 TypeError 로 죽는다 (2026-12-16 실증).
    CPU 로 낸다 — 학습이 막 끝난 GPU 메모리를 다시 잡을 이유가 없다."""
    export_script = os.path.join(repo_dir, "tools", "export_model.py")
    best_prefix = os.path.join(args.output, "best_accuracy")
    latest_prefix = os.path.join(args.output, "latest")
    weight = best_prefix if os.path.exists(best_prefix + ".pdparams") else latest_prefix
    if not os.path.exists(weight + ".pdparams"):
        raise FileNotFoundError(f"학습 가중치 없음: {best_prefix}.pdparams / {latest_prefix}.pdparams")

    inference_dir = os.path.join(args.output, "inference")
    cmd = [sys.executable, export_script, "-c", info["runtime_yaml"],
           "-o", f"Global.pretrained_model={weight}",
           f"Global.save_inference_dir={inference_dir}",
           "Global.use_gpu=False"]
    print(f"Export 명령: {' '.join(cmd)}", flush=True)
    env = os.environ.copy()
    env["PYTHONPATH"] = repo_dir + os.pathsep + env.get("PYTHONPATH", "")
    r = subprocess.run(cmd, capture_output=True, text=True, env=env, cwd=repo_dir,
                       encoding="utf-8", errors="replace")
    if r.stdout: print(r.stdout, flush=True)
    if r.stderr: print(r.stderr, flush=True)
    if r.returncode != 0 or not os.path.exists(inference_dir):
        raise RuntimeError(f"Export 실패 (exit={r.returncode})")
    return inference_dir


def _resolve_paddle2onnx_cmd():
    """paddle2onnx 실행 방법 — venv 의 Scripts/paddle2onnx(.exe), 없으면 PATH."""
    scripts_dir = os.path.dirname(sys.executable)
    for name in ("paddle2onnx.exe", "paddle2onnx"):
        path = os.path.join(scripts_dir, name)
        if os.path.exists(path):
            return [path]
    path = shutil.which("paddle2onnx")
    return [path] if path else None


def export_to_onnx(inference_dir: str, onnx_path: str) -> bool:
    """paddle2onnx 로 ONNX 변환. PIR(inference.json) 이 기본이고, 구 포맷(inference.pdmodel)도 받는다."""
    p2o_cmd = _resolve_paddle2onnx_cmd()
    if p2o_cmd is None:
        print("[paddle2onnx] 실행 파일을 찾을 수 없습니다", flush=True)
        return False

    model_file = next((n for n in ("inference.json", "inference.pdmodel") if os.path.exists(os.path.join(inference_dir, n))), None)
    if model_file is None:
        print(f"[paddle2onnx] inference 모델 파일이 없습니다 (json/pdmodel): {inference_dir}", flush=True)
        return False

    cmd = p2o_cmd + ["--model_dir", inference_dir, "--model_filename", model_file,
                     "--params_filename", "inference.pdiparams",
                     "--save_file", onnx_path, "--opset_version", "14"]
    print(f"ONNX 변환 명령: {' '.join(cmd)}", flush=True)
    r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.stdout: print("[paddle2onnx stdout]\n" + r.stdout, flush=True)
    if r.stderr: print("[paddle2onnx stderr]\n" + r.stderr, flush=True)
    return r.returncode == 0 and os.path.exists(onnx_path)


def stamp_metadata(onnx_path: str, info: dict):
    """레지스트리와 라인이 읽는 곳이다. paddle2onnx 는 metadata_props 를 하나도 쓰지 않아,
    새기지 않으면 레지스트리가 Unknown 으로 등록하고 문자 사전이 모델과 따로 논다.
    character 는 출력 칸 1..N 의 글자(0 은 CTC blank) 이고, use_space_char 면 마지막 칸이 공백이다."""
    import onnx

    model = onnx.load(onnx_path)
    c, h, w = info["image_shape"]
    for key, value in (
        ("model_format", "ppocr"),
        ("ppocr_task", "rec"),
        ("character", json.dumps(info["characters"], ensure_ascii=False)),
        ("use_space_char", "true" if info["use_space_char"] else "false"),
        ("blank_index", "0"),
        ("rec_image_shape", f"[{c}, {h}, {w}]"),
        ("max_text_length", str(info["max_text_length"])),
        ("input_layout", f"x[N,3,{h},W]: RGB, resize to height {h} keeping aspect, (x/255-0.5)/0.5"),
        ("output_layout", "[N,T,C] per-step class probabilities; CTC greedy decode; "
                          "index 0 = blank, 1..len(character) = character, last = space when use_space_char"),
        ("backbone", f"PaddleOCR {info['model_name'] or info['base_config']}"),
        ("pretrained", str(info["pretrained"] or "")),
        ("license", "Apache-2.0 (PaddleOCR)"),
    ):
        p = model.metadata_props.add()
        p.key = key
        p.value = value
    onnx.save(model, onnx_path)


def ctc_greedy(probs, characters, use_space_char):
    """VMS PaddleOcrOnnxEngine.RecognizeText 와 같은 디코딩 — blank(0) 와 연속 중복을 뺀다."""
    s, last = [], 0
    n = len(characters)
    for row in probs:
        i = int(row.argmax())
        if i != 0 and i != last:
            if i <= n:
                s.append(characters[i - 1])
            elif use_space_char and i == n + 1:
                s.append(" ")
        last = i
    return "".join(s).strip()


def verify_onnx(onnx_path: str, info: dict) -> dict:
    """내보낸 ONNX 를 라인과 같은 전처리로 검증 몫에 돌려 본다. 칸 수가 사전과 맞지 않으면 실패다 —
    라인에서 글자가 한 칸씩 밀려 나오고 아무 오류도 나지 않는다."""
    import numpy as np
    import onnxruntime as ort
    import cv2

    sess = ort.InferenceSession(onnx_path, providers=["CPUExecutionProvider"])
    inp = sess.get_inputs()[0].name
    _, h, _ = info["image_shape"]
    expected = len(info["characters"]) + 1 + (1 if info["use_space_char"] else 0)

    def run(img):
        if img.shape[0] > img.shape[1] * 1.5:
            img = cv2.rotate(img, cv2.ROTATE_90_COUNTERCLOCKWISE)
        tw = max(int(math.ceil(img.shape[1] * h / img.shape[0])), 10)
        x = cv2.cvtColor(cv2.resize(img, (tw, h)), cv2.COLOR_BGR2RGB).astype(np.float32)
        x = ((x / 255.0 - 0.5) / 0.5).transpose(2, 0, 1)[None]
        return sess.run(None, {inp: x})[0][0]

    probe = run(np.full((h, h * 4, 3), 127, np.uint8))
    if probe.shape[-1] != expected:
        raise RuntimeError(f"ONNX 출력 칸 수 {probe.shape[-1]} ≠ 사전 {len(info['characters'])} + blank"
                           f"{' + 공백' if info['use_space_char'] else ''} = {expected}")

    ok = chars = errs = n = 0
    for rel, gt in info["val_rows"][:1000]:
        img = cv2.imdecode(np.fromfile(os.path.join(info["dataset_dir"], rel), np.uint8), cv2.IMREAD_COLOR)
        if img is None:
            continue
        pred = ctc_greedy(run(img), info["characters"], info["use_space_char"])
        n += 1
        ok += pred == gt
        chars += len(gt)
        errs += _edit_distance(pred, gt)
    if n == 0:
        return {}
    return {"onnx_val_line_acc": ok / n, "onnx_val_char_err": errs / max(1, chars), "onnx_val_samples": n}


def _edit_distance(a: str, b: str) -> int:
    d = list(range(len(b) + 1))
    for i, ca in enumerate(a, 1):
        p, d[0] = d[0], i
        for j, cb in enumerate(b, 1):
            p, d[j] = d[j], min(d[j] + 1, d[j - 1] + 1, p + (ca != cb))
    return d[-1]


def write_metrics(output: str, metrics: dict):
    """서버는 metrics.json 의 최상위 숫자를 ModelVersion.Metrics 로 읽는다."""
    with open(os.path.join(output, "metrics.json"), "w", encoding="utf-8") as f:
        json.dump(metrics, f, ensure_ascii=False, indent=2)


def main():
    args = parse_args()
    print("=" * 60, flush=True)
    print(f"VMS PaddleOCR Fine-tuning", flush=True)
    print(f"  Target:    {args.target}", flush=True)
    print(f"  Dataset:   {args.dataset}", flush=True)
    print(f"  Output:    {args.output}", flush=True)
    print(f"  Epochs:    {args.epochs}", flush=True)
    print(f"  Batch:     {args.batch_size}", flush=True)
    print(f"  LR:        {args.lr}", flush=True)
    print(f"  ONNX:      {args.export_onnx}", flush=True)
    print("=" * 60, flush=True)

    try:
        check_deps(args.export_onnx)
        repo_dir = get_repo_dir()
        print(f"PaddleOCR 저장소: {repo_dir}", flush=True)
        emit("PROGRESS", "5")
        if not args.pretrained:
            emit("WARN", "사전학습 가중치 없이 처음부터 학습합니다 — 사진이 수천 장이 안 되면 인식률이 크게 떨어집니다. "
                         "PP-OCRv4 인식 사전학습 가중치(.pdparams)를 사전학습 미러로 올려 고르세요")
        base_yaml = find_base_config(repo_dir, args)
        print(f"베이스 config: {base_yaml}", flush=True)
        info = build_runtime_yaml(args, base_yaml)
        print(f"런타임 config: {info['runtime_yaml']} (검증 {info['steps_per_epoch']}걸음 단위 · 최대 글자 수 {info['max_text_length']})", flush=True)

        best = run_training(repo_dir, info, args)
        metrics = dict(best)
        write_metrics(args.output, metrics)

        if args.export_onnx:
            inference_dir = export_inference(repo_dir, info, args)
            print(f"Inference 모델: {inference_dir}", flush=True)
            onnx_path = os.path.abspath(os.path.join(
                args.output,
                "custom_rec.onnx" if args.target == "recognition" else "custom_det.onnx"))
            if not export_to_onnx(inference_dir, onnx_path):
                emit("ERROR", "ONNX 변환 실패 — inference 모델은 정상 (paddle2onnx 는 paddle 3.1.x 와 짝이어야 합니다)")
                sys.exit(1)
            if args.target == "recognition":
                stamp_metadata(onnx_path, info)
                checked = verify_onnx(onnx_path, info)
                if checked:
                    print(f"ONNX 검증 (라인과 같은 전처리, 검증 {checked['onnx_val_samples']}줄): "
                          f"줄 정확도 {checked['onnx_val_line_acc']:.1%} · 글자 오류율 {checked['onnx_val_char_err']:.1%}", flush=True)
                metrics.update(checked)
                write_metrics(args.output, metrics)
            emit("ONNX", onnx_path)

        emit("PROGRESS", "100")
        emit("DONE")
    except SystemExit:
        raise
    except Exception as e:
        emit("ERROR", f"{type(e).__name__}: {e}")
        traceback.print_exc()
        sys.exit(1)


if __name__ == "__main__":
    main()
