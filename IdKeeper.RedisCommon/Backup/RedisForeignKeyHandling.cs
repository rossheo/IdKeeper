namespace IdKeeper.Database.Redis.Backup;

/// <summary>가져올 파일에 IdKeeper/로 시작하지 않는 키(외부 키)가 있을 때의 처리 방법.</summary>
public enum RedisForeignKeyHandling
{
	/// <summary>아무것도 바꾸지 않고 <see cref="RedisForeignKeyException"/>으로 중단한다.</summary>
	Reject,

	/// <summary>외부 키는 건너뛰고 IdKeeper/ 키만 가져온다.</summary>
	Skip,

	/// <summary>외부 키도 가져온다. 같은 이름의 기존 키는 백업 없이 덮어쓴다.</summary>
	Import,
}
