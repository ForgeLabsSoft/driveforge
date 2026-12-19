using System.Linq;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// The speed test writes 64 MB onto a drive LETTER. A letter can be reassigned to another physical disk after the row was
/// read, so the letter that is written to must be the one just checked, not one looked up again from the cached row.
/// </summary>
public sealed class SpeedTestTargetTests
{
	private static string Body(string name) =>
		SourceModel.Methods().Single(m => m.Name == name).Method.ToString();

	[Fact]
	public void TheLetterIsCheckedAgainstTheDiskBeforeAnythingIsWritten()
	{
		string run = Body("RunSpeedTestAsync");
		int identity = run.IndexOf("PartitionIdentityAsync(", System.StringComparison.Ordinal);
		int unchanged = run.IndexOf("VerifyTargetDiskUnchangedAsync(", System.StringComparison.Ordinal);
		int measure = run.IndexOf("MeasureDiskSpeed(", System.StringComparison.Ordinal);
		Assert.True(identity >= 0 && unchanged >= 0 && measure >= 0, "the speed test no longer checks the letter and the disk before measuring");
		Assert.True(identity < measure && unchanged < measure, "the checks must come BEFORE the write, not after it");
		Assert.Contains(".Disk != disk.Number", run);
	}

	[Fact]
	public void TheBenchmarkWritesToTheLetterItWasGivenAndDoesNotLookOneUp()
	{
		string measure = Body("MeasureDiskSpeed");
		Assert.DoesNotContain("DriveLetters", measure);
		Assert.Contains("char? letter", measure);
	}
}
