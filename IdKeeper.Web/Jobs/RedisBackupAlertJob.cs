using IdKeeper.Database.Redis.Backup;
using IdKeeper.Web.Notifications;
using IdKeeper.Web.Settings;
using TickerQ.Utilities.Base;

namespace IdKeeper.Web.Jobs;

/// <summary>
/// 매시 정각에 예약 백업이 밀려 있는지 확인해 Discord 웹훅을 설정한 모든 사용자에게 알린다.
/// 백업이 다시 성공할 때까지 매시간 반복한다. 백업 작업이 끝나지 않고 멈춘 경우에도 알릴 수 있도록
/// RedisBackupJob과 분리한다.
/// </summary>
public class RedisBackupAlertJob(
	ILogger<RedisBackupAlertJob> logger,
	RedisBackupMonitor monitor,
	RedisBackupSetting setting,
	DiscordWebhookSender discordWebhookSender)
{
	public static class FunctionNames
	{
		public const string RedisBackupAlert = "RedisBackupAlert";
	}

	// Discord 메시지 한도(2,000자)를 넘지 않도록 오류 내용을 자른다.
	private const Int32 MaxErrorLength = 500;

	[TickerFunction(functionName: FunctionNames.RedisBackupAlert,
		cronExpression: "0 0 * * * *")]
	public async Task RedisBackupAlert(
		TickerFunctionContext _, CancellationToken cancellationToken)
	{
		try
		{
			if (monitor.GetOverdue(DateTime.UtcNow) is not { } overdue)
			{
				return;
			}

			Int32 sentCount = await discordWebhookSender.BroadcastAsync(
				FunctionNames.RedisBackupAlert, BuildMessage(overdue), cancellationToken);
			logger.LogWarning(
				"{FunctionName}: scheduled backup has been overdue since {DueSinceUtc:u}." +
				" Sent an alert to {Count} webhook(s).",
				FunctionNames.RedisBackupAlert, overdue.DueSinceUtc, sentCount);
		}
		catch (Exception ex)
		{
			logger.LogError(ex, "Error during {FunctionName}: {Message}",
				FunctionNames.RedisBackupAlert, ex.Message);
		}
	}

	private string BuildMessage(RedisBackupMonitor.OverdueBackup overdue)
	{
		string error = overdue.LastError ?? "기록된 오류 없음 (백업 작업이 끝나지 않고 멈췄을 수 있음)";
		if (error.Length > MaxErrorLength)
		{
			error = error[..MaxErrorLength] + "…";
		}

		return $"⚠️ IdKeeper Redis 예약 백업이 {overdue.DueSinceUtc:yyyy-MM-dd HH:mm} UTC부터 실패하고 있습니다.\n" +
			$"마지막 백업: {GetLastBackupText()}\n" +
			$"오류: {error}\n" +
			"5분마다 다시 시도합니다. 디스크 여유 공간과 백업 폴더 권한을 확인하세요.";
	}

	private string GetLastBackupText()
	{
		try
		{
			IReadOnlyList<FileInfo> files =
				RedisBackupFileCatalog.ListSortedDescending(setting.RedisBackupDirectory);
			if (files.Count == 0)
			{
				return "없음";
			}

			return RedisBackupFileCatalog.TryParseTimestampUtc(files[0].Name, out DateTime utc)
				? $"{utc:yyyy-MM-dd HH:mm} UTC"
				: files[0].Name;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			// 폴더를 읽지 못하는 것이 백업 실패의 원인일 수 있으므로, 알림 자체는 보낸다.
			return "확인할 수 없음";
		}
	}
}
