using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace DriveForge.Tests;

/// <summary>An unattended run that deletes files: exactly which ones is the thing to pin down.</summary>
public sealed class AutoBackupTests
{
	private static List<string> Old(string folder, int keep, string current, string machine = "PC1", DateTime? now = null) =>
		(List<string>)Mw.Method("OldAutoBackups").Invoke(null, new object[] { folder, keep, current, machine, now ?? DateTime.UtcNow })!;

	private static string Temp()
	{
		string folder = Path.Combine(Path.GetTempPath(), "df-auto-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		return folder;
	}

	[Fact]
	public void OnlyItsOwnOldBackupsAreChosenForDeletion()
	{
		string folder = Temp();
		try
		{
			foreach (string name in new[]
			{
				"DriveForge-auto-PC1-20261201-020000.wim", "DriveForge-auto-PC1-20261208-020000.wim", "DriveForge-auto-PC1-20261215-020000.wim",
				"DriveForge-auto-PC1-20261101-020000.wim.dfnew", "DriveForge-backup-20200101-000000.wim", "DriveForge-auto-PC1-20200101-000000 keep.wim",
				"DriveForge-auto-PC1-20200101-000000.wim.bak", "poze.wim", "DriveForge-auto-20200101-000000.wim",
				"DriveForge-auto-PC2-20200101-000000.wim",   // another computer's, on the same share
			}) File.WriteAllText(Path.Combine(folder, name), "x");
			File.SetLastWriteTimeUtc(Path.Combine(folder, "DriveForge-auto-PC1-20261101-020000.wim.dfnew"), DateTime.UtcNow.AddDays(-3));
			string current = Path.Combine(folder, "DriveForge-auto-PC1-20261215-020000.wim");

			Assert.Equal(new[] { "DriveForge-auto-PC1-20261101-020000.wim.dfnew", "DriveForge-auto-PC1-20261201-020000.wim" },
				Old(folder, 2, current).Select(f => Path.GetFileName(f)).OrderBy(n => n, StringComparer.Ordinal));
			Assert.DoesNotContain(Old(folder, 0, current), f => f.EndsWith("20261215-020000.wim", StringComparison.Ordinal));   // the newest always stays
		}
		finally { Directory.Delete(folder, recursive: true); }
	}

	[Fact]
	public void ABackupJustMadeIsNeverDeletedEvenWhenTheClockWasSetBack()
	{
		string folder = Temp();
		try
		{
			foreach (string name in new[] { "DriveForge-auto-PC1-20261218-020000.wim", "DriveForge-auto-PC1-20261219-020000.wim", "DriveForge-auto-PC1-20261210-020000.wim" })
				File.WriteAllText(Path.Combine(folder, name), "x");
			string current = Path.Combine(folder, "DriveForge-auto-PC1-20261210-020000.wim");   // oldest by name, newest in fact

			List<string> old = Old(folder, 2, current);

			Assert.DoesNotContain(old, f => Path.GetFileName(f).Contains("20261210"));
			Assert.Single(old);   // the new one and one more are kept
		}
		finally { Directory.Delete(folder, recursive: true); }
	}

	[Fact]
	public void AHalfWrittenFileFromTodayMayBeAnotherRunsAndIsLeftAlone()
	{
		string folder = Temp();
		try
		{
			File.WriteAllText(Path.Combine(folder, "DriveForge-auto-PC1-20261219-020000.wim.dfnew"), "x");
			File.WriteAllText(Path.Combine(folder, "DriveForge-auto-PC1-20261219-030000.wim"), "x");
			Assert.Empty(Old(folder, 2, Path.Combine(folder, "DriveForge-auto-PC1-20261219-030000.wim")));
		}
		finally { Directory.Delete(folder, recursive: true); }
	}

	[Fact]
	public void ExtractedFilesNeverGoIntoAFolderThatAlreadyExists()
	{
		string parent = Temp();
		try
		{
			var when = new DateTime(2026, 12, 19, 9, 0, 0);
			string first = Mw.Call<string>("NewExtractFolder", parent, when);
			File.WriteAllText(Path.Combine(first, "mine.txt"), "x");
			string second = Mw.Call<string>("NewExtractFolder", parent, when);
			Assert.NotEqual(first, second);
			Assert.True(File.Exists(Path.Combine(first, "mine.txt")));
			Assert.Empty(Directory.GetFileSystemEntries(second));
		}
		finally { Directory.Delete(parent, recursive: true); }
	}

	[Fact]
	public void TheScheduledCommandLineIsReadBack()
	{
		var args = new object?[] { new[] { "DriveForge.exe", "--auto-backup", "--folder=D:\\Copii de rezerva\\.", "--keep=5" }, null, null };
		Assert.True((bool)Mw.Method("TryGetAutoBackupRequest").Invoke(null, args)!);
		Assert.Equal("D:\\Copii de rezerva\\.", args[1]);
		Assert.Equal(5, args[2]);
	}

	[Fact]
	public void AMissedNightIsCaughtUp()
	{
		string xml = ScheduledCloneDefinition.BuildTaskXml(@"C:\a.exe", "--auto-backup", true, "S-1-5-21-1-2-3-1001", new DateTime(2026, 12, 16));
		string caught = Mw.Call<string>("WithCatchUp", xml);
		Assert.Contains("StartWhenAvailable", caught);
		Assert.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>", caught);   // unplugging must not cut a backup short
	}
}
