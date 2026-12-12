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

	[Fact]
	public void EveryMainWindowPartialIsFoundByTheSourceScanningTests()
	{
		// The invariant tests read MainWindow*.cs by glob plus the files SourceModel names. A partial that is in
		// neither would escape every rule that reads the source, silently. UiStrings.cs is the translation table,
		// read by the localization tests directly.
		string dir = Path.Combine(Mw.RepoRoot, "DriveForge");
		var read = SourceModel.SourceFiles.Select(Path.GetFileName).ToHashSet();
		var strays = Directory.GetFiles(dir, "*.cs")
			.Where(f => File.ReadAllText(f).Contains("partial class MainWindow"))
			.Select(Path.GetFileName)
			.Where(n => n != "UiStrings.cs" && !read.Contains(n))
			.ToList();
		Assert.True(strays.Count == 0, "Partial MainWindow files that no source-scanning test reads: " + string.Join(", ", strays)
			+ ". Name it MainWindow.<Subject>.cs, or add it to SourceModel.SourceFiles.");
	}
}
