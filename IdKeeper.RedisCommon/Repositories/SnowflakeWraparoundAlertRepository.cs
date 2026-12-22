using StackExchange.Redis;

namespace IdKeeper.Database.Redis.Repositories;

public sealed class SnowflakeWraparoundAlertRepository(IConnectionMultiplexer multiplexer)
{
	private IDatabase Db => multiplexer.GetDatabase();

	/// <summary>(wrap-around 시점, 마일스톤) 알림을 이 사용자에게 이미 보냈는지 확인한다.</summary>
	public async Task<bool> IsSentAsync(DateTime wraparoundDateUtc, string milestone, string userId)
	{
		return await Db.KeyExistsAsync(
				RedisKeyNames.SnowflakeWraparoundAlert.SentToAll(wraparoundDateUtc.Ticks, milestone))
			|| await Db.KeyExistsAsync(
				RedisKeyNames.SnowflakeWraparoundAlert.SentToUser(
					wraparoundDateUtc.Ticks, milestone, userId));
	}

	/// <summary>전송에 성공한 뒤에만 호출한다. 먼저 기록하면 전송에 실패한 알림이 영영 누락된다.</summary>
	public async Task MarkSentAsync(DateTime wraparoundDateUtc, string milestone, string userId)
	{
		await Db.StringSetAsync(
			RedisKeyNames.SnowflakeWraparoundAlert.SentToUser(wraparoundDateUtc.Ticks, milestone, userId),
			"1");
	}
}
