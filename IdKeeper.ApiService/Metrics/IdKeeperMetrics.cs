using System.Diagnostics.Metrics;

namespace IdKeeper.ApiService.Metrics;

/// <summary>
/// ApiService의 지표. requester·API 키·IP는 태그로 넣지 않는다 — 값의 종류가 계속 늘어나
/// 저장량이 커지고, 키와 IP는 지표에 남길 정보도 아니다.
/// </summary>
public sealed class IdKeeperMetrics
{
	private readonly Counter<Int64> _leaseRequests;
	private readonly Counter<Int64> _authRejections;

	// 아직 조회하지 못했거나 조회에 실패했으면 음수.
	private Int64 _usedNodeIds = -1;

	public IdKeeperMetrics(IMeterFactory meterFactory)
	{
		Meter meter = meterFactory.Create("IdKeeper.ApiService");
		_leaseRequests = meter.CreateCounter<Int64>(
			"idkeeper.lease.requests", "{request}", "노드 Id 할당·갱신 요청의 처리 결과");
		_authRejections = meter.CreateCounter<Int64>(
			"idkeeper.auth.rejections", "{request}", "API 키·IP 검사에서 거부한 요청");
		meter.CreateObservableGauge(
			"idkeeper.node_ids.used", ObserveUsedNodeIds, "{id}",
			"할당된 노드 Id 수. 모든 레플리카가 같은 값을 내보내므로 합산하지 않는다");
	}

	public void RecordAlloc(string result) => RecordLeaseRequest("alloc", result);

	public void RecordRenew(string result) => RecordLeaseRequest("renew", result);

	public void RecordAuthRejection(string reason) =>
		_authRejections.Add(1, new KeyValuePair<string, object?>("reason", reason));

	/// <param name="count">조회하지 못했으면 null. 오래된 값을 계속 내보내지 않는다.</param>
	public void SetUsedNodeIds(Int64? count) => Volatile.Write(ref _usedNodeIds, count ?? -1);

	private void RecordLeaseRequest(string operation, string result) =>
		_leaseRequests.Add(1,
			new KeyValuePair<string, object?>("operation", operation),
			new KeyValuePair<string, object?>("result", result));

	private IEnumerable<Measurement<Int64>> ObserveUsedNodeIds()
	{
		Int64 count = Volatile.Read(ref _usedNodeIds);
		return count < 0 ? [] : [new(count)];
	}
}
