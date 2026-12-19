using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace DriveForge.Tests;

/// <summary>What a deleting or overwriting tool must refuse to touch: other names of a file, linked folders, foreign files.</summary>
public sealed class FileSafetyTests
{
	private static string Temp()
	{
		string folder = Path.Combine(Path.GetTempPath(), "df-safe-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		return folder;
	}

	private static void Cmd(string arguments)
	{
		using var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + arguments) { CreateNoWindow = true, UseShellExecute = false })!;
		p.WaitForExit();
		Assert.Equal(0, p.ExitCode);
	}

	[Fact]
	public void AFileWithASecondNameIsCountedAsSuch()
	{
		string folder = Temp();
		try
		{
			string a = Path.Combine(folder, "a.dat"), b = Path.Combine(folder, "b.dat");
			File.WriteAllText(a, "x");
			Assert.Equal(1, Mw.Call<int>("HardLinkCount", a));
			Cmd($"mklink /H \"{b}\" \"{a}\" >nul");
			Assert.Equal(2, Mw.Call<int>("HardLinkCount", a));
			Assert.Equal(2, Mw.Call<int>("HardLinkCount", b));
		}
		finally { Directory.Delete(folder, recursive: true); }
	}

	[Fact]
	public void AFolderThatIsAJunctionIsRecognisedAndNeverWalked()
	{
		string folder = Temp();
		try
		{
			string real = Path.Combine(folder, "real"), link = Path.Combine(folder, "link");
			Directory.CreateDirectory(real);
			File.WriteAllText(Path.Combine(real, "keep.txt"), "x");
			Cmd($"mklink /J \"{link}\" \"{real}\" >nul");
			Assert.False(Mw.Call<bool>("IsReparseDirectory", real));
			Assert.True(Mw.Call<bool>("IsReparseDirectory", link));
			// The shredder's walk of a chosen folder that is a link yields nothing, so nothing behind it can be reached.
			var files = (System.Collections.Generic.IEnumerable<string>)Mw.Method("EnumerateFilesReparseSafe").Invoke(null, new object?[] { link, null })!;
			Assert.Empty(files);
			Assert.True(File.Exists(Path.Combine(real, "keep.txt")));
		}
		finally
		{
			try { Directory.Delete(Path.Combine(folder, "link")); } catch { }   // the junction first, so the delete below cannot follow it
			Directory.Delete(folder, recursive: true);
		}
	}

	[Fact]
	public void TheFillFolderCleanUpTakesOnlyItsOwnFilesAndNeverRemovesAForeignFolder()
	{
		string folder = Temp();
		try
		{
			string ours = Path.Combine(folder, "ours"), theirs = Path.Combine(folder, "theirs");
			Directory.CreateDirectory(ours);
			Directory.CreateDirectory(theirs);
			File.WriteAllText(Path.Combine(ours, "fs00000.tmp"), "x");
			File.WriteAllText(Path.Combine(ours, "fs00001.tmp"), "x");
			File.WriteAllText(Path.Combine(theirs, "fs00000.tmp"), "x");
			File.WriteAllText(Path.Combine(theirs, "accounts.xlsx"), "x");

			Mw.Method("RemoveFillFolder").Invoke(null, new object[] { ours });
			Mw.Method("RemoveFillFolder").Invoke(null, new object[] { theirs });

			Assert.False(Directory.Exists(ours));   // only fill files: gone, folder and all
			Assert.True(File.Exists(Path.Combine(theirs, "accounts.xlsx")));   // somebody's file: untouched, so the folder stays
		}
		finally { Directory.Delete(folder, recursive: true); }
	}
}
