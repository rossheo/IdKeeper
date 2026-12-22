using IdKeeper.ApiService.Settings;
using IdKeeper.Database.Redis;
using IdKeeper.Database.Redis.Models;
using IdKeeper.Database.Redis.Repositories;
using IdKeeper.Database.Redis.Startup;
using StackExchange.Redis;
using System.Net;
using System.Net.Sockets;

namespace IdKeeper.ApiService.Caching;

public sealed class CidrCacheRefreshService(
	CidrCache cidrCache,
	IConnectionMultiplexer multiplexer,
	XApiAllowedCidrRepository cidrRepository,
	XApiAllowedHostnameRepository hostnameRepository,
	IdKeeperSetting setting,
	ILogger<CidrCacheRefreshService> logger) : BackgroundService
{
	// 호스트명 DNS 재해석 실패 시(일시적 NXDOMAIN/타임아웃) 접근을 바로 막지 않고
	// 마지막으로 성공한 해석 결과를 유지하기 위한 상태. _refreshLock 안에서만 접근한다.
	private readonly Dictionary<string, IPNetwork[]> _lastKnownGoodByHostname =
		new(StringComparer.OrdinalIgnoreCase);

	// 변경 알림과 주기 갱신이 겹치면, 느린 DNS를 기다리던 옛 목록이 나중에 끝나면서 방금
	// 바뀐 목록을 덮어쓸 수 있어 한 번에 하나씩만 갱신한다.
	private readonly SemaphoreSlim _refreshLock = new(1, 1);

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		await RefreshAsync(stoppingToken);

		ISubscriber subscriber = multiplexer.GetSubscriber();
		ChannelMessageQueue queue = await RedisStartupRetry.ExecuteAsync(
			() => subscriber.SubscribeAsync(RedisChannel.Literal(RedisKeyNames.PubSub.CidrChanged)),
			logger, "Subscribe CIDR change channel", stoppingToken);
		queue.OnMessage(async _ =>
		{
			try
			{
				logger.LogInformation("CIDR change notification received. Refreshing cache.");
				await RefreshAsync(stoppingToken);
			}
			catch (Exception ex)
			{
				logger.LogError(ex, "Failed to handle CIDR change notification.");
			}
		});

		// DDNS 호스트명의 IP는 Pub/Sub 알림 없이도 바뀔 수 있으므로 주기적으로 재해석한다.
		using PeriodicTimer timer = new(setting.HostnameResolveInterval);
		while (await timer.WaitForNextTickAsync(stoppingToken))
		{
			logger.LogInformation("Periodic hostname re-resolution interval elapsed. Refreshing cache.");
			await RefreshAsync(stoppingToken);
		}
	}

	public override void Dispose()
	{
		_refreshLock.Dispose();
		base.Dispose();
	}

	private async Task RefreshAsync(CancellationToken ct)
	{
		await _refreshLock.WaitAsync(ct);
		try
		{
			List<XApiAllowedCidr> cidrEntries = await cidrRepository.GetAllAsync(ct);
			List<XApiAllowedHostname> hostnameEntries = await hostnameRepository.GetAllAsync(ct);

			List<IPNetwork> networks = [.. cidrEntries
				.Where(c => IPNetwork.TryParse(c.Cidr, out _))
				.Select(c => IPNetwork.Parse(c.Cidr))];

			Int32 unresolvedCount = 0;
			foreach (XApiAllowedHostname hostnameEntry in hostnameEntries)
			{
				IPNetwork[] resolved = await ResolveHostnameAsync(hostnameEntry.Hostname, ct);
				if (resolved.Length == 0)
				{
					++unresolvedCount;
				}
				networks.AddRange(resolved);
			}

			cidrCache.Update(new CidrSnapshot(
				[.. networks],
				IsRestricted: cidrEntries.Count + hostnameEntries.Count > 0,
				HasUnresolvedHostname: unresolvedCount > 0));
			logger.LogInformation(
				"CIDR cache refreshed. Cidr: {CidrCount}, Hostname: {HostnameCount}," +
				" Unresolved: {UnresolvedCount}, TotalNetworks: {Total}",
				cidrEntries.Count, hostnameEntries.Count, unresolvedCount, networks.Count);
		}
		catch (Exception ex) when (!ct.IsCancellationRequested)
		{
			logger.LogError(ex, "Failed to refresh CIDR cache.");
		}
		finally
		{
			_refreshLock.Release();
		}
	}

	private async Task<IPNetwork[]> ResolveHostnameAsync(string hostname, CancellationToken ct)
	{
		try
		{
			IPAddress[] addresses = await Dns.GetHostAddressesAsync(hostname, ct);
			if (addresses.Length == 0)
			{
				logger.LogWarning(
					"DDNS hostname {Hostname} resolved to zero addresses. Using last known IP if any.",
					hostname);
				return _lastKnownGoodByHostname.GetValueOrDefault(hostname, []);
			}

			IPNetwork[] resolved = [.. addresses.Select(ip => new IPNetwork(
				ip, ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128))];

			_lastKnownGoodByHostname[hostname] = resolved;
			return resolved;
		}
		catch (Exception ex) when (!ct.IsCancellationRequested)
		{
			// 일시적 DNS 장애로 정상 트래픽이 갑자기 막히지 않도록, 실패 시 마지막으로
			// 성공한 해석 결과를 그대로 유지한다. 이전 결과도 없으면(재시작 직후 등) 빈 배열을
			// 돌려주며, 이 경우 제한은 유지되고 XApiKeyFilter가 503으로 응답한다.
			logger.LogWarning(ex,
				"Failed to resolve DDNS hostname {Hostname}. Using last known IP if any.",
				hostname);
			return _lastKnownGoodByHostname.GetValueOrDefault(hostname, []);
		}
	}
}
