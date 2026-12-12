using System;
using System.IO;
using System.Linq;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// Keeps the source tree maintainable. MainWindow.cs once held 17,900 lines of every feature; it was split by
/// subject so a change finds its code by file name. This stops a single file growing back into that.
/// </summary>
public class LayoutTests
{
	// UiStrings.cs is the translation table: long because it is data (17 languages), not logic.
	private static readonly string[] Exempt = { "UiStrings.cs" };
	private const int MaxLines = 4500;

	[Fact]
	public void NoSourceFileOutgrowsTheCap()
	{
		string dir = Path.Combine(Mw.RepoRoot, "DriveForge");
		var tooBig = Directory.GetFiles(dir, "*.cs")
			.Where(f => !Exempt.Contains(Path.GetFileName(f)))
			.Select(f => (Name: Path.GetFileName(f), Lines: File.ReadLines(f).Count()))
			.Where(x => x.Lines > MaxLines)
			.Select(x => $"{x.Name} ({x.Lines} lines)")
			.ToList();
		Assert.True(tooBig.Count == 0,
			$"These files are over {MaxLines} lines: {string.Join(", ", tooBig)}. Move a feature into its own " +
			"MainWindow.<Subject>.cs partial (see CONTRIBUTING.md) rather than raising the cap.");
	}

	/// <summary>Nullable analysis is on for the whole app and the build has no nullable warnings. Switching it off,
	/// per file or project-wide, to make a warning go away would bring back the null dereferences it exists to catch.</summary>
	[Fact]
	public void NullableAnalysisStaysOn()
	{
		string csproj = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge.csproj"));
		Assert.Contains("<Nullable>enable</Nullable>", csproj);
		var offenders = SourceModel.SourceFiles
			.SelectMany(f => File.ReadAllLines(f).Select((line, n) => (f, n: n + 1, line)))
			.Where(x => x.line.TrimStart().StartsWith("#nullable disable", StringComparison.Ordinal)
				|| (x.line.TrimStart().StartsWith("#pragma warning disable", StringComparison.Ordinal) && x.line.Contains("CS86", StringComparison.Ordinal)))
			.Select(x => $"{Path.GetFileName(x.f)}:{x.n}")
			.ToList();
		Assert.True(offenders.Count == 0, "Fix the null flow instead of silencing it:\n  " + string.Join("\n  ", offenders));
	}
}
