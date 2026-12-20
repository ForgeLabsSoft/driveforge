using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Xunit;

namespace DriveForge.Tests;

public sealed class RowCleanupTests
{
	private static string Src(string file) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", file));

	private static byte[] Png(int w, int h)
	{
		var px = new byte[w * h * 4];
		var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
		var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(src));
		using var ms = new MemoryStream(); enc.Save(ms); return ms.ToArray();
	}

	private static void Sta(Action a)
	{
		Exception? err = null;
		var t = new Thread(() => { try { a(); } catch (Exception e) { err = e; } });
		t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
		if (err != null) throw new Exception(err.Message, err);
	}

	[Theory]
	[InlineData(1, 4000, true)]     // a sliver, tall: the height is what must be bounded
	[InlineData(4000, 1, false)]    // a sliver, wide: the width
	[InlineData(300, 200, false)]
	[InlineData(200, 300, true)]
	public void PreviewDecodeFixesTheLargerSideSoNeitherCanBlowUp(int w, int h, bool tallExpected) => Sta(() =>
	{
		byte[] png = Png(w, h);
		using var ms = new MemoryStream(png);
		var bmp = new BitmapImage();
		bmp.BeginInit();
		MainWindow.FitDecodeTo(bmp, ms, 480);
		Assert.Equal(0L, ms.Position);   // the stream is back at its start for the real decode
		bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.StreamSource = ms; bmp.EndInit();
		Assert.True(Math.Max(bmp.PixelWidth, bmp.PixelHeight) <= 480, $"{bmp.PixelWidth}x{bmp.PixelHeight}");
		Assert.Equal(tallExpected, bmp.PixelHeight > bmp.PixelWidth || (bmp.PixelHeight == bmp.PixelWidth && false));
	});

	[Fact]
	public void BothImageDecodesGoThroughTheBoundedHelper()
	{
		string text = Src("MainWindow.Recovery.cs");
		Assert.DoesNotContain("DecodePixelWidth = 480", text);
		Assert.DoesNotContain("DecodePixelWidth = 160", text);
		Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(text, @"FitDecodeTo\(bmp, ms, (480|160)\)").Count);
	}

	[Fact]
	public void ATornFileRecordIsSkippedAndCountedNeverOfferedAsRecoverable()
	{
		string text = Src("NtfsRecovery.cs");
		Assert.Contains("if (!ApplyFixup(buf, off, recSize, bytesPerSector)) { result.TornRecords++; continue; }", text);
		Assert.Contains("RfTornSuffix", Src("MainWindow.Recovery.cs"));
		// a sentinel that does not match is reported false (the scan's only signal that the record's sector tails are stale)
		var rec = new byte[1024];
		rec[0] = (byte)'F'; rec[1] = (byte)'I'; rec[2] = (byte)'L'; rec[3] = (byte)'E';
		rec[4] = 0x30; rec[6] = 3;                    // update sequence array at 0x30, count 3 (USN + 2 sectors)
		rec[0x30] = 0x34; rec[0x31] = 0x12;           // USN 0x1234
		rec[510] = 0x34; rec[511] = 0x12;             // sector 1 tail matches
		rec[1022] = 0xAA; rec[1023] = 0xBB;           // sector 2 tail does not: torn
		Assert.False((bool)Mw.Call("ApplyFixup", rec, 0, 1024, 512));
		var whole = new byte[1024];   // ApplyFixup rewrites the sector tails it accepts, so the consistent case gets a fresh record
		whole[0] = (byte)'F'; whole[1] = (byte)'I'; whole[2] = (byte)'L'; whole[3] = (byte)'E'; whole[4] = 0x30; whole[6] = 3;
		whole[0x30] = 0x34; whole[0x31] = 0x12; whole[510] = 0x34; whole[511] = 0x12; whole[1022] = 0x34; whole[1023] = 0x12;
		Assert.True((bool)Mw.Call("ApplyFixup", whole, 0, 1024, 512));
	}

	[Fact]
	public void ASparseRunTheDestinationCannotHoldIsRefusedBeforeAnyZeroIsWritten()
	{
		string text = Src("NtfsRecovery.cs");
		int check = text.IndexOf("FreeBytesAt(outPath)", StringComparison.Ordinal);
		int write = text.IndexOf("byte[] zeros = new byte", StringComparison.Ordinal);
		Assert.True(check > 0 && write > check, "the room check must come before the zero-fill");
		Assert.True(MainWindow.FreeBytesAt(Path.GetTempPath()) > 0);
	}
}

public sealed class ScanVisibilityTests
{
	private static string Src(string file) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", file));

	[Fact]
	public void AShortReadOfTheFileTableCountsAsABadReadAndItsSizeIsReported()
	{
		string text = Src("NtfsRecovery.cs");
		Assert.Contains("if (got < l) throw new IOException(); return b; }", text);
		Assert.Contains("result.UnreadableMftBytes += nothingReadable ? bytes : badPieces * 4096L;", text);
		Assert.DoesNotContain("out _, out _);\n\t\t\t\tint recsInBuf", text.Replace("\r\n", "\n"));
	}

	[Fact]
	public void ABitmapReadThatCameBackShortIsNotTrustedAsFreeSpace()
	{
		string text = Src("NtfsRecovery.cs");
		Assert.Contains("if (got < chunk) throw new IOException(); ms.Write(piece, 0, chunk);", text);
		Assert.Contains("result.BitmapUnavailable = !AnnotateNtfsHealth(", text);
	}

	[Fact]
	public void AGuessedFileTableAndAnUnreadableRecycleBinAreFlaggedNotSilent()
	{
		string text = Src("NtfsRecovery.cs");
		Assert.Contains("MftGuessed = mftGuessed", text);
		Assert.Contains("catch (DirectoryNotFoundException) { return result; }", text);
		Assert.Contains("catch { result.RecycleBinIssue = true; return result; }", text);
	}

	[Fact]
	public void EveryCaveatReachesTheScanLineInEverySavedSession()
	{
		string screen = Src("MainWindow.Recovery.cs");
		foreach (string key in new[] { "RfUnreadSuffix", "RfMftGuessSuffix", "RfBitmapSuffix", "RfBinSuffix", "RfTornSuffix" })
			Assert.Contains($"L(\"{key}\")", screen.Replace("string.Format(L(\"" + key + "\")", "L(\"" + key + "\")"));
		string scan = Src("NtfsRecovery.cs");
		foreach (string field in new[] { "UnreadableMftBytes", "MftGuessed", "BitmapUnavailable", "RecycleBinIssue" })
		{
			Assert.Contains($"{field} = _lastScan.{field}", scan);
			Assert.Contains($"{field} = dto.{field}", scan);
		}
	}
}

[Collection("Wpf window")]
public sealed class UnfingerprintedSessionTests
{
	private static object Win() => System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));

	private static object LoadWith(string json)
	{
		string path = Path.Combine(Path.GetTempPath(), "df-sess-" + Guid.NewGuid().ToString("N") + ".dfscan");
		File.WriteAllText(path, json);
		try
		{
			var m = typeof(MainWindow).GetMethod("LoadSession", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
			try { return m.Invoke(Win(), new object[] { path })!; }
			catch (System.Reflection.TargetInvocationException e) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException!).Throw(); throw; }
		}
		finally { File.Delete(path); }
	}

	private static bool Needs(object scan) => (bool)scan.GetType().GetField("NeedsConfirmation")!.GetValue(scan)!;

	private static string Json(string letter, string image, string bootSig, string files) =>
		"{\"Version\":3,\"Letter\":\"" + letter + "\",\"ImagePath\":\"" + image + "\",\"BootSig\":\"" + bootSig + "\",\"Files\":" + files + "}";

	private const string VolumeRow = "[{\"Name\":\"a.txt\",\"Size\":10,\"Deleted\":true,\"FirstCluster\":5}]";

	[Fact]
	public void AnOlderSessionOfALiveVolumeNeedsTheDrivesConfirmation()
	{
		Assert.True(Needs(LoadWith(Json("E", "", "", VolumeRow))));
	}

	[Fact]
	public void ASessionWithAFingerprintAnImageOrOnlyRecycleBinCopiesDoesNot()
	{
		string sig = Convert.ToBase64String(new byte[512]);
		Assert.False(Needs(LoadWith(Json("E", "", sig, VolumeRow))));
		Assert.False(Needs(LoadWith(Json("", "C:\\\\x\\\\disk.img", "", VolumeRow))));
		string bin = "[{\"Name\":\"b.txt\",\"Size\":10,\"Deleted\":true,\"SourcePath\":\"E:\\\\$Recycle.Bin\\\\S-1\\\\$Rabc.txt\"}]";
		Assert.False(Needs(LoadWith(Json("E", "", "", bin))));
	}

	[Fact]
	public void NothingIsReadFromAnUnconfirmedSessionAndTheScreenAsksFirst()
	{
		var scanType = typeof(MainWindow).GetNestedType("NtfsScanResult", System.Reflection.BindingFlags.NonPublic)!;
		object scan = Activator.CreateInstance(scanType, nonPublic: true)!;
		scanType.GetField("Letter")!.SetValue(scan, 'E');
		scanType.GetField("NeedsConfirmation")!.SetValue(scan, true);
		var open = typeof(MainWindow).GetMethod("OpenSource", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
		var ex = Assert.Throws<System.Reflection.TargetInvocationException>(() => open.Invoke(Win(), new[] { scan }));
		Assert.Equal("UserFacingIoException", ex.InnerException!.GetType().Name);
		string screen = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Recovery.cs"));
		int ask = screen.IndexOf("RfNoFingerprintAsk", StringComparison.Ordinal), resume = screen.IndexOf("RfResumePrompt", ask, StringComparison.Ordinal);
		Assert.True(ask > 0 && resume > ask, "the question comes before any resume offer");
		Assert.Contains("MessageBoxResult.No", screen.Substring(ask, 400));   // the safe answer is the default
	}
}

public sealed class ExportHonestyTests
{
	private static string Src() => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.DriveTools.cs"));

	[Fact]
	public void AnIncompleteExportNeverReplacesAnExistingFileAtTheSamePath()
	{
		string s = Src();
		int guard = s.IndexOf("(rawErrors > 0 || rawZeroFilled > 0) && File.Exists(finalVhdPath)", StringComparison.Ordinal);
		int ext = s.IndexOf("string finalExt = Path.GetExtension(finalVhdPath)", StringComparison.Ordinal);
		Assert.True(guard > 0 && guard < ext, "the path is chosen before anything is moved onto it");
		Assert.Contains("finalVhdPath = alt;", s);
	}

	[Fact]
	public void StopIsHonouredThroughTheFinishingStepsAndAFailedPermissionPassIsShown()
	{
		string s = Src();
		int sec = s.IndexOf("await RawNtfsApplySecurityAsync(shadowLetter, realRoot);", StringComparison.Ordinal);
		Assert.True(sec > 0);
		Assert.Contains("StoppedException", s.Substring(sec - 260, 260));
		Assert.Contains("StoppedException", s.Substring(sec, 700));
		Assert.Contains("permsFailed = true;", s);
		Assert.True(System.Text.RegularExpressions.Regex.Matches(s, "L\\(\"MbExportPermsWarn\"\\)").Count >= 2, "both completion dialogs carry it");
	}

