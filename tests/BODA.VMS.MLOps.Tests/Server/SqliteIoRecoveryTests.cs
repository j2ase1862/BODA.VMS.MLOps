using System.Data.Common;
using System.Diagnostics;
using BODA.VMS.MLOps.Server.Data;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace BODA.VMS.MLOps.Tests.Server;

/// <summary>
/// 절전 복귀 뒤 DB 파일 핸들이 무효가 되어도 서버가 재시작 없이 되살아나는지 (운영 PC 2026-11, <see cref="SqliteIoRecovery"/>).
/// </summary>
public class SqliteIoRecoveryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mlops-ioerr-" + Guid.NewGuid().ToString("N")[..8]);

    public SqliteIoRecoveryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>처음 <see cref="Remaining"/> 번의 명령을 SQLITE_IOERR(또는 지정한 코드)로 실패시킨다</summary>
    private sealed class FaultInjector(int code = 10) : DbCommandInterceptor
    {
        public int Remaining;
        public int Executed;

        private void Hit()
        {
            Executed++;
            if (Remaining > 0) { Remaining--; throw new SqliteException(code == 10 ? "disk I/O error" : "constraint failed", code); }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r) { Hit(); return r; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken ct = default) { Hit(); return ValueTask.FromResult(r); }
    }

    private static MlopsDbContext Context(string path, bool recover, params IInterceptor[] extra)
    {
        var b = new DbContextOptionsBuilder<MlopsDbContext>();
        if (recover)
            b.UseSqlite($"Data Source={path}", s => s.ExecutionStrategy(d => new SqliteIoRetryStrategy(d)))
             .AddInterceptors([new SqliteIoRecovery(NullLogger<SqliteIoRecovery>.Instance), .. extra]);
        else
            b.UseSqlite($"Data Source={path}").AddInterceptors(extra);
        return new MlopsDbContext(b.Options);
    }

    private string NewDb(string name)
    {
        var path = Path.Combine(_dir, name);
        using var db = Context(path, recover: false);
        db.Database.EnsureCreated();
        return path;
    }

    [Fact]
    public async Task 입출력_오류는_한_번_다시_돌아_성공한다()
    {
        var path = NewDb("a.db");
        var fault = new FaultInjector { Remaining = 1 };
        await using var db = Context(path, recover: true, fault);

        (await db.Workers.CountAsync()).Should().Be(0);
        fault.Executed.Should().Be(2, "실패 한 번 + 새 연결로 다시 한 번");
    }

    [Fact]
    public async Task 계속_실패하면_한_번만_다시_돌고_오류를_돌려준다()
    {
        var path = NewDb("b.db");
        var fault = new FaultInjector { Remaining = 99 };
        await using var db = Context(path, recover: true, fault);

        var act = () => db.Workers.CountAsync();
        (await act.Should().ThrowAsync<Exception>()).Which.Should().Match<Exception>(e => SqliteIoRecovery.IsIoError(e));
        fault.Executed.Should().Be(2, "망가진 디스크에서 요청마다 오래 붙잡지 않는다");
    }

    [Fact]
    public async Task 입출력_오류가_아니면_다시_돌지_않는다()
    {
        var path = NewDb("c.db");
        var fault = new FaultInjector(code: 19) { Remaining = 1 };   // SQLITE_CONSTRAINT
        await using var db = Context(path, recover: true, fault);

        await db.Invoking(d => d.Workers.CountAsync()).Should().ThrowAsync<Exception>();
        fault.Executed.Should().Be(1);
    }

    [Fact]
    public void 확장_코드와_감싼_예외도_입출력_오류로_본다()
    {
        // SQLITE_IOERR_READ = 10 | (1<<8) — Microsoft.Data.Sqlite 는 SqliteErrorCode 에 기본 코드(10)를 담는다
        SqliteIoRecovery.IsIoError(new InvalidOperationException("wrap", new SqliteException("disk I/O error", 10, 266))).Should().BeTrue();
        SqliteIoRecovery.IsIoError(new SqliteException("database is locked", 5)).Should().BeFalse();
        SqliteIoRecovery.IsIoError(null).Should().BeFalse();
    }

    [Fact]
    public void 서버가_복구와_재시도를_켜고_뜬다()
    {
        using var factory = new MlopsApiFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MlopsDbContext>();
        db.Database.CreateExecutionStrategy().Should().BeOfType<SqliteIoRetryStrategy>();
        db.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptions>()
            .FindExtension<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>()!
            .Interceptors.Should().ContainSingle(i => i is SqliteIoRecovery);
    }
}

