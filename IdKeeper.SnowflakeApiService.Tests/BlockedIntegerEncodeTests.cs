using Blocked.Integers;
using Google.Protobuf;
using Xunit;
using BlockCase = Blocked.Integers.BlockedInteger.Types.Block.BlockOneofOneofCase;
using PbBlock = Blocked.Integers.BlockedInteger.Types.Block;

namespace IdKeeper.SnowflakeApiService.Tests;

/// <summary>
/// 인코딩한 값이 그대로 복원되는지와, 입력 모양별로 어떤 블록이 만들어지는지 검증한다.
/// 응답을 받는 쪽은 이 저장소 밖에 있으므로 블록의 필드 값(전송 형식)도 함께 고정한다.
/// </summary>
public sealed class BlockedIntegerEncodeTests
{
	private const Int32 MaxBlockValues = 8192;

	[Fact]
	public void Empty_ProducesNoBlocks()
	{
		BlockedInteger proto = BlockedIntegers.Encode(ReadOnlySpan<Int64>.Empty);

		Assert.Empty(proto.Blocks);
		Assert.Empty(BlockedIntegers.Decode(proto));
	}

	// ── 전송 형식 ────────────────────────────────────────────────────────────────

	/// <summary>
	/// 블록 종류별로 만들어지는 필드 값을 고정한다. 인코더와 디코더를 같은 방식으로 잘못 바꾸면
	/// 왕복 테스트는 통과하지만, 외부 디코더는 다른 값을 읽게 된다.
	/// </summary>
	[Fact]
	public void WireFormat_IsFixedPerBlockType()
	{
		AssertSingleBlock([7, 7, 7], new PbBlock { Constant = new() { Value = 7, Count = 3 } });
		AssertSingleBlock([10, 7, 4],
			new PbBlock { Arithmetic = new() { First = 10, Step = -3, Count = 3 } });
		// 비트 i는 first + i + 1을 뜻한다: 101, 102, 103, 104, 105, 106, 163
		AssertSingleBlock([100, 101, 102, 103, 104, 105, 106, 163], new PbBlock
		{
			AscendingBitmap = new() { First = 100, Bits = 0b11_1111UL | (1UL << 62) }
		});
		AssertSingleBlock([100, 99, 98, 97, 96, 95, 94, 37], new PbBlock
		{
			DescendingBitmap = new() { First = 100, Bits = 0b11_1111UL | (1UL << 62) }
		});
		AssertSingleBlock([5, 5, 9, 100],
			new PbBlock { Ascending = new() { First = 5, Diffs = { 0, 4, 91 } } });
		AssertSingleBlock([100, 9, 5, 5],
			new PbBlock { Descending = new() { First = 100, Diffs = { 91, 4, 0 } } });
		AssertSingleBlock([0, 10, 19, 10],
			new PbBlock
			{
				DeltaOfDelta = new() { First = 0, FirstDelta = 10, DeltaOfDeltas = { -1, -18 } }
			});
		// reference는 최솟값과 최댓값의 중간이다.
		AssertSingleBlock([0, 1000, 200],
			new PbBlock { Delta = new() { Reference = 500, Deltas = { -500, 500, -300 } } });
	}

	/// <summary>직렬화된 바이트를 고정한다. proto의 필드 번호나 형식이 바뀌면 실패한다.</summary>
	[Theory]
	[InlineData(new Int64[] { 7, 7, 7 }, "0A060A04080E1003")]
	[InlineData(new Int64[] { 10, 7, 4 }, "0A081206081410051803")]
	[InlineData(new Int64[] { 5, 5, 9, 100 }, "0A092207080A120300045B")]
	[InlineData(new Int64[] { 100, 9, 5, 5 }, "0A0A320808C80112035B0400")]
	[InlineData(new Int64[] { 0, 10, 19, 10 }, "0A083A0610141A020123")]
	[InlineData(new Int64[] { 0, 1000, 200 }, "0A0D420B08E8071206E707E807D704")]
	public void SerializedBytes_AreFixed(Int64[] values, string expectedHex)
		=> Assert.Equal(expectedHex, Convert.ToHexString(BlockedIntegers.Encode(values).ToByteArray()));

	// ── 블록 선택 경계 ───────────────────────────────────────────────────────────

	[Fact]
	public void Bitmap_RequiresEightValuesWithinRange63()
	{
		Assert.Equal([BlockCase.Ascending], Cases([0, 1, 2, 3, 4, 5, 63]));
		Assert.Equal([BlockCase.AscendingBitmap], Cases([0, 1, 2, 3, 4, 5, 6, 63]));
		Assert.Equal([BlockCase.Ascending], Cases([0, 1, 2, 3, 4, 5, 6, 64]));
		// 같은 값이 섞이면 비트맵으로 표현할 수 없다.
		Assert.Equal([BlockCase.Ascending], Cases([0, 1, 2, 3, 4, 5, 6, 6, 63]));

		Assert.Equal([BlockCase.Descending], Cases([63, 5, 4, 3, 2, 1, 0]));
		Assert.Equal([BlockCase.DescendingBitmap], Cases([63, 6, 5, 4, 3, 2, 1, 0]));
		Assert.Equal([BlockCase.Descending], Cases([64, 6, 5, 4, 3, 2, 1, 0]));
	}

