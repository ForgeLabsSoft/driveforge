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

/// <summary>The DestructiveActions rules of the invariant suite; same class as InvariantTests, split by subject only.</summary>
public partial class InvariantTests
{
	/// <summary>
	/// RULE 3 — destructive confirm dialogs must pass an explicit safe default button.
	///
	/// Without a 4th argument, MessageBox defaults to the FIRST button, so pressing Enter or Space on a
	/// "this will erase the drive" prompt erases the drive. The codebase already states this contract in a comment
	/// ("default to the SAFE button — Enter/Space must NOT erase the drive"); this makes it enforceable.
	///
	/// Scoped to methods that actually perform destructive work, because the general form has ~27 hits of which only
	/// a handful matter.
	/// </summary>
	[Fact]
	public void DestructiveConfirmDialogsDefaultToTheSafeButton()
	{
		// "Destructive" here means: pressing Enter writes to a disk, discards data, or kills work in progress.
		// The first version of this list missed TestBoot_Click and DownloadIsoAsync — both were then found by hand,
		// which is exactly what this rule exists to prevent. Add to it whenever a new flow touches user data.
		string[] destructiveMethods =
		{
			"WipeDrive_Click", "WipeFreeSpaceFlow", "ShredFiles_Click", "FormatDrive_Click",
			"CapacityTest_Click", "QuickPartitionFlow", "CreatePartitionFlow", "DeletePartitionFlow",
			"ResizePartitionFlow", "SetActiveFlow", "InitializeDiskFlow", "ConvertPartStyleFlow",
			"SsdSecureEraseFlow", "MovePartitionFlow", "MoveGptFlow",
			// Enter here takes the selected disk OFFLINE on the host and boots a guest OS that writes to it.
			"TestBoot_Click",
			// Enter here overwrites an existing, possibly multi-gigabyte, downloaded ISO.
			"DownloadIsoAsync",
			// Enter here aborts a running clone/wipe by killing the diskpart/dism process tree mid-write.
			"Window_Closing",
			// Enter here runs chkdsk /r /x, which force-dismounts the volume and can relocate data into found.000.
			"RunChkdskForSelectedDriveAsync",
			// The raw image write erases the whole target, and until the duplicator was built NONE of its confirms
			// was covered here - not even the one that names the disk it is about to wipe.
			"WriteIsoImageFlowAsync", "WriteIsoImageToManyFlowAsync", "RunImageWriteQueueAsync",
		};

		var violations = new List<string>();
		var scanned = new HashSet<string>();

		foreach (var (file, method, name) in SourceModel.Methods())
		{
			if (!destructiveMethods.Contains(name)) continue;
			scanned.Add(name);

			foreach (InvocationExpressionSyntax call in SourceModel.Calls(method, "Show"))
			{
				string args = call.ArgumentList.ToString();
				bool isChoice = args.Contains("MessageBoxButton.OKCancel") || args.Contains("MessageBoxButton.YesNo");
				if (!isChoice) continue;

				// A destructive method also contains harmless OFFERS ("Hyper-V isn't enabled, open Windows
				// Features?", "Downloaded — show it in the folder?") whose Yes only opens a window. Those must not
				// be flagged, or the rule becomes noise and gets ignored.
				//
				// The two shapes are reliably distinguishable in this codebase: a CONFIRM GATE is written in the
				// bail-out form `if (Show(...) != MessageBoxResult.OK) return;` (or is assigned to a variable and
				// tested later), while an optional offer is the positive form `if (Show(...) == ...Yes) { ... }`.
				// So: skip anything compared with `==`.
				bool isOptionalOffer = call.Ancestors().OfType<BinaryExpressionSyntax>()
					.Any(b => b.IsKind(SyntaxKind.EqualsExpression) && b.Left.DescendantNodesAndSelf().Contains(call));
				if (isOptionalOffer) continue;

				// The default-button argument is the safety-relevant one: passing `MessageBoxResult.Cancel`/`.No`
				// is what stops Enter/Space from triggering the destructive branch.
				bool hasSafeDefault = args.Contains("MessageBoxResult.Cancel") || args.Contains("MessageBoxResult.No");
				if (!hasSafeDefault)
					violations.Add($"{SourceModel.Where(file, call)}  {name}: destructive confirm without an explicit safe default button");
			}
		}

		// A name in the list that no method carries any more is a guard that scans nothing: rename the flow and the rule
		// would keep passing while checking nobody. Make the list say so instead.
		foreach (string listed in destructiveMethods)
			if (!scanned.Contains(listed))
				violations.Add($"{listed}: listed as destructive but no such method exists - it was renamed or removed; update the list so the rule still covers the flow");

		Assert.True(violations.Count == 0,
			"Destructive confirm dialogs where Enter triggers the destructive action:\n  " + string.Join("\n  ", violations));
	}

	/// <summary>
	/// RULE 7 — the "Remaining" estimate is suppressible, and the one path that outlives its operation suppresses it.
	///
	/// SurfaceTest_Click snapshots the stats line and restores it after SetBusy(false) blanks the row, so whatever
	/// "Remaining" says at that moment stays on screen indefinitely. A scan stopped part-way has an honest partial
	/// percentage and a real read speed behind it, so the ETA branch fires and a dead operation ends up advertising a
	/// countdown that never counts down. Both halves are checked: the guard existing in UpdateProgressStats, and
	/// SurfaceTest_Click actually using it.
	/// </summary>
	[Fact]
	public void TheStoppedSurfaceScanDoesNotLeaveALiveCountdown()
	{
		const string Flag = "_progressNoEta";

		var stats = SourceModel.Methods().Single(m => m.Name == "UpdateProgressStats");
		bool guarded = stats.Method.DescendantNodes().OfType<IfStatementSyntax>()
			.Any(i => i.Condition is PrefixUnaryExpressionSyntax neg
				&& neg.IsKind(SyntaxKind.LogicalNotExpression)
				&& neg.Operand is IdentifierNameSyntax id && id.Identifier.Text == Flag);
		Assert.True(guarded,
			$"UpdateProgressStats no longer guards its Remaining computation with !{Flag} — a stopped operation can " +
			"again leave a frozen countdown on screen.");

		var surface = SourceModel.Methods().Single(m => m.Name == "SurfaceTest_Click");
		Assert.True(SourceModel.AssignmentsTo(surface.Method, Flag).Any(SourceModel.AssignsTrue),
			$"SurfaceTest_Click no longer raises {Flag} before the UpdateProgressStats call whose output it snapshots.");
		Assert.True(SourceModel.AssignmentsTo(surface.Method, Flag).Any(SourceModel.AssignsFalse),
			$"SurfaceTest_Click raises {Flag} but never lowers it.");
	}

