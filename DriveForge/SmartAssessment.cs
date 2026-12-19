using System;
using System.Collections.Generic;
using System.Linq;

namespace DriveForge;

/// <summary>One reason behind a SMART verdict: a translation key and the numbers that fill it in.</summary>
internal sealed record SmartReason(string Key, object[] Args);

/// <summary>Level: 2 replace soon, 1 watch, 0 no failure signs, -1 not enough data (nothing read, or one counter).</summary>
internal sealed record SmartVerdict(int Level, IReadOnlyList<SmartReason> Reasons);

/// <summary>
/// The rules that turn a drive's reliability counters into "replace soon / watch / fine". They lived inside the
/// window, which reads them from translated report text; the command line reads the same counters as numbers and
/// must reach the same verdict, so the rules exist once, here, and each caller words the reasons in its own way.
///
/// A counter that was not read is passed as -1. Windows' per-disk reliability counters (uncorrectable errors, wear,
/// temperature) are the controller-independent signal that works on SATA, NVMe and many USB bridges, unlike raw ATA
/// attribute ids. Classic "reallocated sector count" is NOT exposed by MSFT_StorageReliabilityCounter on any bus, so
/// it is not attempted.
/// </summary>
internal static class SmartAssessment
{
	internal static SmartVerdict Evaluate(string rawHealth, string healthText,
		long readErrorsUncorrected, long writeErrorsUncorrected, long readErrorsTotal, long writeErrorsTotal, long wear, long temperature)
	{
		long ruc = readErrorsUncorrected, wuc = writeErrorsUncorrected, rtot = readErrorsTotal, wtot = writeErrorsTotal;
		// 64-bit all the way: a counter wider than int must not wrap into a small, plausible number.
		// A temperature of 0 is what a USB bridge with no sensor answers; no drive is at 0 C, so it is "not read".
		long temp = temperature <= 0 ? -1 : temperature;
		string h = (rawHealth ?? "").ToLowerInvariant();

		// A bad OS health label counts as data (it alone is enough to say "replace"), but a good one does not stand in
		// for counters that were never read: a drive that exposes none must not be painted green.
		bool badHealthLabel = h.Contains("unhealthy") || h.Contains("warn") || h.Contains("caution") || h.Contains("fail");
		bool anyData = ruc >= 0 || wuc >= 0 || rtot >= 0 || wtot >= 0 || wear >= 0 || temp >= 0 || badHealthLabel;
		var reasons = new List<SmartReason>();
		bool replace = false, watch = false;

		if (badHealthLabel) { replace = true; reasons.Add(new SmartReason("PredReasonHealth", new object[] { healthText })); }
		if (ruc > 0 || wuc > 0) { replace = true; reasons.Add(new SmartReason("PredReasonUncorrected", new object[] { Math.Max(ruc, 0), Math.Max(wuc, 0) })); }
		if (wear >= 90) { replace = true; reasons.Add(new SmartReason("PredReasonWear", new object[] { wear })); }
		else if (wear >= 70) { watch = true; reasons.Add(new SmartReason("PredReasonWear", new object[] { wear })); }
		if (!replace && (rtot > 100 || wtot > 100)) { watch = true; reasons.Add(new SmartReason("PredReasonErrors", new object[] { long.MaxValue - Math.Max(wtot, 0) < Math.Max(rtot, 0) ? long.MaxValue : Math.Max(rtot, 0) + Math.Max(wtot, 0) })); }
		if (temp >= 60) { watch = true; reasons.Add(new SmartReason("PredReasonTemp", new object[] { temp })); }

		if (!anyData) return new SmartVerdict(-1, reasons);
		// One counter that looks fine is not evidence of a healthy drive: a USB bridge or an odd controller that answers a
		// single number (usually wear or a temperature) says nothing about errors. Say "not enough data" rather than green.
		// A counter that raised a concern, or a bad health label, is still reported as it is.
		int counters = new[] { ruc, wuc, rtot, wtot, wear, temp }.Count(c => c >= 0);
		if (!replace && !watch && counters <= 1) return new SmartVerdict(-1, reasons);
		return new SmartVerdict(replace ? 2 : watch ? 1 : 0, reasons);
	}
}
