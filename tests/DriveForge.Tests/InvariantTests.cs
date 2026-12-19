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

/// <summary>
/// DriveForge's own correctness contracts — not generic lint. Each rule here encodes a bug class that has actually
/// bitten this codebase more than once: a flag raised and never lowered, a reentrancy guard that is read but never
/// armed, a destructive dialog whose default button erases a disk when you press Enter.
/// </summary>
public partial class InvariantTests
{
	/// <summary>
	/// Flags that must be lowered in a finally of the same method that raised them. Leaking one of these strands the
	/// UI (buttons dead for the rest of the session), or — for the progress flags — silently changes the maths of
	/// every later operation.
	/// </summary>
	private static readonly string[] PairedFlags =
	{
		"_progressFullRange", "_progressFixedTotal", "_toolOpStarting", "_startInProgress",
		"_cleanBusy", "_analyzerBusy", "_syncingDisk", "_suppressLineProgress",
		"_suppressRecoverSelUpdate", "_sleepReasserting", "_refreshOwnsBusy",
	};

	/// <summary>
	/// Deliberate, documented exceptions. Both are cross-method ownership hand-offs the code explains in a comment;
	/// see the notes on each. Keep this list SHORT — every entry is a place the rule cannot protect.
	/// </summary>
	private static readonly HashSet<(string Method, string Flag)> PairedFlagExemptions = new()
	{
		// Releases with a raw `isBusy = false` immediately before Application.Current.Shutdown(), deliberately
		// bypassing SetBusy so Window_Closing's "operation running?" modal cannot block an unattended run.
		("RunHeadlessCloneAsync", "isBusy"),
		// Re-asserts busy five times purely to repaint the status text; the single release is in the CALLER's
		// finally (ExportVhdx_Click), because busy must persist across the Hyper-V VM offer.
		("ExportBootableVhdxCoreAsync", "isBusy"),
	};

	/// <summary>
	/// RULE 5 — the source must stay parseable and the files must all be present. A trivial guard, but it turns a
	/// renamed/moved file into one clear failure instead of every other rule silently checking nothing.
	/// </summary>
	[Fact]
	public void AllSourceFilesAreFoundAndParse()
	{
		Assert.True(SourceModel.SourceFiles.Length >= 5,
			$"Expected the app's source files under {Mw.RepoRoot}DriveForge; found {SourceModel.SourceFiles.Length}");

		foreach (var (file, root) in SourceModel.Parsed)
		{
			Diagnostic[] errors = root.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
			Assert.True(errors.Length == 0, $"{System.IO.Path.GetFileName(file)} failed to parse: {errors.FirstOrDefault()}");
		}
	}

