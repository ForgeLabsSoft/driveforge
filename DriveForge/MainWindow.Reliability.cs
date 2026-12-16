using System;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace DriveForge;

public partial class MainWindow
{
	// ---- VSS snapshot: retry and explain --------------------------------------------------------------------------

	private const int SnapshotAttempts = 5;
	private const int SnapshotBusyCode = 9;   // Win32_ShadowCopy.Create: another snapshot is being created right now

	/// <summary>
	/// Runs the snapshot script. Windows allows one snapshot to be in creation at a time, so a backup tool or a
	/// restore point starting at the same moment used to fail the whole clone with a bare number.
	/// </summary>
	private static async Task<string> RunSnapshotScriptAsync(Func<Task<string>> create, Func<bool> stopped, Action<string> log, int delayMs = 15000)
	{
		for (int attempt = 1; ; attempt++)
		{
			try { return await create(); }
			catch (InvalidOperationException ex)
			{
				Match code = Regex.Match(ex.Message, @"VSS snapshot failed with code\s+(\d+)");
				if (!code.Success) throw;
				int number = int.Parse(code.Groups[1].Value);
				log("VSS: " + ex.Message.Trim());
				if (number != SnapshotBusyCode || attempt >= SnapshotAttempts)
					throw new UserFacingException(string.Format(L("ErrVss"), number, L(SnapshotReasonKey(number))));
				log($"VSS is busy with another snapshot - waiting, then trying again (try {attempt} of {SnapshotAttempts}).");
				for (int waited = 0; waited < delayMs && !stopped(); waited += 250) await Task.Delay(250);
				if (stopped()) throw new StoppedException(L("OpStopped"));
			}
		}
	}

	/// <summary>The return values of Win32_ShadowCopy.Create, in words.</summary>
	private static string SnapshotReasonKey(int code) => code switch
	{
		1 => "VssDenied",
		3 or 4 or 5 => "VssUnsupported",
		6 => "VssSpace",
		8 => "VssTooMany",
		9 => "VssBusy",
		10 or 11 or 12 => "VssProvider",
		_ => "VssOther",
	};

	// ---- battery ----------------------------------------------------------------------------------------------

	[StructLayout(LayoutKind.Sequential)]
	private struct SystemPowerStatus
	{
		public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
		public int BatteryLifeTime, BatteryFullLifeTime;
	}

	[DllImport("kernel32.dll")]
	private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

	/// <summary>Only a definite "unplugged" counts: a desktop, or a status Windows cannot read, warns about nothing.</summary>
	private static bool RunningOnBattery() => GetSystemPowerStatus(out SystemPowerStatus s) && s.ACLineStatus == 0;

	private static string BatteryWarning() => RunningOnBattery() ? "\n\n" + L("BatteryWarn") : "";
}
