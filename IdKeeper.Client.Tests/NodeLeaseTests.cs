using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IdKeeper.Client.Tests;

/// <summary>
/// 만료 판단이 서버와 로컬의 시계 차이에 영향을 받지 않는지 실제 Alloc·Renew 응답 처리까지
/// 포함해 검증한다. 로컬 시각과 단조 시계를 따로 움직일 수 있는 시계를 쓴다.
/// </summary>
public sealed class NodeLeaseTests
{
	private static readonly DateTimeOffset ServerNow = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);
	private static readonly TimeSpan FirstLease = TimeSpan.FromMinutes(10);
	private static readonly TimeSpan RenewedLease = TimeSpan.FromMinutes(50);

	/// <summary>
	/// 로컬 시계가 앞서거나 뒤처져 있어도 받은 기간만큼만 유효해야 한다. 두 시각을 비교하던
	/// 방식에서는 9분 뒤처진 클라이언트가 만료 뒤에도 9분 더 발급했다.
	/// </summary>
	[Theory]
	[InlineData(-9)]
	[InlineData(0)]
	[InlineData(9)]
	public async Task ClockOffset_DoesNotChangeExpiry(Int32 offsetMinutes)
	{
		await using Harness harness = new(TimeSpan.FromMinutes(offsetMinutes));
		await harness.StartAndWaitForRenewAsync();

		harness.Clock.Advance(RenewedLease - TimeSpan.FromSeconds(1));
		Assert.True(harness.Sut.IsReady);

		harness.Clock.Advance(TimeSpan.FromSeconds(1));
		Assert.False(harness.Sut.IsReady);
		Assert.Throws<SnowflakeNotReadyException>(() => harness.Sut.NextId());
	}

	/// <summary>실행 중 로컬 시각이 뒤로 조정돼도 갱신과 만료가 늦어지지 않아야 한다.</summary>
	[Fact]
	public void WallClockSteppedBack_DoesNotExtendLease()
	{
		ManualClock clock = new(ServerNow);
		NodeLease lease = StartLease(clock);

		clock.StepWall(TimeSpan.FromHours(-3));
		clock.Advance(RenewedLease / 2);
		Assert.True(lease.IsRenewDue);
		Assert.False(lease.IsExpired);

		clock.Advance(RenewedLease / 2);
		Assert.True(lease.IsExpired);
	}

	/// <summary>
	/// 호스트가 절전·일시정지되면 Linux의 단조 시계는 멈춘다. 재개했을 때 서버는 이미 노드 Id를
	/// 회수했을 수 있으므로 로컬 시각으로 만료를 알아채야 한다.
	/// </summary>
	[Fact]
	public void MonotonicClockPaused_StillExpires()
	{
		ManualClock clock = new(ServerNow);
		NodeLease lease = StartLease(clock);

		clock.StepWall(RenewedLease);

		Assert.True(lease.IsExpired);
	}

	/// <summary>
	/// 응답이 늦게 와도 만료는 요청을 보낸 시점부터 재야 한다. 응답 시점부터 재면 지연된 만큼
	/// 서버보다 늦게 만료된다.
	/// </summary>
	[Fact]
	public async Task SlowResponse_CountsFromRequestTime()
	{
		TimeSpan responseDelay = TimeSpan.FromSeconds(30);
		await using Harness harness = new(TimeSpan.Zero) { RenewDelay = responseDelay };
		await harness.StartAndWaitForRenewAsync();

		harness.Clock.Advance(RenewedLease - responseDelay - TimeSpan.FromSeconds(1));
		Assert.True(harness.Sut.IsReady);

		harness.Clock.Advance(TimeSpan.FromSeconds(1));
		Assert.False(harness.Sut.IsReady);
	}

	/// <summary>기간을 보내지 않는 구버전 서버와는 ExpiredAtUtc로 계속 동작해야 한다.</summary>
	[Fact]
	public async Task OldServerWithoutDuration_FallsBackToExpiredAt()
	{
		await using Harness harness = new(TimeSpan.Zero) { SendsDuration = false };
		await harness.StartAndWaitForRenewAsync();

		harness.Clock.Advance(RenewedLease - TimeSpan.FromSeconds(1));
		Assert.True(harness.Sut.IsReady);

		harness.Clock.Advance(TimeSpan.FromSeconds(1));
		Assert.False(harness.Sut.IsReady);
	}

	/// <summary>
	/// 시계가 크게 앞선 채 기동하면 SnowflakeId의 타임스탬프가 미래가 되어 노드 Id의 다음
	/// 소유자와 겹칠 수 있다. 기간을 받더라도 기동을 막아야 한다.
	/// </summary>
	[Fact]
	public async Task ClockFarAheadAtStartup_StopsApplication()
	{
		await using Harness harness = new(FirstLease + TimeSpan.FromMinutes(1));

		await harness.Sut.StartAsync(CancellationToken.None);
		await harness.Lifetime.Stopped.WaitAsync(TimeSpan.FromSeconds(10));

		Assert.False(harness.Sut.IsReady);
	}

	private static NodeLease StartLease(ManualClock clock)
		=> NodeLease.Start(clock).WithDuration(RenewedLease, renewAfter: RenewedLease / 2);

	/// <summary>실제 발급 서비스와 가짜 서버. 서버의 시각은 ServerNow에서 함께 흐른다.</summary>
	private sealed class Harness : HttpMessageHandler, IAsyncDisposable
	{
		private readonly TimeSpan _clientOffset;
		private readonly ServiceProvider _provider;

		public Harness(TimeSpan clientOffset)
		{
			_clientOffset = clientOffset;
			Clock = new ManualClock(ServerNow + clientOffset);

			SnowflakeClientOptions options = new()
			{
				ApiKey = "idkeeper-test-key",
				BaseAddress = new Uri("http://test/"),
				GeneratorCount = 1,
			};
			HttpClient httpClient = new(this) { BaseAddress = options.BaseAddress };
			_provider = new ServiceCollection()
				.AddSingleton(new IdKeeperApiClient(
					NullLogger<IdKeeperApiClient>.Instance, httpClient, options))
				.BuildServiceProvider();
			Sut = new SnowflakeHostedService(
				NullLogger<SnowflakeHostedService>.Instance,
				_provider.GetRequiredService<IServiceScopeFactory>(), options, Lifetime)
			{
				Clock = Clock
			};
		}

		public ManualClock Clock { get; }
		public StopSignal Lifetime { get; } = new();
		public SnowflakeHostedService Sut { get; }
		public bool SendsDuration { get; init; } = true;
		public TimeSpan RenewDelay { get; init; }

		/// <summary>기동 직후의 첫 갱신까지 반영된 상태로 만든다.</summary>
		public async Task StartAndWaitForRenewAsync()
		{
			await Sut.StartAsync(CancellationToken.None);

			using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
			while (Sut.CurrentLease is not { } lease || lease.Duration <= FirstLease)
			{
				await Task.Delay(5, timeout.Token);
			}
		}

		protected override Task<HttpResponseMessage> SendAsync(
			HttpRequestMessage request, CancellationToken cancellationToken)
		{
			string path = request.RequestUri!.AbsolutePath;
			if (path.EndsWith("Remove"))
			{
				return Task.FromResult(Json(new { Ids = new[] { 0 } }));
			}

			bool isAlloc = path.EndsWith("Alloc");
			TimeSpan duration = isAlloc ? FirstLease : RenewedLease;
			DateTimeOffset expiredAt = Clock.GetUtcNow() - _clientOffset + duration;
			if (!isAlloc)
			{
				Clock.Advance(RenewDelay);
			}

			Dictionary<string, object> body = new()
			{
				["baseDateTime"] = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
				["bitCount"] = new { timestamp = 41, nodeId = 10, sequenceId = 12 },
				["ids"] = new[] { new { id = 0, expiredAtUtc = expiredAt } },
			};
			if (SendsDuration)
			{
				body["expiresInSeconds"] = (Int32)duration.TotalSeconds;
			}

			return Task.FromResult(Json(body));
		}

		private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
		{
			Content = JsonContent.Create(body, options: JsonSerializerOptions.Web)
		};

		public async ValueTask DisposeAsync()
		{
			await Sut.StopAsync(CancellationToken.None);
			Sut.Dispose();
			await _provider.DisposeAsync();
		}
	}

	private sealed class StopSignal : IHostApplicationLifetime
	{
		private readonly TaskCompletionSource _stopped =
			new(TaskCreationOptions.RunContinuationsAsynchronously);

		public Task Stopped => _stopped.Task;
		public CancellationToken ApplicationStarted => CancellationToken.None;
		public CancellationToken ApplicationStopping => CancellationToken.None;
		public CancellationToken ApplicationStopped => CancellationToken.None;
		public void StopApplication() => _stopped.TrySetResult();
	}
}