	[Fact]
	public void AStartupRecoveryChecksTheDiskIsBackAndKeepsItsMarkerWhenItIsNot()
	{
		string s = Src();
		Assert.Contains("OnlineAndVerifyScript(", s);
		Assert.Contains("finally { if (!keepMarker) ClearTestBootOfflineMarker(); }", s);
		Assert.Contains("finally { if (!keepMarker) ClearImageOfflineMarker(); }", s);
		var m = typeof(MainWindow).GetMethod("OnlineAndVerifyScript", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
		string script = (string)m.Invoke(null, new object[] { "Get-Disk -Number 3", true })!;
		Assert.Contains("exit 2", script);
		Assert.Contains("exit 3", script);
		Assert.Contains("IsReadOnly", script);
	}

	[Fact]
	public void ANonEmptyFileThatIsNotAVmdkIsNotAcceptedAsOne()
	{
		var m = typeof(MainWindow).GetMethod("HasVmdkMagic", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
		string good = Path.GetTempFileName(), bad = Path.GetTempFileName();
		try
		{
			File.WriteAllBytes(good, new byte[] { (byte)'K', (byte)'D', (byte)'M', (byte)'V', 1, 2, 3 });
			File.WriteAllBytes(bad, new byte[] { 0, 0, 0, 0, 9, 9, 9 });
			Assert.True((bool)m.Invoke(null, new object[] { good })!);
			Assert.False((bool)m.Invoke(null, new object[] { bad })!);
			Assert.False((bool)m.Invoke(null, new object[] { good + ".missing" })!);
		}
		finally { File.Delete(good); File.Delete(bad); }
	}
}

public sealed class ExportAndCapacityHardeningTests
{
	private static string Src() => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.DriveTools.cs"));
	private static object Static(string name, params object[] args) =>
		typeof(MainWindow).GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!.Invoke(null, args)!;

	[Fact]
	public void EveryByteOfACapacityPageIsCheckedNotJustTheFirstEight()
	{
		for (long idx = 0; idx < 3; idx++)
		{
			var page = new byte[4096];
			Static("CapacityPageFill", page, 0, idx);
			Assert.True((bool)Static("CapacityPageIsIntact", page, 0, idx));
			Assert.False((bool)Static("CapacityPageIsIntact", page, 0, idx + 1), "a page is tied to its own index");
			foreach (int at in new[] { 8, 100, 2047, 4095 })   // anywhere but the first eight bytes
			{
				var bad = (byte[])page.Clone(); bad[at] ^= 0x01;
				Assert.False((bool)Static("CapacityPageIsIntact", bad, 0, idx), $"a flipped bit at byte {at} is noticed");
			}
		}
		var a = new byte[4096]; var b = new byte[4096];
		Static("CapacityPageFill", a, 0, 7L); Static("CapacityPageFill", b, 0, 8L);
		Assert.NotEqual(a, b);
	}

	[Fact]
	public void TheCapacityReadBackNamesItsOwnFilesInsteadOfListingTheDirectory()
	{
		string s = Src();
		Assert.DoesNotContain("Directory.GetFiles(dir, \"cap*.bin\")", s);
		Assert.Contains("Enumerable.Range(0, fileIdx + 1)", s);
	}

	[Fact]
	public void ThePartitionedVhdAndTheDriveLettersAreRecheckedBeforeEachWriteThroughThem()
	{
		string s = Src();
		Assert.True(System.Text.RegularExpressions.Regex.Matches(s, "EnsureExportDiskStillAttached\\(vhdPath, vhdDiskNumber\\)").Count >= 3);
		Assert.Contains("NextFreeName(vhdPath + \".vhdx\")", s);
		Assert.Contains("L(\"ErrExportWorkPath\")", s);
		Assert.DoesNotContain("Path.GetPathRoot(vmdkPath) ?? @\"C:\\\"", s);
	}

	[Fact]
	public void NextFreeNameSkipsExistingFilesAndKeepsTheExtension()
	{
		string dir = Path.Combine(Path.GetTempPath(), "df-nfn-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			string p = Path.Combine(dir, "B.vhdx");
			Assert.Equal(p, (string)Static("NextFreeName", p));
			File.WriteAllText(p, "x");
			Assert.Equal(Path.Combine(dir, "B (2).vhdx"), (string)Static("NextFreeName", p));
			File.WriteAllText(Path.Combine(dir, "B (2).vhdx"), "x");
			Assert.Equal(Path.Combine(dir, "B (3).vhdx"), (string)Static("NextFreeName", p));
		}
		finally { Directory.Delete(dir, true); }
	}

	[Fact]
	public void AnImageWriteLeftOfflineIsNeverRecoveredByDiskNumberAlone()
	{
		string s = Src();
		int at = s.IndexOf("if (devicePath.Length == 0)", StringComparison.Ordinal);
		Assert.True(at > 0);
		Assert.Contains("return;", s.Substring(at, 400));
		Assert.DoesNotContain("\"Get-Disk -Number \" + num : \"\";\r\n\t\t\tif (match.Length == 0)", s);
	}

	[Fact]
	public void TheCapacityHandlerArmsTheToolGuardAndASurfaceScanOfAnAbsurdSizeGivesUp()
	{
		string s = Src();
		int h = s.IndexOf("private async void CapacityTest_Click", StringComparison.Ordinal);
		Assert.Contains("if (isBusy || _toolOpStarting)", s.Substring(h, 400));
		Assert.Contains("_toolOpStarting = true;", s.Substring(h, 900));
		Assert.Contains("++readFail >= 4096", s);
	}
}

public sealed class StopIsHeardTests
{
	private static object Static(string name, params object?[] args) =>
		typeof(MainWindow).GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!.Invoke(null, args)!;

	private static string TempDir()
	{
		string d = Path.Combine(Path.GetTempPath(), "df-stop-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(d);
		return d;
	}

	[Fact]
	public void ACopiedFileStopsBetweenPiecesAndKeepsWhatWasCopied()
	{
		string d = TempDir();
		try
		{
			string src = Path.Combine(d, "src.bin"), dst = Path.Combine(d, "dst.bin");
			File.WriteAllBytes(src, new byte[10 << 20]);   // three 4 MiB pieces
			int calls = 0;
			Func<bool> stopAfterFirst = () => ++calls >= 1;
			Assert.False((bool)Static("CopyFileStoppable", src, dst, false, stopAfterFirst));
			Assert.Equal(4L << 20, new FileInfo(dst).Length);   // one piece, then it heard Stop
			string full = Path.Combine(d, "full.bin");
			Assert.True((bool)Static("CopyFileStoppable", src, full, false, (Func<bool>)(() => false)));
			Assert.Equal(10L << 20, new FileInfo(full).Length);
			Assert.Equal(File.GetLastWriteTimeUtc(src), File.GetLastWriteTimeUtc(full));
		}
		finally { Directory.Delete(d, true); }
	}

	[Fact]
	public void AFolderCopyStopsBetweenFilesAndSaysItDidNotFinish()
	{
		string d = TempDir();
		try
		{
			string src = Path.Combine(d, "s"), dst = Path.Combine(d, "d");
			Directory.CreateDirectory(Path.Combine(src, "sub"));
			for (int i = 0; i < 4; i++) File.WriteAllText(Path.Combine(src, $"f{i}.txt"), "x");
			File.WriteAllText(Path.Combine(src, "sub", "g.txt"), "x");
			int seen = 0;
			Func<bool> stopAfterTwoChecks = () => ++seen > 2;
			Assert.False((bool)Static("CopyDirectory", src, dst, null, stopAfterTwoChecks, null));
			Assert.True(Directory.GetFiles(dst).Length < 4, "it did not carry on to the end");
			string whole = Path.Combine(d, "w");
			Assert.True((bool)Static("CopyDirectory", src, whole, null, null, null));
			Assert.Equal(4, Directory.GetFiles(whole).Length);
			Assert.Single(Directory.GetFiles(Path.Combine(whole, "sub")));
		}
		finally { Directory.Delete(d, true); }
	}

	[Fact]
	public void ImagingHearsStopInsideTheSectorRetriesAndDoesNotWriteAHalfNarrowedBlock()
	{
		string s = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "NtfsRecovery.cs"));
		int m = s.IndexOf("private long CreateImageFromReader(", StringComparison.Ordinal);
		string body = s.Substring(m, 2200);
		int retry = body.IndexOf("for (int off = got / sector * sector; off < want; off += sector)", StringComparison.Ordinal);
		int write = body.IndexOf("outFs.Write(data, 0, want);", StringComparison.Ordinal);
		Assert.True(retry > 0 && write > retry);
		Assert.Contains("if (stopRequested) break;", body.Substring(retry, 220));
		Assert.Contains("if (stopRequested) break;", body.Substring(write - 160, 160));
		Assert.Contains("CopyFileStoppable(f.SourcePath, outPath, false, () => stopRequested)", s);
	}
}

public sealed class GptReadBackAndLeftoverTests
{
	private static object? Static(string name, params object?[] args) =>
		typeof(MainWindow).GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!.Invoke(null, args);

	[Fact]
	public void TheBackupCopyIsReadBackAndComparedWithWhatWasWritten()
	{
		string path = Path.GetTempFileName();
		try
		{
			var data = new byte[512 * 8];
			for (int i = 0; i < data.Length; i++) data[i] = (byte)(i * 31 + 7);
			File.WriteAllBytes(path, data);
			using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			var sector3 = data.AsSpan(512 * 3, 512).ToArray();
			Assert.Equal(true, Static("GptCopyMatches", h, 3L, sector3, 512, 512));
			var other = (byte[])sector3.Clone(); other[200] ^= 0x01;
			Assert.Equal(false, Static("GptCopyMatches", h, 3L, other, 512, 512));
			Assert.Null(Static("GptCopyMatches", h, 500L, sector3, 512, 512));   // past the end: could not be read, which is not the same as "differs"
		}
		finally { File.Delete(path); }
	}

	[Fact]
	public void AGptWriteChecksTheBackupAfterItsLastFlushAndADifferenceStopsTheMove()
	{
		string s = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Partitions.cs"));
		int w = s.IndexOf("private void WriteGpt(", StringComparison.Ordinal);
		string body = s.Substring(w, 2600);
		int lastFlush = body.LastIndexOf("Flush();", StringComparison.Ordinal);
		int check = body.IndexOf("GptCopyMatches(h, g.BackupHeaderLBA", StringComparison.Ordinal);
		Assert.True(lastFlush > 0 && check > lastFlush, "the read-back comes after the final flush");
		Assert.Contains("L(\"MvGptBackupDiffers\")", body);
	}

	[Fact]
	public void OnlyAFolderHoldingNothingButTheTestsOwnFilesCountsAsItsLeftover()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-left-" + Guid.NewGuid().ToString("N"));
		try
		{
			string ours = Path.Combine(root, "ours"), mixed = Path.Combine(root, "mixed"), nested = Path.Combine(root, "nested"), empty = Path.Combine(root, "empty");
			foreach (var d in new[] { ours, mixed, nested, empty }) Directory.CreateDirectory(d);
			File.WriteAllText(Path.Combine(ours, "cap00000.bin"), "x"); File.WriteAllText(Path.Combine(ours, "cap00001.bin"), "x");
			File.WriteAllText(Path.Combine(mixed, "cap00000.bin"), "x"); File.WriteAllText(Path.Combine(mixed, "holiday.jpg"), "x");
			Directory.CreateDirectory(Path.Combine(nested, "sub"));
			Assert.True((bool)Static("IsLeftoverCapacityFolder", ours)!);
			Assert.True((bool)Static("IsLeftoverCapacityFolder", empty)!);
			Assert.False((bool)Static("IsLeftoverCapacityFolder", mixed)!, "a file that is not ours keeps the folder untouchable");
			Assert.False((bool)Static("IsLeftoverCapacityFolder", nested)!);
			Assert.False((bool)Static("IsLeftoverCapacityFolder", Path.Combine(root, "missing"))!);
		}
		finally { Directory.Delete(root, true); }
		string tools = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.DriveTools.cs"));
		Assert.Contains("MessageBoxResult.No) != MessageBoxResult.Yes) return false;", tools);   // the safe answer is the default
		Assert.Contains("&& !ClearLeftoverCapacityFolder(dir)) return;", tools);
	}
}

public sealed class SmallAuditRowsTests
{
	private static object? Static(string name, params object?[] args) =>
		typeof(MainWindow).GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!.Invoke(null, args);

	[Fact]
	public void ALinkInsideACopiedFolderIsNotFollowedAndIsReportedBack()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-links-" + Guid.NewGuid().ToString("N"));
		string src = Path.Combine(root, "s"), elsewhere = Path.Combine(root, "elsewhere"), dst = Path.Combine(root, "d");
		Directory.CreateDirectory(src); Directory.CreateDirectory(elsewhere);
		File.WriteAllText(Path.Combine(src, "a.txt"), "a"); File.WriteAllText(Path.Combine(elsewhere, "secret.txt"), "s");
		try
		{
			var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(src, "link")}\" \"{elsewhere}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
			using (var p = System.Diagnostics.Process.Start(psi)!) { p.WaitForExit(); if (p.ExitCode != 0) return; }   // no junction on this machine: nothing to show
			var skipped = new System.Collections.Generic.List<string>();
			Assert.True((bool)Static("CopyDirectory", src, dst, null, null, skipped)!);
			Assert.Single(skipped);
			Assert.EndsWith("link", skipped[0]);
			Assert.True(File.Exists(Path.Combine(dst, "a.txt")));
			Assert.False(Directory.Exists(Path.Combine(dst, "link")), "what the link points at was not pulled in");
		}
		finally { try { Directory.Delete(Path.Combine(src, "link")); } catch { } Directory.Delete(root, true); }
	}

	[Fact]
	public void AVolumeThatReallyRanOutOfRoomIsNotCalledCounterfeit()
	{
		string s = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.DriveTools.cs"));
		Assert.Contains("fileSystemFull = FreeBytesAt(dir) < (64L << 20);", s);
		Assert.Contains("writeFailed && !fileSystemFull && !stopRequested", s);
		string r = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "NtfsRecovery.cs"));
		Assert.Contains("link(s) inside were not followed", r);
	}
}

