using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace BODA.VMS.MLOps.Server.Data;

/// <summary>
/// SQLite 가 "disk I/O error"(SQLITE_IOERR)를 내면 풀에 쥐고 있던 연결을 모두 버린다 — 다음 연결은 파일을 새로 연다.
///
/// <para><b>왜 필요한가.</b> PC 가 절전에서 깨어나며 데이터 드라이브가 다시 연결되면, 풀에 남아 있던 연결의
/// 파일 핸들이 무효가 된다. 풀은 그 연결을 계속 돌려주므로 서비스를 재시작할 때까지 모든 조회·저장이 실패했다
/// (운영 PC 에서 2026-11 에 세 번, 한 번은 일주일 동안 — 화면 첫 페이지는 정적이라 200 이 나와 알아채지 못했다).</para>
/// <para>버리기만 하면 그 한 번의 요청은 실패한다. 그래서 <see cref="SqliteIoRetryStrategy"/> 가 같은 작업을
/// 한 번 더 돌린다 — 그때는 새 연결이라 성공한다.</para>
/// </summary>
public sealed class SqliteIoRecovery(ILogger<SqliteIoRecovery> logger) : DbConnectionInterceptor, IDbCommandInterceptor
{
    private long _lastWarningTicks;

    /// <summary>SQLITE_IOERR(10) 와 그 확장 코드(10 | n&lt;&lt;8) — 예외 사슬 어디에 있어도 찾는다</summary>
    public static bool IsIoError(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is SqliteException { SqliteErrorCode: 10 }) return true;
        return false;
    }

    /// <summary>풀을 비운다. 이미 열려 있는 연결은 닫힐 때 풀로 돌아가지 않고 버려진다.</summary>
    public void Recover(Exception ex)
    {
        if (!IsIoError(ex)) return;
        SqliteConnection.ClearAllPools();
        // 계속 실패하는 디스크라면 요청마다 남기지 않는다 — 1분에 한 번
        long now = Environment.TickCount64, last = Interlocked.Read(ref _lastWarningTicks);
        if (now - last >= 60_000 && Interlocked.CompareExchange(ref _lastWarningTicks, now, last) == last)
            logger.LogWarning("DB 파일 입출력 오류 — 연결을 모두 버리고 새로 엽니다 (절전 복귀 뒤 흔하다): {Message}", ex.Message);
    }

    public override void ConnectionFailed(DbConnection connection, ConnectionErrorEventData eventData) => Recover(eventData.Exception);

    public override Task ConnectionFailedAsync(DbConnection connection, ConnectionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Recover(eventData.Exception);
        return Task.CompletedTask;
    }

    public void CommandFailed(DbCommand command, CommandErrorEventData eventData) => Recover(eventData.Exception);

    public Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Recover(eventData.Exception);
        return Task.CompletedTask;
    }
}

/// <summary>
/// 입출력 오류로 실패한 작업(조회 · SaveChanges)을 한 번만 다시 돌린다. 그 사이 <see cref="SqliteIoRecovery"/> 가
/// 풀을 비웠으므로 다시 돌 때는 새 연결이다. 이 서버는 트랜잭션을 직접 열지 않아 재시도 전략과 부딪히지 않는다
/// (직접 열면 EF 가 <c>CreateExecutionStrategy().Execute</c> 로 감싸라고 예외를 낸다).
/// </summary>
public sealed class SqliteIoRetryStrategy(ExecutionStrategyDependencies dependencies)
    : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.FromMilliseconds(200))
{
    protected override bool ShouldRetryOn(Exception exception) => SqliteIoRecovery.IsIoError(exception);
}
