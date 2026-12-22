using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using StackExchange.Redis;

namespace IdKeeper.Database.Redis.Backup;

/// <summary>
/// IdKeeper/* 프리픽스 전체를 대상으로 하는 Export/Import(백업/이관) 도구.
/// DUMP/RESTORE로 타입(Bitmap/Hash/Set/ZSET/String) 불문 Redis 자체 직렬화 포맷을 그대로
/// 재사용한다 — 엔티티별 커스텀 직렬화 코드가 필요 없다.
/// </summary>
public sealed class RedisBackupService(IConnectionMultiplexer multiplexer)
{
	private const Int32 ScanPageSize = 500;
	private const Int32 ForeignKeySampleCount = 5;
	private static readonly TimeSpan ProbeTtl = TimeSpan.FromMinutes(1);

	/// <summary>
	/// 임시 파일에 다 쓴 뒤 최종 이름으로 바꾼다. 도중에 실패하거나 프로세스가 죽어도 잘린
	/// 파일이 정상 백업처럼 남지 않고, 같은 이름의 기존 파일도 손상되지 않는다.
	/// </summary>
	public async Task<Int32> ExportToFileAsync(string path, CancellationToken cancellationToken = default)
	{
		string tempPath = $"{path}{RedisBackupFileCatalog.TempSuffix}";
		try
		{
			Int32 count;
			await using (FileStream stream = File.Create(tempPath))
			{
				count = await ExportAsync(stream, cancellationToken);
				stream.Flush(flushToDisk: true);
			}
			File.Move(tempPath, path, overwrite: true);
			return count;
		}
		catch
		{
			File.Delete(tempPath);
			throw;
		}
	}

	public async Task<Int32> ExportAsync(Stream output, CancellationToken cancellationToken = default)
	{
		IDatabase db = multiplexer.GetDatabase();
		await using StreamWriter writer = new(
			output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true);
		Int32 count = 0;

		await foreach (RedisKey key in EnumerateKeysAsync(cancellationToken))
		{
			byte[]? dump = await db.KeyDumpAsync(key);
			if (dump is null)
			{
				// SCAN과 DUMP 사이 레이스로 그새 삭제된 키 — 건너뛴다.
				continue;
			}

			TimeSpan? ttl = await db.KeyTimeToLiveAsync(key);
			BackupEntry entry = new(key.ToString(), (Int64)(ttl?.TotalMilliseconds ?? 0), dump);
			await writer.WriteLineAsync(JsonSerializer.Serialize(entry).AsMemory(), cancellationToken);
			++count;
		}

		await writer.FlushAsync(cancellationToken);
		return count;
	}

