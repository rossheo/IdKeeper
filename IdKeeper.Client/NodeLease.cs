namespace IdKeeper.Client;

/// <summary>
/// 노드 Id 임대의 유효 기간. 서버가 알려 준 기간을 요청을 보낸 시점부터 재며, 서버와 로컬의
/// 시각을 비교하지 않으므로 두 시계가 어긋나 있어도 만료 판단이 틀어지지 않는다.
///
/// 경과 시간은 두 시계 중 더 많이 흐른 쪽을 쓴다.
/// - 단조 시계: 로컬 시각이 뒤로 조정돼도 만료가 늦어지지 않는다.
/// - 로컬 시각: Linux의 단조 시계는 호스트 절전·일시정지 동안 멈춘다. 그 사이 서버가 노드 Id를
///   회수했을 수 있으므로 단조 시계만으로는 만료를 놓친다.
/// 대신 로컬 시각이 남은 기간보다 크게 앞으로 뛰면 실제보다 일찍 만료된다. 중복 발급보다 안전하다.
///
/// 불변이라 발급 스레드가 참조 하나만 읽어도 시작 시각과 기간이 서로 어긋나지 않는다.
/// </summary>
internal sealed class NodeLease
{
	private readonly TimeProvider _clock;
	private readonly Int64 _startTimestamp;
	private readonly DateTimeOffset _startUtc;
	private readonly TimeSpan _renewAfter;

	private NodeLease(
		TimeProvider clock, Int64 startTimestamp, DateTimeOffset startUtc,
		TimeSpan duration, TimeSpan renewAfter)
	{
		_clock = clock;
		_startTimestamp = startTimestamp;
		_startUtc = startUtc;
		Duration = duration;
		_renewAfter = renewAfter;
	}

	/// <summary>
	/// 임대 요청을 보내기 직전에 만든다. 응답을 받은 뒤를 기준으로 삼으면 전송 지연과 재시도에
	/// 걸린 시간만큼 서버보다 늦게 만료된다.
	/// </summary>
	public static NodeLease Start(TimeProvider clock)
		=> new(clock, clock.GetTimestamp(), clock.GetUtcNow(), TimeSpan.Zero, TimeSpan.Zero);

	/// <summary>시작 시점은 그대로 두고 응답으로 받은 기간을 채운다.</summary>
	public NodeLease WithDuration(TimeSpan duration, TimeSpan renewAfter)
		=> new(_clock, _startTimestamp, _startUtc, duration, renewAfter);

	public DateTimeOffset StartUtc => _startUtc;

	public TimeSpan Duration { get; }

	public TimeSpan Elapsed
	{
		get
		{
			TimeSpan monotonic = _clock.GetElapsedTime(_startTimestamp);
			TimeSpan wall = _clock.GetUtcNow() - _startUtc;
			return monotonic > wall ? monotonic : wall;
		}
	}

	public TimeSpan Remaining => Duration - Elapsed;

	public bool IsExpired => Elapsed >= Duration;

	public bool IsRenewDue => Elapsed >= _renewAfter;
}
