using System.Text.Json;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Training;
using FluentAssertions;
using VMS.Core.Services;

namespace BODA.VMS.MLOps.Tests.Core;

public class ModelReferenceTests
{
    [Fact]
    public void Parses_pinned_and_production()
    {
        var id = Guid.NewGuid();
        ModelReference.TryParse($"model://{id}@3", out var pinned).Should().BeTrue();
        pinned!.Version.Should().Be(3);
        pinned.FollowsProduction.Should().BeFalse();

        ModelReference.TryParse($"MODEL://{id}@production", out var prod).Should().BeTrue();
        prod!.FollowsProduction.Should().BeTrue();

        ModelReference.TryParse($"model://{id}@v7", out var v).Should().BeTrue();
        v!.Version.Should().Be(7);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("C:\\models\\best.onnx")]
    [InlineData("model://not-a-guid@1")]
    [InlineData("model://00000000-0000-0000-0000-000000000000@0")]
    [InlineData("model://00000000-0000-0000-0000-000000000000@")]
    [InlineData("model://00000000-0000-0000-0000-000000000000")]
    public void Rejects_invalid(string? value) => ModelReference.TryParse(value, out _).Should().BeFalse();

    [Fact]
    public void RoundTrips_ToString()
    {
        var r = new ModelReference(Guid.NewGuid(), null);
        ModelReference.Parse(r.ToString()).Should().Be(r);
        var p = new ModelReference(Guid.NewGuid(), 12);
        ModelReference.Parse(p.ToString()).Should().Be(p);
    }

    [Theory]
    [InlineData("staging")]
    [InlineData("STAGING")]
    public void Follows_non_production_stages(string tag)
    {
        // VMS 의 선택 창이 테스트 라인용으로 staging 을 내놓는다.
        // 서버가 못 읽으면 그 참조는 저장은 되고 라인에서만 깨진다.
        var id = Guid.NewGuid();

        ModelReference.TryParse($"model://{id}@{tag}", out var reference).Should().BeTrue();

        reference!.FollowsStage.Should().BeTrue();
        reference.FollowsProduction.Should().BeFalse();
        reference.EffectiveStage.Should().Be(tag.ToLowerInvariant());
        ModelReference.Parse(reference.ToString()).Should().Be(reference);
    }

    [Fact]
    public void Production_keeps_its_old_shape()
    {
        // production 은 예전부터 Stage 없이 표현했다. 그 모양이 바뀌면 기존 비교와 저장값이 흔들린다.
        var id = Guid.NewGuid();
        ModelReference.TryParse($"model://{id}@production", out var reference).Should().BeTrue();

        reference!.Stage.Should().BeNull();
        reference.EffectiveStage.Should().Be("production");
        reference.ToString().Should().Be($"model://{id:D}@production");
    }

    [Theory]
    [InlineData("candidate")]
    [InlineData("retired")]
    [InlineData("archived")]
    public void Rejects_stages_a_recipe_must_not_follow(string tag)
    {
        // candidate 는 학습이 끝나면 사람 없이 생긴다 — 그것을 따라가는 레시피는 아무도 승격하지 않은 모델을 라인에 싣는다.
        // retired 는 "이제 쓰지 말라" 는 뜻이고, archived 는 아예 없는 단계다.
        ModelReference.TryParse($"model://{Guid.NewGuid()}@{tag}", out _).Should().BeFalse();
    }

    [Fact]
    public void Followable_stages_are_exactly_the_stages_a_line_may_receive()
    {
        // resolve 는 이 이름들을 그대로 stage= 로 받는다. 따라갈 수 있는 단계와 라인이 받을 수 있는 단계가
        // 어긋나면, 저장은 되는데 라인에서만 거절되는 참조가 생긴다.
        ModelReference.FollowableStages.Should().OnlyContain(s => s == s.ToLowerInvariant());
        var followable = ModelReference.FollowableStages
            .Select(s => Enum.Parse<ModelStage>(s, ignoreCase: true)).ToArray();
        followable.Should().BeEquivalentTo(Enum.GetValues<ModelStage>().Where(s => s.IsDeployable()));
        followable.Should().BeEquivalentTo([ModelStage.Staging, ModelStage.Production]);
    }
}

