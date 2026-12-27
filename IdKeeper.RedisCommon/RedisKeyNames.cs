namespace IdKeeper.Database.Redis;

/// <summary>
/// 모든 Redis 키는 "IdKeeper/" 하위 프리픽스만 사용한다(root 키 금지).
/// 엔티티별 해시태그({...})는 향후 Redis Cluster(샤딩) 확장 시 같은 엔티티의 키들이
/// 항상 같은 슬롯에 배치되도록 보장한다(단일 인스턴스에서는 무의미하지만 선제 대응).
/// </summary>
public static class RedisKeyNames
{
	public static class AllocatedId
	{
		private const string Tag = "{AllocatedId}";

		public static string Bitmap => $"IdKeeper/AllocatedId/{Tag}/Bitmap";
		public static string ExpiryIndex => $"IdKeeper/AllocatedId/{Tag}/ExpiryIndex";
		public static string EntryPrefix => $"IdKeeper/AllocatedId/{Tag}/";
		public static string Entry(Int32 id) => $"{EntryPrefix}{id}";
		public static string ByRequesterPrefix => $"{EntryPrefix}ByRequester/";
		public static string ByRequester(string requester) => $"{ByRequesterPrefix}{requester}";
	}

	public static class XApiKey
	{
		private const string Tag = "{XApiKey}";

		public static string Seq => $"IdKeeper/XApiKey/{Tag}/Seq";
		public static string Entry(Int64 id) => $"IdKeeper/XApiKey/{Tag}/{id}";
		public static string ByApiKey(string apiKey) => $"IdKeeper/XApiKey/{Tag}/ByApiKey/{apiKey}";
		public static string All => $"IdKeeper/XApiKey/{Tag}/All";
	}

	public static class XApiAllowedCidr
	{
		private const string Tag = "{XApiAllowedCidr}";

		public static string Entry(string cidr) => $"IdKeeper/XApiAllowedCidr/{Tag}/{cidr}";
		public static string All => $"IdKeeper/XApiAllowedCidr/{Tag}/All";
	}

	public static class XApiAllowedHostname
	{
		private const string Tag = "{XApiAllowedHostname}";

		public static string Entry(string hostname) => $"IdKeeper/XApiAllowedHostname/{Tag}/{hostname}";
		public static string All => $"IdKeeper/XApiAllowedHostname/{Tag}/All";
	}

	public static class FeatureSwitch
	{
		private const string Tag = "{FeatureSwitch}";

		public static string Entry(string key) => $"IdKeeper/FeatureSwitch/{Tag}/{key}";
		public static string All => $"IdKeeper/FeatureSwitch/{Tag}/All";
	}

	public static class AuditLog
	{
		private const string Tag = "{AuditLog}";

		public static string Seq => $"IdKeeper/AuditLog/{Tag}/Seq";
		public static string Entry(Int64 id) => $"IdKeeper/AuditLog/{Tag}/{id}";
		public static string All => $"IdKeeper/AuditLog/{Tag}/All";
	}

	public static class Identity
	{
		private const string UserTag = "{IdentityUser}";
		private const string RoleTag = "{IdentityRole}";

		public static string User(string userId) => $"IdKeeper/Identity/User/{UserTag}/{userId}";
		public static string UserByNormalizedUserName(string normalizedUserName) =>
			$"IdKeeper/Identity/User/{UserTag}/ByNormalizedUserName/{normalizedUserName}";
		public static string UserByNormalizedEmail(string normalizedEmail) =>
			$"IdKeeper/Identity/User/{UserTag}/ByNormalizedEmail/{normalizedEmail}";
		public static string UserAll => $"IdKeeper/Identity/User/{UserTag}/All";
		public static string UserRoles(string userId) => $"IdKeeper/Identity/User/{UserTag}/Roles/{userId}";

		public static string Role(string roleId) => $"IdKeeper/Identity/Role/{RoleTag}/{roleId}";
		public static string RoleByNormalizedName(string normalizedName) =>
			$"IdKeeper/Identity/Role/{RoleTag}/ByNormalizedName/{normalizedName}";
		public static string RoleUsers(string roleName) =>
			$"IdKeeper/Identity/Role/{RoleTag}/Users/{roleName}";
	}

