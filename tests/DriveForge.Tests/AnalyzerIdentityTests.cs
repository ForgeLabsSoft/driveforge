using System;
using System.IO;
using Xunit;

namespace DriveForge.Tests;

public sealed class AnalyzerIdentityTests
{
	private static string NewDir()
	{
		string d = Path.Combine(Path.GetTempPath(), "df-an-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(d);
		return d;
	}

	[Fact]
	public void TheFileThatWasScannedIsRecognised()
	{
		string d = NewDir();
		try
		{
			string p = Path.Combine(d, "a.bin");
			File.WriteAllBytes(p, new byte[1000]);
			var fi = new FileInfo(p);
			Assert.True(MainWindow.StillTheScannedFile(p, 1000, fi.LastWriteTime));
		}
		finally { Directory.Delete(d, true); }
	}

	[Fact]
	public void AFileOfAnotherSizeAtTheSamePathIsNotTheScannedFile()
	{
		string d = NewDir();
		try
		{
			string p = Path.Combine(d, "a.bin");
			File.WriteAllBytes(p, new byte[1000]);
			var when = new FileInfo(p).LastWriteTime;
			File.WriteAllBytes(p, new byte[1001]);
			File.SetLastWriteTime(p, when);
			Assert.False(MainWindow.StillTheScannedFile(p, 1000, when));
		}
		finally { Directory.Delete(d, true); }
	}

	[Fact]
	public void AFileWithAnotherModifiedTimeIsNotTheScannedFile()
	{
		string d = NewDir();
		try
		{
			string p = Path.Combine(d, "a.bin");
			File.WriteAllBytes(p, new byte[1000]);
			var when = new FileInfo(p).LastWriteTime;
			File.SetLastWriteTime(p, when.AddHours(1));
			Assert.False(MainWindow.StillTheScannedFile(p, 1000, when));
			File.SetLastWriteTime(p, when.AddSeconds(1));
			Assert.True(MainWindow.StillTheScannedFile(p, 1000, when), "FAT rounds timestamps to two seconds");
		}
		finally { Directory.Delete(d, true); }
	}

	[Fact]
	public void AFolderOrAMissingPathIsNeverTheScannedFile()
	{
		string d = NewDir();
		try
		{
			Assert.False(MainWindow.StillTheScannedFile(d, 0, Directory.GetLastWriteTime(d)));
			Assert.False(MainWindow.StillTheScannedFile(Path.Combine(d, "missing.bin"), 0, DateTime.Now));
		}
		finally { Directory.Delete(d, true); }
	}

	[Fact]
	public void TheDeleteHandlerHandsOverOnlyFilesThatPassTheScannedFileCheck()
	{
		string code = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Analyze.cs"));
		int filter = code.IndexOf("paths.Where(p => Unchanged(p.Path))", StringComparison.Ordinal);
		int shell = code.IndexOf("SHFileOperation(ref op)", StringComparison.Ordinal);
		Assert.True(filter > 0 && shell > filter, "the filter must run before the shell is called");
		Assert.DoesNotContain("File.Exists(m.FullPath)", code.Substring(code.IndexOf("Cross-grid last-copy safety", StringComparison.Ordinal), 2500));
	}
}

public sealed class AnalyzerProtectionTests
{
	[Theory]
	[InlineData(@"C:\", @"C:\")]
	[InlineData(@"C:\Data\", @"C:\Data")]
	[InlineData(@"\\server\share\", @"\\server\share")]
	[InlineData(@"D:\Master", @"D:\Master")]
	public void ADriveRootKeepsItsSeparatorAndOtherPathsLoseIt(string input, string expected) =>
		Assert.Equal(expected, MainWindow.TrimSeparator(input));

	[Fact]
	public void ProtectingAWholeDriveProtectsEveryFileOnIt()
	{
		string? cwd = Environment.CurrentDirectory;
		string drive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!;
		try
		{
			// the drive-relative "C:" means the current folder of C: - make that something other than the root
			Environment.CurrentDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
			Assert.True(MainWindow.UnderFolder(Path.Combine(drive, "Data", "Original.jpg"), drive));
			Assert.True(MainWindow.UnderFolder(Path.Combine(drive, "Users", "x.txt"), drive));
		}
		finally { Environment.CurrentDirectory = cwd; }
	}

	private static string Junction(string link, string target)
	{
		var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
		p.WaitForExit();
		Assert.Equal(0, p.ExitCode);
		return link;
	}

	[Fact]
	public void AFileReachedThroughAJunctionIsInsideTheFolderTheJunctionPointsTo()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-jn-" + Guid.NewGuid().ToString("N"));
		string master = Path.Combine(root, "Master");
		string scan = Path.Combine(root, "Scan");
		Directory.CreateDirectory(master); Directory.CreateDirectory(scan);
		try
		{
			File.WriteAllText(Path.Combine(master, "Original.jpg"), "x");
			string link = Junction(Path.Combine(scan, "Documents"), master);
			string viaLink = Path.Combine(link, "Original.jpg");
			Assert.False(MainWindow.UnderFolder(viaLink, master), "by name alone the junction hides the file");
			Assert.True(MainWindow.UnderFolderThroughLinks(viaLink, master));
			Assert.False(MainWindow.UnderFolderThroughLinks(Path.Combine(scan, "other.txt"), master));
		}
		finally { try { Directory.Delete(Path.Combine(scan, "Documents")); } catch { } Directory.Delete(root, true); }
	}

	[Fact]
	public void TheDeleteHandlerRefusesProtectedFilesBeforeCallingTheShell()
	{
		string code = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Analyze.cs"));
		int guard = code.IndexOf("UnderFolderThroughLinks(p.Path, g)", StringComparison.Ordinal);
		int shell = code.IndexOf("SHFileOperation(ref op)", StringComparison.Ordinal);
		Assert.True(guard > 0 && shell > guard);
	}
}
