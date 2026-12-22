using Google.Protobuf;
using IdKeeper.SnowflakeApiService.SegmentedIntegers;
using Xunit;
using PbBlock = Pb.BlockedInteger.Types.Block;

namespace IdKeeper.SnowflakeApiService.Tests;

/// <summary>페이지 단위 디코딩, 외부 입력 검증, 통계를 검증한다.</summary>
public sealed class BlockedIntegerDecodeTests
{
	private const Int32 MaxBlockValues = 8192;

	// 여덟 가지 블록이 모두 들어간다. 페이지 경계가 모든 블록의 중간을 지나게 한다.
	private static readonly PbBlock[] AllBlockTypes =
	[
		new() { Constant = new() { Value = 7, Count = 5 } },
		new() { Arithmetic = new() { First = 10, Step = -3, Count = 11 } },
		new() { AscendingBitmap = new() { First = 100, Bits = 0b1011_0110UL | (1UL << 62) } },
		new() { Ascending = new() { First = 5, Diffs = { 0, 4, 91, 1, 2 } } },
		new() { DescendingBitmap = new() { First = 100, Bits = 0b1011_0110UL | (1UL << 62) } },
		new() { Descending = new() { First = 100, Diffs = { 91, 4, 0, 1, 2 } } },
		new() { DeltaOfDelta = new() { First = 0, FirstDelta = 10, DeltaOfDeltas = { -1, -18, 5, 6 } } },
		new() { Delta = new() { Reference = 500, Deltas = { -500, 500, -300, 1, 2 } } },
	];

	private static readonly Int64[] AllBlockValues =
	[
		7, 7, 7, 7, 7,
		10, 7, 4, 1, -2, -5, -8, -11, -14, -17, -20,
		100, 102, 103, 105, 106, 108, 163,
		5, 5, 9, 100, 101, 103,
		100, 98, 97, 95, 94, 92, 37,
		100, 9, 5, 5, 4, 2,
		0, 10, 19, 10, 6, 8,
		0, 1000, 200, 501, 502,
	];

	/// <summary>손으로 계산한 값과 비교해, 인코더 없이도 디코더가 형식대로 읽는지 확인한다.</summary>
	[Fact]
	public void Decode_ReadsEveryBlockType()
	{
		Pb.BlockedInteger proto = Proto(AllBlockTypes);

		Assert.True(BlockedInteger.TryValidate(proto, out _));
		Assert.Equal(AllBlockValues, BlockedInteger.Decode(proto));
	}

	/// <summary>페이지 크기와 관계없이 전체 디코딩과 같은 값이 나와야 한다.</summary>
	[Fact]
	public void Pages_MatchFullDecode()
	{
		Pb.BlockedInteger proto = Proto(AllBlockTypes);

		for (Int32 pageSize = 1; pageSize <= AllBlockValues.Length + 1; ++pageSize)
		{
			Int64[][] expected = [.. AllBlockValues.Chunk(pageSize)];

			Assert.Equal(expected.Length, BlockedInteger.GetPageCount(proto, pageSize));
			Assert.Equal(expected, BlockedInteger.DecodePages(proto, pageSize));
			for (Int32 page = 0; page < expected.Length; ++page)
			{
				Assert.Equal(expected[page], BlockedInteger.DecodePage(proto, page, pageSize));
			}
			Assert.Empty(BlockedInteger.DecodePage(proto, expected.Length, pageSize));
		}
	}

	/// <summary>아주 큰 페이지 번호도 다른 범위 밖 번호처럼 빈 목록이어야 한다.</summary>
	[Theory]
	[InlineData(Int64.MaxValue, 1)]
	[InlineData(Int64.MaxValue, 100)]
	[InlineData(Int64.MaxValue / 100, 100)]
	// 곱하면 정확히 2^64이라, 넘침을 막지 않으면 첫 페이지가 나온다.
	[InlineData(1L << 62, 4)]
	public void DecodePage_HugeIndex_ReturnsEmpty(Int64 pageIndex, Int32 pageSize)
		=> Assert.Empty(BlockedInteger.DecodePage(Proto(AllBlockTypes), pageIndex, pageSize));

	[Fact]
	public void Pages_RejectInvalidArguments()
	{
		Pb.BlockedInteger proto = new();

		Assert.Equal(0, BlockedInteger.GetPageCount(proto, 10));
		Assert.Empty(BlockedInteger.DecodePages(proto, 10));
		Assert.Throws<ArgumentOutOfRangeException>(() => BlockedInteger.GetPageCount(proto, 0));
		Assert.Throws<ArgumentOutOfRangeException>(() => BlockedInteger.DecodePage(proto, -1, 10));
		Assert.Throws<ArgumentOutOfRangeException>(() => BlockedInteger.DecodePage(proto, 0, 0));
		// 열거를 시작하기 전에 바로 실패해야 한다.
		Assert.Throws<ArgumentOutOfRangeException>(() => { BlockedInteger.DecodePages(proto, 0); });
	}

	// ── 외부 입력 검증 ───────────────────────────────────────────────────────────

