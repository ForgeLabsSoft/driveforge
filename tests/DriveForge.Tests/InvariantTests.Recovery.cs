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

/// <summary>The Recovery rules of the invariant suite; same class as InvariantTests, split by subject only.</summary>
public partial class InvariantTests
{
	/// <summary>
	/// A recovery that was stopped must not read like one that finished.
	///
	/// The loop breaks out on Stop, and the files past that point are never attempted - they are not
	/// counted as recovered, partial or failed. The message then said "Recovered 3 of 50 files" and
	/// nothing more, and a person reads that as a verdict on the other 47. It is not one: they were
	/// never tested. On a dying drive that is the difference between trying again and giving up on it.
	///
	/// The deep scan one step earlier already refuses to let a stopped run look complete, and says why
	/// in its own comment - "the user reads '12 files found' as 'that's all there is' and stops
	/// looking for the file that IS there". This is the same rule for the step after it.
	/// </summary>
	[Fact]
	public void AStoppedRecoveryIsNotReportedAsAFinishedOne()
	{
		// Every flow that hands a list of files to RecoverPickedToDir, not one method by name: a third
		// recovery path added later must not be able to land without the same sentence.
		var callers = SourceModel.Methods()
			.Where(m => m.Name != "RecoverPickedToDir" && m.Method.ToString().Contains("RecoverPickedToDir(", StringComparison.Ordinal))
			.ToArray();
		Assert.True(callers.Length >= 2,
			$"Only {callers.Length} flow(s) recover picked files; there were two - into a folder and into a zip.");

		List<string> problems = new List<string>();
		foreach (var c in callers)
		{
			// Code only: the comments in these flows quote the message this rule exists to prevent.
			string code = string.Join("\n", c.Method.ToString().Split('\n')
				.Where(l => !l.TrimStart().StartsWith("//")));
			if (!code.Contains("RfRecStoppedNote", StringComparison.Ordinal))
				problems.Add($"{c.Name}: says nothing about the files a Stop never reached, so the count of "
					+ "recovered files reads as a verdict on all of them");
			else if (!Regex.IsMatch(code, @"stopped\s*&&"))
				problems.Add($"{c.Name}: the note is not tied to the run having been stopped");
			else if (!Regex.IsMatch(code, @"picked\.Count\s*-\s*\(\s*rr\.Ok"))
				problems.Add($"{c.Name}: the number of untouched files is not derived from what was actually "
					+ "attempted");
		}

		Assert.True(problems.Count == 0,
			"A stopped recovery reads like a finished one. The files past the Stop were never tested, and on "
			+ "a dying drive that is the difference between trying again and giving up on the drive:\n  "
			+ string.Join("\n  ", problems));
	}

