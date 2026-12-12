using System;

namespace DriveForge;

internal enum ChkdskOutcome
{
	/// <summary>Exit 0: no errors.</summary>
	Clean = 0,
	/// <summary>chkdsk could not lock the volume to check it online; it needs an offline check (next reboot).</summary>
	OfflineRequired = 1,
	/// <summary>A repair run found errors and fixed them (exit 1 with /r /x).</summary>
	Repaired = 2,
	/// <summary>Anything else: errors were found, or the drive was merely busy and chkdsk's English text was not recognised.</summary>
	Issues = 3,
}

/// <summary>
/// Turns a chkdsk run (exit code and console text) into one of four outcomes. This was inline in the scan flow, where
/// it could only be tested by running chkdsk; it is a pure function now.
///
/// What is locale-independent, and so relied on first: the exit code, and "this is the running system disk". What is
/// NOT: the English phrases below only add certainty on an English Windows. On a translated Windows they simply do
/// not match, a busy non-system drive then lands in <see cref="ChkdskOutcome.Issues"/>, and the window says so
/// honestly (the advice tells the user a busy drive can look like this, and the raw output is shown in their own
/// language). Pinned by ChkdskVerdictTests, including a German and a Romanian output that must NOT be classed as offline.
/// </summary>
internal static class ChkdskVerdict
{
	private static readonly string[] EnglishOfflineSignals =
	{
		"offline scan and fix", "snapshot error", "Shadow copying the specified volume is not supported",
		"Cannot lock current drive", "in use by another process", "schedule this volume to be checked",
	};

	internal static ChkdskOutcome Classify(int exitCode, string? output, bool repair, bool isSystemDisk)
	{
		if (exitCode == 0) return ChkdskOutcome.Clean;   // wins first: none of the text signals below may misroute a clean run
		string text = output ?? "";
		bool offlineRequired = isSystemDisk;   // the running system volume can never be locked for an online /r /x
		foreach (string signal in EnglishOfflineSignals)
			if (text.Contains(signal, StringComparison.OrdinalIgnoreCase)) { offlineRequired = true; break; }
		if (offlineRequired) return ChkdskOutcome.OfflineRequired;   // outranks "repaired": on the system disk exit 1 means "scheduled", not "fixed"
		if (repair && exitCode == 1) return ChkdskOutcome.Repaired;   // /scan alone never fixes anything, so only a repair run counts
		return ChkdskOutcome.Issues;
	}
}