public class TrainingJobStateMachineTests
{
    [Theory]
    [InlineData(TrainingJobState.Queued, TrainingJobState.Assigned, true)]
    [InlineData(TrainingJobState.Assigned, TrainingJobState.Preparing, true)]
    [InlineData(TrainingJobState.Preparing, TrainingJobState.Running, true)]
    [InlineData(TrainingJobState.Running, TrainingJobState.Exporting, true)]
    [InlineData(TrainingJobState.Exporting, TrainingJobState.Uploading, true)]
    [InlineData(TrainingJobState.Uploading, TrainingJobState.Succeeded, true)]
    [InlineData(TrainingJobState.Running, TrainingJobState.Cancelled, true)]
    [InlineData(TrainingJobState.Failed, TrainingJobState.Queued, true)]
    [InlineData(TrainingJobState.Queued, TrainingJobState.Running, false)]
    [InlineData(TrainingJobState.Succeeded, TrainingJobState.Queued, false)]
    [InlineData(TrainingJobState.Cancelled, TrainingJobState.Queued, false)]
    [InlineData(TrainingJobState.Running, TrainingJobState.Preparing, false)]
    public void Transitions(TrainingJobState from, TrainingJobState to, bool ok) =>
        TrainingJobStateMachine.CanTransition(from, to).Should().Be(ok);

    [Fact]
    public void Terminal_and_active()
    {
        TrainingJobStateMachine.IsTerminal(TrainingJobState.Succeeded).Should().BeTrue();
        TrainingJobStateMachine.IsTerminal(TrainingJobState.Running).Should().BeFalse();
        TrainingJobStateMachine.IsActiveOnWorker(TrainingJobState.Uploading).Should().BeTrue();
        TrainingJobStateMachine.IsActiveOnWorker(TrainingJobState.Queued).Should().BeFalse();
        TrainingJobStateMachine.IsWorkerReportable(TrainingJobState.Succeeded).Should().BeFalse();
    }
}