	/// <summary>The recovery's verdict reaches the row it belongs to, not only a counter.</summary>
	[Fact]
	public void TheRecoveryWritesItsVerdictOnEveryRowItTouched()
	{
		var hit = SourceModel.Methods().Where(m => m.Name == "RecoverPickedToDir").ToArray();
		Assert.True(hit.Length == 1, $"Expected one RecoverPickedToDir, found {hit.Length}.");
		string code = string.Join("\n", hit[0].Method.ToString().Split('\n')
			.Where(l => !l.TrimStart().StartsWith("//")));

		List<string> problems = new List<string>();
		// One sentence for every outcome it counts: ok, partial and fail are the three ways a file can come
		// out, empty is a fourth answer laid over them, and RecoverOne's own refusal is a fifth.
		foreach (var (key, what) in new[]
		{
			("RfStDone", "a file that came out whole"),
			("RfStPartialOut", "a file only part of which could be read"),
			("RfStFailOut", "a file that could not be read at all"),
			("RfStEmptyOut", "a file written at full length with nothing in it"),
			("RfStNoPayload", "a row that carries no recovery data"),
		})
			if (!code.Contains(key, StringComparison.Ordinal))
				problems.Add($"nothing is written on the row for {what} ({key})");

		if (!Regex.IsMatch(code, @"\bf\.StatusKey\s*="))
			problems.Add("no verdict is written on the row at all - the four counters the caller prints "
				+ "cannot name one, and this column still showed the estimate from before the run");
		if (!code.Contains("NoRecoveryPayloadException", StringComparison.Ordinal))
			problems.Add("RecoverOne's refusal is not told apart from a read failure, so its advice - "
				+ "scan the drive again - goes back into the failure count it spent its life in");

		// Only a CLEAN recovery may untick a row. Whatever is still ticked when the summary closes is what
		// RfRecStoppedNote tells the user to run again, and a partial or an empty file is exactly that.
		if (!Regex.IsMatch(code, @"Selected\s*=\s*false"))
			problems.Add("nothing unticks a recovered row, so a second run repeats the files that already "
				+ "came out and RfRecStoppedNote's own advice cannot be followed");
		if (!Regex.IsMatch(code, @"clean\s*=\s*whole\s*&&\s*!allZero"))
			problems.Add("the test for a clean recovery is no longer 'came out whole and was not empty'");
		if (!Regex.IsMatch(code, @"if\s*\(clean\)\s*recovered\.Add"))
			problems.Add("rows are not gathered by that test before being unticked");
		if (!Regex.IsMatch(code, @"_suppressRecoverSelUpdate\s*=\s*true"))
			problems.Add("the bulk untick is not suppressed, and each untick walks the whole scan three times");

		// And both summaries say where the per-file reason now is.
		foreach (var caller in SourceModel.Methods()
			.Where(m => m.Name != "RecoverPickedToDir"
				&& m.Method.ToString().Contains("RecoverPickedToDir(", StringComparison.Ordinal)))
		{
			string cc = string.Join("\n", caller.Method.ToString().Split('\n')
				.Where(l => !l.TrimStart().StartsWith("//")));
			if (!cc.Contains("RfRecRetryNote", StringComparison.Ordinal))
				problems.Add($"{caller.Name}: the summary never says the rows carry the per-file reason");
		}

		Assert.True(problems.Count == 0,
			"Three came back empty, five could not be read - a count cannot say WHICH, and on a 2,000-row "
				+ "deep scan that is the only thing the user needs:\n  " + string.Join("\n  ", problems));
	}

	/// <summary>One answer to what the recovery will act on, in one place.</summary>
	[Fact]
	public void OneAnswerToWhatTheRecoveryWillActOn()
	{
		// The predicate itself: one copy, in the helper that owns it.
		List<string> owners = new List<string>();
		foreach (var m in SourceModel.Methods())
			if (Regex.IsMatch(m.Method.ToString(), @"Selected\s*&&\s*\w*\.?Recoverable"))
				owners.Add($"{m.Name} ({SourceModel.Where(m.File, m.Method)})");
		Assert.True(owners.Count == 1 && owners[0].StartsWith("PickedRecoverFiles", StringComparison.Ordinal),
			"Selected && Recoverable is the answer to what the recovery will act on, and it belongs to "
				+ "PickedRecoverFiles alone. Found in: " + string.Join(", ", owners));

		// And everything that answers the question asks that helper - or asks Recoverable itself, where it is
		// deciding about the VISIBLE rows rather than the picked ones.
		string[] consumers = { "RecoverButton_Click", "RecoverZip_Click",
			"UpdateRecoverSelectionInfo", "RecoverGallery_Click", "RecoverSelectAll_Click" };
		List<string> problems = new List<string>();
		foreach (string name in consumers)
		{
			var hit = SourceModel.Methods().Where(m => m.Name == name).ToArray();
			Assert.True(hit.Length == 1, $"Expected one {name}, found {hit.Length}.");
			string code = string.Join("\n", hit[0].Method.ToString().Split('\n')
				.Where(l => !l.TrimStart().StartsWith("//")));
			if (!code.Contains("PickedRecoverFiles()", StringComparison.Ordinal)
					&& !code.Contains("Recoverable", StringComparison.Ordinal))
				problems.Add($"{name}: decides what can be recovered without asking whether the data is "
					+ "still there");
		}
		Assert.True(problems.Count == 0,
			"The gallery used to be this screen's fifth answer to that question: its tiles offered to recover "
				+ "rows the recovery would never look at, so ticking one lit the tile's border up and moved no "
				+ "number anywhere.\n  " + string.Join("\n  ", problems));
	}