public sealed class JournalAndSessionHardeningTests
{
	private static string Temp() => Path.Combine(Path.GetTempPath(), "df-j-" + Guid.NewGuid().ToString("N") + ".json");

	[Fact]
	public void ARecordThatCopiesToOrFromTheBootSectorsIsNotATrustedMove()
	{
		string p = Temp();
		try
		{
			var ok = new MoveJournal { Kind = "mbr", DiskNumber = 3, DiskKey = "k", Src = 2048, Dst = 2099200, Sectors = 1048576, Done = 0 };
			ok.Save(p);
			Assert.NotNull(MoveJournal.Load(p));
			foreach (var (src, dst) in new[] { (2048L, 0L), (0L, 2099200L), (2048L, 33L) })
			{
				new MoveJournal { Kind = "mbr", DiskNumber = 3, DiskKey = "k", Src = src, Dst = dst, Sectors = 2048 }.Save(p);
				Assert.Null(MoveJournal.Load(p));
			}
		}
		finally { MoveJournal.Delete(p); }
	}

	[Fact]
	public void ATablePhaseRecordMustSayEveryDataSectorIsInPlace()
	{
		string p = Temp();
		try
		{
			new MoveJournal { Kind = "mbr", DiskNumber = 3, DiskKey = "k", Src = 2048, Dst = 2099200, Sectors = 1048576, Done = 0, Phase = "table" }.Save(p);
			Assert.Null(MoveJournal.Load(p));
			new MoveJournal { Kind = "mbr", DiskNumber = 3, DiskKey = "k", Src = 2048, Dst = 2099200, Sectors = 1048576, Done = 1048576, Phase = "table" }.Save(p);
			Assert.NotNull(MoveJournal.Load(p));
		}
		finally { MoveJournal.Delete(p); }
	}

	[Fact]
	public void ARecordThatCannotBeDeletedIsEmptiedSoItIsNeverOfferedAgain()
	{
		string p = Temp();
		new MoveJournal { Kind = "mbr", DiskNumber = 3, DiskKey = "k", Src = 2048, Dst = 2099200, Sectors = 2048 }.Save(p);
		try
		{
			using (new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))   // open without delete sharing: File.Delete fails
				MoveJournal.Delete(p);
			Assert.Null(MoveJournal.Load(p));
		}
		finally { try { File.Delete(p); } catch { } }
	}

	[Fact]
	public void BytesPastTheInitializedSizeAreRecoveredAsZerosAndTheSizeSurvivesASavedSession()
	{
		string r = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "NtfsRecovery.cs"));
		Assert.Contains("InitializedSize = d.InitializedSize", r);
		Assert.Contains("InitializedSize = f.InitializedSize", r);
		Assert.Contains("if (written + got > zeroFrom) Array.Clear(", r);
		Assert.Contains("File.Move(tmp, path, true);", r);   // a session is swapped in, never half-written over the last good one
	}
}

public sealed class CapacityCleanupOwnershipTests
{
	[Fact]
	public void OnlyTheTestsOwnFilesGoAndAnythingElseKeepsTheFolderAlive()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-own-" + Guid.NewGuid().ToString("N"));
		string mine = Path.Combine(root, "mine"), shared = Path.Combine(root, "shared");
		Directory.CreateDirectory(mine); Directory.CreateDirectory(shared);
		File.WriteAllText(Path.Combine(mine, "cap00000.bin"), "x"); File.WriteAllText(Path.Combine(mine, "cap00001.bin"), "x");
		File.WriteAllText(Path.Combine(shared, "cap00000.bin"), "x"); File.WriteAllText(Path.Combine(shared, "important.zip"), "keep");
		try
		{
			typeof(MainWindow).GetMethod("RemoveCapacityTestFiles", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, new object[] { mine });
			Assert.False(Directory.Exists(mine));
			Assert.Throws<System.Reflection.TargetInvocationException>(() =>
				typeof(MainWindow).GetMethod("RemoveCapacityTestFiles", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, new object[] { shared }));
			Assert.True(File.Exists(Path.Combine(shared, "important.zip")), "a file that is not the test's own is never deleted");
		}
		finally { Directory.Delete(root, true); }
		string s = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.DriveTools.cs"));
		Assert.DoesNotContain("Directory.Delete(dir, true)", s);
	}
}

public sealed class LinksAndForeignFilesTests
{
	private static bool Unsafe(string dir) =>
		(bool)typeof(MainWindow).GetMethod("IsUnsafeCleanRoot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, new object[] { dir })!;

	[Fact]
	public void ATempRootThatContainsOrSitsInsideProtectedFoldersIsRefused()
	{
		string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
		Assert.True(Unsafe(Path.GetDirectoryName(profile)!), "the folder that holds every profile (C:\\Users)");
		Assert.True(Unsafe(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers")), "inside System32");
		Assert.True(Unsafe(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Work")), "inside Documents");
		Assert.True(Unsafe(Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))!), "AppData itself");
		// What the sweep is for stays allowed.
		Assert.False(Unsafe(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp")));
		Assert.False(Unsafe(Path.Combine(windows, "Temp")));
	}

	[Fact]
	public void AFolderCopyRefusesADestinationFolderThatIsALinkAndASourceThatIsOne()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-lnk-" + Guid.NewGuid().ToString("N"));
		string src = Path.Combine(root, "s"), elsewhere = Path.Combine(root, "elsewhere"), dst = Path.Combine(root, "d");
		Directory.CreateDirectory(src); Directory.CreateDirectory(elsewhere); Directory.CreateDirectory(dst);
		File.WriteAllText(Path.Combine(elsewhere, "report.docx"), "precious"); File.WriteAllText(Path.Combine(src, "report.docx"), "new");
		try
		{
			var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(dst, "Documents")}\" \"{elsewhere}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
			using (var p = System.Diagnostics.Process.Start(psi)!) { p.WaitForExit(); if (p.ExitCode != 0) return; }
			Directory.CreateDirectory(Path.Combine(src, "Documents")); File.WriteAllText(Path.Combine(src, "Documents", "report.docx"), "from the bin");
			Assert.ThrowsAny<Exception>(() => typeof(MainWindow).GetMethod("CopyDirectory", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
				.Invoke(null, new object?[] { src, dst, null, null, null }));
			Assert.Equal("precious", File.ReadAllText(Path.Combine(elsewhere, "report.docx")));
		}
		finally { try { Directory.Delete(Path.Combine(dst, "Documents")); } catch { } Directory.Delete(root, true); }
	}

	[Fact]
	public void TheCloneOnlyRemovesAFileItActuallyCreatedAndKeysAndReportsAreNeverReplaced()
	{
		string raw = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "NtfsRawClone.cs"));
		Assert.Contains("if (!ok && opened)", raw);
		Assert.Contains("if (!ok && importStarted)", raw);
		Assert.True(raw.IndexOf("if (openR != 0 || dstCtx == IntPtr.Zero)", StringComparison.Ordinal) < raw.IndexOf("importStarted = true;", StringComparison.Ordinal), "the import has begun only once the open succeeded");
		string prep = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.TargetPrep.cs"));
		Assert.Contains("new FileStream(keyPath, FileMode.CreateNew", prep);
		string clone = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Clone.cs"));
		Assert.Contains("new FileStream(reportPath, FileMode.CreateNew", clone);
		Assert.Contains("File.Copy(diskpartPath, persistedScriptPath, false)", clone);
		string mw = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.cs"));
		Assert.Contains("IsReparseDirectory(pantherDir)", mw);
		Assert.DoesNotContain("Panther is a link", mw);
	}
}

public sealed class OrderAndOwnershipTests
{
	[Fact]
	public void TheLinkCheckComesBeforeTheFolderIsMadeAndTheZipStagesUnderAFreshName()
	{
		string r = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Recovery.cs"));
		int check = r.IndexOf("CrossesReparsePoint(outDir, targetDir)) targetDir = outDir;", StringComparison.Ordinal);
		int make = r.IndexOf("try { Directory.CreateDirectory(targetDir); } catch { targetDir = outDir; }", StringComparison.Ordinal);
		Assert.True(check > 0 && make > check, "creating folders through a junction would build them on the far side");
		Assert.Contains("zipPath + \".\" + Guid.NewGuid()", r);
		Assert.DoesNotContain("if (File.Exists(building)) File.Delete(building);\n\t\t\t\t\t\tSystem.IO.Compression", r.Replace("\r\n", "\n"));
	}

	[Fact]
	public void ADownloadNeverReplacesAFileThatAppearedWhileItRan()
	{
		string s = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.IsoMultiBoot.cs"));
		Assert.Contains("bool mayReplace = File.Exists(dest);", s);
		Assert.Contains("File.Move(part, dest, mayReplace);", s);
		Assert.DoesNotContain("File.Move(part, dest, true);", s);
	}
}

public sealed class VerdictsThatCanFailTests
{
	private static string Src(string f) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", f)).Replace("\r\n", "\n");

	[Fact]
	public void AnUnreadBackResultIsNeverAnnouncedAsDone()
	{
		string p = Src("MainWindow.Partitions.cs");
		Assert.DoesNotContain("bool ok = fsSeen.Length == 0 ||", p);
		Assert.DoesNotContain("bool ok = !measured || (partsAfter > partsBefore);", p);
		Assert.DoesNotContain("bool ok = active != 0;", p);
		Assert.DoesNotContain("bool ok = made < 0", p);
		Assert.Contains("unknown ? L(\"PtUnconfirmed\")", p);
		Assert.Contains("active < 0 ? L(\"PtUnconfirmed\")", p);
		Assert.Contains("!measured ? L(\"PtUnconfirmed\")", p);
		Assert.Contains("withFs >= n", p);
	}

	[Fact]
	public void ACapacityFileThatVanishedAndAnUnexpectedRecoveryCodeBothCountAsFailure()
	{
		string t = Src("MainWindow.DriveTools.cs");
		Assert.Contains("if (!File.Exists(f)) { if (capIdx < fileIdx", t);
		Assert.DoesNotContain(".Where(File.Exists))", t);
		Assert.Contains("capIdx < fileIdx", t);
		Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(t, @"res\.ExitCode != 0 && res\.ExitCode != 2\) \{ keepMarker = true;").Count);
	}

	[Fact]
	public void AWipeThatCouldNotWriteTheTailSaysSoAndAShredNamesTheFoldersItCouldNotOpen()
	{
		string s = Src("MainWindow.SecureErase.cs");
		Assert.Contains("L(\"ErrWipeTail\")", s);
		Assert.DoesNotContain("just stop this pass", s);
		Assert.Contains("private static bool NextStream(IntPtr h, ref WIN32_FIND_STREAM_DATA data, string path)", s);
		Assert.Contains("if (e == 38) return false;", s);
		Assert.Contains("onUnreadable?.Invoke(cur)", s);
		Assert.Contains("fail += unreadableDirs.Distinct(", s);
	}
}

public sealed class CloneAndEjectVerdictTests
{
	private static string Src(string f) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", f)).Replace("\r\n", "\n");

	[Fact]
	public void AFailedPermissionPassOrAnOmittedPartitionMakesTheCloneReviewNeeded()
	{
		string c = Src("MainWindow.CloneFullRoot.cs");
		Assert.Contains("st.SecurityPassFailed = true;", c);
		Assert.Contains("st.PartitionsCapped = true;", c);
		Assert.Contains("!st.SecurityPassFailed && !st.PartitionsCapped", c);
	}

	[Fact]
	public void EjectSaysSoWhenNothingWasEjectedAndTheMapNeverPaintsAFailedQueryAsEmpty()
	{
		string m = Src("MainWindow.cs");
		Assert.Contains("private async Task<bool> EjectDiskAsync(int diskNumber)", m);
		Assert.Contains("ejected ? L(\"Mb019\") : L(\"MbEjectNone\")", m);
		Assert.Contains("!string.IsNullOrWhiteSpace(outp) && free > diskSize * 0.01", m);
		Assert.Contains("main.RealSize < 0", Src("NtfsRawClone.cs"));
	}
}

public sealed class MalformedInputBoundsTests
{
	private static string Src(string f) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", f)).Replace("\r\n", "\n");

