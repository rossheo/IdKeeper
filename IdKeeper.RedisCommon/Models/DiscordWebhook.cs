namespace IdKeeper.Database.Redis.Models;

/// <summary>복호화된 Discord 웹훅. URL은 비밀 값이므로 로그나 화면에 남기지 않는다.</summary>
public sealed record DiscordWebhook(string UserId, string Url);
