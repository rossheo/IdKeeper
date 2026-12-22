using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace IdKeeper.Web.Components.Account;

/// <summary>
/// 로그인이 해제된 회로에서 오는 요청(버튼 클릭 등)을 서버에서 무시한다.
/// 페이지의 [Authorize]는 페이지를 열 때만 검사하므로, 이것이 없으면 계정이 잠기거나 역할이 바뀐 뒤에도
/// 이미 열어 둔 화면의 버튼이 그대로 동작한다. 화면 새로고침(NavMenu)은 브라우저가 따라야만 효과가
/// 있어 차단 수단이 되지 못한다.
/// </summary>
internal sealed class SignedOutCircuitHandler(AuthenticationStateProvider authenticationStateProvider) :
	CircuitHandler
{
	// 처음부터 비로그인인 회로(로그인 화면, Dashboard)는 막지 않는다.
	private bool _wasAuthenticated;

	public override async Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken) =>
		_wasAuthenticated = await IsAuthenticatedAsync();

	public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(
		Func<CircuitInboundActivityContext, Task> next) =>
		async context =>
		{
			if (_wasAuthenticated && !await IsAuthenticatedAsync())
			{
				return;
			}

			await next(context);
		};

	private async Task<bool> IsAuthenticatedAsync()
	{
		AuthenticationState state = await authenticationStateProvider.GetAuthenticationStateAsync();
		return state.User.Identity?.IsAuthenticated == true;
	}
}
