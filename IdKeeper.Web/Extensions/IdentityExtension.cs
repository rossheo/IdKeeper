using Microsoft.AspNetCore.Identity;

namespace IdKeeper.Web.Extensions;

public static class IdentityExtension
{
	private const Int32 MaxUpdateAttempts = 5;

	/// <summary>
	/// 로그인 시도 등 다른 저장과 겹쳐 ConcurrencyFailure가 나면 사용자를 다시 읽어 재시도한다.
	/// update는 여러 번 실행될 수 있으므로 반복해도 결과가 같아야 한다.
	/// </summary>
	public static async Task<IdentityResult> UpdateWithRetryAsync(
		this UserManager<IdentityUser> userManager,
		IdentityUser user,
		Func<IdentityUser, Task<IdentityResult>> update)
	{
		IdentityResult result = await update(user);
		for (Int32 attempt = 1; attempt < MaxUpdateAttempts && IsConcurrencyFailure(result); ++attempt)
		{
			IdentityUser? latest = await userManager.FindByIdAsync(user.Id);
			if (latest is null)
			{
				return result;
			}

			result = await update(latest);
		}

		return result;
	}

	private static bool IsConcurrencyFailure(IdentityResult result) =>
		result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure));

	public static async Task<IdentityResult> AssignRoleAsync(
		this UserManager<IdentityUser> userManager,
		IdentityUser user,
		string role)
	{
		HashSet<string> roles = [.. await userManager.GetRolesAsync(user)];
		if (!roles.Contains(role))
		{
			var result = await userManager.AddToRoleAsync(user, role);
			if (!result.Succeeded)
			{
				return result;
			}
		}

		return await userManager.RemoveFromRolesAsync(user, [.. roles.Except([role])]);
	}
}
