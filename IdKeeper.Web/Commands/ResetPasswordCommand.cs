using IdKeeper.Common.Constants;
using IdKeeper.Database.Redis.Extensions;
using IdKeeper.Database.Redis.Identity;
using IdKeeper.Database.Redis.Repositories;
using IdKeeper.Web.Extensions;
using IdKeeper.Web.Settings;
using Microsoft.AspNetCore.Identity;

namespace IdKeeper.Web.Commands;

/// <summary>
/// 로그인할 수 있는 관리자가 없을 때 쓰는 비상용 명령. 실행 중인 Web 컨테이너 안에서
/// "dotnet IdKeeper.Web.dll reset-password &lt;UserName&gt;"로 실행한다. 웹 서버는 띄우지 않는다.
/// Redis 접속 정보를 가진 환경에서만 동작하므로 별도의 인증은 하지 않는다.
/// </summary>
public static class ResetPasswordCommand
{
	public const string Name = "reset-password";

	private const string AuditActor = "command-line";

	public static async Task<Int32> RunAsync(string[] args)
	{
		if (args is not [string userName])
		{
			await Console.Error.WriteLineAsync($"Usage: dotnet IdKeeper.Web.dll {Name} <UserName>");
			return 1;
		}

		try
		{
			return await ResetAsync(userName);
		}
		catch (Exception ex)
		{
			await Console.Error.WriteLineAsync($"Failed to reset the password: {ex.Message}");
			return 1;
		}
	}

	private static async Task<Int32> ResetAsync(string userName)
	{
		HostApplicationBuilder builder = Host.CreateApplicationBuilder();
		// Redis 연결 로그에 임시 비밀번호가 묻히지 않게 한다. 실패는 예외 메시지로 출력한다.
		builder.Logging.ClearProviders();
		builder.AddIdKeeperRedis();
		builder.Services.AddIdentityCore<IdentityUser>().AddUserStore<IdentityUserStore>();

		using IHost host = builder.Build();
		await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
		UserManager<IdentityUser> userManager =
			scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();

		IdentityUser? user = await userManager.FindByNameAsync(userName);
		if (user is null)
		{
			await Console.Error.WriteLineAsync($"User not found: {userName}");
			return 1;
		}

		string password = TemporaryPassword.Generate();
		IdentityResult result = await userManager.ResetPasswordAsync(user, password, clearLockout: true);
		if (!result.Succeeded)
		{
			string errors = string.Join(", ", result.Errors.Select(e => e.Description));
			await Console.Error.WriteLineAsync($"Failed to reset the password: {errors}");
			return 1;
		}

		// 비밀번호는 이미 바뀌었으므로, 이후 단계가 실패해도 반드시 출력한다.
		Console.WriteLine($"Temporary password for {user.UserName}: {password}");
		Console.WriteLine("The lockout was cleared. Log in and change the password immediately.");

		try
		{
			await scope.ServiceProvider.GetRequiredService<AuditLogRepository>().AppendAsync(
				AuditLogAction.UserPasswordReset, AuditActor, requester: user.UserName);
		}
		catch (Exception ex)
		{
			await Console.Error.WriteLineAsync($"Failed to write the audit log: {ex.Message}");
		}
		return 0;
	}
}
