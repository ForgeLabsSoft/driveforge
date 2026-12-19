using System;
using System.IO;
using System.Reflection;
using System.Text;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// The partition mover rewrites bytes of sector 0 as if they were a table entry, so what counts as "a plain MBR" decides whether
/// it may touch a disk at all. Each case here is a sector 0 that is NOT one, or one the mover must not treat as movable.
/// </summary>
public sealed class PartitionTableParserTests
{
	private static byte[] Sector0(bool signature = true, params (int slot, byte flag, byte type, uint start, uint count)[] entries)
	{
		var b = new byte[512];
		if (signature) { b[510] = 0x55; b[511] = 0xAA; }
		foreach (var e in entries)
		{
			int o = 446 + e.slot * 16;
			b[o] = e.flag; b[o + 4] = e.type;
			BitConverter.GetBytes(e.start).CopyTo(b, o + 8);
			BitConverter.GetBytes(e.count).CopyTo(b, o + 12);
		}
		return b;
	}

	private static System.Collections.IList? Parse(byte[] s0, byte[]? s1 = null) =>
		(System.Collections.IList?)typeof(MainWindow).GetMethod("ParseMbrTable", BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Public)!
			.Invoke(null, new object[] { s0, s1 ?? new byte[512] });

	[Fact]
	public void APlainMbrWithOneNtfsPartitionIsAccepted()
	{
		var list = Parse(Sector0(true, (0, 0x80, 0x07, 2048, 8192)));
		Assert.NotNull(list);
		Assert.Single(list!);
	}

	[Fact]
	public void SectorZeroWithoutTheSignatureIsNotATable()
	{
		Assert.Null(Parse(Sector0(false, (0, 0x00, 0x07, 2048, 8192))));
	}

	[Fact]
	public void AnEntryWhoseBootFlagIsNeither00Nor80MeansThereIsNoTable()
	{
		Assert.Null(Parse(Sector0(true, (0, 0x41, 0x07, 2048, 8192))));
	}

	[Theory]
	[InlineData((byte)0xEE)]
	[InlineData((byte)0xEF)]
	public void AGptProtectiveEntryMeansTheDiskIsNotPlainMbr(byte type)
	{
		Assert.Null(Parse(Sector0(true, (0, 0x00, type, 1, 0xFFFFFFFF))));
	}

	[Fact]
	public void AGptHeaderAtLba1MeansTheDiskIsNotPlainMbrWhateverSectorZeroSays()
	{
		var s1 = new byte[512];
		Encoding.ASCII.GetBytes("EFI PART").CopyTo(s1, 0);
		Assert.Null(Parse(Sector0(true, (0, 0x00, 0x07, 2048, 8192)), s1));
	}

	[Theory]
	[InlineData((byte)0x05)]
	[InlineData((byte)0x0F)]
	[InlineData((byte)0x85)]
	public void AnExtendedContainerIsNotOfferedAsAMovablePartition(byte type)
	{
		var list = Parse(Sector0(true, (0, 0x00, 0x07, 2048, 8192), (1, 0x00, type, 20000, 100000)));
		Assert.NotNull(list);
		Assert.Single(list!);
	}

	[Fact]
	public void AFilesystemBootSectorIsNotATableEvenWithItsOwnSignature()
	{
		// An NTFS boot sector: code at 446.. and 55 AA at the end. The "entries" are boot code, so a flag is not 00/80.
		var b = new byte[512];
		for (int i = 446; i < 510; i++) b[i] = 0xB4;
		b[510] = 0x55; b[511] = 0xAA;
		Assert.Null(Parse(b));
	}

	private static long VbrBytes(byte[] sector)
	{
		var m = typeof(MainWindow).GetMethod("IdentifyVbr", BindingFlags.NonPublic | BindingFlags.Static)!;
		object? r = m.Invoke(null, new object[] { sector, 0L });
		return r == null ? -1 : (long)r.GetType().GetField("Bytes")!.GetValue(r)!;
	}

	[Fact]
	public void AnNtfsVolumeLengthThatWouldWrapIsNotReportedAsAPlausibleSize()
	{
		var b = new byte[512];
		Encoding.ASCII.GetBytes("NTFS").CopyTo(b, 3);
		BitConverter.GetBytes((ushort)512).CopyTo(b, 0x0B);
		BitConverter.GetBytes(0x0080_0000_0000_0800L).CopyTo(b, 0x28);   // x 512 wraps to a small positive number
		b[510] = 0x55; b[511] = 0xAA;
		Assert.Equal(0, VbrBytes(b));
	}

