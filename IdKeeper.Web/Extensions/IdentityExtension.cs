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

	/// <summary>
	/// 비밀번호를 바꾸고 기존 로그인 세션을 끊는다. 비밀번호와 SecurityStamp를 한 번에 저장하므로
	/// 비밀번호만 바뀌고 세션이 남는 중간 상태가 없다.
	/// </summary>
	/// <param name="clearLockout">잠금도 함께 푼다.</param>
	public static Task<IdentityResult> ResetPasswordAsync(
		this UserManager<IdentityUser> userManager,
		IdentityUser user,
		string password,
		bool clearLockout) =>
		userManager.UpdateWithRetryAsync(user, u =>
		{
			u.PasswordHash = userManager.PasswordHasher.HashPassword(u, password);
			if (clearLockout)
			{
				u.LockoutEnd = null;
				u.AccessFailedCount = 0;
			}
			return userManager.UpdateSecurityStampAsync(u);
		});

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
