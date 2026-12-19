using Xunit;

namespace DriveForge.Tests;

/// <summary>Characterises the numbers UpdateProgressStats produced before they moved into ProgressMath.</summary>
public sealed class ProgressMathTests
{
	[Theory]
	[InlineData(0.0, 100.0, 40.0)]     // nothing copied: the bottom of the default copy band
	[InlineData(50.0, 100.0, 61.0)]    // halfway: 40 + 0.5 * 42
	[InlineData(100.0, 100.0, 82.0)]   // done: the top of the band
	[InlineData(150.0, 100.0, 82.0)]   // more than the total: the fraction is capped at 1
	public void TheDefaultBandIs40To82Percent(double done, double total, double expected) =>
		Assert.Equal(expected, ProgressMath.BarTarget(done, total, null, fullRange: false), 6);

	[Theory]
	[InlineData(0.0, 18.0)]
	[InlineData(0.5, 44.0)]            // the 18-70 band used while a clone copies
	[InlineData(1.0, 70.0)]
	public void AStageBandReplacesTheDefaultAndIsFilledInOrder(double frac, double expected) =>
		Assert.Equal(expected, ProgressMath.BarTarget(frac * 80.0, 80.0, (18.0, 70.0), fullRange: false), 6);

	[Fact]
	public void TheBandWinsOverFullRange() =>
		Assert.Equal(70.0, ProgressMath.BarTarget(80.0, 80.0, (18.0, 70.0), fullRange: true), 6);

	[Theory]
	[InlineData(25.0, 25.0)]
	[InlineData(50.0, 50.0)]
	[InlineData(100.0, 100.0)]
	public void FullRangeUsesTheWholeBar(double done, double expected) =>
		Assert.Equal(expected, ProgressMath.BarTarget(done, 100.0, null, fullRange: true), 6);

	[Fact]
	public void TheVerifyBandRunsFrom82To99()
	{
		Assert.Equal(82.0, ProgressMath.BarTarget(0.0, 60.0, (82.0, 99.0), false), 6);
		Assert.Equal(99.0, ProgressMath.BarTarget(60.0, 60.0, (82.0, 99.0), false), 6);
	}

	[Fact]
	public void TheEstimateGrowsOnlyWhenTheCopyOvertakesItAndTheTotalIsAGuess()
	{
		// 97% of an estimated 100 GiB copied: the ceiling moves to 12% ahead of the copy.
		Assert.Equal(97.0 * 1.12, ProgressMath.InflatedTotal(97.0, 100.0, fixedTotal: false, realByteProgress: false), 6);
		// Below 97% it stays.
		Assert.Equal(100.0, ProgressMath.InflatedTotal(96.9, 100.0, false, false));
		// A total that is a fact, not an estimate, never moves.
		Assert.Equal(100.0, ProgressMath.InflatedTotal(99.0, 100.0, fixedTotal: true, realByteProgress: false));
		Assert.Equal(100.0, ProgressMath.InflatedTotal(99.0, 100.0, fixedTotal: false, realByteProgress: true));
	}

	[Fact]
	public void ACompletedRunIsNeverInflated()
	{
		// done pinned to total means "finished": inflating there once rendered "100.0% (120.0 / 134.4 GiB)".
		Assert.Equal(120.0, ProgressMath.InflatedTotal(120.0, 120.0, false, false));
		Assert.Equal(120.0, ProgressMath.InflatedTotal(130.0, 120.0, false, false));
	}

	[Fact]
	public void ARepeatedUpdateDoesNotCompoundTheInflation()
	{
		double total = ProgressMath.InflatedTotal(98.0, 100.0, false, false);
		// the second call, with the copy still short of the new ceiling, leaves it alone
		Assert.Equal(total, ProgressMath.InflatedTotal(98.0, total, false, false), 6);
	}
}