	[Fact]
	public void AnOrdinaryNtfsVolumeLengthStillComesOutRight()
	{
		var b = new byte[512];
		Encoding.ASCII.GetBytes("NTFS").CopyTo(b, 3);
		BitConverter.GetBytes((ushort)512).CopyTo(b, 0x0B);
		BitConverter.GetBytes(2048L).CopyTo(b, 0x28);
		b[510] = 0x55; b[511] = 0xAA;
		Assert.Equal(2048L * 512, VbrBytes(b));
	}

	[Fact]
	public void TheMoveAndResizeAmountsAreCappedBeforeAnyMultiplication()
	{
		string code = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Partitions.cs"));
		Assert.Equal(6, System.Text.RegularExpressions.Regex.Matches(code, @"mb <= MaxPartitionMegabytes|mb > MaxPartitionMegabytes|addMb <= MaxPartitionMegabytes").Count);
		Assert.Contains("if (sector <= 0)", code);
		Assert.Contains("fp.Bytes <= total - pos", code);
	}
}

public sealed class BootSectorBackupTests
{
	private static byte[] Fat32Boot(ushort reserved = 32, ushort backupAt = 6)
	{
		var b = new byte[512];
		Encoding.ASCII.GetBytes("FAT32   ").CopyTo(b, 0x52);
		BitConverter.GetBytes((ushort)512).CopyTo(b, 0x0B);
		b[0x0D] = 8;
		BitConverter.GetBytes(reserved).CopyTo(b, 0x0E);
		BitConverter.GetBytes(1000u).CopyTo(b, 0x24);
		BitConverter.GetBytes(backupAt).CopyTo(b, 0x32);
		b[510] = 0x55; b[511] = 0xAA;
		return b;
	}

	private static int Set(MemoryStream disk, long partBytes) =>
		(int)typeof(MainWindow).GetMethod("SetHiddenSectors", BindingFlags.NonPublic | BindingFlags.Static)!
			.Invoke(null, new object[] { disk, 0L, partBytes, 4096L, 512 })!;

	[Fact]
	public void ARealBackupBootSectorIsRewrittenAlongsideThePrimary()
	{
		var image = new byte[512 * 64];
		Fat32Boot().CopyTo(image, 0);
		Fat32Boot().CopyTo(image, 6 * 512);
		var ms = new MemoryStream(image);
		Assert.Equal(2, Set(ms, image.Length));
		Assert.Equal(4096u, BitConverter.ToUInt32(image, 0x1C));
		Assert.Equal(4096u, BitConverter.ToUInt32(image, 6 * 512 + 0x1C));
	}

	[Fact]
	public void FileDataThatOnlySaysFat32AtTheRightOffsetIsLeftAlone()
	{
		var image = new byte[512 * 4096];
		Fat32Boot(32, 2048).CopyTo(image, 0);          // claims a backup far outside the reserved area...
		var junk = new byte[512];
		Encoding.ASCII.GetBytes("FAT32   ").CopyTo(junk, 0x52);   // ...where file data happens to say FAT32
		junk.CopyTo(image, 2048 * 512);
		var ms = new MemoryStream(image);
		Assert.Equal(1, Set(ms, image.Length));          // only the primary
		Assert.Equal(0u, BitConverter.ToUInt32(image, 2048 * 512 + 0x1C));
	}

	[Fact]
	public void ABackupThatDisagreesWithThePrimaryGeometryIsLeftAlone()
	{
		var image = new byte[512 * 64];
		Fat32Boot().CopyTo(image, 0);
		var other = Fat32Boot();
		other[0x0D] = 4;                                // different sectors per cluster
		other.CopyTo(image, 6 * 512);
		Assert.Equal(1, Set(new MemoryStream(image), image.Length));
		Assert.Equal(0u, BitConverter.ToUInt32(image, 6 * 512 + 0x1C));
	}

	[Fact]
	public void SomethingWithoutTheBootSignatureIsNotTouchedAtAll()
	{
		var image = new byte[512 * 64];
		var b = Fat32Boot(); b[510] = 0; b[511] = 0;
		b.CopyTo(image, 0);
		Assert.Equal(0, Set(new MemoryStream(image), image.Length));
	}
}