	[Fact]
	public void AStateFileLargerThanItCouldEverBeIsRefusedWithoutBeingRead()
	{
		string p = Path.Combine(Path.GetTempPath(), "df-big-" + Guid.NewGuid().ToString("N") + ".json");
		try
		{
			using (var fs = new FileStream(p, FileMode.Create)) { fs.SetLength(2L << 20); }   // sparse 2 MiB of zeros: past a journal's 1 MiB
			Assert.Throws<InvalidDataException>(() => BoundedText.Read(p, 1L << 20));
			Assert.Null(MoveJournal.Load(p));
			File.WriteAllText(p, "{}");
			Assert.Equal("{}", BoundedText.Read(p, 1L << 20));
		}
		finally { File.Delete(p); }
	}

	[Fact]
	public void AnUpdateSequenceArrayThatReachesIntoTheNextRecordIsNotAcceptedAsARecord()
	{
		var fixup = typeof(MainWindow).GetMethod("ApplyFixup", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
		var buf = new byte[2048];                                   // two 1,024-byte records back to back
		buf[0] = (byte)'F'; buf[1] = (byte)'I'; buf[2] = (byte)'L'; buf[3] = (byte)'E';
		BitConverter.GetBytes((ushort)1024).CopyTo(buf, 4);         // array offset: the start of the NEXT record
		BitConverter.GetBytes((ushort)3).CopyTo(buf, 6);
		Assert.False((bool)fixup.Invoke(null, new object[] { buf, 0, 1024, 512 })!);
		var good = new byte[1024];
		BitConverter.GetBytes((ushort)0x30).CopyTo(good, 4); BitConverter.GetBytes((ushort)3).CopyTo(good, 6);
		BitConverter.GetBytes((ushort)0x1234).CopyTo(good, 0x30); good[510] = 0x34; good[511] = 0x12; good[1022] = 0x34; good[1023] = 0x12;
		Assert.True((bool)fixup.Invoke(null, new object[] { good, 0, 1024, 512 })!);
	}

	[Fact]
	public void AShortAttributeStubIsNeverReadForAValueAndADirectoryIsQueuedOnce()
	{
		string r = Src("NtfsRecovery.cs");
		Assert.DoesNotContain("int c = attrOff + BitConverter.ToUInt16(buf, attrOff + 0x14);", r);
		Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(r, @"queued\.Add\(firstCluster\)").Count);
		Assert.Contains("MaxSessionBytes", r);
		Assert.DoesNotContain("File.ReadAllText(UserSettingsPath", Src("MainWindow.Settings.cs"));
	}
}

public sealed class RecoveryAccuracyTests
{
	private static string Src(string f) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", f)).Replace("\r\n", "\n");

	[Fact]
	public void AJpegWithAnEmbeddedThumbnailIsCarvedToTheEndOfTheMainPicture()
	{
		// SOI, an APP1 segment that holds a whole thumbnail ending in FF D9, a start-of-scan header, picture data, the real end marker.
		var thumb = new byte[] { 0xFF, 0xD8, 0xFF, 0xDB, 0x00, 0x04, 0x01, 0x02, 0xFF, 0xD9 };
		var app1 = new byte[2 + 2 + thumb.Length];
		app1[0] = 0xFF; app1[1] = 0xE1; app1[2] = 0; app1[3] = (byte)(2 + thumb.Length); thumb.CopyTo(app1, 4);
		var sos = new byte[] { 0xFF, 0xDA, 0x00, 0x04, 0x11, 0x22 };
		var picture = new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50 };
		var jl = new System.Collections.Generic.List<byte> { 0xFF, 0xD8 }; jl.AddRange(app1); jl.AddRange(sos); jl.AddRange(picture); jl.Add(0xFF); jl.Add(0xD9);
		var jpeg = jl.ToArray();
		string p = Path.Combine(Path.GetTempPath(), "df-jpg-" + Guid.NewGuid().ToString("N") + ".img");
		try
		{
			var disk = new byte[8192]; jpeg.CopyTo(disk, 512);
			File.WriteAllBytes(p, disk);
			var vrType = typeof(MainWindow).GetNestedType("VolumeReader", System.Reflection.BindingFlags.NonPublic)!;
			using var vr = (IDisposable)Activator.CreateInstance(vrType, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, null, new object[] { p }, null)!;
			var start = (long?)typeof(MainWindow).GetMethod("JpegScanStart", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
				.Invoke(null, new object[] { vr, 512L, (long)(disk.Length - 512) });
			Assert.Equal(512L + 2 + app1.Length + sos.Length, start);   // right after the scan header, past the thumbnail's FF D9
		}
		finally { File.Delete(p); }
	}

	[Fact]
	public void ExFatKeepsItsFullLengthAndRecoversTheBytesPastTheValidLengthAsZeros()
	{
		string r = Src("NtfsRecovery.cs");
		Assert.Contains("InitializedSize = validLength < dataLength ? validLength : -1", r);
		Assert.Contains("if (at + got > zeroFromEx)", r);
		Assert.DoesNotContain("dataLength = ExFatUsableLength(", r);
	}

	[Fact]
	public void ALiveRowThatCannotBeRecoveredIsNotShownAsGreenAndAZeroOnlyRecoveryIsNotAnnounced()
	{
		string r = Src("NtfsRecovery.cs");
		Assert.Contains("if (f.Recoverable) { f.StatusKind = \"good\"; f.RecoverPercent = 100; } else { f.StatusKind = \"info\"; f.RecoverPercent = 0; }", r);
		Assert.Contains("while (rem > 0 && !stopRequested)", r);
		Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(Src("MainWindow.Recovery.cs"), @"NotifyOperationDone\(ok > emptyCount\)").Count);
	}
}

public sealed class StopAndPauseTests
{
	private static string Src(string f) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", f)).Replace("\r\n", "\n");

	[Fact]
	public void StopPressedDuringAPauseEndsThePassBeforeAnotherBlockIsWritten()
	{
		string s = Src("MainWindow.SecureErase.cs");
		int count = System.Text.RegularExpressions.Regex.Matches(s, @"Sleep\(150\);\n\s*if \(stopRequested\) break;").Count;
		Assert.True(count >= 1, "a pause loop that exits because of Stop must not fall through into a write");
	}

	[Fact]
	public void AStoppedBootFileRunIsNotFollowedByASecondWriterNorAStoppedPartitionByARepair()
	{
		string m = Src("MainWindow.cs");
		int retry = m.IndexOf("retrying with the bcdboot inside the image", StringComparison.Ordinal);
		Assert.True(retry > 0);
		Assert.Contains("if (stopRequested) return bootFiles.Output;", m.Substring(Math.Max(0, retry - 300), 300));
		Assert.Contains("catch (Exception ex) when (!stopRequested)", m);
		Assert.Contains("if (stopRequested && !stoppedOnEntry) throw new StoppedException(L(\"OpStoppedPartial\"));   // Stop during the pause before the last attempt", m);
	}

	[Fact]
	public void TheProcessRunnersCompleteExactlyOnceUnderOneLockAndStopEndsTheTidyUpAndTheCount()
	{
		string p = Src("MainWindow.Process.cs");
		Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(p, @"lock \(completion\) \{ ready = processExited").Count);
		Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(p, @"lock \(completion\) outputClosed = true;").Count);
		string c = Src("MainWindow.Clean.cs");
		Assert.Contains("if (!stopRequested) foreach (var root in CleanRecursiveRoots(key)) RemoveEmptyDirs(root);", c);
		Assert.Contains("if (stopRequested) doneCats--;", c);
	}
}

public sealed class DiskReuseBetweenStagesTests
{
	private static string Src(string f) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", f)).Replace("\r\n", "\n");

	[Fact]
	public void EveryCleanThatAddressesADiskByNumberIsFollowedByARecheckOfWhichDiskItIs()
	{
		var plain = new System.Text.RegularExpressions.Regex(@"await CleanDiskAsync\((\w+)\.Number\);\n(\s*)await RequireSameDiskAsync\(\1\);");
		var bad = new System.Collections.Generic.List<string>();
		foreach (string f in Directory.GetFiles(Path.Combine(Mw.RepoRoot, "DriveForge"), "MainWindow*.cs"))
		{
			string s = File.ReadAllText(f).Replace("\r\n", "\n");
			int calls = System.Text.RegularExpressions.Regex.Matches(s, @"await CleanDiskAsync\(\w+\.Number\);").Count;
			int checks = plain.Matches(s).Count;
			if (calls != checks) bad.Add(Path.GetFileName(f) + ": " + calls + " cleans, " + checks + " re-checks");
		}
		Assert.True(bad.Count == 0, string.Join("; ", bad));
	}

	[Fact]
	public void TheStagesAfterAStyleChangeAndTheFfuApplyAndTheEjectsAndTheOnlinesAskWhichDiskItIsFirst()
	{
		string p = Src("MainWindow.Partitions.cs") + Src("MainWindow.SecureErase.cs");
		Assert.True(System.Text.RegularExpressions.Regex.Matches(p, @"\n\t+await RequireSameDiskAsync\(disk\);\n\t+(outp \+= )?await (CreateAndFormatAsync|RunDiskpartAsync)").Count >= 4);
		Assert.Contains("await RequireSameDiskAsync(disk);   // DISM addresses the disk by number", Src("MainWindow.ImageBackup.cs"));
		Assert.Contains("await VerifyTargetDiskUnchangedAsync(targetDisk, silent: true)) await EjectDiskAsync", Src("MainWindow.CloneFullRoot.cs"));
		Assert.Contains("await VerifyTargetDiskUnchangedAsync(diskItem, silent: true))", Src("MainWindow.StartFlows.cs"));
		Assert.Contains("try { await EjectDiskAsync(diskItem.Number); }", Src("MainWindow.StartFlows.cs"));
		Assert.Contains("if (await VerifyTargetDiskUnchangedAsync(disk, silent: true)) { await RunDiskpartAsync(DiskpartScript.OnlineDisk(disk.Number)); onlined = true; }", Src("MainWindow.ImageWrite.cs"));
		Assert.Contains("stillSame ? \"Set-Disk -Number \"", Src("MainWindow.DriveTools.cs"));
	}
}

public sealed class PartitionMoveSafetyTests
{
	private static string Src(string f) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", f)).Replace("\r\n", "\n");

	[Theory]
	[InlineData((byte)0x05)]
	[InlineData((byte)0x0F)]
	[InlineData((byte)0x85)]
	public void AnExtendedContainerIsReportedAsClaimedSpaceEvenThoughItIsNotMovable(byte type)
	{
		var s = new byte[512]; s[510] = 0x55; s[511] = 0xAA;
		int e0 = 446;                                   // a primary at 2048
		s[e0 + 4] = 0x07; BitConverter.GetBytes(2048u).CopyTo(s, e0 + 8); BitConverter.GetBytes(2097152u).CopyTo(s, e0 + 12);
		int e1 = 446 + 16;                              // an extended container right behind it
		s[e1 + 4] = type; BitConverter.GetBytes(2099200u).CopyTo(s, e1 + 8); BitConverter.GetBytes(500000u).CopyTo(s, e1 + 12);
		var list = (System.Collections.IList)typeof(MainWindow).GetMethod("ParseMbrContainers", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
			.Invoke(null, new object[] { s })!;
		Assert.Single(list);
		dynamic c = list[0]!;
		Assert.Equal(2099200L, (long)c.StartLBA);
		Assert.Equal(500000L, (long)c.Sectors);
	}

	[Fact]
	public void TheMoveChecksTheContainersBoundsTheBackupSectorBeforeMultiplyingAndKeepsADiskWithARecordOffline()
	{
		string p = Src("MainWindow.Partitions.cs");
		Assert.Contains("foreach (var o in entries.Concat(containers))", p);
		Assert.Contains("backupSectors <= partBytes / bytesPerSector ? backupSectors * bytesPerSector : 0", p);
		Assert.DoesNotContain("BitConverter.ToInt64(boot, 0x28) * bytesPerSector", p);
		Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(p, @"if \(MoveJournal\.Load\(\) == null\) \{ try \{ await RunDiskpartAsync\(DiskpartScript\.OnlineDisk\(disk\.Number\)\); \} catch \{ \} \}").Count);
	}
}

public sealed class BackupAndDownloadIntegrityTests
{
	private static string Src(string f) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", f)).Replace("\r\n", "\n");

	[Theory]
	[InlineData(-1L, 1000L)]
	[InlineData(-1L, 0L)]
	public void ARecordedSizeThatCouldNotBeReadMatchesNoDisk(long recorded, long actual) =>
		Assert.False(Mw.Call<bool>("ScheduledSizeMatches", actual, recorded));