	/// <summary>형식이 허용하는 한계값은 통과하고, 하나라도 넘으면 거부해야 한다.</summary>
	[Fact]
	public void TryValidate_ChecksBlockLimits()
	{
		AssertValid(new() { Constant = new() { Count = 1 } });
		AssertValid(new() { Constant = new() { Count = MaxBlockValues } });
		AssertInvalid(new() { Constant = new() { Count = 0 } });
		AssertInvalid(new() { Constant = new() { Count = -1 } });
		AssertInvalid(new() { Constant = new() { Count = MaxBlockValues + 1 } });

		AssertValid(new() { Arithmetic = new() { Count = MaxBlockValues } });
		AssertInvalid(new() { Arithmetic = new() { Count = 0 } });
		AssertInvalid(new() { Arithmetic = new() { Count = MaxBlockValues + 1 } });

		AssertValid(new() { AscendingBitmap = new() { First = Int64.MaxValue - 63, Bits = 1UL << 62 } });
		AssertInvalid(new() { AscendingBitmap = new() { First = Int64.MaxValue - 62, Bits = 1UL << 62 } });
		AssertInvalid(new() { AscendingBitmap = new() { Bits = 1UL << 63 } });
		AssertValid(new() { DescendingBitmap = new() { First = Int64.MinValue + 63, Bits = 1UL << 62 } });
		AssertInvalid(new() { DescendingBitmap = new() { First = Int64.MinValue + 62, Bits = 1UL << 62 } });
		AssertInvalid(new() { DescendingBitmap = new() { Bits = 1UL << 63 } });

		UInt64[] maxDiffs = new UInt64[MaxBlockValues - 1];
		AssertValid(new() { Ascending = new() { Diffs = { maxDiffs } } });
		AssertInvalid(new() { Ascending = new() { Diffs = { maxDiffs, 0 } } });
		AssertValid(new() { Descending = new() { Diffs = { maxDiffs } } });
		AssertInvalid(new() { Descending = new() { Diffs = { maxDiffs, 0 } } });

		Int64[] maxDods = new Int64[MaxBlockValues - 2];
		AssertValid(new() { DeltaOfDelta = new() { DeltaOfDeltas = { maxDods } } });
		AssertInvalid(new() { DeltaOfDelta = new() { DeltaOfDeltas = { maxDods, 0 } } });
		AssertValid(new() { DeltaOfDelta = new() { DeltaOfDeltas = { 8191, -8191 } } });
		AssertInvalid(new() { DeltaOfDelta = new() { DeltaOfDeltas = { 8192 } } });
		AssertInvalid(new() { DeltaOfDelta = new() { DeltaOfDeltas = { Int64.MinValue } } });

		Int64[] maxDeltas = new Int64[MaxBlockValues];
		AssertValid(new() { Delta = new() { Deltas = { maxDeltas } } });
		AssertInvalid(new() { Delta = new() { Deltas = { maxDeltas, 0 } } });
		AssertInvalid(new() { Delta = new() });
		AssertValid(new() { Delta = new() { Deltas = { 0, 8191 } } });
		AssertInvalid(new() { Delta = new() { Deltas = { 0, 8192 } } });

		AssertInvalid(new());
	}

	/// <summary>
	/// 작은 메시지로 아주 많은 값을 만들게 하는 입력은 전체 개수 상한으로 막아야 한다.
	/// </summary>
	[Fact]
	public void TryValidate_LimitsTotalValues()
	{
		PbBlock block = new() { Constant = new() { Value = 1, Count = MaxBlockValues } };
		Pb.BlockedInteger proto = Proto(block, block);

		Assert.True(BlockedInteger.TryValidate(proto, MaxBlockValues * 2, out _));
		Assert.False(BlockedInteger.TryValidate(proto, (MaxBlockValues * 2) - 1, out List<string> errors));
		Assert.Single(errors);
		Assert.Throws<ArgumentOutOfRangeException>(() => BlockedInteger.TryValidate(proto, 0, out _));
	}

	/// <summary>문제가 있는 블록을 모두, 몇 번째 블록인지와 함께 알려야 한다.</summary>
	[Fact]
	public void TryValidate_ReportsEveryInvalidBlock()
	{
		PbBlock valid = new() { Constant = new() { Count = 1 } };

		Assert.False(BlockedInteger.TryValidate(
			Proto(new PbBlock(), valid, new PbBlock { Constant = new() }), out List<string> errors));
		Assert.Equal(2, errors.Count);
		Assert.Contains("Block[0]", errors[0]);
		Assert.Contains("Block[2]", errors[1]);
	}

	// ── 통계 ─────────────────────────────────────────────────────────────────────

	[Fact]
	public void Statistics_DescribeEncodedData()
	{
		Pb.BlockedInteger proto = Proto([.. AllBlockTypes, AllBlockTypes[0]]);
		BlockedInteger.CompressionStatistics statistics = BlockedInteger.GetCompressionStatistics(proto);

		Assert.Equal(AllBlockValues.Length + 5, statistics.TotalValues);
		Assert.Equal(statistics.TotalValues * sizeof(Int64), statistics.OriginalSize);
		Assert.Equal(proto.ToByteArray().Length, statistics.CompressedSize);
		Assert.Equal(9, statistics.BlockCount);
		Assert.Equal(2, statistics.BlockTypeDistribution["Constant"]);
		Assert.Equal(8, statistics.BlockTypeDistribution.Count);

		Assert.Equal(0.0, BlockedInteger.GetCompressionStatistics(new()).CompressionRatio);
	}

	private static void AssertValid(PbBlock block)
	{
		bool valid = BlockedInteger.TryValidate(Proto(block), out List<string> errors);
		Assert.True(valid, string.Join(" / ", errors));
	}

	private static void AssertInvalid(PbBlock block)
	{
		Assert.False(BlockedInteger.TryValidate(Proto(block), out List<string> errors));
		Assert.NotEmpty(errors);
	}

	private static Pb.BlockedInteger Proto(params PbBlock[] blocks) => new() { Blocks = { blocks } };
}
