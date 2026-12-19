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