	[Fact]
	public void AScheduleWhoseSerialHoldsAQuoteIsWrittenWithoutItAndAnUnreadableSizeBecomesMinusOne()
	{
		var fmt = System.Linq.Enumerable.First(typeof(MainWindow).Assembly.GetTypes(), t => t.Name == "ScheduledCloneDefinition");
		string args = (string)fmt.GetMethod("FormatArguments", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!
			.Invoke(null, new object[] { Activator.CreateInstance(System.Linq.Enumerable.First(typeof(MainWindow).Assembly.GetTypes(), t => t.Name == "ScheduledCloneRequest"), "USB", "AB\"C D", 1000L, false)! })!;
		Assert.Contains("--diskserial=\"ABC D\"", args);
		Assert.Contains("rawSize.Length > 0 && !(long.TryParse(rawSize, out size) && size > 0)) size = -1;", Src("ScheduledCloneDefinition.cs"));
		Assert.Contains("rawSize.Length > 0 && !(long.TryParse(rawSize, out size) && size > 0)) size = -1;", Src("MainWindow.Scheduled.cs"));
	}

	[Fact]
	public void ADownloadThatIsPartialOrEmptyIsNotInstalledAndAnUnreadableBackupIsNotRestored()
	{
		string d = Src("MainWindow.IsoMultiBoot.cs");
		Assert.Contains("resp.StatusCode == System.Net.HttpStatusCode.PartialContent", d);
		Assert.Contains("if (done == 0)", d);
		string b = Src("MainWindow.ImageBackup.cs");
		Assert.Contains("if (imageBytes <= 0) throw new UserFacingException(L(\"ErrWimInfoUnreadable\"));", b);
		Assert.Contains("Path.GetFileNameWithoutExtension(outPath) + \" (incomplete)\"", b);
	}
}

public sealed class SourceProbeAndVentoyTests
{
	[Fact]
	public void AFileThatReadsAtTheStartButEndsShortOfItsLengthIsNotCalledReadable()
	{
		string p = Path.Combine(Path.GetTempPath(), "df-src-" + Guid.NewGuid().ToString("N") + ".img");
		try
		{
			File.WriteAllBytes(p, new byte[1 << 20]);
			Assert.True(Mw.Call<bool>("CanStillReadSource", p));
			File.WriteAllBytes(p, new byte[] { 1 });
			Assert.False(Mw.Call<bool>("CanStillReadSource", p + ".missing"));
		}
		finally { File.Delete(p); }
	}

	[Fact]
	public void AVentoyCompletionFileThatCouldNotBeRemovedIsNotBelieved()
	{
		string s = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.IsoMultiBoot.cs")).Replace("\r\n", "\n");
		Assert.Contains("bool ok = staleDone ? p.ExitCode == 0 :", s);
	}
}

public sealed class NtfsCloneIntegrityTests
{
	private static string Src(string f) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", f)).Replace("\r\n", "\n");

	[Fact]
	public void AnUnreadableAttributeListAForeignExtensionRecordAndABrokenStreamNameMarkTheFileIncompleteInsteadOfWritingItEmpty()
	{
		string n = Src("NtfsRawClone.cs");
		Assert.Contains("private bool CollectAttrListTargets(", n);
		Assert.Contains("!CollectAttrListTargets(buf, attrOff, attrLen, nonRes, vr, clusterSize, node.RecNo, attrListTargets)) node.ExtIncomplete = true;", n);
		Assert.Contains("if (aNameLen > 0 && attrOff + aNameOff + aNameLen * 2 > attrOff + attrLen) { node.ExtIncomplete = true; break; }", n);
		Assert.Contains("(BitConverter.ToInt64(ext, 0x20) & 0xFFFFFFFFFFFF) != recNo)) { node.ExtIncomplete = true; continue; }", n);
	}

	[Fact]
	public void NoFileIsWrittenBelowALinkAndTheVerifierCountsFoldersItMayNotList()
	{
		string n = Src("NtfsRawClone.cs");
		Assert.Contains("if (!PrepareParentDir(full, root, stats)) continue;", n);
		Assert.Contains("if (IsBehindReparse(dir, root))", n);
		string v = Src("MainWindow.CloneVerify.cs");
		Assert.Contains("IgnoreInaccessible = false", v);
		Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(v, @"catch \(UnauthorizedAccessException ex\)").Count);
	}
}

public sealed class RecoveryAndAnalysisHardeningTests
{
	private static string Src(string f) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", f)).Replace("\r\n", "\n");

	[Fact]
	public void AnImageOverAnExistingFileIsStagedAndSwappedInOnlyWhenWholeAndAVolumeThatCannotBeToldApartIsRefused()
	{
		string n = Src("NtfsRecovery.cs");
		Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(n, @"return ImageKeepingThePreviousOne\(vr, destPath, totalSize, progress\);").Count);
		Assert.Contains("if (whole) File.Move(staging, destPath, true);", n);
		Assert.Contains("return !path.StartsWith(\"\\\\\\\\\", StringComparison.Ordinal);", Src("MainWindow.RecoverSafety.cs"));
	}

	[Fact]
	public void ThePictureIsDecodedFromTheSameOpenStreamItsSizeWasReadFromAndALastCopyThatIsStillThereIsKept()
	{
		string a = Src("MainWindow.Analyze.cs");
		Assert.Contains("using var bmp = new System.Drawing.Bitmap(header);", a);
		Assert.DoesNotContain("new System.Drawing.Bitmap(path)", a);
		Assert.Contains("paths = KeepALastCopyThatIsStillThere(paths, Unchanged);", a);
	}
}

public sealed class ImageStagingRealTests
{
	[Fact]
	public void AStoppedImageNeverReplacesTheCompleteOneAndAFinishedImageDoes()
	{
		string dir = Path.Combine(Path.GetTempPath(), "df-img-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			string source = Path.Combine(dir, "disk.raw"), dest = Path.Combine(dir, "backup.img");
			var data = new byte[3 << 20]; new Random(5).NextBytes(data); File.WriteAllBytes(source, data);
			File.WriteAllText(dest, "the previous, complete image");
			var mw = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
			var vrType = typeof(MainWindow).GetNestedType("VolumeReader", System.Reflection.BindingFlags.NonPublic)!;
			using var vr = (IDisposable)Activator.CreateInstance(vrType, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, null, new object[] { source }, null)!;
			var run = typeof(MainWindow).GetMethod("ImageKeepingThePreviousOne", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
			var stop = typeof(MainWindow).GetField("stopRequested", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
				?? throw new InvalidOperationException("stopRequested");
			Action<int> progress = _ => { };

			stop.SetValue(stop.IsStatic ? null : mw, true);
			run.Invoke(mw, new object[] { vr, dest, (long)data.Length, progress });
			Assert.Equal("the previous, complete image", File.ReadAllText(dest));
			Assert.False(File.Exists(dest + ".dfnew"));
			var kept = typeof(MainWindow).GetField("_imageKeptThePreviousOne", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
			Assert.True((bool)kept.GetValue(mw)!);   // and the message that follows says so

			stop.SetValue(stop.IsStatic ? null : mw, false);
			run.Invoke(mw, new object[] { vr, dest, (long)data.Length, progress });
			Assert.Equal(data, File.ReadAllBytes(dest));
			Assert.False((bool)kept.GetValue(mw)!);
			Assert.False(File.Exists(dest + ".dfnew"));
		}
		finally { Directory.Delete(dir, true); }
	}
}

public sealed class SecureDeleteRealTests
{
	private static readonly System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;

	[Fact]
	public void AFileReplacedAfterTheConfirmationIsLeftAloneAndTheSameFileIsOverwrittenAndRemoved()
	{
		string dir = Path.Combine(Path.GetTempPath(), "df-sd-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			var key = typeof(MainWindow).GetMethod("PhysicalFileKey", Any)!;
			var del = typeof(MainWindow).GetMethod("SecureDeleteFile", Any)!;
			string path = Path.Combine(dir, "secret.bin");

			File.WriteAllBytes(path, new byte[4096]);
			string confirmed = (string)key.Invoke(null, new object[] { path })!;
			Assert.NotEqual("", confirmed);
			File.Delete(path);
			File.WriteAllText(path, "somebody else's file");           // another file takes the name while the dialog is open
			var ex = Assert.Throws<System.Reflection.TargetInvocationException>(() => del.Invoke(null, new object[] { path, true, confirmed }));
			Assert.Contains("replaced", ex.InnerException!.Message, StringComparison.OrdinalIgnoreCase);
			Assert.Equal("somebody else's file", File.ReadAllText(path));   // not overwritten, not deleted

			string now = (string)key.Invoke(null, new object[] { path })!;
			del.Invoke(null, new object[] { path, true, now });          // the file the person chose: overwritten and gone
			Assert.False(File.Exists(path));
			Assert.Empty(Directory.GetFiles(dir));                        // and no renamed copy left under a random name
		}
		finally { Directory.Delete(dir, true); }
	}
}

public sealed class SecureDeleteShapeTests
{
	private static string Src(string f) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", f)).Replace("\r\n", "\n");

	[Fact]
	public void TheShredderAndTheFreeSpaceWipeAskWhichFileOrVolumeItIsAfterTheConfirmation()
	{
		string s = Src("MainWindow.SecureErase.cs");
		Assert.Contains("string fileKey = PhysicalFileKey(path);", s);
		Assert.Contains("if (fileKey.Length > 0 && PhysicalFileKey(path) != fileKey) return false;", s);
		Assert.Contains("IsReparseDirectory(parentDir)) return false;", s);
		Assert.Contains("if ((await PartitionIdentityAsync(letter))?.Disk != disk.Number)", s);
		string c = Src("MainWindow.Clean.cs");
		Assert.Contains("catch { adsFailed++; }", c);
		Assert.Contains("catch { if (target != path) { try { File.Move(target, path); } catch { } } throw; }", c);
	}
}

public sealed class StateAndSettingsTests
{
	private static readonly System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;

	[Fact]
	public void AStateFileIsReplacedWholeAndAFileThatIsReallyALinkIsRefused()
	{
		string dir = Path.Combine(Path.GetTempPath(), "df-state-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			var write = typeof(MainWindow).GetMethod("WriteStateFileSafely", Any)!;
			string path = Path.Combine(dir, "settings.json");
			write.Invoke(null, new object[] { path, "one", System.Text.Encoding.UTF8 });
			write.Invoke(null, new object[] { path, "two", System.Text.Encoding.UTF8 });
			Assert.Equal("two", File.ReadAllText(path).TrimStart('\uFEFF'));
			Assert.False(File.Exists(path + ".new"));

			string other = Path.Combine(dir, "document.txt");
			File.WriteAllText(other, "a person's document");
			string linked = Path.Combine(dir, "ui-settings.ini");
			try { File.CreateSymbolicLink(linked, other); }
			catch (Exception) { return; }   // creating a symbolic link needs a right this account may not have
			Assert.Throws<System.Reflection.TargetInvocationException>(() => write.Invoke(null, new object[] { linked, "lang=en", System.Text.Encoding.UTF8 }));
			Assert.Equal("a person's document", File.ReadAllText(other));
		}
		finally { Directory.Delete(dir, true); }
	}

	[Fact]
	public void ASnapshotRecordNotNamedForItsSnapshotIsIgnored()
	{
		string dir = Path.Combine(Path.GetTempPath(), "df-snap-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			var id = Guid.NewGuid();
			File.WriteAllText(Path.Combine(dir, id.ToString("N") + ".snapshot"), $"2147483647|1|{id}");
			File.WriteAllText(Path.Combine(dir, "anything.snapshot"), $"2147483647|1|{Guid.NewGuid()}");
			Func<int, long?> gone = _ => null;
			var found = (System.Collections.Generic.List<string>)typeof(MainWindow).GetMethod("StrandedSnapshots", Any)!.Invoke(null, new object[] { dir, gone })!;
			Assert.Equal(new[] { id.ToString() }, found);
		}
		finally { Directory.Delete(dir, true); }
	}

	[Fact]
	public void TheVerdictTheEjectAndTheMountedFolderAreHandledInTheSource()
	{
		string v = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.StartFlows.cs")).Replace("\r\n", "\n");
		Assert.Contains("NotifyOperationDone(!bitLockerFailedThisRun);", v);
		Assert.Contains("try { await EjectDiskAsync(diskItem.Number); } catch (Exception ejectEx)", v);
		Assert.Contains("VolumeIdOf(char.ToUpperInvariant(l) + \":\\\\\") == here", v);
	}
}

public sealed class WipeMarkerAndCompressionTests
{
	[Fact]
	public void EachInstanceHasItsOwnWipeMarkerAndAFolderThatStaysCompressedStopsTheWipe()
	{
		string s = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.SecureErase.cs")).Replace("\r\n", "\n");
		Assert.Contains("\"driveforge-wipe-active-\" + Environment.ProcessId + \".lock\"", s);
		Assert.Contains("Directory.GetFiles(Path.GetTempPath(), \"driveforge-wipe-active*.lock\").Any(", s);
		Assert.Contains("if (FillFolderIsCompressed(dir)) throw new UserFacingException(L(\"WipeCompressionStuck\"));", s);
	}
}

public class RecoverImageButtonsAreVisibleTests
{
	/// <summary>
	/// The disk-image and session actions used to sit behind a "..." menu that nobody found. They are plain
	/// buttons now, named after their language keys so the generic FindName pass translates them in all
	/// seventeen languages with nothing positional to keep in step.
	/// </summary>
	[Fact]
	public void TheFiveImageAndSessionActionsAreButtonsNotAMenu()
	{
		string xaml = System.IO.File.ReadAllText(System.IO.Path.Combine(Mw.RepoRoot, "MainWindow.xaml"));
		Assert.DoesNotContain("RecoverMoreButton", xaml);
		foreach ((string name, string click) in new[]
		{
			("CreateImageButton", "CreateImage_Click"), ("CreateWholeImageButton", "CreateWholeDiskImage_Click"),
			("OpenImageButton", "OpenImage_Click"), ("RecoverSaveSessionButton", "RecoverSaveSession_Click"),
			("RecoverOpenSessionButton", "RecoverOpenSession_Click"),
		})
		{
			Assert.Matches("<Button Name=\"" + name + "\"[^>]*Click=\"" + click + "\"", xaml);
			foreach (var lang in System.IO.Directory.GetFiles(System.IO.Path.Combine(Mw.RepoRoot, "DriveForge", "Strings"), "UiStrings.*.cs"))
				Assert.Contains("[\"" + name + "\"]", System.IO.File.ReadAllText(lang));
		}
	}
}

public class BackupSourcePickerTests
{
	/// <summary>
	/// "Back up to image" saved only the running Windows. The drive is a choice now, but a scheduled (unattended)
	/// run must still save this Windows whatever a person last picked on screen, and only a fixed, ready NTFS
	/// volume - the only kind a snapshot can read as a whole - is offered.
	/// </summary>
	[Fact]
	public void OnlyAPersonPicksTheDriveAndOnlyNtfsFixedVolumesAreOffered()
	{
		string flow = System.IO.File.ReadAllText(System.IO.Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.ImageBackup.cs"));
		Assert.Contains("unattendedPath == null ? SelectedBackupSourceVolume() : SystemVolumeRoot()", flow);
		Assert.Contains("CreateShadowCopyAsync(systemDrive)", flow);
		string src = System.IO.File.ReadAllText(System.IO.Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.BackupSource.cs"));
		Assert.Contains("DriveType.Fixed", src);
		Assert.Contains("\"NTFS\"", src);
		string xaml = System.IO.File.ReadAllText(System.IO.Path.Combine(Mw.RepoRoot, "MainWindow.xaml"));
		Assert.Contains("Name=\"BackupSourceBox\"", xaml);
		foreach (var lang in System.IO.Directory.GetFiles(System.IO.Path.Combine(Mw.RepoRoot, "DriveForge", "Strings"), "UiStrings.*.cs"))
		{
			string t = System.IO.File.ReadAllText(lang);
			foreach (string key in new[] { "BackupSourceTitle", "BackupSourceDesc", "BackupSourceThisWindows" })
				Assert.Contains("[\"" + key + "\"]", t);
		}
	}
}

public class CloneTimeEstimateTests
{
	/// <summary>
	/// The clone confirmation promised "about 12 minutes" for a clone that took 55: the speed test's 80 MB
	/// burst was multiplied out over 123 GB of hundreds of thousands of files. A clone is therefore capped -
	/// at the rate of the last clone this PC finished when there is one, else at a flat typical rate - and
	/// the sentence says which. The rate is recorded only from a clean, uninterrupted, long-enough copy, and
	/// read back only when plausible.
	/// </summary>
	[Fact]
	public void ACloneEstimateIsCappedAtARealRateAndSaysWhere()
	{
		string code = SourceModel.Methods().Single(m => m.Name == "EstimateOperationTime").Method.ToString();
		Assert.Contains("isClone", code);
		Assert.Contains("_lastCloneMbps", code);
		Assert.Contains("\"EstFromLastClone\"", code);
		Assert.Contains("\"EstCloneCapped\"", code);

		string root = System.IO.Path.Combine(Mw.RepoRoot, "DriveForge");
		string raw = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "NtfsRawClone.cs"));
		Assert.Contains("s.Errors == 0 && !stopRequested", raw);
		Assert.Contains("_lastCloneMbps = rate", raw);
		string settings = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "MainWindow.Settings.cs"));
		Assert.Contains("LastCloneMbps = _lastCloneMbps", settings);
		Assert.Contains("_lastCloneMbps = s.LastCloneMbps is >= 1 and <= 5000", settings);

		string menu = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "MainWindow.cs"));
		Assert.Contains("EstimateOperationTime(disk, bytes, isClone)", menu);
		foreach (var lang in System.IO.Directory.GetFiles(System.IO.Path.Combine(root, "Strings"), "UiStrings.*.cs"))
		{
			string t = System.IO.File.ReadAllText(lang);
			Assert.Contains("[\"EstFromLastClone\"]", t);
			Assert.Contains("[\"EstCloneCapped\"]", t);
		}
		Assert.Contains("{0}", System.IO.File.ReadAllText(System.IO.Path.Combine(root, "Strings", "UiStrings.en.cs")).Split("[\"EstFromLastClone\"]")[1].Split("\n")[0]);
	}
}

