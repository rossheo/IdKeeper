using IdKeeper.Database.Redis.Extensions;
using IdKeeper.Database.Redis.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using System.Security.Cryptography;

namespace IdKeeper.Database.Redis.Repositories;

public sealed class CredentialSettingsRepository(
	IConnectionMultiplexer multiplexer,
	IDataProtectionProvider dataProtectionProvider,
	ILogger<CredentialSettingsRepository> logger)
{
	private readonly IDataProtector _protector =
		dataProtectionProvider.CreateProtector("IdKeeper.CredentialSettings.DiscordWebhook");

	private IDatabase Db => multiplexer.GetDatabase();

	public async Task<CredentialSettings> GetAsync(string userId, CancellationToken cancellationToken = default)
	{
		HashEntry[] entries = await Db.HashGetAllAsync(RedisKeyNames.CredentialSettings.Entry(userId));
		if (entries.Length == 0)
		{
			return new CredentialSettings();
		}

		Dictionary<string, string> fields = entries.ToDictionary(e => (string)e.Name!, e => (string)e.Value!);
		return new CredentialSettings
		{
			DiscordWebhookConfigured = !string.IsNullOrEmpty(fields.GetValueOrDefault("DiscordWebhookUrlProtected")),
			LastSavedAtUtc = fields.GetValueOrDefault("LastSavedAtUtc").ToUtcDateTimeOrNull(),
		};
	}

	/// <summary>
	/// webhookUrl이 빈칸이면 기존 저장 값을 그대로 유지하며 아무 것도 쓰지 않는다("빈칸 = 기존 값 유지" UX).
	/// 값이 실제로 갱신될 때만 true를 반환한다.
	/// </summary>
	public async Task<bool> SetDiscordWebhookAsync(
		string userId, string? webhookUrl, CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(webhookUrl))
		{
			return false;
		}

		await Db.HashSetAsync(RedisKeyNames.CredentialSettings.Entry(userId),
		[
			new("DiscordWebhookUrlProtected", _protector.Protect(webhookUrl)),
			new("LastSavedAtUtc", DateTime.UtcNow.ToUnixSeconds()),
		]);
		await Db.SetAddAsync(RedisKeyNames.CredentialSettings.DiscordConfiguredUserIds, userId);
		return true;
	}

	/// <summary>
	/// Discord 웹훅 설정을 제거한다("빈칸 저장 = 기존 값 유지" UX라 SetDiscordWebhookAsync로는 지울 수
	/// 없어 별도 메서드로 분리). 이 해시에는 향후 다른 Credential 필드가 추가될 수 있어 Entry 키 전체가
	/// 아니라 Discord 관련 필드만 지운다. 이미 제거된 상태면 false를 반환한다.
	/// </summary>
	public async Task<bool> RemoveDiscordWebhookAsync(string userId, CancellationToken cancellationToken = default)
	{
		RedisKey entryKey = RedisKeyNames.CredentialSettings.Entry(userId);
		RedisValue existing = await Db.HashGetAsync(entryKey, "DiscordWebhookUrlProtected");
		if (existing.IsNullOrEmpty)
		{
			return false;
		}

		await Db.HashDeleteAsync(entryKey, ["DiscordWebhookUrlProtected", "LastSavedAtUtc"]);
		await Db.SetRemoveAsync(RedisKeyNames.CredentialSettings.DiscordConfiguredUserIds, userId);
		return true;
	}

	/// <summary>실제 웹훅 전송 시에만 사용한다. UI에는 절대 복호화 값을 노출하지 않는다.</summary>
	public async Task<string?> GetDiscordWebhookUrlAsync(string userId, CancellationToken cancellationToken = default)
	{
		RedisValue protectedValue = await Db.HashGetAsync(
			RedisKeyNames.CredentialSettings.Entry(userId), "DiscordWebhookUrlProtected");
		return protectedValue.IsNullOrEmpty ? null : _protector.Unprotect((string)protectedValue!);
	}

	/// <summary>Discord 웹훅을 설정한 모든 사용자의 복호화된 웹훅 URL 목록. 알림 발송 시에만 사용한다.</summary>
	public async Task<List<string>> GetAllDiscordWebhookUrlsAsync(CancellationToken cancellationToken = default) =>
		[.. (await GetAllDiscordWebhooksAsync(cancellationToken)).Select(webhook => webhook.Url)];

	/// <summary>
	/// Discord 웹훅을 설정한 사용자별 복호화된 웹훅. 탈퇴한 사용자와 복호화할 수 없는 웹훅은 제외해,
	/// 한 건의 문제로 나머지 사용자의 알림까지 막히지 않게 한다.
	/// </summary>
	public async Task<List<DiscordWebhook>> GetAllDiscordWebhooksAsync(CancellationToken cancellationToken = default)
	{
		RedisValue[] userIds = await Db.SetMembersAsync(RedisKeyNames.CredentialSettings.DiscordConfiguredUserIds);
		List<DiscordWebhook> webhooks = [];
		foreach (RedisValue member in userIds)
		{
			string userId = (string)member!;
			// 설정을 여기서 지우지는 않는다. 백업을 가져오는 중이라 사용자가 잠시 없는 것일 수 있다.
			if (!await Db.KeyExistsAsync(RedisKeyNames.Identity.User(userId)))
			{
				continue;
			}

			try
			{
				string? url = await GetDiscordWebhookUrlAsync(userId, cancellationToken);
				if (url is not null)
				{
					webhooks.Add(new DiscordWebhook(userId, url));
				}
			}
			catch (CryptographicException ex)
			{
				logger.LogError(ex,
					"Discord webhook of user {UserId} cannot be decrypted. The user must save it again.", userId);
			}
		}
		return webhooks;
	}
}
