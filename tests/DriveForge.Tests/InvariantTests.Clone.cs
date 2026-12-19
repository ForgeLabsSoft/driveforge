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

/// <summary>The Clone rules of the invariant suite; same class as InvariantTests, split by subject only.</summary>
public partial class InvariantTests
{
	/// <summary>
	/// RULE 6 — nothing may run bcdboot.exe except the one helper that turns its failure into a sentence.
	///
	/// bcdboot reports failure as an exit code plus sixty lines of BFSVC trace. Five flows called it and only
	/// ONE translated that: the other four — including BOTH restore paths, which is what someone runs standing in
	/// front of a PC that no longer starts — surfaced "bcdboot.exe exited with code 1". The failure is not
	/// hypothetical: on a machine whose antivirus refuses to mount a new boot store, bcdboot fails this way every
	/// time, against a freshly formatted partition. The next flow that needs a bootloader will copy whichever
	/// line it finds first, so make the wrong line impossible instead of hoping.
	/// </summary>
	[Fact]
	public void BcdbootIsOnlyEverRunThroughTheHelperThatExplainsItsFailure()
	{
		var offenders = new List<string>();
		foreach (var (file, root) in SourceModel.Parsed)
			foreach (InvocationExpressionSyntax call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
			{
				// A process launch naming bcdboot.exe as its executable argument.
				bool launchesBcdboot = call.ArgumentList.Arguments.Any(a =>
					a.Expression is LiteralExpressionSyntax lit
					&& lit.Token.ValueText.Equals("bcdboot.exe", StringComparison.OrdinalIgnoreCase));
				if (!launchesBcdboot) continue;
				string owner = call.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "<none>";
				if (owner != "RunBcdbootAsync")
					offenders.Add($"{SourceModel.Where(file, call)} in {owner}()");
			}

		Assert.True(offenders.Count == 0,
			"bcdboot.exe is launched outside RunBcdbootAsync, so this flow will report its failure as a raw exit "
			+ "code and a BFSVC trace instead of saying the drive will not boot and why:" + Environment.NewLine
			+ string.Join(Environment.NewLine, offenders));

		// And the helper itself must still be there to route them through.
		Assert.True(SourceModel.Methods().Any(m => m.Name == "RunBcdbootAsync"),
			"RunBcdbootAsync is gone — every bootloader flow just lost its one explained failure path.");
	}

	/// <summary>
	/// The clone engine is cached in %LOCALAPPDATA%, which anything running as this user can write, and DriveForge
	/// starts it ELEVATED. Its two files are therefore pinned by SHA-256 in MainWindow.cs. This checks the pins
	/// against the archive actually embedded in the app, so that bumping wimlib without re-pinning fails here
	/// rather than on a user's machine, where the only symptom is a clone that refuses to start.
	/// </summary>
	[Fact]
	public void CloneEnginePinsMatchTheEmbeddedArchive()
	{
		string zipPath = System.IO.Path.Combine(Mw.RepoRoot, "DriveForge", "Resources", "wimlib-1.14.4-windows-x86_64-bin.zip");
		Assert.True(System.IO.File.Exists(zipPath), $"The embedded clone engine archive is missing: {zipPath}");

		string source = Mw.MainWindowSource;
		using var archive = System.IO.Compression.ZipFile.OpenRead(zipPath);

		foreach ((string constant, string entryName) in new[]
		{
			("WimlibImagexSha256", "wimlib-imagex.exe"),
			("WimlibDllSha256", "libwim-15.dll"),
		})
		{
			var match = System.Text.RegularExpressions.Regex.Match(
				source, constant + @"\s*=\s*""([0-9A-Fa-f]{64})""");
			Assert.True(match.Success, $"{constant} is gone from MainWindow.cs, or is no longer a 64-character SHA-256.");

			var entry = archive.GetEntry(entryName);
			Assert.True(entry != null, $"{entryName} is not at the root of the embedded archive any more.");

			string actual;
			using (var stream = entry!.Open())
			using (var sha = System.Security.Cryptography.SHA256.Create())
			{
				actual = Convert.ToHexString(sha.ComputeHash(stream));
			}

			Assert.True(string.Equals(actual, match.Groups[1].Value, StringComparison.OrdinalIgnoreCase),
				$"{constant} does not match {entryName} in the embedded archive." + Environment.NewLine +
				$"  pinned: {match.Groups[1].Value}" + Environment.NewLine +
				$"  actual: {actual}" + Environment.NewLine +
				"If wimlib was deliberately updated, re-pin both constants; never relax the check.");
		}
	}

	/// <summary>
	/// libwim-15.dll must stay pinned alongside the exe. wimlib-imagex.exe imports it, and Windows resolves an
	/// import from the executable's own directory first, so a check covering only the exe leaves an elevated code
	/// path open with nothing visibly wrong: the exe still matches its hash while the library beside it does not.
	/// </summary>
	[Fact]
	public void CloneEngineVerifiesItsLibraryAndNotOnlyItsExecutable()
	{
		string source = Mw.MainWindowSource;
		Assert.Contains("WimlibDllSha256", source);
		Assert.Contains("libwim-15.dll", source);
	}

	/// <summary>
	/// The engine must be found at a fixed path, never by scanning the cache folder for anything named
	/// wimlib-imagex.exe. That scan returned the first match in enumeration order, an order an attacker chooses by
	/// picking where to drop the file, and it is how an unprivileged program could get its own binary run as
	/// Administrator. Path.Combine only, so there is exactly one file the hash check can be talking about.
	/// </summary>
	[Fact]
	public void CloneEngineIsNeverLocatedByScanningItsFolder()
	{
		var method = SourceModel.Methods().FirstOrDefault(m => m.Name == "EnsureWimlibAsync");
		Assert.True(method.Method != null, "EnsureWimlibAsync is gone, and the clone engine's integrity check with it.");

		string body = method.Method.ToFullString();
		Assert.False(body.Contains("AllDirectories"),
			"EnsureWimlibAsync is scanning the tool folder again. Locate the engine with Path.Combine on a fixed " +
			"name, or the hash check guards one file while Windows executes another.");
		Assert.False(body.Contains("GetFiles("),
			"EnsureWimlibAsync is enumerating files to find the engine again. Use the fixed path.");
	}

	/// <summary>
	/// Verification has to read the file through a handle that denies writes and deletes, and that handle has to
	/// outlive the check - otherwise there is a gap between hashing the file and Windows executing it, which is the
	/// whole thing the pinning is for. FileShare.Read closes that gap; FileShare.ReadWrite would reopen it.
	/// </summary>
	[Fact]
	public void CloneEngineIsHeldAgainstModificationWhileItIsTrusted()
	{
		var method = SourceModel.Methods().FirstOrDefault(m => m.Name == "TryLockVerifiedWimlib");
		Assert.True(method.Method != null,
			"TryLockVerifiedWimlib is gone, so nothing holds the verified clone engine against replacement.");

		string body = method.Method.ToFullString();
		Assert.Contains("FileShare.Read", body);
		Assert.False(body.Contains("FileShare.ReadWrite") || body.Contains("FileShare.Write"),
			"The verified clone engine is shared with writers, so it can be swapped between the hash check and " +
			"CreateProcess. Only FileShare.Read belongs here.");
	}

	/// <summary>
	/// RULE - building one drive does not rewrite the HOST machine's disk policy.
	///
	/// SanPolicy (HKLM\...\Services\partmgr\Parameters) decides what Windows does with a disk it has just
	/// discovered. This app has a strong opinion about it and writes it into every image it builds: 4,
	/// "keep host disks offline", for a portable Windows, so the stick cannot auto-mount the internal disks
	/// of whatever PC it is plugged into; 1 for a normal internal install. It re-asserts the 4 in
	/// unattend.xml at every specialize pass and reports it to the person as a feature.
	///
	/// And the first line of BuildRealNtfsUsbLayoutDiskpartScript was `san policy=OnlineAll` - the same
	/// setting, value 1, written to the RUNNING machine, persistently, by three flows (the experimental
	/// full-root clone and two restore paths). Two things made that worse than untidy:
	///
	///   - it never did the job it looked like it was doing. The SAN policy governs disks discovered
	///     LATER; it does not bring the already-selected disk online. The script's own `assign letter=`
	///     lines were doing that work.
	///   - measured on the machine this was found on, which boots Windows from a USB SSD: SanPolicy=4 and
	///     the internal NVMe reported IsOffline=True, IsReadOnly=True. Building a stick would have set it
	///     to 1, and that portable Windows would then have auto-mounted the next PC's internal disks
	///     read-write - the exact hazard its own SanPolicy=4 exists to prevent, undone by the app that
	///     wrote it.
	///
	/// So: no diskpart script in this app sets the SAN policy, every SanPolicy write goes into a hive
	/// mounted from the TARGET (or into the target's unattend.xml), and the layout script brings its own
	/// disk online explicitly instead - which is what the other six places in the file already do.
	/// </summary>
	[Fact]
	public void BuildingOneDriveDoesNotRewriteTheHostsDiskPolicy()
	{
		string src = Mw.MainWindowSource;
		var problems = new List<string>();

		// Same comment/`rem` stripping as the convert rule above: this file carries prose that explains why
		// the policy must NOT be used, and naming the rule is not the same as breaking it.
		static bool IsProse(string src, int index)
		{
			int lineStart = src.LastIndexOf('\n', index) + 1;
			int lineEnd = src.IndexOf('\n', index);
			string line = src.Substring(lineStart, (lineEnd < 0 ? src.Length : lineEnd) - lineStart);
			string trimmed = line.TrimStart().TrimStart('"');
			return trimmed.StartsWith("//") || trimmed.StartsWith("///")
				|| trimmed.StartsWith("rem ", StringComparison.OrdinalIgnoreCase);
		}

		// --- no diskpart script sets the machine's SAN policy ---------------------------------------
		foreach (Match m in Regex.Matches(src, @"san\s+policy\s*=", RegexOptions.IgnoreCase))
		{
			if (IsProse(src, m.Index)) continue;
			problems.Add($"`{m.Value.Trim()}` at offset {m.Index}: this writes the PERSISTENT machine-wide "
				+ "SanPolicy of the host, which outlives the run and the reboot, and it does not bring the "
				+ "selected disk online either - the policy only governs disks discovered later. Use `online "
				+ "disk noerr` on the selected disk, as the rest of this file does.");
		}

		// --- every SanPolicy WRITE targets the TARGET, never the running machine ---------------------
		// A write, not a mention: this file also names SanPolicy=4 in a log line and in a report, and the
		// first version of this rule flagged both. The two forms that actually set it are a `reg.exe add
		// ... /v SanPolicy` and the <SanPolicy> element of the answer file; a read for the report is a third
		// form and is nobody's problem.
		int writes = 0;
		foreach (Match m in Regex.Matches(src, @"/v\s+SanPolicy"))
		{
			if (IsProse(src, m.Index)) continue;
			int lineStart = src.LastIndexOf('\n', m.Index) + 1;
			int lineEnd = src.IndexOf('\n', m.Index);
			string line = src.Substring(lineStart, (lineEnd < 0 ? src.Length : lineEnd) - lineStart).Trim();
			// The path has to come from a hive mounted off the target. Written against a live HKLM path it
			// changes what the HOST does with every disk it meets from then on.
			if (line.Contains("hiveRoot", StringComparison.Ordinal)) { writes++; continue; }
			problems.Add($"`{Trim120(line)}` at offset {m.Index}: a SanPolicy write must address a hive "
				+ "mounted from the target. Written against the live registry it changes what the HOST does "
				+ "with every disk it meets from then on.");
		}
		writes += Regex.Matches(src, @"<SanPolicy>\d+</SanPolicy>").Count;   // the target's answer file
		Assert.True(writes >= 4,
			$"Only {writes} SanPolicy write(s) into a target; there were four - the two hive branches "
			+ "(portable 4, internal install 1), the WinToGo re-assert, and the unattend.xml element. "
			+ "Re-read this rule rather than leaving it passing over a scope that has moved.");

		// --- and the layout script onlines its own disk, so dropping the policy loses nothing --------
		var layout = SourceModel.Methods()
			.Where(m => m.Name == "BuildRealNtfsUsbLayoutDiskpartScript").ToArray();
		Assert.True(layout.Length == 1,
			$"expected one BuildRealNtfsUsbLayoutDiskpartScript, found {layout.Length}");
		string layoutText = layout[0].Method.ToString();
		Assert.True(Regex.IsMatch(layoutText, @"""online disk noerr"""),
			"The layout script no longer brings its selected disk online. That is the per-disk replacement "
			+ "for the machine-wide SAN policy this rule forbids; without it, a target left offline by an "
			+ "OfflineAll host silently fails every line after `select`.");

		Assert.True(problems.Count == 0,
			"Something in this app writes the host machine's disk policy:\n  " + string.Join("\n  ", problems));
	}

	/// <summary>
	/// A key with placeholders is never shown without being formatted.
	///
	/// L("Key") on a key whose text contains {0} puts the braces on screen. It cannot throw and it cannot
	/// fail a build; it just reads as a bug to whoever sees it. The companion rule above catches the
	/// opposite mistake.
	///
	/// A bare L() whose result is handed to string.Format, or concatenated into one, is fine - that is
	/// the formatting happening one step later - so a lookup sitting inside a string.Format call anywhere
	/// up its ancestry is not counted.
	/// </summary>
	[Fact]
	public void AKeyWithPlaceholdersIsNeverShownRaw()
	{
		var raw = new List<string>();
		foreach (var (file, root) in SourceModel.Parsed)
		{
			foreach (var look in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
			{
				if ((look.Expression as IdentifierNameSyntax)?.Identifier.Text != "L") continue;
				var keys = Regex.Matches(look.ToString(), "\"([A-Za-z0-9_]+)\"")
					.Select(m => m.Groups[1].Value).Distinct().ToList();
				if (keys.Count == 0) continue;

				// Inside a string.Format anywhere above? Then it is being formatted.
				bool formatted = false;
				for (SyntaxNode? p = look.Parent; p != null; p = p.Parent)
				{
					if (p is InvocationExpressionSyntax inv
						&& inv.Expression is MemberAccessExpressionSyntax m2
						&& m2.Name.Identifier.Text == "Format"
						&& m2.Expression.ToString() is "string" or "String")
					{ formatted = true; break; }
				}
				if (formatted) continue;

				foreach (string key in keys)
				{
					string? text = EnglishOf(key);
					if (text == null || HolesIn(text) == 0) continue;
					int holes = HolesIn(text);
					raw.Add($"{SourceModel.Where(file, look)} {key}: {holes} placeholder(s), shown unformatted"
						+ $" - \"{text}\"");
				}
			}
		}
		Assert.True(raw.Count == 0,
			"These put a placeholder on screen instead of a value:\n  " + string.Join("\n  ", raw));
	}

	/// <summary>
	/// "Which connected disk does this schedule belong to?" is asked twice - by the unattended run and by the
	/// offer at startup - and a wrong answer to either one erases a drive. Measured: the offer asked it on its
	/// own, matching the friendly name ALONE with FirstOrDefault, and announced a 32 MB disk as "the drive your
	/// scheduled clone writes to" for a 1 GB schedule, pre-selected and one Yes away from being formatted.
	/// </summary>
	[Fact]
	public void BothPathsAskTheSameQuestionAboutWhichDriveIsScheduled()
	{
		string Body(string name)
		{
			var hit = SourceModel.Methods().Where(m => m.Name == name).ToArray();
			Assert.True(hit.Length == 1, $"Expected one {name}, found {hit.Length}.");
			// Comments stripped: they name the helper and the defect, so an unfiltered check passes on prose.
			return string.Join(" ", hit[0].Method.ToString()
				.Split('\n')
				.Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)
					&& !l.TrimStart().StartsWith("///", StringComparison.Ordinal)));
		}

		foreach (string flow in new[] { "TryGetAutoCloneRequest", "OfferScheduledCloneManualRunAsync" })
		{
			string body = Body(flow);
			Assert.True(body.Contains("ResolveScheduledTarget(", StringComparison.Ordinal),
				$"{flow} picks the scheduled drive its own way instead of through ResolveScheduledTarget. Two "
				+ "answers to one question is how this screen came to offer the wrong disk for erasing.");
			// `disks.` on purpose: TryGetAutoCloneRequest also uses FirstOrDefault to pick a command-line
			// ARGUMENT, which is harmless. What must never happen is picking a DISK that way.
			foreach (string grab in new[] { "disks.FirstOrDefault", "disks.First(" })
				Assert.False(body.Contains(grab, StringComparison.Ordinal),
					$"{flow} settles for the FIRST disk that looks right. When two drives share a name, that is "
					+ "a coin toss over which one gets erased - the resolver refuses instead, and must stay the "
					+ "only way in.");
		}

		string resolver = Body("ResolveScheduledTarget");
		foreach (string grab in new[] { "disks.FirstOrDefault", "disks.First(", ".FirstOrDefault()" })
			Assert.False(resolver.Contains(grab, StringComparison.Ordinal),
				"The resolver itself now takes the first match. It exists precisely to refuse an ambiguous target.");
		int sizeChecks = System.Text.RegularExpressions.Regex.Matches(resolver, "ScheduledSizeMatches\\(").Count;
		Assert.True(sizeChecks >= 2,
			$"Only {sizeChecks} of the resolver's two branches check the recorded size. The serial "
			+ "branch needs it too: card-reader controllers hand the same serial to different drives.");
	}

