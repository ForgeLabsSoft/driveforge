using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// How much room a WIM needs when applied to the restore's 64K-cluster NTFS. Measured on a real backup of this PC:
/// wimlib reported Total Bytes 213,863,795,792, Hard Link Bytes 18,425,699,236 and File Count 301,940; the old flat
/// 1.25x asked for 249.5 GiB and refused a 238.5 GiB disk the image fits on (a 134 GB .wim of a 215 GB install).
/// </summary>
public class WimApplySizeTests
{
	private const long Gib = 1024L * 1024 * 1024;

	[Fact]
	public void MeasuredBackup_FitsTheDiskItWasRefusedOn()
	{
		long need = MainWindow.WimApplyRequiredBytes(213_863_795_792, 18_425_699_236, 301_940);
		Assert.InRange(need, 200L * Gib, 205L * Gib);
		Assert.True(need < (long)(238.5 * Gib));
	}

	[Fact]
	public void WithoutTheExtraFigures_KeepsTheOldMargin() =>
		Assert.Equal((long)(100L * Gib * 1.25) + 512L * 1024 * 1024, MainWindow.WimApplyRequiredBytes(100L * Gib, 0, 0));

	[Fact]
	public void NeverAsksForLessThanTheDataItself()
	{
		long total = 100L * Gib;
		Assert.True(MainWindow.WimApplyRequiredBytes(total, 20L * Gib, 50_000) > total - 20L * Gib);
	}

	[Fact]
	public void NothingToApply_NeedsNothing() => Assert.Equal(0, MainWindow.WimApplyRequiredBytes(0, 0, 0));
}
