using System;

namespace DriveForge;

/// <summary>
/// The arithmetic behind the progress bar, apart from the window that shows it. Everything here is a pure function of
/// its arguments: no control, no timer, no field. The window reads its own fields, calls these, and draws the result,
/// so the numbers can be tested without building a window and a change to them cannot reach a process or a disk.
///
/// This is the first piece moved out of UpdateProgressStats; the rest of that method (speed window, ETA) still lives
/// in the window, and the reasons in its comments still apply to the callers.
/// </summary>
internal static class ProgressMath
{
	/// <summary>Where the bar sits when a data copy is the only thing running and no band was given: the copy fills 40-82%.</summary>
	internal const double DefaultBandLow = 40.0;
	internal const double DefaultBandHigh = 82.0;

	/// <summary>Once the copy is within this share of the estimate, the estimate is pushed ahead of it (see <see cref="InflatedTotal"/>).</summary>
	private const double InflateFrom = 0.97;
	private const double InflateFactor = 1.12;

	/// <summary>
	/// When the data copied has caught up with the estimated total, the estimate was too small (VSS and hard links make
	/// a volume bigger than its used size says), so the ceiling moves to 12% ahead of the copy.
	/// It does NOT move for a fixed total (a full-disk scan, where it would freeze the bar near 97%), when the byte
	/// counts come from the tool itself (they are exact), or at completion (done == total): inflating there once left
	/// a finished clone reading "100.0% (120.0 / 134.4 GiB)".
	/// </summary>
	internal static double InflatedTotal(double currentGiB, double totalGiB, bool fixedTotal, bool realByteProgress)
	{
		if (!fixedTotal && !realByteProgress && currentGiB >= totalGiB * InflateFrom && currentGiB < totalGiB)
			return currentGiB * InflateFactor;
		return totalGiB;
	}

	/// <summary>
	/// The bar position for <paramref name="currentGiB"/> of <paramref name="totalGiB"/> copied: inside the stage's own
	/// band when it has one, over the whole bar when the flow owns all of it, otherwise in the default 40-82% copy band.
	/// The caller only ever moves the bar forward, so a smaller value never pulls it back.
	/// </summary>
	internal static double BarTarget(double currentGiB, double totalGiB, (double Lo, double Hi)? band, bool fullRange)
	{
		double frac = Math.Min(1.0, currentGiB / totalGiB);
		if (band is { } b) return b.Lo + frac * (b.Hi - b.Lo);
		return fullRange ? frac * 100.0 : DefaultBandLow + frac * (DefaultBandHigh - DefaultBandLow);
	}
}
