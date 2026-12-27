using IdKeeper.Database.Redis.Extensions;
using StackExchange.Redis;

namespace IdKeeper.Database.Redis.Repositories;

/// <summary>
/// 관리자가 마지막으로 내려받은 백업이 언제의 데이터인지 기록한다. 예약 백업은 클러스터 안에만
/// 저장되므로, 클러스터 밖에 보관할 사본이 오래됐는지 판단하는 기준이다.
/// </summary>
public sealed class RedisBackupExportRepository(IConnectionMultiplexer multiplexer)
{
	private IDatabase Db => multiplexer.GetDatabase();

	/// <summary>한 번도 내려받은 적이 없으면 null을 반환한다.</summary>
	public async Task<DateTime?> GetLastExportedAsync(CancellationToken cancellationToken = default)
	{
		RedisValue value = await Db.StringGetAsync(RedisKeyNames.RedisBackupExport.LastExportedAtUtc)
			.WaitAsync(cancellationToken);
		return ((string?)value).ToUtcDateTimeOrNull();
	}

	/// <param name="backupUtc">
	/// 내려받은 시각이 아니라 백업이 만들어진 시각. 오래된 백업 파일을 내려받았다고 해서 최신
	/// 사본이 생긴 것은 아니므로, 이미 기록된 시각보다 오래됐으면 무시한다.
	/// </param>
	public async Task RecordAsync(DateTime backupUtc, CancellationToken cancellationToken = default)
	{
		if (await GetLastExportedAsync(cancellationToken) is DateTime last && last >= backupUtc)
		{
			return;
		}

		await Db.StringSetAsync(
			RedisKeyNames.RedisBackupExport.LastExportedAtUtc, backupUtc.ToUnixSeconds())
			.WaitAsync(cancellationToken);
	}
}
