using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using System.Security.Claims;

namespace IdKeeper.Web.Components.Account
{
	// This is a server-side AuthenticationStateProvider that revalidates the security stamp for the
	// connected user at every SessionValidationInterval while an interactive circuit is connected.
	internal sealed class IdentityRevalidatingAuthenticationStateProvider(
			ILoggerFactory loggerFactory,
			IServiceScopeFactory scopeFactory,
			IOptions<IdentityOptions> options)
		: RevalidatingServerAuthenticationStateProvider(loggerFactory)
	{
		/// <summary>
		/// 열린 화면(회로)과 로그인 쿠키(Program.cs)가 함께 쓰는 재검증 주기. 관리자가 계정을 잠그거나
		/// 역할을 바꾸면 SecurityStamp가 바뀌고, 기존 세션은 이 주기 안에 끊긴다.
		/// </summary>
		public static readonly TimeSpan SessionValidationInterval = TimeSpan.FromSeconds(10);

		private readonly ILogger _logger =
			loggerFactory.CreateLogger<IdentityRevalidatingAuthenticationStateProvider>();

		protected override TimeSpan RevalidationInterval => SessionValidationInterval;

		protected override async Task<bool> ValidateAuthenticationStateAsync(
			AuthenticationState authenticationState, CancellationToken cancellationToken)
		{
			// Get the user manager from a new scope to ensure it fetches fresh data
			await using var scope = scopeFactory.CreateAsyncScope();
			var userManager = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
			try
			{
				return await ValidateSecurityStampAsync(userManager, authenticationState.User);
			}
			catch (Exception ex) when (ex is RedisException or TimeoutException)
			{
				// 예외를 그대로 두면 기반 클래스가 로그아웃 처리해, Redis가 잠깐 끊길 때마다 모든
				// 관리자의 화면이 닫힌다. 모든 관리 작업이 Redis를 거치므로 그동안 유지해도 할 수
				// 있는 일이 없고, 다음 주기에 다시 검증한다.
				_logger.LogWarning(ex, "Failed to revalidate the session. Retrying at the next interval.");
				return true;
			}
		}

		private async Task<bool> ValidateSecurityStampAsync(
			UserManager<IdentityUser> userManager, ClaimsPrincipal principal)
		{
			var user = await userManager.GetUserAsync(principal);
			if (user is null)
			{
				return false;
			}
			else if (!userManager.SupportsUserSecurityStamp)
			{
				return true;
			}
			else
			{
				var principalStamp = principal.FindFirstValue(
					options.Value.ClaimsIdentity.SecurityStampClaimType);
				var userStamp = await userManager.GetSecurityStampAsync(user);
				return principalStamp == userStamp;
			}
		}
	}
}
