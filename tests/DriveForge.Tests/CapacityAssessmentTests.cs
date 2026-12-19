using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// What the capacity test says at the end, by inputs and outputs. These replace reading the source for a variable
/// name: they fail when the DECISION changes, and not when a local is renamed or the code moves.
/// </summary>
public sealed class CapacityAssessmentTests
{
	private const long GiB = 1024L * 1024 * 1024;

	[Fact]
	public void AWholeDriveThatReadBackIsGenuine() =>
		Assert.Equal(CapacityVerdict.Genuine, CapacityAssessment.Evaluate(false, false, 64 * GiB, 64 * GiB));

	[Fact]
	public void AMostlyFullDriveIsOnlyPartiallyChecked() =>
		// 4 GiB of free space on a 64 GiB stick: everything read back, but that is 6% of the claim.
		Assert.Equal(CapacityVerdict.GenuinePartial, CapacityAssessment.Evaluate(false, false, 4 * GiB, 64 * GiB));

	[Theory]
	[InlineData(89, false)]
	[InlineData(90, true)]
	[InlineData(91, true)]
	public void NinetyPercentOfTheClaimIsTheLine(int percent, bool wholeDrive) =>
		Assert.Equal(wholeDrive ? CapacityVerdict.Genuine : CapacityVerdict.GenuinePartial, CapacityAssessment.Evaluate(false, false, 100 * GiB / 100 * percent, 100 * GiB));

	[Fact]
	public void ADriveThatDidNotReadBackIsFakeWhateverWasCovered() =>
		Assert.Equal(CapacityVerdict.Fake, CapacityAssessment.Evaluate(false, true, 64 * GiB, 64 * GiB));

	[Fact]
	public void AStoppedTestConcludesNothingEvenIfItFoundAFault() =>
		Assert.Equal(CapacityVerdict.Stopped, CapacityAssessment.Evaluate(true, true, 1 * GiB, 64 * GiB));

	[Fact]
	public void ADriveWithNoKnownSizeIsNeverCalledWhole()
	{
		Assert.Equal(CapacityVerdict.GenuinePartial, CapacityAssessment.Evaluate(false, false, 8 * GiB, 0));
		Assert.False(CapacityAssessment.CoversWholeDrive(0, 0));
	}
}