	[Fact]
	public void DeltaOfDelta_IsUsedUpTo63()
	{
		Assert.Equal([BlockCase.DeltaOfDelta], Cases([0, 31, -1]));
		Assert.Equal([BlockCase.Delta], Cases([0, 32, 0]));
	}

	[Fact]
	public void Delta_SplitsWhenRangeExceeds8191()
	{
		Assert.Equal([BlockCase.Delta], Cases([0, 8191, 100]));
		// 8192는 한 블록에 담을 수 없어 뒤의 값이 다음 블록으로 넘어간다.
		Assert.Equal([BlockCase.Ascending, BlockCase.Ascending], Cases([0, 8192, 100]));
	}

	[Theory]
	[InlineData(MaxBlockValues, 1)]
	[InlineData(MaxBlockValues + 1, 2)]
	[InlineData((MaxBlockValues * 2) + 1, 3)]
	public void BlockSize_IsLimitedTo8192(Int32 count, Int32 expectedBlocks)
	{
		Int64[] constant = new Int64[count];
		Int64[] arithmetic = [.. Enumerable.Range(0, count).Select(i => (Int64)i * 3)];
		Int64[] ascending = [.. Enumerable.Range(0, count).Select(i => (Int64)i * i)];
		Int64[] descending = [.. ascending.Reverse()];

		foreach (Int64[] values in new[] { constant, arithmetic, ascending, descending })
		{
			Assert.Equal(expectedBlocks, BlockedIntegers.Encode(values).Blocks.Count);
			BlockedIntegerAssert.RoundTrips(values);
		}
	}

	// ── 앞뒤 구간 분리 ───────────────────────────────────────────────────────────

	/// <summary>비단조 구간 앞의 같은 값·등차 구간은 5개부터 따로 분리한다.</summary>
	[Fact]
	public void Prefix_IsSplitFromFiveValues()
	{
		Assert.Equal([BlockCase.Constant, BlockCase.Delta], Cases([9, 9, 9, 9, 9, 500, 3, 700]));
		Assert.Equal([BlockCase.Delta], Cases([9, 9, 9, 9, 500, 3, 700]));

		Assert.Equal([BlockCase.Arithmetic, BlockCase.Delta], Cases([0, 2, 4, 6, 8, 500, 3, 700]));
		Assert.Equal([BlockCase.Delta], Cases([0, 2, 4, 6, 500, 3, 700]));
	}

	/// <summary>비단조 구간 뒤에 같은 값·등차가 5개 이어지면 그 앞에서 나눈다.</summary>
	[Fact]
	public void Suffix_IsSplitFromFiveValues()
	{
		Assert.Equal([BlockCase.Delta, BlockCase.Constant], Cases([500, 3, 700, 9, 9, 9, 9, 9]));
		Assert.Equal([BlockCase.Delta], Cases([500, 3, 700, 9, 9, 9, 9]));

		Assert.Equal([BlockCase.Delta, BlockCase.Arithmetic], Cases([500, 3, 700, 9, 11, 13, 15, 17]));
	}

	// ── 왕복 ─────────────────────────────────────────────────────────────────────

	/// <summary>작은 값으로 만들 수 있는 모든 순서를 검사해 구간 분리와 블록 선택의 조합을 덮는다.</summary>
	[Fact]
	public void RoundTrip_AllShortSequences()
	{
		// 100은 63을 넘는 변화를 만들어 DeltaOfDelta 대신 Delta가 선택되게 한다.
		Int64[] alphabet = [0, 1, 100];
		for (Int32 length = 1; length <= 9; ++length)
		{
			Int64[] values = new Int64[length];
			Int32 total = (Int32)Math.Pow(alphabet.Length, length);
			for (Int32 code = 0; code < total; ++code)
			{
				Int32 rest = code;
				for (Int32 i = 0; i < length; ++i)
				{
					values[i] = alphabet[rest % alphabet.Length];
					rest /= alphabet.Length;
				}
				BlockedIntegerAssert.RoundTrips(values);
			}
		}
	}

	/// <summary>Int64의 양 끝에서는 차이가 표현 범위를 넘어 되돌아간다. 그래도 값은 그대로여야 한다.</summary>
	[Fact]
	public void RoundTrip_AtInt64Limits()
	{
		BlockedIntegerAssert.RoundTrips([Int64.MinValue]);
		BlockedIntegerAssert.RoundTrips([Int64.MinValue, Int64.MaxValue]);
		BlockedIntegerAssert.RoundTrips([Int64.MaxValue, Int64.MinValue]);
		BlockedIntegerAssert.RoundTrips([Int64.MaxValue, Int64.MinValue, Int64.MaxValue, 0, -1]);
		// 최댓값을 넘어 최솟값으로 이어지는 등차수열
		BlockedIntegerAssert.RoundTrips(
			[Int64.MaxValue - 1, Int64.MaxValue, Int64.MinValue, Int64.MinValue + 1]);
	}