	/// <summary>
	/// 기본은 파일에 있는 키만 REPLACE(그 외 기존 키는 유지). purge=true면 파일에 없는 기존
	/// IdKeeper/* 키도 삭제한다. 파일 전체를 먼저 검증하고 삭제는 복원이 끝난 뒤에 하므로,
	/// 손상된 파일이나 도중 실패로 기존 데이터가 비워지지 않는다.
	///
	/// 노드 Id 할당 데이터({AllocatedId})는 예외다. 대상에 할당이 하나라도 있으면 purge 여부와
	/// 무관하게 현재 상태를 유지한다. 과거 비트맵으로 되돌리면 사용 중인 노드 Id가 빈 것으로
	/// 보여 다른 프로세스에 재할당되고 Snowflake Id가 중복된다. 할당이 전혀 없는 Redis(재해
	/// 복구, 새 환경)에만 파일의 할당 데이터를 복원한다.
	///
	/// 내보내기는 IdKeeper/* 키만 담으므로, 그 외의 키가 있는 파일은 기본으로 거부한다. 그대로
	/// 복원하면 같은 Redis를 함께 쓰는 다른 서비스의 데이터를 덮어쓸 수 있다.
	/// </summary>
	/// <param name="input">두 번 읽으므로 Seek 가능한 스트림이어야 한다.</param>
	/// <param name="purge">파일에 없는 기존 키를 삭제할지 여부.</param>
	/// <param name="backupBeforeWriteAsync">
	/// 검증을 통과한 뒤 첫 쓰기 직전에 호출된다(기존 키가 있을 때만). 예외를 던지면 아무것도
	/// 바꾸지 않고 중단한다. 백업 없이 진행하려면 null을 명시한다.
	/// </param>
	/// <param name="foreignKeyHandling">IdKeeper/로 시작하지 않는 키의 처리 방법.</param>
	/// <param name="cancellationToken">취소 토큰.</param>
	/// <exception cref="RedisForeignKeyException">외부 키가 있어 쓰기 전에 중단했다.</exception>
	public async Task<RedisImportResult> ImportAsync(
		Stream input, bool purge, Func<CancellationToken, Task>? backupBeforeWriteAsync,
		RedisForeignKeyHandling foreignKeyHandling = RedisForeignKeyHandling.Reject,
		CancellationToken cancellationToken = default)
	{
		if (!input.CanSeek)
		{
			throw new ArgumentException("검증과 복원을 위해 두 번 읽을 수 있는 스트림이 필요합니다.", nameof(input));
		}

		Int64 startPosition = input.Position;
		(HashSet<string> fileKeys, List<BackupEntry> allocationEntries) =
			await ValidateAsync(input, foreignKeyHandling, cancellationToken);

		List<RedisKey> existingKeys = [];
		await foreach (RedisKey key in EnumerateKeysAsync(cancellationToken))
		{
			existingKeys.Add(key);
		}

		if (existingKeys.Count > 0 && backupBeforeWriteAsync is not null)
		{
			await backupBeforeWriteAsync(cancellationToken);
		}

		IDatabase db = multiplexer.GetDatabase();
		Int32 importedCount = 0;
		Int32 skippedForeignCount = 0;

		// 확인과 복원 사이에 새 할당이 끼어들 틈을 줄이려고 할당 데이터를 가장 먼저,
		// 그중에서도 할당 여부를 결정하는 비트맵부터 복원한다.
		bool keepCurrentAllocations = await db.StringBitCountAsync(RedisKeyNames.AllocatedId.Bitmap) > 0;
		if (!keepCurrentAllocations)
		{
			foreach (BackupEntry entry in allocationEntries
				.OrderByDescending(e => e.Key == RedisKeyNames.AllocatedId.Bitmap))
			{
				await RestoreAsync(db, entry.Key, entry.TtlMs, entry.Payload);
				++importedCount;
			}
		}

		input.Position = startPosition;
		await foreach ((Int32 _, BackupEntry entry) in ReadEntriesAsync(input, cancellationToken))
		{
			if (foreignKeyHandling != RedisForeignKeyHandling.Import && IsForeignKey(entry.Key))
			{
				++skippedForeignCount;
			}
			else if (!IsAllocationKey(entry.Key))
			{
				await RestoreAsync(db, entry.Key, entry.TtlMs, entry.Payload);
				++importedCount;
			}
		}

		Int32 deletedCount = 0;
		if (purge)
		{
			foreach (RedisKey key in existingKeys)
			{
				string name = key.ToString();
				if (!fileKeys.Contains(name) && !IsAllocationKey(name) && await db.KeyDeleteAsync(key))
				{
					++deletedCount;
				}
			}
		}

		return new RedisImportResult(
			importedCount, deletedCount,
			RestoredAllocationCount: keepCurrentAllocations ? 0 : allocationEntries.Count,
			SkippedAllocationCount: keepCurrentAllocations ? allocationEntries.Count : 0,
			SkippedForeignCount: skippedForeignCount);
	}

	private static bool IsForeignKey(string key) =>
		!key.StartsWith(RedisKeyNames.KeyPrefix, StringComparison.Ordinal);

	private static bool IsAllocationKey(string key) =>
		key.StartsWith(RedisKeyNames.AllocatedId.EntryPrefix, StringComparison.Ordinal);