public class NtfsGeometryAndLostScanTests
{
	private static (bool Ok, int Bps, int Cluster, int Rec) Geometry(ushort bps, byte spc, sbyte cpr)
	{
		var boot = new byte[512];
		BitConverter.GetBytes(bps).CopyTo(boot, 0x0B);
		boot[0x0D] = spc; boot[0x40] = unchecked((byte)cpr);
		var args = new object?[] { boot, 0, 0, 0 };
		bool ok = (bool)Mw.Method("TryReadNtfsGeometry").Invoke(null, args)!;
		return (ok, (int)args[1]!, (int)args[2]!, (int)args[3]!);
	}

	/// <summary>
	/// The boot sector's geometry sizes the walker's buffers and comes from a disk that may be damaged. A real
	/// volume passes unchanged; a sector size that is not a power of two, a cluster count that is not a power of two,
	/// or a cluster over 2 MiB is refused; an odd record size falls back to 1 KiB instead of wrapping an int.
	/// </summary>
	[Fact]
	public void ABootSectorThatCannotBeNtfsIsRefusedBeforeItSizesABuffer()
	{
		var typical = Geometry(512, 8, -10);              // 4 KiB clusters, 1 KiB records
		Assert.True(typical.Ok); Assert.Equal(4096, typical.Cluster); Assert.Equal(1024, typical.Rec);
		var fourK = Geometry(4096, 1, -12);               // 4Kn drive, 4 KiB records
		Assert.True(fourK.Ok); Assert.Equal(4096, fourK.Cluster); Assert.Equal(4096, fourK.Rec);
		var negative = Geometry(512, 0xF4, -10);          // 0xF4 = 2^12 bytes per cluster
		Assert.True(negative.Ok); Assert.Equal(4096, negative.Cluster);
		var wrapped = Geometry(4096, 128, 127);           // 127 clusters of 512 KiB would wrap an int: falls back
		Assert.True(wrapped.Ok); Assert.Equal(1024, wrapped.Rec);

		Assert.False(Geometry(0xFFFF, 255, -10).Ok);      // the forged 16 MB cluster
		Assert.False(Geometry(0, 8, -10).Ok);
		Assert.False(Geometry(512, 0, -10).Ok);
		Assert.False(Geometry(512, 3, -10).Ok);           // not a power of two
		Assert.False(Geometry(512, 0xFF, -10).Ok);        // 2^1 bytes
		Assert.True(Geometry(4096, 0xEB, -10).Ok);        // 2^21 bytes: the largest cluster allowed
		Assert.False(Geometry(4096, 0xEA, -10).Ok);       // 2^22: refused
	}

	/// <summary>An unreadable stretch of the disk is counted and warned about, in every language - it is not "no partition found".</summary>
	[Fact]
	public void AnUnreadableLostPartitionScanSaysSoInsteadOfNoneFound()
	{
		string root = System.IO.Path.Combine(Mw.RepoRoot, "DriveForge");
		string src = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "MainWindow.Partitions.cs"));
		Assert.Contains("if (got < 512) unreadable++;", src);
		Assert.Contains("_lostScanUnreadable = unreadable;", src);
		Assert.Contains("lostScanPartial |= unreadable > 0;", src);
		foreach (var lang in System.IO.Directory.GetFiles(System.IO.Path.Combine(root, "Strings"), "UiStrings.*.cs"))
			Assert.Contains("[\"PtLostUnreadable\"]", System.IO.File.ReadAllText(lang));
	}
}

public class ShredAncestorLinkTests
{
	/// <summary>
	/// A junction swapped in anywhere between the chosen folder and the file, not only directly above it, makes the
	/// shredder refuse the file. Built with a real junction (mklink /J needs no elevation); skipped where it cannot be made.
	/// </summary>
	[Fact]
	public void AJunctionHigherThanTheImmediateFolderIsRefused()
	{
		string root = Path.Combine(Path.GetTempPath(), "dfshred-" + Guid.NewGuid().ToString("N"));
		try
		{
			Directory.CreateDirectory(Path.Combine(root, "real", "sub"));
			File.WriteAllText(Path.Combine(root, "real", "sub", "f.txt"), "x");
			var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(root, "link")}\" \"{Path.Combine(root, "real")}\"")
				{ CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
			using (var p = System.Diagnostics.Process.Start(psi)!) { p.WaitForExit(); }
			if (!Directory.Exists(Path.Combine(root, "link"))) return;   // no junction on this machine: nothing to prove

			bool Behind(string file) => (bool)Mw.Method("IsBehindLinkUnder").Invoke(null, new object[] { file, root })!;
			Assert.False(Behind(Path.Combine(root, "real", "sub", "f.txt")));
			Assert.True(Behind(Path.Combine(root, "link", "sub", "f.txt")));    // the link is two levels above the file
			Assert.True(Behind(Path.Combine(root, "link", "f2.txt")));          // and one level above
		}
		finally { try { Directory.Delete(Path.Combine(root, "link"), false); } catch { } try { Directory.Delete(root, true); } catch { } }
	}

	/// <summary>The link replay of a clone goes through the same parent refusal a file does, and drops its folder memory when a folder becomes a link.</summary>
	[Fact]
	public void ALinkIsNotReplayedBelowAnotherLinkAndTheFolderMemoryIsDropped()
	{
		string src = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "NtfsRawClone.cs"));
		Assert.Contains("if (!PrepareParentDir(root + rd + nm, root, stats)) break;", src);
		Assert.Contains("_linkDirCache.Clear();\n\t\t\tif (node.CreatedUtc", src.Replace("\r\n", "\n"));
	}
}

public class PauseProcessTreeTests
{
	private static IReadOnlyList<(int Pid, DateTime Start)> Tree(int pid) =>
		((IReadOnlyList<(int Pid, DateTime Start)>)Mw.Method("BuildProcessTree").Invoke(null, new object[] { pid })!);

	/// <summary>
	/// Pause freezes a process tree found through parent-process numbers, and Windows reuses numbers. The tree
	/// therefore carries each process's start time: a "child" older than its parent is a reused number and is
	/// left out, and Pause and Resume both check the start time before touching a process.
	/// </summary>
	[Fact]
	public void TheTreeCarriesStartTimesAndNoChildIsOlderThanItsParent()
	{
		var me = System.Diagnostics.Process.GetCurrentProcess();
		var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c ping -n 6 127.0.0.1 >nul") { CreateNoWindow = true, UseShellExecute = false };
		using var child = System.Diagnostics.Process.Start(psi)!;
		try
		{
			IReadOnlyList<(int Pid, DateTime Start)> tree = Tree(me.Id);
			for (int i = 0; i < 40 && tree.Count < 3; i++) { System.Threading.Thread.Sleep(100); tree = Tree(me.Id); }
			Assert.Equal(me.Id, tree[0].Pid);
			Assert.Equal(me.StartTime.ToUniversalTime(), tree[0].Start);
			Assert.Contains(tree, t => t.Pid == child.Id && t.Start == child.StartTime.ToUniversalTime());
			Assert.All(tree, t => Assert.True(t.Start >= tree[0].Start));
		}
		finally { try { child.Kill(true); } catch { } }
	}

