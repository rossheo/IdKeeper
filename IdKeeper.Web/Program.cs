using IdKeeper.Common.Constants;
using IdKeeper.Common.Extensions;
using IdKeeper.Database.Redis;
using IdKeeper.Database.Redis.Extensions;
using IdKeeper.Database.Redis.Identity;
using IdKeeper.Database.Redis.Repositories;
using IdKeeper.Database.Redis.Startup;
using IdKeeper.Web.Commands;
using IdKeeper.Web.Components;
using IdKeeper.Web.Components.Account;
using IdKeeper.Web.Endpoints;
using IdKeeper.Web.HostedServices;
using IdKeeper.Web.Jobs;
using IdKeeper.Web.Notifications;
using IdKeeper.Web.Settings;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.StackExchangeRedis;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using MudBlazor.Services;
using StackExchange.Redis;
using TickerQ.DependencyInjection;

if (args is [ResetPasswordCommand.Name, .. string[] commandArgs])
{
	return await ResetPasswordCommand.RunAsync(commandArgs);
}

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

// Seq(docker-compose·로컬 Aspire의 기본 수집기)는 연결 문자열이 있을 때만 붙인다 —
// 없으면(예: 외부 OTLP 수집기를 쓰는 배포) OTEL_EXPORTER_OTLP_* 설정만으로 전송한다.
if (!string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("seq")))
	builder.AddSeqEndpoint(connectionName: "seq");

builder.AddIdKeeperRedis();

builder.Services.AddSetting<RedisBackupSetting>();
builder.Services.AddSingleton<RedisBackupDiskGate>();
builder.Services.AddSingleton<RedisBackupMonitor>();
builder.Services.AddSingleton<RedisBackupJob>();
builder.Services.AddSingleton<RedisBackupAlertJob>();
builder.Services.AddSingleton<RedisBackupExportAlertJob>();
builder.Services.AddSingleton<CredentialSettingsRepository>();
// 기본 HTTP 로그에는 요청 주소가 그대로 남는데, 웹훅 URL은 비밀 값이므로 로그를 끈다.
builder.Services.AddHttpClient(nameof(DiscordWebhookSender)).RemoveAllLoggers();
builder.Services.AddSingleton<DiscordWebhookSender>();
builder.Services.AddSingleton<CapacityAlertJob>();
builder.Services.AddSingleton<XApiKeyExpiryAlertJob>();
builder.Services.AddSingleton<SnowflakeWraparoundAlertJob>();
builder.Services.AddSingleton<ClockSkewAlertJob>();
builder.Services.AddTickerQ();

// Data Protection 키를 Redis에 영속화 (컨테이너 재시작 시 키 유실 방지).
// IConnectionMultiplexer는 builder.Build() 이후 실제 컨테이너에서 지연 해석해야
// Aspire가 등록한 싱글톤과 별도의 커넥션이 생기지 않는다(IConfigureOptions로 지연).
builder.Services.AddDataProtection()
	.SetApplicationName("IdKeeper.Web");
builder.Services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(sp =>
{
	IConnectionMultiplexer multiplexer = sp.GetRequiredService<IConnectionMultiplexer>();
	RedisXmlRepository repository = new(() => multiplexer.GetDatabase(), RedisKeyNames.DataProtection.Keys);
	return new ConfigureOptions<KeyManagementOptions>(options => options.XmlRepository = repository);
});

builder.Services.AddMudServices();

builder.Services.AddRazorComponents()
	.AddInteractiveServerComponents();

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddSingleton<LastAdministratorGuard>();
builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();
builder.Services.AddScoped<CircuitHandler, SignedOutCircuitHandler>();

builder.Services.AddAuthentication(options =>
	{
		options.DefaultScheme = IdentityConstants.ApplicationScheme;
		options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
	})
	.AddIdentityCookies();

