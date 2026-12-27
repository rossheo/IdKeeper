using System.Diagnostics.Metrics;

namespace IdKeeper.Client;

/// <summary>
/// 클라이언트가 내보내는 지표. 수집하려면 OpenTelemetry에 <see cref="MeterName"/>을 등록한다.
/// 수집하지 않으면 값은 버려진다.
/// </summary>
public sealed class SnowflakeClientMetrics : IDisposable
{
	/// <summary>OpenTelemetry의 <c>AddMeter</c>에 넘길 이름.</summary>
	public const string MeterName = "IdKeeper.Client";

	private readonly Counter<Int64> _issuedIds;

	/// <param name="getLease">현재 임대. 아직 받지 못했거나 반납했으면 null이다.</param>
	internal SnowflakeClientMetrics(Func<NodeLease?> getLease)
	{
		Meter = new Meter(MeterName);
		_issuedIds = Meter.CreateCounter<Int64>(
			"idkeeper.client.ids.issued", "{id}", "발급한 SnowflakeId 수");
		Meter.CreateObservableGauge(
			"idkeeper.client.lease.remaining", () => ObserveLease(getLease()), "s",
			"노드 Id 임대가 만료되기까지 남은 시간. 0이면 발급이 중단된 상태다");
	}

	internal Meter Meter { get; }

	internal void RecordIssued(Int32 count) => _issuedIds.Add(count);

	// 임대가 없을 때 0을 내보내면 기동 중이거나 정상 종료 중인 것을 만료로 오해하므로 값을 내지 않는다.
	private static IEnumerable<Measurement<double>> ObserveLease(NodeLease? lease) =>
		lease is null ? [] : [new(Math.Max(0, lease.Remaining.TotalSeconds))];

	/// <inheritdoc />
	public void Dispose() => Meter.Dispose();
}