	public static class DataProtection
	{
		public static string Keys => "IdKeeper/DataProtection/Keys";
	}

	public static class PubSub
	{
		public static string CidrChanged => "IdKeeper/PubSub/CidrChanged";
	}

	public static class Lock
	{
		public static string CleanupExpiredJob => "IdKeeper/Lock/Jobs/CleanupExpired";
		public static string CleanupAuditLogJob => "IdKeeper/Lock/Jobs/CleanupAuditLog";
	}

	public static class RedisBackupSchedule
	{
		public static string Settings => "IdKeeper/RedisBackupSchedule/Settings";
	}

	public static class RedisBackupExport
	{
		public static string LastExportedAtUtc => "IdKeeper/RedisBackupExport/LastExportedAtUtc";
	}

	// 백업/이관 코드가 잠깐 쓰고 지우는 확인용 키(비정상 종료에 대비해 TTL도 건다).
	public static class RedisBackupProbe
	{
		public static string Import(Guid id) => $"IdKeeper/RedisBackupProbe/Import/{id:N}";
		public static string Migration(Guid id) => $"IdKeeper/RedisBackupProbe/Migration/{id:N}";
	}

	public static class SnowflakeLayout
	{
		public static string Settings => "IdKeeper/SnowflakeLayout/Settings";
	}

	public static class SnowflakeWraparoundAlert
	{
		private const string Tag = "{SnowflakeWraparoundAlert}";

		// wraparoundTicks를 키에 포함해, 레이아웃이 바뀌어 wrap-around 시점 자체가 달라지면
		// 예전 시점 기준으로 이미 보낸 마일스톤 기록은 자연히 무의미해지고(새 조합이라 미존재
		// 취급) 다시 보낼 수 있다 — 별도 초기화/삭제 로직이 필요 없다.
		public static string SentToUser(Int64 wraparoundTicks, string milestone, string userId) =>
			$"{SentToAll(wraparoundTicks, milestone)}/{userId}";

		// 사용자별로 기록하기 전 버전이 남긴 키. 업그레이드 직후 같은 알림을 다시 보내지 않도록 읽기만 한다.
		public static string SentToAll(Int64 wraparoundTicks, string milestone) =>
			$"IdKeeper/SnowflakeWraparoundAlert/{Tag}/{wraparoundTicks}/{milestone}";
	}

	public static class ClockSkew
	{
		private const string Tag = "{ClockSkew}";

		// Alloc/Renew 처리가 끝난 뒤 EVAL 밖에서만 쓰므로 {AllocatedId}와 슬롯을 공유할 필요가
		// 없다 (AuditLog와 같은 선례).
		// All 인덱스를 두지 않는다: 관리 화면은 AllocatedId 행에서 이미 requester 목록을 갖고
		// 있어 requester별 직접 조회로 충분하고, 요청 경로에 SCAN 선례도 없다.
		public static string Entry(string requester) => $"IdKeeper/ClockSkew/{Tag}/{requester}";

		// 관측 대상 requester 인덱스. 엔트리는 TTL로 사라지지만 SET 멤버는 남으므로
		// 조회 시 실제로 존재하는 엔트리만 남기고 정리한다(ClockSkewRepository.GetAllAsync).
		// 인덱스가 필요한 이유: 거부된 클라이언트는 노드 Id를 받지 못해 AllocatedId 쪽에서
		// requester를 역추적할 수 없다 — 정작 가장 급한 대상이 조회에서 빠진다.
		public static string All => $"IdKeeper/ClockSkew/{Tag}/All";
	}

	public static class CredentialSettings
	{
		private const string Tag = "{CredentialSettings}";

		public static string Entry(string userId) => $"IdKeeper/CredentialSettings/{Tag}/{userId}";
		public static string DiscordConfiguredUserIds =>
			$"IdKeeper/CredentialSettings/{Tag}/DiscordConfiguredUserIds";
	}

	/// <summary>이 리포지토리의 모든 키가 갖는 프리픽스.</summary>
	public const string KeyPrefix = "IdKeeper/";

	/// <summary>export/import 도구가 이 리포지토리(공유 Redis 인스턴스)에 속한 모든 키를 한정하는 패턴.</summary>
	public const string AllKeysPattern = $"{KeyPrefix}*";
}
