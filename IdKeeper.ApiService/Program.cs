using Asp.Versioning;
using Asp.Versioning.ApiExplorer;
using FluentValidation;
using FluentValidation.AspNetCore;
using IdKeeper.ApiService.AuthorizationFilters;
using IdKeeper.ApiService.ClockSkew;
using IdKeeper.ApiService.Caching;
using IdKeeper.ApiService.Metrics;
using IdKeeper.ApiService.Settings;
using IdKeeper.ApiService.Transformers;
using IdKeeper.Common.Constants;
using IdKeeper.Common.Exceptions;
using IdKeeper.Common.Extensions;
using IdKeeper.Database.Redis.Extensions;
using IdKeeper.Database.Redis.Repositories;
using IdKeeper.Database.Redis.Startup;
using Microsoft.AspNetCore.HttpOverrides;
using TickerQ.DependencyInjection;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

// Seq(docker-compose·로컬 Aspire의 기본 수집기)는 연결 문자열이 있을 때만 붙인다 —
// 없으면(예: 외부 OTLP 수집기를 쓰는 배포) OTEL_EXPORTER_OTLP_* 설정만으로 전송한다.
if (!string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("seq")))
	builder.AddSeqEndpoint(connectionName: "seq");

builder.Services.AddProblemDetails(configure =>
{
	configure.CustomizeProblemDetails = context =>
	{
		context.ProblemDetails.Extensions.TryAdd("requestId", context.HttpContext.TraceIdentifier);
	};
});
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

builder.Services.AddSetting<IdKeeperSetting>();

builder.AddIdKeeperRedis();

// X-Forwarded-For 처리: 신뢰된 프록시(RFC 1918 사설 네트워크)의 헤더만 적용합니다.
// XApiKeyFilter는 이 미들웨어가 설정한 RemoteIpAddress만 읽습니다 (직접 파싱 금지).
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
	options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
	options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("10.0.0.0/8"));
	options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("172.16.0.0/12"));
	options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("192.168.0.0/16"));
});

builder.Services.AddControllers();

builder.Services.AddFluentValidationAutoValidation();
builder.Services.AddValidatorsFromAssemblyContaining<Program>();

builder.Services.AddScoped<XApiKeyFilter>();

builder.Services.AddSingleton<CidrCache>();
builder.Services.AddHostedService<CidrCacheRefreshService>();

builder.Services.AddSingleton<SnowflakeLayoutHolder>();

builder.Services.AddSingleton<ClockSkewPolicy>();

builder.Services.AddSingleton<IdKeeperMetrics>();
builder.Services.AddHostedService<NodeIdUsageService>();

// TickerQ.Caching.StackExchangeRedis(v10.4.0)는 도입하지 않는다: 패키지의 Redis 키에 해시태그가 없어
// 실제 hash-slot 샤딩 Redis Cluster에서 CROSSSLOT 위험이 있고, CronTicker 시딩(MigrateDefinedCronTickers)이
// 원자적이지 않아 다중 노드 동시 기동 시 오히려 중복 실행을 유발할 수 있다. 대신 각 Job이
// RedisLockFactory 기반 분산 락으로 다중 인스턴스 동시 실행(overlap)을 직접 방지한다
// (CleanupExpiredJob, CleanupAuditLogJob 참고). MaxConcurrency=1은 함수명별로 독립된 세마포어라
// 서로 다른 Job끼리는 영향을 주지 않는다.
builder.Services.AddTickerQ(opt => opt.ConfigureScheduler(scheduler => scheduler.MaxConcurrency = 1));

// OpenAPI는 AddApiVersioning().AddOpenApi()로 등록한다. Services.AddOpenApi()를 직접 부르면
// 문서가 하나만 생기고 API 버전을 알지 못한다 — 지금은 버전이 v1 하나뿐이고 GroupNameFormat이
// 만드는 그룹명이 우연히 기본 문서명 "v1"과 같아 동작하지만, v2를 추가하는 순간
// SwaggerUI가 가리키는 /openapi/v2.json이 404가 된다.
builder.Services.AddApiVersioning(options =>
{
	options.DefaultApiVersion = new(1);
	// AssumeDefaultVersionWhenUnspecified는 두지 않는다. 모든 컨트롤러가 [ApiVersion]을 명시하고
	// 라우트가 v{version:apiVersion} 세그먼트를 요구하므로 버전이 생략된 요청은 애초에 어떤
	// 라우트에도 매칭되지 않아, 이 설정은 발동할 여지가 없다.
	options.ReportApiVersions = true;
	options.ApiVersionReader = new UrlSegmentApiVersionReader();
})
.AddMvc()
.AddApiExplorer(options =>
{
	options.GroupNameFormat = "'v'VVV";
	options.SubstituteApiVersionInUrl = true;
})
.AddOpenApi(options =>
{
	// SwaggerUI 에서 X-API-Key 헤더 입력
	options.Document.AddDocumentTransformer<XApiKeyDocumentTransformer>();
});

if (builder.Environment.IsDevelopment())
{
	builder.Services.AddCors(options =>
	{
		options.AddDefaultPolicy(
			policy =>
			{
				policy
				.AllowAnyOrigin()
				.AllowAnyHeader()
				.AllowAnyMethod();
			});
	});
}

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

app.UseForwardedHeaders();
app.UseTickerQ();

if (app.Environment.IsDevelopment())
{
	app.UseDeveloperExceptionPage();

	app.UseCors();

	// API 버전마다 문서를 하나씩 생성한다 — 아래 SwaggerUI가 ApiVersionDescriptions를 돌며
	// /openapi/{group}.json을 가리키므로 버전이 늘어도 그대로 맞아떨어진다.
	app.MapOpenApi().WithDocumentPerVersion();

	app.UseSwaggerUI(options =>
	{
		IApiVersionDescriptionProvider provider =
			app.Services.GetRequiredService<IApiVersionDescriptionProvider>();

		foreach (ApiVersionDescription description in provider.ApiVersionDescriptions)
		{
			string group = description.GroupName;
			options.SwaggerEndpoint($"/openapi/{group}.json", group.ToUpperInvariant());
		}
	});
}
else
{
	app.UseExceptionHandler();
}

app.MapDefaultEndpoints();
app.MapControllers();

app.Run();