namespace IdKeeper.Database.Redis.Backup;

/// <summary>
/// 마이그레이션 대상에 노드 Id 할당이 이미 있어, 아무것도 바꾸지 않고 중단했음을 알린다.
/// </summary>
public sealed class RedisMigrationConflictException(Int32 destinationCount, Int32 overlapCount)
	: Exception($"대상 Redis에 노드 Id 할당이 {destinationCount}개 있습니다(이 Redis와 겹치는 번호 {overlapCount}개).")
{
	public Int32 DestinationCount { get; } = destinationCount;

	/// <summary>원본과 대상 양쪽에서 모두 할당된 노드 Id 수.</summary>
	public Int32 OverlapCount { get; } = overlapCount;
}