	/// <summary>
	/// 경계를 넘는 두 값 뒤에 등차 구간이 이어지면 앞의 두 값이 따로 나뉜다. 이때 만든 블록도
	/// 형식의 범위 제한을 지켜 검증을 통과해야 한다.
	/// </summary>
	[Fact]
	public void WrappingHeadBeforeRun_ProducesValidBlocks()
	{
		Int64 start = Int64.MinValue + 4;
		BlockedIntegerAssert.RoundTrips([
			Int64.MaxValue, Int64.MinValue + 1,
			start, start + 5, start + 10, start + 15, start + 20]);
		// 앞에 한 값만 남는 경우
		BlockedIntegerAssert.RoundTrips([
			Int64.MaxValue, start, start + 7, start + 14, start + 21, start + 28]);
	}

	/// <summary>여러 모양의 구간을 이어 붙인 무작위 입력. 실패하면 시드로 재현할 수 있다.</summary>
	[Theory]
	[MemberData(nameof(Seeds))]
	public void RoundTrip_RandomMixedSegments(Int32 seed)
	{
		Random random = new(seed);
		for (Int32 round = 0; round < 100; ++round)
		{
			List<Int64> values = [];
			Int32 segments = random.Next(1, 8);
			for (Int32 s = 0; s < segments; ++s)
			{
				AppendRandomSegment(random, values);
			}
			BlockedIntegerAssert.RoundTrips([.. values]);
		}
	}

	public static TheoryData<Int32> Seeds => [.. Enumerable.Range(1, 20)];

	private static void AppendRandomSegment(Random random, List<Int64> values)
	{
		Int64 current = random.Next(4) switch
		{
			0 => random.NextInt64(Int64.MinValue, Int64.MaxValue),
			1 => Int64.MaxValue - random.Next(20),
			2 => Int64.MinValue + random.Next(20),
			_ => random.Next(-10_000, 10_000),
		};
		Int32 length = random.Next(1, 40);
		Int32 kind = random.Next(6);
		Int64 step = random.Next(-70, 70);

		for (Int32 i = 0; i < length; ++i)
		{
			values.Add(current);
			Int64 delta = kind switch
			{
				0 => 0,
				1 => step,
				2 => random.Next(0, 10),
				3 => -random.Next(0, 10),
				4 => step + random.Next(-20, 20),
				_ => random.Next(-5_000, 5_000),
			};
			current = unchecked(current + delta);
		}
	}

	/// <summary>Span과 IEnumerable 오버로드는 같은 결과를 만들어야 한다.</summary>
	[Fact]
	public void SpanAndEnumerable_ProduceSameResult()
	{
		Int64[] values = [9, 9, 9, 9, 9, 500, 3, 700, 1, 2, 3, 4, 5, 6];

		Assert.Equal(
			BlockedIntegers.Encode(values.AsSpan()),
			BlockedIntegers.Encode(values.Select(v => v)));
		Assert.Throws<ArgumentNullException>(() => BlockedIntegers.Encode((IEnumerable<Int64>)null!));
	}

	/// <summary>빌려 쓰는 버퍼를 여러 스레드가 나눠 써도 서로의 값이 섞이지 않아야 한다.</summary>
	[Fact]
	public void ConcurrentEncode_DoesNotMixBuffers()
	{
		Parallel.For(0, 200, worker =>
		{
			Int64 first = (Int64)worker << 40;
			Int64[] values = [.. Enumerable.Range(0, 2000).Select(i => first + ((Int64)i * i))];
			Assert.Equal(values, BlockedIntegers.Decode(BlockedIntegers.Encode(values)));
		});
	}

	private static void AssertSingleBlock(Int64[] values, PbBlock expected)
	{
		Assert.Equal(expected, Assert.Single(BlockedIntegers.Encode(values).Blocks));
		BlockedIntegerAssert.RoundTrips(values);
	}

	private static BlockCase[] Cases(Int64[] values)
	{
		BlockedIntegerAssert.RoundTrips(values);
		return [.. BlockedIntegers.Encode(values).Blocks.Select(b => b.BlockOneofCase)];
	}
}

internal static class BlockedIntegerAssert
{
	/// <summary>직렬화까지 거친 결과가 원래 값과 같고, 인코더의 출력이 검증을 통과하는지 확인한다.</summary>
	public static void RoundTrips(Int64[] values)
	{
		BlockedInteger encoded = BlockedIntegers.Encode(values);
		BlockedInteger received = BlockedInteger.Parser.ParseFrom(encoded.ToByteArray());

		if (!values.SequenceEqual(BlockedIntegers.Decode(received)))
		{
			Assert.Fail($"복원한 값이 다르다: [{string.Join(", ", values)}]");
		}
		if (!BlockedIntegers.TryValidate(received, values.Length, out List<string> errors))
		{
			Assert.Fail($"{string.Join(" / ", errors)}: [{string.Join(", ", values)}]");
		}
	}
}
