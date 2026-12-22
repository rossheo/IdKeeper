namespace IdKeeper.ApiService.Responses;

public class IdKeeperResponseV1Renew
{
	public required List<IdRecord> Ids { get; set; }

	// IdKeeperResponseV1Alloc.ExpiresInSeconds와 동일한 목적. 갱신할 임대가 없으면 0이다.
	public required Int32 ExpiresInSeconds { get; set; }
}