	/// <summary>
	/// RULE - a Stop is not a failure, on every surface that reports how an operation ended.
	///
	/// Measured on hardware: Stop pressed 75 seconds into a real Windows-To-Go write. Three of the four
	/// surfaces told the truth - the confirmation ("Stop the current operation? The USB may be unfinished
	/// and need to be formatted again."), the dialog after it ("Stopped before the copy finished, so what
	/// is on the target is incomplete."), and the status line ("Stopped."). The fourth, the verdict line
	/// under the progress bar, read `Elapsed: 00:01:36 | Failed` - and it is the only one of the four that
	/// STAYS on screen once the dialog is dismissed. It also survives a Refresh, which this file already
	/// made sure of for the opposite reason.
	///
	/// Both sites that write it carry a comment saying a user Stop is the most common way to reach them
	/// ("the most common way to reach cloneFailed IS the user's Stop"), and then print the word "Failed".
	/// The knowledge was already written down next to the line that contradicted it. ProgStopped now
	/// exists in all seventeen tables, composed from each language's own ProgFailed prefix and its own
	/// SxStopped word - no invented translations.
	///
	/// The same bool was answering two questions in NotifyOperationDone: which sound to play, and whether
	/// a task finished well enough to ask the person for support. So a Stop in the two write flows played
	/// the Windows ERROR sound (SoundOnFinishCheck is ticked out of the factory), while five flows that
	/// passed !stopRequested played the SUCCESS chime for a cancelled task and then asked for a donation.
	/// Both wrong, in opposite directions, from one missing third state - now read in one place, so all
	/// thirty call sites are honest at once.
	///
	/// SaveLogToDesktop already learned this (it refuses to drop an 850 KB file on the Desktop for a Stop
	/// nobody asked a log for) and is checked here so the three halves of one claim stay together.
	/// </summary>
	[Fact]
	public void AStopIsNotAFailure()
	{
		string src = Mw.MainWindowSource;
		var problems = new List<string>();

		// --- the verdict line -----------------------------------------------------------------------
		// Every write of the failure verdict must choose its word from stopRequested. Matched on the
		// statement, not the file, so a second site added later without the choice is caught.
		int verdicts = 0;
		foreach (Match m in Regex.Matches(src, @"ProgressStatsText\.Text = string\.Format\(L\(([^)]*)\)"))
		{
			string chosen = m.Groups[1].Value;
			if (!chosen.Contains("ProgFailed", StringComparison.Ordinal)) continue;
			verdicts++;
			if (chosen.Contains("stopRequested", StringComparison.Ordinal)
				&& chosen.Contains("ProgStopped", StringComparison.Ordinal)) continue;
			problems.Add($"`{Trim120(m.Value)}` at offset {m.Index}: this prints \"Failed\" for a Stop the "
				+ "person pressed on purpose, and it is the one surface that stays on screen after the dialog "
				+ "is dismissed. Choose the word from stopRequested, as the status line next to it does.");
		}
		Assert.True(verdicts >= 2,
			$"Only {verdicts} verdict-line write(s); there were two (the clone and the image install). "
			+ "Re-read this rule rather than leaving it passing over a scope that has moved.");

		// --- the sound and the request for support --------------------------------------------------
		var notify = SourceModel.Methods().Where(m => m.Name == "NotifyOperationDone").ToArray();
		Assert.True(notify.Length == 1, $"expected one NotifyOperationDone, found {notify.Length}");
		string body = notify[0].Method.ToString();
		Assert.True(Regex.IsMatch(body, @"bool\s+stopped\s*=\s*stopRequested"),
			"NotifyOperationDone no longer reads stopRequested. Its bool answers two questions - which "
			+ "sound, and whether to ask for support - and a Stop is neither ending, so without this the "
			+ "error sound plays for a button the person pressed on purpose.");
		// The guard can sit on the statement itself or on the `if` just above it, and the comment that
		// explains why the support prompt exists names it too - so: the first line that is not a comment,
		// read together with the one before it.
		string[] bodyLines = body.Split('\n');
		foreach (var (what, needle) in new[] { ("the sound", ".Play()"), ("the support prompt", "MaybeOfferDonation(") })
		{
			int at = -1;
			for (int i = 0; i < bodyLines.Length; i++)
			{
				if (bodyLines[i].TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
				if (!bodyLines[i].Contains(needle, StringComparison.Ordinal)) continue;
				at = i;
				break;
			}
			Assert.True(at >= 0, $"NotifyOperationDone no longer contains {needle} outside a comment.");
			string pair = (at > 0 ? bodyLines[at - 1] : "") + " " + bodyLines[at];
			if (!pair.Contains("!stopped", StringComparison.Ordinal))
				problems.Add($"{what} is not held back on a Stop: {Trim120(bodyLines[at].Trim())}");
		}

		// --- and the log file nobody asked for ------------------------------------------------------
		var saver = SourceModel.Methods().Where(m => m.Name == "SaveLogToDesktop").ToArray();
		Assert.True(saver.Length == 1, $"expected one SaveLogToDesktop, found {saver.Length}");
		Assert.True(Regex.IsMatch(saver[0].Method.ToString(), @"!userAsked\s*&&\s*stopRequested"),
			"SaveLogToDesktop lost its Stop guard. Nine of its ten callers are catch blocks, which a Stop "
			+ "reaches by design, so without the guard every Stop drops a log file on the Desktop with "
			+ "nothing on screen to explain it.");

		// --- the word exists to choose ---------------------------------------------------------------
		var en = ((Dictionary<string, Dictionary<string, string>>)Mw.Field("Strings"))["en"];
		Assert.True(en.ContainsKey("ProgStopped") && en["ProgStopped"].Contains("{0}", StringComparison.Ordinal),
			"ProgStopped is gone from the English table, so there is no honest word for the verdict line to "
			+ "use. LocalizationTests covers the other sixteen.");

		Assert.True(problems.Count == 0,
			"Something tells the person their own Stop was a failure:\n  " + string.Join("\n  ", problems));
	}

	/// <summary>
	/// The wipe is confirmed AFTER the method is chosen, never before.
	///
	/// The other way round, the confirmation promises something the next step can take back. It read
	/// "Every sector will be OVERWRITTEN. Data will NOT be recoverable. This cannot be undone." - and
	/// the user was then offered the method, whose first entry is "Quick - clear partition table only
	/// (fast, recoverable)", which does neither of those things. One of the six choices made the
	/// sentence they had just agreed to false.
	///
	/// The ending had already been fixed to say which of the two actually happened, and the comment
	/// there spells the problem out - but the promise itself was left in place, and the promise is the
	/// half the person is asked to agree to. Choosing first also means cancelling at the method list
	/// costs nothing, instead of coming after a full-screen warning about unrecoverable data.
	/// </summary>
	[Fact]
	public void TheWipeIsConfirmedAfterTheMethodIsChosen()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "WipeDrive_Click").ToArray();
		Assert.True(found.Length == 1, $"Expected one WipeDrive_Click, found {found.Length}.");
		// Code only: the prose above the flow quotes both strings, in the order that was wrong.
		string code = string.Join("\n", found[0].Method.ToString().Split('\n')
			.Where(l => !l.TrimStart().StartsWith("//")));

