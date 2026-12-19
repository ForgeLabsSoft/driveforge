using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using Xunit;

namespace DriveForge.Tests;

/// <summary>The clone verifier: it must see a file that never arrived, and must read a critical file all the way through.</summary>
public sealed class CloneVerifyTests
{
	private static void Run(string exe, params string[] arguments)
	{
		var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
		foreach (string a in arguments) info.ArgumentList.Add(a);
		using Process p = Process.Start(info)!;
		var error = p.StandardError.ReadToEndAsync();
		string output = p.StandardOutput.ReadToEnd();
		p.WaitForExit();
		Assert.True(p.ExitCode == 0, output + error.Result);
	}

	private static string Temp()
	{
		string folder = Path.Combine(Path.GetTempPath(), "df-verify-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		return folder;
	}

	private static void Write(string root, string relative, string text = "x")
	{
		string path = Path.Combine(root, relative);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, text);
	}

	private static (long Files, long Mismatches, List<string> Samples) Verify(string target, string source, bool wimlib)
	{
		var mw = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
		MethodInfo m = typeof(MainWindow).GetMethod("VerifyCloneContent", BindingFlags.Instance | BindingFlags.NonPublic)!;
		var samples = new List<string>();
		var unverifiable = new List<string>();
		Func<string, bool, bool> clone = (Func<string, bool, bool>)Delegate.CreateDelegate(typeof(Func<string, bool, bool>), Mw.Method("IsNtfsCloneExcluded"));
		Func<string, bool, bool>? source2 = wimlib ? Mw.Call<Func<string, bool, bool>>("WimlibCaptureExclusion") : null;
		object?[] args = { target, source, clone, 0L, 0L, 0L, 0L, samples, unverifiable, true, source2 };
		m.Invoke(mw, args);
		return ((long)args[3]!, (long)args[5]!, samples);
	}

	[Fact]
	public void AFileThatNeverReachedTheCloneIsFoundWithTheWimlibEngine()
	{
		string source = Temp(), target = Temp();
		try
		{
			Write(source, @"Users\Ann\Documents\accounts.xlsx");
			Write(source, @"Users\Ann\Documents\notes.txt");
			Write(target, @"Users\Ann\Documents\notes.txt");

			(long _, long mismatches, List<string> samples) = Verify(target, source, wimlib: true);

			Assert.Equal(1, mismatches);
			Assert.Contains(samples, s => s.Contains("accounts.xlsx") && s.Contains("MISSING"));
		}
		finally { Directory.Delete(source, true); Directory.Delete(target, true); }
	}

	[Fact]
	public void AJunctionOnTheTargetCannotStandInForAFolderTheSourceHolds()
	{
		string source = Temp(), target = Temp(), elsewhere = Temp();
		try
		{
			for (int i = 0; i < 5; i++) Write(source, @"Projects\f" + i + ".txt");
			Run("cmd.exe", "/c", "mklink", "/J", Path.Combine(target, "Projects"), elsewhere);   // the name exists on the target, the files do not

			(long _, long mismatches, List<string> samples) = Verify(target, source, wimlib: false);

			Assert.True(mismatches >= 1, "five files hidden behind a junction were not seen");
			Assert.Contains(samples, s => s.Contains("is a link on the target"));
		}
		finally { try { Directory.Delete(Path.Combine(target, "Projects")); } catch { } Directory.Delete(source, true); Directory.Delete(target, true); Directory.Delete(elsewhere, true); }
	}

	/// <summary>The real engine, the real exclusion list: capture, apply, verify. Nothing it skipped on purpose may be called missing.</summary>
	[Fact]
	public void ARealWimlibCloneVerifiesCleanAndALossIsStillSeen()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-verify-" + Guid.NewGuid().ToString("N"));
		using var zip = new ZipArchive(typeof(MainWindow).Assembly.GetManifestResourceStream(
			typeof(MainWindow).Assembly.GetManifestResourceNames().Single(n => n.EndsWith(".zip", StringComparison.Ordinal)))!);
		zip.ExtractToDirectory(Path.Combine(root, "engine"));
		string exe = Directory.GetFiles(Path.Combine(root, "engine"), "wimlib-imagex.exe", SearchOption.AllDirectories)[0];
		string source = Path.Combine(root, "src"), target = Path.Combine(root, "dst"), wim = Path.Combine(root, "c.wim"), config = Path.Combine(root, "c.ini");
		Directory.CreateDirectory(source); Directory.CreateDirectory(target);
		Write(source, @"Users\Ann\Documents\keep.txt", "keep");
		Write(source, @"Users\Ann\Documents\gone.txt", "gone");
		Write(source, @"Windows\System32\drivers\a.sys", "driver");
		Write(source, @"Users\Ann\.nuget\packages\big\lib.dll");                   // skipped on purpose
		Write(source, @"ProgramData\Kaspersky Lab\data.bin");                      // skipped on purpose
		Write(source, @"Users\Ann\AppData\Local\Temp\scratch.tmp");                // skipped on purpose
		Write(source, @"Users\Ann\AppData\Local\Mozilla\Firefox\Profiles\p1\cache2\entry");   // skipped on purpose
		File.WriteAllText(config, (string)Mw.Method("BuildCaptureConfig").Invoke(null, null)!);
		Run(exe, "capture", source, wim, "--config=" + config);
		Run(exe, "apply", wim, "1", target);

		(long files, long clean, List<string> samples) = Verify(target, source, wimlib: true);
		Assert.True(clean == 0, string.Join("; ", samples));
		Assert.True(files >= 3);

		File.Delete(Path.Combine(target, @"Users\Ann\Documents\gone.txt"));   // what a copy that lost a file looks like
		(long _, long lost, List<string> lostSamples) = Verify(target, source, wimlib: true);
		Assert.Equal(1, lost);
		Assert.Contains(lostSamples, s => s.Contains("gone.txt") && s.Contains("MISSING"));
		try { Directory.Delete(root, recursive: true); } catch { /* the loaded library stays until the process ends */ }
	}

	[Fact]
	public void ABootCriticalFileIsReadToTheEndHoweverLarge()
	{
		string source = Temp(), target = Temp();
		try
		{
			byte[] data = new byte[70 * 1024 * 1024];   // above the 64 MB line past which files used to be sampled
			new Random(7).NextBytes(data);
			string rel = @"Windows\System32\config\SOFTWARE";
			Directory.CreateDirectory(Path.Combine(source, Path.GetDirectoryName(rel)!));
			Directory.CreateDirectory(Path.Combine(target, Path.GetDirectoryName(rel)!));
			File.WriteAllBytes(Path.Combine(source, rel), data);
			data[20 * 1024 * 1024] ^= 0xFF;             // far from the first, middle and last 4 MB
			File.WriteAllBytes(Path.Combine(target, rel), data);

			(long _, long mismatches, List<string> samples) = Verify(target, source, wimlib: true);

			Assert.Equal(1, mismatches);
			Assert.Contains(samples, s => s.Contains("content differs"));
		}
		finally { Directory.Delete(source, true); Directory.Delete(target, true); }
	}
}