	/// <summary>
	/// 기존 키를 건드리지 않고 파일 전체가 이 Redis에 복원 가능한지 확인한다. DUMP 페이로드는
	/// 체크섬과 RDB 버전을 Redis만 판정할 수 있어, 임시 키에 실제로 RESTORE해 본다.
	/// </summary>
	private async Task<(HashSet<string> Keys, List<BackupEntry> AllocationEntries)> ValidateAsync(
		Stream input, RedisForeignKeyHandling foreignKeyHandling, CancellationToken cancellationToken)
	{
		IDatabase db = multiplexer.GetDatabase();
		string probeKey = RedisKeyNames.RedisBackupProbe.Import(Guid.NewGuid());
		HashSet<string> keys = new(StringComparer.Ordinal);
		HashSet<string> foreignKeys = new(StringComparer.Ordinal);
		List<BackupEntry> allocationEntries = [];

		try
		{
			await foreach ((Int32 lineNumber, BackupEntry entry)
				in ReadEntriesAsync(input, cancellationToken))
			{
				bool isForeignKey = IsForeignKey(entry.Key);
				if (isForeignKey)
				{
					foreignKeys.Add(entry.Key);
					if (foreignKeyHandling != RedisForeignKeyHandling.Import)
					{
						continue;
					}
				}

				try
				{
					await RestoreAsync(db, probeKey, (Int64)ProbeTtl.TotalMilliseconds, entry.Payload);
				}
				catch (RedisServerException ex)
				{
					throw new InvalidDataException(
						$"{lineNumber}번째 줄의 키({entry.Key})를 이 Redis에 복원할 수 없습니다: {ex.Message}", ex);
				}

				if (!isForeignKey)
				{
					keys.Add(entry.Key);
				}
				if (IsAllocationKey(entry.Key))
				{
					allocationEntries.Add(entry);
				}
			}
		}
		finally
		{
			await db.KeyDeleteAsync(probeKey);
		}

		if (keys.Count == 0)
		{
			// 외부 키만 있는 파일을 purge로 가져오면 IdKeeper 데이터가 전부 지워지므로 항상 거부한다.
			throw new InvalidDataException(
				$"백업 파일에 {RedisKeyNames.KeyPrefix}로 시작하는 키가 하나도 없습니다.");
		}

		if (foreignKeys.Count > 0 && foreignKeyHandling == RedisForeignKeyHandling.Reject)
		{
			bool[] exists = await Task.WhenAll(foreignKeys.Select(key => db.KeyExistsAsync(key)));
			throw new RedisForeignKeyException(
				foreignKeys.Count, exists.Count(e => e), [.. foreignKeys.Take(ForeignKeySampleCount)]);
		}
		return (keys, allocationEntries);
	}

	private static async IAsyncEnumerable<(Int32 LineNumber, BackupEntry Entry)> ReadEntriesAsync(
		Stream input, [EnumeratorCancellation] CancellationToken cancellationToken)
	{
		using StreamReader reader = new(input, Encoding.UTF8, leaveOpen: true);
		Int32 lineNumber = 0;
		string? line;
		while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
		{
			++lineNumber;
			if (string.IsNullOrWhiteSpace(line))
			{
				continue;
			}

			BackupEntry? entry;
			try
			{
				entry = JsonSerializer.Deserialize<BackupEntry>(line);
			}
			catch (JsonException ex)
			{
				throw new InvalidDataException(
					$"백업 파일이 손상되었습니다({lineNumber}번째 줄을 읽을 수 없음).", ex);
			}

			if (entry is null || string.IsNullOrEmpty(entry.Key) || entry.Payload is null || entry.TtlMs < 0)
			{
				throw new InvalidDataException(
					$"백업 파일이 손상되었습니다({lineNumber}번째 줄의 형식이 올바르지 않음).");
			}
			yield return (lineNumber, entry);
		}
	}

	private static Task RestoreAsync(IDatabase db, string key, Int64 ttlMs, byte[] payload) =>
		// StackExchange.Redis의 KeyRestoreAsync는 REPLACE 옵션을 지원하지 않아
		// RESTORE를 직접 실행한다(ttl=0은 "만료 없음"으로 원본 TTL 부재 상태를 그대로 복원).
		db.ExecuteAsync("RESTORE", (RedisKey)key, ttlMs, payload, "REPLACE");

	public async Task<Int32> CountKeysAsync(CancellationToken cancellationToken = default)
	{
		Int32 count = 0;
		await foreach (RedisKey _ in EnumerateKeysAsync(cancellationToken))
		{
			++count;
		}
		return count;
	}

	/// <summary>
	/// 새 Redis로 실제 마이그레이션을 실행하기 전, 접속 가능한지만 확인한다(PING).
	/// </summary>
	public static async Task<(bool Success, string? Error)> TestConnectionAsync(
		string destinationConnectionString, CancellationToken cancellationToken = default)
	{
		try
		{
			await using ConnectionMultiplexer destination =
				await ConnectionMultiplexer.ConnectAsync(destinationConnectionString);
			await destination.GetDatabase().PingAsync();
			return (true, null);
		}
		catch (Exception ex)
		{
			return (false, ex.Message);
		}
	}

