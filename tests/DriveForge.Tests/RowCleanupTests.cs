using System;
using System.IO;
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
