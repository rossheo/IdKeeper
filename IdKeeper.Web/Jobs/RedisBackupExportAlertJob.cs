using IdKeeper.Database.Redis.Repositories;
using IdKeeper.Web.Notifications;
using TickerQ.Utilities.Base;

namespace IdKeeper.Web.Jobs;

/// <summary>
/// 관리자가 백업을 내려받은 지 오래됐으면 Discord 웹훅을 설정한 모든 사용자에게 알린다.
/// 급한 문제가 아니므로 다른 알림과 달리 주 1회(월요일 10시)만 보낸다.
/// </summary>
public class RedisBackupExportAlertJob(
	ILogger<RedisBackupExportAlertJob> logger,
	RedisBackupExportRepository exportRepository,
	DiscordWebhookSender discordWebhookSender)
{
	public static class FunctionNames
	{
		public const string RedisBackupExportAlert = "RedisBackupExportAlert";
	}

	public const Int32 OverdueMonths = 3;

	/// <summary>내려받은 적이 없는 경우(null)도 알림 대상이다.</summary>
	public static bool IsOverdue(DateTime? lastExportedUtc, DateTime utcNow) =>
		lastExportedUtc is null || lastExportedUtc.Value.AddMonths(OverdueMonths) <= utcNow;

	[TickerFunction(functionName: FunctionNames.RedisBackupExportAlert,
		cronExpression: "0 0 10 * * 1")]
	public async Task RedisBackupExportAlert(
		TickerFunctionContext _, CancellationToken cancellationToken)
	{
		try
		{
			DateTime? lastExportedUtc = await exportRepository.GetLastExportedAsync(cancellationToken);
			if (!IsOverdue(lastExportedUtc, DateTime.UtcNow))
			{
				return;
			}

			Int32 sentCount = await discordWebhookSender.BroadcastAsync(
				FunctionNames.RedisBackupExportAlert, BuildMessage(lastExportedUtc), cancellationToken);
			logger.LogInformation(
				"{FunctionName}: last exported backup is {LastExportedUtc:u}. Sent an alert to {Count} webhook(s).",
				FunctionNames.RedisBackupExportAlert, lastExportedUtc, sentCount);
		}
		catch (Exception ex)
		{
			logger.LogError(ex, "Error during {FunctionName}: {Message}",
				FunctionNames.RedisBackupExportAlert, ex.Message);
		}
	}

	private static string BuildMessage(DateTime? lastExportedUtc)
	{
		string header = lastExportedUtc is DateTime last
			? $"📦 IdKeeper Redis 백업을 내보낸 지 {OverdueMonths}개월이 지났습니다." +
				$" (마지막 내보내기: {last:yyyy-MM-dd HH:mm} UTC)"
			: "📦 IdKeeper Redis 백업을 내보낸 기록이 없습니다.";

		return header + "\n" +
			"예약 백업은 클러스터 안에만 저장됩니다. /redisbackup에서 [지금 내보내기]로 내려받아" +
			" 클러스터 밖의 안전한 곳에 보관하세요. 파일에는 API 키가 그대로 들어 있습니다.";
	}
}
