using IdKeeper.Database.Redis.Identity;
using Microsoft.AspNetCore.Identity;

namespace IdKeeper.Web.Components.Account;

/// <summary>
/// 관리자 자격을 없애는 작업(잠금, 역할 변경, 계정 삭제) 뒤에도 로그인할 수 있는 관리자가 남게 한다.
/// 관리자가 하나도 없으면 화면으로는 복구할 수 없다.
/// 두 관리자가 동시에 서로를 강등하면 각자의 확인은 통과하므로, 확인과 변경을 한 번에 하나씩만
/// 실행한다. Web은 단일 인스턴스로만 운영하므로 프로세스 안의 잠금으로 충분하다.
/// </summary>
internal sealed class LastAdministratorGuard
{
	private readonly SemaphoreSlim _gate = new(1, 1);

	public async Task<IdentityResult> ExecuteAsync(
		UserManager<IdentityUser> userManager,
		IdentityUser target,
		Func<Task<IdentityResult>> removeAdministrator)
	{
		await _gate.WaitAsync();
		try
		{
			if (await userManager.IsInRoleAsync(target, Role.Administrator) &&
				!await HasOtherActiveAdministratorAsync(userManager, target))
			{
				return IdentityResult.Failed(new IdentityError
				{
					Code = "LastAdministrator",
					Description = "잠기지 않은 다른 관리자가 없습니다. 관리자가 최소 1명은 남아야 합니다.",
				});
			}

			return await removeAdministrator();
		}
		finally
		{
			_gate.Release();
		}
	}

	private static async Task<bool> HasOtherActiveAdministratorAsync(
		UserManager<IdentityUser> userManager, IdentityUser target)
	{
		foreach (IdentityUser administrator in await userManager.GetUsersInRoleAsync(Role.Administrator))
		{
			if (administrator.Id != target.Id && !await userManager.IsLockedOutAsync(administrator))
			{
				return true;
			}
		}
		return false;
	}
}
