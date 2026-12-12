using System;
using System.IO;
using System.Linq;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// The diskpart scripts are sent to a system tool that can wipe a disk, so their exact text is pinned. The expected
/// strings are what the app sent before the scripts were gathered into <see cref="DiskpartScript"/>: this is a
/// refactor guard, not a new behaviour.
/// </summary>
public class DiskpartScriptTests
{
	[Fact]
	public void OnlineDisk_BringsTheDiskOnlineAndClearsReadOnly() =>
		Assert.Equal("select disk 3\r\nonline disk\r\nattributes disk clear readonly\r\nexit\r\n", DiskpartScript.OnlineDisk(3));

	[Fact]
	public void OfflineDisk_TakesTheDiskOffline() =>
		Assert.Equal("select disk 3\r\noffline disk\r\nexit\r\n", DiskpartScript.OfflineDisk(3));

	[Fact]
	public void CleanDisk_CleansOnlyTheNamedDisk() =>
		Assert.Equal("select disk 7\r\nclean\r\nexit\r\n", DiskpartScript.CleanDisk(7));

	[Fact]
	public void Rescan_NamesNoDisk() =>
		Assert.Equal("rescan\r\nexit\r\n", DiskpartScript.Rescan());

	[Fact]
	public void SetFirstPartitionActive_SelectsDiskThenPartitionOne() =>
		Assert.Equal("select disk 2\r\nselect partition 1\r\nactive\r\nexit\r\n", DiskpartScript.SetFirstPartitionActive(2));

	[Fact]
	public void DeleteVolumeOverride_NamesTheVolumeByLetter() =>
		Assert.Equal("select volume E\r\ndelete volume override\r\nexit\r\n", DiskpartScript.DeleteVolumeOverride('E'));

	[Theory]
	[InlineData("", "select disk 4\r\ncreate partition primary\r\nformat fs=ntfs quick label=DriveForge\r\nassign\r\nexit\r\n")]
	[InlineData(" size=2048", "select disk 4\r\ncreate partition primary size=2048\r\nformat fs=ntfs quick label=DriveForge\r\nassign\r\nexit\r\n")]
	public void CreateAndFormatPrimary_PutsTheSizeClauseBeforeTheFormat(string sizeClause, string expected) =>
		Assert.Equal(expected, DiskpartScript.CreateAndFormatPrimary(4, sizeClause, "ntfs", "DriveForge"));

	[Fact]
	public void FormatPartition_SelectsTheDiskAndPartitionFirst() =>
		Assert.Equal("select disk 1\r\nselect partition 2\r\nformat fs=fat32 quick label=USB\r\nassign\r\nexit\r\n",
			DiskpartScript.FormatPartition(1, 2, "fat32", "USB"));

	/// <summary>
	/// The point of the class: the scripts exist once. A copy pasted back into the window code would drift from
	/// the others, which is the situation this was written to end.
	/// </summary>
	[Fact]
	public void NoWindowCodeRepeatsAScriptThatDiskpartScriptOwns()
	{
		string[] owned =
		{
			@"online disk\r\nattributes disk clear readonly\r\nexit", @"offline disk\r\nexit", @"clean\r\nexit",
			@"""rescan\r\nexit", @"select partition 1\r\nactive\r\nexit", @"delete volume override\r\nexit",
			@"create partition primary{sizeClause}\r\nformat", @"create partition primary\r\nformat",
		};
		var offenders = Mw.MainWindowFiles
			.SelectMany(f => File.ReadAllLines(f).Select((line, i) => (File: Path.GetFileName(f), Line: i + 1, Text: line)))
			.Where(x => owned.Any(o => x.Text.Contains(o)))
			.Select(x => $"{x.File}:{x.Line}")
			.ToList();
		Assert.True(offenders.Count == 0, "Diskpart script text repeated outside DiskpartScript.cs at: " + string.Join(", ", offenders));
	}

	[Fact]
	public void ShrinkVolume_SelectsByLetterAndShrinksByTheAskedAmount() =>
		Assert.Equal("select volume E\r\nshrink desired=2048\r\nexit\r\n", DiskpartScript.ShrinkVolume('E', 2048));

	[Theory]
	[InlineData("extend")]
	[InlineData("extend size=512")]
	public void ExtendVolume_SelectsByLetterAndUsesTheGivenClause(string clause) =>
		Assert.Equal("select volume F\r\n" + clause + "\r\nexit\r\n", DiskpartScript.ExtendVolume('F', clause));

	/// <summary>The scripts the app sends for a volume or a disk's state are built here and nowhere else, so each is
	/// pinned by a test above. A copy pasted into a flow would escape those pins.</summary>
	[Fact]
	public void NoFlowBuildsTheseScriptsByHand()
	{
		string[] pinned = { "shrink desired=", "delete volume override", "attributes disk clear readonly\\r\\nexit", "offline disk\\r\\nexit", "\\r\\nextend" };
		var offenders = SourceModel.SourceFiles
			.Where(f => Path.GetFileName(f) != "DiskpartScript.cs")
			.SelectMany(f => File.ReadAllLines(f).Select((line, n) => (f, n: n + 1, line)))
			.Where(x => !x.line.TrimStart().StartsWith("//", StringComparison.Ordinal) && pinned.Any(p => x.line.Contains(p, StringComparison.Ordinal)))
			.Select(x => $"{Path.GetFileName(x.f)}:{x.n}")
			.ToList();
		Assert.True(offenders.Count == 0, "Use DiskpartScript for these, so DiskpartScriptTests pins them:\n  " + string.Join("\n  ", offenders));
	}
}
