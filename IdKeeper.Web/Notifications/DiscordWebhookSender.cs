using IdKeeper.Database.Redis.Models;
using IdKeeper.Database.Redis.Repositories;
using OpenTelemetry;

namespace IdKeeper.Web.Notifications;

/// <summary>
/// Discord 웹훅 전송을 한곳에서 처리한다. 전송 실패는 로그로 남기고 예외를 던지지 않으므로,
/// 한 사용자의 실패가 나머지 사용자의 알림이나 호출한 쪽의 흐름을 막지 않는다.
/// </summary>
public sealed class DiscordWebhookSender(
	ILogger<DiscordWebhookSender> logger,
	CredentialSettingsRepository credentialSettingsRepository,
	IHttpClientFactory httpClientFactory)
{
	/// <summary>웹훅을 설정한 모든 사용자에게 보내고, 전송에 성공한 개수를 반환한다.</summary>
	/// <param name="source">로그에서 어떤 알림인지 구분하는 이름.</param>
	public async Task<Int32> BroadcastAsync(
		string source, string message, CancellationToken cancellationToken = default)
	{
		List<DiscordWebhook> webhooks =
			await credentialSettingsRepository.GetAllDiscordWebhooksAsync(cancellationToken);
		if (webhooks.Count == 0)
		{
			logger.LogWarning("{Source}: no Discord webhook is configured.", source);
			return 0;
		}

		Int32 sentCount = 0;
		foreach (DiscordWebhook webhook in webhooks)
		{
			if (await SendAsync(source, webhook, message, cancellationToken))
			{
				sentCount++;
			}
		}
		return sentCount;
	}

	/// <summary>한 사용자에게 보내고 성공 여부를 반환한다.</summary>
	public async Task<bool> SendAsync(
		string source, DiscordWebhook webhook, string message, CancellationToken cancellationToken = default)
	{
		try
		{
			using HttpResponseMessage response = await PostAsync(webhook.Url, message, cancellationToken);
			if (response.IsSuccessStatusCode)
			{
				return true;
			}

			logger.LogWarning("{Source}: Discord webhook of user {UserId} responded with {StatusCode}.",
				source, webhook.UserId, response.StatusCode);
		}
		catch (Exception ex)
		{
			logger.LogError(ex, "{Source}: Failed to send a Discord webhook of user {UserId}.",
				source, webhook.UserId);
		}
		return false;
	}

	// 웹훅 URL은 그 자체로 메시지를 보낼 수 있는 비밀 값이라 추적 스팬(url.full)에 남기지 않는다.
	// HTTP 클라이언트 로그는 Program.cs에서 끈다. 이 범위 안에서는 OpenTelemetry 로그도 수집되지
	// 않으므로 전송만 감싸고, 결과는 호출한 쪽에서 기록한다.
	private async Task<HttpResponseMessage> PostAsync(
		string url, string message, CancellationToken cancellationToken)
	{
		HttpClient client = httpClientFactory.CreateClient(nameof(DiscordWebhookSender));
		using (SuppressInstrumentationScope.Begin())
		{
			return await client.PostAsJsonAsync(url, new { content = message }, cancellationToken);
		}
	}
}