		int method = code.IndexOf("AmWipeMethodTitle", StringComparison.Ordinal);
		int confirm = code.IndexOf("MbWipeConfirm", StringComparison.Ordinal);
		Assert.True(method >= 0 && confirm >= 0,
			"The wipe flow no longer shows a method list or no longer confirms - one of the two is gone, and "
			+ "this rule is about the order between them.");

		Assert.True(method < confirm,
			"The drive is confirmed BEFORE the method is chosen, so the confirmation is promising something "
			+ "the next step can take back: Quick clears the partition table and overwrites nothing, after the "
			+ "person has agreed that every sector will be overwritten and nothing will be recoverable.");

		Assert.True(code.Contains("MbWipeConfirmQuick", StringComparison.Ordinal),
			"Quick and the overwrite methods share one confirmation again. They cannot: one of them writes "
			+ "over every sector and the other writes nothing at all, and the drive's owner is agreeing to "
			+ "whichever sentence is on screen.");
	}

	/// <summary>
	/// Secure delete must not claim a secure deletion it did not perform.
	///
	/// On an SSD, or on a compressed / sparse / encrypted file, an overwrite lands on NEW clusters and
	/// leaves the original data where it was - so the flow correctly decides not to overwrite, and the
	/// dialog beforehand says so. The line left on screen afterwards still read "File securely
	/// deleted." The warning is read while deciding; the ending is what is remembered.
	/// </summary>
	[Fact]
	public void SecureDeleteOnlyClaimsWhatItDid()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "CleanSecureDelete_Click").ToArray();
		Assert.True(found.Length == 1, $"Expected one CleanSecureDelete_Click, found {found.Length}.");
		string code = string.Join("\n", found[0].Method.ToString().Split('\n')
			.Where(l => !l.TrimStart().StartsWith("//")));

		Assert.True(Regex.IsMatch(code, @"L\(\s*overwrite\s*\?"),
			"The ending does not depend on whether anything was actually overwritten, so a plain delete on "
			+ "an SSD is announced as a secure erase - the exact claim the dialog above declined to make.");
	}

	/// <summary>
	/// A flow that reports its own ending while polling Stop must have something to say about a stop.
	///
	/// Three flows were found reporting a stopped run as a finished one - the clean, the recovery into
	/// a folder and the recovery into a zip - while the wipe, the free-space wipe, the shredder, the
	/// imager and the deep scan all handled it. The convention existed; these had simply missed it.
	///
	/// The list below is the honest part. The rule was dry-run over the whole app before being written,
	/// and eight further flows matched the shape. All eight have since been READ, one at a time: six of
	/// them cannot reach their ending after a Stop at all - the stop throws, or is caught, or the result
	/// is verified on the disk afterwards and fails - and the other two could, and now say so. Each name
	/// that stays carries the reason it stays. A name with no reason is a rule looking away.
	///
	/// Nothing NEW may join the list. Adding a name means doing the reading first.
	/// </summary>
	[Fact]
	public void AStoppedRunDoesNotAnnounceItselfAsFinished()
	{
		// Read 2026-10-11. Each of these reports an ending and polls Stop, and in each the ending is
		// unreachable once a Stop has happened:
		HashSet<string> stopCannotReachTheEnding = new HashSet<string>(StringComparer.Ordinal)
		{
			"RunSpeedTestAsync",                      // MeasureDiskSpeed throws OperationCanceledException
			"RunImageWriteFlowAsync",                 // (was StartButton_Click) a stop lands in the "aborted before any write" branch
			"BackupThisPcToImageAsync",               // the capture is verified, and `ok` needs the file on disk
			"FullRootReportAndFinishAsync",           // (the ending of the full-root clone) FullRootCopyWindowsAsync throws on stop; `ok` also requires !rawIncomplete
			"ExportBootableVhdxCoreAsync",            // throws on stop before the ending
			"MultiBootFlowAsync",                     // a stop kills Ventoy, then the disk is checked and throws
		};

		List<string> fresh = new List<string>();
		foreach (var m in SourceModel.Methods())
		{
			string code = string.Join("\n", m.Method.ToString().Split('\n')
				.Where(l => !l.TrimStart().StartsWith("//")));
			if (!code.Contains("stopRequested", StringComparison.Ordinal)) continue;
			if (!Regex.IsMatch(code, @"L\(""\w*(?:Done|Finished|Complete)\w*""\)")) continue;        // does not report its own ending
			if (Regex.IsMatch(code, @"L\(""\w*Stop\w*""\)")) continue;         // has something to say about a stop
			if (stopCannotReachTheEnding.Contains(m.Name)) continue;
			fresh.Add(m.Name);
		}

		Assert.True(fresh.Count == 0,
			"These flows announce an ending while polling Stop, and have no wording for a stopped run, so a "
			+ "run the person cut short reads as one that finished:\n  " + string.Join("\n  ", fresh.Distinct()));
	}

	/// <summary>
	/// A drive that refuses data short of the free space it reported is not "genuine".
	///
	/// A counterfeit that claims 3.8 TB and really holds 247 GB fails the write at about 247 GB. The test used to
	/// catch that IOException, call it "the real boundary" and verify what it had written - which was fine, so
	/// it returned fake=false. A reported run said "GENUINE" for exactly such a drive.
	/// </summary>
	[Fact]
	public void ADriveThatStopsTakingDataEarlyIsNotCalledGenuine()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "RunCapacityTestCore").ToArray();
		Assert.True(found.Length == 1, $"Expected one RunCapacityTestCore, found {found.Length}.");
		string code = string.Join("\n", found[0].Method.ToString().Split('\n')
			.Where(l => !l.TrimStart().StartsWith("//")));

		Assert.False(Regex.IsMatch(code, @"return\s*\(\s*written\s*,\s*verified\s*,\s*false\s*\)"),
			"The test ends with a fixed fake=false after a clean read-back, so a write that stopped short of the "
			+ "reported free space passes as a real boundary.");
		Assert.True(code.Contains("catch (IOException)", StringComparison.Ordinal) && code.Contains("writeFailed", StringComparison.Ordinal),
			"The early write failure is no longer recorded, so it cannot reach the verdict.");
	}

	/// <summary>
	/// A run the person stopped is never called a failure on the status line.
	///
	/// The DIALOG has been right for a while: ShowError types a StoppedException as information and prints its
	/// own sentence. The status line is written literally at each site, and it is what stays on screen after
	/// the dialog is dismissed — so a Stop read "Clone failed." / "Backup failed." / "Failed." in three of the
	/// four places that write one, under a dialog that had just said "Stopped at your request."
	///
	/// Measured 2026-10-12, behind one button: of the seven write paths StartButton_Click dispatches, four had
	/// nothing to say about a Stop at all. A Stop reaches every one of them the same way — StopButton_Click
	/// kills the child, the child exits non-zero, RunProcessAsync turns that into an exception carrying its
	/// exit code — so "wimlib-imagex.exe exited with code -1" was the whole of the answer, with no word about
	/// the target, which each of those paths cleans and formats BEFORE it writes. The clone and the .vhdx
	/// restore threw StoppedException themselves; the .wim restore, the .ffu restore and the Windows-USB build
	/// did not. The same key press, the same screen, two different answers depending on the file picked.
	///
	/// Scope is derived from the assignment itself, so a new flow is in it the moment it writes one. The one
	/// site that legitimately has no stop to report is the disk rescan, and it says so in its own guard:
	/// _refreshOwnsBusy is the app's existing name for "busy, but not an operation the user started" —
	/// ShowError consults the same field for the same reason, two methods away.
	/// </summary>
	[Fact]
	public void AStoppedRunIsNotCalledAFailureOnTheStatusLine()
	{
		var sites = new List<(string Where, string Line, bool AsksAboutStop)>();
		foreach (var (file, root) in SourceModel.Parsed)
			foreach (AssignmentExpressionSyntax a in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
			{
				if (a.Left is not MemberAccessExpressionSyntax target
						|| target.Name.Identifier.Text != "Text"
						|| (target.Expression as IdentifierNameSyntax)?.Identifier.Text != "StatusText") continue;
				string rhs = a.Right.ToString();
				// Only a key that NAMES a failure. A status line that reports progress, or a stage, has no
				// stop to distinguish; the defect is specifically calling a cancellation a failure.
				if (!Regex.IsMatch(rhs, @"L\(.*(?:Fail|Err)")) continue;
				// A rescan is not an operation the person started, so it has no Stop of its own. The guard it is
				// already written under says exactly that, and nothing else in the app reads that field. Read
				// from the enclosing `if` CONDITIONS, not from the assignment's own statement - the assignment
				// is its own statement and the guard sits on the `if` above it.
				if (a.Ancestors().OfType<IfStatementSyntax>()
						.Any(i => i.Condition.ToString().Contains("_refreshOwnsBusy", StringComparison.Ordinal)))
					continue;
				sites.Add((SourceModel.Where(file, a), a.ToString(),
					rhs.Contains("stopRequested", StringComparison.Ordinal)));
			}

		// The premise: if nothing writes a failure into the status line any more, this rule guards nothing.
		Assert.True(sites.Count >= 3,
			$"Only {sites.Count} place(s) write a failure into the status line; there were three. Re-read this "
				+ "rule rather than leaving it passing over a scope that has moved.");

		string[] silent = sites.Where(s => !s.AsksAboutStop).Select(s => $"{s.Where}  {s.Line}").ToArray();
		Assert.True(silent.Length == 0,
			"These write a failure into the status line without asking whether the person pressed Stop, so a "
				+ "run they cut short short reads as one that broke. Ask in the assignment: "
				+ "L(stopRequested ? \"SxStopped\" : \"Sx...Failed\").\n  " + string.Join("\n  ", silent));
	}

	/// <summary>
	/// A Stop does not leave a file on the person's Desktop.
	///
	/// SaveLogToDesktop writes the session log there — the thing the issue template calls the most useful
	/// attachment — and nine of its ten callers are catch blocks. A Stop reaches a catch by design: killing
	/// the child process throws. So every Stop dropped an ~850 KB DriveForge-log-… file on the Desktop with
	/// nothing on screen to explain it. Found by looking for residues after a hardware run, not by reading
	/// the code: three stopped backups, three files.
	///
	/// ShowError already makes exactly this distinction one method away, suppressing the bug-report offer
	/// when stopRequested, on the grounds that asking for a bug report about a deliberate cancellation is
	/// noise — and the log is the attachment that offer would have asked for. So the test belongs in the one
	/// place that writes, not at ten call sites, and the one caller that is a REQUEST rather than a reaction
	/// says so at the call.
	///
	/// This rule pins both halves: the writer asks, and exactly one caller overrides it. Without the second
	/// half, the obvious "fix" to a Stop that left no log would be to pass userAsked at whichever call site
	/// was being looked at.
	/// </summary>
	[Fact]
	public void AStopLeavesNoFileOnTheDesktop()
	{
		var writer = SourceModel.Methods().Where(m => m.Name == "SaveLogToDesktop").ToArray();
		Assert.True(writer.Length == 1, $"expected one SaveLogToDesktop, found {writer.Length}");
		string body = writer[0].Method.ToString();
		Assert.True(body.Contains("stopRequested", StringComparison.Ordinal),
			"SaveLogToDesktop writes a file to the person's Desktop and does not ask whether they pressed "
				+ "Stop. Nine of its ten callers are catch blocks, and a Stop reaches a catch by design, so a "
				+ "cancellation leaves an unexplained ~850 KB file behind.");
		Assert.True(Regex.IsMatch(body, @"userAsked\s*&&|!\s*userAsked"),
			"The Stop test must let the one deliberate caller through — the 'save the log' menu item, which "
				+ "is a request and not a reaction, and which someone reaches for precisely after a Stop.");

		var overrides = new List<string>();
		foreach (var (file, root) in SourceModel.Parsed)
			foreach (InvocationExpressionSyntax inv in SourceModel.Calls(root, "SaveLogToDesktop"))
				if (inv.ArgumentList.Arguments.Count > 0)
					overrides.Add($"{SourceModel.Where(file, inv)}  {Trim120(inv.ToString())}");

		Assert.True(overrides.Count == 1,
			$"Exactly one caller may override the Stop test — SaveLog_Click, the menu item. Found "
				+ $"{overrides.Count}:\n  " + string.Join("\n  ", overrides));
		Assert.True(overrides[0].Contains("userAsked", StringComparison.Ordinal),
			"The override must be written by name (userAsked: true), so the call says what it is claiming: "
				+ overrides[0]);
	}

	/// <summary>
	/// RULE — a run does not change its own parameters halfway through.
	///
	/// SetBusy disables four buttons. It does not disable the Options panel or the task list, so every checkbox
	/// stays live for the whole run — and a clone runs for an hour. RunExperimentalFullRootUsbCloneAsync is the
	/// one flow that answers this: it snapshots every option it depends on before any work starts, with seven
	/// lines of comment saying why ("a clone that began as portable USB could finish applying internal-disk
	/// registry settings"). One line still went back to the live control afterwards, and it was the engine
	/// choice — the comment's own example of the most consequential read of the lot — 115 lines and a VSS
	/// snapshot later, after the antivirus prompt had already been answered for the other engine. And one more
	/// escaped by being one method down: EnableBitLockerAsync asked the screen itself, at 96%.
	///
	/// WIDENED 2026-10-13 to CreateWindowsToGoFromImageAsync, which had six live reads and was the worse of
	/// the two: measured against the source order, CompactImageCheck was read AFTER diskpart had already
	/// partitioned the disk, and both driver boxes and both BitLocker boxes AFTER dism had finished applying
	/// the image. Ticking "Add all drivers" while watching the progress bar injected drivers the confirmation
	/// never promised; unticking BitLocker dropped encryption it did.
	///
	/// WIDENED again 2026-10-14 to WriteIsoImageToManyFlowAsync, which was not reading its options late -
	/// it was reading them TWICE: once to build the option list its confirmation shows, once again as
	/// arguments to RunImageWriteQueueAsync, with a duplicator window and a per-target identity re-check in
	/// between. One read now serves both.
	///
	/// SCOPE, measured and not tallied, so this is not mistaken for a guarantee about the app: two write
	/// flows have no snapshot block, and the measurement says they need none - every option read in them
	/// happens before the work starts, which is the only thing a block is for. What this rule checks for
	/// them is therefore the POSITION of each read, at the end of this test.
	///
	/// What that replaced, and why it mattered: a plain `\bIsChecked\b` count over each method's text
	/// (5 / 3 / 4). A count says nothing about position, and it misread all three flows it named.
	/// StartButton_Click's "five, the latest 211 lines in" is four reads in the interactive phase before
	/// anything is written, plus EjectWhenDoneCheck read after the run has already finished - and ejecting
	/// is not one of the promises ConfirmOperationSummary lists, so the current intent is the right one to
	/// read there. WriteIsoImageFlowAsync passes both of its boxes INTO the queue call as arguments, which
	/// is a snapshot taken at the call instead of at the top. Obeying the count would have produced three
	/// snapshot blocks nobody needed, and silenced the rule while the measurement stayed wrong.
	/// </summary>
	[Fact]
	public void ARunDoesNotChangeItsOwnParametersHalfwayThrough()
	{

		// Each covered flow with the floor its own block must clear. The floor is what stops the rule being
		// blinded: every snapshot line is written with `?.`, so disarming the null-conditional arm below drops
		// the count to zero and fails here rather than passing over nothing.
		var covered = new Dictionary<string, int>(StringComparer.Ordinal)
		{
			["RunExperimentalFullRootUsbCloneAsync"] = 8,
			["CreateWindowsToGoFromImageAsync"] = 6,
			["WriteIsoImageToManyFlowAsync"] = 2,
		};
		foreach (var (flowName, floor) in covered.Select(c => (c.Key, c.Value)))
		{
		var clone = SourceModel.Methods().Where(m => m.Name == flowName).ToArray();
		Assert.True(clone.Length == 1, $"expected one {flowName}, found {clone.Length}");

		var live = new List<string>();
		int snapshotted = 0;
		foreach (SyntaxNode n in clone[0].Method.DescendantNodes())
		{
			if (!IsOptionRead(n, out string box)) continue;

			// The snapshot: the initializer of a local called opt-something. Anything else is a read of the
			// screen while the operation the person approved is already running.
			VariableDeclaratorSyntax? v = n.Ancestors().OfType<VariableDeclaratorSyntax>().FirstOrDefault();
			if (v != null && v.Identifier.Text.StartsWith("opt", StringComparison.Ordinal)) { snapshotted++; continue; }
			// The full-root clone keeps its snapshot in FullRootCloneState: `st.OptX = ...` is the same snapshot line.
			if (n.Ancestors().OfType<AssignmentExpressionSyntax>().FirstOrDefault()?.Left is MemberAccessExpressionSyntax snapTarget
				&& snapTarget.Name.Identifier.Text.StartsWith("Opt", StringComparison.Ordinal)) { snapshotted++; continue; }
			live.Add($"{box}.IsChecked — {Trim120(n.Parent?.ToString() ?? n.ToString())}");
		}
		// This floor is what stops the rule being blinded: every line of the snapshot block is written with
		// `?.`, so disarming the null-conditional arm above drops this count to zero and fails here. Measured
		// — that mutation goes red on this line, which is the property last session's version of this check
		// did not have, where a blind arm simply passed.
		Assert.True(snapshotted >= floor,
			$"Only {snapshotted} option(s) snapshotted in {flowName}; there were {floor}. Re-read this rule "
				+ "rather than leaving it passing over a scope that has moved.");
		Assert.True(live.Count == 0,
			$"{flowName} reads these off the screen after its snapshot block, so the operation can change the "
				+ "parameters the person approved while it runs. Snapshot it at the top with the others:\n  "
				+ string.Join("\n  ", live));
		}

		// The steps the full-root clone was split into read the snapshot out of FullRootCloneState, never the screen.
		foreach (var step in SourceModel.Methods().Where(m => m.Name.StartsWith("FullRoot", StringComparison.Ordinal)))
		{
			Assert.True(!step.Method.DescendantNodes().Any(n => IsOptionRead(n, out _)),
				$"{step.Name} is a step of the full-root clone and must use the options snapshotted in FullRootCloneState, not read a checkbox.");
		}

		// ...and nothing it calls asks the screen on its behalf. EnableBitLockerAsync is the one that did: it
		// runs at 96% of the clone and read the "let me remove the drive early" box itself, which is how an
		// option escapes a snapshot block without appearing in the method that has one.
		var blk = SourceModel.Methods().Where(m => m.Name == "EnableBitLockerAsync").ToArray();
		Assert.True(blk.Length == 1, $"expected one EnableBitLockerAsync, found {blk.Length}");
		Assert.True(!blk[0].Method.ToString().Contains("IsChecked", StringComparison.Ordinal),
			"EnableBitLockerAsync runs at the very end of a clone and must take its options as arguments; "
				+ "reading a checkbox here puts an hour between the person's choice and its use.");

		// The scope, measured. Two write flows have no snapshot block and need none: every option read in
		// them happens before the work starts. So what is checked here is each read's POSITION, with a floor
		// on how many were found - the floor is what fails if OptionRead above is ever blinded.

		// WriteIsoImageFlowAsync hands its writing to RunImageWriteQueueAsync, so a read is in time if it is
		// lexically before that call OR is one of its arguments - an argument is evaluated before the callee
		// runs, which is exactly what a snapshot is.
		var queue = SourceModel.Methods().Where(m => m.Name == "WriteIsoImageFlowAsync").ToArray();
		Assert.True(queue.Length == 1, $"expected one WriteIsoImageFlowAsync, found {queue.Length}");
		var queueCall = queue[0].Method.DescendantNodes().OfType<InvocationExpressionSyntax>()
			.Where(i => i.Expression.ToString().EndsWith("RunImageWriteQueueAsync", StringComparison.Ordinal)).ToArray();
		Assert.True(queueCall.Length == 1,
			$"WriteIsoImageFlowAsync should hand its writing to exactly one RunImageWriteQueueAsync call; "
				+ $"found {queueCall.Length}.");
		var afterWorkStarts = new List<string>();
		int beforeWorkStarts = 0;
		foreach (SyntaxNode n in queue[0].Method.DescendantNodes())
		{
			if (!IsOptionRead(n, out string box)) continue;
			if (n.SpanStart < queueCall[0].SpanStart || queueCall[0].Span.Contains(n.Span))
			{ beforeWorkStarts++; continue; }
			afterWorkStarts.Add($"{box}.IsChecked - {Trim120(n.Parent?.ToString() ?? n.ToString())}");
		}
		Assert.True(beforeWorkStarts >= 3,
			$"Only {beforeWorkStarts} option read(s) reach the queue call in WriteIsoImageFlowAsync; there were "
				+ "three. Re-read this rule rather than leaving it passing over a scope that has moved.");
		Assert.True(afterWorkStarts.Count == 0,
			"WriteIsoImageFlowAsync reads these after RunImageWriteQueueAsync has begun writing, so the run can "
				+ "change the parameters the person approved while it runs:\n  "
				+ string.Join("\n  ", afterWorkStarts));

		// StartButton_Click reads everything in the pre-write phase, which ends at the last confirmation -
		// except EjectWhenDoneCheck, read when the run is already over. That one name is the WHOLE exception,
		// so a second read creeping into the success tail fails here.
		// The Start button's work lives in two flows now. The clone flow's pre-write phase ends where the clone is
		// called; the image flow's ends at its one confirmation.
		var afterTheRun = new List<string>();
		int inPreWrite = 0;
		foreach (string flowName in new[] { "RunFullRootCloneFlowAsync", "RunImageWriteFlowAsync" })
		{
			var starter = SourceModel.Methods().Where(m => m.Name == flowName).ToArray();
			Assert.True(starter.Length == 1, $"expected one {flowName}, found {starter.Length}");
			var confirms = starter[0].Method.DescendantNodes().OfType<InvocationExpressionSyntax>()
				.Where(i => i.Expression.ToString().EndsWith("ConfirmOperationSummary", StringComparison.Ordinal)).ToArray();
			Assert.True(confirms.Length == 1, $"{flowName} confirms once; found {confirms.Length}.");
			int preWriteEnds = flowName == "RunFullRootCloneFlowAsync"
				? starter[0].Method.DescendantNodes().OfType<InvocationExpressionSyntax>()
					.Single(i => i.Expression.ToString() == "RunExperimentalFullRootUsbCloneAsync").SpanStart
				: confirms[0].Span.End;
			foreach (SyntaxNode n in starter[0].Method.DescendantNodes())
			{
				if (!IsOptionRead(n, out string box)) continue;
				if (n.SpanStart < preWriteEnds) { inPreWrite++; continue; }
				afterTheRun.Add(box);
			}
		}
		Assert.True(inPreWrite >= 4,
			$"Only {inPreWrite} option read(s) in StartButton_Click's pre-write phase; there were four. "
				+ "Re-read this rule rather than leaving it passing over a scope that has moved.");
		Assert.True(afterTheRun.SequenceEqual(new[] { "EjectWhenDoneCheck" }),
			"StartButton_Click reads these after the run has finished. EjectWhenDoneCheck is allowed there: "
				+ "ejecting is a post-run action the confirmation never promises, so the current intent is the "
				+ "right one to read. Anything else belongs before the confirmation:\n  "
				+ string.Join("\n  ", afterTheRun));
	}

	/// <summary>
	/// RULE - a fault that arrives while the app is closing is not dressed up as a lost operation.
	///
	/// ReportCrash opens with "DriveForge hit an unexpected error and had to stop the current operation." and
	/// invites a bug report. A user met that sentence after simply closing the app: the clean-traces sweep had
	/// emptied the single-file extraction folder the process was running from, so a mixed-mode module's CRT
	/// teardown threw during AppDomain unload. Nothing had been stopped - the operation was finished and the
	/// window was already gone - and there was nothing the person could do, so the dialog bought a support
	/// email and no information. It is also the one moment a modal can hang the exit, with the UI pump gone.
	///
	/// Measured by POSITION, not by presence: a guard written AFTER the dialog guards nothing, and a count of
	/// occurrences would pass just the same. The log is deliberately NOT gated - every fault is still recorded.
	/// </summary>
	[Fact]
	public void ACrashReportedWhileClosingIsNotDressedUpAsALostOperation()
	{
		var hit = SourceModel.Methods().Where(m => m.Name == "ReportCrash").ToArray();
		Assert.True(hit.Length == 1, $"Expected one ReportCrash, found {hit.Length}.");
		string code = hit[0].Method.ToString();

		int gate = code.IndexOf("_shuttingDown", StringComparison.Ordinal);
		int dialog = code.IndexOf("MessageBox.Show", StringComparison.Ordinal);
		int log = code.IndexOf("AppendAllText", StringComparison.Ordinal);
		Assert.True(dialog >= 0, "ReportCrash no longer shows a dialog at all. Re-read this rule rather than "
			+ "leaving it passing over a scope that has moved.");
		Assert.True(log >= 0, "ReportCrash no longer writes the crash log. Re-read this rule: the log is the "
			+ "half that must always happen.");
		Assert.True(gate >= 0,
			"ReportCrash does not check whether the app is already closing, so a fault from the runtime's own "
				+ "teardown is reported as an interrupted operation.");
		Assert.True(gate < dialog,
			"The closing check sits AFTER the dialog in ReportCrash, so it prevents nothing.");
		Assert.True(log < gate,
			"The crash log is written after the closing check, so a teardown fault would not be recorded at "
				+ "all. The log must happen for every fault; only the dialog is conditional.");
	}

	/// <summary>
	/// RULE - both secure-delete paths keep the same three guards.
	///
	/// There are two shredders: one for a folder (ShredOne, per file) and one for a single file
	/// (SecureDeleteFile). They make the SAME promise to the person - "this file's bytes are gone" - and the
	/// folder one had worked out three ways that promise goes wrong, while the single-file one had none of them:
	///
	///   - a LINK: overwriting through it writes the zeroes onto its target, which may be on another drive, so
	///     a file the person never selected is destroyed and only the link is deleted - and the app then says
	///     "File securely deleted." about a file that is still there;
	///   - an ALTERNATE DATA STREAM: it keeps its data in its own clusters, which File.Delete frees without
	///     overwriting, so zeroing only the main stream leaves the hidden content fully recoverable;
	///   - the NAME: it lives in the directory index and the MFT record, which File.Delete also frees without
	///     overwriting - so the name of the "securely deleted" file is still there to be found, and this very
	///     app's Recover screen is what finds it. Hence the rename to a random name before the delete.
	///
	/// Each guard is checked in BOTH paths, so neither can drift from the other again. The reference half is
	/// asserted too: if the folder shredder loses a guard, this rule says so instead of quietly agreeing.
	/// </summary>
	[Fact]
	public void BothShreddersKeepTheSameThreeGuards()
	{
		string Body(string name)
		{
			var hit = SourceModel.Methods().Where(m => m.Name == name).ToArray();
			Assert.True(hit.Length == 1, $"Expected one {name}, found {hit.Length}.");
			// Comments stripped: they NAME these guards, so an unfiltered check passes on its own explanation.
			return string.Join(" ", hit[0].Method.ToString()
				.Split('\n')
				.Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
		}

		string one = Body("SecureDeleteFile") + " " + Body("CleanSecureDelete_Click");
		string folder = Body("ShredOne");

		// 1. the link refusal
		Assert.True(folder.Contains("IsFileLink(", StringComparison.Ordinal),
			"The folder shredder no longer checks for a link. Re-read this rule rather than leaving it "
				+ "passing over a scope that has moved.");
		Assert.True(one.Contains("IsFileLink(", StringComparison.Ordinal),
			"The single-file secure delete does not check for a link, so overwriting through one would zero the "
				+ "file it points at - possibly on another drive - and then report a secure delete.");

		// 2. the alternate data streams
		Assert.True(folder.Contains("EnumerateAdsOpenPaths", StringComparison.Ordinal),
			"The folder shredder no longer overwrites alternate data streams. Re-read this rule.");
		Assert.True(one.Contains("EnumerateAdsOpenPaths", StringComparison.Ordinal),
			"The single-file secure delete overwrites only the main stream, so an alternate stream's data "
				+ "survives under a message that says the file was securely deleted.");

		// 3. the name, masked before the delete - by ROLE: the rename must be what gets deleted
		Assert.True(folder.Contains("File.Move(", StringComparison.Ordinal),
			"The folder shredder no longer masks the file name before deleting. Re-read this rule.");
		Assert.True(one.Contains("File.Move(path, masked)", StringComparison.Ordinal)
			&& one.Contains("target = masked", StringComparison.Ordinal)
			&& one.Contains("File.Delete(target)", StringComparison.Ordinal),
			"The single-file secure delete does not delete the RENAMED file, so the original name is still in "
				+ "the directory index and the MFT for the Recover screen to list. Overwriting the bytes and "
				+ "leaving the name is half a secret.");
	}
	/// <summary>
	/// The protected ("master") folder is a TEXT BOX the user can change at any moment, so every flow that
	/// acts on it must re-read it. Measured: a folder chosen after the scan left "keep one per set" ticking the
	/// protected copy red and keeping a different one, while the delete - the one flow that did re-read it -
	/// then spared that file. The screen and the deed disagreed, and "keep 1" became "keep 2".
	/// </summary>
	[Fact]
	public void EveryFlowThatHonoursTheProtectedFolderReadsItNow()
	{
		string Body(string name)
		{
			var hit = SourceModel.Methods().Where(m => m.Name == name).ToArray();
			Assert.True(hit.Length == 1, $"Expected one {name}, found {hit.Length}.");
			// Comments stripped: they name the helper, so an unfiltered check passes on its own explanation.
			return string.Join(" ", hit[0].Method.ToString()
				.Split('\n')
				.Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
		}

		// Each of these decides something from IsReference: which copy survives, which tile is locked, which
		// file is spared. None of them may do it from a flag stamped at scan time.
		foreach (string flow in new[] { "ApplyKeepRule", "AnalyzeDelete_Click", "AnalyzeGallery_Click",
			"RunAnalyzeScanAsync", "AnalyzeSimilar_Click" })
		{
			Assert.True(Body(flow).Contains("StampProtected(", StringComparison.Ordinal),
				$"{flow} acts on the protected folder without re-reading it. The box is a live control: whatever "
				+ "IsReference was stamped with at scan time can already be wrong by the time this runs.");
		}

		// And the other half: nobody else may read that box for protection. Three near-copies of this logic
		// is how they drifted apart in the first place - one of them checking Directory.Exists, which turns an
		// unplugged master drive into no protection at all.
		string[] allowed = { "StampProtected", "AnalyzeMasterBrowse_Click", "AnalyzeMasterClear_Click" };
		var strays = SourceModel.Methods()
			.Where(m => !allowed.Contains(m.Name))
			.Where(m => m.Method.ToString().Contains("AnalyzeMasterBox", StringComparison.Ordinal))
			.Select(m => m.Name).Distinct().ToArray();
		Assert.True(strays.Length == 0,
			"These read the protected-folder box directly instead of going through StampProtected, which is "
			+ "how the rule and the delete came to mean different things by 'protected': "
			+ string.Join(", ", strays));
	}
	/// <summary>
	/// The Stop confirmation must name the operation it is about to stop. Measured: stopping a backup into a
	/// FILE asked "Stop the current operation? The USB may be unfinished and need to be formatted again." One
	/// of two fixed sentences was chosen by whether a child process was alive - which says nothing about what
	/// is running - and the tools page forwards to this same handler, so a read-only surface test asked it too.
	/// </summary>
	[Fact]
	public void TheStopPromptNamesWhatItIsAboutToStop()
	{
		string Body(string name)
		{
			var hit = SourceModel.Methods().Where(m => m.Name == name).ToArray();
			Assert.True(hit.Length == 1, $"Expected one {name}, found {hit.Length}.");
			// Comments stripped: this one quotes the very sentences it forbids.
			return string.Join(" ", hit[0].Method.ToString()
				.Split('\n')
				.Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
		}

		string stop = Body("StopButton_Click");
		Assert.True(stop.Contains("MessageBoxButton.YesNo", StringComparison.Ordinal),
			"Stop no longer asks before it stops. Re-read this rule rather than leaving it passing over a "
			+ "scope that has moved.");
		Assert.True(stop.Contains("StopPromptBody(", StringComparison.Ordinal),
			"The Stop confirmation does not go through StopPromptBody, so it is back to telling every "
			+ "operation the same story about a USB.");
		foreach (string key in new[] { "Mb005", "Mb006" })
			Assert.False(stop.Contains("MessageBox.Show(L(\"" + key + "\")", StringComparison.Ordinal),
				$"Stop shows {key} as the question itself. Those two sentences describe writing a drive; they are "
				+ "the fallback for an operation with no label of its own, not the message.");

		Assert.True(Body("StopPromptBody").Contains("_operationStatusText", StringComparison.Ordinal),
			"StopPromptBody no longer reads the running operation's label, so it can only ever show the "
			+ "fallback - which is the defect this rule exists for.");
	}
	/// <summary>
	/// REGRESSION - Undo read "Date deleted" and found "Restore" as text on screen. The date column carries invisible
	/// direction marks, so it never parsed and an older copy could win; the verb only existed in listed languages.
	/// </summary>
	[Fact]
	public void UndoAsksTheRecycleBinForValuesNotForScreenText()
	{
		string body = SourceModel.Methods().Single(m => m.Name == "RestoreFromRecycleBin").Method.ToString();
		Assert.Contains("ExtendedProperty(\"System.Recycle.DateDeleted\")", body);
		Assert.Contains("InvokeVerb(\"undelete\")", body);
		Assert.DoesNotContain("DateTime.TryParse", body);
		Assert.DoesNotContain(".Verbs()", body);
	}

}
