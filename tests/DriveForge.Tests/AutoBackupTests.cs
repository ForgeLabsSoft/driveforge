using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace DriveForge.Tests;

/// <summary>An unattended run that deletes files: exactly which ones is the thing to pin down.</summary>
public sealed class AutoBackupTests
{
	[Fact]
	public void OnlyItsOwnOldBackupsAreChosenForDeletion()
	{
		string folder = Path.Combine(Path.GetTempPath(), "df-auto-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		try
		{
			foreach (string name in new[]
			{
				"DriveForge-auto-20261201-020000.wim", "DriveForge-auto-20261208-020000.wim", "DriveForge-auto-20261215-020000.wim",
				"DriveForge-auto-20261101-020000.wim.dfnew", "DriveForge-backup-20200101-000000.wim", "DriveForge-auto-20200101-000000 keep.wim",
				"DriveForge-auto-20200101-000000.wim.bak", "poze.wim",
			}) File.WriteAllText(Path.Combine(folder, name), "x");

			var old = (List<string>)Mw.Method("OldAutoBackups").Invoke(null, new object[] { folder, 2 })!;

			Assert.Equal(new[] { "DriveForge-auto-20261101-020000.wim.dfnew", "DriveForge-auto-20261201-020000.wim" },
				old.Select(f => Path.GetFileName(f)).OrderBy(n => n, StringComparer.Ordinal));
			var none = (List<string>)Mw.Method("OldAutoBackups").Invoke(null, new object[] { folder, 0 })!;
			Assert.DoesNotContain(none, f => f.EndsWith("20261215-020000.wim", StringComparison.Ordinal));   // the newest always stays
		}
		finally { Directory.Delete(folder, recursive: true); }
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
		string xml = Mw.Call<string>("BuildCloneTaskXml", @"C:\a.exe", "--auto-backup", true, "S-1-5-21-1-2-3-1001", new DateTime(2026, 12, 16));
		Assert.Contains("StartWhenAvailable", Mw.Call<string>("WithCatchUp", xml));
	}
}
