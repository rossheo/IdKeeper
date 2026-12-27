using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using IdGen;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IdKeeper.Client.Tests;

public sealed class SnowflakeClientSmokeTests : IDisposable
{
	// IdStructure(41, 10, 12): nodeId = (id >> 12) & 0x3FF
	private const Int32 NodeIdShift = 12;
	private const Int64 NodeIdMask = 0x3FF;

	private static readonly FieldInfo SlotField =
		typeof(SnowflakeHostedService)
			.GetField("_generatorSlots", BindingFlags.NonPublic | BindingFlags.Instance)!;

	private static readonly FieldInfo AllocCountField =
		typeof(SnowflakeHostedService)
			.GetField("_allocatingCount", BindingFlags.NonPublic | BindingFlags.Instance)!;

	private static readonly FieldInfo LeaseField =
		typeof(SnowflakeHostedService)
			.GetField("_lease", BindingFlags.NonPublic | BindingFlags.Instance)!;

	private static readonly MethodInfo RenewMethod =
		typeof(SnowflakeHostedService)
			.GetMethod("RenewAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;


	private static readonly MethodInfo NextLoopDelayMethod =
		typeof(SnowflakeHostedService)
			.GetMethod("NextLoopDelay", BindingFlags.NonPublic | BindingFlags.Instance)!;

	private static readonly MethodInfo NextInitRetryDelayMethod =
		typeof(SnowflakeHostedService)
			.GetMethod("NextInitRetryDelay", BindingFlags.NonPublic | BindingFlags.Static)!;

	private static readonly Type SlotType =
		typeof(SnowflakeHostedService)
			.GetNestedType("GeneratorSlot", BindingFlags.NonPublic)!;

	private static readonly ConstructorInfo SlotCtor = SlotType.GetConstructors()[0];

	private static readonly PropertyInfo SlotLockProperty = SlotType.GetProperty("Lock")!;

	private static readonly DateTime Epoch = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

	private static readonly IdGeneratorOptions Options = new(
		new IdStructure(41, 10, 12),
		new DefaultTimeSource(Epoch),
		SequenceOverflowStrategy.SpinWait);

	private readonly SnowflakeHostedService _sut;
	private readonly ServiceProvider _serviceProvider;
	private readonly FakeHttpHandler _fakeHandler = new();

	public SnowflakeClientSmokeTests()
	{
		SnowflakeClientOptions setting = new()
		{
			ApiKey = "idkeeper-test-key",
			BaseAddress = new Uri("http://test/"),
			GeneratorCount = 3,
		};
		HttpClient httpClient = new(_fakeHandler) { BaseAddress = new Uri("http://test/") };
		IdKeeperApiClient apiClient = new(
			NullLogger<IdKeeperApiClient>.Instance, httpClient, setting);

		ServiceCollection services = new();
		services.AddSingleton(apiClient);
		_serviceProvider = services.BuildServiceProvider();

		_sut = new SnowflakeHostedService(
			NullLogger<SnowflakeHostedService>.Instance,
			new TestScopeFactory(_serviceProvider),
			setting,
			new TestHostLifetime());
	}

	private void SetSlots(Int32 count = 3)
	{
		Array arr = Array.CreateInstance(SlotType, count);
		for (Int32 i = 0; i < count; i++)
			arr.SetValue(SlotCtor.Invoke([new IdGenerator(i, Options)]), i);
		SlotField.SetValue(_sut, arr);
	}

	/// <summary>CreateId() 안에서 발급을 멈춰 세울 수 있도록 게이트 타임소스로 슬롯 1개를 만든다.</summary>
	private void SetGatedSlot(ITimeSource timeSource)
	{
		IdGeneratorOptions gated = new(
			Options.IdStructure, timeSource, SequenceOverflowStrategy.SpinWait);

		Array arr = Array.CreateInstance(SlotType, 1);
		arr.SetValue(SlotCtor.Invoke([new IdGenerator(0, gated)]), 0);
		SlotField.SetValue(_sut, arr);
	}

	private Task InvokeRenewAsync()
		=> (Task)RenewMethod.Invoke(_sut, [CancellationToken.None])!;

	/// <summary>서버가 200 + 지정한 노드 ID 목록으로 응답하도록 설정한다 (빈 목록 = NotFound).</summary>
	private void SetRenewOk(params Int32[] ids)
	{
		DateTimeOffset expiry = DateTimeOffset.UtcNow.AddMinutes(50);
		_fakeHandler.RenewResponder = () => new HttpResponseMessage(HttpStatusCode.OK)
		{
			Content = JsonContent.Create(new IdKeeperApiClient.ResponseV1Renew(
				[.. ids.Select(id => new IdKeeperApiClient.IdRecord(id, expiry))],
				ExpiresInSeconds: 50 * 60))
		};
	}

	/// <summary>age 전에 시작한 임대를 설정한다. age가 duration 이상이면 만료된 임대가 된다.</summary>
	private void SetLease(TimeSpan age, TimeSpan duration, TimeSpan renewAfter)
	{
		ManualClock clock = new(DateTimeOffset.UtcNow);
		NodeLease lease = NodeLease.Start(clock).WithDuration(duration, renewAfter);
		clock.Advance(age);
		LeaseField.SetValue(_sut, lease);
	}

	private void SetExpiredLease() => SetLease(
		age: TimeSpan.FromMinutes(51), duration: TimeSpan.FromMinutes(50),
		renewAfter: TimeSpan.FromMinutes(25));

	/// <summary>발급에 성공한 개수만 세고, 남은 임대 시간은 임대가 있을 때만 0 이상으로 내보낸다.</summary>
	[Fact]
	public async Task Metrics_ReportIssuedIdsAndLeaseRemaining()
	{
		Int64 issued = 0;
		List<double> remaining = [];
		using MeterListener listener = new();
		listener.InstrumentPublished = (instrument, l) =>
		{
			if (ReferenceEquals(instrument.Meter, _sut.Metrics.Meter))
				l.EnableMeasurementEvents(instrument);
		};
		listener.SetMeasurementEventCallback<Int64>((_, value, _, _) => Interlocked.Add(ref issued, value));
		listener.SetMeasurementEventCallback<double>((_, value, _, _) => remaining.Add(value));
		listener.Start();

		listener.RecordObservableInstruments();
		Assert.Empty(remaining);

		SetSlots();
		SetLease(
			age: TimeSpan.FromMinutes(10), duration: TimeSpan.FromMinutes(50),
			renewAfter: TimeSpan.FromMinutes(25));
		_sut.NextId();
		await _sut.NextIdsAsync(2_500, CancellationToken.None);
		listener.RecordObservableInstruments();
		Assert.Equal(2_501, issued);
		Assert.Equal(TimeSpan.FromMinutes(40).TotalSeconds, Assert.Single(remaining), 1.0);

		SetExpiredLease();
		Assert.Throws<SnowflakeNotReadyException>(() => _sut.NextId());
		listener.RecordObservableInstruments();
		Assert.Equal(2_501, issued);
		Assert.Equal(0, remaining[^1]);
	}

	/// <summary>
	/// 다수 스레드의 동시 발급 결과에 중복 ID가 없어야 한다.
	/// </summary>
	[Fact]
	public async Task ConcurrentAlloc_AllIdsDistinct()
	{
		SetSlots(3);

		const Int32 TaskCount = 20;
		const Int32 PerTask = 500;

		IEnumerable<Int64>[] results = await Task.WhenAll(
			Enumerable.Range(0, TaskCount)
				.Select(_ => Task.Run(
					() => _sut.AllocateIdAsync(PerTask, CancellationToken.None))));

		Int64[] all = results.SelectMany(r => r).ToArray();

		Assert.Equal(TaskCount * PerTask, all.Length);
		Assert.Equal(all.Length, all.Distinct().Count());
	}

	/// <summary>
	/// 소량 요청이 반복될 때 라운드로빈으로 모든 슬롯이 사용되어야 한다.
	/// </summary>
	[Fact]
	public async Task RoundRobin_DistributesAcrossAllSlots()
	{
		SetSlots(3);

		List<Int64> ids = [];
		for (Int32 i = 0; i < 30; i++)
		{
			IEnumerable<Int64> batch = await _sut.AllocateIdAsync(1, CancellationToken.None);
			ids.AddRange(batch);
		}

		HashSet<Int64> usedNodeIds = ids
			.Select(id => (id >> NodeIdShift) & NodeIdMask)
			.ToHashSet();

		Assert.Equal(3, usedNodeIds.Count);
	}

	/// <summary>
	/// genCount>1 대용량 배치: 3개 슬롯이 병렬로 청크를 처리하고
	/// 결과가 중복 없이 정렬되어 반환되어야 한다.
	/// IdStructure(41,10,12) → MaxSequenceIds=4096.
	/// count=10000 → genCount=min(3, ceil(10000/4096))=3.
	/// </summary>
	[Fact]
	public async Task LargeBatch_AllSlotsUsedAndResultSortedDistinct()
	{
		SetSlots(3);

		const Int32 Count = 10_000;

		IEnumerable<Int64> ids = await _sut.AllocateIdAsync(Count, CancellationToken.None);
		Int64[] all = ids.ToArray();

		Assert.Equal(Count, all.Length);
		Assert.Equal(Count, all.Distinct().Count());
		// 서로 다른 nodeId를 가진 Generator가 혼재하므로 Sort 없이는 오름차순이 보장되지 않음
		Assert.Equal(all, all.OrderBy(x => x).ToArray());

		// 세 슬롯(nodeId 0·1·2)이 모두 사용됐는지 확인
		HashSet<Int64> usedNodeIds = all
			.Select(id => (id >> NodeIdShift) & NodeIdMask)
			.ToHashSet();
		Assert.Equal(3, usedNodeIds.Count);
	}

	/// <summary>
	/// RemoveAsync는 진행 중인 AllocateIdAsync가 완료된 후에만 서버를 호출해야 한다.
	///
	/// 설계:
	///   - FakeHttpHandler의 ResponseGate(초기 count=0)가 서버 응답 직전 대기.
	///     OnRemoveCalling은 ResponseGate 대기 직전에 호출되므로
	///     "Remove가 서버에 도달했는가"를 독립적으로 기록할 수 있다.
	///   - 드레인 있음: StopAsync는 drainTcs에서 대기 → 50ms 후 removeCalled=false → 단언 통과.
	///   - 드레인 없음: StopAsync가 즉시 HTTP 호출 → removeCalled=true → 단언 실패(falsifiable).
	///     HttpClient 내부에 yield가 있더라도 50ms 내에 OnRemoveCalling이 실행되므로
	///     타이밍 기반 불확실성은 해소된다.
	/// </summary>
	[Fact]
	public async Task Drain_ServerCalledOnlyAfterInflightAllocCompletes()
	{
		SetSlots(3);

		// _nextSlot=0 → Add(1) - 1 = 0 % 3 = 0 → slots[0] 사용 (결정적)
		Array slotsArr = (Array)SlotField.GetValue(_sut)!;
		SemaphoreSlim slot0Lock =
			(SemaphoreSlim)SlotLockProperty.GetValue(slotsArr.GetValue(0)!)!;

		// 테스트 스레드가 slots[0].Lock 선점 → alloc을 in-flight 상태로 유지
		await slot0Lock.WaitAsync();

		// alloc 시작: Increment(count=1) 후 slot0Lock 대기 (동기 구간에서 반환됨)
		Task<IReadOnlyList<Int64>> allocTask = _sut.AllocateIdAsync(1, CancellationToken.None);

		// _allocatingCount == 1 대기 (slots 읽기 완료 보장)
		using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
		while ((Int32)AllocCountField.GetValue(_sut)! != 1)
			await Task.Delay(1, cts.Token);

		// ResponseGate(0,1): Remove가 서버 응답을 반환하기 전에 대기
		// OnRemoveCalling: ResponseGate 대기 직전에 호출 → 서버 도달 시점을 기록
		SemaphoreSlim responseGate = new(0, 1);
		bool removeCalled = false;
		_fakeHandler.ResponseGate = responseGate;
		_fakeHandler.OnRemoveCalling = () => Volatile.Write(ref removeCalled, true);

		// StopAsync 시작
		// - 드레인 있음: drainTcs에서 대기 → HTTP 미도달 → stopTask 반환
		// - 드레인 없음: HTTP 즉시 호출 → removeCalled=true → ResponseGate 대기 → stopTask 반환
		Task stopTask = _sut.StopAsync(CancellationToken.None);

		// 50ms 대기: HttpClient 내부 yield가 있어도 이 시간 안에 OnRemoveCalling이 실행됨.
		// 드레인 있음 → RemoveAsync는 drainTcs 대기 중 → removeCalled=false.
		// 드레인 없음 → RemoveAsync는 이미 서버를 호출함 → removeCalled=true.
		await Task.Delay(50);
		bool removedBeforeAllocDone = Volatile.Read(ref removeCalled);

		// alloc 완료 허용 & HTTP 응답 허용
		slot0Lock.Release();
		responseGate.Release();

		using CancellationTokenSource cts2 = new(TimeSpan.FromSeconds(5));
		await Task.WhenAll(stopTask, allocTask).WaitAsync(cts2.Token);

		// 핵심: 드레인이 없으면 여기서 실패한다
		Assert.False(removedBeforeAllocDone,
			"RemoveAsync가 in-flight AllocateIdAsync 완료 전에 서버를 호출했다 (드레인 누락).");
		Assert.True(removeCalled, "RemoveAsync가 서버를 호출하지 않았다.");
		Assert.Single(await allocTask);

		// Stop 완료 후 새 발급은 빈 결과
		IEnumerable<Int64> afterStop = await _sut.AllocateIdAsync(1, CancellationToken.None);
		Assert.Empty(afterStop);
	}

	/// <summary>
	/// 서버가 200 + 빈 목록(RenewResult.NotFound)으로 응답하면 "리스가 서버에 없다"는
	/// 확정 신호이므로, 로컬 만료 시각이 남아 있어도 즉시 발급을 멈추고 fail-fast 해야 한다.
	/// 이를 전송 실패와 뭉쳐 처리하면 다른 프로세스가 같은 노드 ID를 재할당받아
	/// ID가 중복될 수 있다.
	/// </summary>
	[Fact]
	public async Task Renew_LeaseGoneOnServer_StopsIssuingAndFailsFast()
	{
		SetSlots(3);
		SetRenewOk();

		await Assert.ThrowsAsync<SnowflakeRuntimeException>(InvokeRenewAsync);

		Assert.Null(SlotField.GetValue(_sut));
		Assert.Empty(await _sut.AllocateIdAsync(1, CancellationToken.None));
		Assert.False(await _sut.IsReadyAsync(CancellationToken.None));
	}

	/// <summary>
	/// 전송 실패(5xx·네트워크·타임아웃)는 리스 소멸의 근거가 아니므로 발급을 유지하고
	/// 다음 주기에 재시도해야 한다.
	/// </summary>
	[Fact]
	public async Task Renew_TransportFailure_KeepsIssuing()
	{
		SetSlots(3);
		_fakeHandler.RenewResponder =
			() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

		await InvokeRenewAsync();

		Assert.NotNull(SlotField.GetValue(_sut));
		Assert.Single(await _sut.AllocateIdAsync(1, CancellationToken.None));
		Assert.True(await _sut.IsReadyAsync(CancellationToken.None));
	}

	/// <summary>
	/// 서버가 갱신한 노드 ID 개수가 로컬 슬롯 수와 다르면 일부 슬롯이 서버에서 사라진 것이다.
	/// 어느 슬롯이 유효한지 특정할 수 없으므로 부분 사용 없이 fail-fast 해야 한다.
	/// </summary>
	[Fact]
	public async Task Renew_IdCountMismatch_StopsIssuingAndFailsFast()
	{
		SetSlots(3);
		SetRenewOk(0, 1);

		await Assert.ThrowsAsync<SnowflakeRuntimeException>(InvokeRenewAsync);

		Assert.Null(SlotField.GetValue(_sut));
		Assert.Empty(await _sut.AllocateIdAsync(1, CancellationToken.None));
	}

	/// <summary>정상 갱신은 서버가 준 임대 기간을 그대로 반영해야 한다.</summary>
	[Fact]
	public async Task Renew_Success_UpdatesLease()
	{
		SetSlots(3);
		SetRenewOk(0, 1, 2);

		await InvokeRenewAsync();

		Assert.NotNull(SlotField.GetValue(_sut));
		NodeLease lease = Assert.IsType<NodeLease>(LeaseField.GetValue(_sut));
		Assert.Equal(TimeSpan.FromMinutes(50), lease.Duration);
		Assert.False(lease.IsRenewDue);
		Assert.True(await _sut.IsReadyAsync(CancellationToken.None));
	}

	/// <summary>
	/// 리스가 만료되면 슬롯이 아직 살아 있어도 헬스체크는 Unhealthy여야 한다.
	/// 슬롯만 보면 만료 감지(RenewLoop 다음 주기)까지 최대 RenewLoopDuration 동안
	/// 헬스체크는 Healthy인데 모든 발급이 503이 되는 구간이 생긴다.
	/// </summary>
	[Fact]
	public async Task IsReady_FalseWhenLeaseExpired_EvenIfSlotsAlive()
	{
		SetSlots(3);
		Assert.True(await _sut.IsReadyAsync(CancellationToken.None));

		SetExpiredLease();

		Assert.False(await _sut.IsReadyAsync(CancellationToken.None));
		// 슬롯은 아직 살아 있지만 발급도 함께 차단되어야 한다 (동일한 게이트 조건).
		Assert.NotNull(SlotField.GetValue(_sut));
		Assert.Empty(await _sut.AllocateIdAsync(1, CancellationToken.None));
	}

	/// <summary>갱신 시점·만료 시점을 설정한 뒤 NextLoopDelay()의 반환값을 얻는다.</summary>
	private TimeSpan InvokeNextLoopDelay(TimeSpan renewIn, TimeSpan expireIn)
	{
		TimeSpan age = TimeSpan.FromHours(1);
		SetLease(age, duration: age + expireIn, renewAfter: age + renewIn);
		return (TimeSpan)NextLoopDelayMethod.Invoke(_sut, [])!;
	}

	/// <summary>갱신 시점이 아직 오지 않았으면 설정값(RenewLoopDuration 기본 10분)을 쓴다.</summary>
	[Fact]
	public void NextLoopDelay_RenewNotDue_UsesConfiguredDuration()
	{
		TimeSpan delay = InvokeNextLoopDelay(
			renewIn: TimeSpan.FromMinutes(5), expireIn: TimeSpan.FromMinutes(30));

		Assert.Equal(TimeSpan.FromMinutes(10), delay);
	}

	/// <summary>
	/// 갱신이 밀린 상태에서는 만료까지 남은 시간의 1/MinRenewAttempts로 간격을 좁혀
	/// 재시도 횟수를 확보해야 한다. 잔여 20분 → 5분 (설정값 10분보다 짧으므로 채택).
	/// </summary>
	[Fact]
	public void NextLoopDelay_RenewOverdue_ShrinksWithRemainingLease()
	{
		TimeSpan delay = InvokeNextLoopDelay(
			renewIn: TimeSpan.FromMinutes(-1), expireIn: TimeSpan.FromMinutes(20));

		Assert.Equal(TimeSpan.FromMinutes(5), delay);
	}

	/// <summary>만료가 임박해도 최소 간격 아래로는 내려가지 않아야 한다 (busy loop 방지).</summary>
	[Fact]
	public void NextLoopDelay_NearExpiry_ClampedToMinimum()
	{
		TimeSpan delay = InvokeNextLoopDelay(
			renewIn: TimeSpan.FromMinutes(-1), expireIn: TimeSpan.FromSeconds(4));

		Assert.Equal(TimeSpan.FromSeconds(5), delay);
	}

	/// <summary>이미 만료됐으면 최소 간격만 대기하고 다음 주기에 만료 분기로 진입한다.</summary>
	[Fact]
	public void NextLoopDelay_AlreadyExpired_ReturnsMinimum()
	{
		TimeSpan delay = InvokeNextLoopDelay(
			renewIn: TimeSpan.FromMinutes(-1), expireIn: TimeSpan.FromSeconds(-1));

		Assert.Equal(TimeSpan.FromSeconds(5), delay);
	}

	private static TimeSpan InvokeNextInitRetryDelay(Int32 attempt)
		=> (TimeSpan)NextInitRetryDelayMethod.Invoke(null, [attempt])!;

	/// <summary>
	/// 초기 할당 재시도는 3s에서 시작해 두 배씩 늘어난다. 지터가 ±20%이므로 범위로 검증한다.
	/// </summary>
	[Theory]
	[InlineData(1, 3.0)]
	[InlineData(2, 6.0)]
	[InlineData(3, 12.0)]
	[InlineData(4, 24.0)]
	[InlineData(5, 48.0)]
	public void NextInitRetryDelay_GrowsExponentially(Int32 attempt, double expectedSeconds)
	{
		TimeSpan delay = InvokeNextInitRetryDelay(attempt);

		Assert.InRange(delay,
			TimeSpan.FromSeconds(expectedSeconds * 0.8),
			TimeSpan.FromSeconds(expectedSeconds * 1.2));
	}

	/// <summary>
	/// 상한(60초)을 넘지 않아야 한다. 상한이 없으면 원인이 해소된 뒤 복구가 무한정 늦어진다.
	/// 큰 attempt에서 double이 무한대가 되어 Task.Delay가 던지는 일도 없어야 한다.
	/// </summary>
	[Theory]
	[InlineData(6)]
	[InlineData(20)]
	[InlineData(1000)]
	[InlineData(Int32.MaxValue)]
	public void NextInitRetryDelay_ClampedToMaximum(Int32 attempt)
	{
		TimeSpan delay = InvokeNextInitRetryDelay(attempt);

		Assert.InRange(delay, TimeSpan.FromSeconds(48), TimeSpan.FromSeconds(72));
	}

	/// <summary>
	/// 지터가 실제로 적용되어야 한다 — 값이 매번 같으면 동시 기동한 인스턴스들의 재시도가
	/// 겹쳐 서버로 몰린다.
	/// </summary>
	[Fact]
	public void NextInitRetryDelay_AppliesJitter()
	{
		HashSet<TimeSpan> observed = [];
		for (Int32 i = 0; i < 50; ++i)
		{
			observed.Add(InvokeNextInitRetryDelay(3));
		}

		Assert.True(observed.Count > 1,
			"지터가 적용되지 않아 재시도 간격이 항상 동일하다.");
	}

	// ── 동기 NextId() 경로 (라이브러리 소비자 표면) ───────────────────────────────
	//
	// 이 경로는 슬롯별 SemaphoreSlim을 잡지 않는다 — IdGen.IdGenerator가 자체적으로 스레드
	// 안전하기 때문이다. 그 전제가 깨지면 곧바로 ID 중복이 되므로 아래 테스트로 고정한다.

	/// <summary>
	/// 다수 스레드가 동시에 NextId()를 호출해도 중복이 없어야 한다.
	/// GeneratorCount를 N으로 설정한 소비자가 기대하는 핵심 보장이다.
	/// </summary>
	[Theory]
	[InlineData(1)]
	[InlineData(3)]
	[InlineData(8)]
	public void NextId_ConcurrentCalls_AllDistinct(Int32 generatorCount)
	{
		SetSlots(generatorCount);

		const Int32 TaskCount = 32;
		const Int32 PerTask = 300;

		Int64[][] results = [.. Enumerable.Range(0, TaskCount)
			.AsParallel()
			.WithDegreeOfParallelism(TaskCount)
			.Select(_ =>
			{
				Int64[] ids = new Int64[PerTask];
				for (Int32 i = 0; i < PerTask; ++i)
				{
					ids[i] = _sut.NextId();
				}
				return ids;
			})];

		Int64[] all = [.. results.SelectMany(r => r)];

		Assert.Equal(TaskCount * PerTask, all.Length);
		Assert.Equal(all.Length, all.Distinct().Count());
	}

	/// <summary>
	/// 라운드로빈이 실제로 모든 슬롯에 분산되어야 한다. 한 슬롯에만 몰리면 노드를 N개
	/// 임대한 의미가 없고 1ms당 상한도 1/N로 떨어진다.
	/// </summary>
	[Fact]
	public void NextId_DistributesAcrossAllSlots()
	{
		SetSlots(3);

		HashSet<Int64> usedNodeIds = [];
		for (Int32 i = 0; i < 30; ++i)
		{
			usedNodeIds.Add((_sut.NextId() >> NodeIdShift) & NodeIdMask);
		}

		Assert.Equal(3, usedNodeIds.Count);
	}

	/// <summary>
	/// 동기 NextId()와 대량 배치가 동시에 돌아도 중복이 없어야 한다.
	/// NextId()는 슬롯 락을 잡지 않으므로 배치가 점유한 제너레이터에 그대로 끼어든다 —
	/// IdGen 내부 락이 개별 발급 단위로 직렬화해 주는 것에 의존하는 부분이다.
	/// </summary>
	[Fact]
	public async Task NextId_MixedWithBatch_AllDistinct()
	{
		SetSlots(3);

		const Int32 BatchSize = 5_000;
		const Int32 SyncTasks = 8;
		const Int32 PerSyncTask = 400;

		Task<IReadOnlyList<Int64>> batchTask =
			_sut.NextIdsAsync(BatchSize, CancellationToken.None);

		Task<Int64[]>[] syncTasks = [.. Enumerable.Range(0, SyncTasks).Select(_ => Task.Run(() =>
		{
			Int64[] ids = new Int64[PerSyncTask];
			for (Int32 i = 0; i < PerSyncTask; ++i)
			{
				ids[i] = _sut.NextId();
			}
			return ids;
		}))];

		IReadOnlyList<Int64> batch = await batchTask;
		Int64[][] sync = await Task.WhenAll(syncTasks);

		Int64[] all = [.. batch.Concat(sync.SelectMany(s => s))];

		Assert.Equal(BatchSize + (SyncTasks * PerSyncTask), all.Length);
		Assert.Equal(all.Length, all.Distinct().Count());
	}

	/// <summary>
	/// 호스트가 ConfigureHttpClientDefaults로 이미 resilience 핸들러를 걸고 있으면
	/// (Aspire의 AddServiceDefaults()가 그렇다) 라이브러리는 걸지 않아야 한다.
	/// 두 겹으로 쌓이면 재시도가 곱해지고 총 타임아웃이 중첩된다.
	/// </summary>
	[Theory]
	[InlineData(true, 1)]
	[InlineData(false, 0)]
	public void AddIdKeeperSnowflake_ResilienceHandlerIsOptional(
		bool addResilienceHandler, Int32 expectedExtraActions)
	{
		static Int32 CountActions(IServiceCollection services)
		{
			using ServiceProvider provider = services.BuildServiceProvider();
			return provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>()
				.Get(nameof(IdKeeperApiClient)).HttpMessageHandlerBuilderActions.Count;
		}

		ServiceCollection bare = new();
		bare.AddIdKeeperSnowflake(Configure, addResilienceHandler: false);
		Int32 baseline = CountActions(bare);

		ServiceCollection subject = new();
		subject.AddIdKeeperSnowflake(Configure, addResilienceHandler);

		Assert.Equal(baseline + expectedExtraActions, CountActions(subject));

		static void Configure(SnowflakeClientOptions options)
		{
			options.BaseAddress = new Uri("http://localhost:9");
			options.ApiKey = "idkeeper-test-key";
		}
	}

	/// <summary>
	/// 동기 NextId()도 드레인에 참여해야 한다 — RemoveAsync는 진행 중인 NextId()가 끝난
	/// 뒤에야 서버로 노드 Id를 반납해야 한다.
	///
	/// 이 경로는 사후 EnsureStillValid()로 막을 수 없다. RemoveAsync는 StopIssuing과 달리
	/// 임대를 null(만료 없음)로 되돌리므로 그 검사가 통과하고, 슬롯을 이미 캡처한 발급이
	/// 반납 이후까지 살아남아 서버가 재할당한 노드 Id와 겹친다.
	///
	/// 설계: 게이트 타임소스가 CreateId() 안에서 발급 스레드를 멈춰 세워 in-flight 상태를
	/// 결정적으로 만든다. 드레인 참여가 없으면 _allocatingCount가 0이라 StopAsync가 곧바로
	/// 서버를 호출하므로 두 단언이 모두 falsifiable하다.
	/// </summary>
	[Fact]
	public async Task Drain_ServerCalledOnlyAfterInflightNextIdCompletes()
	{
		GatedTimeSource timeSource = new(new DefaultTimeSource(Epoch));
		SetGatedSlot(timeSource);

		// 다음 CreateId() 한 번만 멈춰 세운다 (IdGenerator 생성자의 접근은 이미 지났다).
		timeSource.Arm();
		Task<Int64> nextIdTask = Task.Run(_sut.NextId);

		using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
		await timeSource.Entered.WaitAsync(cts.Token);

		Int32 allocatingCount = (Int32)AllocCountField.GetValue(_sut)!;

		SemaphoreSlim responseGate = new(0, 1);
		bool removeCalled = false;
		_fakeHandler.ResponseGate = responseGate;
		_fakeHandler.OnRemoveCalling = () => Volatile.Write(ref removeCalled, true);

		Task stopTask = _sut.StopAsync(CancellationToken.None);

		// 50ms: 드레인 있음 → drainTcs 대기 중이라 removeCalled=false.
		//       드레인 없음 → 이미 서버를 호출해 removeCalled=true.
		await Task.Delay(50);
		bool removedBeforeNextIdDone = Volatile.Read(ref removeCalled);

		// 단언 전에 먼저 풀어 준다 — 실패해도 발급 스레드가 게이트에 갇히지 않게 한다.
		timeSource.Release();
		responseGate.Release();

		using CancellationTokenSource cts2 = new(TimeSpan.FromSeconds(5));
		await Task.WhenAll(stopTask, nextIdTask).WaitAsync(cts2.Token);

		Assert.False(removedBeforeNextIdDone,
			"RemoveAsync가 in-flight NextId() 완료 전에 서버를 호출했다 (동기 경로 드레인 누락).");
		Assert.Equal(1, allocatingCount);
		Assert.True(removeCalled, "RemoveAsync가 서버를 호출하지 않았다.");
		Assert.True(await nextIdTask > 0);
	}

	/// <summary>임대가 만료되면 동기 경로도 즉시 차단되어야 한다.</summary>
	[Fact]
	public void NextId_ThrowsWhenLeaseExpired()
	{
		SetSlots(3);
		Assert.True(_sut.NextId() > 0);

		SetExpiredLease();

		Assert.Throws<SnowflakeNotReadyException>(() => _sut.NextId());
	}

	public void Dispose() => _serviceProvider.Dispose();
}

// ── 테스트 전용 협력 객체 ──────────────────────────────────────────────────────

sealed class FakeHttpHandler : HttpMessageHandler
{
	public Action? OnRemoveCalling { get; set; }
	public SemaphoreSlim? ResponseGate { get; set; }
	public Func<HttpResponseMessage>? RenewResponder { get; set; }

