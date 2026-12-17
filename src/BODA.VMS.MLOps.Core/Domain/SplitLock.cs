namespace BODA.VMS.MLOps.Core.Domain;

/// <summary>
/// 굳은 분할의 규칙 — <b>한 번 시험이면 계속 시험, 한 번 학습에 쓴 사진은 시험이 될 수 없다.</b>
///
/// <para>모델을 채점하는 시험 사진은 그 모델이 학습 때 한 번도 보지 않은 것이어야 한다. 그런데 분할을 다시 나누면
/// 지난 판에서 학습에 쓴 사진이 이번 판의 시험이 될 수 있고, 그러면 점수가 실제보다 좋게 나온다 — 오류도 나지 않는다.
/// 그래서 사진이 판(스냅샷)에 담기는 순간 그 데이터셋 안에서의 쓰임을 굳힌다.</para>
///
/// <para>학습과 검증 사이는 오갈 수 있다. 검증 사진은 학습 중에 모델을 고르는 데 쓰이므로 이미 "본" 사진이다 —
/// 둘 다 시험이 될 수 없다는 점에서 같다.</para>
/// </summary>
public static class SplitLock
{
    /// <param name="heldOut">굳은 쓰임. true = 시험으로 굳음, false = 학습·검증에 쓰임, null = 아직 어느 판에도 담기지 않음</param>
    /// <param name="to">옮기려는 분할</param>
    public static bool CanMove(bool? heldOut, DatasetSplit to) => heldOut switch
    {
        null => true,
        true => to == DatasetSplit.Test,
        false => to != DatasetSplit.Test,
    };

    /// <summary>판에 담길 때의 분할이 굳는 쓰임이다</summary>
    public static bool HeldOutFor(DatasetSplit split) => split == DatasetSplit.Test;

    /// <summary>
    /// 굳은 사진을 데이터셋에 다시 담을 때의 분할. 뺐다가 다시 담아 굳은 쓰임을 지우는 길을 막는다 —
    /// 시험으로 굳은 사진은 무엇을 골랐든 시험으로, 학습에 쓴 사진은 시험을 골랐으면 학습으로 들어간다.
    /// </summary>
    public static DatasetSplit Resolve(bool? heldOut, DatasetSplit requested) => heldOut switch
    {
        true => DatasetSplit.Test,
        false when requested == DatasetSplit.Test => DatasetSplit.Train,
        _ => requested,
    };
}
