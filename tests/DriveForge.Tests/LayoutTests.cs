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
	private const int MaxLines = 4500;

	[Fact]
	public void NoSourceFileOutgrowsTheCap()
	{
		string dir = Path.Combine(Mw.RepoRoot, "DriveForge");
		var tooBig = Directory.GetFiles(dir, "*.cs")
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
		// A commented-out line must not satisfy this, and nothing may switch the nullable warnings back off.
		string live = System.Text.RegularExpressions.Regex.Replace(csproj, "<!--.*?-->", "", System.Text.RegularExpressions.RegexOptions.Singleline);
		Assert.Contains("<Nullable>enable</Nullable>", live);
		Assert.Contains("<WarningsAsErrors>$(WarningsAsErrors);nullable</WarningsAsErrors>", live);
		Assert.DoesNotContain("<NoWarn>", live);
		var offenders = SourceModel.SourceFiles
			.SelectMany(f => File.ReadAllLines(f).Select((line, n) => (f, n: n + 1, line)))
			.Where(x => x.line.TrimStart().StartsWith("#nullable disable", StringComparison.Ordinal)
				|| (x.line.TrimStart().StartsWith("#pragma warning disable", StringComparison.Ordinal) && x.line.Contains("CS86", StringComparison.Ordinal)))
			.Select(x => $"{Path.GetFileName(x.f)}:{x.n}")
			.ToList();
		Assert.True(offenders.Count == 0, "Fix the null flow instead of silencing it:\n  " + string.Join("\n  ", offenders));
	}

	/// <summary>Each language is one file, Strings\UiStrings.&lt;code&gt;.cs, holding the method for that code, and the
	/// index in UiStrings.cs calls every one of them. A file left out of the index, or a method named for another
	/// language, would ship a language that never loads.</summary>
	[Fact]
	public void EveryLanguageFileIsOneLanguageAndIsListedInTheIndex()
	{
		string index = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "UiStrings.cs"));
		var files = Mw.UiStringFiles;
		Assert.True(files.Length == 17, $"expected 17 language files, found {files.Length}");
		foreach (string file in files)
		{
			string code = Path.GetFileNameWithoutExtension(file).Split('.').Last();
			string method = "Strings" + char.ToUpperInvariant(code[0]) + code.Substring(1);
			string text = File.ReadAllText(file);
			Assert.True(text.Contains($"Dictionary<string, string>> {method}() => new()"), $"{Path.GetFileName(file)} does not define {method}().");
			Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "\\[\"\\w\\w\"\\] = new\\(\\)"));
			Assert.Contains($"[\"{code}\"] = new()", text);
			Assert.True(index.Contains($"{method}()"), $"UiStrings.cs does not call {method}().");
			Assert.True(File.ReadLines(file).Count() < 1500, $"{Path.GetFileName(file)} is unusually long for one language.");
		}
	}
}
