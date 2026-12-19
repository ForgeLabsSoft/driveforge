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

/// <summary>The Ui rules of the invariant suite; same class as InvariantTests, split by subject only.</summary>
public partial class InvariantTests
{
	/// <summary>
	/// RULE 4 — every raw disk handle is checked for validity before use.
	///
	/// CreateFile returns INVALID_HANDLE_VALUE rather than throwing. Writing through an unchecked handle is a
	/// silent no-op that reports success; all 24 existing call sites already check, so this is a regression guard.
	/// </summary>
	[Fact]
	public void EveryCreateFileResultIsCheckedForValidity()
	{
		var violations = new List<string>();

		foreach (var (file, root) in SourceModel.Parsed)
			foreach (InvocationExpressionSyntax call in SourceModel.Calls(root, "CreateFile"))
			{
				// Find the enclosing statement, then look at the next few statements for an IsInvalid check.
				StatementSyntax stmt = call.Ancestors().OfType<StatementSyntax>().FirstOrDefault();
				if (stmt == null) continue;
				BlockSyntax block = stmt.Ancestors().OfType<BlockSyntax>().FirstOrDefault();
				if (block == null) continue;

				int idx = block.Statements.IndexOf(stmt);
				string following = string.Join("\n", block.Statements.Skip(idx).Take(5).Select(s => s.ToString()));
				if (!following.Contains("IsInvalid") && !following.Contains("INVALID_HANDLE"))
					violations.Add($"{SourceModel.Where(file, call)}  CreateFile result not checked for IsInvalid within 5 statements");
			}

		Assert.True(violations.Count == 0,
			"Unchecked raw disk handle (writes through it silently do nothing):\n  " + string.Join("\n  ", violations));
	}

	/// <summary>
	/// The task the app opens on, and the sidebar entry highlighted beside it, must be the same task.
	///
	/// Startup sets both by hand, one statement after the other, while every LATER switch derives the highlight from
	/// the selected task through one mapping. So the two can disagree at startup only - the window would open with
	/// one task loaded and a different one lit in the sidebar. This reads the app's own mapping rather than pinning a
	/// particular choice, so changing which task the app opens on stays a one-line change.
	/// </summary>
	[Fact]
	public void TheStartupTaskAndTheHighlightedSidebarEntryAgree()
	{
		string src = Mw.MainWindowSource;

		// The mapping the app uses everywhere else: `i == ModeX ? NavY`, plus the final `: NavZ` fallback.
		Dictionary<string, string> map = Regex.Matches(src, @"i == (\w+) \? (Nav\w+)")
			.Cast<Match>()
			.ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
		Assert.True(map.Count > 0, "Could not find the mode -> sidebar mapping in MainWindow.cs.");

		Match start = Regex.Match(src, @"ModeBox\.SelectedIndex = (\w+);\s*(?:\r?\n\s*)*ShowWorkflowView\(\);\s*(?:\r?\n\s*)*HighlightNav\((Nav\w+)\);");
		Assert.True(start.Success,
			"Could not find the startup pair (ModeBox.SelectedIndex = ...; ShowWorkflowView(); HighlightNav(...);). " +
			"If startup was restructured, update this test to match.");

		string mode = start.Groups[1].Value, nav = start.Groups[2].Value;

		// Several mode constants share a value (ModeCloneCurrentWindows and ModeExperimentalNtfsFullRootUsbClone are
		// both 2), so an unmapped name means the fallback branch - which is NavClonePortable.
		string expected = map.TryGetValue(mode, out string? n) ? n : "NavClonePortable";

		Assert.True(nav == expected,
			$"The app opens on {mode} but lights {nav} in the sidebar; its own mapping says that task is {expected}. " +
			"Startup would show one task with another highlighted.");
	}