	/// <summary>REGRESSION - folders and links came out of the fast clone engine without their attributes.</summary>
	[Fact]
	public void TheRawCloneEngineAppliesAttributesToFoldersAndLinks()
	{
		foreach (string method in new[] { "RawNtfsWriteClone", "CreateReparse" })
			Assert.Contains(SourceModel.Calls(SourceModel.Methods().Single(m => m.Name == method).Method, "ApplyCloneAttributes"), _ => true);
	}

	/// <summary>
	/// Link permissions go through the handle of the link. SetFileSecurity follows a reparse point, so it must never
	/// be the thing that handles one.
	/// </summary>
	[Fact]
	public void LinkPermissionsNeverGoThroughAPathBasedCall()
	{
		var apply = SourceModel.Methods().Single(m => m.Name == "RawNtfsApplySecurity").Method;
		Assert.NotEmpty(SourceModel.Calls(apply, "ApplyLinkSecurity"));
		foreach (string name in new[] { "ApplyLinkSecurity", "SetSecurityOnLink" })
		{
			var body = SourceModel.Methods().Single(m => m.Name == name).Method;
			Assert.Empty(SourceModel.Calls(body, "SetFileSecurityW"));
			Assert.Empty(SourceModel.Calls(body, "ApplySecurity"));
		}
		Assert.Contains("FileFlagOpenReparsePoint", SourceModel.Methods().Single(m => m.Name == "SetSecurityOnLink").Method.ToString());
	}

	/// <summary>Only the clone to a USB / external disk hides the source PC's disks. Restores and exports do not.</summary>
	[Fact]
	public void OnlyThePortableCloneKeepsHostDisksOffline()
	{
		var asking = SourceModel.Methods()
			.SelectMany(m => SourceModel.Calls(m.Method, "ApplyPortableRegistrySettingsToRealCloneAsync"))
			.Where(c => c.ArgumentList.Arguments.Any(a => a.NameColon?.Name.Identifier.Text == "keepHostDisksOffline"))
			.ToList();
		Assert.Single(asking);
		Assert.Contains("keepHostDisksOffline: !st.OptInternalTarget", asking[0].ToString());
		Assert.NotEmpty(SourceModel.Calls(SourceModel.Methods().Single(m => m.Name == "ApplySystemPortableSettingsAsync").Method, "KeepHostDisksOfflineAsync"));
	}
}
