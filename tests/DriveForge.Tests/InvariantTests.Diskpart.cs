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

/// <summary>The Diskpart rules of the invariant suite; same class as InvariantTests, split by subject only.</summary>
public partial class InvariantTests
{
	/// <summary>
	/// A just-cleaned disk must never be handed to diskpart's `convert`.
	///
	/// `convert gpt` converts an EMPTY MBR disk. After `clean` there is no partition table at all, so there is
	/// nothing to convert. Most Windows builds wave it through; build 26300 answers "The disk you specified is not
	/// MBR formatted", which aborts the whole script — a user's SSD erase stopped there and left the drive wiped
	/// and uninitialised (reported against 4.4.2).
	///
	/// `noerr` is not an escape hatch here, and that is the point of this rule. Measured: with no convert, the
	/// following `create partition` initialises the disk as MBR — so a tolerated `convert gpt` failure would hand a
	/// 4 TB SSD a 2 TB table and call it success. A GPT table must be obtained and CHECKED
	/// (EnsureDiskPartitionStyleAsync), never asked of `convert`.
	///
	/// `convert mbr` is allowed with `noerr`, and only with it: there the fallback IS the wanted layout.
	/// </summary>
	[Fact]
	public void ACleanedDiskIsNeverHandedToDiskpartConvert()
	{
		string src = Mw.MainWindowSource;
		List<string> problems = new List<string>();

		// The style is matched as gpt, mbr OR an interpolated hole like {style}. The first version of this rule
		// looked for literal styles only, and three live flows wrote `convert {style}` - which is `convert gpt`
		// every time the user picks GPT. They passed this test while carrying the exact defect it exists to stop.
		// Restricting the alternation to styles and holes is also what keeps qemu-img's `convert -O vmdk` out.
		foreach (Match m in Regex.Matches(src, @"convert\s+(gpt|mbr|\{[A-Za-z_][A-Za-z0-9_]*\})(\s+noerr)?", RegexOptions.IgnoreCase))
		{
			string style = m.Groups[1].Value.ToLowerInvariant();
			bool noerr = m.Groups[2].Success;

			// Only inside a diskpart script: the word also appears in prose above these builders.
			int lineStart = src.LastIndexOf('\n', m.Index) + 1;
			string line = src.Substring(lineStart, src.IndexOf('\n', m.Index) - lineStart);
			// Skip C# comments AND diskpart `rem` lines: one script carries a rem that spells out why it does NOT
			// convert, and matching prose about the rule is not the same as breaking it.
			string trimmed = line.TrimStart().TrimStart('"');
			if (trimmed.StartsWith("//") || trimmed.StartsWith("rem ", StringComparison.OrdinalIgnoreCase)) continue;

			if (style.StartsWith("{"))
				problems.Add($"`{m.Value.Trim()}` at offset {m.Index}: the style is decided at runtime, so this is "
					+ "`convert gpt` for every caller that picks GPT. Obtain the table with EnsureDiskPartitionStyleAsync "
					+ "and check the result, rather than asking convert for it.");
			else if (style == "gpt")
				problems.Add($"`{m.Value.Trim()}` at offset {m.Index}: a GPT table must be obtained and verified "
					+ "(EnsureDiskPartitionStyleAsync), not asked of convert — on a cleaned disk convert has nothing "
					+ "to convert, and tolerating the failure silently yields MBR.");
			else if (!noerr)
				problems.Add($"`{m.Value.Trim()}` at offset {m.Index}: needs `noerr`, or it aborts the whole script "
					+ "on a build where convert refuses a just-cleaned disk.");
		}

		Assert.True(problems.Count == 0,
			"diskpart is being asked to convert a disk that may have no partition table:\n  "
			+ string.Join("\n  ", problems));
	}