	/// <summary>
	/// The "the user is now in control" flag must be the LAST thing start-up does.
	///
	/// It exists to stop the language box's SelectionChanged handler - which SAVES SETTINGS - from firing while
	/// start-up is still restoring them. It used to be raised one line too early, immediately before the selection
	/// was assigned, so every launch saved the theme and accent while they were still the built-in defaults; the
	/// real values were applied a few lines later. The window looked correct for that session and the file on disk
	/// did not, so a user's Light mode, accent and base colour survived exactly one restart.
	///
	/// Measured before and after the fix by writing a non-default appearance into the settings file, starting the
	/// app once and reading the file back: before, all three values came back as the defaults; after, unchanged.
	///
	/// Anything added to the end of that method lands AFTER the flag unless someone moves it, and this fails if
	/// they do.
	/// </summary>
	[Fact]
	public void TheUiCustomizationReadyFlagIsRaisedLast()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "InitializeUiCustomization").ToArray();
		Assert.True(found.Length == 1, $"Expected exactly one InitializeUiCustomization, found {found.Length}.");

		BlockSyntax body = found[0].Method.Body;
		Assert.True(body != null, "InitializeUiCustomization has no block body to inspect.");
		Assert.True(body.Statements.Count > 0, "InitializeUiCustomization is empty.");

		string last = body.Statements[body.Statements.Count - 1].ToString();
		Assert.True(last.Contains("uiCustomizationReady") && last.Contains("true"),
			"uiCustomizationReady must be raised by the LAST statement of InitializeUiCustomization: until it is up, "
			+ "the language box's SelectionChanged handler is suppressed, and that handler saves settings. Raise it "
			+ "any earlier and start-up writes the defaults over the user's saved theme and accent, which then "
			+ "survive exactly one restart.\n  The last statement is instead: " + last);
	}

	/// <summary>
	/// The version the app shows must come from the assembly, never from a literal.
	///
	/// It used to be typed into the XAML, and drifted exactly as you would expect: a 4.4.0 build told every user it
	/// was "DriveForge 4.3.3". Nothing failed - the number is just a label - which is why it survived a release, and
	/// why a bug report quoting it would have sent someone to the wrong source.
	///
	/// This is cheap to keep right: AssemblyInfo is already the single source CI checks the release tag against.
	/// </summary>
	[Fact]
	public void TheVersionOnScreenComesFromTheAssembly()
	{
		string xaml = File.ReadAllText(Path.Combine(Mw.RepoRoot, "MainWindow.xaml"));

		Match declared = Regex.Match(xaml, @"<TextBlock[^>]*\bName=""AboutVersionText""[^>]*>");
		Assert.True(declared.Success, "AboutVersionText is gone from MainWindow.xaml - update this test with it.");

		Match literal = Regex.Match(declared.Value, @"Text=""([^""]*)""");
		if (literal.Success)
			Assert.False(Regex.IsMatch(literal.Groups[1].Value, @"\d+\.\d+"),
				"The About line has a version number written into the XAML (" + literal.Groups[1].Value + "). It will "
				+ "be wrong the next time a release goes out, and nothing will fail to say so. Assign it from "
				+ "AppVersionString() instead.");

		string ui = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "UiCustomization.cs"));
		string mw = Mw.MainWindowSource;
		Assert.True(Regex.IsMatch(ui + mw, @"AboutVersionText\.Text\s*=[^;]*AppVersionString\(\)"),
			"Nothing assigns AboutVersionText from AppVersionString(), so the About line shows whatever the XAML "
			+ "happens to say.");
	}

	/// <summary>
	/// Applying a dark base colour must not leave the app in Light mode.
	///
	/// The base presets repaint the window and panels only; the TEXT colour belongs to the light/dark mode. Clicking
	/// one while in Light mode therefore painted near-black panels under Light mode's near-black text — measured at
	/// 1.01:1 contrast — and "Reset to default" set the panels to #0F172A, the exact colour Light mode uses for
	/// text: 1.00:1, a window still running and completely invisible, recoverable only by restarting.
	///
	/// Start-up has always refused to restore a dark base in Light mode for this reason. The click handlers did not,
	/// and nothing noticed, because colour contrast is not something the compiler or any other test here can see.
	/// </summary>
	[Fact]
	public void ApplyingADarkBaseNeverLeavesTheAppInLightMode()
	{
		string[] handlers = { "BaseTheme_Click", "ResetTheme_Click" };
		List<string> problems = new List<string>();

		foreach (string name in handlers)
		{
			var found = SourceModel.Methods().Where(m => m.Name == name).ToArray();
			if (found.Length != 1) { problems.Add($"{name}: expected one definition, found {found.Length}."); continue; }

			string src = found[0].Method.ToString();
			// The CALL, not the word: the comment explaining this guard names ApplyBaseTheme too, and matching that
			// put "apply" before "guard" and failed on correct code.
			if (!src.Contains("ApplyBaseTheme(", StringComparison.Ordinal)) continue;   // no longer applies a base

			int guard = src.IndexOf("ApplyAppTheme(", StringComparison.Ordinal);
			int apply = src.IndexOf("ApplyBaseTheme(", StringComparison.Ordinal);
			if (guard < 0 || guard > apply)
				problems.Add($"{name} applies a dark base without first settling the light/dark mode "
					+ "(call ApplyAppTheme before ApplyBaseTheme).");
		}

		Assert.True(problems.Count == 0,
			"A dark base colour can be applied while Light mode is still on, which paints the window's panels in "
			+ "the same colour as its text:\n  " + string.Join("\n  ", problems));
	}

	/// <summary>
	/// A colour resource is a colour, not a reference to a resource.
	///
	/// Replacing every dark hex literal in the window with the theme brush for it also rewrote the DEFINITION of
	/// that brush - BoxBrush became "{DynamicResource BoxBrush}", a brush defined as itself. Everything compiled, all
	/// tests passed, and the app died on start-up with a stack overflow. Nothing but opening the window finds it, so
	/// the shape is pinned here: every brush in the resource block holds a literal colour.
	/// </summary>
	[Fact]
	public void NoBrushIsDefinedAsAReferenceToAResource()
	{
		string xaml = File.ReadAllText(Path.Combine(Mw.RepoRoot, "MainWindow.xaml"));
		var bad = Regex.Matches(xaml, @"<SolidColorBrush\s+x:Key=""([A-Za-z0-9]+)""\s+Color=""\{[^""]*""")
			.Select(m => m.Groups[1].Value).ToList();
		Assert.True(bad.Count == 0, "These brushes are defined by a resource reference, so they can refer to themselves "
			+ "and overflow the stack when the window opens: " + string.Join(", ", bad));
		Assert.True(Regex.Matches(xaml, @"<SolidColorBrush\s+x:Key=""[A-Za-z0-9]+Brush""\s+Color=""#[0-9A-Fa-f]{6}""").Count >= 12,
			"The resource brushes could not be found - the scan is wrong.");
	}

	/// <summary>
	/// Every option the confirmation promised is accounted for when the run ends.
	///
	/// ConfirmOperationSummary is the last dialog before the disk is erased and it lists the options that
	/// are about to be applied. Three of them can then quietly not happen, and two of the three say so:
	/// drivers that were asked for and not added (MbDriversNone), registry edits a security suite blocked
	/// (HiveBlockedDone). The data partition did not. The run checks whether enough space is left over
	/// after Windows, and when it is not it writes "Data partition requested but skipped" to the LOG and
	/// carries on — so the confirmation said "Create an extra data partition", the drive came back with one
	/// partition, and the completion dialog mentioned neither.
	///
	/// The pattern that works is already here: a field carries the outcome out of the run, a Build…Summary
	/// renders it, and the completion dialog concatenates every one of them. So the rule is derived from
	/// that pattern rather than from a list of options: whatever is reset in ConfirmOperationSummary's
	/// per-operation reset is an outcome the dialog owes an answer about, and every Build…Summary that
	/// exists has to reach the dialog. Add a fourth outcome field and the first half fails until something
	/// reports it; write a reporter and forget to call it and the second half fails.
	/// </summary>
	[Fact]
	public void EveryPromisedOptionIsAccountedForWhenTheRunEnds()
	{
		var confirm = SourceModel.Methods().Where(m => m.Name == "ConfirmOperationSummary").ToArray();
		Assert.True(confirm.Length == 1, $"expected one ConfirmOperationSummary, found {confirm.Length}");

		// The per-operation reset: the fields this method clears before an operation starts are exactly the
		// ones whose value at the end is this operation's own.
		var outcomes = new HashSet<string>(StringComparer.Ordinal);
		foreach (AssignmentExpressionSyntax a in confirm[0].Method.DescendantNodes()
				.OfType<AssignmentExpressionSyntax>())
			if (a.Left is IdentifierNameSyntax id && id.Identifier.Text.StartsWith("_", StringComparison.Ordinal))
				outcomes.Add(id.Identifier.Text);
		foreach (InvocationExpressionSyntax inv in SourceModel.Calls(confirm[0].Method, "Clear"))
			if (inv.Expression is MemberAccessExpressionSyntax ma
					&& ma.Expression is IdentifierNameSyntax list
					&& list.Identifier.Text.StartsWith("_", StringComparison.Ordinal))
				outcomes.Add(list.Identifier.Text);

		Assert.True(outcomes.Count >= 4,
			$"Only {outcomes.Count} per-operation outcome field(s) found in ConfirmOperationSummary; there "
				+ "were four. Re-read this rule rather than leaving it passing over a scope that has moved: "
				+ string.Join(", ", outcomes.OrderBy(o => o, StringComparer.Ordinal)));

		// Every Build…Summary in the app, and what each one reads.
		var summaries = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var m in SourceModel.Methods())
			if (m.Name.StartsWith("Build", StringComparison.Ordinal)
					&& m.Name.EndsWith("Summary", StringComparison.Ordinal))
				summaries[m.Name] = m.Method.ToString();

		string[] unreported = outcomes
			.Where(f => !summaries.Values.Any(body => body.Contains(f, StringComparison.Ordinal)))
			.OrderBy(f => f, StringComparer.Ordinal).ToArray();
		Assert.True(unreported.Length == 0,
			"These outcomes are reset per operation — so they are this run's own answer about an option the "
				+ "confirmation listed — and no Build…Summary reads them, which means the completion dialog "
				+ "cannot mention them. An option promised and silently dropped reads as a program that did "
				+ "something else:\n  " + string.Join("\n  ", unreported));

		// ...and each reporter has to actually reach the dialog.
		var start = SourceModel.Methods().Where(m => m.Name == "RunImageWriteFlowAsync").ToArray();
		Assert.True(start.Length == 1, $"expected one RunImageWriteFlowAsync, found {start.Length}");
		string dispatch = start[0].Method.ToString();
		string[] uncalled = summaries.Keys.Where(n => !dispatch.Contains(n + "()", StringComparison.Ordinal))
			.OrderBy(n => n, StringComparer.Ordinal).ToArray();
		Assert.True(uncalled.Length == 0,
			"These build a line for the completion dialog and the completion dialog never asks for it:\n  "
				+ string.Join("\n  ", uncalled));
	}

	/// <summary>
	/// An option nobody can see is neither applied nor announced.
	///
	/// ModeBox_SelectionChanged decides each option's Visibility from the selected task, and a flow that
	/// reads <c>SomeCheck.IsChecked</c> while its own task collapses that checkbox is reading whatever the
	/// person last left ticked on another screen — or in an earlier session, because the setting is saved and
	/// restored. The file names this defect twice and fixes it twice, in its own words: EjectWhenDoneCheck
	/// ("the write flow used to read a checkbox nobody could see") and BitLockerCheck ("Clear the option when
	/// it cannot apply, so every downstream read is honest by construction").
	///
	/// Measured 2026-10-12 across all twelve conditionally-visible option checkboxes: eleven are read only
	/// where their own task displays them. The two bypasses are read by FOUR flows that cannot show them —
	/// the portable clone, both restores, and the VHDX export, whose panel collapses the entire left column.
	/// The sharpest part is where the repair already was: ConfirmOperationSummary's own comment says
	/// "Visibility is the honest test: it is exactly 'could the user see and tick this for what they are
	/// about to do'" — and it sits directly BELOW the two lines that used `!isClone` instead, and above the
	/// three that use it. The lesson was written down between the broken lines and the fixed ones.
	///
	/// Two halves. The first is narrow and exact, and says why: these are the only two options with
	/// cross-screen readers, so they are the only two that need an owner, and nothing may bypass it. The
	/// second generalises to the place the next option will be added: anything the confirmation LISTS is
	/// either visibility-tested there or cleared when it cannot apply — those being the two disciplines this
	/// file already uses, and between them they are what makes a read honest.
	/// </summary>
	[Fact]
	public void AnOptionNobodyCanSeeIsNeitherAppliedNorAnnounced()
	{
		// The one owner, and the fact that it asks about the screen at all.
		var offered = SourceModel.Methods().Where(m => m.Name == "Offered").ToArray();
		Assert.True(offered.Length == 1, $"expected one Offered helper, found {offered.Length}");
		Assert.True(offered[0].Method.ToString().Contains("IsVisible", StringComparison.Ordinal),
			"Offered must ask whether the checkbox is ON SCREEN, not only whether it is ticked. IsVisible and "
				+ "not Visibility: the panel views collapse the whole left column and never touch ModeBox, so "
				+ "only the ancestor-aware test answers for them.");

		foreach (string owner in new[] { "BypassRequirementsWanted", "BypassAccountWanted" })
		{
			var found = SourceModel.Parsed
				.SelectMany(p => p.Root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
				.Where(d => d.Identifier.Text == owner).ToArray();
			Assert.True(found.Length == 1, $"expected one {owner} property, found {found.Length}");
			Assert.True(found[0].ToString().Contains("Offered(", StringComparison.Ordinal),
				$"{owner} must go through Offered rather than asking its own way — one owner, so a change to "
					+ "what 'offered' means reaches every reader.");
		}

		// Nothing reads those two checkboxes behind the owners' backs — except persistence, which stores
		// what the person set; "was this offered for THIS task" is a question for the read, not for the file.
		// Nothing reads those two checkboxes behind the owners' backs - except persistence, which stores
		// what the person set; "was this offered for THIS task" is a question for the read, not for the file.
		// Both access forms, via the one IsOptionRead above: this rule used to carry its own copy of that
		// test, and a second copy of the comment explaining why both forms matter.
		var reads = new List<(SyntaxNode Node, string Target, string File)>();
		foreach (var (file, root) in SourceModel.Parsed)
		{
			foreach (SyntaxNode n in root.DescendantNodes())
				if (IsOptionRead(n, out string box)) reads.Add((n, box, file));
		}

		var behind = new List<string>();
		foreach (var (node, rawTarget, file) in reads)
			{
				string target = rawTarget.Trim();
				if (target is not ("BypassRequirementsCheck" or "BypassAccountCheck")) continue;
				// An assignment is persistence restoring the saved value.
				if (node.Parent is AssignmentExpressionSyntax a && a.Left == node) continue;
				SyntaxNode ma = node;
				string method = OwningMethodName(ma);
				if (method is "SaveUserSettings" or "BypassRequirementsWanted" or "BypassAccountWanted") continue;
				if (method.StartsWith("Load", StringComparison.Ordinal)
						|| method.StartsWith("Apply", StringComparison.Ordinal) && method.Contains("Settings", StringComparison.Ordinal))
					continue;
				behind.Add($"{SourceModel.Where(file, ma)}  in {method}");
			}
		Assert.True(behind.Count == 0,
			"These read a cross-screen option directly instead of through its owner, so a tick left on the "
				+ "Create-USB screen reaches a clone, a restore or an export that never offered it:\n  "
				+ string.Join("\n  ", behind));

		// ...and every option the confirmation lists is either visibility-tested there, or cleared when it
		// cannot apply. Those are the two disciplines this file uses; a third option added without either is
		// the defect this rule exists for.
		var confirm = SourceModel.Methods().Where(m => m.Name == "ConfirmOperationSummary").ToArray();
		Assert.True(confirm.Length == 1, $"expected one ConfirmOperationSummary, found {confirm.Length}");
		string allCode = string.Concat(SourceModel.Parsed.Select(p => p.Root.ToString()));

		var announced = new List<string>();
		int listed = 0;
		foreach (IfStatementSyntax ifs in confirm[0].Method.DescendantNodes().OfType<IfStatementSyntax>())
		{
			string cond = ifs.Condition.ToString();
			Match box = Regex.Match(cond, @"\b([A-Za-z0-9_]+Check)\b");
			if (!box.Success) continue;
			listed++;
			string name = box.Groups[1].Value;
			// One test for all of them. The five hand-written mode conditions this replaced had to be kept
			// in step with Visibility lines two hundred lines away, and two of the five were not.
			if (!Regex.IsMatch(cond, @"\bOffered\s*\(")) announced.Add($"{name}: {Trim120(cond)}");
		}

		Assert.True(listed >= 8,
			$"Only {listed} option(s) read in ConfirmOperationSummary's conditions; there were ten. Re-read "
				+ "this rule rather than leaving it passing over a scope that has moved.");
		Assert.True(announced.Count == 0,
			"The last dialog before the disk is erased lists these without asking whether the person could "
				+ "see and tick them for THIS task, so it promises work the run will not do. Ask Offered(...) "
				+ "like every other option here:\n  " + string.Join("\n  ", announced));
	}

	/// <summary>
	/// RULE — an option the run drops is named where the person looks.
	///
	/// Every option in the last dialog before the disk is erased is a promise, and a run can withdraw one for a
	/// reason the person cannot see: too little space left over, a partition layout out of primaries, an engine
	/// that verifies something other than what it wrote. _dataPartitionSkipped existed for exactly this and was
	/// carried out to the completion dialog — by ONE of the two flows that can withdraw it. The clone announces
	/// four options, can withdraw three, and had neither the flag nor the call, so all three went to the log and
	/// the dialog said "Finished."
	///
	/// Three parts. The first is the shape that caused it: the leftover-space rule existed in two copies and the
	/// answer to the person grew in only one of them. The second is the dialogs: a flow that can name a skipped
	/// hive edit can name a withdrawn option — the two answer the same question and are cleared by the same line.
	/// The third points forward: the announced set is a table here, so a new option in the confirmation fails
	/// this test until someone has decided where its withdrawal is reported.
	/// </summary>
	[Fact]
	public void AnOptionTheRunDropsIsNamedWhereThePersonLooks()
	{
		// --- one owner for the leftover-space decision, and for its refusal ---------------------------
		// Named for what it is, not for the number: 8 GiB is also the headroom in the Windows-size estimate
		// two methods away, so keying on the constant alone made this rule fire on arithmetic it has no
		// opinion about. What must be unique is the quantity — a leftover a caller works out for itself is
		// a second copy of the decision, which is how this defect existed. A SUBTRACTION, because the name
		// alone collides with the disk-cleanup page's "what is left of this category", which this rule has
		// no opinion about either.
		var ownLeftover = new List<string>();
		foreach (var (file, root) in SourceModel.Parsed)
			foreach (VariableDeclaratorSyntax v in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
				if (v.Identifier.Text == "leftover"
						&& v.Initializer?.Value is BinaryExpressionSyntax sub
						&& sub.OperatorToken.IsKind(SyntaxKind.MinusToken)
						&& OwningMethodName(v) != "DataPartitionFitsInLeftover")
					ownLeftover.Add(OwningMethodName(v));
		Assert.True(ownLeftover.Count == 0,
			"Nobody works out what is left over after Windows for themselves — they ask "
				+ "DataPartitionFitsInLeftover, which hands it back. A caller that subtracts its own has a second "
				+ "copy of the decision, and that is how the install grew an answer for the person while the "
				+ "clone, 660 lines away, kept only a log line. Found in: "
				+ string.Join(", ", ownLeftover.Distinct()));

		var floors = SourceModel.Methods()
			.Where(m => m.Method.ToString().Contains("leftover >= 8L * 1024 * 1024 * 1024", StringComparison.Ordinal))
			.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
		Assert.True(floors.Length == 1 && floors[0] == "DataPartitionFitsInLeftover",
			"...and only it holds the floor that decides. Found in: " + string.Join(", ", floors));

		var refusals = SourceModel.Methods()
			.Where(m => m.Method.ToString().Contains("NotePromiseWithheld(L(\"MbDataPartSkipped\"))", StringComparison.Ordinal))
			.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
		Assert.True(refusals.Length == 1 && refusals[0] == "DataPartitionFitsInLeftover",
			"...and so does the refusal that goes with it. Found in: " + string.Join(", ", refusals));

		// Nobody keeps their own tally. One list, one way in, one way out — a second bool is how this started.
		var touch = SourceModel.Methods()
			.Where(m => m.Method.ToString().Contains("_promisesWithheld", StringComparison.Ordinal))
			.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
		var allowed = new[] { "BuildWithheldPromiseSummary", "ConfirmOperationSummary",
			"CreateWindowsToGoFromImageAsync", "NotePromiseWithheld" };
		Assert.True(touch.SequenceEqual(allowed),
			"_promisesWithheld is named outside its own accessors and the two per-run resets; record a withheld "
				+ "promise through NotePromiseWithheld so every dialog that asks gets all of them:\n  expected: "
				+ string.Join(", ", allowed) + "\n  found:    " + string.Join(", ", touch));

		// --- a dialog that can name a skipped hive edit can name a withdrawn option -------------------
		var silent = new List<string>();
		int hiveDialogs = 0;
		foreach (var (file, root) in SourceModel.Parsed)
		{
			foreach (InvocationExpressionSyntax inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
			{
				if (inv.Expression is not MemberAccessExpressionSyntax ma) continue;
				if (ma.Name.Identifier.Text != "Show") continue;
				if (!ma.Expression.ToString().EndsWith("MessageBox", StringComparison.Ordinal)) continue;
				string args = inv.ArgumentList.ToString();
				if (!args.Contains("BuildSkippedHiveSummary()", StringComparison.Ordinal)) continue;
				hiveDialogs++;
				if (!args.Contains("BuildWithheldPromiseSummary()", StringComparison.Ordinal))
					silent.Add($"{SourceModel.Where(file, inv)}  in {OwningMethodName(inv)}");
			}
		}
		Assert.True(hiveDialogs == 2,
			$"Expected the two completion dialogs that report a skipped hive edit; found {hiveDialogs}. Re-read "
				+ "this rule rather than leaving it passing over a scope that has moved.");
		Assert.True(silent.Count == 0,
			"These dialogs name the registry edits the run could not make and say nothing about the options it "
				+ "dropped, which is the same question with the same answer. Add BuildWithheldPromiseSummary():\n  "
				+ string.Join("\n  ", silent));


		// Each withheld promise is said once, and only through the owner: the keys exist for this and for
		// nothing else, so a sentence used as bare dialog text somewhere would be a promise answered in one
		// place and not the other. This is also what pins the two halves nobody else can see - the layout
		// running out of primaries, and the verification the Microsoft engine does not do.
		foreach (string key in new[] { "MbDataPartSkipped", "MbExtraPartsCapped", "MbVerifySkippedDism" })
		{
			var uses = new List<string>();
			foreach (var (file, root) in SourceModel.Parsed)
				foreach (InvocationExpressionSyntax inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
				{
					if (inv.Expression.ToString() != "L") continue;
					if (inv.ArgumentList.ToString() != $"(\"{key}\")") continue;
					SyntaxNode? note = inv.Ancestors().OfType<InvocationExpressionSyntax>()
						.FirstOrDefault(a => a.Expression.ToString() == "NotePromiseWithheld");
					uses.Add(note == null ? $"{SourceModel.Where(file, inv)} NOT through NotePromiseWithheld"
										  : $"{SourceModel.Where(file, inv)} ok");
				}
			Assert.True(uses.Count == 1 && uses[0].EndsWith("ok", StringComparison.Ordinal),
				$"{key} is the answer to one withdrawn promise and belongs in exactly one "
					+ "NotePromiseWithheld call. Found:\n  " + string.Join("\n  ", uses));
		}

		// --- what the confirmation promises, somebody has decided how to withdraw ----------------------
		var confirm = SourceModel.Methods().Where(m => m.Name == "ConfirmOperationSummary").ToArray();
		Assert.True(confirm.Length == 1, $"expected one ConfirmOperationSummary, found {confirm.Length}");

		var announced = new SortedSet<string>(StringComparer.Ordinal);
		foreach (InvocationExpressionSyntax inv in confirm[0].Method.DescendantNodes().OfType<InvocationExpressionSyntax>())
		{
			if (inv.Expression.ToString() != "opts.Add") continue;
			Match k = Regex.Match(inv.ArgumentList.ToString(), @"L\(""([A-Za-z0-9_]+)""\)");
			Assert.True(k.Success, $"an announced option that is not a key: {Trim120(inv.ToString())}");
			announced.Add(k.Groups[1].Value);
		}

		// Each one, and where its withdrawal is reported. The right-hand side is the point of the table: an
		// option whose answer is "nothing can stop it" has to be SAID to be that, once, here.
		var accountedFor = new SortedSet<string>(StringComparer.Ordinal)
		{
			"CoOptBitLocker",    // manage-bde refuses -> MbCloneBitlockerFailed / MbUsbBitlockerFailed
			"CoOptDataPart",     // no room left over  -> MbDataPartSkipped
			"CoOptOtherParts",   // layout out of primaries -> MbExtraPartsCapped
			"CoOptWholeDisk",    // the same cap, against the internal clone's flat promise
			"CoOptVerify",       // the Microsoft engine checks its capture, not the write -> MbVerifySkippedDism
			// These four are edits to a hive mounted from the target, or to the image itself. They cannot be
			// quietly dropped: a hive that would not open is already named by BuildSkippedHiveSummary, and
			// anything else throws and ends the run as a failure.
			"CoOptBypassReq", "CoOptLocalAcct", "DebloatCheck", "CoOptCompact",
			// Driver injection reports the COUNT it managed, in the same dialog, via BuildDriverDebloatSummary.
			"AddAllDriversCheck", "AddNetworkDriversCheck",
		};
		Assert.True(announced.SetEquals(accountedFor),
			"The confirmation's promises and the promises this file knows how to withdraw have drifted apart. "
				+ "Decide where the new one's withdrawal is reported (NotePromiseWithheld) before listing it, or "
				+ "say here that nothing can withdraw it:\n  announced:    " + string.Join(", ", announced)
				+ "\n  accounted for: " + string.Join(", ", accountedFor));
	}

	/// <summary>
	/// RULE — a finished run shows its own result before anything else asks for anything.
	///
	/// Found by driving the duplicator: after the write finished, an owned window titled "Susține DriveForge"
	/// appeared and the status line never reached Ready, for the whole eight and a half minutes the harness
	/// waited. The run's own report was behind the support prompt, because MaybeOfferDonation put its
	/// MessageBox up inside NotifyOperationDone — which every one of fifteen flows calls immediately BEFORE
	/// showing its result. The two flows that also asked AFTER their dialog say what the intent was; their
	/// second ask is also why _successCount, which is SAVED, advanced two per run, so a prompt meant for
	/// "the 1st and every 5th" arrived on every other run.
	///
	/// And one of my own, from this screen's other fix: the refused drives were appended to `results` after
	/// the chime read it, so a run that turned a ticked drive away still rang the success sound.
	/// </summary>
	[Fact]
	public void AFinishedRunShowsItsOwnResultFirst()
	{
		// --- the queue counts the refused drives before anything reads the outcome ---------------------
		var queue = SourceModel.Methods().Where(m => m.Name == "RunImageWriteQueueAsync").ToArray();
		Assert.True(queue.Length == 1, $"expected one RunImageWriteQueueAsync, found {queue.Length}");

		var appends = queue[0].Method.DescendantNodes().OfType<InvocationExpressionSyntax>()
			.Where(i => i.ToString().Contains("results.AddRange(refused)", StringComparison.Ordinal)).ToArray();
		Assert.True(appends.Length == 1, $"expected one results.AddRange(refused), found {appends.Length}");
		var readers = queue[0].Method.DescendantNodes().OfType<InvocationExpressionSyntax>()
			.Where(i => i.Expression.ToString() is "NotifyOperationDone" or "ShowImageWriteResult").ToArray();
		Assert.True(readers.Length >= 2,
			$"Only {readers.Length} reader(s) of the outcome in the queue; there were three. Re-read this rule.");
		var tooLate = readers.Where(r => r.SpanStart < appends[0].SpanStart)
			.Select(r => Trim120(r.ToString())).ToArray();
		Assert.True(tooLate.Length == 0,
			"These read the run's outcome before the drives it refused were added to it, so a run that turned a "
				+ "ticked drive away still counts as a clean success:\n  " + string.Join("\n  ", tooLate));

		// --- the support prompt is armed here and shown somewhere else ---------------------------------
		var offer = SourceModel.Methods().Where(m => m.Name == "MaybeOfferDonation").ToArray();
		Assert.True(offer.Length == 1, $"expected one MaybeOfferDonation, found {offer.Length}");
		Assert.True(!offer[0].Method.ToString().Contains("MessageBox.Show", StringComparison.Ordinal),
			"MaybeOfferDonation must not show its dialog itself: every flow asks it immediately BEFORE showing "
				+ "its own result, so a MessageBox here stands in front of the outcome of the run.");

		// Asked from ONE place. Two flows used to ask again after their dialog, which is what advanced the
		// saved counter two per run.
		var askers = SourceModel.Methods()
			.Where(m => m.Name != "MaybeOfferDonation")
			.Where(m => m.Method.DescendantNodes().OfType<InvocationExpressionSyntax>()
				.Any(i => i.Expression.ToString() == "MaybeOfferDonation"))
			.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
		Assert.True(askers.SequenceEqual(new[] { "NotifyOperationDone" }),
			"The support offer is asked for in one place, because it is throttled on a counter that is saved to "
				+ "disk: a second ask in the same run advances it twice. Asked from: " + string.Join(", ", askers));

		// ...and only that one counter write.
		var counters = SourceModel.Methods()
			.Where(m => m.Method.ToString().Contains("_successCount++", StringComparison.Ordinal))
			.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
		Assert.True(counters.SequenceEqual(new[] { "MaybeOfferDonation" }),
			"_successCount is advanced in one place. Found in: " + string.Join(", ", counters));

		// --- and the deferred shower asks whether one of ours is up, first ----------------------------
		var shower = SourceModel.Methods().Where(m => m.Name == "ShowSupportOfferWhenIdleAsync").ToArray();
		Assert.True(shower.Length == 1, $"expected one ShowSupportOfferWhenIdleAsync, found {shower.Length}");
		string body = shower[0].Method.ToString();
		Assert.True(body.Contains("MbSupportAsk", StringComparison.Ordinal),
			"the deferred shower is where the prompt is shown");
		Assert.True(body.Contains("OwnWindowIsUp(", StringComparison.Ordinal),
			"ShowSupportOfferWhenIdleAsync must ask OwnWindowIsUp before showing: without it the prompt lands on "
				+ "top of the report again, which is the defect this rule exists for.");

		// Both kinds of window, because the app shows both: a WPF ShowDialog pushes a modal frame, a Win32
		// MessageBox does not, and the duplicator's report is the first kind while most reports are the second.
		var probe = SourceModel.Methods().Where(m => m.Name == "OwnWindowIsUp").ToArray();
		Assert.True(probe.Length == 1, $"expected one OwnWindowIsUp, found {probe.Length}");
		string probeBody = probe[0].Method.ToString();
		foreach (string half in new[] { "IsThreadModal", "GetActiveWindow" })
			Assert.True(probeBody.Contains(half, StringComparison.Ordinal),
				$"OwnWindowIsUp must test {half}: one of the two kinds of window this app shows is invisible to "
					+ "the other test.");
	}

}
