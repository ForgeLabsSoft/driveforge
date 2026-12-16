using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Xunit;

namespace DriveForge.Tests;

/// <summary>A real capture, listing and extraction with the bundled engine, on names that are easy to lose.</summary>
public sealed class ExtractFromBackupTests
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

	[Fact]
	public void AFileWithAwkwardNamesIsFoundAndComesBackIntact()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-extract-" + Guid.NewGuid().ToString("N"));
		using var zip = new ZipArchive(typeof(MainWindow).Assembly.GetManifestResourceStream(
			typeof(MainWindow).Assembly.GetManifestResourceNames().Single(n => n.EndsWith(".zip", StringComparison.Ordinal)))!);
		zip.ExtractToDirectory(Path.Combine(root, "engine"));
		string exe = Directory.GetFiles(Path.Combine(root, "engine"), "wimlib-imagex.exe", SearchOption.AllDirectories)[0];
		string dll = Path.Combine(Path.GetDirectoryName(exe)!, "libwim-15.dll");
		string source = Path.Combine(root, "src"), folder = Path.Combine(source, "Documente [vechi]"), name = "scrisoare șț ă 日.txt";
		Directory.CreateDirectory(folder);
		File.WriteAllText(Path.Combine(folder, name), "continut");
		File.WriteAllText(Path.Combine(source, "altceva.txt"), "x");
		string wim = Path.Combine(root, "b.wim"), output = Path.Combine(root, "out"), list = Path.Combine(root, "list.txt");
		Run(exe, "capture", source, wim);

		object all = Mw.Method("ListWimPaths").Invoke(null, new object[] { dll, wim, 1, (Func<bool>)(() => false) })!;
		var found = ((IList)Mw.Method("MatchingEntries").Invoke(null, new[] { all, "șț" })!).Cast<object>().ToList();
		string path = (string)found.Single().GetType().GetProperty("Path")!.GetValue(found.Single())!;
		Assert.Equal("\\Documente [vechi]\\" + name, path);

		Run(exe, (string[])Mw.Method("ExtractArguments").Invoke(null, new object[] { wim, 1, new List<string> { path }, output, list })!);
		Assert.Equal("continut", File.ReadAllText(Path.Combine(output, "Documente [vechi]", name)));
		Assert.False(File.Exists(Path.Combine(output, "altceva.txt")));
		try { Directory.Delete(root, recursive: true); } catch { /* the loaded library stays until the process ends */ }
	}
}