	/// <summary>The one line that survives every repaint tells the whole truth about the result.</summary>
	[Fact]
	public void TheRecoverResultLineNamesEveryReasonItIsIncomplete()
	{
		// UpdateRecoverSelectionInfo runs on every selection change AND in each scan's finally, so it is the
		// only place a warning survives; a one-shot message set right after a scan is overwritten here.
		var hit = SourceModel.Methods().Where(m => m.Name == "UpdateRecoverSelectionInfo").ToArray();
		Assert.True(hit.Length == 1, $"Expected one UpdateRecoverSelectionInfo, found {hit.Length}.");
		string code = string.Join("\n", hit[0].Method.ToString().Split('\n')
			.Where(l => !l.TrimStart().StartsWith("//")));

		List<string> problems = new List<string>();
		foreach (var (needle, what) in new[]
		{
			("RfDeepPartialSuffix", "a deep scan that was stopped before the end"),
			("RfCappedSuffix", "a list that filled up at the entry cap"),
			("RfFilterShown", "a filter hiding most of the rows"),
		})
			if (!code.Contains(needle, StringComparison.Ordinal))
				problems.Add($"says nothing about {what} ({needle})");

		// The cap has to be derived, not a flag a new scanner can forget to raise. Scoped to the type the app
		// itself reads: the .dfscan DTO carries a plain stored Truncated beside it, which is what a serialized
		// copy is FOR - a reload has no Files list to re-derive from until the rows are back, and the explicit
		// flag is the only record of a truncation that de-duplication later took back below the cap.
		var trunc = SourceModel.Parsed
			.SelectMany(p => p.Root.DescendantNodes().OfType<PropertyDeclarationSyntax>()
				.Where(d => d.Identifier.Text == "Truncated"
					&& d.Parent is ClassDeclarationSyntax owner && owner.Identifier.Text == "NtfsScanResult"))
			.ToArray();
		Assert.True(trunc.Length == 1, $"Expected one Truncated property on NtfsScanResult, found {trunc.Length}.");
		if (!trunc[0].ToString().Contains("MaxRecoverEntries", StringComparison.Ordinal))
			problems.Add("Truncated no longer derives from the entry cap, so a scanner that stops adding "
				+ "can report a full list as a complete one");

		Assert.True(problems.Count == 0,
			"A result the user reads as complete when it is not is the difference between trying again and "
				+ "giving up on the drive:\n  " + string.Join("\n  ", problems));
	}

	[Fact]
	// MEASURED ON HARDWARE (2026-10-11, eight deleted files on a throwaway 2 GB VHD): five came back whole
	// and three came back as zeros. The three rows stayed ticked, which is the whole design - what is still
	// ticked is what is worth another attempt - and the summary said "8 of 8 recovered" with not one word
	// about why anything was still ticked. The hint was gated on `ok`, and `ok` counts a write as OK when it
	// is WHOLE, zeros included; the ticks come from `recovered`, the clean ones. Two facts, one of them wrong.
	//
	// Same defect class as the rest of this screen: a derived answer read off the nearest counter instead of
	// off the thing it is actually about.
	public void TheRetryHintAgreesWithWhatIsStillTicked()
	{
		var worker = SourceModel.Methods().Where(m => m.Name == "RecoverPickedToDir").ToArray();
		Assert.True(worker.Length == 1, $"Expected one RecoverPickedToDir, found {worker.Length}.");
		string wcode = worker[0].Method.ToString();

		List<string> problems = new List<string>();

		// The worker has to publish the CLEAN count, or a caller has nothing honest to gate the hint on.
		if (!Regex.IsMatch(wcode, @"int\s+Clean"))
			problems.Add("RecoverPickedToDir no longer returns a Clean count, so the only numbers a caller has "
				+ "are Ok/Partial/Fail/Empty - and an all-zero write is counted as Ok");
		if (!Regex.IsMatch(wcode, @"return\s*\([^)]*recovered\.Count"))
			problems.Add("the Clean count no longer comes from `recovered` - the very list the unticking walks - "
				+ "so the hint and the ticks can disagree again");

		// Both summaries - the folder recovery and the ZIP - gate the hint, and neither may use Ok for it.
		var notes = SourceModel.Parsed
			.SelectMany(f => f.Root.DescendantNodes().OfType<ConditionalExpressionSyntax>())
			.Where(c => c.ToString().Contains("RfRecRetryNote", StringComparison.Ordinal))
			.ToArray();
		Assert.True(notes.Length == 2,
			$"Expected the retry hint on both summaries (folder + ZIP), found {notes.Length}.");
		foreach (var n in notes)
		{
			string cond = n.Condition.ToString();
			if (!cond.Contains("Clean", StringComparison.Ordinal))
				problems.Add($"the retry hint is gated on `{cond}`, which is not the clean count: a file that "
					+ "was written whole but came back as zeros counts there and still stays ticked");
		}

		Assert.True(problems.Count == 0,
			"Rows left ticked with no sentence explaining them read as a bug in the program rather than "
				+ "as the invitation to try again that they are:" + "\n  " + string.Join("\n  ", problems));
	}