	/// <summary>
	/// 현재 연결된 Redis의 "IdKeeper/*" 전체를 다른 Redis로 이관한다. DUMP/RESTORE(RDB
	/// 직렬화)는 서로 다른 Redis 버전 간 호환되지 않을 수 있어(예: Redis 7.4가 도입한
	/// RDB 버전 12는 7.0 이하가 거부) 타입별 네이티브 커맨드(GET/HGETALL/SMEMBERS/
	/// ZRANGE/LRANGE → SET/HSET/SADD/ZADD/RPUSH)로 값을 그대로 읽고 쓴다.
	///
	/// purge가 아니면 이름이 같은 키는 병합한다. 문자열은 덮어쓰고, 해시는 같은 필드만 덮어쓰며,
	/// 집합·정렬 집합·목록은 대상에 없는 항목을 추가한다.
	///
	/// 대상에 노드 Id 할당이 있으면 purge나 force 없이는 거부한다. force는 두 할당 상태를 합친다.
	/// 대상에만 있는 할당은 유지하고, 양쪽에서 쓰는 번호는 원본의 할당으로 바꾼다.
	/// </summary>
	/// <exception cref="RedisMigrationConflictException">대상에 할당이 있어 쓰기 전에 중단했다.</exception>
	public async Task<Int32> MigrateAsync(
		string destinationConnectionString, bool purgeBeforeMigrate, bool force = false,
		CancellationToken cancellationToken = default)
	{
		await using ConnectionMultiplexer destination =
			await ConnectionMultiplexer.ConnectAsync(destinationConnectionString);
		IDatabase destinationDb = destination.GetDatabase();

		if (await IsSameRedisAsync(destinationDb))
		{
			throw new InvalidOperationException(
				"대상이 현재 사용 중인 Redis와 같습니다. 데이터를 보호하기 위해 중단했습니다.");
		}

		IDatabase sourceDb = multiplexer.GetDatabase();
		if (!purgeBeforeMigrate)
		{
			HashSet<Int32> destinationIds = await GetAllocatedIdsAsync(destinationDb);
			if (destinationIds.Count > 0)
			{
				HashSet<Int32> overlap = await GetAllocatedIdsAsync(sourceDb);
				overlap.IntersectWith(destinationIds);
				if (!force)
				{
					throw new RedisMigrationConflictException(destinationIds.Count, overlap.Count);
				}

				// 원본에서 만료를 무시하는 Id는 원본 인덱스에 없어 병합해도 덮어써지지 않는다.
				// 대상의 옛 만료 시각이 남으면 사용 중인 Id가 회수되므로 먼저 지운다.
				await destinationDb.SortedSetRemoveAsync(
					RedisKeyNames.AllocatedId.ExpiryIndex, [.. overlap.Select(id => (RedisValue)id)]);
			}
		}
		else
		{
			foreach (EndPoint endpoint in destination.GetEndPoints())
			{
				IServer destinationServer = destination.GetServer(endpoint);
				if (destinationServer.IsReplica)
				{
					continue;
				}

				await foreach (RedisKey key in destinationServer
					.KeysAsync(pattern: RedisKeyNames.AllKeysPattern, pageSize: ScanPageSize)
					.WithCancellation(cancellationToken))
				{
					await destinationDb.KeyDeleteAsync(key);
				}
			}
		}

		Int32 count = 0;

		await foreach (RedisKey key in EnumerateKeysAsync(cancellationToken))
		{
			RedisType type = await sourceDb.KeyTypeAsync(key);
			TimeSpan? ttl = await sourceDb.KeyTimeToLiveAsync(key);

			switch (type)
			{
				case RedisType.String when key == RedisKeyNames.AllocatedId.Bitmap:
					// 덮어쓰면 대상에만 있는 할당이 빈 것으로 보이므로 비트를 더하기만 한다.
					HashSet<Int32> sourceIds = await GetAllocatedIdsAsync(sourceDb);
					await Task.WhenAll(
						sourceIds.Select(id => destinationDb.StringSetBitAsync(key, id, true)));
					break;

				case RedisType.String:
					RedisValue str = await sourceDb.StringGetAsync(key);
					await destinationDb.StringSetAsync(key, str);
					break;

				case RedisType.Hash:
					HashEntry[] hash = await sourceDb.HashGetAllAsync(key);
					if (hash.Length > 0)
					{
						await destinationDb.HashSetAsync(key, hash);
					}
					break;

				case RedisType.Set:
					RedisValue[] set = await sourceDb.SetMembersAsync(key);
					if (set.Length > 0)
					{
						await destinationDb.SetAddAsync(key, set);
					}
					break;

				case RedisType.SortedSet:
					SortedSetEntry[] zset = await sourceDb.SortedSetRangeByScoreWithScoresAsync(key);
					if (zset.Length > 0)
					{
						await destinationDb.SortedSetAddAsync(key, zset);
					}
					break;

				case RedisType.List:
					// 대상에 이미 있는 항목은 다시 추가하지 않는다. Data Protection 키 목록에 같은 키가 두 번
					// 들어가면 대상의 Web이 쿠키와 웹훅을 전혀 복호화하지 못한다.
					HashSet<RedisValue> existing = [.. await destinationDb.ListRangeAsync(key, 0, -1)];
					RedisValue[] list =
						[.. (await sourceDb.ListRangeAsync(key, 0, -1))
							.Where(item => !existing.Contains(item))];
					if (list.Length > 0)
					{
						await destinationDb.ListRightPushAsync(key, list);
					}
					break;

				default:
					// SCAN과 조회 사이 레이스로 그새 삭제된 키 — 건너뛴다.
					continue;
			}

			if (ttl.HasValue)
			{
				await destinationDb.KeyExpireAsync(key, ttl.Value);
			}

			++count;
		}

		return count;
	}

