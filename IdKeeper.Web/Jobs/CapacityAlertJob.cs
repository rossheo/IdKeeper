using IdKeeper.Common.Constants;
using IdKeeper.Database.Redis.Repositories;
using IdKeeper.Web.Notifications;
using TickerQ.Utilities.Base;

namespace IdKeeper.Web.Jobs;

/// <summary>매시 정각에 Node ID 잔여율을 확인해 20% 미만이면 Discord 웹훅을 설정한 모든 사용자에게 알린다.</summary>
public class CapacityAlertJob(
	ILogger<CapacityAlertJob> logger,
	AllocatedIdRepository allocatedIdRepository,
	SnowflakeLayoutHolder snowflakeLayoutHolder,
	DiscordWebhookSender discordWebhookSender)
{
	public static class FunctionNames
	{
		public const string CapacityAlert = "CapacityAlert";
	}

	private const double RemainingPercentThreshold = 20.0;

	[TickerFunction(functionName: FunctionNames.CapacityAlert,
		cronExpression: "0 0 * * * *")]
	public async Task CapacityAlert(
		TickerFunctionContext _, CancellationToken cancellationToken)
	{
		try
		{
			Int32 total = snowflakeLayoutHolder.Current.MaxNodeIdInclusive + 1;
			Int64 used = await allocatedIdRepository.CountOfAllocatedAsync(cancellationToken);
			double remainingPercent = total == 0 ? 0 : (1.0 - (double)used / total) * 100.0;

			if (remainingPercent >= RemainingPercentThreshold)
			{
				return;
			}

			string message = $"⚠️ IdKeeper Node ID 여유가 {remainingPercent:F1}%로 낮습니다. " +
				$"(사용 {used:N0} / 전체 {total:N0})";

			Int32 sentCount = await discordWebhookSender.BroadcastAsync(
				FunctionNames.CapacityAlert, message, cancellationToken);
			logger.LogInformation(
				"{FunctionName} sent a low-capacity alert to {Count} webhook(s)." +
				" RemainingPercent={RemainingPercent:F1}",
				FunctionNames.CapacityAlert, sentCount, remainingPercent);
		}
		catch (Exception ex)
		{
			logger.LogError(ex, "Error during {FunctionName}: {Message}",
				FunctionNames.CapacityAlert, ex.Message);
		}
	}
}
