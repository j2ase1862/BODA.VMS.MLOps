using System.IO.Compression;
using System.Text;
using System.Text.Json;
using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Export;
using BODA.VMS.MLOps.Core.Hashing;
using BODA.VMS.MLOps.Core.Labeling;
using BODA.VMS.MLOps.Server.Auth;
using BODA.VMS.MLOps.Server.Data;
using BODA.VMS.MLOps.Server.Data.Entities;
using BODA.VMS.MLOps.Server.Storage;
using Microsoft.EntityFrameworkCore;

namespace BODA.VMS.MLOps.Server.Services;

/// <summary>
/// 데이터셋을 그 시점 그대로 굳혀 학습이 대상으로 삼을 버전을 만든다 (개발 문서 §5.2).
///
/// 매니페스트(이미지 목록·라벨·분할)만 먼저 굳히고 내보내기 zip 은 처음 요청될 때 만든다.
/// 스냅샷을 떠 놓기만 하고 학습은 안 돌리는 경우가 많아, 그때마다 수 GB 를 미리 만들 이유가 없다.
/// 만든 zip 은 저장해 두므로 워커가 여러 번 받아도 한 번만 만든다.
/// </summary>
public sealed class DatasetSnapshotService(
    MlopsDbContext db, IArtifactStorage storage, ImageProcessor processor, AuditService audit, TimeProvider clock,
    ILogger<DatasetSnapshotService> logger)
{
    private static readonly SemaphoreSlim BuildLock = new(1, 1);
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>스토리지에 굳는 매니페스트. 이미지 id 와 라벨이 여기 박혀 재현성을 만든다.</summary>
    private sealed record ManifestFile(
        string DatasetName, TaskType TaskType, string[] Classes, string ExportFormat,
        DateTime CreatedAt, ManifestEntry[] Images);

    private sealed record ManifestEntry(
        Guid ImageId, string Sha256, string FileName, string Split, int Width, int Height, ManifestLabel[] Labels);

    private sealed record ManifestLabel(
        string Shape, string ClassName, double[]? Box, double[][]? Points, string? Text);

    /// <summary>
    /// 지금의 데이터셋으로 버전을 만든다. 라벨이 붙은 이미지만 담는다
    /// (라벨 없는 이미지는 검출에서는 배경 샘플로 쓸 수 있지만, 실수로 섞이는 쪽이 더 흔하다).
    /// 작업 중(<see cref="LabelStatus.InProgress"/>)인 이미지는 <paramref name="reviewedOnly"/> 를 꺼도 담지 않는다 —
    /// 사전 라벨이 채워지고 아무도 보지 않은 것이거나, 사람이 [저장하고 다음] 으로 마치지 않은 것이다.
    /// 그 라벨을 학습에 흘리면 오염은 모델이 나온 뒤에야 드러난다. 배경 샘플(<paramref name="includeUnlabeled"/>)로도 쓰지 않는다 —
    /// 상자가 덜 쳐진 사진을 배경으로 넣으면 결함을 정상으로 가르친다.
    /// </summary>
    public async Task<DatasetVersion> CreateSnapshotAsync(
        Guid datasetId, string? name, bool includeUnlabeled, bool reviewedOnly, CurrentUser user, CancellationToken ct)
    {
        var dataset = await db.Datasets.AsNoTracking().FirstOrDefaultAsync(d => d.Id == datasetId, ct)
                      ?? throw ApiException.NotFound("데이터셋");
        var classes = DatasetService.ClassesOf(dataset);

        var members = await db.DatasetImages.AsNoTracking().Where(m => m.DatasetId == datasetId)
            .Select(m => new { m.ImageId, m.Split }).ToListAsync(ct);
        if (members.Count == 0)
            throw ApiException.BadRequest(ErrorCodes.Validation, "데이터셋에 이미지가 없습니다.");

        var imageIds = members.Select(m => m.ImageId).ToList();
        var images = await db.Images.AsNoTracking().Where(i => imageIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, ct);
        var annotations = (await db.Annotations.AsNoTracking().Where(a => a.DatasetId == datasetId).ToListAsync(ct))
            .GroupBy(a => a.ImageId).ToDictionary(g => g.Key, g => g.ToList());
        var states = await db.ImageLabelStates.AsNoTracking().Where(s => s.DatasetId == datasetId)
            .ToDictionaryAsync(s => s.ImageId, ct);

        var entries = new List<ManifestEntry>();
        var inProgress = 0;
        foreach (var m in members.OrderBy(m => m.ImageId.ToString(), StringComparer.Ordinal))
        {
            if (!images.TryGetValue(m.ImageId, out var image)) continue;

            var status = states.GetValueOrDefault(m.ImageId)?.Status ?? LabelStatus.Unlabeled;
            if (reviewedOnly && status != LabelStatus.Reviewed) continue;
            if (status == LabelStatus.InProgress) { inProgress++; continue; }

            var labels = annotations.GetValueOrDefault(m.ImageId, [])
                .Select(a => AnnotationPayload.FromJson(a.Shape, a.ClassName, a.PayloadJson))
                .Where(a => a is not null).Select(a => a!).ToList();
            if (labels.Count == 0 && !includeUnlabeled) continue;

            entries.Add(new ManifestEntry(
                image.Id, image.Sha256, image.FileName, DatasetExportWriter.SplitDir(m.Split),
                image.Width, image.Height,
                labels.Select(ToManifestLabel).ToArray()));
        }

        if (entries.Count == 0)
            throw ApiException.BadRequest(ErrorCodes.Validation,
                reviewedOnly ? "검토를 마친 이미지가 없습니다."
                : inProgress > 0 ? $"라벨을 마친 이미지가 없습니다. 작업 중인 {inProgress}장은 [저장하고 다음] 이나 [검토 승인] 으로 마쳐야 담깁니다."
                : "라벨이 붙은 이미지가 없습니다.");

        // 굳은 분할과 어긋난 사진이 있으면 뜨지 않는다. 화면과 API 는 그런 이동을 막으므로 여기 걸리는 것은
        // 이 규칙이 생기기 전에 다시 나눈 데이터셋이다 — 지난 판에서 학습에 쓴 사진이 지금 시험으로 지정돼 있다.
        // 그대로 뜨면 그 판의 시험 점수는 모델이 이미 본 사진으로 낸 것이 된다.
        var entryIds = entries.Select(e => e.ImageId).ToArray();
        var locks = await db.DatasetSplitLocks.Where(l => l.DatasetId == datasetId && entryIds.Contains(l.ImageId))
            .ToDictionaryAsync(l => l.ImageId, l => l.HeldOut, ct);
        int learnedAsTest = 0, heldAsLearn = 0;
        foreach (var e in entries)
        {
            if (!locks.TryGetValue(e.ImageId, out var held)) continue;
            bool test = SplitLock.HeldOutFor(Enum.Parse<DatasetSplit>(e.Split, ignoreCase: true));
            if (test && !held) learnedAsTest++;
            else if (!test && held) heldAsLearn++;
        }
        if (learnedAsTest + heldAsLearn > 0)
            throw ApiException.Conflict(ErrorCodes.Validation,
                "분할이 지난 판과 어긋나 판을 뜰 수 없습니다. " +
                (learnedAsTest > 0 ? $"지난 판에서 학습·검증에 쓴 사진 {learnedAsTest}장이 시험으로 지정돼 있습니다 — 그 사진으로 채점하면 점수가 부풀려집니다. " : "") +
                (heldAsLearn > 0 ? $"지난 판에서 시험이던 사진 {heldAsLearn}장이 학습·검증으로 지정돼 있습니다 — 지난 평가와 견줄 수 없게 됩니다. " : "") +
                "데이터셋 화면에서 그 사진들을 고른 뒤 [분할 지정] 으로 되돌리세요.");

        var format = DatasetExportWriter.DefaultFormat(dataset.TaskType);
        var manifest = new ManifestFile(dataset.Name, dataset.TaskType, classes, format, Now, entries.ToArray());
        var json = JsonSerializer.Serialize(manifest, MlopsJson.Options);
        // 해시는 내용에서만 나온다 — 같은 이미지·라벨·분할이면 언제 떠도 같은 값
        var manifestHash = Sha256Util.HashString(json);

        var version = new DatasetVersion
        {
            Id = Guid.NewGuid(),
            // 이름에 박히는 시각은 사람이 읽는 것이라 서버 PC 의 현지 시각으로 쓴다 — UTC 로 쓰면 한국에서 9시간 이르게 보인다 (ML-05).
            Name = string.IsNullOrWhiteSpace(name) ? $"{dataset.Name} {clock.GetLocalNow():yyyy-MM-dd HH:mm}" : name.Trim(),
            TaskType = dataset.TaskType,
            ExportFormat = format,
            ManifestHash = manifestHash,
            ImageCount = entries.Count,
            AnnotationCount = entries.Sum(e => e.Labels.Length),
            ClassesJson = Mapping.ToJson(classes),
            CreatedBy = user.Name,
            CreatedAt = Now,
            Source = DatasetVersionSource.Snapshot,
            DatasetId = datasetId,
            SplitCountsJson = Mapping.ToJson(entries.GroupBy(e => e.Split).ToDictionary(g => g.Key, g => g.Count())),
        };
        version.ManifestKey = StorageKeys.DatasetManifest(version.Id);
        await storage.SaveAsync(version.ManifestKey, new MemoryStream(Encoding.UTF8.GetBytes(json)), ct);

        db.DatasetVersions.Add(version);
        // 이 판에 처음 담긴 사진의 쓰임을 굳힌다 — 이 순간부터 그 사진은 "모델이 본 사진" 이거나 "채점에 쓸 사진" 이다
        int lockedNow = 0;
        foreach (var e in entries)
        {
            if (locks.ContainsKey(e.ImageId)) continue;
            db.DatasetSplitLocks.Add(new DatasetSplitLock
            {
                DatasetId = datasetId, ImageId = e.ImageId, DatasetVersionId = version.Id, LockedAt = Now,
                HeldOut = SplitLock.HeldOutFor(Enum.Parse<DatasetSplit>(e.Split, ignoreCase: true)),
            });
            lockedNow++;
        }
        audit.Record(AuditService.Dataset, "VersionCreated", user.Name, version.Id.ToString(),
            new { datasetId, version.Name, version.ManifestHash, version.ImageCount, version.AnnotationCount, reviewedOnly, lockedNow });
        await db.SaveChangesAsync(ct);
        return version;
    }

    /// <summary>판에 굳은 사진 한 장 — 평가가 정답으로 쓴다</summary>
    public sealed record SnapshotItem(Guid ImageId, DatasetSplit Split, IReadOnlyList<LabelAnnotation> Labels);

    /// <summary>
    /// 판에 굳은 사진·라벨·분할을 읽는다. 밖에서 올린 판(매니페스트가 없다)이면 null —
    /// 그 판은 zip 안의 파일로만 존재해 사진별 정답을 서버가 알지 못한다.
    /// </summary>
    public async Task<IReadOnlyList<SnapshotItem>?> ReadItemsAsync(DatasetVersion version, CancellationToken ct)
    {
        if (version.ManifestKey is null || !storage.Exists(version.ManifestKey)) return null;
        using var reader = new StreamReader(storage.OpenRead(version.ManifestKey));
        var manifest = JsonSerializer.Deserialize<ManifestFile>(await reader.ReadToEndAsync(ct), MlopsJson.Options);
        return manifest?.Images
            .Select(e => new SnapshotItem(e.ImageId,
                Enum.TryParse<DatasetSplit>(e.Split, ignoreCase: true, out var split) ? split : DatasetSplit.Train,
                e.Labels.Select(FromManifestLabel).ToList()))
            .ToList();
    }

    /// <summary>
    /// 굳은 분할이 생기기 전에 뜬 판들을 읽어 그 쓰임을 굳힌다 — 서버가 뜰 때 한 번 (굳은 것이 하나도 없는 데이터셋만).
    ///
    /// <para>판을 오래된 것부터 본다. 어느 판에서든 학습·검증으로 쓰인 사진은 "학습에 쓴 사진" 이고, 담긴 판마다 시험이던
    /// 사진만 "시험" 으로 굳는다. 지난 판에서 학습에 쓰고 나중 판에서 시험이 된 사진은 학습 쪽으로 굳는다 —
    /// 그 사진으로는 더 채점할 수 없다. 그런 사진이 지금도 시험으로 지정돼 있으면 다음에 판을 뜰 때 이유와 함께 막힌다.</para>
    /// </summary>
    public async Task<int> BackfillSplitLocksAsync(CancellationToken ct)
    {
        var datasetIds = await db.DatasetVersions.AsNoTracking()
            .Where(v => v.Source == DatasetVersionSource.Snapshot && v.DatasetId != null && v.ManifestKey != null)
            .Select(v => v.DatasetId!.Value).Distinct().ToListAsync(ct);
        var alreadyLocked = (await db.DatasetSplitLocks.AsNoTracking().Select(l => l.DatasetId).Distinct().ToListAsync(ct)).ToHashSet();

        int total = 0;
        foreach (var datasetId in datasetIds.Where(id => !alreadyLocked.Contains(id)))
        {
            var versions = await db.DatasetVersions.AsNoTracking()
                .Where(v => v.DatasetId == datasetId && v.Source == DatasetVersionSource.Snapshot && v.ManifestKey != null)
                .OrderBy(v => v.CreatedAt).ToListAsync(ct);

            var found = new Dictionary<Guid, DatasetSplitLock>();
            foreach (var version in versions)
            {
                if (!storage.Exists(version.ManifestKey!)) continue;
                ManifestFile? manifest;
                try
                {
                    using var reader = new StreamReader(storage.OpenRead(version.ManifestKey!));
                    manifest = JsonSerializer.Deserialize<ManifestFile>(await reader.ReadToEndAsync(ct), MlopsJson.Options);
                }
                catch (Exception ex) when (ex is JsonException or IOException)
                {
                    logger.LogWarning(ex, "굳은 분할 채우기: 판 {Version} 의 매니페스트를 읽지 못해 건너뜁니다", version.Id);
                    continue;
                }
                foreach (var entry in manifest?.Images ?? [])
                {
                    bool held = Enum.TryParse<DatasetSplit>(entry.Split, ignoreCase: true, out var split) && SplitLock.HeldOutFor(split);
                    if (found.TryGetValue(entry.ImageId, out var existing))
                    {
                        if (!held) existing.HeldOut = false;   // 한 번이라도 학습에 쓰였으면 시험이 될 수 없다
                        continue;
                    }
                    found[entry.ImageId] = new DatasetSplitLock
                    {
                        DatasetId = datasetId, ImageId = entry.ImageId, HeldOut = held,
                        DatasetVersionId = version.Id, LockedAt = version.CreatedAt,
                    };
                }
            }
            db.DatasetSplitLocks.AddRange(found.Values);
            total += found.Count;
            logger.LogInformation("굳은 분할 채우기: 데이터셋 {Dataset} — 판 {Versions}개에서 {Count}장 (시험 {Held}장)",
                datasetId, versions.Count, found.Count, found.Values.Count(l => l.HeldOut));
        }
        if (total > 0) await db.SaveChangesAsync(ct);
        return total;
    }

    /// <summary>
    /// 내보내기 zip 을 연다. 아직 없으면 매니페스트를 보고 만든다.
    /// 동시에 두 워커가 같은 버전을 받아도 한 번만 만들도록 잠근다.
    /// </summary>
    public async Task<(Stream Stream, DatasetVersion Version)> OpenExportAsync(Guid versionId, string? format, CancellationToken ct)
    {
        var version = await db.DatasetVersions.FirstOrDefaultAsync(v => v.Id == versionId, ct)
                      ?? throw ApiException.NotFound("데이터셋 버전");
        if (!string.IsNullOrWhiteSpace(format) && !format.Equals(version.ExportFormat, StringComparison.OrdinalIgnoreCase))
            throw ApiException.BadRequest(ErrorCodes.Validation,
                $"이 버전은 {version.ExportFormat} 형식으로만 내보낼 수 있습니다 (요청: {format}).");

        if (version.StorageKey is { } key && storage.Exists(key))
        {
            await EnsureExportShaAsync(version, key, ct);
            return (storage.OpenRead(key), version);
        }

        if (version.Source == DatasetVersionSource.Upload)
            throw ApiException.NotFound("데이터셋 파일");

        await BuildLock.WaitAsync(ct);
        try
        {
            // 기다리는 사이에 다른 요청이 만들었을 수 있다
            await db.Entry(version).ReloadAsync(ct);
            if (version.StorageKey is { } ready && storage.Exists(ready))
                return (storage.OpenRead(ready), version);

            await BuildExportAsync(version, ct);
            await db.SaveChangesAsync(ct);
            return (storage.OpenRead(version.StorageKey!), version);
        }
        finally { BuildLock.Release(); }
    }

    /// <summary>
    /// 이 고침(zip 바이트 해시를 따로 두기) 전에 구워 둔 판에는 <see cref="DatasetVersion.ExportSha256"/> 이 없다.
    /// 그때는 지금 한 번 계산해 채운다 — 그러지 않으면 그 판을 받는 쪽이 영영 대조할 값을 못 받는다.
    /// </summary>
    private async Task EnsureExportShaAsync(DatasetVersion version, string key, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(version.ExportSha256)) return;

        await using (var stream = storage.OpenRead(key))
            version.ExportSha256 = await Sha256Util.HashStreamAsync(stream, ct);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("데이터셋 버전 {Id} 의 zip 해시를 뒤늦게 채웠습니다", version.Id);
    }

    private async Task BuildExportAsync(DatasetVersion version, CancellationToken ct)
    {
        if (version.ManifestKey is null || !storage.Exists(version.ManifestKey))
            throw ApiException.NotFound("데이터셋 매니페스트");

        string json;
        using (var reader = new StreamReader(storage.OpenRead(version.ManifestKey)))
            json = await reader.ReadToEndAsync(ct);
        var manifest = JsonSerializer.Deserialize<ManifestFile>(json, MlopsJson.Options)
                       ?? throw ApiException.NotFound("데이터셋 매니페스트");

        var imageIds = manifest.Images.Select(i => i.ImageId).ToList();
        var images = await db.Images.AsNoTracking().Where(i => imageIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);

        var exportImages = new List<ExportImage>();
        foreach (var entry in manifest.Images)
        {
            var labels = entry.Labels.Select(FromManifestLabel).ToList();
            // OCR 은 글자 영역마다 크롭을 내므로, 내보내기 쪽이 이 이름 뒤에 영역 번호를 붙인다
            var fileName = manifest.ExportFormat == "ppocr"
                ? $"{Path.GetFileNameWithoutExtension(entry.FileName)}-{entry.ImageId:N}.jpg"
                : UniqueFileName(entry);
            exportImages.Add(new ExportImage(entry.ImageId, entry.Sha256, fileName,
                Enum.Parse<DatasetSplit>(entry.Split, ignoreCase: true), entry.Width, entry.Height, labels));
        }

        var temp = storage.CreateTempPath(".zip");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
            {
                var sink = new ZipExportSink(archive, images, storage, processor, logger);
                DatasetExportWriter.Write(
                    new ExportManifest(manifest.DatasetName, manifest.TaskType, manifest.Classes, exportImages),
                    manifest.ExportFormat, sink);
            }

            // 받는 쪽이 대조할 값은 zip 바이트의 해시다. ManifestHash 는 내용의 신원이라
            // 여기 쓸 수 없다 — 같은 내용이라도 zip 은 구울 때마다 바이트가 달라진다.
            version.ExportSha256 = await Sha256Util.HashFileAsync(temp, ct);

            var key = StorageKeys.Dataset(version.Id);
            await storage.DeleteAsync(key, ct);
            version.SizeBytes = await storage.CommitTempAsync(temp, key, ct);
            version.StorageKey = key;
            logger.LogInformation("데이터셋 버전 {Id} 내보내기 생성 ({Count}장, {Size} bytes)",
                version.Id, exportImages.Count, version.SizeBytes);
        }
        finally { TempFileWriter.TryDelete(temp); }
    }

    /// <summary>같은 파일명이 여러 장 있을 수 있어 id 조각을 붙여 겹치지 않게 한다</summary>
    private static string UniqueFileName(ManifestEntry entry)
    {
        var stem = Path.GetFileNameWithoutExtension(entry.FileName);
        var ext = Path.GetExtension(entry.FileName);
        return $"{stem}-{entry.Sha256[..8]}{(string.IsNullOrEmpty(ext) ? ".jpg" : ext)}";
    }

    private static ManifestLabel ToManifestLabel(LabelAnnotation a) => new(
        a.Shape.ToString(), a.ClassName,
        a.Box is { } b ? [b.X, b.Y, b.Width, b.Height] : null,
        a.Polygon?.Select(p => new[] { p.X, p.Y }).ToArray(),
        a.Text);

    private static LabelAnnotation FromManifestLabel(ManifestLabel l) => new()
    {
        Shape = Enum.Parse<AnnotationShape>(l.Shape, ignoreCase: true),
        ClassName = l.ClassName,
        Box = l.Box is { Length: 4 } b ? new NormBox(b[0], b[1], b[2], b[3]) : null,
        Polygon = l.Points?.Where(p => p.Length >= 2).Select(p => new NormPoint(p[0], p[1])).ToList(),
        Text = l.Text,
    };

    /// <summary>
    /// 내보내기 형식이 정한 경로대로 zip 에 담는다. 이미지는 재인코딩하지 않고 원본을 복사한다.
    /// OCR 만 예외로, 내보내기 쪽이 고른 글자 영역을 잘라 넣는다 (PP-OCR 인식 학습이 크롭을 쓰기 때문).
    /// </summary>
    private sealed class ZipExportSink(
        ZipArchive archive, Dictionary<Guid, Image> images, IArtifactStorage storage,
        ImageProcessor processor, ILogger logger) : IExportSink
    {
        public void WriteText(string path, string content)
        {
            var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }

        public void WriteImage(string path, Guid imageId)
        {
            if (!images.TryGetValue(imageId, out var image))
            {
                logger.LogWarning("내보내기: 이미지 레코드 없음 {Id}", imageId);
                return;
            }
            if (!storage.Exists(image.StorageKey))
            {
                logger.LogWarning("내보내기: 이미지 파일 없음 {Key}", image.StorageKey);
                return;
            }

            // 이미지는 이미 압축돼 있어 다시 압축해도 이득이 없다
            var entry = archive.CreateEntry(path, CompressionLevel.NoCompression);
            using var target = entry.Open();
            using var source = storage.OpenRead(image.StorageKey);
            source.CopyTo(target);
        }

        public bool WriteCrop(string path, Guid imageId, NormBox box)
        {
            if (!images.TryGetValue(imageId, out var image))
            {
                logger.LogWarning("내보내기: 이미지 레코드 없음 {Id}", imageId);
                return false;
            }
            var local = storage.LocalPath(image.StorageKey);
            if (local is null || !File.Exists(local))
            {
                logger.LogWarning("내보내기: 이미지 파일 없음 {Key}", image.StorageKey);
                return false;
            }
            if (processor.Crop(local, box.X, box.Y, box.Width, box.Height) is not { } crop)
            {
                logger.LogWarning("내보내기: 글자 영역을 잘라 내지 못해 그 샘플을 뺍니다 {Id} {Path}", imageId, path);
                return false;
            }

            var entry = archive.CreateEntry(path, CompressionLevel.NoCompression);
            using var target = entry.Open();
            target.Write(crop, 0, crop.Length);
            return true;
        }
    }
}
