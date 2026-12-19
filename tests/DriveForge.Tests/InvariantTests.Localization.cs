using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace DriveForge.Tests;

/// <summary>The Localization rules of the invariant suite; same class as InvariantTests, split by subject only.</summary>
public partial class InvariantTests
{
	/// <summary>
	/// The result lines on Clean and Recover must be re-derived when the language changes.
	///
	/// Both are written once, when the work finishes, and then sit on screen - so they stayed in whatever language
	/// they were written in. Measured by driving the app: "About 2.0 GB can be freed." and "20 deleted files" were
	/// still English under an otherwise Romanian window, beside a Clean button that HAD followed the language,
	/// because that one already had a repair.
	///
	/// Neither is remembered as a sentence; both are recomputed from live state, which is why this only has to check
	/// that the recomputation is still wired into ApplyLanguage.
	/// </summary>
	[Fact]
	public void ChangingLanguageReRendersTheComputedResultLines()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "ApplyLanguage").ToArray();
		Assert.True(found.Length == 1, $"Expected exactly one ApplyLanguage, found {found.Length}.");

		string src = found[0].Method.ToString();
		int loop = src.IndexOf("FindName(key)", StringComparison.Ordinal);
		Assert.True(loop >= 0, "ApplyLanguage no longer looks like the FindName loop this rule reasons about.");

		// The cleaner's line is no longer formatted here. ApplyLanguage used to always rebuild ANALYZE's
		// sentence, which summed hidden categories and the -1 sentinel of unmeasured ones, and replaced a
		// finished run's "Done - freed ..." with a different claim instead of translating it. Both lines
		// are now re-derived by the method that owns each, and BOTH are required: dropping either loses a
		// line to the language it was written in.
		(string Needle, string What)[] required =
		{
			("UpdateRecoverSelectionInfo()", "the Recover result line (\"20 deleted files\")"),
			("CleanRunResultLine()", "the finished Clean run's line (\"Done - freed 1.2 GB\")"),
			("UpdateCleanAnalyzeLine(", "the Clean analysis line (\"About 2.0 GB can be freed.\")"),
		};

		List<string> missing = new List<string>();
		foreach ((string needle, string what) in required)
		{
			int at = src.IndexOf(needle, StringComparison.Ordinal);
			if (at < 0 || at < loop) missing.Add($"{what} - expected {needle} after the loop.");
		}

		Assert.True(missing.Count == 0,
			"ApplyLanguage no longer refreshes a computed result line, so it will stay in the language it was "
			+ "written in:\n  " + string.Join("\n  ", missing));
	}

	/// <summary>
	/// RULE - a menu translated by index keeps the index and the label together.
	///
	/// The Recover screen's "..." overflow menu is localized by POSITION, not by name, and
	/// UiCustomization says why: "ContextMenu is a separate namescope, so set by index". That is a
	/// correspondence between two files, maintained by hand, and nothing checked it. Insert one item into
	/// the XAML menu and every label after it silently becomes its neighbour's.
	///
	/// Who would never see that: an English user. The XAML header IS the English text, so in English the
	/// menu reads correctly no matter how far the mapping has slipped - and the other sixteen languages
	/// show the wrong label. A defect the author cannot meet on their own machine.
	///
	/// So: for every index UiCustomization assigns, the XAML item at that index must be a MenuItem whose
	/// own header is the English value of the key assigned to it. The count guard in UiCustomization
	/// checks how many items there are; this checks that they are the ones it thinks they are.
	/// </summary>
	[Fact]
	public void AMenuTranslatedByIndexKeepsTheIndexAndTheLabelTogether()
	{
		string xaml = File.ReadAllText(Path.Combine(Mw.RepoRoot, "MainWindow.xaml"));
		string custom = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "UiCustomization.cs"));

		// The menu, in XAML order: MenuItem headers and Separators both take a position.
		int at = xaml.IndexOf("Name=\"RecoverMoreButton\"", StringComparison.Ordinal);
		Assert.True(at >= 0, "RecoverMoreButton is gone from MainWindow.xaml.");
		int menuEnd = xaml.IndexOf("</ContextMenu>", at, StringComparison.Ordinal);
		Assert.True(menuEnd > at, "RecoverMoreButton no longer carries a ContextMenu.");
		string block = xaml.Substring(at, menuEnd - at);

		var inXaml = new List<string?>();   // null = a Separator: it takes an index but has no header
		foreach (Match m in Regex.Matches(block, @"<(MenuItem|Separator)\b([^>]*)>"))
		{
			if (m.Groups[1].Value == "Separator") { inXaml.Add(null); continue; }
			var h = Regex.Match(m.Groups[2].Value, @"Header\s*=\s*""([^""]*)""");
			inXaml.Add(h.Success ? h.Groups[1].Value : "");
		}
		Assert.True(inXaml.Count >= 6,
			$"The overflow menu has {inXaml.Count} entries; there were six. Re-read this rule rather than "
			+ "leaving it passing over a scope that has moved.");

		// What UiCustomization assigns, index by index.
		var problems = new List<string>();
		int assigned = 0;
		foreach (Match m in Regex.Matches(custom,
			@"ContextMenu\.Items\[(\d+)\][^;]*?\.Header\s*=\s*L\(""([A-Za-z0-9_]+)""\)"))
		{
			int idx = int.Parse(m.Groups[1].Value);
			string key = m.Groups[2].Value;
			assigned++;
			if (idx >= inXaml.Count)
			{
				problems.Add($"index {idx} -> {key}: the menu has only {inXaml.Count} entries.");
				continue;
			}
			string? header = inXaml[idx];
			if (header == null)
			{
				problems.Add($"index {idx} -> {key}: that position is a Separator, so the label is written "
					+ "nowhere a person can see it.");
				continue;
			}
			string? english = EnglishOf(key);
			Assert.True(english != null, $"{key} is not in the English table.");
			if (!string.Equals(header, english, StringComparison.Ordinal))
				problems.Add($"index {idx}: XAML says \"{header}\" and {key} says \"{english}\" - so every "
					+ "language except English shows the wrong label here.");
		}
		Assert.True(assigned >= 5,
			$"Only {assigned} menu label(s) are assigned by index; there were five. Re-read this rule rather "
			+ "than leaving it passing over a scope that has moved.");
		Assert.True(problems.Count == 0,
			"The overflow menu's positions and its labels have come apart:\n  " + string.Join("\n  ", problems));
	}

	/// <summary>
	/// A thrown message is either translated or a recorded diagnostic - never a stray English sentence.
	///
	/// ShowError prints ex.Message verbatim under a translated title, so a thrown English sentence lands
	/// on screen in English however the app is set. Eighty-four did, and nothing here could see them:
	/// every localisation rule in this suite matches text assigned to a widget or handed to MessageBox,
	/// and a thrown message takes neither route. Tracing (not counting) was the only way to tell the
	/// ones a user reads from the ones a nearer catch swallows.
	/// </summary>
	[Fact]
	public void EveryThrownSentenceIsTranslatedOrARecordedDiagnostic()
	{
		var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
		foreach (var (file, root) in SourceModel.Parsed)
			foreach (ObjectCreationExpressionSyntax oc in root.DescendantNodes()
					.OfType<ObjectCreationExpressionSyntax>())
			{
				// `throw new X(...)` as a statement AND as an expression (`?? throw new IOException(...)`),
				// and an exception that is never thrown at all but handed straight to ShowError, which prints
				// its Message exactly the same way. The first version of this rule checked only the throws and
				// walked past `ShowError(L("ErrDownload"), new Exception("The download stalled - no data
				// arrived for 60 seconds..."))`, which is as user-facing as text gets.
				if (oc.Parent is not ThrowStatementSyntax && oc.Parent is not ThrowExpressionSyntax
						&& !IsShowErrorArgument(oc)) continue;
				if (!oc.Type.ToString().EndsWith("Exception", StringComparison.Ordinal)) continue;
				ExpressionSyntax? first = oc.ArgumentList?.Arguments.FirstOrDefault()?.Expression;
				if (first is null) continue;
				// A conditional is examined BRANCH BY BRANCH. LiteralPartsOf had no case for one, so it fell to
				// `_ => ""`, ReadsAsASentence("") is false, and `throw new X(cond ? "..." : "...")` was skipped in
				// silence. Exactly one such site existed in the app - on the backup screen, carrying two English
				// sentences, one of which reached a dialog - and this rule was passing over it the whole time.
				// Branch by branch also stops a translated branch from vouching for an English one, which a single
				// Calls(first, "L") over the whole conditional would have done.
				foreach (ExpressionSyntax alt in MessageAlternatives(first))
				{
					// A message built from L(...) is translated by construction, whatever else is concatenated on.
					if (SourceModel.Calls(alt, "L").Any()) continue;
					string literal = LiteralPartsOf(alt);
					if (!ReadsAsASentence(literal)) continue;
					string owner = OwningMethodName(oc);
					if (!found.TryGetValue(owner, out List<string> list))
						found[owner] = list = new List<string>();
					list.Add($"{SourceModel.Where(file, oc)}  {Trim120(literal)}");
				}
			}

		var complaints = new List<string>();
		foreach (var pair in found.OrderBy(p => p.Key, StringComparer.Ordinal))
		{
			int allowed = DiagnosticThrowers.TryGetValue(pair.Key, out int n) ? n : 0;
			if (pair.Value.Count == allowed) continue;
			complaints.Add(allowed == 0
				? $"{pair.Key} throws {pair.Value.Count} English sentence(s) and is not a recorded diagnostic "
					+ $"thrower:\n      " + string.Join("\n      ", pair.Value)
				: $"{pair.Key} throws {pair.Value.Count} English sentence(s), {allowed} recorded:\n      "
					+ string.Join("\n      ", pair.Value));
		}
		foreach (string gone in DiagnosticThrowers.Keys.Where(k => !found.ContainsKey(k))
				.OrderBy(k => k, StringComparer.Ordinal))
			complaints.Add($"{gone} is recorded as a diagnostic thrower but throws no English sentence any "
				+ "more - take it off the list");

		Assert.True(complaints.Count == 0,
			"ShowError prints ex.Message verbatim, so these land on screen in English under a translated "
				+ "title. Use L(\"Key\") for anything a person can act on; add the method to "
				+ "DiagnosticThrowers only when the text is a tool's own diagnostic.\n  "
				+ string.Join("\n  ", complaints));
	}

	/// <summary>A row's status is a key the language can re-render, never a stored sentence.</summary>
	[Fact]
	public void ARowsStatusIsAKeyTheLanguageCanReRender()
	{
		List<string> problems = new List<string>();

		// 1. Status is computed. A setter is all it takes for a scan to bake its own language back in.
		var decls = SourceModel.Parsed
			.SelectMany(p => p.Root.DescendantNodes().OfType<PropertyDeclarationSyntax>()
				.Where(d => d.Identifier.Text == "Status" && d.Parent is ClassDeclarationSyntax c
					&& c.Identifier.Text == "DeletedFile")
				.Select(d => (p.File, Decl: d)))
			.ToArray();
		Assert.True(decls.Length == 1, $"Expected one DeletedFile.Status, found {decls.Length}.");
		var (file, status) = decls[0];
		if (status.AccessorList != null && status.AccessorList.Accessors.Any(a => a.Keyword.Text == "set"))
			problems.Add($"{SourceModel.Where(file, status)}: Status is settable again, so a scan can store "
				+ "a finished sentence in it");
		if (!status.ToString().Contains("L(", StringComparison.Ordinal))
			problems.Add("DeletedFile.Status does not render its key, so it cannot follow the language");

		// 2. And nobody smuggles a rendered sentence in through the key.
		foreach (var (f, root) in SourceModel.Parsed)
			foreach (var a in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
			{
				if (!a.Left.ToString().EndsWith("StatusKey", StringComparison.Ordinal)) continue;
				if (a.Right.ToString().Contains("L(", StringComparison.Ordinal))
					problems.Add($"{SourceModel.Where(f, a)}: puts a rendered sentence in StatusKey");
			}

		// 3. The language change re-reads the rows. Without this the column keeps whatever language the scan
		//    ran in - which was the whole defect: the HEADER translated and the rows under it did not.
		var apply = SourceModel.Methods().Where(m => m.Name == "ApplyLanguage").ToArray();
		Assert.True(apply.Length == 1, $"Expected one ApplyLanguage, found {apply.Length}.");
		string applyCode = string.Join("\n", apply[0].Method.ToString().Split('\n')
			.Where(l => !l.TrimStart().StartsWith("//")));
		if (!applyCode.Contains("RaiseRendered()", StringComparison.Ordinal))
			problems.Add("ApplyLanguage does not re-read the Recover rows, so the Status column stays in "
				+ "the language the scan ran in while its own header translates");

		// 4. And re-reading means all three rendered members: the sentence, the dot and the percentage.
		var raise = SourceModel.Methods().Where(m => m.Name == "RaiseRendered").ToArray();
		Assert.True(raise.Length == 1, $"Expected one RaiseRendered, found {raise.Length}.");
		foreach (string member in new[] { "Status", "StatusKind", "PercentText" })
			if (!raise[0].Method.ToString().Contains($"nameof({member})", StringComparison.Ordinal))
				problems.Add($"RaiseRendered does not raise {member}, so that part of the pill stays stale");

		Assert.True(problems.Count == 0,
			"The Status column was written at scan time and pinned to the language of the scan. Nothing could "
				+ "re-render it, and nothing could change it after the recovery had run:\n  "
				+ string.Join("\n  ", problems));
	}

}
