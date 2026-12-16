using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace DriveForge.Tests;

public class ElevatedTempTests
{
	// A script, task definition or configuration written to %TEMP% can be rewritten by any program of the same user
	// before the elevated tool reads it.
	[Fact]
	public void NothingAnElevatedToolReadsIsWrittenToTheUsersTempFolder()
	{
		string root = AppContext.BaseDirectory;
		while (!File.Exists(Path.Combine(root, "DriveForge.csproj"))) root = Path.GetDirectoryName(root)!;
		var offenders = Directory.GetFiles(Path.Combine(root, "DriveForge"), "*.cs")
			.SelectMany(file => File.ReadLines(file)
				.Where(line => line.Contains("GetTempPath()") && Regex.IsMatch(line, @"\.(txt|ps1|xml|ini)\b|drv-"))
				.Select(line => Path.GetFileName(file) + ": " + line.Trim()))
			.ToList();
		Assert.True(offenders.Count == 0, "Use ElevatedTemp.Path:\n" + string.Join("\n", offenders));
	}
}
