using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace DriveForge.Tests;

public sealed class ImagingIdentityTests
{
	private static string Method(string name)
	{
		string code = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Recovery.cs"));
		int start = code.IndexOf(name + "(object sender", StringComparison.Ordinal);
		Assert.True(start > 0, name + " not found");
		int next = code.IndexOf("\n\tprivate ", start + 10, StringComparison.Ordinal);
		return code.Substring(start, next > 0 ? next - start : code.Length - start);
	}

	[Fact]
	public void WholeDiskImagingChecksTheListedDiskAfterTheLastDialogAndBeforeTheFirstRead()
	{
		string m = Method("CreateWholeDiskImage_Click");
		int confirm = m.IndexOf("RfImgWholeConfirm", StringComparison.Ordinal);
		int verify = m.IndexOf("VerifyTargetDiskUnchangedAsync(src)", StringComparison.Ordinal);
		int read = m.IndexOf("CreateWholeDiskImage(diskNumber", StringComparison.Ordinal);
		Assert.True(confirm > 0 && verify > confirm && read > verify, "identity check must sit between the confirmation and the read");
		Assert.Contains("PhysicalDiskOfVolume(letter) != diskNumber", m);
	}

	[Fact]
	public void VolumeImagingPinsThePartitionBeforeTheDialogsAndComparesAfterThem()
	{
		string m = Method("CreateImage_Click");
		int pin = m.IndexOf("var pinned = await PartitionIdentityAsync(letter)", StringComparison.Ordinal);
		int dialog = m.IndexOf("SaveFileDialog", StringComparison.Ordinal);
		int compare = m.IndexOf("await PartitionIdentityAsync(letter) != was", StringComparison.Ordinal);
		int read = m.IndexOf("CreateDiskImage(letter", StringComparison.Ordinal);
		Assert.True(pin > 0 && dialog > pin && compare > dialog && read > compare);
	}

	[Theory]
	[InlineData("RecoverButton_Click")]
	[InlineData("RecoverZip_Click")]
	public void RecoveryChecksTheScannedVolumeBeforeTouchingAnything(string handler)
	{
		string m = Method(handler);
		Assert.Contains("ScannedVolumeStillThereAsync()", m);
		Assert.True(m.IndexOf("ScannedVolumeStillThereAsync", StringComparison.Ordinal) < m.IndexOf("FolderBrowserDialog", StringComparison.Ordinal) || handler == "RecoverZip_Click");
	}

	[Fact]
	public void EveryLetterBasedScanRecordsThePartitionItScanned()
	{
		string code = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Recovery.cs"));
		Assert.Equal(3, Regex.Matches(code, @"_scannedVolume = await PartitionIdentityAsync\(letter\)").Count);
		Assert.True(Regex.Matches(code, @"_scannedVolume = null").Count >= 3, "image and session loads must clear the pinned volume");
	}
}
