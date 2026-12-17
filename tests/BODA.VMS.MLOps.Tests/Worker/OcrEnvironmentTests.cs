using System.IO.Compression;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Training;
using BODA.VMS.MLOps.TrainWorker.Environment;
using FluentAssertions;

namespace BODA.VMS.MLOps.Tests.Worker;

/// <summary>
/// 워커의 두 번째 venv(OCR · paddle). 2026-12-16~17 dev PC 손 실증에서 드러난 자리들을 지킨다 —
/// 하나라도 어긋나면 학습이 몇십 분 돈 뒤에야, 또는 오류 없이 엉뚱한 결과로 드러난다.
/// </summary>
public class OcrEnvironmentTests
{
    private static string Shipped(string name) => Path.Combine(AppContext.BaseDirectory, "scripts", name);

    [Fact]
    public void Only_ppocr_runs_in_the_paddle_venv()
    {
        foreach (var s in Enum.GetValues<TrainingScript>())
            s.PythonEnv().Should().Be(s == TrainingScript.TrainPpocr ? PythonEnv.Paddle : PythonEnv.Torch, s.ToString());
    }

    [Fact]
    public void Shipped_ocr_requirements_pass_the_allowlist()
    {
        PackageAllowlist.FindDisallowed(File.ReadAllLines(Shipped("requirements-ocr.txt"))).Should().BeEmpty();
    }

    /// <summary>
    /// paddle2onnx 2.1.0 은 Windows 에서 paddle 3.1.x 하고만 import 되고, 3.3 이 내보낸 모델은 변환하지 못한다.
    /// 한쪽만 올리면 학습은 끝까지 돌고 마지막 ONNX 변환에서 죽는다. 올릴 때는 둘을 함께, 한 venv 에서 다시 확인하고 이 시험을 고친다.
    /// </summary>
    [Fact]
    public void Paddle_and_paddle2onnx_are_pinned_as_a_pair()
    {
        var lines = File.ReadAllLines(Shipped("requirements-ocr.txt")).Select(l => l.Trim()).ToList();
        lines.Should().Contain(l => l.StartsWith("paddlepaddle-gpu==3.1.", StringComparison.Ordinal));
        lines.Should().Contain("paddle2onnx==2.1.0");
        // 없으면 paddle 3.1.1 import 가 "No module named 'setuptools'" 로 죽는다
        lines.Should().Contain(l => PackageAllowlist.NormalizeName(l) == "setuptools");
        lines.Should().Contain(l => l.StartsWith("--extra-index-url https://www.paddlepaddle.org.cn/packages/stable/cu", StringComparison.Ordinal));
    }

    [Fact]
    public void Shipped_paddleocr_tag_is_readable()
    {
        PythonEnvironment.ReadPaddleOcrTag(Shipped("paddleocr-version.txt")).Should().MatchRegex(@"^v\d+\.\d+\.\d+$");
    }

    [Theory]
    [InlineData("../../evil")]
    [InlineData("main")]
    [InlineData("v3.8.0/../x")]
    public void Paddleocr_tag_must_look_like_a_version(string tag)
    {
        var f = Path.GetTempFileName();
        try
        {
            File.WriteAllText(f, "# 주석\n" + tag + "\n");
            var act = () => PythonEnvironment.ReadPaddleOcrTag(f);
            act.Should().Throw<InvalidOperationException>();
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void Long_venv_path_is_refused_unless_long_paths_are_enabled()
    {
        PythonEnvironment.VenvPathProblem(@"C:\ProgramData\BODA VMS TrainWorker\venv-ocr", longPathsEnabled: false).Should().BeNull();
        var deep = @"C:\Users\someone\AppData\Local\Temp\claude\2dc7fbd5a592f005\44dc935b-6372-474b-9171-8eb0c7d3fe51\scratchpad\venv-ocr";
        PythonEnvironment.VenvPathProblem(deep, longPathsEnabled: false).Should().Contain("260");
        PythonEnvironment.VenvPathProblem(deep, longPathsEnabled: true).Should().BeNull();
    }

    [Fact]
    public void Github_archive_is_unpacked_without_its_top_folder_and_without_docs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ocr-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var zipPath = Path.Combine(dir, "PaddleOCR-v3.8.0.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                foreach (var name in new[]
                         {
                             "PaddleOCR-3.8.0/tools/train.py", "PaddleOCR-3.8.0/tools/program.py",
                             "PaddleOCR-3.8.0/ppocr/__init__.py", "PaddleOCR-3.8.0/configs/rec/PP-OCRv4/en_PP-OCRv4_mobile_rec.yml",
                             "PaddleOCR-3.8.0/LICENSE", "PaddleOCR-3.8.0/docs/big.png",
                         })
                {
                    using var w = new StreamWriter(zip.CreateEntry(name).Open());
                    w.Write(name);
                }
            }
            var target = Path.Combine(dir, "v3.8.0");
            PythonEnvironment.ExtractPaddleOcrSource(zipPath, target);

            File.Exists(Path.Combine(target, "tools", "train.py")).Should().BeTrue();
            File.Exists(Path.Combine(target, "configs", "rec", "PP-OCRv4", "en_PP-OCRv4_mobile_rec.yml")).Should().BeTrue();
            File.Exists(Path.Combine(target, "LICENSE")).Should().BeTrue();
            File.Exists(Path.Combine(target, ".complete")).Should().BeTrue();
            Directory.Exists(Path.Combine(target, "docs")).Should().BeFalse();
            Directory.Exists(target + ".partial").Should().BeFalse();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Archive_without_train_py_leaves_nothing_that_looks_complete()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ocr-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var zipPath = Path.Combine(dir, "x.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            using (var w = new StreamWriter(zip.CreateEntry("PaddleOCR-3.8.0/ppocr/__init__.py").Open()))
                w.Write("x");
            var target = Path.Combine(dir, "v3.8.0");
            var act = () => PythonEnvironment.ExtractPaddleOcrSource(zipPath, target);
            act.Should().Throw<InvalidOperationException>().WithMessage("*tools/train.py*");
            Directory.Exists(target).Should().BeFalse();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Archive_entries_cannot_escape_the_target()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ocr-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var zipPath = Path.Combine(dir, "x.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                using (var w = new StreamWriter(zip.CreateEntry("P/tools/train.py").Open())) w.Write("x");
                using (var w = new StreamWriter(zip.CreateEntry("P/tools/../../../escaped.py").Open())) w.Write("x");
            }
            var act = () => PythonEnvironment.ExtractPaddleOcrSource(zipPath, Path.Combine(dir, "t"));
            act.Should().Throw<InvalidOperationException>().WithMessage("*밖*");
            File.Exists(Path.Combine(Path.GetDirectoryName(dir)!, "escaped.py")).Should().BeFalse();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>
    /// paddle 은 메모리 부족을 이 문구로 낸다. 감지되지 않으면 워커의 "배치 반으로 1회 재시도" 가 걸리지 않는다.
    /// </summary>
    [Fact]
    public void Paddle_out_of_memory_counts_as_oom()
    {
        TrainingProtocolTracker.IsCudaOom("ResourceExhaustedError: ").Should().BeFalse();
        TrainingProtocolTracker.IsCudaOom(
            "Out of memory error on GPU 0. Cannot allocate 60.000000MB memory on GPU 0, 3.869507GB memory has been allocated and available memory is only 37.625000MB.")
            .Should().BeTrue();
    }
}
