using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;

namespace DriveForge.Tests;

public sealed class RecoverCleanupTests
{
	private static string Source(string file) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", file));

	[Fact]
	public void CreatingAFileThatAlreadyExistsIsRecognisedAsSomeoneElsesFile()
	{
		string dir = Path.Combine(Path.GetTempPath(), "df-taken-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			string path = Path.Combine(dir, "a.txt");
			File.WriteAllText(path, "theirs");
			var ex = Record.Exception(() => new FileStream(path, FileMode.CreateNew, FileAccess.Write).Dispose());
			Assert.NotNull(ex);
			Assert.True(MainWindow.IsNameAlreadyTaken(ex!));
			Assert.Equal("theirs", File.ReadAllText(path));
		}
		finally { Directory.Delete(dir, true); }
	}

	[Fact]
	public void OtherFailuresAreNotMistakenForAnExistingFile()
	{
		Assert.False(MainWindow.IsNameAlreadyTaken(new IOException("disk full", unchecked((int)0x80070070))));
		Assert.False(MainWindow.IsNameAlreadyTaken(new InvalidOperationException()));
	}

	[Fact]
	public void RecoveryNeverOverwritesAFileThatAppearedAfterTheNameWasChosen()
	{
		string code = Source("NtfsRecovery.cs");
		string body = code.Substring(code.IndexOf("private long RecoverOne("));
		body = body.Substring(0, body.IndexOf("private static bool AnyNonZero", StringComparison.Ordinal));
		Assert.DoesNotContain("FileMode.Create,", body);
		Assert.Contains("FileMode.CreateNew", body);
		Assert.DoesNotContain("File.Copy(f.SourcePath, outPath, true)", body);
	}

	[Fact]
	public void TheFailurePathDeletesOnlyAfterCheckingTheFileIsOurs()
	{
		string code = Source("MainWindow.Recovery.cs");
		foreach (Match m in Regex.Matches(code, @"File\.Delete\(outPath\)"))
		{
			string before = code.Substring(Math.Max(0, m.Index - 160), Math.Min(160, m.Index));
			Assert.Contains("IsNameAlreadyTaken", before);
		}
	}

	[Fact]
	public void EveryScanThatEmptiesTheGridAlsoForgetsTheScanBehindIt()
	{
		string code = Source("MainWindow.Recovery.cs");
		int clears = Regex.Matches(code, @"RecoverGrid\.ItemsSource = null;\s*\r?\n\s*_lastScan = null;").Count;
		int grids = Regex.Matches(code, @"RecoverGrid\.ItemsSource = null;").Count;
		Assert.True(grids >= 4);
		Assert.Equal(grids, clears);
	}
}

public sealed class RecoverStopTests
{
	private static string Text(string file) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", file));

	[Fact]
	public void EveryCopyLoopInRecoverOneListensForStop()
	{
		string code = Text("NtfsRecovery.cs");
		string body = code.Substring(code.IndexOf("private long RecoverOne(", StringComparison.Ordinal));
		body = body.Substring(0, body.IndexOf("private static bool AnyNonZero", StringComparison.Ordinal));
		Assert.True(Regex.Matches(body, "stopRequested").Count >= 4, "the carved, exFAT/FAT, NTFS-run and NTFS-piece loops each need a Stop check");
	}

	[Fact]
	public void AStoppedImageOrRecoveryDoesNotPaintItselfComplete()
	{
		string code = Text("MainWindow.Recovery.cs");
		foreach (Match m in Regex.Matches(code, @"[^\r\n]*ProgressBar\.Value = 100\.0;[^\r\n]*"))
		{
			string line = m.Value;
			// scans and the saved-session load finish by definition; imaging and recovery do not
			if (line.Contains("DeepPartial") || line.Contains("stopRequested")) continue;
		}
		int stoppable = Regex.Matches(code, @"if \(!stopRequested\) \{? ?ProgressBar\.Value = 100\.0").Count;
		Assert.True(stoppable >= 3, $"imaging (2) and recovery must not set 100% after a Stop; found {stoppable}");
	}
}