	/// <summary>
	/// RULE - a saved session carries every field the recovery will read back.
	///
	/// A .dfscan file is a STORED COPY of a scan, and the DTO's own history is this defect twice over: v2 had
	/// to add SourcePath, because without it every Recycle Bin row reloaded with an empty payload, "recovered"
	/// as a 0-byte file, and still reported success; v3 had to add StatusKey, because without it a reloaded row
	/// stayed in whatever language the scan had run in. Both times: a field added to the in-memory type and
	/// forgotten in the DTO sitting right beside it. The third was Truncated, whose loss dropped the "only the
	/// first N are listed" suffix so the screen read as "that is all there is".
	///
	/// So: every WRITABLE public member of DeletedFile / NtfsScanResult must have a same-named member in its
	/// DTO. Writability is the test rather than a list of names, because a member with no setter cannot be
	/// restored from a file in the first place - it must already be derived (Status, PercentText), and so it is
	/// skipped by construction. Three absences are deliberate and carry their reason below; a fourth has to be
	/// argued for here, in writing.
	/// </summary>
	[Fact]
	public void ASavedSessionCarriesEveryFieldTheRecoveryWillReadBack()
	{
		// member name -> why it is deliberately absent from the DTO
		var deliberate = new Dictionary<string, string>(StringComparer.Ordinal)
		{
			["Selected"] = "the grid's tick state: a reopened session starts with nothing ticked, on purpose",
			["StatusText"] = "persisted under the DTO's older name Status - the sentence a pre-v3 scan rendered",
			["Files"] = "carried as List<SessionFileDto>, one DTO per row, rather than as a single member",
			["NeedsConfirmation"] = "worked out again on every load from BootSig, the letter and the rows: saving it would let an edited file switch the check off",
		};

		var pairs = new[] { ("DeletedFile", "SessionFileDto"), ("NtfsScanResult", "SessionDto") };
		var problems = new List<string>();
		foreach (var (runtime, dto) in pairs)
		{
			ClassDeclarationSyntax? rt = SessionClass(runtime);
			ClassDeclarationSyntax? st = SessionClass(dto);
			Assert.True(rt != null, $"{runtime} is gone. Re-read this rule rather than leaving it passing over nothing.");
			Assert.True(st != null, $"{dto} is gone. Re-read this rule rather than leaving it passing over nothing.");
			var stored = new HashSet<string>(WritableMemberNames(st!), StringComparer.Ordinal);
			int seen = 0;
			foreach (string name in WritableMemberNames(rt!))
			{
				if (deliberate.ContainsKey(name)) continue;
				seen++;
				if (!stored.Contains(name))
					problems.Add($"{runtime}.{name} can be written but {dto} has no {name}, so a saved session loses "
						+ "it and the reopened screen shows the default as though it were the truth.");
			}
			Assert.True(seen >= 8,
				$"Only {seen} member(s) of {runtime} were checked; there were more. Re-read this rule rather than "
					+ "leaving it passing over a scope that has moved.");
		}
		Assert.True(problems.Count == 0, "A .dfscan round trip drops data:\n  " + string.Join("\n  ", problems));
	}

}