	private static async Task<HashSet<Int32>> GetAllocatedIdsAsync(IDatabase db)
	{
		byte[] bitmap = (byte[]?)await db.StringGetAsync(RedisKeyNames.AllocatedId.Bitmap) ?? [];
		// Redis 비트맵은 각 바이트의 최상위 비트가 가장 작은 번호다.
		return [.. Enumerable.Range(0, bitmap.Length * 8)
			.Where(id => (bitmap[id / 8] & (0x80 >> (id % 8))) != 0)];
	}

	/// <summary>
	/// 원본에 쓴 임의의 키가 대상에서 보이면 같은 Redis다. 주소 비교는 DNS 별칭이나 클러스터의
	/// 다른 노드 주소를 구분하지 못해 쓰지 않는다.
	/// </summary>
	private async Task<bool> IsSameRedisAsync(IDatabase destinationDb)
	{
		IDatabase sourceDb = multiplexer.GetDatabase();
		string probeKey = RedisKeyNames.RedisBackupProbe.Migration(Guid.NewGuid());
		await sourceDb.StringSetAsync(probeKey, "1", ProbeTtl);
		try
		{
			return await destinationDb.KeyExistsAsync(probeKey);
		}
		finally
		{
			await sourceDb.KeyDeleteAsync(probeKey);
		}
	}

	/// <summary>
	/// 각 마스터 노드마다 개별적으로 SCAN한다 — 단일 인스턴스에서는 노드가 1개뿐이라
	/// 자연히 동일하게 동작하고, 향후 Redis Cluster로 확장해도 코드 변경 없이 재사용된다.
	/// </summary>
	private async IAsyncEnumerable<RedisKey> EnumerateKeysAsync(
		[EnumeratorCancellation] CancellationToken cancellationToken)
	{
		foreach (EndPoint endpoint in multiplexer.GetEndPoints())
		{
			IServer server = multiplexer.GetServer(endpoint);
			if (server.IsReplica)
			{
				continue;
			}

			await foreach (RedisKey key in server
				.KeysAsync(pattern: RedisKeyNames.AllKeysPattern, pageSize: ScanPageSize)
				.WithCancellation(cancellationToken))
			{
				yield return key;
			}
		}
	}

	// byte[]는 System.Text.Json이 base64 문자열로 직렬화하므로 파일 형식은 그대로다.
	private sealed record BackupEntry(string Key, Int64 TtlMs, byte[] Payload);
}
