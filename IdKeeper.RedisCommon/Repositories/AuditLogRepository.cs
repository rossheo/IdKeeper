using IdKeeper.Database.Redis.Extensions;
using IdKeeper.Database.Redis.Models;
using StackExchange.Redis;

namespace IdKeeper.Database.Redis.Repositories;

public sealed class AuditLogRepository(IConnectionMultiplexer multiplexer)
{
	// 필터 조회에서 한 번에 요청하는 항목 수. 왕복 횟수를 줄이면서 Redis를 오래 붙잡지 않는 크기로 둔다.
	private const Int32 FilterBatchSize = 500;

	private static readonly RedisValue[] FilterFields = ["Action", "Actor", "Requester"];

	private IDatabase Db => multiplexer.GetDatabase();

	public async Task AppendAsync(
		string action, string actor, string? requester = null, IEnumerable<Int32>? affectedIds = null,
		string? remoteIp = null, string? detail = null, CancellationToken cancellationToken = default)
	{
		DateTime nowUtc = DateTime.UtcNow;
		Int64 id = await Db.StringIncrementAsync(RedisKeyNames.AuditLog.Seq);

		HashEntry[] fields =
		[
			new("Action", action),
			new("Actor", actor),
			new("Requester", requester ?? string.Empty),
			new("AffectedIds", affectedIds is null ? string.Empty : string.Join(",", affectedIds)),
			new("RemoteIp", remoteIp ?? string.Empty),
			new("Detail", detail ?? string.Empty),
			new("CreatedAtUtc", nowUtc.ToUnixSeconds()),
		];

		await Db.HashSetAsync(RedisKeyNames.AuditLog.Entry(id), fields);
		await Db.SortedSetAddAsync(RedisKeyNames.AuditLog.All, id, nowUtc.ToUnixSeconds());
	}

	/// <summary>
	/// 시간 역순으로 한 페이지를 조회한다. 필터가 없으면 해당 페이지만 읽는다. 필터가 있으면 전체 건수를
	/// 세야 하므로 모든 항목을 훑되, 비교에 필요한 필드만 묶음으로 읽고 본문은 해당 페이지만 읽는다.
	/// Action은 완전일치, Actor·Requester는 부분일치다. 90일 보존 정책으로 규모가 제한되어 별도 인덱스는
	/// 두지 않는다.
	/// </summary>
	public async Task<(List<AuditLog> Items, Int32 TotalCount)> QueryAsync(
		string? actionFilter, string? actorFilter, string? requesterFilter,
		Int32 page, Int32 pageSize, CancellationToken cancellationToken = default)
	{
		Int64 offset = (Int64)page * pageSize;

		if (actionFilter is null
			&& string.IsNullOrEmpty(actorFilter)
			&& string.IsNullOrEmpty(requesterFilter))
		{
			Int64 totalCount = await Db.SortedSetLengthAsync(RedisKeyNames.AuditLog.All);
			RedisValue[] pageIds = await Db.SortedSetRangeByRankAsync(
				RedisKeyNames.AuditLog.All, offset, offset + pageSize - 1, Order.Descending);
			return (await GetManyAsync(pageIds, cancellationToken), (Int32)totalCount);
		}

		RedisValue[] allIds = await Db.SortedSetRangeByRankAsync(
			RedisKeyNames.AuditLog.All, order: Order.Descending);

		List<RedisValue> matchedIds = [];
		foreach (RedisValue[] ids in allIds.Chunk(FilterBatchSize))
		{
			RedisValue[][] rows = await Task.WhenAll(ids.Select(id =>
					Db.HashGetAsync(RedisKeyNames.AuditLog.Entry((Int64)id), FilterFields)))
				.WaitAsync(cancellationToken);
			for (Int32 i = 0; i < ids.Length; i++)
			{
				if (IsMatch(rows[i], actionFilter, actorFilter, requesterFilter))
				{
					matchedIds.Add(ids[i]);
				}
			}
		}

		RedisValue[] matchedPageIds = [.. matchedIds.Skip((Int32)offset).Take(pageSize)];
		return (await GetManyAsync(matchedPageIds, cancellationToken), matchedIds.Count);
	}

	// FilterFields 순서(Action, Actor, Requester)로 읽은 값을 비교한다.
	private static bool IsMatch(
		RedisValue[] row, string? actionFilter, string? actorFilter, string? requesterFilter)
	{
		// Action은 모든 항목에 있으므로, 없으면 인덱스에만 남고 본문은 지워진 항목이다.
		if (row[0].IsNull)
		{
			return false;
		}

		return (actionFilter is null || row[0] == actionFilter)
			&& Contains(row[1], actorFilter)
			&& Contains(row[2], requesterFilter);

		static bool Contains(RedisValue value, string? filter) =>
			string.IsNullOrEmpty(filter)
			|| ((string?)value ?? string.Empty).Contains(filter, StringComparison.OrdinalIgnoreCase);
	}

	private async Task<List<AuditLog>> GetManyAsync(RedisValue[] ids, CancellationToken cancellationToken)
	{
		AuditLog?[] entries = await Task.WhenAll(
			ids.Select(id => GetAsync((Int64)id, cancellationToken))).WaitAsync(cancellationToken);
		return [.. entries.OfType<AuditLog>()];
	}

	public async Task<AuditLog?> GetAsync(Int64 id, CancellationToken cancellationToken = default)
	{
		HashEntry[] entries = await Db.HashGetAllAsync(RedisKeyNames.AuditLog.Entry(id));
		if (entries.Length == 0)
		{
			return null;
		}

		Dictionary<string, string> fields = entries.ToDictionary(
			e => (string)e.Name!, e => (string)e.Value!);
		return new AuditLog
		{
			Id = id,
			Action = fields.GetValueOrDefault("Action", string.Empty),
			Actor = fields.GetValueOrDefault("Actor", string.Empty),
			Requester = string.IsNullOrEmpty(fields.GetValueOrDefault("Requester"))
				? null
				: fields["Requester"],
			AffectedIds = string.IsNullOrEmpty(fields.GetValueOrDefault("AffectedIds"))
				? null
				: fields["AffectedIds"],
			RemoteIp = string.IsNullOrEmpty(fields.GetValueOrDefault("RemoteIp"))
				? null
				: fields["RemoteIp"],
			Detail = string.IsNullOrEmpty(fields.GetValueOrDefault("Detail")) ? null : fields["Detail"],
			CreatedAtUtc = fields["CreatedAtUtc"].ToUtcDateTime(),
		};
	}

	/// <summary>90일 이상 지난 로그를 청크 단위로 삭제한다(CleanupAuditLogJob).</summary>
	public async Task<Int32> DeleteOlderThanAsync(
		DateTime cutoffUtc, Int32 batchSize = 200, CancellationToken cancellationToken = default)
	{
		Int64 cutoffUnix = cutoffUtc.ToUnixSeconds();
		Int32 totalDeleted = 0;

		while (true)
		{
			RedisValue[] ids = await Db.SortedSetRangeByScoreAsync(
				RedisKeyNames.AuditLog.All, double.NegativeInfinity, cutoffUnix, take: batchSize);
			if (ids.Length == 0)
			{
				break;
			}

			foreach (RedisValue id in ids)
			{
				await Db.KeyDeleteAsync(RedisKeyNames.AuditLog.Entry((Int64)id));
				await Db.SortedSetRemoveAsync(RedisKeyNames.AuditLog.All, id);
			}

			totalDeleted += ids.Length;
			if (ids.Length < batchSize)
			{
				break;
			}
		}

		return totalDeleted;
	}
}
