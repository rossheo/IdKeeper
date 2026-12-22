namespace IdKeeper.Database.Redis.Backup;

/// <summary>백업 가져오기 결과.</summary>
/// <param name="ImportedCount">파일에서 복원한 키 수.</param>
/// <param name="DeletedCount">purge로 삭제한, 파일에 없던 기존 키 수.</param>
/// <param name="RestoredAllocationCount">
/// ImportedCount 중 노드 Id 할당 데이터 키 수. 0보다 크면 백업 이후의 할당을 서버가 모르므로
/// 실행 중인 클라이언트를 재시작해야 한다.
/// </param>
/// <param name="SkippedAllocationCount">
/// 대상에 이미 노드 Id 할당이 있어 복원하지 않은 할당 데이터 키 수.
/// </param>
/// <param name="SkippedForeignCount">IdKeeper/로 시작하지 않아 건너뛴 키 수.</param>
public sealed record RedisImportResult(
	Int32 ImportedCount, Int32 DeletedCount, Int32 RestoredAllocationCount, Int32 SkippedAllocationCount,
	Int32 SkippedForeignCount);