	protected override async Task<HttpResponseMessage> SendAsync(
		HttpRequestMessage request, CancellationToken cancellationToken)
	{
		if (RenewResponder is not null && request.RequestUri!.AbsolutePath.EndsWith("Renew"))
		{
			return RenewResponder();
		}

		if (request.RequestUri!.AbsolutePath.EndsWith("Remove"))
		{
			OnRemoveCalling?.Invoke();
			if (ResponseGate is not null)
				await ResponseGate.WaitAsync(cancellationToken);
			return new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = JsonContent.Create(
					new IdKeeperApiClient.ResponseV1Remove([0, 1, 2]))
			};
		}
		return new HttpResponseMessage(HttpStatusCode.NotFound);
	}
}

/// <summary>
/// Arm() 이후 첫 GetTicks() 호출에서 발급 스레드를 멈춰 세우는 타임소스.
/// IdGenerator.CreateId()가 시각을 읽는 지점을 이용해 "발급 진행 중" 상태를 결정적으로 만든다.
/// </summary>
file sealed class GatedTimeSource(ITimeSource inner) : ITimeSource
{
	private readonly SemaphoreSlim _gate = new(0, 1);
	private readonly TaskCompletionSource _entered =
		new(TaskCreationOptions.RunContinuationsAsynchronously);
	private Int32 _armed;

	public DateTimeOffset Epoch => inner.Epoch;
	public TimeSpan TickDuration => inner.TickDuration;

	/// <summary>발급 스레드가 게이트에 도달했음을 알리는 신호.</summary>
	public Task Entered => _entered.Task;

	public void Arm() => Volatile.Write(ref _armed, 1);

	public void Release() => _gate.Release();

	public Int64 GetTicks()
	{
		// 한 번만 걸린다 — CreateId()가 시각을 여러 번 읽더라도 첫 진입에서만 멈춘다.
		if (Interlocked.CompareExchange(ref _armed, 0, 1) == 1)
		{
			_entered.TrySetResult();
			_gate.Wait();
		}

		return inner.GetTicks();
	}
}

file sealed class TestScopeFactory(IServiceProvider provider) : IServiceScopeFactory
{
	public IServiceScope CreateScope() => new TestScope(provider);
}

file sealed class TestScope(IServiceProvider provider) : IServiceScope, IAsyncDisposable
{
	public IServiceProvider ServiceProvider => provider;
	public void Dispose() { }
	public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

file sealed class TestHostLifetime : IHostApplicationLifetime
{
	public CancellationToken ApplicationStarted => CancellationToken.None;
	public CancellationToken ApplicationStopping => CancellationToken.None;
	public CancellationToken ApplicationStopped => CancellationToken.None;
	public void StopApplication() { }
}
