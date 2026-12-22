using IdKeeper.Database.Redis.Backup;
using IdKeeper.Database.Redis.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

if (args.Length == 0)
{
	PrintUsage();
	return 1;
}

string command = args[0];
Dictionary<string, string> options = ParseOptions(args.Skip(1));

HostApplicationBuilder builder = Host.CreateApplicationBuilder();
builder.AddIdKeeperRedis();

using IHost host = builder.Build();
RedisBackupService backupService = host.Services.GetRequiredService<RedisBackupService>();

return command switch
{
	"export" => await RunExportAsync(backupService, options),
	"import" => await RunImportAsync(backupService, options),
	_ => PrintUsageAndFail(),
};

static async Task<Int32> RunExportAsync(RedisBackupService service, Dictionary<string, string> options)
{
	if (!options.TryGetValue("output", out string? path))
	{
		Console.Error.WriteLine("--output <file> is required.");
		return 1;
	}

	Int32 count = await service.ExportToFileAsync(path);
	Console.WriteLine($"Exported {count} keys to {path}");
	return 0;
}

static async Task<Int32> RunImportAsync(RedisBackupService service, Dictionary<string, string> options)
{
	if (!options.TryGetValue("input", out string? path))
	{
		Console.Error.WriteLine("--input <file> is required.");
		return 1;
	}

	RedisForeignKeyHandling handling = RedisForeignKeyHandling.Reject;
	if (options.TryGetValue("foreign-keys", out string? foreignKeys))
	{
		switch (foreignKeys)
		{
			case "skip":
				handling = RedisForeignKeyHandling.Skip;
				break;
			case "import":
				handling = RedisForeignKeyHandling.Import;
				break;
			default:
				Console.Error.WriteLine("--foreign-keys must be 'skip' or 'import'.");
				return 1;
		}
	}

	bool purge = options.ContainsKey("purge");
	string backupPath = $"{path}.pre-import-{DateTime.UtcNow:yyyyMMdd-HHmmss}.ndjson";

	async Task BackupAsync(CancellationToken cancellationToken)
	{
		Int32 backupCount = await service.ExportToFileAsync(backupPath, cancellationToken);
		Console.WriteLine($"Backed up {backupCount} existing keys to {backupPath}");
	}

	await using FileStream stream = File.OpenRead(path);
	Func<CancellationToken, Task>? backup = options.ContainsKey("no-backup") ? null : BackupAsync;
	RedisImportResult result;
	try
	{
		result = await service.ImportAsync(stream, purge, backup, handling);
	}
	catch (RedisForeignKeyException ex)
	{
		RedisForeignKeyHandling? selected = SelectForeignKeyHandling(ex);
		if (selected is null)
		{
			Console.Error.WriteLine("Import cancelled: nothing was changed");
			return 1;
		}
		stream.Position = 0;
		result = await service.ImportAsync(stream, purge, backup, selected.Value);
	}

	Console.WriteLine($"Imported {result.ImportedCount} keys from {path}");
	if (purge)
	{
		Console.WriteLine($"Deleted {result.DeletedCount} existing keys that are not in the file");
	}
	if (result.SkippedAllocationCount > 0)
	{
		Console.WriteLine(
			$"Skipped {result.SkippedAllocationCount} node id allocation keys: " +
			"the target already has allocations");
	}
	if (result.SkippedForeignCount > 0)
	{
		Console.WriteLine($"Skipped {result.SkippedForeignCount} keys that are not under IdKeeper/");
	}
	if (result.RestoredAllocationCount > 0)
	{
		Console.WriteLine(
			"Restored node id allocations: restart all running clients to avoid duplicate ids");
	}
	return 0;
}

static RedisForeignKeyHandling? SelectForeignKeyHandling(RedisForeignKeyException conflict)
{
	Console.Error.WriteLine(
		$"The file has {conflict.ForeignKeyCount} keys that are not under IdKeeper/ " +
		$"(e.g. {string.Join(", ", conflict.SampleKeys)}).");
	Console.Error.WriteLine(
		$"Importing them overwrites {conflict.OverwriteCount} existing keys that are not backed up.");

	// 스크립트에서 실행하면 물어볼 수 없으므로 옵션으로 명시하게 한다.
	if (Console.IsInputRedirected)
	{
		Console.Error.WriteLine("Rerun with --foreign-keys skip or --foreign-keys import.");
		return null;
	}

	Console.Error.Write("[s] import IdKeeper/ keys only, [f] force import all, [Enter] cancel: ");
	return Console.ReadLine()?.Trim().ToLowerInvariant() switch
	{
		"s" => RedisForeignKeyHandling.Skip,
		"f" => RedisForeignKeyHandling.Import,
		_ => null,
	};
}

static Dictionary<string, string> ParseOptions(IEnumerable<string> args)
{
	Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
	string[] arr = [.. args];
	for (Int32 i = 0; i < arr.Length; ++i)
	{
		if (!arr[i].StartsWith("--", StringComparison.Ordinal))
		{
			continue;
		}

		string key = arr[i][2..];
		if (i + 1 < arr.Length && !arr[i + 1].StartsWith("--", StringComparison.Ordinal))
		{
			result[key] = arr[++i];
		}
		else
		{
			result[key] = "true";
		}
	}
	return result;
}

static Int32 PrintUsageAndFail()
{
	PrintUsage();
	return 1;
}

static void PrintUsage()
{
	Console.WriteLine("""
		IdKeeper.RedisBackupTool

		Redis 연결 문자열은 ConnectionStrings__redis 환경변수로 전달한다
		(형식: host:port,password=xxx — Aspire StackExchange.Redis 클라이언트 규칙).

		Usage:
		  export --output <file>
		  import --input <file> [--purge] [--no-backup] [--foreign-keys skip|import]

		import는 파일 전체를 검증한 뒤, 기존 키가 있으면 <file>.pre-import-<시각>.ndjson으로
		먼저 백업하고 가져온다(--no-backup으로 생략).
		--purge는 파일에 없는 기존 키도 삭제한다.
		대상에 노드 Id 할당이 이미 있으면 할당 데이터는 항상 현재 상태를 유지한다.
		파일에 IdKeeper/로 시작하지 않는 키가 있으면 어떻게 할지 묻는다. --foreign-keys로 미리
		정할 수 있다(skip: IdKeeper/ 키만, import: 모두. 덮어쓰는 외부 키는 백업되지 않는다).
		""");
}