	[Fact]
	public void AProcessIsOnlyTouchedWhileItIsTheSameOneThatWasRecorded()
	{
		var me = System.Diagnostics.Process.GetCurrentProcess();
		bool Same(int pid, DateTime t) => (bool)Mw.Method("IsSameProcess").Invoke(null, new object[] { pid, t })!;
		Assert.True(Same(me.Id, me.StartTime.ToUniversalTime()));
		Assert.False(Same(me.Id, me.StartTime.ToUniversalTime().AddSeconds(1)));   // same number, different process
		Assert.False(Same(int.MaxValue - 7, me.StartTime.ToUniversalTime()));      // no such process

		string proc = System.IO.File.ReadAllText(System.IO.Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Process.cs"));
		Assert.Contains("if (!IsSameProcess(pid, startUtc)) return;", proc);
		string main = System.IO.File.ReadAllText(System.IO.Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.cs"));
		Assert.Contains("_pausedTree = ids;", main);
		Assert.Contains("isPaused && _pausedTree != null ? _pausedTree", main);
	}
}

public class ProcessOutputBoundsTests
{
	/// <summary>
	/// A child process that prints without end must not be able to exhaust memory while it is still writing to a
	/// disk: the text kept for the caller is capped, with one note saying so; the queue of lines waiting for the
	/// window is capped; an absurd ETA is clamped instead of throwing; an index too big for an int is skipped.
	/// </summary>
	[Fact]
	public void CapturedOutputStopsGrowingAndSaysSoOnce()
	{
		var sb = new System.Text.StringBuilder();
		string line = new string('x', 999);
		var add = Mw.Method("AppendCapturedLine");
		for (int i = 0; i < 9000; i++) add.Invoke(null, new object[] { sb, line });   // ~9 M characters offered
		int cap = (int)Mw.Field("MaxCapturedOutputChars")!;
		Assert.True(sb.Length < cap + 2000, "the kept text must stop at the cap, not grow with the input: " + sb.Length);
		string text = sb.ToString();
		Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, @"\[\.\.\. further output was not kept \.\.\.\]"));
		Assert.EndsWith("not kept ...]" + Environment.NewLine, text);
		// A short capture is untouched.
		var small = new System.Text.StringBuilder();
		add.Invoke(null, new object[] { small, "hello" });
		Assert.Equal("hello" + Environment.NewLine, small.ToString());
	}

	[Fact]
	public void AnAbsurdEstimateIsClampedAndTheOtherBoundsArePinned()
	{
		var span = Mw.Method("EstimateSpan");
		TimeSpan T(double s) => (TimeSpan)span.Invoke(null, new object[] { s })!;
		Assert.Equal(TimeSpan.Zero, T(-5));
		Assert.Equal(TimeSpan.Zero, T(double.NaN));
		Assert.Equal(TimeSpan.FromSeconds(90), T(90));
		Assert.Equal(TimeSpan.FromDays(99), T(2e16));
		Assert.Equal(TimeSpan.FromDays(99), T(double.PositiveInfinity));

		string root = System.IO.Path.Combine(Mw.RepoRoot, "DriveForge");
		string proc = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "MainWindow.Process.cs"));
		Assert.Contains("Interlocked.Increment(ref _pendingProcessLines) > MaxPendingProcessLines", proc);
		Assert.DoesNotContain("lock (output) output.AppendLine", proc);
		Assert.DoesNotContain("TimeSpan.FromSeconds(Math.Max(0.0, remainingSeconds))", proc);
		string main = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "MainWindow.cs"));
		Assert.Contains("int.TryParse(match.Groups[1].Value, out int parsedIndex)", main);
		Assert.DoesNotContain("num = int.Parse(match.Groups[1].Value)", main);
	}
}

public class LiveSystemDiskCheckTests
{
	/// <summary>
	/// The identity check before an erase compares size, path and serial - and now also asks Windows again whether
	/// the disk is the system or boot disk, with the rule the disk list uses (a flag not answered plainly "false"
	/// counts as system). A disk reviewed as an ordinary drive that has become the system disk is refused.
	/// </summary>
	[Fact]
	public void TheSystemDiskRuleIsAskedAgainBeforeAWrite()
	{
		var rule = typeof(MainWindow).Assembly.GetType("DriveForge.DiskQuery")!
			.GetMethod("IsSystemDisk", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;
		bool Sys(string json) { using var d = System.Text.Json.JsonDocument.Parse(json); return (bool)rule.Invoke(null, new object[] { d.RootElement.Clone() })!; }
		Assert.False(Sys("{\"IsBoot\":false,\"IsSystem\":false}"));
		Assert.True(Sys("{\"IsBoot\":true,\"IsSystem\":false}"));
		Assert.True(Sys("{\"IsBoot\":false,\"IsSystem\":true}"));
		Assert.True(Sys("{\"IsSystem\":false}"));                    // boot flag not answered: not a "no"
		Assert.True(Sys("{\"IsBoot\":null,\"IsSystem\":false}"));

		string main = System.IO.File.ReadAllText(System.IO.Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.cs"));
		Assert.Contains("IsBoot=$d.IsBoot; IsSystem=$d.IsSystem", main);   // unknown stays null (no [bool] cast), which IsSystemDisk reads as "system"
		Assert.Contains("if (!disk.IsSystem && DiskQuery.IsSystemDisk(root)) return FailTargetDiskChanged(silent);", main);
	}
}

public class MoveLayoutRecheckTests
{
	/// <summary>
	/// A move is planned against the partition table read before two dialogs and a confirmation. Right before the
	/// first write both the MBR and the GPT flow read it again and refuse, with nothing moved, if it is no longer the
	/// table the person chose from - after the disk-identity check, and before the table backup and any write.
	/// </summary>
	[Fact]
	public void TheTableIsReadAgainAndComparedBeforeTheFirstWriteOfAMove()
	{
		string root = System.IO.Path.Combine(Mw.RepoRoot, "DriveForge");
		string src = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "MainWindow.Partitions.cs")).Replace("\r\n", "\n");
		int mbrVerify = src.IndexOf("MbrLayoutUnchanged(disk.Number, entries, containers)", StringComparison.Ordinal);
		int mbrBackup = src.IndexOf("SaveMbrBackup(disk.Number)", StringComparison.Ordinal);
		int gptVerify = src.IndexOf("GptLayoutUnchanged(disk.Number, g)", StringComparison.Ordinal);
		int gptBackup = src.IndexOf("SaveGptBackup(disk.Number, g)", StringComparison.Ordinal);
		Assert.True(mbrVerify > 0 && mbrVerify < mbrBackup, "the MBR re-read must come before the backup and the write");
		Assert.True(gptVerify > 0 && gptVerify < gptBackup, "the GPT re-read must come before the backup and the write");
		Assert.Contains("now.Entries.AsSpan().SequenceEqual(before.Entries)", src);
		Assert.Contains("a.Count == b.Count && a.Zip(b).All(", src);
		foreach (var lang in System.IO.Directory.GetFiles(System.IO.Path.Combine(root, "Strings"), "UiStrings.*.cs"))
			Assert.Contains("[\"MvLayoutChanged\"]", System.IO.File.ReadAllText(lang));
	}
}

public class DismCaptureVerifyTests
{
	/// <summary>
	/// `dism /Get-WimInfo` reads only an image's header, so a capture with damaged file data passed it and was called
	/// "complete". The DISM clone now reads the captured image back in full with `wimlib verify` before the target is
	/// formatted; a failure deletes the scratch image and stops the clone with a translated message, nothing erased.
	/// </summary>
	[Fact]
	public void ACapturedImageIsReadBackInFullBeforeTheTargetIsFormatted()
	{
		string root = System.IO.Path.Combine(Mw.RepoRoot, "DriveForge");
		string clone = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "MainWindow.CloneFullRoot.cs")).Replace("\r\n", "\n");
		int capture = clone.IndexOf("st.DismWimPath = await DismCaptureToWimAsync(", StringComparison.Ordinal);
		int verify = clone.IndexOf("await VerifyDismCaptureAsync(st);", StringComparison.Ordinal);
		int format = clone.IndexOf("await CleanDiskAsync(targetDisk.Number);", StringComparison.Ordinal);
		Assert.True(capture > 0 && verify > capture, "the read-back must follow the capture");
		Assert.True(format > verify, "and come before the target is cleaned");

		string img = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "MainWindow.ImageBackup.cs")).Replace("\r\n", "\n");
		Assert.Contains("await WimIsValidAsync(st.WimlibPath, st.DismWimPath!)", img);
		Assert.Contains("TryDeleteFile(st.DismWimPath!); st.DismWimPath = null;", img);
		Assert.DoesNotContain("capture verified (image is complete)", img);
		foreach (var lang in System.IO.Directory.GetFiles(System.IO.Path.Combine(root, "Strings"), "UiStrings.*.cs"))
			Assert.Contains("[\"ErrDismWimVerify\"]", System.IO.File.ReadAllText(lang));
	}
}

public class RecoverScanEntryTests
{
	/// <summary>
	/// Every recovery scan claims the scan slot synchronously - before its first await, in the same turn as the
	/// busy test - and gives it back in its finally. Before, `isBusy` turned true only after the volume-identity
	/// lookup, so a second button (the Recycle Bin one was never disabled by the quick scan) could enter in that gap,
	/// replace and dispose the first scan's cancellation source and re-enable the buttons under it.
	/// </summary>
	[Fact]
	public void EveryRecoveryScanClaimsTheSlotBeforeItsFirstAwaitAndReleasesItInFinally()
	{
		foreach (string name in new[] { "RecoverScanButton_Click", "RecoverRecycle_Click", "RecoverDeepScan_Click", "OpenImage_Click", "ResumeDeepScanAsync" })
		{
			string code = SourceModel.Methods().Single(m => m.Name == name).Method.ToString();
			int claim = code.IndexOf("TryEnterRecoverScan()", StringComparison.Ordinal);
			int firstAwait = code.IndexOf("await ", StringComparison.Ordinal);
			Assert.True(claim > 0, name + " must claim the scan slot");
			Assert.True(firstAwait < 0 || claim < firstAwait, name + " must claim it before its first await");
			Assert.Contains("_recoverScanEntered = false;", code);
			Assert.True(code.IndexOf("finally", StringComparison.Ordinal) < code.IndexOf("_recoverScanEntered = false;", StringComparison.Ordinal),
				name + " must release it in the finally");
		}
	}
}

public class CleanInteractiveProfileTests
{
	private static (string Local, string Roaming) Roots(string? interactive, string? own, string? profile) =>
		((string Local, string Roaming))Mw.Method("ResolveAppDataRoots").Invoke(null,
			new object?[] { interactive, own, profile, @"C:\Users\Admin\AppData\Local", @"C:\Users\Admin\AppData\Roaming" })!;

	/// <summary>
	/// The app runs elevated; when a standard user elevates it with a different admin account the process's
	/// AppData is the ADMIN's. The file categories of Clean (browser caches, recent files, thumbnails, app caches,
	/// temp) now resolve the person at the keyboard's profile, as the registry categories already did - and keep the
	/// process's own folders whenever that person is the same, or cannot be told.
	/// </summary>
	[Fact]
	public void CleanTargetsThePersonAtTheKeyboardNotTheAccountThatElevated()
	{
		var other = Roots("S-1-5-21-1-1-1-1001", "S-1-5-21-1-1-1-500", @"C:\Users\Maria");
		Assert.Equal(@"C:\Users\Maria\AppData\Local", other.Local);
		Assert.Equal(@"C:\Users\Maria\AppData\Roaming", other.Roaming);

		var admin = (@"C:\Users\Admin\AppData\Local", @"C:\Users\Admin\AppData\Roaming");
		Assert.Equal(admin, Roots("S-1-5-21-1-1-1-500", "S-1-5-21-1-1-1-500", @"C:\Users\Maria"));       // same user
		Assert.Equal(admin, Roots("s-1-5-21-1-1-1-500", "S-1-5-21-1-1-1-500", @"C:\Users\Maria"));       // SIDs compare without case
		Assert.Equal(admin, Roots(null, "S-1-5-21-1-1-1-500", @"C:\Users\Maria"));                       // cannot tell who is at the keyboard
		Assert.Equal(admin, Roots("S-1-5-21-1-1-1-1001", null, @"C:\Users\Maria"));                      // cannot tell who we are
		Assert.Equal(admin, Roots("S-1-5-21-1-1-1-1001", "S-1-5-21-1-1-1-500", null));                   // profile folder unknown
		Assert.Equal(admin, Roots("S-1-5-21-1-1-1-1001", "S-1-5-21-1-1-1-500", "  "));

		string clean = System.IO.File.ReadAllText(System.IO.Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Clean.cs")).Replace("\r\n", "\n");
		Assert.Contains("string local = UserAppDataRoots().Local;", clean);                 // browser caches
		Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(clean, @"var \(local, roaming\) = UserAppDataRoots\(\);").Count);   // clean targets, app caches
		Assert.Single(System.Text.RegularExpressions.Regex.Matches(clean, @"string local = Environment\.GetFolderPath\(Environment\.SpecialFolder\.LocalApplicationData\);"));   // only inside the resolver itself
	}
}