public class HyperparamWhitelistTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Accepts_known_keys_and_normalizes()
    {
        var r = HyperparamWhitelist.Validate(TrainingScript.TrainDfine, J("""{"epochs": 10, "lr": "0.00025", "hsv_v": 0.4, "batch_size": 8}"""), out var errors);
        errors.Should().BeEmpty();
        r.Should().NotBeNull();
        r!["epochs"].Should().Be("10");
        r["lr"].Should().Be("0.00025");
        r["hsv_v"].Should().Be("0.4");
    }

    [Fact]
    public void Rejects_unknown_key_type_and_range()
    {
        HyperparamWhitelist.Validate(TrainingScript.TrainDfine, J("""{"epochs": 10, "__import__": "os"}"""), out var e1).Should().BeNull();
        e1.Should().ContainSingle(x => x.Contains("__import__"));

        HyperparamWhitelist.Validate(TrainingScript.TrainDfine, J("""{"epochs": "ten"}"""), out var e2).Should().BeNull();
        e2.Should().ContainSingle(x => x.Contains("epochs"));

        HyperparamWhitelist.Validate(TrainingScript.TrainDfine, J("""{"batch_size": 0}"""), out var e3).Should().BeNull();
        e3.Should().ContainSingle();

        HyperparamWhitelist.Validate(TrainingScript.TrainAnomaly, J("""{"method": "rm -rf"}"""), out var e4).Should().BeNull();
        e4.Should().ContainSingle(x => x.Contains("허용값"));

        // 스크립트별 화이트리스트: classifier 에는 mosaic 없음
        HyperparamWhitelist.Validate(TrainingScript.TrainClassifier, J("""{"mosaic": 1.0}"""), out var e5).Should().BeNull();
        e5.Should().ContainSingle();
    }

    [Fact]
    public void Null_or_empty_is_ok()
    {
        HyperparamWhitelist.Validate(TrainingScript.TrainYolo, null, out var e).Should().BeEmpty();
        e.Should().BeEmpty();
        HyperparamWhitelist.Validate(TrainingScript.TrainYolo, J("{}"), out _).Should().BeEmpty();
    }

    [Fact]
    public void ValidateNormalized_round_trip()
    {
        var hp = new Dictionary<string, string> { ["epochs"] = "3", ["method"] = "patchcore", ["coreset_ratio"] = "0.1" };
        HyperparamWhitelist.ValidateNormalized(TrainingScript.TrainAnomaly, hp, out var errors).Should().BeTrue();
        errors.Should().BeEmpty();
        hp["method"] = "evil";
        HyperparamWhitelist.ValidateNormalized(TrainingScript.TrainAnomaly, hp, out errors).Should().BeFalse();
    }

    /// <summary>
    /// 화이트리스트는 스크립트 argparse 와 1:1 이어야 한다. 한쪽에만 넣으면 서버는 받는데 스크립트가
    /// "unrecognized arguments" 로 죽고, 그것은 워커에서 학습을 돌려 봐야 드러난다.
    /// </summary>
    [Theory]
    [InlineData(TrainingScript.TrainDfine)]
    [InlineData(TrainingScript.TrainYolo)]
    [InlineData(TrainingScript.TrainClassifier)]
    [InlineData(TrainingScript.TrainAnomaly)]
    [InlineData(TrainingScript.TrainPpocr)]
    [InlineData(TrainingScript.TrainRfdetrSeg)]
    public void Every_whitelisted_key_is_a_script_argument(TrainingScript script)
    {
        var source = File.ReadAllText(Path.Combine(RepoScriptsDir(), script.FileName()));
        var missing = HyperparamWhitelist.For(script)
            .Where(s => !System.Text.RegularExpressions.Regex.IsMatch(
                source, $@"add_argument\(\s*[""']--{System.Text.RegularExpressions.Regex.Escape(s.Key)}[""']"))
            .Select(s => s.Key)
            .ToList();
        missing.Should().BeEmpty($"{script.FileName()} 의 argparse 에 없는 화이트리스트 키");
    }

    /// <summary>
    /// 학습 창의 흐린 기본값(placeholder)은 "비우면 이 값" 이라는 약속이다. 스크립트 argparse 기본값과 다르면
    /// 사람이 본 값과 다른 설정으로 학습이 돈다 — YOLO 칸에 60 이 보이는데 100 에폭을 돌았다 (ML-21).
    /// </summary>
    [Theory]
    [InlineData(TrainingScript.TrainDfine)]
    [InlineData(TrainingScript.TrainYolo)]
    [InlineData(TrainingScript.TrainClassifier)]
    [InlineData(TrainingScript.TrainAnomaly)]
    [InlineData(TrainingScript.TrainPpocr)]
    [InlineData(TrainingScript.TrainRfdetrSeg)]
    public void Default_hints_match_script_argparse_defaults(TrainingScript script)
    {
        var source = File.ReadAllText(Path.Combine(RepoScriptsDir(), script.FileName()));
        var mismatched = new List<string>();
        foreach (var spec in HyperparamWhitelist.For(script).Where(s => s.Default is not null))
        {
            // add_argument("--key", ... default=값 ...) — 한 호출이 여러 줄에 걸칠 수 있다
            var m = System.Text.RegularExpressions.Regex.Match(source,
                $@"add_argument\(\s*[""']--{System.Text.RegularExpressions.Regex.Escape(spec.Key)}[""'][^)]*?default\s*=\s*([^,\)\s]+)",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            if (!m.Success) { mismatched.Add($"{spec.Key}: 스크립트에 기본값 없음"); continue; }
            var scriptValue = m.Groups[1].Value.Trim('"', '\'');
            bool same = double.TryParse(scriptValue, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var a)
                        && double.TryParse(spec.Default, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var b)
                ? Math.Abs(a - b) <= 1e-12 * Math.Max(1, Math.Abs(a))
                : scriptValue == spec.Default;
            if (!same) mismatched.Add($"{spec.Key}: 화면 {spec.Default} · 스크립트 {scriptValue}");
        }
        mismatched.Should().BeEmpty($"{script.FileName()} 의 기본값과 화면 기본값이 같아야 한다");
    }

    [Fact]
    public void Dfine_patience_is_accepted_and_bounded()
    {
        HyperparamWhitelist.Validate(TrainingScript.TrainDfine, J("""{"patience": 30}"""), out var ok)!["patience"].Should().Be("30");
        ok.Should().BeEmpty();
        HyperparamWhitelist.Validate(TrainingScript.TrainDfine, J("""{"patience": -1}"""), out var bad).Should().BeNull();
        bad.Should().ContainSingle(x => x.Contains("patience"));
    }

    private static string RepoScriptsDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "scripts");
            if (File.Exists(Path.Combine(candidate, "train_dfine.py")) && Directory.Exists(Path.Combine(dir.FullName, "src")))
                return candidate;
        }
        throw new DirectoryNotFoundException("리포 루트의 scripts 폴더를 찾지 못했습니다");
    }
}

