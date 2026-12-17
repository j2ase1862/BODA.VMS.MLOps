using System.Text.Json;
using BODA.VMS.MLOps.Core.Inference;
using BODA.VMS.MLOps.Server.Services;
using FluentAssertions;
using Microsoft.ML.OnnxRuntime;
using Xunit.Abstractions;

namespace BODA.VMS.MLOps.Tests.Server;

/// <summary>
/// 돌려 보기의 OCR 읽기가 학습 스크립트의 ONNX 검증과 같은 답을 내는지 — 실제 PP-OCR 인식 모델로 본다.
///
/// <para><c>train_ppocr.py</c> 는 내보낸 ONNX 를 "라인과 같은 전처리" 로 검증 크롭에 돌려 줄 정확도
/// (<c>metrics.json</c> 의 <c>onnx_val_line_acc</c>)를 남긴다. 같은 모델 · 같은 크롭을 서버의 읽기로 돌려 그 값과 견준다.
/// 전처리나 디코딩이 어긋나면 정확도가 무너지므로, 스텁으로는 볼 수 없는 것(리사이즈 · 정규화 · 사전 순서)을 여기서 잡는다.</para>
///
/// 모델과 데이터는 저장소에 없으므로 환경 변수로 줄 때만 돈다.
/// <code>
/// set MLOPS_TEST_PPOCR_ONNX=D:\bvw\jobs\{작업}\output\best.onnx
/// set MLOPS_TEST_PPOCR_VAL=D:\bvw\datasets\{판}          (val_rec.txt 와 크롭 폴더가 있는 ppocr 내보내기)
/// set MLOPS_TEST_PPOCR_METRICS=D:\bvw\jobs\{작업}\output\metrics.json   (선택 — 있으면 그 값과 견준다)
/// </code>
/// </summary>
public class PpOcrTryInferenceTests(ITestOutputHelper output)
{
    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    [Fact]
    public void Server_reading_agrees_with_the_training_scripts_onnx_check()
    {
        var onnx = Env("MLOPS_TEST_PPOCR_ONNX");
        var val = Env("MLOPS_TEST_PPOCR_VAL");
        if (onnx is null || val is null || !File.Exists(onnx) || !File.Exists(Path.Combine(val, "val_rec.txt"))) return;

        using var session = new InferenceSession(onnx);
        var characters = TaskInference.OcrCharactersOf(session);
        var inference = new TaskInference(null!);   // 읽기는 스토리지를 쓰지 않는다

        int total = 0, correct = 0;
        double confidenceSum = 0;
        var misses = new List<string>();
        foreach (var raw in File.ReadLines(Path.Combine(val, "val_rec.txt")))
        {
            var parts = raw.TrimEnd('\r').Split('\t');
            if (parts.Length != 2) continue;
            using var file = File.OpenRead(Path.Combine(val, parts[0]));
            using var memory = new MemoryStream();
            file.CopyTo(memory);
            memory.Position = 0;
            using var bitmap = TaskInference.DecodeRgba(memory);

            var line = inference.RecognizeLine(session, bitmap, null, characters) ?? new OcrLine("", 0);
            total++;
            confidenceSum += line.Confidence;
            if (OcrRecognition.Matches(line.Text, parts[1])) correct++;
            else if (misses.Count < 10) misses.Add($"{parts[1]} → {line.Text} ({line.Confidence:0.00})");
        }

        total.Should().BeGreaterThan(0, "검증 크롭이 있어야 한다");
        double accuracy = (double)correct / total;
        output.WriteLine($"줄 정확도 {accuracy:P2} ({correct}/{total}) · 평균 신뢰도 {confidenceSum / total:0.000} · 사전 {characters.Length}자");
        foreach (var miss in misses) output.WriteLine("  다름: " + miss);

        if (Env("MLOPS_TEST_PPOCR_METRICS") is { } metricsPath && File.Exists(metricsPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metricsPath));
            double script = doc.RootElement.GetProperty("onnx_val_line_acc").GetDouble();
            output.WriteLine($"학습 스크립트의 ONNX 검증 {script:P2}");
            // 같은 모델 · 같은 크롭이다. JPEG 디코더(libjpeg 판)가 달라 화소가 1 씩 다를 수 있어 몇 줄은 갈릴 수 있다.
            accuracy.Should().BeApproximately(script, 0.015, "서버의 읽기가 학습 스크립트의 검증과 같은 답을 내야 한다");
        }
        else
        {
            accuracy.Should().BeGreaterThan(0.5, "전처리나 사전 순서가 어긋나면 정확도가 무너진다");
        }
    }
}
