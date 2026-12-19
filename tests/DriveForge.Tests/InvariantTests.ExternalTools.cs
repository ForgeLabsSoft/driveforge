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

/// <summary>The ExternalTools rules of the invariant suite; same class as InvariantTests, split by subject only.</summary>
public partial class InvariantTests
{
	/// <summary>
	/// A drive's health may never be decided from its translated label.
	///
	/// DiskItem exposes two things that look interchangeable: HealthText, a localized sentence for display, and
	/// RawHealth, the status Windows itself reports. Passing the first to anything that DECIDES gave three languages
	/// a red "this drive is failing, replace it" banner over a healthy drive, because the check hunts for English
	/// words. Both still exist and still look alike at a call site, so the rule is enforced here rather than trusted.
	/// </summary>
	[Fact]
	public void DriveHealthIsNeverDecidedFromTheTranslatedLabel()
	{
		string[] deciders = { "IsHealthy", "HealthCardColor", "RecordHealthTrend", "LHealth" };
		List<string> problems = new List<string>();

		foreach ((string file, SyntaxNode root) in SourceModel.Parsed)
			foreach (string decider in deciders)
				foreach (InvocationExpressionSyntax call in SourceModel.Calls(root, decider))
					foreach (ArgumentSyntax arg in call.ArgumentList.Arguments)
					{
						string text = arg.ToString();
						// ToolHealthText / HealthTrendText are UI controls, not the label.
						if (!text.Contains("HealthText")) continue;
						if (text.Contains("ToolHealthText") || text.Contains("HealthTrendText")) continue;
						problems.Add($"{SourceModel.Where(file, call)}: {decider}({text}) decides from the TRANSLATED label - pass RawHealth.");
					}

		Assert.True(problems.Count == 0,
			"Drive health is being decided from a translated string, so the verdict changes with the interface " +
			"language:\n  " + string.Join("\n  ", problems));
	}

