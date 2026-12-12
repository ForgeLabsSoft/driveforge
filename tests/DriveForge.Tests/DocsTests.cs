using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// The command line is described in four places: the help text the program prints, the comment at the top of Cli.cs,
/// the README, and the CHANGELOG. They drifted apart twice while the options were being added, so they are compared
/// here: an option or exit code that one of them leaves out fails the build.
/// </summary>
public class DocsTests
{
	private static string Readme => File.ReadAllText(Path.Combine(Mw.RepoRoot, "README.md"));
	private static string CliSource => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "Cli.cs"));

	/// <summary>The "## Command line" section of the README, up to the next heading.</summary>
	private static string ReadmeCommandSection()
	{
		string text = Readme.Replace("\r\n", "\n");
		int start = text.IndexOf("## Command line", StringComparison.Ordinal);
		Assert.True(start >= 0, "README.md has no '## Command line' section.");
		int end = text.IndexOf("\n## ", start + 5, StringComparison.Ordinal);
		return end < 0 ? text[start..] : text[start..end];
	}

	private static string[] Options(string text) =>
		Regex.Matches(text, @"(?<![\w-])--[a-z]+(?![a-z-])").Select(m => m.Value).Where(o => o != "--version" && o != "--help").Distinct().OrderBy(o => o).ToArray();

	private static string[] Verbs(string text) =>
		Regex.Matches(text, @"DriveForge (list-disks|health|version|help)\b").Select(m => m.Groups[1].Value).Distinct().OrderBy(v => v).ToArray();

	[Fact]
	public void TheHelpTextAndTheReadmeNameTheSameOptions()
	{
		string[] fromHelp = Options(Cli.Usage());
		string[] fromReadme = Options(ReadmeCommandSection());
		Assert.NotEmpty(fromHelp);
		Assert.True(fromHelp.All(fromReadme.Contains),
			"The help text offers option(s) the README does not mention: " + string.Join(", ", fromHelp.Except(fromReadme)));
		Assert.True(fromReadme.All(fromHelp.Contains),
			"The README mentions option(s) the help text does not offer: " + string.Join(", ", fromReadme.Except(fromHelp)));
	}

	[Fact]
	public void TheHeaderCommentInCliCsNamesTheSameOptionsAsTheHelpText()
	{
		string header = string.Join("\n", CliSource.Split('\n').TakeWhile(l => !l.Contains("internal static class Cli", StringComparison.Ordinal)));
		string[] fromHeader = Options(header);
		string[] fromHelp = Options(Cli.Usage());
		Assert.Equal(fromHelp, fromHeader);
	}

	[Fact]
	public void TheReadmeAndTheHelpListTheSameCommands()
	{
		Assert.Equal(4, Verbs(Cli.Usage()).Length);   // list-disks, health, version, help: an empty match on both sides must not pass
		Assert.Equal(Verbs(Cli.Usage()), Verbs(ReadmeCommandSection()));
	}

	[Fact]
	public void EveryExitCodeIsDocumentedInTheHelpTheReadmeAndTheHeader()
	{
		int[] codes = { Cli.ExitOk, Cli.ExitUsage, Cli.ExitProblem, Cli.ExitNoDisks, Cli.ExitNoSuchDisk, Cli.ExitIo };
		Assert.Equal(Enumerable.Range(0, codes.Length), codes.OrderBy(c => c));   // 0..5, no gap: a new code is a new test line

		string help = Cli.Usage();
		string readme = ReadmeCommandSection();
		string header = CliSource.Split("internal static class Cli")[0];
		foreach (int code in codes)
		{
			Assert.Matches(@"(?<![\d])" + code + @"(?![\d])", help.Substring(help.IndexOf("Exit codes", StringComparison.Ordinal)));
			Assert.True(Regex.IsMatch(readme, "`" + code + "`"), $"README does not document exit code {code}.");
			Assert.True(Regex.IsMatch(header, @"(?<![\d])" + code + @" "), $"The header of Cli.cs does not document exit code {code}.");
		}
	}

	[Fact]
	public void EveryOptionTheParserAcceptsIsInTheHelp()
	{
		// The option names the parser compares against, read from its source, so a flag added there without a line
		// in the help text fails here.
		var accepted = Regex.Matches(CliSource, @"a\.Equals\(""(--[a-z]+)""").Select(m => m.Groups[1].Value).Distinct().OrderBy(o => o).ToArray();
		Assert.NotEmpty(accepted);
		string[] documented = Options(Cli.Usage());
		Assert.True(accepted.All(documented.Contains), "Parsed but not in the help: " + string.Join(", ", accepted.Except(documented)));
	}

	[Fact]
	public void TheChangelogMentionsEveryOptionUnderUnreleasedOrInAReleasedSection()
	{
		string changelog = File.ReadAllText(Path.Combine(Mw.RepoRoot, "CHANGELOG.md"));
		foreach (string option in Options(Cli.Usage()))
			Assert.True(changelog.Contains(option, StringComparison.Ordinal), $"CHANGELOG.md never mentions {option}.");
	}

	[Fact]
	public void ArchitectureNamesOnlyFilesThatExist()
	{
		string text = File.ReadAllText(Path.Combine(Mw.RepoRoot, "ARCHITECTURE.md"));
		var paths = System.Text.RegularExpressions.Regex.Matches(text, @"`((?:tools|tests|\.github|DriveForge)/[A-Za-z0-9_./-]+\.[a-z0-9]+)`")
			.Select(m => m.Groups[1].Value).Distinct().ToList();
		Assert.NotEmpty(paths);
		var missing = paths.Where(p => !File.Exists(Path.Combine(Mw.RepoRoot, p.Replace('/', Path.DirectorySeparatorChar)))).ToList();
		Assert.True(missing.Count == 0, "ARCHITECTURE.md names files that do not exist: " + string.Join(", ", missing));
	}}
