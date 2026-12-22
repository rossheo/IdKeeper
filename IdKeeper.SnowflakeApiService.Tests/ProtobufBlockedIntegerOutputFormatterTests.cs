using IdKeeper.SnowflakeApiService.Formatters;
using IdKeeper.SnowflakeApiService.Responses;
using IdKeeper.SnowflakeApiService.SegmentedIntegers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Formatters;
using Xunit;

namespace IdKeeper.SnowflakeApiService.Tests;

/// <summary>ID 발급 응답이 protobuf 본문으로 나가는 경로를 검증한다.</summary>
public sealed class ProtobufBlockedIntegerOutputFormatterTests
{
	[Fact]
	public async Task WritesIdsAsProtobuf()
	{
		// 한 틱 안에서 이어지다가 다음 틱으로 넘어가는 실제 발급 모양
		Int64[] ids = [1L << 40, (1L << 40) + 1, (1L << 40) + 2, 2L << 40, (2L << 40) + 1];
		using MemoryStream body = new();
		OutputFormatterWriteContext context = CreateContext(
			new SnowflakeIdResponseV1Alloc { Ids = ids }, body);
		ProtobufBlockedIntegerOutputFormatter formatter = new();

		Assert.True(formatter.CanWriteResult(context));
		await formatter.WriteAsync(context);

		Assert.Equal("application/x-protobuf", context.HttpContext.Response.ContentType);
		Assert.Equal(body.Length, context.HttpContext.Response.ContentLength);
		Assert.Equal(ids, BlockedInteger.Decode(Pb.BlockedInteger.Parser.ParseFrom(body.ToArray())));
	}

	/// <summary>다른 응답 형식은 JSON 등 다음 포매터가 처리하도록 넘겨야 한다.</summary>
	[Fact]
	public void IgnoresOtherResponseTypes()
		=> Assert.False(new ProtobufBlockedIntegerOutputFormatter()
			.CanWriteResult(CreateContext("text", Stream.Null)));

	private static OutputFormatterWriteContext CreateContext(object value, Stream body)
	{
		DefaultHttpContext httpContext = new();
		httpContext.Response.Body = body;
		return new(httpContext, (stream, encoding) => new StreamWriter(stream, encoding),
			value.GetType(), value)
		{
			ContentType = "application/x-protobuf",
		};
	}
}