/// <summary>
/// 실제로 볼륨을 떼어 핸들을 무효로 만든다 — 절전 복귀와 같은 상태. 관리자 권한과 빈 볼륨이 필요해 환경 변수로 줄 때만 돈다.
/// <code>
/// set MLOPS_TEST_DISMOUNT_VOLUME=R:   (가상 디스크 등 지워도 되는 볼륨, 관리자 셸)
/// </code>
/// </summary>
public class SqliteVolumeDismountTests(ITestOutputHelper output)
{
    private static string? Volume => Environment.GetEnvironmentVariable("MLOPS_TEST_DISMOUNT_VOLUME") is { Length: > 0 } v ? v.TrimEnd('\\') : null;

    private static void Dismount(string volume)
    {
        using var p = Process.Start(new ProcessStartInfo("fsutil", $"volume dismount {volume}") { RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit();
        p.ExitCode.Should().Be(0, p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd());
    }

    private static MlopsDbContext Context(string path, bool recover)
    {
        var b = new DbContextOptionsBuilder<MlopsDbContext>();
        if (recover)
            b.UseSqlite($"Data Source={path}", s => s.ExecutionStrategy(d => new SqliteIoRetryStrategy(d)))
             .AddInterceptors(new SqliteIoRecovery(NullLogger<SqliteIoRecovery>.Instance));
        else
            b.UseSqlite($"Data Source={path}");
        return new MlopsDbContext(b.Options);
    }

    private static async Task<string> Try(Func<MlopsDbContext> make)
    {
        try { await using var db = make(); return $"ok {await db.Workers.CountAsync()}"; }
        catch (Exception e) { return SqliteIoRecovery.IsIoError(e) ? "ioerr" : $"error {e.GetType().Name}: {e.Message}"; }
    }

    [Fact]
    public async Task 볼륨이_떨어졌다_붙어도_재시작_없이_되살아난다()
    {
        if (Volume is not { } volume) return;
        var dir = Path.Combine(volume + "\\", "mlops-dismount-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string bare = Path.Combine(dir, "bare.db"), fixedDb = Path.Combine(dir, "fixed.db");
        foreach (var p in new[] { bare, fixedDb })
        {
            await using var db = Context(p, recover: false);
            await db.Database.EnsureCreatedAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        }

        // 고치기 전 — 풀의 연결이 죽은 핸들을 쥐고 있으면 몇 번을 다시 해도 실패한다 (운영 서버가 이랬다)
        (await Try(() => Context(bare, false))).Should().Be("ok 0");
        Dismount(volume);
        var before = new List<string>();
        for (int i = 0; i < 3; i++) before.Add(await Try(() => Context(bare, false)));
        output.WriteLine("복구 없음: " + string.Join(" · ", before));
        before.Should().OnlyContain(r => r == "ioerr", "재현이 되어야 고친 것을 믿을 수 있다");

        SqliteConnection.ClearAllPools();   // 아래 시험이 위의 죽은 연결을 물려받지 않게

        // 고친 뒤 — 첫 요청부터 성공한다 (실패 → 풀 비움 → 새 연결로 한 번 더)
        (await Try(() => Context(fixedDb, true))).Should().Be("ok 0");
        Dismount(volume);
        var after = new List<string>();
        for (int i = 0; i < 3; i++) after.Add(await Try(() => Context(fixedDb, true)));
        output.WriteLine("복구 있음: " + string.Join(" · ", after));
        after.Should().OnlyContain(r => r == "ok 0");

        // 쓰기도 된다
        await using (var db = Context(fixedDb, true))
        {
            db.Workers.Add(new BODA.VMS.MLOps.Server.Data.Entities.Worker { Id = Guid.NewGuid(), MachineName = "dismount-test" });
            await db.SaveChangesAsync();
        }
        (await Try(() => Context(fixedDb, true))).Should().Be("ok 1");
        SqliteConnection.ClearAllPools();
    }
}
