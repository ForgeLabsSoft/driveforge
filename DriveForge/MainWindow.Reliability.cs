using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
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

	// ---- Windows shutting down ------------------------------------------------------------------------------------

	private const int WM_QUERYENDSESSION = 0x0011;
	private bool _shutdownBlocked;

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool ShutdownBlockReasonCreate(IntPtr window, string reason);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool ShutdownBlockReasonDestroy(IntPtr window);

	/// <summary>The same test Window_Closing asks: something is running that a shutdown would cut in half.</summary>
	private bool BlocksShutdown() => !headlessRun && ((isBusy && !_refreshOwnsBusy) || _cleanBusy || _analyzerBusy);

	/// <summary>
	/// WPF answers a session end by shutting the application down unless it is cancelled, and the window has to
	/// answer no as well. It is advice to Windows, not a lock: the person can still choose to shut down anyway.
	/// </summary>
	private void SetupShutdownGuard()
	{
		if (Application.Current == null) return;
		Application.Current.SessionEnding += (_, e) => { if (BlocksShutdown()) e.Cancel = true; };
	}

	/// <summary>Puts the reason on Windows' shutdown screen while something runs, and takes it down after.</summary>
	private void UpdateShutdownBlock(bool running)
	{
		if (running == _shutdownBlocked) return;
		IntPtr window = new System.Windows.Interop.WindowInteropHelper(this).Handle;
		if (window == IntPtr.Zero) return;
		if (running) _shutdownBlocked = ShutdownBlockReasonCreate(window, L("ShutdownReason"));
		else { ShutdownBlockReasonDestroy(window); _shutdownBlocked = false; }
	}

	// ---- snapshots left behind ------------------------------------------------------------------------------------
	// The snapshot survives a reboot and is removed by the operation's own finally, which a power cut never reaches.
	// A note of each one is kept until it is gone, and the next start removes those whose owner is no longer running.
	// Only ids DriveForge itself wrote down are ever touched: restore points and other programs' copies are not.

	private static string SnapshotNoteFolder => Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveForge", "snapshots");

	private static void NoteSnapshot(string folder, string id)
	{
		if (!Guid.TryParse(id, out Guid guid)) return;
		try
		{
			using Process me = Process.GetCurrentProcess();
			Directory.CreateDirectory(folder);
			File.WriteAllText(Path.Combine(folder, guid.ToString("N") + ".snapshot"), $"{me.Id}|{me.StartTime.ToUniversalTime().Ticks}|{id}");
		}
		catch { /* no note means one snapshot that may need removing by hand, never a failed clone */ }
	}

	private static void ForgetSnapshot(string folder, string id)
	{
		if (Guid.TryParse(id, out Guid guid)) TryDeleteFile(Path.Combine(folder, guid.ToString("N") + ".snapshot"));
	}

	/// <summary>Ids whose owning process is gone. A process number alone is reused by Windows, so the start time
	/// has to match too. An unreadable note is skipped, and so is anything that is not a snapshot id.</summary>
	private static List<string> StrandedSnapshots(string folder, Func<int, long?> startTicksOf)
	{
		var stranded = new List<string>();
		if (!Directory.Exists(folder)) return stranded;
		foreach (string note in Directory.GetFiles(folder, "*.snapshot"))
		{
			try
			{
				string[] part = BoundedText.Read(note, 4096).Split('|');
				if (part.Length != 3 || !int.TryParse(part[0], out int pid) || !long.TryParse(part[1], out long ticks)
					|| !Guid.TryParse(part[2], out Guid noted)
					|| !string.Equals(Path.GetFileNameWithoutExtension(note), noted.ToString("N"), StringComparison.OrdinalIgnoreCase)) continue;   // a record not named for the snapshot it lists was not written by NoteSnapshot
				long? started = startTicksOf(pid);
				// Null means the process is confirmed gone. One that cannot be asked (access denied) proves nothing,
				// so its snapshot stays: a copy removed under a live clone would ruin it.
				if (started != UnknownProcess && started != ticks) stranded.Add(part[2]);
			}
			catch { }
		}
		return stranded;
	}

	/// <summary>Returned when Windows will not say whether a process is running.</summary>
	private const long UnknownProcess = -1;

	/// <summary>UTC ticks, so a changed time zone cannot make a running process look like another one.</summary>
	private static long? ProcessStartTicks(int pid)
	{
		try { using Process p = Process.GetProcessById(pid); return p.StartTime.ToUniversalTime().Ticks; }
		catch (ArgumentException) { return null; }          // no process has that number
		catch (InvalidOperationException) { return null; }  // it ended while being asked
		catch { return UnknownProcess; }
	}

	private async Task RemoveStrandedSnapshotsAsync()
	{
		if (!IsAdministrator()) return;
		try
		{
			foreach (string id in StrandedSnapshots(SnapshotNoteFolder, ProcessStartTicks))
			{
				Log("A snapshot from a run that did not finish is still on this PC - removing it: " + id);
				await DeleteShadowCopyAsync(id);
			}
		}
		catch (Exception ex) { Log("Could not remove a snapshot left by an earlier run: " + ex.Message); }
	}

	// ---- damaged source -------------------------------------------------------------------------------------------

	/// <summary>
	/// True when a failure means data could not be READ off a medium. Windows' wording is translated, so the
	/// decision rests on numbers: CRC (23), sector not found (27), device I/O (1117), wimlib's read error (50).
	/// </summary>
	private static bool IsUnreadableData(Exception? ex)
	{
		for (; ex != null; ex = ex.InnerException)
		{
			if (ex is IOException && (ex.HResult & 0xFFFF0000) == 0x80070000 && (ex.HResult & 0xFFFF) is 23 or 27 or 1117) return true;
			string text = ex.Message;
			if (text.Contains("0x80070017", StringComparison.OrdinalIgnoreCase) || text.Contains("0x8007045D", StringComparison.OrdinalIgnoreCase)
				|| text.Contains("cyclic redundancy", StringComparison.OrdinalIgnoreCase)) return true;
			if (text.Contains("dism", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(text, @"(exited with code|Error:)\s*(23|27|1117)\b")) return true;
			if (text.Contains("wimlib", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(text, @"exited with code\s*50\b")) return true;
		}
		return false;
	}

	/// <summary>What to say above the technical text, or nothing for any other failure.</summary>
	private static string UnreadableDataHint(Exception ex) =>
		IsUnreadableData(ex) ? Environment.NewLine + L("BadSectorsHint") + Environment.NewLine : "";
}