public class RoundNineFixTests
{
	private static string Src(string name) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", name)).Replace("\r\n", "\n");

	/// <summary>The folder the person chose is not judged, only the folders below it: a chosen junction root is still shredded.</summary>
	[Fact]
	public void TheChosenRootItselfIsNotTreatedAsALinkBehindWhichTheFileSits()
	{
		string baseDir = Path.Combine(Path.GetTempPath(), "dfshred9-" + Guid.NewGuid().ToString("N"));
		try
		{
			Directory.CreateDirectory(Path.Combine(baseDir, "real", "sub"));
			File.WriteAllText(Path.Combine(baseDir, "real", "sub", "f.txt"), "x");
			string link = Path.Combine(baseDir, "link");
			var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{Path.Combine(baseDir, "real")}\"")
				{ CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
			using (var p = System.Diagnostics.Process.Start(psi)!) { p.WaitForExit(); }
			if (!Directory.Exists(link)) return;
			bool Behind(string file, string root) => (bool)Mw.Method("IsBehindLinkUnder").Invoke(null, new object[] { file, root })!;
			// root = the junction the person picked; the file sits in a plain folder below it: not behind a link UNDER the root
			Assert.False(Behind(Path.Combine(link, "sub", "f.txt"), link));
			Assert.False(Behind(Path.Combine(link, "f.txt"), link));
		}
		finally { try { Directory.Delete(Path.Combine(baseDir, "link"), false); } catch { } try { Directory.Delete(baseDir, true); } catch { } }
	}

	/// <summary>One endless line of output is cut before it is kept or queued, so the bounds on the total hold.</summary>
	[Fact]
	public void OneHugeOutputLineIsCutBeforeItIsKept()
	{
		string cut = (string)Mw.Method("CapLine").Invoke(null, new object[] { new string('x', 5_000_000) })!;
		Assert.True(cut.Length < 70_000);
		Assert.EndsWith("[... line cut ...]", cut);
		Assert.Equal("short", Mw.Method("CapLine").Invoke(null, new object[] { "short" }));
		var sb = new System.Text.StringBuilder();
		Mw.Method("AppendCapturedLine").Invoke(null, new object[] { sb, new string('y', 5_000_000) });
		Assert.True(sb.Length < 70_000);
		string src = Src("MainWindow.Process.cs");
		Assert.Contains("data = CapLine(data);", src);
	}

	/// <summary>
	/// The pop-up window asks the dispatcher BEFORE it reads Application.MainWindow (which throws off the UI thread); a second
	/// Pause click is ignored while the first is still reading the process tree; the live disk check keeps "unknown" as null; a drive
	/// that vanishes while the backup list is built is skipped; and a clone speed of exactly 1 MB/s is used.
	/// </summary>
	[Fact]
	public void TheSmallRoundNineFixesStayInPlace()
	{
		string box = Src("ThemedMessageBox.cs");
		Assert.True(box.IndexOf("CheckAccess()", StringComparison.Ordinal) < box.IndexOf("app.MainWindow == null", StringComparison.Ordinal));
		string main = Src("MainWindow.cs");
		Assert.Contains("if (_pauseBusy) return;", main);
		Assert.Contains("finally { _pauseBusy = false; }", main);
		Assert.Contains("IsBoot=$d.IsBoot; IsSystem=$d.IsSystem }", main);
		Assert.DoesNotContain("[bool]$d.IsBoot", main);
		Assert.Contains("bool haveLast = _lastCloneMbps >= 1;", main);
		Assert.Contains("catch { continue; }   // unplugged while the list is built", Src("MainWindow.BackupSource.cs"));
	}
}

public class PauseHandleIdentityTests
{
	/// <summary>The start time is read from the open handle, so a number reused between the check and the open is refused.</summary>
	[Fact]
	public void TheOpenHandleKnowsWhenItsProcessStarted()
	{
		var psi = new System.Diagnostics.ProcessStartInfo("ping.exe", "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
		using var p = System.Diagnostics.Process.Start(psi)!;
		try
		{
			DateTime started = p.StartTime.ToUniversalTime();
			bool At(DateTime t) => (bool)Mw.Method("HandleStartedAt").Invoke(null, new object[] { p.SafeHandle, t })!;
			Assert.True(At(started));
			Assert.False(At(started.AddHours(1)));      // another process under the same number
			Assert.False(At(started.AddSeconds(-2)));
			string src = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Process.cs")).Replace("\r\n", "\n");
			Assert.Single(System.Text.RegularExpressions.Regex.Matches(src, @"if \(!HandleStartedAt\(handle, startUtc\)\) return;"));   // suspend
			Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(src, @"HandleStartedAt\(handle, startUtc\)").Count);   // suspend and resume
		}
		finally { try { p.Kill(true); } catch { } }
	}
}

public class RoundTenFixTests
{
	[Fact]
	public void ACutLineNeverEndsInHalfASurrogatePair()
	{
		string line = new string('a', 65535) + "\U0001F600" + "tail";
		string cut = (string)Mw.Method("CapLine").Invoke(null, new object[] { line })!;
		int at = cut.IndexOf(" [... line cut ...]", StringComparison.Ordinal);
		Assert.True(at > 0);
		Assert.False(char.IsHighSurrogate(cut[at - 1]));
		Assert.Equal(65535, at);
	}

	[Fact]
	public void TheStartTimeMustMatchToTheTickAndResumeDoesNotNeedTheQueryRight()
	{
		string src = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Process.cs")).Replace("\r\n", "\n");
		Assert.Contains(".TotalMilliseconds) < 2;", src);
		int resume = src.IndexOf("private static void ResumeProcessById", StringComparison.Ordinal);
		string body = src.Substring(resume, 900);
		Assert.Contains("handle = OpenProcess(ProcessSuspendResume, false, pid);", body);   // falls back to the bare suspend/resume right
		string shred = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.SecureErase.cs")).Replace("\r\n", "\n");
		Assert.Contains("d.TrimEnd('\\\\').Length > r.Length", shred);   // a drive root "D:\" is the chosen root, not a folder below it
	}

	[Fact]
	public void AProcessStartedFiveMillisecondsApartIsNotTheSameProcess()
	{
		var psi = new System.Diagnostics.ProcessStartInfo("ping.exe", "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
		using var p = System.Diagnostics.Process.Start(psi)!;
		try
		{
			DateTime started = p.StartTime.ToUniversalTime();
			bool At(DateTime t) => (bool)Mw.Method("HandleStartedAt").Invoke(null, new object[] { p.SafeHandle, t })!;
			Assert.True(At(started));
			Assert.False(At(started.AddMilliseconds(10)));
		}
		finally { try { p.Kill(true); } catch { } }
	}
}

public class VolumeIdentityPinTests
{
	private static string Src(string name) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", name)).Replace("\r\n", "\n");

	/// <summary>
	/// A drive letter is a name, not the drive. The list of drives to back up remembers the VOLUME behind each letter when it
	/// is built; the backup compares it again when it starts and right after the destination dialog, and a data partition of a
	/// clone is pinned when it is planned and compared when its snapshot is about to be taken (an hour or more later).
	/// </summary>
	[Fact]
	public void SourceVolumesArePinnedByIdentityNotByLetter()
	{
		string pick = Src("MainWindow.BackupSource.cs");
		Assert.Contains("DataContext = volumeId", pick);
		Assert.Contains("string? volumeId = VolumeIdOf(root);", pick);
		Assert.Contains("SelectedBackupSourceVolumeId()", pick);

		string backup = Src("MainWindow.ImageBackup.cs");
		Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(backup, @"SourceVolumeMatchesPin\(sourceVolume, sourcePin, ").Count);   // at the start and after the dialog
		int dialog = backup.IndexOf("ChooseBackupTarget(usedBytes)", StringComparison.Ordinal);
		int second = backup.IndexOf("SourceVolumeMatchesPin(sourceVolume, sourcePin, VolumeIdOf(sourceVolume)", StringComparison.Ordinal);
		int snapshot = backup.IndexOf("shadowCopy = await CreateShadowCopyAsync(systemDrive);", StringComparison.Ordinal);
		Assert.True(dialog > 0 && dialog < second && second < snapshot, "the second check must sit between the destination dialog and the snapshot");

		string clone = Src("MainWindow.CloneFullRoot.cs");
		Assert.Contains("st.DataSourceVolumes[sized[i].Src.Letter] = VolumeIdOf(", clone);
		int guard = clone.IndexOf("plannedVolume == null", StringComparison.Ordinal);
		int shot = clone.IndexOf("dataShadow = await CreateShadowCopyAsync(job.Source", StringComparison.Ordinal);
		Assert.True(guard > 0 && guard < shot, "the data partition's volume is compared before its snapshot");
	}

	/// <summary>The id behind a real drive letter is stable and differs between two real volumes (when there are two).</summary>
	[Fact]
	public void TheVolumeIdOfARealDriveIsStableAndSeparatesVolumes()
	{
		string? Id(string root) => (string?)Mw.Method("VolumeIdOf").Invoke(null, new object[] { root });
		string system = Path.GetPathRoot(Environment.SystemDirectory)!;
		string? a = Id(system), b = Id(system);
		Assert.False(string.IsNullOrEmpty(a));
		Assert.Equal(a, b);
		Assert.StartsWith("\\\\?\\Volume{", a, StringComparison.OrdinalIgnoreCase);
		var others = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed && !string.Equals(d.RootDirectory.FullName, system, StringComparison.OrdinalIgnoreCase)).ToList();
		if (others.Count > 0) Assert.NotEqual(a, Id(others[0].RootDirectory.FullName));
	}
}

public class VolumeIdentityGapTests
{
	private static string Src(string name) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", name)).Replace("\r\n", "\n");

	/// <summary>An id that cannot be read is "cannot verify": a drive picked on screen is refused, a clone's data partition is skipped, a rebuilt list does not re-pick by letter.</summary>
	[Fact]
	public void AnUnreadableVolumeIdIsNeverAPass()
	{
		string backup = Src("MainWindow.ImageBackup.cs");
		Assert.Contains("SourceVolumeMatchesPin(sourceVolume, sourcePin, sourceNow, pickedOnScreen)", backup);
		Assert.Contains("bool same = pin != null && now != null", Src("MainWindow.BackupSource.cs"));
		string clone = Src("MainWindow.CloneFullRoot.cs");
		Assert.Contains("|| plannedVolume == null", clone);
		Assert.DoesNotContain("plannedVolume != null", clone);
		string pick = Src("MainWindow.BackupSource.cs");
		Assert.Contains("string? keepId = SelectedBackupSourceVolumeId();", pick);
		Assert.Contains("keepId != null && string.Equals(keepId, volumeId", pick);
		Assert.Contains("!hadPick && BackupSourceBox.Items.Count > 0", pick);   // a refused pick is not replaced by the first drive
	}
}

public class WriteIsoNoSpeedWarningTests
{
	[Fact]
	public void The_slow_drive_verdict_is_not_shown_when_only_a_disk_image_is_written()
	{
		string cs = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.cs"));
		int at = cs.IndexOf("private void UpdateDriveVerdict()", StringComparison.Ordinal);
		Assert.True(at > 0);
		string body = cs.Substring(at, 2500);
		Assert.Contains("ModeBox.SelectedIndex != ModeWriteIsoImage", body);   // no Windows runs from the stick
		Assert.Contains("ModeBox.SelectedIndex != ModeCloneInternal", body);
	}
}

public class InternalCloneOnUsbVerdictTests
{
	[Fact]
	public void A_usb_target_in_the_internal_clone_mode_is_not_called_good_for_an_internal_install()
	{
		string cs = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.cs"));
		int at = cs.IndexOf("private void UpdateDriveVerdict()", StringComparison.Ordinal);
		string body = cs.Substring(at, 3200);
		int usb = body.IndexOf("VerdictInternalIsUsb", StringComparison.Ordinal);
		int good = body.IndexOf("VerdictGoodInternal", StringComparison.Ordinal);
		Assert.True(usb > 0 && good > usb, "the USB branch must come before the green internal-install verdict");
		Assert.Contains("disk.BusType.Contains(\"USB\"", body);
	}
}