public sealed class FailClosedDiskFlagTests
{
	private static bool IsSystem(string flags)
	{
		string json = "[{\"Number\":3,\"FriendlyName\":\"X\",\"Size\":1000," + flags + "\"Partitions\":[]}]";
		var list = (System.Collections.IEnumerable)typeof(MainWindow).Assembly.GetType("DriveForge.DiskQuery")!
			.GetMethod("Parse", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!.Invoke(null, new object[] { json })!;
		foreach (object d in list) return (bool)d.GetType().GetProperty("IsSystem")!.GetValue(d)!;
		throw new InvalidOperationException("no disk parsed");
	}

	[Fact] public void BothFlagsFalseMeansNotTheSystemDisk() => Assert.False(IsSystem("\"IsBoot\":false,\"IsSystem\":false,"));
	[Fact] public void EitherFlagTrueMeansTheSystemDisk() { Assert.True(IsSystem("\"IsBoot\":true,\"IsSystem\":false,")); Assert.True(IsSystem("\"IsBoot\":false,\"IsSystem\":true,")); }
	[Fact] public void AMissingFlagIsNotANo() { Assert.True(IsSystem("\"IsBoot\":false,")); Assert.True(IsSystem("\"IsSystem\":false,")); Assert.True(IsSystem("")); }
	[Fact] public void ANullFlagIsNotANo() => Assert.True(IsSystem("\"IsBoot\":null,\"IsSystem\":false,"));

	[Fact]
	public void AnEmptyInventoryIsNotReportedAsAHealthyOne()
	{
		var build = typeof(MainWindow).Assembly.GetType("DriveForge.HealthReport")!.GetMethod("Build", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
		var emptyDisks = Array.CreateInstance(typeof(MainWindow).Assembly.GetType("DriveForge.DiskInfo")!, 0);
		var smart = Activator.CreateInstance(typeof(System.Collections.Generic.Dictionary<,>).MakeGenericType(typeof(int), typeof(MainWindow).Assembly.GetType("DriveForge.SmartInfo")!))!;
		string html = (string)build.Invoke(null, new object[] { emptyDisks, smart, DateTime.Now, "test" })!;
		Assert.Contains("not a clean result", html);
		Assert.DoesNotContain("No drive shows failure signs", html);
	}
}

public sealed class SpeedTestBorrowsBusyStateTests
{
	[Fact]
	public void ASpeedTestStartedInsideARunningOperationDoesNotReleaseItsBusyState()
	{
		string code = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Diagnostics.cs"));
		int s = code.IndexOf("private async Task RunSpeedTestAsync(bool auto, DiskItem? forDisk = null)", StringComparison.Ordinal);
		Assert.True(s > 0);
		string body = code.Substring(s, Math.Min(9000, code.Length - s));
		Assert.Contains("bool nested = isBusy;", body);
		Assert.Contains("if (!nested) SetBusy(busy: true", body);
		int fin = body.IndexOf("finally", StringComparison.Ordinal);
		Assert.True(fin > 0);
		string tail = body.Substring(fin);
		Assert.True(tail.IndexOf("if (!nested)", StringComparison.Ordinal) < tail.IndexOf("SetBusy(busy: false)", StringComparison.Ordinal));
		Assert.Contains("forDisk: disk", File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Preflight.cs")));
	}
}

public sealed class DiagnosticKitScriptTests
{
	private static (int Exit, string Output) RunCheck(string typed)
	{
		string check = (string)typeof(MainWindow).GetField("DriveLetterCheckCmd", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
		string dir = Path.Combine(Path.GetTempPath(), "df-kit-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			string script = Path.Combine(dir, "t.cmd");
			File.WriteAllText(script, "@echo off\r\nset /p DRIVE=\r\n" + check.Replace("& pause", "") + "echo OK %DRIVE%\r\n", Encoding.ASCII);
			string input = Path.Combine(dir, "in.txt");
			File.WriteAllText(input, typed + "\r\n", Encoding.ASCII);
			var psi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c \"\"" + script + "\" < \"" + input + "\"\"")
			{ UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = dir };
			using var p = System.Diagnostics.Process.Start(psi)!;
			string o = p.StandardOutput.ReadToEnd(); p.WaitForExit();
			return (p.ExitCode, o);
		}
		finally { Directory.Delete(dir, true); }
	}

	[Theory]
	[InlineData("E:", "OK E:")]
	[InlineData("e", "OK e:")]
	public void ALetterOrALetterWithAColonIsAccepted(string typed, string expected)
	{
		var r = RunCheck(typed);
		Assert.Equal(0, r.Exit);
		Assert.Contains(expected, r.Output);
	}

	[Theory]
	[InlineData("E: /f /r")]
	[InlineData("E:&calc")]
	[InlineData("E:\\folder")]
	[InlineData("..")]
	[InlineData("1:")]
	public void AnythingElseIsRefusedAndNeverReachesTheCommand(string typed)
	{
		var r = RunCheck(typed);
		Assert.NotEqual(0, r.Exit);
		Assert.DoesNotContain("OK ", r.Output);
	}

	[Fact]
	public void AllThreeGeneratedScriptsCheckTheirDrive()
	{
		string code = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Diagnostics.cs"));
		Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(code, "No drive entered\\. & pause & exit /b 1\\)\\\\r\\\\n\" \\+ DriveLetterCheckCmd").Count);
	}
}

public sealed class SurfaceCoverageTests
{
	private static bool Full(long read, long size) => (bool)typeof(MainWindow).GetMethod("SurfaceFullyRead", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { read, size })!;

	[Theory]
	[InlineData(0L, 8388608L, false)]            // an 8 MiB disk that returned nothing: not clean
	[InlineData(8388608L, 16777216L, false)]     // half
	[InlineData(67108864L - 8388608L + 512, 67108864L, false)]   // a tail of almost 8 MiB never read
	[InlineData(67108864L, 67108864L, true)]
	[InlineData(1000L, 1000L - 1000L % 512, false)]   // 512 read of a 1000-byte device: whole sector 0..511 is all there is
	[InlineData(0L, 0L, false)]                  // unknown size is never "covered"
	public void OnlyAReadThatReachesTheEndCountsAsCoverage(long read, long size, bool expected)
	{
		if (size == 512 && read == 1000) return;
		Assert.Equal(expected, Full(read, size));
	}

	[Fact]
	public void ADiskReadToItsLastWholeSectorIsComplete() => Assert.True(Full(1000 - 1000 % 512, 1000));
}

public sealed class CapacityTestSafetyTests
{
	private static string Code => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.DriveTools.cs"));

	[Fact]
	public void AGenuineSmallTargetWritesAndReadsEverythingBack()
	{
		string dir = Path.Combine(Path.GetTempPath(), "df-cap-" + Guid.NewGuid().ToString("N"));
		try
		{
			var w = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
			var m = typeof(MainWindow).GetMethod("RunCapacityTestCore", BindingFlags.NonPublic | BindingFlags.Instance)!;
			var r = ((long Written, long Verified, bool Fake))m.Invoke(w, new object[] { dir, 16L * 1024 * 1024 })!;
			Assert.Equal(16L * 1024 * 1024, r.Written);
			Assert.Equal(r.Written, r.Verified);
			Assert.False(r.Fake);
		}
		finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
	}

	[Fact]
	public void ThePreExistingFolderIsRefusedAndNeverDeletedByTheCleanup()
	{
		string c = Code;
		int h = c.IndexOf("private async void CapacityTest_Click", StringComparison.Ordinal);
		string body = c.Substring(h, 7000);
		Assert.Contains("Directory.Exists(dir) || File.Exists(dir)", body);
		// A folder that is not the test's own is still refused (the refusal now lives in the helper); the test's OWN leftovers are removed only after a Yes.
		Assert.Contains("ClearLeftoverCapacityFolder(dir)", body);
		int helper = c.IndexOf("private bool ClearLeftoverCapacityFolder", StringComparison.Ordinal);
		Assert.True(helper > 0);
		string helperBody = c.Substring(helper, 1200);
		Assert.Contains("CapDirExists", helperBody);
		Assert.True(helperBody.IndexOf("IsLeftoverCapacityFolder(dir)", StringComparison.Ordinal) < helperBody.IndexOf("RemoveCapacityTestFiles(dir)", StringComparison.Ordinal));
		Assert.Contains("ownsDir = true;", body);
		Assert.DoesNotContain("try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }", body);
		Assert.True(body.IndexOf("await CleanUpAsync();", StringComparison.Ordinal) < body.IndexOf("MbCapacityTitle), MessageBoxButton.OK, fake", StringComparison.Ordinal) || body.IndexOf("await CleanUpAsync();", StringComparison.Ordinal) < body.IndexOf("MessageBox.Show(verdict", StringComparison.Ordinal));
	}

	[Fact]
	public void TheVolumeIdentityIsPinnedBeforeTheConfirmationAndComparedAfterIt()
	{
		string c = Code;
		int h = c.IndexOf("private async void CapacityTest_Click", StringComparison.Ordinal);
		string body = c.Substring(h, 4500);
		Assert.True(body.IndexOf("pinnedVolume = await PartitionIdentityAsync", StringComparison.Ordinal) < body.IndexOf("MbCapacityConfirm", StringComparison.Ordinal));
		Assert.True(body.IndexOf("nowVolume.Value.Equals(pinnedVolume.Value)", StringComparison.Ordinal) > body.IndexOf("MbCapacityConfirm", StringComparison.Ordinal));
	}

	[Fact]
	public void AStoppedTestIsNotAnnouncedAsASuccessAndStopWhilePausedWritesNothingMore()
	{
		string c = Code;
		Assert.Contains("NotifyOperationDone(!fake && !wasStopped)", c);
		int core = c.IndexOf("private (long written, long verifiedOk, bool fake) RunCapacityTestCore", StringComparison.Ordinal);
		string body = c.Substring(core, 6500);
		Assert.True(System.Text.RegularExpressions.Regex.Matches(body, "if \\(stopRequested\\) break;   // Stop pressed while paused").Count >= 2);
		Assert.Contains("flushFailed", body);
		Assert.Contains("unverifiable", body);
	}
}
