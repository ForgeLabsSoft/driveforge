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
