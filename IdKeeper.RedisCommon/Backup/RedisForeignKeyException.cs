namespace IdKeeper.Database.Redis.Backup;

/// <summary>
/// 가져올 파일에 IdKeeper/로 시작하지 않는 키가 있어, 아무것도 바꾸지 않고 중단했음을 알린다.
/// </summary>
public sealed class RedisForeignKeyException(
	Int32 foreignKeyCount, Int32 overwriteCount, IReadOnlyList<string> sampleKeys)
	: Exception($"파일에 {RedisKeyNames.KeyPrefix}로 시작하지 않는 키가 {foreignKeyCount}개 있습니다.")
{
	public Int32 ForeignKeyCount { get; } = foreignKeyCount;

	/// <summary>외부 키 중 현재 Redis에 같은 이름이 있어, 가져오면 덮어쓰게 되는 키 수.</summary>
	public Int32 OverwriteCount { get; } = overwriteCount;

	/// <summary>화면에 보여줄 외부 키 이름 일부.</summary>
	public IReadOnlyList<string> SampleKeys { get; } = sampleKeys;
}
