namespace IdKeeper.ApiService.Responses;

public class IdKeeperResponseV1Alloc
{
	public record BitCountRecord(Int32 Timestamp, Int32 NodeId, Int32 SequenceId);

	public required DateTimeOffset BaseDateTime { get; set; }

	public required BitCountRecord BitCount { get; set; }
	public required List<IdRecord> Ids { get; set; }

	// 임대 기간(초). 클라이언트가 자기 시계와 비교하지 않고 요청 시점부터 만료를 잴 수 있게 한다.
	// 요청은 서버가 만료 시각을 정하기 전에 출발하므로 클라이언트가 항상 먼저 만료된다.
	public required Int32 ExpiresInSeconds { get; set; }
}
