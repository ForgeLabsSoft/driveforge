using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace DriveForge.Tests;

/// <summary>Recovery: sizes that lie, a destination that is really the source, and a folder that is really a link.</summary>
public sealed class RecoverSafetyTests
{
	[Fact]
	public void ASizeThatClaimsEverythingDoesNotThrowOrWrap()
	{
		Assert.Equal(long.MaxValue, Mw.Call<long>("SaturatingSum", new long[] { long.MaxValue, 1 }));
		Assert.Equal(6L, Mw.Call<long>("SaturatingSum", new long[] { 1, 2, 3, -50 }));
		Assert.Equal(long.MaxValue, Mw.Call<long>("SaturatingDouble", 1L << 62));
		Assert.Equal(8L, Mw.Call<long>("SaturatingDouble", 4L));
	}

	[Fact]
	public void TheSameFileIsRecognisedHoweverItIsWritten()
	{
		string dir = Path.Combine(Path.GetTempPath(), "df-same-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			string image = Path.Combine(dir, "Original.ZIP");
			Assert.True(Mw.Call<bool>("IsSameFile", image, Path.Combine(dir, "sub", "..", "original.zip")));
			Assert.False(Mw.Call<bool>("IsSameFile", image, Path.Combine(dir, "other.zip")));
		}
		finally { Directory.Delete(dir, true); }
	}

	[Fact]
	public void AFolderThatIsReallyAJunctionIsSeenAndAnOrdinaryOneIsNot()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-link-" + Guid.NewGuid().ToString("N"));
		string elsewhere = Path.Combine(root, "elsewhere"), output = Path.Combine(root, "out");
		Directory.CreateDirectory(elsewhere); Directory.CreateDirectory(Path.Combine(output, "plain", "deep"));
		try
		{
			var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(output, "Photos")}\" \"{elsewhere}\"") { CreateNoWindow = true, UseShellExecute = false })!;
			p.WaitForExit();
			Assert.Equal(0, p.ExitCode);
			Assert.True(Mw.Call<bool>("CrossesReparsePoint", output, Path.Combine(output, "Photos", "2019")));
			Assert.False(Mw.Call<bool>("CrossesReparsePoint", output, Path.Combine(output, "plain", "deep")));
		}
		finally
		{
			try { Directory.Delete(Path.Combine(output, "Photos")); } catch { }   // the link itself, never what it points at
			Directory.Delete(root, true);
		}
	}

	[Fact]
	public void ADestinationOnTheSourceVolumeIsRecognised()
	{
		char system = Path.GetPathRoot(Environment.SystemDirectory)![0];
		Assert.True(Mw.Call<bool>("IsOnVolumeOf", Path.Combine(Path.GetTempPath(), "x.img"), system));
		Assert.False(Mw.Call<bool>("IsOnVolumeOf", @"\\localhost\share\x.img", system));
	}
}

/// <summary>A partition table whose checksums are right but whose addresses would make a move write over data.</summary>
public sealed class GptGeometryTests
{
	private static object Table(Action<object>? tweak = null)
	{
		Type t = typeof(MainWindow).GetNestedType("GptInfo", System.Reflection.BindingFlags.NonPublic)!;
		object g = Activator.CreateInstance(t, nonPublic: true)!;
		void Set(string n, object v) => t.GetField(n)!.SetValue(g, v);
		Set("SectorSize", 512); Set("HeaderSize", 92); Set("NumEntries", 128); Set("EntrySize", 128);
		Set("PrimaryEntriesLBA", 2L); Set("FirstUsableLBA", 34L); Set("LastUsableLBA", 999966L);
		Set("BackupEntriesLBA", 999967L); Set("BackupHeaderLBA", 999999L);
		var entries = new byte[128 * 128];
		entries[0] = 1; BitConverter.GetBytes(2048L).CopyTo(entries, 32); BitConverter.GetBytes(500000L).CopyTo(entries, 40);
		Set("Entries", entries);
		tweak?.Invoke(g);
		return g;
	}

	private static string? Problem(object g) => (string?)Mw.Method("GptGeometryProblem").Invoke(null, new[] { g });

	[Fact] public void AnOrdinaryTableIsAccepted() => Assert.Null(Problem(Table()));

	[Fact]
	public void ABackupTableThatWouldLandInsideAPartitionIsRefused()
	{
		object g = Table(x => { var t = x.GetType(); t.GetField("BackupHeaderLBA")!.SetValue(x, 10000L); t.GetField("BackupEntriesLBA")!.SetValue(x, 9968L); });
		Assert.NotNull(Problem(g));
	}

	[Fact]
	public void AnAddressThatWouldWrapWhenMultipliedIsRefused()
	{
		object g = Table(x => x.GetType().GetField("BackupHeaderLBA")!.SetValue(x, (1L << 55) + 10000));
		Assert.NotNull(Problem(g));
	}

	[Fact]
	public void AUsableRangeThatReachesTheHeaderIsRefused()
	{
		object g = Table(x => x.GetType().GetField("FirstUsableLBA")!.SetValue(x, 0L));
		Assert.NotNull(Problem(g));
	}
}
