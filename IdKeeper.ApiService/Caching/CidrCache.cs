using System.Net;

namespace IdKeeper.ApiService.Caching;

/// <summary>허용 목록의 한 시점 상태.</summary>
/// <param name="Networks">실제로 허용할 네트워크(해석에 성공한 호스트명 포함).</param>
/// <param name="IsRestricted">
/// CIDR이나 호스트명이 하나라도 등록되어 있는지 여부. Networks가 비었는지로 대신 판단하면
/// DNS 해석이 전부 실패했을 때 제한이 풀려 전체 허용이 된다.
/// </param>
/// <param name="HasUnresolvedHostname">
/// 해석에 실패했고 이전 결과도 없는 호스트명이 있는지 여부. 이때는 목록에 없는 IP라도
/// 허용 대상일 수 있다.
/// </param>
public sealed record CidrSnapshot(IPNetwork[] Networks, bool IsRestricted, bool HasUnresolvedHostname);

public sealed class CidrCache
{
	private volatile CidrSnapshot? _current;

	/// <summary>아직 한 번도 로드하지 못했으면 null.</summary>
	public CidrSnapshot? Current => _current;

	public void Update(CidrSnapshot snapshot) => _current = snapshot;
}