/// <summary>로컬 시각과 단조 시계를 따로 움직일 수 있는 시계.</summary>
sealed class ManualClock(DateTimeOffset utcNow) : TimeProvider
{
	private readonly Lock _lock = new();
	private DateTimeOffset _utcNow = utcNow;
	private Int64 _timestamp;

	// Linux의 Stopwatch처럼 TimeSpan.Ticks와 다른 주파수를 써서 단위 혼동을 드러낸다.
	public override Int64 TimestampFrequency => 1_000_000_000;

	public override DateTimeOffset GetUtcNow()
	{
		lock (_lock)
		{
			return _utcNow;
		}
	}

	public override Int64 GetTimestamp()
	{
		lock (_lock)
		{
			return _timestamp;
		}
	}

	/// <summary>시간이 정상적으로 흐른 경우.</summary>
	public void Advance(TimeSpan elapsed)
	{
		lock (_lock)
		{
			_utcNow += elapsed;
			_timestamp += elapsed.Ticks * 100;
		}
	}

	/// <summary>로컬 시각만 바뀐 경우 (시각 조정, 또는 단조 시계가 멈춘 일시정지).</summary>
	public void StepWall(TimeSpan delta)
	{
		lock (_lock)
		{
			_utcNow += delta;
		}
	}
}
