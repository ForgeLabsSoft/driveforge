using System;
using System.IO;
using Xunit;

namespace DriveForge.Tests;

public sealed class AnalyzerSafetyTests
{
	[Theory]
	[InlineData(@"C:\Tools\setup.exe", true)]
	[InlineData(@"D:\x\run.BAT", true)]
	[InlineData(@"D:\x\a.ps1", true)]
	[InlineData(@"D:\x\shortcut.lnk", true)]
	[InlineData(@"D:\x\page.hta", true)]
	[InlineData(@"D:\x\driver.sys", true)]
	[InlineData(@"D:\x\photo.jpg", false)]
	[InlineData(@"D:\x\movie.mkv", false)]
	[InlineData(@"D:\x\notes.txt", false)]
	[InlineData(@"D:\x\archive.zip", false)]
	public void ProgramsAndScriptsAreShownNotRun(string path, bool runs) =>
		Assert.Equal(runs, MainWindow.WouldRunAsProgram(path));

	[Fact]
	public void BothDoubleClickPathsGoThroughTheOneGuardedOpener()
	{
		string code = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Analyze.cs"));
		Assert.DoesNotContain("new ProcessStartInfo(rowRef.FullPath)", code);
		Assert.DoesNotContain("new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }\r\n\t}\r\n\r\n\tprivate void AnalyzeGrid_SelectionChanged", code);
		Assert.Contains("OpenScannedFile(rowRef.FullPath)", code);
	}

	[Theory]
	[InlineData("", true, "")]
	[InlineData("   ", true, "")]
	[InlineData(@"D:\Photos", true, @"D:\Photos")]
	[InlineData(@"D:\Photos\", true, @"D:\Photos")]
	[InlineData(@"C:\", true, @"C:\")]
	[InlineData("Photos", false, "")]
	[InlineData("C:", false, "")]
	[InlineData(@"D:Photos", false, "")]
	[InlineData("D:\\Pho<>tos", false, "")]
	public void AProtectedFolderIsEmptyOrAFullPathAndNothingElse(string raw, bool ok, string expected)
	{
		Assert.Equal(ok, MainWindow.TryNormalizeProtectedFolder(raw, out string full));
		if (ok) Assert.Equal(expected, full);
	}

	[Fact]
	public void TheDeleteHandlerAsksAboutAnUnreadableProtectedFolderBeforeAnythingElse()
	{
		string code = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Analyze.cs"));
		int handler = code.IndexOf("private async void AnalyzeDelete_Click", StringComparison.Ordinal);
		int stamp = code.IndexOf("out bool masterUnreadable", handler, StringComparison.Ordinal);
		int refuse = code.IndexOf("if (masterUnreadable)", handler, StringComparison.Ordinal);
		int collect = code.IndexOf("paths.AddRange", handler, StringComparison.Ordinal);
		Assert.True(handler > 0 && stamp > handler && refuse > stamp && collect > refuse);
	}

	[Fact]
	public void OnlyTheRecycleBinItemThisDeletionMadeIsRestored()
	{
		var since = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Local);
		Assert.True(MainWindow.IsThisDeletion(since.AddSeconds(1), since, 500, 500));
		Assert.True(MainWindow.IsThisDeletion(since.AddSeconds(-3), since, 500, 500), "a few seconds of clock slack");
		Assert.False(MainWindow.IsThisDeletion(since.AddDays(-7), since, 500, 500), "an older version of the same path");
		Assert.False(MainWindow.IsThisDeletion(since.AddSeconds(1), since, 501, 500), "another size is another file");
		Assert.False(MainWindow.IsThisDeletion(DateTime.MinValue, since, 500, 500), "an unreadable date proves nothing");
		Assert.False(MainWindow.IsThisDeletion(since.AddSeconds(1), since, -1, 500), "an unreadable size proves nothing");
	}

	[Fact]
	public void TheUtcReadingOfTheShellDateIsAccepted()
	{
		var since = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Local);
		Assert.True(MainWindow.IsThisDeletion(since.AddSeconds(1).ToUniversalTime(), since, 10, 10));
	}

	[Fact]
	public void RestoreSkipsAPathThatNowHoldsSomethingElse()
	{
		string code = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Analyze.cs"));
		int skip = code.IndexOf("if (File.Exists(kv.Key)) continue;", StringComparison.Ordinal);
		int verb = code.IndexOf("InvokeVerb(\"undelete\")", StringComparison.Ordinal);
		Assert.True(skip > 0 && verb > skip);
	}
}

public sealed class AnalyzerResultOwnershipTests
{
	private static string Code => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Analyze.cs"));

	[Fact]
	public void AThumbnailIsKeyedByTheFileNotJustItsPath()
	{
		string dir = Path.Combine(Path.GetTempPath(), "df-th-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			string p = Path.Combine(dir, "001.jpg");
			File.WriteAllBytes(p, new byte[100]);
			string before = MainWindow.ThumbnailKey(p);
			Assert.Equal(before, MainWindow.ThumbnailKey(p));
			File.WriteAllBytes(p, new byte[101]);
			Assert.NotEqual(before, MainWindow.ThumbnailKey(p));
			string sized = MainWindow.ThumbnailKey(p);
			File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddDays(-3));
			Assert.NotEqual(sized, MainWindow.ThumbnailKey(p));
			Assert.Equal(Path.Combine(dir, "gone.jpg"), MainWindow.ThumbnailKey(Path.Combine(dir, "gone.jpg")).Split('|')[0]);
		}
		finally { Directory.Delete(dir, true); }
	}

	[Fact]
	public void SmartCleanDoesNotReuseResultsOfAnotherFolder()
	{
		string c = Code;
		int start = c.IndexOf("private async void AnalyzeSmartClean_Click", StringComparison.Ordinal);
		string body = c.Substring(start, 900);
		Assert.Contains("_dupesRoot", body);
		Assert.Contains("FullFolder(AnalyzePathBox", body);
	}

	[Fact]
	public void ASimilarPhotoScanOfAnotherFolderEmptiesTheLargestFilesGrid()
	{
		string c = Code;
		int sim = c.IndexOf("string simRoot = FullFolder(root);", StringComparison.Ordinal);
		Assert.True(sim > 0);
		string after = c.Substring(sim, 400);
		Assert.Contains("BigFilesGrid.ItemsSource = null", after);
	}

	[Fact]
	public void DoubleClickOpensTheRowOfTheGridThatWasClicked()
	{
		string c = Code;
		int h = c.IndexOf("private void AnalyzeRow_DoubleClick", StringComparison.Ordinal);
		string body = c.Substring(h, 600);
		Assert.Contains("ReferenceEquals(sender, BigFilesGrid)", body);
		Assert.DoesNotContain("DupesGrid?.SelectedItem as DupRow)?.FullPath ??", body);
	}

	[Fact]
	public void AGreenKeeperTickedInLargestFilesIsNotDeleted()
	{
		string c = Code;
		int h = c.IndexOf("private async void AnalyzeDelete_Click", StringComparison.Ordinal);
		string body = c.Substring(h, 4000);
		Assert.Contains("keptByDupes", body);
		Assert.Contains("!keptByDupes.Contains(x.FullPath)", body);
	}

	[Fact]
	public void FileHashesAreKeyedByExactPathSoCaseSensitiveFoldersKeepTwoFilesApart()
	{
		string c = Code;
		Assert.DoesNotContain("ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase)", c);
	}
}

public sealed class AnalyzerLimitsTests
{
	private static string Code => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Analyze.cs"));

