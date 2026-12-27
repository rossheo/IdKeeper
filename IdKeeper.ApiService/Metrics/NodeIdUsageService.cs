using IdKeeper.Database.Redis.Repositories;

namespace IdKeeper.ApiService.Metrics;

/// <summary>
/// 할당된 노드 Id 수를 1분마다 조회해 지표에 넘긴다. 지표를 내보내는 콜백은 동기라서
/// 그 안에서 Redis를 조회할 수 없다.
/// </summary>
public sealed class NodeIdUsageService(
	ILogger<NodeIdUsageService> logger,
	AllocatedIdRepository allocatedIdRepository,
	IdKeeperMetrics metrics) : BackgroundService
{
	private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		using PeriodicTimer timer = new(Interval);
		try
		{
			do
			{
				await UpdateAsync(stoppingToken);
			}
			while (await timer.WaitForNextTickAsync(stoppingToken));
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
		{
			// 정상 종료
		}
	}

	private async Task UpdateAsync(CancellationToken cancellationToken)
	{
		try
		{
			metrics.SetUsedNodeIds(await allocatedIdRepository.CountOfAllocatedAsync(cancellationToken));
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			metrics.SetUsedNodeIds(null);
			logger.LogWarning(ex, "Failed to count allocated node ids for metrics.");
		}
	}
}