	/// <summary>
	/// Changing language must not wipe the Drive tools card.
	///
	/// ApplyLanguage walks every string key, calls FindName(key) and writes the static text into whatever control
	/// has that name. Seven controls on that card — ToolHealthText, ToolDriveTitleText, ToolSerialText,
	/// ToolFirmwareText, ToolInterfaceText, ToolSizeText, ToolRecommendationDetailText — are BOTH control names and
	/// string keys, so the loop replaced the selected drive's real readings with the placeholders. Measured: health
	/// read "Good", switching language turned it into "Unknown", and it stayed Unknown, because the card only
	/// re-renders when the SELECTED DISK changes and it had not.
	///
	/// The repair is to clear that guard and re-render. This test exists because the same trap has now caught three
	/// different controls (the Pause buttons, CleanRunButton, and this card), and each was found only by a person
	/// noticing a wrong caption.
	/// </summary>
	[Fact]
	public void ChangingLanguageReRendersTheDriveToolsCard()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "ApplyLanguage").ToArray();
		Assert.True(found.Length == 1, $"Expected exactly one ApplyLanguage, found {found.Length}.");

		string source = found[0].Method.ToString();
		int loop = source.IndexOf("FindName(key)", StringComparison.Ordinal);
		Assert.True(loop >= 0, "ApplyLanguage no longer looks like the FindName loop this rule reasons about.");

		int guard = source.IndexOf("_lastOverviewDiskKey", StringComparison.Ordinal);
		int rerender = source.IndexOf("UpdateDriveToolOverview()", StringComparison.Ordinal);

		Assert.True(guard > loop && rerender > loop,
			"ApplyLanguage must clear _lastOverviewDiskKey and call UpdateDriveToolOverview() AFTER the FindName "
			+ "loop. Without it the loop leaves the Drive tools card showing \"Unknown\" for a drive whose health "
			+ "it just read, and the card will not correct itself until a different disk is selected.");
		Assert.True(rerender > guard,
			"The guard must be cleared BEFORE UpdateDriveToolOverview() is called, or the overview sees the same "
			+ "disk key as last time and returns without re-rendering anything.");
	}

	/// <summary>
	/// RULE - a tool this app downloads and then runs ELEVATED is checked against what its publisher
	/// published, before it is unpacked.
	///
	/// The multi-boot engine is fetched from GitHub into %LOCALAPPDATA%\DriveForge\Tools - a folder every
	/// program running as this user can write to - and is then started with administrator rights and
	/// /PhyDrive:N, which erases a whole disk. The gate that stood there was an Authenticode check with a
	/// prompt on failure, and its comment says it "Guards a MITM'd download or a poisoned cache".
	///
	/// Measured on hardware 2026-10-14: Ventoy2Disk.exe is NotSigned. Get-AuthenticodeSignature returns
	/// NotSigned, no signer, no issuer. So that gate can never succeed - every person sees the same
	/// warning every time, and a planted binary produces the identical prompt to the genuine one. A check
	/// whose answer is a constant carries no information, and the question it asks the person is one they
	/// cannot answer from what they are shown.
	///
	/// What exists instead: Ventoy publishes SHA-256 for every asset, in the release body this flow has
	/// ALREADY downloaded to find the URL. So the bytes are checked against the publisher's own number,
	/// with no extra request, before anything is extracted or run. A release that publishes no hash is
	/// logged rather than refused - breaking the feature on a future release that drops the practice
	/// would be a worse answer than saying so.
	///
	/// The Authenticode gate stays: it is not replaced by this, and the day Ventoy starts signing, it
	/// starts meaning something. This rule holds both.
	/// </summary>
	[Fact]
	public void ADownloadedToolIsCheckedAgainstWhatItsPublisherPublished()
	{
		var owner = SourceModel.Methods().Where(m => m.Name == "ExpectedSha256For").ToArray();
		Assert.True(owner.Length == 1,
			$"expected one ExpectedSha256For - the one place that reads a published hash - found {owner.Length}.");

		var fetch = SourceModel.Methods().Where(m => m.Name == "EnsureVentoyAsync").ToArray();
		Assert.True(fetch.Length == 1, $"expected one EnsureVentoyAsync, found {fetch.Length}");
		var calls = fetch[0].Method.DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
		string[] names = calls.Select(c => c.Expression.ToString()).ToArray();

		Assert.True(names.Any(n => n.EndsWith("ExpectedSha256For", StringComparison.Ordinal)),
			"EnsureVentoyAsync no longer reads the hash its publisher published, so the only thing standing "
			+ "between a substituted download and an elevated whole-disk write is a signature check that "
			+ "cannot succeed - measured: Ventoy2Disk.exe is NotSigned.");
		Assert.True(fetch[0].Method.ToString().Contains("SHA256.Create", StringComparison.Ordinal),
			"EnsureVentoyAsync no longer computes a SHA-256 of what it downloaded.");

		// Before the unpacking, not after: a check that runs once the files are already on disk has let
		// the thing it was checking out of the box.
		var extract = calls.Where(c => c.Expression.ToString().EndsWith("ExtractToDirectory", StringComparison.Ordinal)).ToArray();
		Assert.True(extract.Length == 1,
			$"EnsureVentoyAsync should unpack in exactly one place; found {extract.Length}.");
		var hashRead = calls.Where(c => c.Expression.ToString().EndsWith("ExpectedSha256For", StringComparison.Ordinal)).ToArray();
		Assert.True(hashRead[0].SpanStart < extract[0].SpanStart,
			"The download is unpacked before it is checked against the published hash.");

		// And the signature gate is still there - this adds to it, it does not replace it. The day Ventoy
		// starts signing its binaries, that check starts carrying information again.
		// BOTH, not at least one: the binary just downloaded AND the one already in the cache. The cached
		// path is the poisoned-cache case the gate exists for, and a rule that accepted one call passed
		// while the other was being removed - found by mutation.
		int gates = names.Count(n => n.EndsWith("EnsureVentoyTrustedAsync", StringComparison.Ordinal));
		Assert.True(gates == 2,
			$"EnsureVentoyAsync puts {gates} of its two binaries through the Authenticode gate. Both have "
			+ "to go through it: the one just downloaded, and the one already sitting in a folder every "
			+ "program running as this user can write to. The hash check does not replace it - one says "
			+ "the bytes are the published ones, the other would say who vouches for them.");
	}

	/// <summary>
	/// The capacity test must not pronounce a drive genuine beyond what it actually wrote.
	///
	/// It can only write the FREE space, so on a drive with files on it most of the claimed capacity is
	/// never touched - and a counterfeit can sit in the untouched part. The confirmation says so
	/// ("for a complete check, run it on an empty drive"); the verdict used to retract it with "the
	/// capacity is real" whatever fraction had been covered. The last message is the one remembered,
	/// and this is the one tool whose entire purpose is catching a drive that lies about its size.
	/// </summary>
	[Fact]
	public void TheCapacityVerdictMatchesWhatWasActuallyTested()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "CapacityTest_Click").ToArray();
		Assert.True(found.Length == 1, $"Expected one CapacityTest_Click, found {found.Length}.");
		string code = string.Join("\n", found[0].Method.ToString().Split('\n')
			.Where(l => !l.TrimStart().StartsWith("//")));

		Assert.True(code.Contains("CapGenuinePartial", StringComparison.Ordinal),
			"A drive is called genuine on one verdict however little of it was reached. On a drive that is "
			+ "mostly full that is a few gigabytes of evidence standing in for the whole claimed size.");

		// A COMPARISON, not a co-occurrence. The first version of this rule matched verifiedOk and
		// disk.Size appearing on one line - which the CapGenuinePartial format call does, so replacing the
		// coverage test with `verifiedOk >= 0` left it green while every drive got the full verdict again.
		// The decision itself is tested by its inputs and outputs (CapacityAssessmentTests); this only keeps the window asking it with
		// what was verified AND what the drive claims, not with the read-back alone.
		Assert.True(Regex.IsMatch(code, @"CapacityAssessment\.Evaluate\([^;]*verifiedOk[^;]*disk\.Size"),
			"The verdict is not decided from what was verified against what the drive claims, so the choice between the "
			+ "two verdicts cannot be about coverage at all.");
	}

	/// <summary>
	/// A counter the drive does not report must not borrow the next line's text as its value.
	///
	/// The health report prints "Key : value" per line. A drive that exposes no counter prints "Key :" with nothing after
	/// it, and a pattern that skipped whitespace with \s* ran over the line break and read the NEXT line - so the table
	/// showed "WriteLatencyMax" as the number of write errors.
	/// </summary>
	[Fact]
	public void AnEmptyReportValueDoesNotReadTheNextLine()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "ExtractReportValue").ToArray();
		Assert.True(found.Length == 1, $"Expected one ExtractReportValue, found {found.Length}.");
		string code = string.Join("\n", found[0].Method.ToString().Split('\n')
			.Where(l => !l.TrimStart().StartsWith("//")));
		Assert.False(code.Contains(@"@""\s*:\s*", StringComparison.Ordinal) || code.Contains(@"\s*:\s*(", StringComparison.Ordinal),
			"The value pattern lets whitespace after the colon include a line break, so an empty value reads the next line.");
	}

	/// <summary>
	/// An operation-time estimate says whether it measured this drive.
	///
	/// Two different numbers reach the same sentence. One is the speed test's, taken over 80 MB and then
	/// multiplied out over a whole clone, which assumes a drive holds its opening speed for hundreds of
	/// times as long. The other is a flat 60 MB/s written into the code for when no test has been run.
	/// They used to produce identical wording, so a guess and a measurement were indistinguishable in
	/// the one dialog that stands between the user and an erase.
	///
	/// The fix is a sentence, not a better number, so it is a sentence this guards: both endings exist,
	/// and the one that is used comes from whether a measurement was actually found.
	/// </summary>
	[Fact]
	public void AnEstimateSaysWhetherItMeasuredTheDrive()
	{
		string code = SourceModel.Methods().Single(m => m.Name == "EstimateOperationTime")
			.Method.ToString();

		Assert.True(code.Contains("\"EstFromBurst\"") && code.Contains("\"EstNoTest\""),
			"The estimate must have both endings - one for a figure measured over the speed test's"
				+ " 80 MB, one for the flat default - or a guess reads exactly like a measurement:\n" + code);

		// And the choice has to come from whether a measurement was found, not from anything else: a
		// `bool measured = true` keeps both keys in the file and says the wrong one every time.
		Assert.True(Regex.IsMatch(code, @"bool\s+measured\s*=[^;]*\bmbps\s*>"),
			"Which ending the estimate uses must be decided by the measured speed itself:\n" + code);
	}

	/// <summary>
	/// A verdict is never a constant.
	///
	/// Create partition and Delete volume each wrote <c>bool ok = true;</c> and then chose between a
	/// Done and a Failed message with it. PtCreateFailed exists in all seventeen languages - "Could not
	/// create a partition - there may be no unallocated space on the disk" - and could not be reached, so
	/// a Create on a disk with no unallocated space answered "Done. A new partition was created".
	/// Delete was worse: there was no PtDeleteFailed at all, and its unreachable branch pointed at
	/// PtResizeFailed, so a failed deletion would have said diskpart could not RESIZE the volume. Dead
	/// code is where a wrong message hides.
	///
	/// The comment defending the constant was half right: diskpart's output is localized, so the word
	/// "successfully" cannot be parsed in sixteen of seventeen languages. The conclusion does not
	/// follow. The Resize flow in the same screen had already answered it by measuring the volume before
	/// and after, and these now count partitions the same way.
	///
	/// What this looks for is the mechanism, not the two sites: a bool local initialised to a literal,
	/// used as the condition of a conditional whose branches look up text. Deriving the flag from
	/// something measured is what makes a verdict a verdict.
	///
	/// It does NOT check that the measurement is compared the right way round - inverting one of these
	/// (Create looking for FEWER partitions) passes, and was run to confirm it. That is deliberate: the
	/// direction is semantic, asserting it here would be copying the implementation into the test, and an
	/// inverted comparison announces itself on the first run by failing every success. A constant does the
	/// opposite - it never fails, so nobody ever sees the branch behind it.
	/// </summary>
	[Fact]
	public void AVerdictIsNeverAConstant()
	{
		var offenders = new List<string>();
		foreach (var (file, method, name) in SourceModel.Methods())
		{
			// bool locals that start life as a literal true/false.
			var constants = new HashSet<string>(StringComparer.Ordinal);
			foreach (var v in method.DescendantNodes().OfType<VariableDeclaratorSyntax>())
			{
				if ((v.Parent as VariableDeclarationSyntax)?.Type.ToString() != "bool") continue;
				if (v.Initializer?.Value is LiteralExpressionSyntax lit
					&& (lit.Token.IsKind(SyntaxKind.TrueKeyword) || lit.Token.IsKind(SyntaxKind.FalseKeyword)))
					constants.Add(v.Identifier.Text);
			}
			if (constants.Count == 0) continue;

			// A later assignment from something real is the flag being decided, which is the point.
			foreach (var asg in method.DescendantNodes().OfType<AssignmentExpressionSyntax>())
				if (asg.Left is IdentifierNameSyntax lid && asg.Right is not LiteralExpressionSyntax)
					constants.Remove(lid.Identifier.Text);

			foreach (var cond in method.DescendantNodes().OfType<ConditionalExpressionSyntax>())
			{
				if (cond.Condition is not IdentifierNameSyntax flag
					|| !constants.Contains(flag.Identifier.Text)) continue;
				// Only when the two branches are TEXT the user reads - a constant flag picking between two
				// code paths is an ordinary switch, not a verdict.
				var keys = Regex.Matches(cond.ToString(), "L\\(\\s*\"([A-Za-z0-9_]+)\"")
					.Select(m => m.Groups[1].Value).ToList();
				if (keys.Count < 2) continue;
				string between = string.Join(" and ", keys);
				offenders.Add($"{SourceModel.Where(file, cond)} in {name}: {flag.Identifier.Text}"
					+ $" is a literal, choosing between {between}");
			}
		}
		Assert.True(offenders.Count == 0,
			"A success/failure message is being chosen by a flag that cannot be false, which makes the other"
				+ " message dead code:\n  " + string.Join("\n  ", offenders));
	}

	/// <summary>
	/// Every tool the Start button can run is selectable from a button on screen.
	///
	/// Three were not. ToolStartButton_Click dispatches on selectedDriveTool and has always had cases
	/// for ToolSmart, ToolRepair and ToolKit - and selectedDriveTool could only become one of those
	/// three inside the very handlers that switch reaches. Circular, so unreachable: git shows
	/// MainWindow.xaml never referenced their handlers in the repo's history. Three implemented
	/// features, with code, a dispatcher case and seventeen languages of strings, and no way in. The
	/// app even said "Recommended next step: press Repair."
	///
	/// Nothing caught it. The dead-code rule could not: those handlers ARE referenced - by the
	/// dispatcher - so they counted as used. Being referenced is not being reachable, and that is the
	/// gap this closes.
	///
	/// A tool counts as selectable when some method that calls SelectDriveTool(ThatTool, ...) is wired
	/// to a Click in the XAML. One hop only - a chain of code-only callers would still be unreachable
	/// by the same argument, so one hop is the honest test.
	/// </summary>
	[Fact]
	public void EveryToolTheStartButtonRunsIsSelectableOnScreen()
	{
		string code = Mw.MainWindowSource;
		string xaml = File.ReadAllText(Path.Combine(Mw.RepoRoot, "MainWindow.xaml"));

		// The constants the dispatcher switches on.
		var tools = Regex.Matches(code, @"private const int (Tool[A-Za-z]+) = \d+;")
			.Select(m => m.Groups[1].Value).Distinct().ToList();
		Assert.True(tools.Count >= 5, $"only {tools.Count} Tool* constants found - the scan is wrong.");

		// Click="Handler" in the XAML.
		var wired = Regex.Matches(xaml, @"Click=""([A-Za-z0-9_]+)""")
			.Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

		var unreachable = new List<string>();
		foreach (string tool in tools)
		{
			// Methods whose body selects this tool.
			var setters = SourceModel.Methods()
				.Where(m => Regex.IsMatch(m.Method.ToString(), @"SelectDriveTool\(\s*" + tool + @"\b"))
				.Select(m => m.Name).Distinct().ToList();
			if (setters.Count == 0)
			{
				unreachable.Add($"{tool}: nothing calls SelectDriveTool({tool}, ...)");
				continue;
			}
			if (setters.Any(wired.Contains)) continue;
			unreachable.Add($"{tool}: selected only by {string.Join(", ", setters)}, and no Click in the"
				+ " XAML reaches any of them");
		}
		Assert.True(unreachable.Count == 0,
			"The Start button dispatches to these, and the user has no way to select them:\n  "
				+ string.Join("\n  ", unreachable));
	}

	/// <summary>
	/// The disk rescan speaks on the status line only when it has the floor.
	///
	/// This is the companion to the rule above, and it exists because that rule's fix was INVISIBLE without
	/// it. After a stopped backup the catch wrote "Stopped." and the screen still read "Ready." — twice, on
	/// two hardware runs, before the reason turned up. The rescan is provoked by the app's OWN teardown: the
	/// backup deletes its VSS snapshot, a volume disappears, the device-change debounce fires moments after
	/// the operation ended, nothing is holding busy any more, so the rescan claims it and announces
	/// "Scanning disks…" — over the verdict. Then its own tidy-up at the end replaced that announcement with
	/// "Ready.", and the verdict was gone about two seconds after being written.
	///
	/// A background activity that overwrites a foreground verdict is the defect class, and the fix is the
	/// same shape as the campaign's others: the rescan asks whether the line is its to write. So no write in
	/// here is unconditional. Each one sits under `silent` (the device-change rescan is passive by design
	/// everywhere else too), under `_refreshOwnsBusy` plus its scan ticket (this invocation holds busy), or
	/// under the comparison against _operationStatusText (the line is still the rescan's own text) — and the
	/// one that reports a failed scan is allowed to speak over anything, because an empty picker with no
	/// explanation beside it is worse.
	/// </summary>
	[Fact]
	public void TheDiskRescanDoesNotSpeakOverAnOperationsVerdict()
	{
		var refresh = SourceModel.Methods().Where(m => m.Name == "RefreshDisksAsync").ToArray();
		Assert.True(refresh.Length == 1, $"expected one RefreshDisksAsync, found {refresh.Length}");
		SyntaxNode body = refresh[0].Method;

		// Every way this method can put text on the status line: a direct assignment, or SetBusy with a
		// status argument that is not plainly null.
		var writes = new List<(SyntaxNode Node, string Text)>();
		foreach (AssignmentExpressionSyntax a in body.DescendantNodes().OfType<AssignmentExpressionSyntax>())
			if (a.Left is MemberAccessExpressionSyntax t && t.Name.Identifier.Text == "Text"
					&& (t.Expression as IdentifierNameSyntax)?.Identifier.Text == "StatusText")
				writes.Add((a, a.ToString()));
		foreach (InvocationExpressionSyntax inv in SourceModel.Calls(body, "SetBusy"))
		{
			ArgumentSyntax status = inv.ArgumentList.Arguments.FirstOrDefault(
				x => x.NameColon?.Name.Identifier.Text == "status")
				?? inv.ArgumentList.Arguments.Skip(1).FirstOrDefault();
			if (status is null) continue;
			if (status.Expression.IsKind(SyntaxKind.NullLiteralExpression)) continue;
			writes.Add((inv, inv.ToString()));
		}

		Assert.True(writes.Count >= 3,
			$"Only {writes.Count} status-line write(s) found in RefreshDisksAsync; there were four. Re-read "
				+ "this rule rather than leaving it passing over a scope that has moved.");

		var unguarded = new List<string>();
		foreach (var (node, text) in writes)
		{
			// The guard may be the enclosing `if`, or a condition written into the value itself
			// (`silent ? null : L("BzScanDisks")`), which is how the claim at the top of the method asks.
			string conditions = string.Join(" ", node.Ancestors().TakeWhile(n => n != body)
				.OfType<IfStatementSyntax>().Select(i => i.Condition.ToString()));
			string inValue = string.Join(" ", node.DescendantNodes().OfType<ConditionalExpressionSyntax>()
				.Select(c => c.Condition.ToString()));
			string asked = conditions + " " + inValue;
			bool hasFloor = asked.Contains("silent", StringComparison.Ordinal)
				|| asked.Contains("_refreshOwnsBusy", StringComparison.Ordinal)
				|| asked.Contains("_operationStatusText", StringComparison.Ordinal);
			// A failed scan beside an emptied picker speaks over anything.
			if (text.Contains("ErrDiskScan", StringComparison.Ordinal)) continue;
			if (!hasFloor) unguarded.Add($"{SourceModel.Where(refresh[0].File, node)}  {Trim120(text)}");
		}

		Assert.True(unguarded.Count == 0,
			"A rescan writes the status line here without asking whether the line is its to write, so it can "
				+ "paint over the verdict an operation just left there. Gate it on `silent`, on "
				+ "`_refreshOwnsBusy && _refreshBusyScan == myScan`, or on the line still being the rescan's "
				+ "own text.\n  " + string.Join("\n  ", unguarded));
	}

	/// <summary>
	/// No entry in the ISO catalog hard-codes a version.
	///
	/// The catalog says so about itself — "Distros whose latest ISO is resolved live from a stable source
	/// (durable — no hard-coded versions)" — and five of its six entries were: Mint walks
	/// linuxmint/stable/ for the newest version directory, Debian uses current-live/, Arch uses iso/latest/.
	/// The Ubuntu entry pinned 24.04 TWICE, in the directory it indexed AND in the filename pattern, so
	/// "Get latest" could not return anything newer than a 24.04 point release. Measured 2026-10-12 by
	/// running the app's own ResolveCatalog over the real indexes: releases.ubuntu.com was already serving
	/// 26.04.1 LTS while Mint and Debian resolved to 22.3 and 13.7.0, both current. Two LTS generations
	/// behind, on the distro most people would pick, under a comment promising the opposite.
	///
	/// A version is a digit group, a dot, and another digit group. That is all this looks for, and no
	/// stripping of character classes is needed first — which was measured, not assumed, by writing the
	/// stripping and then checking it was load-bearing: it was not. In a regex the digits that mean "any
	/// digit" always sit inside a class, so the character immediately before the dot is "]" or a
	/// quantifier, never a bare digit: "[0-9]+(?:\.[0-9]+)?/" and "ubuntu-[0-9.]+-desktop-amd64\.iso"
	/// both pass untouched, while "ubuntu-24\.04" does not. The architecture strings ("64-bit", "amd64",
	/// "x86_64") carry digits with no dot between them at all.
	///
	/// Checked against every field including the LABEL, because "Ubuntu 24.04 LTS" is the same pin wearing
	/// a different hat: the label is what the person reads, and it went stale with the URL.
	/// </summary>
	[Fact]
	public void NoIsoCatalogEntryHardCodesAVersion()
	{
		var catalog = SourceModel.Parsed
			.SelectMany(p => p.Root.DescendantNodes().OfType<FieldDeclarationSyntax>())
			.Where(f => f.Declaration.Variables.Any(v => v.Identifier.Text == "IsoCatalog"))
			.ToArray();
		Assert.True(catalog.Length == 1, $"expected one IsoCatalog field, found {catalog.Length}");

		// Every string literal in the initialiser: the labels and the three URL/pattern fields.
		string[] literals = catalog[0].DescendantNodes().OfType<LiteralExpressionSyntax>()
			.Where(l => l.Token.IsKind(SyntaxKind.StringLiteralToken))
			.Select(l => l.Token.ValueText).ToArray();
		Assert.True(literals.Length >= 12,
			$"Only {literals.Length} literal(s) found in IsoCatalog; six entries carry at least two each. "
				+ "Re-read this rule rather than leaving it passing over a scope that has moved.");

		var pinned = new List<string>();
		foreach (string lit in literals)
		{
			Match v = Regex.Match(lit, @"\d+\\?\.\d+");
			if (v.Success) pinned.Add($"\"{Trim120(lit)}\"  pins \"{v.Value}\"");
		}

		Assert.True(pinned.Count == 0,
			"The ISO catalog promises it has no hard-coded versions, and these pin one. An entry that names "
				+ "a version serves that version for ever: \"Get latest\" on Ubuntu was two LTS generations "
				+ "behind. Resolve the version from the server — Kind.TwoStep walks a directory index and "
				+ "NaturalSortKey picks the newest:\n  " + string.Join("\n  ", pinned));
	}

	/// <summary>
	/// The checksum check is offered where an ISO arrives, and nothing claims the app cannot do it.
	///
	/// The hashing loop used to live inside VerifyIsoButton_Click, so it could only ever hash
	/// <c>sourcePath</c> — the file picked on the Create-USB or write-ISO screen. The Download-an-ISO
	/// screen collapses the panel that button sits in, so the one place a multi-gigabyte OS image actually
	/// arrives had nothing to offer; and DlHttpWarn told the person so, in every language: "its contents can
	/// be altered in transit **and there is no checksum check**". The app had the check the whole time, one
	/// screen away.
	///
	/// This is a narrow regression pin, and worth saying so: the first half is derived — the hashing owner
	/// must be reached from both the button and the download — but the second half is a literal guard on one
	/// sentence, because "no string claims a capability the app lacks" is not something a rule can derive.
	/// It is still the half that would have caught the original defect, because the sentence is what made
	/// the gap a lie rather than merely a gap.
	/// </summary>
	[Fact]
	public void TheChecksumCheckIsOfferedWhereAnIsoArrives()
	{
		var owner = SourceModel.Methods().Where(m => m.Name == "HashFileForChecksumAsync").ToArray();
		Assert.True(owner.Length == 1,
			$"Expected one HashFileForChecksumAsync, found {owner.Length}. The user-facing checksum has one "
				+ "owner so that every screen where a file arrives can offer it, not just the screen that "
				+ "happens to own sourcePath.");

		foreach (string caller in new[] { "VerifyIsoButton_Click", "DownloadIsoAsync" })
		{
			var m = SourceModel.Methods().Where(x => x.Name == caller).ToArray();
			Assert.True(m.Length == 1, $"expected one {caller}, found {m.Length}");
			Assert.True(SourceModel.Calls(m[0].Method, "HashFileForChecksumAsync").Any(),
				$"{caller} does not offer the checksum check. A freshly downloaded OS image, about to be "
					+ "written to a disk and booted, is the moment the check means something.");
		}

		// ...and no sentence tells the person the app cannot do what it just did. The table is read here
		// rather than in LocalizationTests so the two halves of one claim stay in one place: the code must
		// offer the check AND the text must not deny it.
		var strings = (Dictionary<string, Dictionary<string, string>>)Mw.Field("Strings");
		var liars = new List<string>();
		foreach (string lang in strings.Keys)
			foreach (var (key, value) in strings[lang])
				if (Regex.IsMatch(value, @"no checksum|without a checksum|checksum check\b.{0,12}\bnone",
						RegexOptions.IgnoreCase))
					liars.Add($"{key} [{lang}]: {Trim120(value)}");
		Assert.True(liars.Count == 0,
			"These say the app does no checksum check, and it does — offered on the Create-USB screen, the "
				+ "write-ISO screen, and after a download:\n  " + string.Join("\n  ", liars));
	}

	/// <summary>
	/// A tool the app runs ELEVATED is never located by searching a tree for its name.
	///
	/// Both downloaded engines live under %LOCALAPPDATA%\DriveForge\Tools — which every program running as
	/// this user can write to — and both are then started elevated. EnsureWimlibAsync says why that matters,
	/// about itself: "at fixed paths rather than by searching the tree for anything named wimlib-imagex.exe
	/// — that search returned the first match in enumeration order, which an attacker chooses."
	///
	/// FindVentoyExe was still doing exactly that: GetFiles(root, "Ventoy2Disk.exe", AllDirectories)
	/// .FirstOrDefault(). A planted copy only has to sort earlier than the real one. The lesson had been
	/// learnt, written down, and applied to one of the two siblings.
	///
	/// So: any recursive search for an executable must reject an ambiguous answer rather than pick one. The
	/// scope is derived from what the search is FOR — a GetFiles call whose pattern names a .exe with
	/// SearchOption.AllDirectories — so a third engine added tomorrow is in it the moment it is written.
	/// </summary>
	[Fact]
	public void AnElevatedToolIsNeverTheFirstMatchOfATreeSearch()
	{
		var searches = new List<(string Where, InvocationExpressionSyntax Call)>();
		foreach (var (file, root) in SourceModel.Parsed)
			foreach (InvocationExpressionSyntax inv in SourceModel.Calls(root, "GetFiles"))
			{
				string text = inv.ToString();
				if (!text.Contains("AllDirectories", StringComparison.Ordinal)) continue;
				if (!Regex.IsMatch(text, @"""[^""]*\.exe""", RegexOptions.IgnoreCase)) continue;
				searches.Add((SourceModel.Where(file, inv), inv));
			}

		Assert.True(searches.Count >= 1,
			"No recursive search for an executable found at all. This rule exists because one was used to "
				+ "locate a binary that is then run elevated; if none is left, re-read it rather than "
				+ "leaving it passing over nothing.");

		var picked = new List<string>();
		foreach (var (where, call) in searches)
		{
			// The statement the search feeds into: taking "the first" of an ambiguous answer is the defect,
			// and counting the matches first is the fix.
			SyntaxNode scope = call.FirstAncestorOrSelf<BlockSyntax>() ?? call.Parent ?? call;
			string around = scope.ToString();
			bool takesFirst = Regex.IsMatch(call.Parent?.ToString() ?? "",
				@"\.\s*(?:FirstOrDefault|First|Single)\s*\(\s*\)");
			// EXACTLY one. A bare "is there at least one" comparison is the same defect with a count in
			// front of it: `found.Length >= 1 ? found[0] : null` still trusts whichever copy enumeration
			// returned. Found by asking what the mutation for this rule would have to be.
			bool countsFirst = Regex.IsMatch(around, @"\.\s*Length\s*==\s*1\b")
				|| Regex.IsMatch(around, @"\.\s*Count\(\)\s*==\s*1\b");
			if (takesFirst || !countsFirst)
				picked.Add($"{where}  {Trim120(call.ToString())}");
		}

		Assert.True(picked.Count == 0,
			"This locates an executable by searching a tree and then trusts whichever copy enumeration "
				+ "returned. The folder is writable by every program running as this user and the binary is "
				+ "started elevated, so a planted copy only has to sort earlier. Count the matches and refuse "
				+ "an ambiguous answer — the caller re-extracts from the official download:\n  "
				+ string.Join("\n  ", picked));
	}

	/// <summary>
	/// RULE — what the run records about a drive reaches its report.
	///
	/// The image writer is the most carefully built flow in the app: typed outcomes instead of re-reading
	/// stopRequested, a per-drive core that never throws so one dead stick cannot abandon the queue behind it,
	/// a read-back opened with FILE_FLAG_NO_BUFFERING so a fake-capacity drive cannot verify out of the OS
	/// cache. Everything it learns about a drive it writes down. Three things it wrote down never reached the
	/// person:
	///
	///   - DriveWriteOutcome.Rejected and DriveWriteResult.Reason were declared for the drives the run refuses,
	///     and BOTH report paths already rendered them — nothing ever produced one. So eight ticked drives with
	///     two refused ended as "6 of 6 drives written", and the two were in no list the person could still see.
	///   - LeftOffline ("both online attempts failed, so this disk really is still offline — record it instead
	///     so the run can say which one") reached the multi-drive report and not the one-drive dialog, which is
	///     the common case: "Done… plug it into the target PC", information icon, over a drive Windows hides.
	///   - ImageTargetRejection says it exists so the rule cannot drift, and the DiskBox target was vetted by a
	///     copy of two of its five tests. The test the copy lacked was the ambiguity refusal, which greys out
	///     two indistinguishable drives in the picker while the one chosen above them was written to by NUMBER.
	///
	/// So: every outcome is produced by someone and named by the reporter; everything the multi-drive report
	/// reads off a result, the one-drive dialog reads too; and the target rule has exactly one owner.
	/// </summary>
	[Fact]
	public void WhatTheRunRecordsAboutADriveReachesItsReport()
	{
		var reporter = SourceModel.Methods().Where(m => m.Name == "ShowImageWriteResult").ToArray();
		Assert.True(reporter.Length == 1, $"expected one ShowImageWriteResult, found {reporter.Length}");
		string reporterText = reporter[0].Method.ToString();

		// --- every outcome is produced by someone, and named by the reporter -------------------------
		var outcomeEnum = SourceModel.Parsed.SelectMany(p => p.Root.DescendantNodes().OfType<EnumDeclarationSyntax>())
			.Where(e => e.Identifier.Text == "DriveWriteOutcome").ToArray();
		Assert.True(outcomeEnum.Length == 1, $"expected one DriveWriteOutcome enum, found {outcomeEnum.Length}");
		var values = outcomeEnum[0].Members.Select(m => m.Identifier.Text).ToArray();
		Assert.True(values.Length >= 9,
			$"Only {values.Length} outcome(s); there were nine. Re-read this rule rather than leaving it passing "
				+ "over a scope that has moved.");

		// PRODUCED means something BUILDS a result with it: the value passed as an argument to a call or to a
		// `new DriveWriteResult(...)`. Not merely named — `Wrote` and `Ok` list four of these outcomes in their
		// own predicates, so "appears in some member other than the reporter" called every one of them produced
		// and the rule went green on an outcome whose only producer had just been taken away. Found by mutation.
		// Keyed on the two things that BUILD a result - the local `Result(...)` helper and `new DriveWriteResult`
		// - and then any outcome named anywhere inside one of those, because the argument is often a
		// ConditionalExpression: `Result(stopRequested ? NotAttempted : IdentityChanged)`. Matching the
		// argument's own text called IdentityChanged unproduced, which is this file's oldest blind spot
		// (see LiteralPartsOf) showing up in a third rule.
		var built = new SortedSet<string>(StringComparer.Ordinal);
		foreach (var (file, method, name) in SourceModel.Methods())
		{
			if (name == "ShowImageWriteResult") continue;
			foreach (SyntaxNode maker in method.DescendantNodes())
			{
				bool isMaker = maker switch
				{
					InvocationExpressionSyntax inv => inv.Expression.ToString() == "Result",
					ObjectCreationExpressionSyntax oc => oc.Type.ToString() == "DriveWriteResult",
					_ => false
				};
				if (!isMaker) continue;
				foreach (MemberAccessExpressionSyntax ma in maker.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
					if (ma.Expression.ToString() == "DriveWriteOutcome") built.Add(ma.Name.Identifier.Text);
			}
		}
		var unproduced = values.Where(v => !built.Contains(v)).ToList();
		var unreported = values.Where(v => !reporterText.Contains("DriveWriteOutcome." + v, StringComparison.Ordinal)).ToList();
		Assert.True(unproduced.Count == 0,
			"These outcomes are declared and rendered and nothing ever produces one, so the case they describe "
				+ "is silently missing from the report: " + string.Join(", ", unproduced));
		Assert.True(unreported.Count == 0,
			"These outcomes can happen to a drive and the report has no words for them: "
				+ string.Join(", ", unreported));

		// --- the one-drive dialog reads what the multi-drive report reads ----------------------------
		// The reporter's two halves are split by `DriveWriteResult r = results[0];`: above it the loop over `x`,
		// below it the single dialog over `r`. Compare the two sets of members by name.
		var split = reporter[0].Method.DescendantNodes().OfType<VariableDeclaratorSyntax>()
			.Where(v => v.Identifier.Text == "r").ToArray();
		Assert.True(split.Length == 1, $"expected one `r` in the reporter, found {split.Length}");
		int boundary = split[0].SpanStart;

		var multi = new SortedSet<string>(StringComparer.Ordinal);
		var single = new SortedSet<string>(StringComparer.Ordinal);
		foreach (MemberAccessExpressionSyntax ma in reporter[0].Method.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
		{
			string who = ma.Expression.ToString();
			if (who == "x" && ma.SpanStart < boundary) multi.Add(ma.Name.Identifier.Text);
			else if (who == "r" && ma.SpanStart > boundary) single.Add(ma.Name.Identifier.Text);
		}
		Assert.True(multi.Count >= 5,
			$"Only {multi.Count} member(s) read in the enumerating report; there were seven. Re-read this rule.");

		// What a ROW needs and a dialog does not: the row has to name its drive, because eight of them scroll
		// past; the one-drive dialog is about the drive the person just picked and already names it in its own
		// sentence. Everything else is something the run LEARNED, and belongs in both.
		var rowOnly = new SortedSet<string>(StringComparer.Ordinal)
		{ "DiskNumber", "FriendlyName", "Size", "Identity", "Ok" };
		var dropped = multi.Where(m => !single.Contains(m) && !rowOnly.Contains(m)).ToArray();
		Assert.True(dropped.Length == 0,
			"The enumerating report tells the person these and the one-drive dialog does not, so the commonest "
				+ "case is the one that says least: " + string.Join(", ", dropped)
				+ "\n  enumerating report: " + string.Join(", ", multi)
				+ "\n  one-drive dialog:   " + string.Join(", ", single));

		// --- one owner for "can this disk take this image" -------------------------------------------
		var sizeRule = SourceModel.Methods()
			.Where(m => m.Method.ToString().Contains("(isoSize + 4095) / 4096 * 4096 > disk.Size", StringComparison.Ordinal))
			.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
		Assert.True(sizeRule.Length == 1 && sizeRule[0] == "ImageTargetRejection",
			"The padded-size test belongs to ImageTargetRejection and nowhere else - a second copy is how the "
				+ "DiskBox target came to be vetted by two of its five tests. Found in: " + string.Join(", ", sizeRule));

		var srcRule = SourceModel.Methods()
			.Where(m => m.Method.ToString().Contains("PhysicalDiskOfPath(src) == disk.Number", StringComparison.Ordinal))
			.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
		Assert.True(srcRule.Length == 1 && srcRule[0] == "ImageTargetRejection",
			"...and so does the source-on-target test. Found in: " + string.Join(", ", srcRule));

		// The fail-closed ambiguity refusal is reached THROUGH the owner, so a caller cannot forget to chain it.
		var ambig = SourceModel.Methods()
			.Where(m => m.Name != "AmbiguousTargetReason")
			.Where(m => m.Method.ToString().Contains("AmbiguousTargetReason(", StringComparison.Ordinal))
			.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
		Assert.True(ambig.Length == 1 && ambig[0] == "ImageTargetRejection",
			"AmbiguousTargetReason is called from ImageTargetRejection and nowhere else: as a separate call every "
				+ "caller had to remember to chain it, and the one drive the app always writes to went through "
				+ "neither. Called from: " + string.Join(", ", ambig));

		// ...and the flow that writes to one drive asks the owner rather than its own questions.
		var front = SourceModel.Methods().Where(m => m.Name == "WriteIsoImageFlowAsync").ToArray();
		Assert.True(front.Length == 1, $"expected one WriteIsoImageFlowAsync, found {front.Length}");
		Assert.True(front[0].Method.ToString().Contains("ImageTargetRejection(disk, src, isoSize)", StringComparison.Ordinal),
			"The single-drive flow must vet its target through ImageTargetRejection; its own inline copy of two "
				+ "of those tests is the defect this rule exists for.");
	}

	/// <summary>
	/// RULE — an ISO catalog pattern can express a point release with any number of groups.
	///
	/// The sibling rule above forbids a PINNED version. This one forbids a pattern that cannot
	/// EXPRESS one, which is the same bug arriving by the other door and is how half of a real user
	/// report on 2026-10-13 was still true after the pin was gone.
	///
	/// Shipped v4.4.5 indexed https://releases.ubuntu.com/24.04/ with
	/// "ubuntu-24\.04(?:\.\d+)?-desktop-amd64\.iso". That index CONTAINS
	/// ubuntu-24.04.5.1-desktop-amd64.iso — measured over the real index — but "(?:\.\d+)?" admits ONE
	/// trailing group, so a four-group version cannot match it, and the app handed out 24.04.4 from a
	/// directory that already held .5.1. Nothing was pinned to .4; the pattern simply had no way to say it.
	///
	/// So the test is on the QUANTIFIER, not on any digits: a group that contains an escaped dot is a
	/// version-component group, and it must repeat without a ceiling — "*" or "+". A bare group ("exactly
	/// one") and "?" ("at most one") are both ceilings, and a ceiling is a version the catalog cannot reach.
	/// The C fields need no group at all: "ubuntu-[0-9.]+-desktop-amd64\.iso" is unbounded by construction,
	/// and passes this rule vacuously, which is the right answer.
	/// </summary>
	[Fact]
	public void AnIsoPatternCanExpressAnyPointRelease()
	{
		var catalog = SourceModel.Parsed
			.SelectMany(p => p.Root.DescendantNodes().OfType<FieldDeclarationSyntax>())
			.Where(f => f.Declaration.Variables.Any(v => v.Identifier.Text == "IsoCatalog"))
			.ToArray();
		Assert.True(catalog.Length == 1, $"expected one IsoCatalog field, found {catalog.Length}");

		string[] literals = catalog[0].DescendantNodes().OfType<LiteralExpressionSyntax>()
			.Where(l => l.Token.IsKind(SyntaxKind.StringLiteralToken))
			.Select(l => l.Token.ValueText).ToArray();

		int groupsSeen = 0;
		var bounded = new List<string>();
		foreach (string lit in literals)
			foreach (Match g in Regex.Matches(lit, @"\(\?:[^()]*\\\.[^()]*\)([*+?]|\{[^}]*\})?"))
			{
				groupsSeen++;
				string q = g.Groups[1].Value;
				if (q != "*" && q != "+")
					bounded.Add($"\"{Trim120(lit)}\"  caps its version at \"{g.Value}\""
						+ (q.Length == 0 ? " (no quantifier — exactly one group)" : $" (quantifier \"{q}\")"));
			}

		// A floor, so the rule notices when it has been blinded rather than reporting a clean sweep of
		// nothing: the Ubuntu directory pattern and both Mint directory patterns each carry one such group.
		Assert.True(groupsSeen >= 3,
			$"Only {groupsSeen} version-component group(s) found in IsoCatalog; there were three. Either the "
				+ "catalog shrank or this rule stopped recognising the shape it exists for — re-read it rather "
				+ "than leaving it passing over nothing.");

		Assert.True(bounded.Count == 0,
			"These catalog patterns put a ceiling on how many groups a version may have, so a point release "
				+ "with one more group is invisible even when it is sitting in the index the entry already "
				+ "reads. Shipped v4.4.5 served ubuntu-24.04.4 out of a directory that held 24.04.5.1 for "
				+ "exactly this reason. Repeat the group with \"*\":\n  " + string.Join("\n  ", bounded));
	}

	/// <summary>
	/// RULE — on the tools screen, a result is shown for the drive it was taken from, or not at all.
	///
	/// UpdateDriveToolOverview rewrites thirteen things for the newly selected drive — title, health,
	/// temperature, firmware, serial, interface, size, recommendation, SMART rows, trend text, trend box,
	/// card colour, partition map — and its own comments say why each one must not be left behind. Three
	/// result surfaces were left behind anyway.
	///
	/// The speed panel had ONE writer, UpdateSpeedVisuals, reachable only when a cached result exists, so
	/// after the first test the panel could never return to idle: selecting an untested drive left the
	/// previous drive's MB/s and its verdict standing under the new drive's name — directly below the
	/// title, serial, interface and size, which had all just been rewritten for the new drive. The
	/// dangerous direction is the flattering one: a fast NVMe's "Good for Windows To Go" reading, left
	/// over a cheap stick that cannot take it.
	///
	/// (The Speed summary CARD is not a second opinion here, as a first draft of this rule claimed: that
	/// whole Grid is Visibility="Collapsed" — "info now lives in the Overview tab" — so nobody sees it.
	/// UpdateDiskSummary keeps writing to it, which is deliberate and documented in the XAML.)
	///
	/// The idle texts were there the whole time — XAML defaults, translated into all 17 languages under
	/// their control names — just unreachable. So the panel gets an owner, ShowSpeedFor, and every exit
	/// from the overview goes through it.
	///
	/// The transcript box and status line are cleared on a change of drive, and the trap is in HOW: seven
	/// tools call RefreshDisksAsync immediately after writing their output, and that rebuild changes the
	/// selection. Clearing on "the selection changed" would erase the result the tool had just produced, so
	/// the clear is keyed on the drive the output was WRITTEN for. That half is pinned here too, because
	/// the obvious simplification is the bug.
	/// </summary>
	[Fact]
	public void AToolResultBelongsToTheDriveItCameFrom()
	{
		string[] panel = { "SpeedVisualText", "SpeedAdviceText", "SequentialSpeedBar", "RandomSpeedBar" };

		// --- the speed panel is written in two places, and one of them is the idle state ----------------
		var writers = SourceModel.Methods()
			.Where(m => m.Method.DescendantNodes().OfType<AssignmentExpressionSyntax>()
				.Any(a => panel.Any(c => a.Left.ToString().StartsWith(c + ".", StringComparison.Ordinal))))
			.Select(m => m.Name).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToArray();
		Assert.True(writers.SequenceEqual(new[] { "ShowSpeedFor", "UpdateSpeedVisuals" }),
			"The speed panel must be written only by its owner and by the renderer it delegates to, so that "
				+ "\"this drive has no result\" is a state the code can reach. Written by: "
				+ string.Join(", ", writers));

		var owner = SourceModel.Methods().Where(m => m.Name == "ShowSpeedFor").ToArray();
		Assert.True(owner.Length == 1, $"expected one ShowSpeedFor, found {owner.Length}");
		string ownerBody = owner[0].Method.ToString();
		foreach (string idle in new[] { "L(\"SpeedVisualText\")", "L(\"SpeedAdviceText\")" })
			Assert.True(ownerBody.Contains(idle, StringComparison.Ordinal),
				$"ShowSpeedFor must restore {idle}: the idle text is the translated XAML default, and without "
					+ "it the panel can never stop describing the previous drive.");

		// --- the overview never renders a speed result itself ------------------------------------------
		var overview = SourceModel.Methods().Where(m => m.Name == "UpdateDriveToolOverview").ToArray();
		Assert.True(overview.Length == 1, $"expected one UpdateDriveToolOverview, found {overview.Length}");
		var calls = overview[0].Method.DescendantNodes().OfType<InvocationExpressionSyntax>()
			.Select(i => i.Expression.ToString()).ToArray();
		Assert.True(!calls.Contains("UpdateSpeedVisuals"),
			"UpdateDriveToolOverview must go through ShowSpeedFor, never render a cached result directly: "
				+ "a direct call is reachable only when a result exists, which is exactly how the panel lost "
				+ "its idle state.");
		int through = calls.Count(c => c == "ShowSpeedFor");
		Assert.True(through >= 3,
			$"Only {through} ShowSpeedFor call(s) in UpdateDriveToolOverview; it has three exits that each "
				+ "settle what the panel shows (no drive, cached report, no report yet). An exit that skips "
				+ "the owner leaves the previous drive's reading on screen.");

		// --- the transcript is cleared by WHOSE it is, not by "something changed" ----------------------
		var clears = overview[0].Method.DescendantNodes().OfType<AssignmentExpressionSyntax>()
			.Where(a => a.Left.ToString() == "ToolOutputBox.Text").ToArray();
		Assert.True(clears.Length == 1,
			$"Expected exactly one place where the overview clears the transcript, found {clears.Length}.");
		// Tied to the GUARD, not to the method merely mentioning the field: a rule keyed on a name stays
		// green when the name survives and the condition behind it does not.
		var guard = clears[0].Ancestors().OfType<IfStatementSyntax>().FirstOrDefault();
		Assert.True(guard != null && guard.Condition.ToString()
				.Contains("_toolOutputDiskKey", StringComparison.Ordinal),
			"The transcript may only be cleared under a test on _toolOutputDiskKey — the drive the output was "
				+ "written FOR. Clearing because \"the selection changed\" erases the result the tool just "
				+ "produced, because seven tools call RefreshDisksAsync immediately after writing it. Guard "
				+ "found: " + (guard == null ? "(none)" : Trim120(guard.Condition.ToString())));

		// ...and the rebuild is recognised by the flag that means ONLY that. _syncingDisk looks like the
		// same thing and is not: DiagDiskBox_SelectionChanged raises it on every selection the person makes,
		// because mirroring onto DiskBox fires DiskBox_SelectionChanged synchronously. Measured on hardware:
		// with _syncingDisk here, changing drive stopped clearing the transcript at all. Both directions of
		// this are wrong in opposite ways, which is why both are pinned.
		string cond = guard!.Condition.ToString();
		Assert.True(cond.Contains("_rebuildingDiskList", StringComparison.Ordinal),
			"The guard must exempt a disk-list REBUILD, or a tool's own RefreshDisksAsync wipes the output it "
				+ "just wrote. Guard: " + Trim120(cond));
		Assert.True(!cond.Contains("_syncingDisk", StringComparison.Ordinal),
			"_syncingDisk is not the rebuild flag — it is raised for every selection made in the diagnostics "
				+ "combo as well, so it suppresses the clear always. Guard: " + Trim120(cond));

		var raised = SourceModel.Methods()
			.SelectMany(m => m.Method.DescendantNodes().OfType<AssignmentExpressionSyntax>())
			.Count(a => a.Left.ToString() == "_rebuildingDiskList" && a.Right.ToString() == "true");
		Assert.True(raised == 2,
			$"_rebuildingDiskList is raised {raised} time(s); the disk list is rebuilt in two places and both "
				+ "must be covered, or a refresh down one of them still erases the transcript.");

		var setter = SourceModel.Methods().Where(m => m.Name == "SetToolOutput").ToArray();
		Assert.True(setter.Length == 1, $"expected one SetToolOutput, found {setter.Length}");
		Assert.True(setter[0].Method.ToString().Contains("_toolOutputDiskKey =", StringComparison.Ordinal),
			"SetToolOutput must record which drive the transcript is about. Without it the clear can only be "
				+ "keyed on \"the selection changed\" — and seven tools refresh the disk list immediately "
				+ "after writing their output, so that would erase the result they had just produced.");
	}

}