	[Fact]
	public void HashingAFileChecksStopBetweenPiecesAndNeverInOneUninterruptibleCall()
	{
		string c = Code;
		int h = c.IndexOf("private string HashFile(string path)", StringComparison.Ordinal);
		Assert.True(h > 0);
		string body = c.Substring(h, 900);
		Assert.Contains("_analyzerStop", body);
		Assert.DoesNotContain("ComputeHash(fs)", body);
	}

	[Fact]
	public void TheHashOfAFileIsStillItsSha256()
	{
		string p = Path.Combine(Path.GetTempPath(), "df-hash-" + Guid.NewGuid().ToString("N"));
		byte[] data = new byte[3 * 1024 * 1024 + 17];
		new Random(7).NextBytes(data);
		File.WriteAllBytes(p, data);
		try
		{
			var w = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
			string got = (string)typeof(MainWindow).GetMethod("HashFile", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(w, new object[] { p })!;
			Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)), got);
		}
		finally { File.Delete(p); }
	}

	[Fact]
	public void ThePictureSizeIsReadFromTheHeaderBeforeAnythingIsDecoded()
	{
		string c = Code;
		int h = c.IndexOf("private static ulong? ComputeDHash", StringComparison.Ordinal);
		string body = c.Substring(h, 700);
		Assert.True(body.IndexOf("MaxDecodedPixels", StringComparison.Ordinal) < body.IndexOf("new System.Drawing.Bitmap(header)", StringComparison.Ordinal));   // the decode reads the SAME open stream the size was read from
	}

	[Fact]
	public void UndoHoldsTheAnalyzerBusyFlagWhileItWalksTheRecycleBin()
	{
		string c = Code;
		int h = c.IndexOf("private async void AnalyzeUndo_Click", StringComparison.Ordinal);
		string body = c.Substring(h, 1200);
		Assert.Contains("_analyzerBusy = true", body);
		Assert.Contains("finally { _analyzerBusy = false; }", body);
	}
}

public sealed class SimilarPhotoHashTests
{
	[Fact]
	public void AnOrdinaryPictureStillGetsAHashAndTheSameOneTwice()
	{
		string p = Path.Combine(Path.GetTempPath(), "df-dh-" + Guid.NewGuid().ToString("N") + ".png");
		using (var bmp = new System.Drawing.Bitmap(64, 48))
		{
			using (var g = System.Drawing.Graphics.FromImage(bmp)) { g.Clear(System.Drawing.Color.Navy); g.FillEllipse(System.Drawing.Brushes.Yellow, 8, 8, 30, 30); }
			bmp.Save(p, System.Drawing.Imaging.ImageFormat.Png);
		}
		try
		{
			var m = typeof(MainWindow).GetMethod("ComputeDHash", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
			var a = (ulong?)m.Invoke(null, new object[] { p });
			var b = (ulong?)m.Invoke(null, new object[] { p });
			Assert.NotNull(a);
			Assert.Equal(a, b);
		}
		finally { File.Delete(p); }
	}
}