public class TrainingArgumentListTests
{
    [Fact]
    public void Builds_argument_list_without_string_concatenation()
    {
        var args = TrainingArgumentList.Build(new TrainingArgumentList.Request(
            TrainingScript.TrainDfine, @"C:\w\scripts\train_dfine.py", @"D:\", @"C:\w\jobs\1\output\", @"C:\w\pretrained\dfine-s",
            Seed: 42, Hyperparams: new Dictionary<string, string> { ["epochs"] = "5", ["lr"] = "0.00025", ["hsv_v"] = "0.4" }));

        args[0].Should().Be(@"C:\w\scripts\train_dfine.py");
        args.Should().ContainInOrder("--dataset", @"D:\.");           // 드라이브 루트 규칙
        args.Should().ContainInOrder("--output", @"C:\w\jobs\1\output"); // 후행 구분자 제거
        args.Should().ContainInOrder("--epochs", "5");
        args.Should().ContainInOrder("--lr", "0.00025");
        args.Should().ContainInOrder("--hsv_v", "0.4");
        args.Should().ContainInOrder("--pretrained", @"C:\w\pretrained\dfine-s");
        args.Should().ContainInOrder("--seed", "42");
        args.Should().Contain("--export_onnx");
        args.Should().NotContain(a => a.Contains(' ') && a.StartsWith("--"), "인자는 항상 개별 토큰");
    }

    [Fact]
    public void Ppocr_target_goes_first_and_no_seed()
    {
        var args = TrainingArgumentList.Build(new TrainingArgumentList.Request(
            TrainingScript.TrainPpocr, "train_ppocr.py", "ds", "out", null, 0,
            new Dictionary<string, string> { ["target"] = "recognition", ["epochs"] = "20" }));
        args[1].Should().Be("--target");
        args[2].Should().Be("recognition");
        args.Should().NotContain("--seed");
    }

    [Fact]
    public void NormalizeDir_matches_contracts_rule()
    {
        TrainingArgumentList.NormalizeDir(@"D:\").Should().Be(TrainingArgumentBuilder.NormalizeDir(@"D:\"));
        TrainingArgumentList.NormalizeDir(@"C:\a\b\").Should().Be(TrainingArgumentBuilder.NormalizeDir(@"C:\a\b\"));
    }
}

public class TrainingProtocolTrackerTests
{
    [Fact]
    public void Tracks_protocol_lines()
    {
        var t = new TrainingProtocolTracker();
        t.Apply("[INFO] hello").Kind.Should().Be(TrainingOutputKind.None);
        t.Apply("[EPOCH] 2/10").Kind.Should().Be(TrainingOutputKind.Epoch);
        t.CurrentEpoch.Should().Be(2);
        t.TotalEpochs.Should().Be(10);
        t.Apply("[LOSS] 0.1234").Loss.Should().Be(0.1234);
        t.Apply("[ACC] 0.87").Metric.Should().Be(0.87);
        t.Apply("[PROGRESS] 45.5").Progress.Should().Be(45.5);
        t.Apply(@"[ONNX] C:\out\best.onnx").OnnxPath.Should().Be(@"C:\out\best.onnx");
        t.Apply("[ERROR] boom").Error.Should().Be("boom");
        t.Apply("[DONE]").Kind.Should().Be(TrainingOutputKind.Done);
        t.SawDone.Should().BeTrue();
        TrainingProtocolTracker.IsCudaOom("RuntimeError: CUDA out of memory. Tried to allocate").Should().BeTrue();
        TrainingProtocolTracker.IsCudaOom("[EPOCH] 1/2").Should().BeFalse();
    }
}
