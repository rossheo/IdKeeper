namespace IdKeeper.Web.Jobs;

/// <summary>
/// 예약 백업이 언제부터 밀려 있는지 기억한다. RedisBackupJob이 기록하고 RedisBackupAlertJob이 읽는다.
///
/// 마지막 백업 파일의 나이로 판단하지 않는 이유: Web이 오래 꺼져 있었거나 관리자가 주기를 줄이면
/// 파일이 이미 오래된 상태라, 백업을 시도해 보기도 전에 실패로 알리게 된다.
/// </summary>
public sealed class RedisBackupMonitor
{
	/// <summary>5분마다 재시도하므로, 이 시간 동안 밀렸으면 일시적인 오류가 아니라고 본다.</summary>
	public static readonly TimeSpan OverdueThreshold = TimeSpan.FromMinutes(30);

	public sealed record OverdueBackup(DateTime DueSinceUtc, string? LastError);

	private readonly Lock _lock = new();
	private DateTime? _dueSinceUtc;
	private string? _lastError;

	/// <summary>백업할 때가 됐음을 기록한다. 이미 밀려 있으면 처음 시각을 유지한다.</summary>
	public void MarkDue(DateTime utcNow)
	{
		lock (_lock)
		{
			_dueSinceUtc ??= utcNow;
		}
	}

	public void MarkFailed(string error)
	{
		lock (_lock)
		{
			_lastError = error;
		}
	}

	/// <summary>백업에 성공했거나 아직 백업할 때가 아니다.</summary>
	public void MarkUpToDate()
	{
		lock (_lock)
		{
			_dueSinceUtc = null;
			_lastError = null;
		}
	}

	/// <summary>알려야 할 만큼 백업이 밀렸으면 그 상태를, 아니면 null을 반환한다.</summary>
	public OverdueBackup? GetOverdue(DateTime utcNow)
	{
		lock (_lock)
		{
			return _dueSinceUtc is DateTime dueSinceUtc && utcNow - dueSinceUtc >= OverdueThreshold
				? new OverdueBackup(dueSinceUtc, _lastError)
				: null;
		}
	}
}