builder.Services.AddIdentityCore<IdentityUser>(options =>
{
	options.SignIn.RequireConfirmedAccount = false;
	options.SignIn.RequireConfirmedEmail = false;
	options.Stores.SchemaVersion = IdentitySchemaVersions.Version3;

	options.Password.RequiredLength = 10;
	options.Password.RequireNonAlphanumeric = false;
	options.Password.RequireLowercase = false;
	options.Password.RequireUppercase = false;
	options.Password.RequireDigit = false;

	options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
	options.Lockout.MaxFailedAccessAttempts = 5;
	options.Lockout.AllowedForNewUsers = true;

	options.User.RequireUniqueEmail = true;
})
	.AddRoles<IdentityRole>()
	.AddUserStore<IdentityUserStore>()
	.AddRoleStore<IdentityRoleStore>()
	.AddSignInManager()
	.AddDefaultTokenProviders();

builder.Services.Configure<SecurityStampValidatorOptions>(options =>
	options.ValidationInterval = IdentityRevalidatingAuthenticationStateProvider.SessionValidationInterval);

builder.Services.AddAuthorization();

builder.Services.AddSingleton<IEmailSender<IdentityUser>, IdentityNoOpEmailSender>();

builder.Services.AddHostedService<RedisSeedHostedService>();

builder.Services.AddSingleton<SnowflakeLayoutHolder>();

WebApplication app = builder.Build();
VersionConstant.Logging(app.Logger);

// SnowflakeLayoutHolder는 Redis 접근이 필요해 SnowflakeConstant.EnsureValid()의 정적 호출을
// 여기(app.Build() 이후, DI 준비 시점)로 대체한다. 값은 프로세스 생명주기 동안 고정 —
// 변경 후 반영하려면 재시작이 필요하다(/snowflakelayout 페이지 경고 참고).
await using (AsyncServiceScope snowflakeLayoutScope = app.Services.CreateAsyncScope())
{
	SnowflakeLayoutRepository snowflakeLayoutRepository =
		snowflakeLayoutScope.ServiceProvider.GetRequiredService<SnowflakeLayoutRepository>();
	SnowflakeLayout snowflakeLayout = await RedisStartupRetry.ExecuteAsync(
		() => snowflakeLayoutRepository.GetAsync(), app.Logger, "Load snowflake layout");
	snowflakeLayout.EnsureValid();
	snowflakeLayoutScope.ServiceProvider.GetRequiredService<SnowflakeLayoutHolder>()
		.Initialize(snowflakeLayout);
}

if (!app.Environment.IsDevelopment())
{
	app.UseExceptionHandler("/Error", createScopeForErrors: true);
	app.UseHsts();
}
else
{
	app.UseDeveloperExceptionPage();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

if (app.Configuration.GetValue<bool>("UseHttpsRedirection"))
{
	app.UseHttpsRedirection();
}

app.UseAuthentication();
app.UseAuthorization();

// 브라우저 Accept-Language(=OS 언어 설정)에 맞춰 날짜 형식·달력 표기를 정한다.
// Blazor Server 회로는 연결 요청 시점의 CurrentCulture를 그대로 이어받는다.
// 국가 지정 문화권과 언어 중립 문화권을 함께 둔다. Chrome 일본어는 "ja"만 보내는 등
// 중립 문화권만 오는 경우가 있고, "de-AT" 같은 미등록 지역은 부모("de")로 대체된다.
string[] supportedCultures =
[
	"ko-KR", "ko",
	"en-US", "en",
	"ja-JP", "ja",
	"zh-CN", "zh-Hans",
	"zh-TW", "zh-Hant",
	"de-DE", "de",
	"fr-FR", "fr",
	"es-ES", "es",
];
app.UseRequestLocalization(new RequestLocalizationOptions()
	.SetDefaultCulture(supportedCultures[0])
	.AddSupportedCultures(supportedCultures)
	.AddSupportedUICultures(supportedCultures));

app.UseAntiforgery();

app.UseTickerQ();

app.MapStaticAssets();

app.MapDefaultEndpoints();

app.MapRazorComponents<App>()
	.AddInteractiveServerRenderMode();

// Add additional endpoints required by the Identity /Account Razor components.
app.MapAdditionalIdentityEndpoints();

app.MapRedisBackupEndpoints();

app.Run();
return 0;
