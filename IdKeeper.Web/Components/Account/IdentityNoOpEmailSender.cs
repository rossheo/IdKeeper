using Microsoft.AspNetCore.Identity;

namespace IdKeeper.Web.Components.Account
{
	// 메일을 보내지 않는다. 로그인에 이메일 인증을 요구하지 않으므로(Program.cs의 RequireConfirmed*)
	// 인증하지 않아도 사용할 수 있다. 이메일 변경은 확인 메일이 필요해 Manage/Email에서 막는다.
	internal sealed class IdentityNoOpEmailSender : IEmailSender<IdentityUser>
	{
		public Task SendConfirmationLinkAsync(IdentityUser user, string email, string confirmationLink) =>
			Task.CompletedTask;

		public Task SendPasswordResetLinkAsync(IdentityUser user, string email, string resetLink) =>
			Task.CompletedTask;

		public Task SendPasswordResetCodeAsync(IdentityUser user, string email, string resetCode) =>
			Task.CompletedTask;
	}
}