	/// <summary>The SSD erase must obtain its GPT table explicitly, and stop if it does not get it.</summary>
	[Fact]
	public void TheSsdEraseVerifiesItGotAGptTable()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "SsdSecureEraseFlow").ToArray();
		Assert.True(found.Length == 1, $"Expected one SsdSecureEraseFlow, found {found.Length}.");

		string src = found[0].Method.ToString();
		Assert.True(src.Contains("EnsureDiskPartitionStyleAsync", StringComparison.Ordinal),
			"SsdSecureEraseFlow no longer obtains the partition style explicitly; a cleaned disk would be left "
			+ "uninitialised, or silently formatted as MBR.");
		Assert.True(Regex.IsMatch(src, @"if\s*\(\s*!\s*await\s+EnsureDiskPartitionStyleAsync"),
			"The result of EnsureDiskPartitionStyleAsync is not checked — the erase would carry on and build a "
			+ "volume on whatever table it happened to get.");
	}

	/// <summary>
	/// Every flow that asks for a partition style must look at the answer.
	///
	/// EnsureDiskPartitionStyleAsync returns bool because Windows can refuse. A discarded bool is the same
	/// shape of mistake as diskpart's `noerr`: the flow carries on and builds on whatever table it happened
	/// to get, which on an uninitialised disk is MBR - so a 4 TB drive comes back as 2 TB, reported as a
	/// success. The sibling rule above pins the SSD erase by name; this one covers every caller, including
	/// the ones added later.
	/// </summary>
	[Fact]
	public void EveryPartitionStyleRequestIsChecked()
	{
		string src = Mw.MainWindowSource;
		MatchCollection calls = Regex.Matches(src, @"await\s+EnsureDiskPartitionStyleAsync\s*\(");
		Assert.True(calls.Count >= 6,
			$"Only {calls.Count} flows obtain the partition style explicitly. Every flow that cleans a disk and "
			+ "then builds on it needs to, so this is either a removed call or a new flow that skipped it.");

		List<string> unguarded = new List<string>();
		foreach (Match m in calls)
		{
			// The only acceptable shape is `if (!await EnsureDiskPartitionStyleAsync(...))`.
			int from = Math.Max(0, m.Index - 16);
			string before = src.Substring(from, m.Index - from);
			if (!Regex.IsMatch(before, @"if\s*\(\s*!\s*$"))
				unguarded.Add($"call at offset {m.Index}");
		}

		Assert.True(unguarded.Count == 0,
			"EnsureDiskPartitionStyleAsync is called without checking what it returns, so the flow would carry "
			+ "on with the wrong partition table:\n  " + string.Join("\n  ", unguarded));
	}

	/// <summary>
	/// The erase must ASK the device whether it accepts TRIM, not infer it from the bus.
	///
	/// This decides which of two sentences the user reads: that the old data was discarded, or that it may
	/// still be physically present. Measured on a USB-bridged SSD, the bus rule was wrong - a ReTrim had
	/// discarded 236 of 238 GB while the message said it might all still be there. Measured again on a
	/// spinning disk in a USB enclosure, the device correctly answers no, and on a cheap flash drive it does
	/// not answer at all - which is why the unanswered case must fall back to the old conservative guess
	/// rather than become a claim.
	/// </summary>
	[Fact]
	public void TheEraseAsksTheDeviceBeforeClaimingTheDataIsGone()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "SsdSecureEraseFlow").ToArray();
		Assert.True(found.Length == 1, $"Expected one SsdSecureEraseFlow, found {found.Length}.");
		string src = found[0].Method.ToString();

		Assert.True(src.Contains("DeviceReportsTrimSupport", StringComparison.Ordinal),
			"The erase no longer asks the device whether it accepts TRIM, so the claim about the old data is "
			+ "back to being inferred from the model name and the bus - which was measured wrong in both "
			+ "directions.");

		// The unanswered case must stay conservative: `??` keeps the old guess, it does not claim anything.
		Assert.True(Regex.IsMatch(src, @"deviceTrim\s*\?\?"),
			"The device answer is used without a fallback for the case where the device will not answer. A "
			+ "cheap flash drive returns no answer at all, and no answer must never read as 'the data is gone'.");
	}

	/// <summary>
	/// Only one place in the app may empty a disk.
	///
	/// `clean` is the most destructive line DriveForge writes, and measured on a plain 4 GB USB flash drive
	/// it is REFUSED about four times in five while the stick has a mounted volume - after the partition
	/// table is already gone. A canary file written before a refused clean was unreadable after it, with
	/// zero partitions left on the disk. So every flow that issued its own clean had the same failure
	/// available to it: report a hex error code and walk away from a drive it had just emptied. Seven
	/// flows did, two of them with the clean inside a longer diskpart script, where the refusal also took
	/// every line after it down - so the stick was left blank with nothing created on it.
	///
	/// The rule is structural rather than a count: the clean lives in CleanDiskAsync, which checks the
	/// disk and escalates, and nowhere else. A flow written later cannot bring the defect back by copying
	/// a line, which is exactly how it spread to seven.
	/// </summary>
	[Fact]
	public void OnlyOnePlaceEmptiesADisk()
	{
		List<string> offenders = new List<string>();
		foreach (var (file, method, name) in SourceModel.Methods())
		{
			string body = method.ToString();
			bool inScript = Regex.IsMatch(body, @"\\r\\nclean\\r\\n");   // a clean inside a diskpart script literal
			bool asLine = Regex.IsMatch(body, @"""clean""\s*,");       // ...or one line of a script built as a list
			// DiskpartScript.CleanDisk only BUILDS the script text; what matters is who sends it.
			bool isTheBuilder = name == "CleanDisk" && Path.GetFileName(file) == "DiskpartScript.cs";
			if ((inScript || asLine) && name != "CleanDiskAsync" && !isTheBuilder)
				offenders.Add($"{name} ({Path.GetFileName(file)})");
			// ...and the builder may be called from CleanDiskAsync alone, so the checked clean stays the only way in.
			if (name != "CleanDiskAsync" && body.Contains("DiskpartScript.CleanDisk(", StringComparison.Ordinal))
				offenders.Add($"{name} ({Path.GetFileName(file)}) calls DiskpartScript.CleanDisk");
		}

		Assert.True(offenders.Count == 0,
			"These methods issue their own diskpart `clean`. A refused clean empties the disk and THEN fails, so "
			+ "each of them can leave a user with a blank drive and an error code. Go through CleanDiskAsync:\n  "
			+ string.Join("\n  ", offenders.Distinct()));
	}

	/// <summary>
	/// CleanDiskAsync must CHECK the disk after every attempt, not read diskpart's exit code.
	///
	/// Both halves were measured, and they fail in opposite directions. diskpart answered
	/// ERROR_ACCESS_DENIED on a disk it had in fact emptied, so a failure is no evidence that the data
	/// survived; and diskpart exits 0 having declined to do anything, so a success is no evidence either.
	/// The partition count read back afterwards is the only evidence there is - once per attempt, or an
	/// attempt is being taken on trust.
	/// </summary>
	[Fact]
	public void TheCleanIsCheckedAfterEveryAttempt()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "CleanDiskAsync").ToArray();
		Assert.True(found.Length == 1, $"Expected one CleanDiskAsync, found {found.Length}.");
		// Code only, never the prose: this method's own documentation names each step, and the first version
		// of this rule counted its own words as attempts. The `convert` rule next door skips comments too.
		string code = string.Join("\n", found[0].Method.ToString().Split('\n')
			.Where(l => !l.TrimStart().StartsWith("//")));

		int cleans = Regex.Matches(code, @"RunDiskpartAsync\(script\)").Count;
		bool clearDisk = code.Contains("Clear-Disk -Number", StringComparison.Ordinal);
		int attempts = cleans + (clearDisk ? 1 : 0);
		int checks = Regex.Matches(code, @"PartitionCountAsync\s*\(").Count;

		Assert.True(cleans >= 2 && clearDisk,
			$"CleanDiskAsync runs {cleans} clean(s) and {(clearDisk ? "does" : "does not")} try Clear-Disk. The measured way through a refused clean is Clear-Disk, then a second clean; one attempt "
			+ "is the behaviour that left the drive empty and the job undone.");
		Assert.True(checks >= attempts,
			$"{attempts} attempts but only {checks} readings of the partition count: at least one attempt is being "
			+ "believed on its exit code alone. diskpart has answered ACCESS_DENIED on a disk it had emptied, and "
			+ "exits 0 having declined to act, so the count read back afterwards is the only evidence there is.");

		Assert.True(code.Contains("ErrCleanDisk", StringComparison.Ordinal),
			"A clean that could not be completed has to say so in the user's own language, and say that nothing "
			+ "new was created, instead of surfacing a hex error code.");
	}

	/// <summary>Every flow that empties a disk goes through the checked clean. There are eleven.</summary>
	[Fact]
	public void EveryFlowThatEmptiesADiskUsesTheCheckedClean()
	{
		string src = Mw.MainWindowSource;
		int calls = Regex.Matches(src, @"await\s+CleanDiskAsync\s*\(").Count;
		Assert.True(calls >= 11,
			$"Only {calls} flows empty a disk through CleanDiskAsync, and there were eleven: the SSD erase, Initialize, Convert, Quick partition, Format, the overwrite Wipe, writing an ISO, and the four "
			+ "USB-layout scripts. A missing call is either a flow that is no longer destructive or one that empties a disk some other way - find out which.");
	}

	/// <summary>
	/// A disk that has just been emptied must still get the partition table it was asked for.
	///
	/// An emptied disk does not have to read RAW. Measured on a plain USB flash drive: after a clean that
	/// removed every partition, Get-Disk still answered MBR with zero partitions, and the host storage
	/// cache refresh agreed - so it is the disk's answer, not a stale one. Initialize-Disk refuses such a
	/// disk ("the disk has already been initialized"), and this method gave up there and told the user
	/// Windows would not give the drive a GPT table - on a drive that was blank by then. Which is the same
	/// thing that happens to a person as the bug this release is about, one step further along.
	///
	/// Two parts are held here. Set-Disk, because it is the one call measured to write the table on an
	/// already-initialised disk. And the gate: it runs only when the disk has NO partitions, so it can
	/// never rewrite the table of a disk that still holds something. The rescan is held too - a
	/// create+format issued straight after the conversion failed with ERROR_INVALID_PARAMETER and left an
	/// unformatted volume behind.
	/// </summary>
	[Fact]
	public void AnEmptiedDiskStillGetsTheStyleItWasAskedFor()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "EnsureDiskPartitionStyleAsync").ToArray();
		Assert.True(found.Length == 1, $"Expected one EnsureDiskPartitionStyleAsync, found {found.Length}.");
		// Code only: the prose above names every call, and matching prose is not following it.
		string code = string.Join("\n", found[0].Method.ToString().Split('\n')
			.Where(l => !l.TrimStart().StartsWith("//")));

		// The COMMAND, not the word. Matching "Set-Disk" alone passed a mutation that removed the call and
		// left only the log line that names it in its failure message - a green rule proving nothing, which
		// is the exact mistake 4.4.3 shipped behind.
		Assert.True(Regex.IsMatch(code, @"Set-Disk\s+-Number\s+\{diskNumber\}\s+-PartitionStyle"),
			"An emptied disk that reports another partition style now has no way to get the one it was asked "
			+ "for: Initialize-Disk refuses it, and the flow would stop on a drive it has already emptied.");

		Assert.True(Regex.IsMatch(code, @"PartitionCountAsync\s*\(\s*diskNumber\s*\)\s*==\s*0"),
			"The table is written without first checking that the disk has no partitions. That gate is what "
			+ "keeps this from being a way to rewrite the partition table of a disk that still holds data.");

		// The rescan script lives in DiskpartScript.Rescan(), whose exact text DiskpartScriptTests pins.
		Assert.True(code.Contains("DiskpartScript.Rescan()", StringComparison.Ordinal) || code.Contains("rescan", StringComparison.Ordinal),
			"No rescan after the table is rewritten. Measured: the create+format that follows then fails with "
			+ "ERROR_INVALID_PARAMETER and leaves an unformatted volume with a drive letter on it.");
	}

	/// <summary>
	/// A drive that will not accept a TRIM must not turn a finished erase into a failure.
	///
	/// Measured by driving the app on a plain USB flash drive, three times out of three: the disk was
	/// cleaned, given a GPT table, partitioned, formatted, mounted and was writable - and the operation
	/// then reported "SSD erase failed", because the last step, Optimize-Volume -ReTrim, answered "the
	/// volume optimization operation requested is not supported by the hardware backing the volume" and
	/// powershell exited 1.
	///
	/// A drive that cannot TRIM is not an error. It is the exact case SsdDoneNoTrim exists for - the
	/// warning that the old data may still be physically present, which steers the person to the
	/// full-overwrite Wipe. Letting the refusal throw replaced that warning with a stack trace, on the
	/// very class of drive the person who reported the original bug had.
	/// </summary>
	[Fact]
	public void ADriveThatRefusesTrimDoesNotFailTheErase()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "SsdSecureEraseFlow").ToArray();
		Assert.True(found.Length == 1, $"Expected one SsdSecureEraseFlow, found {found.Length}.");

		// The syntax tree, not the text: what matters is whether the call is INSIDE a try, and no amount of
		// line matching answers that honestly.
		InvocationExpressionSyntax retrim = found[0].Method.DescendantNodes()
			.OfType<InvocationExpressionSyntax>()
			.FirstOrDefault(i => i.ToString().Contains("Optimize-Volume", StringComparison.Ordinal));
		Assert.True(retrim != null,
			"The erase no longer issues a ReTrim at all, so it cannot discard anything on a drive that does "
			+ "support it - and the message would still be deciding what to claim.");

		// Not just "inside some try": the whole flow already sits in one, whose catch is what turns every
		// failure into "SSD erase failed". The refusal has to be caught NEXT TO the call, so the honest
		// message still runs afterwards - and the way to say that is that the nearest try does not also
		// contain the final message.
		TryStatementSyntax guard = retrim.Ancestors().OfType<TryStatementSyntax>().FirstOrDefault();
		Assert.True(guard != null,
			"The ReTrim is not inside a try at all. A drive that refuses it makes powershell exit non-zero, "
			+ "which throws, which reports the whole erase as failed - on a disk that was by then cleaned, "
			+ "formatted and perfectly usable. Measured on a plain USB flash drive, three times out of three.");

		Assert.True(!guard.ToString().Contains("MessageBox.Show", StringComparison.Ordinal),
			"The nearest try around the ReTrim is the flow's own outer try - the one whose catch reports "
			+ "\"SSD erase failed\". A refused ReTrim would still take the whole operation down with it, and "
			+ "the SsdDoneNoTrim warning that exists for exactly that drive would never be shown.");
	}

	/// <summary>
	/// A partition that was created but could not be formatted must be finished, not abandoned.
	///
	/// Measured by driving the app on a plain USB flash drive, about one run in three and only ever in a
	/// run where the partition style had to be rewritten first: `create partition primary` succeeds and
	/// the `format` on the next line answers "There is no volume selected". The volume for that partition
	/// exists 0.2 s later. What the person is left holding is a drive with a volume that has no file
	/// system, a drive letter on it, and a hex code.
	///
	/// Two things are held. That the repair WAITS for the volume rather than sleeping for a guessed
	/// interval - a tuned sleep is a guess dressed as a fix. And that it never addresses the partition as
	/// number 1: on a disk initialised as GPT, partition 1 is the 15 MB Microsoft Reserved partition, so
	/// a hardcoded 1 would format the wrong thing on every disk that has one.
	/// </summary>
	[Fact]
	public void ACreatedPartitionIsNotLeftUnformatted()
	{
		var found = SourceModel.Methods().Where(m => m.Name == "CreateAndFormatAsync").ToArray();
		Assert.True(found.Length == 1, $"Expected one CreateAndFormatAsync, found {found.Length}.");
		string code = string.Join("\n", found[0].Method.ToString().Split('\n')
			.Where(l => !l.TrimStart().StartsWith("//")));

		Assert.True(code.Contains("WaitForFormattablePartitionAsync", StringComparison.Ordinal),
			"The repair no longer waits for the volume to exist. The only thing that was missing when the "
			+ "format failed was the volume, and a sleep tuned to todays hardware is a guess, not a fix.");

		Assert.True(!Regex.IsMatch(code, @"select partition 1\b"),
			"The repair addresses the partition as number 1. On a disk initialised as GPT that is the 15 MB "
			+ "Microsoft Reserved partition - it would format the wrong one. Use the number Windows reports.");

		string src = Mw.MainWindowSource;
		int callers = Regex.Matches(src, @"await\s+CreateAndFormatAsync\s*\(").Count;
		Assert.True(callers >= 3,
			$"Only {callers} flows lay out a single partition through the checked step; there were three: the "
			+ "SSD erase, Initialize, and Format.");
	}

	/// <summary>Clean traces must not report a run the person stopped as a finished one.</summary>
	[Fact]
	public void AStoppedCleanIsNotReportedAsAFinishedOne()
	{
		// CleanRun_Click records the run and CleanRunResultLine turns it into a sentence, so the wording
		// lives in one place and a language change can re-derive it. Both are read here: taking the
		// stopped branch out of either one brings the defect back.
		string[] owners = { "CleanRun_Click", "CleanRunResultLine" };
		var bodies = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (string owner in owners)
		{
			var hit = SourceModel.Methods().Where(m => m.Name == owner).ToArray();
			Assert.True(hit.Length == 1, $"Expected one {owner}, found {hit.Length}.");
			bodies[owner] = string.Join("\n", hit[0].Method.ToString().Split('\n')
				.Where(l => !l.TrimStart().StartsWith("//")));
		}
		string code = bodies["CleanRun_Click"];

		Assert.True(bodies["CleanRunResultLine"].Contains("CleanStopped", StringComparison.Ordinal),
			"A stopped clean still says \"Done\", while the categories it never reached sit in the list "
			+ "still ticked, looking as though they had been dealt with.");
		Assert.True(Regex.IsMatch(code, @"stopRequested\s*\)\s*;|,\s*stopRequested\s*\)"),
			"CleanRun_Click no longer tells the line whether the run was stopped, so the stopped wording "
			+ "above can never be reached.");
		Assert.True(Regex.IsMatch(code, @"if\s*\(\s*!stopRequested\s*\)\s*ProgressBar\.Value\s*=\s*100"),
			"The bar is driven to 100% even when the run was stopped, which is the same claim in the one "
			+ "place a person looks first.");
	}

	/// <summary>
	/// Whatever destroys data is red, and nothing that does not is.
	///
	/// Wipe, Shred and Secure delete stay red. Format, Repair and Partition were red or amber as well, but the owner
	/// asked for them to look like the other tool buttons (2026-12-21); their confirmation windows carry the colour now.
	/// </summary>
	[Fact]
	public void EveryToolThatErasesIsMarkedRed()
	{
		string xaml = File.ReadAllText(Path.Combine(Mw.RepoRoot, "MainWindow.xaml"));
		string Tag(string name)
		{
			Match m = Regex.Match(xaml, @"<Button\s[^>]*\bName=""" + name + @"""[^>]*>");
			Assert.True(m.Success, name + " is gone from MainWindow.xaml - update this test with it.");
			return m.Value;
		}
		foreach (string name in new[] { "WipeToolButton", "ShredToolButton" })
			Assert.True(Tag(name).Contains("RedBrush", StringComparison.Ordinal), name + " erases data and is not red.");
		foreach (string name in new[] { "CleanSecureDeleteButton" })
			Assert.True(Tag(name).Contains("DangerOutlineButtonStyle", StringComparison.Ordinal), name + " erases data and is not in the red style.");
		// Format, Partition and Repair were red / amber too; the owner asked for them to look like every other tool button.
		// The warning now lives in their confirmation windows (red for erase, amber for caution), so they may not drift back.
		foreach (string name in new[] { "FormatToolButton", "PartitionToolButton", "RepairToolButton" })
			Assert.True(Tag(name).Contains("GhostButtonStyle", StringComparison.Ordinal) && !Tag(name).Contains("OutlineButtonStyle", StringComparison.Ordinal), name + " must look like the other tool buttons.");

		// The red and amber text must follow the theme: a fixed light red on the light theme's white panel cannot be read.
		string ui = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "UiCustomization.cs"));
		foreach (string brush in new[] { "DangerFgBrush", "DangerSoftBrush", "CautionFgBrush", "CautionSoftBrush" })
			Assert.True(Regex.Matches(ui, @"MutateBrush\(""" + brush + @"""").Count == 2,
				brush + " is not set for BOTH the dark and the light theme.");
	}

	/// <summary>
	/// A formatted string gets exactly the arguments its placeholders need.
	///
	/// Too few and string.Format throws FormatException at the moment the message is built - which is
	/// the moment an operation is reporting its result, so the app throws instead of telling the user
	/// what happened. Nothing in the compiler sees this: the key is a string and the count lives in a
	/// dictionary. Too many is harmless to run but means the text lost a placeholder it was written for,
	/// so it is reported separately rather than ignored.
	///
	/// Only calls whose key is a plain literal can be checked; L(cond ? "A" : "B") is counted against
	/// BOTH keys, which is correct - the call has one argument list and either key may be the one used.
	/// </summary>
	[Fact]
	public void EveryFormattedKeyGetsTheArgumentsItNeeds()
	{
		var tooFew = new List<string>();
		var tooMany = new List<string>();
		foreach (var (file, root) in SourceModel.Parsed)
		{
			foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
			{
				// string.Format(...) or String.Format(...)
				if (call.Expression is not MemberAccessExpressionSyntax ma
					|| ma.Name.Identifier.Text != "Format"
					|| ma.Expression.ToString() is not ("string" or "String")) continue;
				var args = call.ArgumentList.Arguments;
				if (args.Count == 0) continue;

				// The first argument has to be an L(...) lookup for this to be checkable.
				if (args[0].Expression is not InvocationExpressionSyntax look
					|| (look.Expression as IdentifierNameSyntax)?.Identifier.Text != "L") continue;
				var keys = Regex.Matches(look.ToString(), "\"([A-Za-z0-9_]+)\"")
					.Select(m => m.Groups[1].Value).Distinct().ToList();
				if (keys.Count == 0) continue;

				int given = args.Count - 1;
				foreach (string key in keys)
				{
					string? text = EnglishOf(key);
					if (text == null) continue;   // EveryLiteralKeyReferencedInCodeExists reports a missing key
					int needed = HolesIn(text);
					if (given < needed)
						tooFew.Add($"{SourceModel.Where(file, call)} {key}: needs {needed}, given {given}");
					else if (given > needed)
						tooMany.Add($"{SourceModel.Where(file, call)} {key}: needs {needed}, given {given}");
				}
			}
		}
		Assert.True(tooFew.Count == 0,
			"string.Format would throw FormatException here - the app would fall over while reporting a"
				+ $" result:\n  " + string.Join("\n  ", tooFew));
		Assert.True(tooMany.Count == 0,
			"These pass more arguments than the text has placeholders, so something the code meant to show is"
				+ $" not being shown:\n  " + string.Join("\n  ", tooMany));
	}

	/// <summary>
	/// The cleaner decides what is on screen in one place, and everything that acts on the categories
	/// asks it.
	///
	/// It used to be decided in three places and they disagreed. The run cleaned what was ticked AND
	/// visible; the total on the Clean button summed everything ticked, visible or not; Analyze's
	/// "About X can be freed." summed every category there was. Tick Show advanced, tick the Windows
	/// Update cache, untick Show advanced: the button read "Clean 4.1 GB", the run freed 0.3 GB, and
	/// the line afterwards said "Done - freed 0.3 GB". No single line was wrong. There were three.
	///
	/// Two halves, because the defect had two shapes. The button's was an OMISSION - it mentioned
	/// neither _cleanAdvanced nor Risk, so a rule hunting stray copies of the predicate would have
	/// sailed straight past it, and the first version of this rule did.
	///
	///   (a) anything that enumerates _cleanCats either owns the whole list for a reason recorded
	///       below, or asks IsCleanVisible / SelectedCleanCategories;
	///   (b) _cleanAdvanced is read only by the predicate and written only by its own toggle, and
	///       `Risk == 0` is compared only by the predicate and by Recommended - which uses the same
	///       number to mean something else on purpose (recommended = the green ones).
	/// </summary>
	[Fact]
	public void TheCleanerDecidesWhatIsOnScreenInOnePlace()
	{
		// Methods that legitimately walk EVERY category, whatever is on screen:
		//   EnsureCleanCategories  - builds the list and wires its change events
		//   RefreshCleanLabels     - re-localises every row on a language change
		//   CleanRecommended_Click - ticks the green ones and UNTICKS the rest, hidden ones included
		//   CleanAnalyze_Click     - sizes every row, so the numbers are ready when Advanced is turned on
		var ownsTheWholeList = new HashSet<string>(StringComparer.Ordinal)
		{
			"EnsureCleanCategories", "RefreshCleanLabels", "CleanRecommended_Click", "CleanAnalyze_Click",
		};
		var advancedAllowed = new HashSet<string>(StringComparer.Ordinal)
			{ "IsCleanVisible", "CleanAdvancedToggle_Click" };
		var greenAllowed = new HashSet<string>(StringComparer.Ordinal)
			{ "IsCleanVisible", "CleanRecommended_Click" };

		var complaints = new List<string>();
		var advancedIn = new SortedSet<string>(StringComparer.Ordinal);
		var greenIn = new SortedSet<string>(StringComparer.Ordinal);
		int users = 0;
		foreach (var (file, method, name) in SourceModel.Methods())
		{
			string text = method.ToString();
			if (Regex.IsMatch(text, @"\b_cleanAdvanced\b")) advancedIn.Add(name);
			// `Risk == 0`, `Risk != 0`, `0 == Risk` - any comparison of the risk badge against green.
			if (Regex.IsMatch(text, @"\bRisk\s*[!=]=\s*0\b|\b0\s*[!=]=\s*[A-Za-z_.]*Risk\b"))
				greenIn.Add(name);

			// Enumerating the list: `_cleanCats.Where(...)`, `_cleanCats.ToList()`, `in _cleanCats`.
			// A null check (`_cleanCats == null`) is not an enumeration and is not counted.
			if (!Regex.IsMatch(text, @"_cleanCats\s*[.)]|\bin\s+_cleanCats\b")) continue;
			users++;
			if (ownsTheWholeList.Contains(name)) continue;
			if (Regex.IsMatch(text, @"\bIsCleanVisible\b|\bSelectedCleanCategories\b")) continue;
			complaints.Add($"{name} ({SourceModel.Where(file, method)}) walks the category list without asking "
				+ "IsCleanVisible or SelectedCleanCategories, so whatever it counts or acts on is its own idea of "
				+ "what is on screen");
		}
		Assert.True(users >= 4, $"only {users} methods enumerate _cleanCats - the scan is wrong, not the code.");
		Assert.True(advancedIn.Count > 0, "nothing reads _cleanAdvanced - the scan is wrong, not the code.");
		Assert.True(greenIn.Count > 0, "nothing compares Risk against 0 - the scan is wrong, not the code.");

		foreach (string m in advancedIn.Where(m => !advancedAllowed.Contains(m)))
			complaints.Add($"{m} reads _cleanAdvanced itself instead of asking IsCleanVisible");
		foreach (string m in greenIn.Where(m => !greenAllowed.Contains(m)))
			complaints.Add($"{m} compares Risk against 0 itself instead of asking IsCleanVisible");
		foreach (string m in advancedAllowed.Where(m => !advancedIn.Contains(m)))
			complaints.Add($"{m} no longer reads _cleanAdvanced - if that moved, move this list with it");
		foreach (string m in greenAllowed.Where(m => !greenIn.Contains(m)))
			complaints.Add($"{m} no longer compares Risk against 0 - if that moved, move this list with it");

		Assert.True(complaints.Count == 0,
			"The cleaner must decide what is on screen in ONE place. Every other copy of that decision, and "
				+ "every list walked without it, is a number this screen can promise and the run will not keep:"
				+ "\n  " + string.Join("\n  ", complaints));
	}

	/// <summary>
	/// RULE - the resize tool asks Windows, and only falls back to diskpart.
	///
	/// MEASURED on a virtual disk with a fresh 1008 MB NTFS volume: Get-PartitionSupportedSize said 622 MB
	/// could be freed, while diskpart's `shrink querymax` said 0 - and that 0 was the number the prompt showed
	/// the person, who would read "(max 0 MB)" as "nothing can be freed here". diskpart then refused BOTH
	/// directions outright with "The system cannot find the file specified", a sentence that names no file and
	/// explains nothing, leaving the volume untouched at 700 MB while the API reported room to reach 1008.
	/// Resize-Partition did both jobs on the same volume. A non-zero diskpart exit also THROWS, so an ordinary
	/// refusal arrived as the crash dialog with a bug-report invitation - the very thing the grow branch's own
	/// comment says its pre-check exists to prevent.
	///
	/// So three things, and the third is the one that keeps the other two honest:
	///   - the shrink limit comes from the API, never from `shrink querymax`;
	///   - the API engine is tried BEFORE diskpart (position, not presence: an API call written after the
	///     diskpart call leads nothing);
	///   - the before/after size measurement stays, because no engine is believed on its word.
	/// </summary>
	[Fact]
	public void TheResizeToolAsksWindowsBeforeItAsksDiskpart()
	{
		// The same fault was measured in the DELETE tool: diskpart's `delete volume override` refuses on a
		// virtual disk with the same 0x80070002 and leaves the volume where it was, while Remove-Partition
		// deletes it. Both tools are held to the same order here, so neither is left on its own.
		foreach (string flow in new[] { "DeletePartitionFlow" })
		{
			var dm = SourceModel.Methods().Where(m => m.Name == flow).ToArray();
			Assert.True(dm.Length == 1, $"Expected one {flow}, found {dm.Length}.");
			string dcode = string.Join(" ", dm[0].Method.ToString()
				.Split('\n')
				.Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
			int dapi = dcode.IndexOf("RemoveVolumeApiAsync", StringComparison.Ordinal);
			int ddp = dcode.IndexOf("RunDiskpartAsync", StringComparison.Ordinal);
			Assert.True(dapi >= 0, $"{flow} no longer goes through Windows' own partition API, which is the "
				+ "only engine measured to work on a virtual disk.");
			Assert.True(ddp >= 0, $"{flow} lost its diskpart fallback. Re-read this rule rather than leaving "
				+ "it passing over a scope that has moved.");
			Assert.True(dapi < ddp, $"{flow} tries diskpart before the API, which is how the tool came to do "
				+ "nothing at all on a virtual disk.");
			Assert.True(dcode.Contains("partsBefore = await PartitionCountAsync(", StringComparison.Ordinal)
				&& dcode.Contains("partsAfter = await PartitionCountAsync(", StringComparison.Ordinal),
				$"{flow} no longer counts the partitions before AND after. Both engines can refuse without "
				+ "saying so, and counting twice is the only thing that knows whether anything went.");
		}
		var hit = SourceModel.Methods().Where(m => m.Name == "ResizePartitionFlow").ToArray();
		Assert.True(hit.Length == 1, $"Expected one ResizePartitionFlow, found {hit.Length}.");
		// Comments stripped: a syntax node's ToString() carries them, and the comment that RECORDS this
		// measurement names `shrink querymax` itself - so an unfiltered check fails on its own explanation.
		string code = string.Join(" ", hit[0].Method.ToString()
			.Split('\n')
			.Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

		Assert.False(code.Contains("shrink querymax", StringComparison.Ordinal),
			"The shrink limit is being read from diskpart again. Measured: it answers 0 MB on a volume with "
				+ "622 MB of headroom, and that number goes straight into the prompt the person reads.");
		Assert.True(code.Contains("VolumeMinSizeBytesAsync", StringComparison.Ordinal),
			"The shrink limit no longer comes from Get-PartitionSupportedSize, so the max in the prompt is "
				+ "nobody's measurement.");

		int api = code.IndexOf("ResizeVolumeApiAsync", StringComparison.Ordinal);
		int dp = code.IndexOf("RunDiskpartAsync", StringComparison.Ordinal);
		Assert.True(api >= 0, "The resize no longer goes through Windows' own partition API, which is the only "
			+ "engine measured to work on a virtual disk.");
		Assert.True(dp >= 0, "The diskpart fallback is gone. Re-read this rule rather than leaving it passing "
			+ "over a scope that has moved.");
		Assert.True(api < dp, "diskpart is tried before the API. It refuses both directions on a virtual disk, "
			+ "so leading with it is how the tool came to do nothing at all there.");

		// The arbiter: the real size, read before AND after, whichever engine ran.
		//
		// By ROLE, not by count. "At least two calls to VolumeSizeBytesAsync" passed with the AFTER read
		// deleted, because the grow branch has one of its own: three minus one is still two. Each read is
		// named together with the variable it feeds, so removing either one is what fails.
		Assert.True(code.Contains("sizeBefore = await VolumeSizeBytesAsync(", StringComparison.Ordinal),
			"The baseline size is no longer read from the volume before the resize runs.");
		Assert.True(code.Contains("sizeAfter = await VolumeSizeBytesAsync(", StringComparison.Ordinal),
			"The size is no longer re-read AFTER the resize. Both engines can exit 0 (or throw) without saying "
				+ "whether anything moved, so measuring the volume again is the only thing that knows - and "
				+ "without it a no-op is reported as a green success.");
	}

}