	/// <summary>
	/// RULE - how much room an image needs is one question with one answer, and the answer is not in a
	/// unit that excludes the drive people buy.
	///
	/// Met on hardware: a 60 GiB target refused with "The selected drive is too small for this. Needed:
	/// 64.0 GB / Selected drive: 60.0 GB". The refusal itself was exemplary - it ran before anything was
	/// touched and said so - but the number was wrong twice over.
	///
	/// Wrong as arithmetic: this app's "GB" is GiB, so 64 GB means 68.7e9 bytes, while a nominal 64 GB
	/// stick holds 64.0e9 = 59.6 GiB. Every 64 GB drive on the market was refused outright for a
	/// Windows-To-Go build - the commonest size bought for exactly this.
	///
	/// Wrong as a fact: measured the same afternoon, Windows 11 Pro 26H2 applied with Compact occupies
	/// 13.57 GB on the stick. 64 GiB is Microsoft's figure for system storage on a normal install.
	///
	/// And the flow already held a second, better answer to the same question - max(40 GiB, image * 3 +
	/// 8 GiB), with its reason written beside it - used a few lines later to size the Windows partition
	/// when a data partition is asked for. Two answers, 24 GiB apart, in one run. There is one now.
	/// </summary>
	[Fact]
	public void HowMuchRoomAnImageNeedsHasOneAnswer()
	{
		var est = SourceModel.Methods().Where(m => m.Name == "EstimateImagePayloadBytes").ToArray();
		Assert.True(est.Length == 1,
			$"expected one EstimateImagePayloadBytes - the single answer this rule is about - found {est.Length}.");

		// The floor has its own name and its own owner: it answers "how much room does an installed
		// Windows need to RUN", which is a different question from "how much does this image need to
		// land". Mixing them under one name is how the gate ended up quoting an install-media figure.
		var floorOwner = SourceModel.Methods().Where(m => m.Name == "MinimumWindowsTargetBytes").ToArray();
		Assert.True(floorOwner.Length == 1,
			$"expected one MinimumWindowsTargetBytes, found {floorOwner.Length}.");

		// Everyone who asks either question asks one of those two. All three of these answered it
		// themselves, and the third was found by this rule rather than by reading the flow.
		foreach (string asker in new[] { "EstimateRequiredBytes", "CreateWindowsToGoFromImageAsync",
				"FullRootPlanPartitionsAsync" })
		{
			var m = SourceModel.Methods().Where(x => x.Name == asker).ToArray();
			Assert.True(m.Length == 1, $"expected one {asker}, found {m.Length}");
			// An APEL, not a text match: Method.ToString() carries the comments too, and the comment beside
			// each of these call sites names the helper - so a text check passed on prose while the call had
			// been replaced by the arithmetic it exists to own. Found by mutation.
			var asked = m[0].Method.DescendantNodes().OfType<InvocationExpressionSyntax>()
				.Select(i => i.Expression.ToString())
				.Where(n => n.EndsWith("EstimateImagePayloadBytes", StringComparison.Ordinal)
					|| n.EndsWith("MinimumWindowsTargetBytes", StringComparison.Ordinal))
				.ToArray();
			Assert.True(asked.Length >= 1,
				$"{asker} works out how much room a Windows needs on its own again. That is how the gate came "
					+ "to demand 64 GiB while the partition sizer asked for 40 GiB in the same run.");
		}

		// No capacity requirement is a flat 64 GiB any more: in GiB that is 68.7e9 bytes, which no nominal
		// 64 GB drive can satisfy. Matched on the literal shape this file writes GiB with.
		string src = Mw.MainWindowSource;
		var flats = new List<string>();
		foreach (Match m in Regex.Matches(src, @"64L?\s*\*\s*1024L?\s*\*\s*1024L?\s*\*\s*1024L?"))
		{
			int lineStart = src.LastIndexOf('\n', m.Index) + 1;
			int lineEnd = src.IndexOf('\n', m.Index);
			string line = src.Substring(lineStart, (lineEnd < 0 ? src.Length : lineEnd) - lineStart);
			if (line.TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;   // prose about the rule
			flats.Add($"offset {m.Index}: {Trim120(line.Trim())}");
		}
		Assert.True(flats.Count == 0,
			"A capacity requirement is written as a flat 64 GiB. A nominal 64 GB drive is 59.6 GiB, so this "
			+ "refuses the drive size people buy for this job, and the number it prints is not what the image "
			+ "writes (measured: 13.57 GB):\n  " + string.Join("\n  ", flats));
	}

	/// <summary>
	/// A disk's new state is read back before it is announced - and read back for the thing claimed.
	///
	/// <summary>
	/// A disk's state is read back because the exit code is the only other thing there is.
	///
	/// Said carefully, because two earlier versions of this comment said it too strongly. Measured on
	/// real hardware, diskpart 10.0.26100.1150, every refusal that could be produced came back
	/// NON-zero and so threw before reaching any Done message: no usable space 0x8004240F,
	/// uninitialised disk 0x80042417, a fifth primary partition on an MBR table 0x80070057. There is
	/// no measured case on this build of diskpart declining something and reporting 0 - and the one
	/// cited for it in MainWindow.cs, `format fs=fat32` above 32 GB, turned out to SUCCEED when it
	/// was finally run.
	///
	/// What stands: the exit code is the only signal these flows get, the text that would say more is
	/// localized in sixteen of the seventeen languages, and CreateAndFormatAsync deliberately
	/// catches a diskpart failure and retries - so a flow can reach its ending having swallowed one.
	/// The Resize flow got there first and said it best: "the only locale-safe way to know whether
	/// anything actually changed is to compare the real volume size before/after".
	///
	/// So this rule is defence in depth, not the repair of a reproduced false success. Worth having
	/// at one query per destructive operation; worth describing accurately either way.
	[Fact]
	public void ADiskStateIsReadBackBeforeItIsAnnounced()
	{
		string[] drivers = { "RunDiskpartAsync", "CleanDiskAsync", "CreateAndFormatAsync" };

		// Each announcement, and the reading that has to stand behind it.
		var evidenceFor = new Dictionary<string, string[]>(StringComparer.Ordinal)
		{
			["PtResizeDone"] = new[] { "VolumeSizeBytesAsync" },
			["PtCreateDone"] = new[] { "PartitionCountAsync" },
			["PtDeleteDone"] = new[] { "PartitionCountAsync" },
			["PtConvertDone"] = new[] { "EnsureDiskPartitionStyleAsync" },
			["PtInitDone"] = new[] { "FileSystemsOnDiskAsync" },
			["MbFormatDone"] = new[] { "FileSystemsOnDiskAsync" },
			["PtQuickDone"] = new[] { "PartitionCountAsync", "FileSystemsOnDiskAsync" },
			["PtActiveDone"] = new[] { "PartitionIsActiveAsync" },
		};
		// Backed by a measurement of the work rather than a reading of the disk - see above.
		var measuredAsWork = new HashSet<string>(StringComparer.Ordinal)
			{ "MvDone", "SsdDone" };

		// The English block, read the way LocalizationTests reads it: the runtime object, not the source.
		var en = ((Dictionary<string, Dictionary<string, string>>)Mw.Field("Strings"))["en"];
		var missing = new List<string>();
		var unclassified = new List<string>();
		foreach (var (file, method, name) in SourceModel.Methods())
		{
			string code = method.ToString();
			if (name is "RunDiskpartAsync" or "CleanDiskAsync" or "CreateAndFormatAsync") continue;
			if (!drivers.Any(d => code.Contains(d + "("))) continue;

			var keys = Regex.Matches(code, @"L\(\s*""([A-Za-z0-9_]+)""")
				.Select(m => m.Groups[1].Value).Distinct().ToList();

			// Completeness: an announcement opening with "Done" has to be classified one way or the other, so a
			// new one cannot arrive unguarded.
			foreach (string key in keys)
			{
				if (!en.TryGetValue(key, out string? text)) continue;
				if (!text.TrimStart('\u2713', ' ').StartsWith("Done", StringComparison.Ordinal)) continue;
				if (evidenceFor.ContainsKey(key) || measuredAsWork.Contains(key)) continue;
				unclassified.Add($"{name} -> {key}: \"{text}\"");
			}

			foreach (string key in keys)
			{
				if (!evidenceFor.TryGetValue(key, out string[]? needed)) continue;
				string[] absent = needed.Where(r => !code.Contains(r + "(")).ToArray();
				if (absent.Length == 0) continue;
				missing.Add($"{SourceModel.Where(file, method)} {name}: announces {key} without "
					+ string.Join(" or ", absent));
			}
		}

		Assert.True(unclassified.Count == 0,
			"A diskpart flow announces something new. Say which it is - a state diskpart was asked for (add it"
				+ " to evidenceFor with the reading that proves it) or work the flow measured itself (add it to"
				+ " measuredAsWork, with the reason):\n  " + string.Join("\n  ", unclassified));
		Assert.True(missing.Count == 0,
			"diskpart's exit code does not reliably say whether it did the thing, so each of these"
				+ " announces a disk state without the reading that would show it happened:\n  "
				+ string.Join("\n  ", missing));
	}

	/// <summary>
	/// What counts as a read of a checkbox, in BOTH access forms: `X.IsChecked` is a
	/// MemberAccessExpression, `X?.IsChecked` is a ConditionalAccessExpression wrapping a
	/// MemberBindingExpression. Looking only at the first form has already cost this file one green rule
	/// over a live defect - the export and the clone were both written with the null-conditional form -
	/// and the lesson was then written down TWICE, in two rules with a copy of the test each. This is the
	/// one copy. Blinding it has to turn every rule that depends on it red.
	/// </summary>
	private static bool IsOptionRead(SyntaxNode n, out string box)
	{
		if (n is MemberAccessExpressionSyntax ma && ma.Name.Identifier.Text == "IsChecked")
		{ box = ma.Expression.ToString(); return true; }
		if (n is ConditionalAccessExpressionSyntax ca
			&& ca.WhenNotNull is MemberBindingExpressionSyntax mb && mb.Name.Identifier.Text == "IsChecked")
		{ box = ca.Expression.ToString(); return true; }
		box = "";
		return false;
	}

	/// <summary>Highest {N} in a format string, plus one. 0 when it has no placeholders.</summary>
	private static int HolesIn(string text)
	{
		int highest = -1;
		foreach (Match m in Regex.Matches(text, @"\{(\d+)"))
			highest = Math.Max(highest, int.Parse(m.Groups[1].Value));
		return highest + 1;
	}

	/// <summary>The English text of a key, or null when there is no such key.</summary>
	private static string? EnglishOf(string key)
	{
		var en = ((Dictionary<string, Dictionary<string, string>>)Mw.Field("Strings"))["en"];
		return en.TryGetValue(key, out string? v) ? v : null;
	}

	/// <summary>
	/// No shipped member is left with nobody calling it.
	///
	/// C# warns about an unused private field (CS0169) and says nothing at all about an unused private
	/// method, so dead code accumulates silently. One sweep found eighteen members across 225 lines,
	/// among them BuildCreateVhdxDiskpartScript - a builder of a destructive `create partition / format`
	/// script that nothing ran - and three tool-selector click handlers whose buttons had been taken out
	/// of the XAML. Removing five of them orphaned five more, so the sweep had to be repeated until a
	/// pass came up empty.
	///
	/// It matters beyond tidiness, and today is the evidence: both partition findings were unreachable
	/// branches. PtCreateFailed existed in seventeen languages and could not be reached, and the delete
	/// flow's unreachable branch pointed at PtResizeFailed - a message about RESIZING - for a failed
	/// deletion. Nobody had ever seen either, because nobody could.
	///
	/// A name mentioned anywhere else counts as used, including in a comment and including XAML
	/// (Click="Handler"), so a wired handler or a reflected helper is never flagged. That is deliberately
	/// loose: this rule should never be the reason a live member is deleted.
	/// </summary>
	[Fact]
	public void NoShippedMemberIsLeftWithNobodyCallingIt()
	{
		// Everything the project can refer to a name from.
		var blobs = new List<string>();
		foreach (string path in Directory.EnumerateFiles(Mw.RepoRoot, "*.*", SearchOption.AllDirectories))
		{
			string ext = Path.GetExtension(path);
			if (ext != ".cs" && ext != ".xaml") continue;
			string rel = Path.GetRelativePath(Mw.RepoRoot, path).Replace('\\', '/');
			if (rel.Contains("/bin/") || rel.Contains("/obj/") || rel.StartsWith("bin/")
				|| rel.StartsWith("obj/")) continue;
			blobs.Add(File.ReadAllText(path));
		}
		Assert.True(blobs.Count > 5,
			$"only {blobs.Count} source files found - the scan is not looking where it should.");

		var dead = new List<string>();
		foreach (var (file, method, name) in SourceModel.Methods())
		{
			if (name == "<anonymous>") continue;
			var mods = method.Modifiers.Select(m => m.Text).ToList();
			if (!mods.Contains("private") && !mods.Contains("internal")) continue;
			// A constructor is called by `new Type(...)`, which does not carry the member's name.
			if (method is ConstructorDeclarationSyntax) continue;

			int uses = blobs.Sum(b => Regex.Matches(b, @"\b" + Regex.Escape(name) + @"\b").Count);
			if (uses > 1) continue;
			dead.Add($"{SourceModel.Where(file, method)} {name}");
		}
		Assert.True(dead.Count == 0,
			"Nothing refers to these. Dead code is where a wrong thing hides unnoticed - delete them, then"
				+ " check again, because removing one orphans whatever only it called:\n  "
				+ string.Join("\n  ", dead));
	}

	/// <summary>The sentences the app is allowed to throw in English, by the method that throws them.
	///
	/// Every one of these is the output, the exit code or the missing artefact of an external tool -
	/// DISM, wimlib, VSS, bcdboot, Ventoy, the GPT writer, a child process - which is a diagnostic for a
	/// bug report, not advice a person can act on. ShowError now labels them in the user's own language
	/// ("Technical detail:") instead of letting them look like the app speaking.
	///
	/// Everything a person CAN act on went into the dictionary: the thirty keys this list is the
	/// complement of. A new English sentence in any other method, or one more in one of these, fails.
	/// </summary>
	private static readonly Dictionary<string, int> DiagnosticThrowers = new(StringComparer.Ordinal)
	{
		// An external tool's own diagnostic - its exit code, its stderr, or the artefact it failed to produce.
		// Translating DISM's or wimlib's output would be translating a label on top of English anyway, and the
		// text that matters for a bug report is the tool's, verbatim.
		// The command line's PowerShell reader: its text goes to the terminal as "Could not read the disks: ...", never
		// through ShowError, and a bug report needs the tool's own words (a start failure, a 60 second timeout).
		["ReadFromPowerShell"] = 2,
		["CreateWindowsToGoFromImageAsync"] = 1,
		["CreateShadowCopyAsync"] = 1,
		["GetDosDeviceTarget"] = 1,
		// 3 -> 4: the download is now checked against the SHA-256 its publisher publishes, and a mismatch
		// refuses the file. Same shape as its three neighbours here - an infrastructure failure of the
		// download itself, where the text that matters in a bug report is the two hashes, verbatim.
		["EnsureVentoyAsync"] = 4,
		["MultiBootFlowAsync"] = 1,
		["RunVentoyAsync"] = 1,
		["StreamCloneWithWimlibAsync"] = 4,
		["ExportBootableVhdxCoreAsync"] = 6,
		["RestoreWimToDriveAsync"] = 2,
		["RestoreVhdxToDriveAsync"] = 3,
		["FullRootCopyWindowsAsync"] = 1,
		["FullRootApplyRegistryAndUnattendAsync"] = 1,
		["RunProcessAsync"] = 1,
		["RunProcessCaptureAsync"] = 1,
		["RunProcessWithArgumentListAsync"] = 1,

		// Raw on-disk structures: an LBA, a VCN gap, a short read, a Win32 error from CreateFile. Nobody can act
		// on these except by sending them in, and the vocabulary ($DATA, $ATTRIBUTE_LIST, GPT entry table) has no
		// translation worth having. W is WriteGpt's local write helper.
		["ReadFull"] = 1,
		["ReadGpt"] = 1,
		["WriteGpt"] = 2,
		["W"] = 1,
		["RawWriteImageToDiskAsync"] = 2,
		["VerifyRawWrite"] = 2,
		["CopyStreamViaApi"] = 2,
		["WriteFileWithMeta"] = 3,
		["WriteNonResident"] = 2,
		["ParsePhysicalDriveNumber"] = 1,

		// Never reaches a dialog. EnableBitLockerAsync's three sentences go to the log - both call sites catch
		// it and the end-of-run report carries a translated warning. If that ever becomes something a user
		// reads, this list is where it shows up.
		//
		// RecoverOne used to be here on the same grounds - its refusal was counted as one failed file among
		// many - and that was the reason to rescue the sentence rather than record it: it carries the only
		// advice that can fix the row it came from. It throws NoRecoveryPayloadException(L("RfStNoPayload"))
		// now and the recovery writes it into that row's status. This rule is what noticed the entry had gone
		// stale, on the first run after the change.
		["EnableBitLockerAsync"] = 3,
	};

	/// <summary>The alternative messages one argument can produce: a conditional yields BOTH branches,
	/// recursively, and anything else yields itself. One exception object can carry two different sentences,
	/// and each has to answer for itself.</summary>
	private static IEnumerable<ExpressionSyntax> MessageAlternatives(ExpressionSyntax e) => e switch
	{
		ParenthesizedExpressionSyntax p => MessageAlternatives(p.Expression),
		ConditionalExpressionSyntax c => MessageAlternatives(c.WhenTrue).Concat(MessageAlternatives(c.WhenFalse)),
		_ => new[] { e },
	};

	/// <summary>The string-literal text in an expression: a literal, an interpolated string's text runs,
	/// or either side of a concatenation. Interpolation holes contribute nothing.</summary>
	private static string LiteralPartsOf(ExpressionSyntax e) => e switch
	{
		// Reached only for a conditional NESTED inside something else - `"a" + (c ? "b" : "d")` - because
		// MessageAlternatives flattens a top-level one before this is called.
		ConditionalExpressionSyntax cond => LiteralPartsOf(cond.WhenTrue) + " " + LiteralPartsOf(cond.WhenFalse),
		LiteralExpressionSyntax lit when lit.Token.IsKind(SyntaxKind.StringLiteralToken) => lit.Token.ValueText,
		InterpolatedStringExpressionSyntax interp => string.Concat(interp.Contents
			.OfType<InterpolatedStringTextSyntax>().Select(t => t.TextToken.ValueText)),
		BinaryExpressionSyntax bin when bin.IsKind(SyntaxKind.AddExpression) =>
			LiteralPartsOf(bin.Left) + " " + LiteralPartsOf(bin.Right),
		ParenthesizedExpressionSyntax p => LiteralPartsOf(p.Expression),
		_ => "",
	};

	/// <summary>Two runs of two or more letters, separated by something that is not a letter. A bare
	/// token ("NTFS", "RAW") is not a sentence and is not worth a translation key.</summary>
	private static bool ReadsAsASentence(string text) =>
		Regex.IsMatch(text, @"[A-Za-z]{2,}[^A-Za-z]+[A-Za-z]{2,}");

	private static string OwningMethodName(SyntaxNode node)
	{
		for (SyntaxNode n = node; n != null; n = n.Parent)
		{
			if (n is MethodDeclarationSyntax md) return md.Identifier.Text;
			if (n is LocalFunctionStatementSyntax lf) return lf.Identifier.Text;
			if (n is ConstructorDeclarationSyntax cd) return cd.Identifier.Text;
			if (n is AccessorDeclarationSyntax ad) return ad.Keyword.Text;
			// An expression-bodied PROPERTY is a method-like body too, and leaving it out answered
			// "<file scope>" for every expression in one — which is both wrong and, for a rule that keys
			// an allow-list off this name, quietly wrong. Found when the option-owner properties below
			// came back unattributed.
			if (n is PropertyDeclarationSyntax pd) return pd.Identifier.Text;
		}
		return "<file scope>";
	}

	/// <summary>Is this `new SomeException(...)` an argument of a ShowError call? ShowError prints
	/// ex.Message whether the exception was thrown or built on the spot.</summary>
	private static bool IsShowErrorArgument(SyntaxNode node)
	{
		for (SyntaxNode n = node; n != null; n = n.Parent)
		{
			if (n is InvocationExpressionSyntax inv)
				return (inv.Expression as IdentifierNameSyntax)?.Identifier.Text == "ShowError";
			if (n is BlockSyntax || n is StatementSyntax && n is not ExpressionStatementSyntax) return false;
		}
		return false;
	}

	private static string Trim120(string s)
	{
		string t = Regex.Replace(s, @"\s+", " ").Trim();
		return t.Length > 120 ? t.Substring(0, 120) : t;
	}

	private static ClassDeclarationSyntax? SessionClass(string name) =>
		SourceModel.Parsed.SelectMany(p => p.Root.DescendantNodes().OfType<ClassDeclarationSyntax>())
			.FirstOrDefault(c => c.Identifier.Text == name);

	/// <summary>
	/// Public instance members that could be written back from a file: fields that are neither const nor
	/// readonly, and properties that have a set accessor. A get-only member cannot be restored from a file, so
	/// it has to be derived from the ones that can - which is why leaving it out of a DTO is correct.
	/// </summary>
	private static IEnumerable<string> WritableMemberNames(ClassDeclarationSyntax c)
	{
		foreach (MemberDeclarationSyntax m in c.Members)
		{
			if (!m.Modifiers.Any(x => x.IsKind(SyntaxKind.PublicKeyword))) continue;
			if (m.Modifiers.Any(x => x.IsKind(SyntaxKind.StaticKeyword))) continue;
			if (m is FieldDeclarationSyntax f)
			{
				if (f.Modifiers.Any(x => x.IsKind(SyntaxKind.ConstKeyword) || x.IsKind(SyntaxKind.ReadOnlyKeyword))) continue;
				foreach (var v in f.Declaration.Variables) yield return v.Identifier.Text;
			}
			else if (m is PropertyDeclarationSyntax p
				&& p.AccessorList != null
				&& p.AccessorList.Accessors.Any(a => a.IsKind(SyntaxKind.SetAccessorDeclaration)))
				yield return p.Identifier.Text;
		}
	}

}
