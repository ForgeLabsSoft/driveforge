using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Buffers;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace DriveForge;

public partial class MainWindow
{
	private async Task RunProcessAsync(string fileName, string arguments, bool allowFailure = false)
	{
		ProcessResult processResult = await RunProcessInternalAsync(fileName, arguments);
		if (processResult.ExitCode != 0 && !allowFailure)
		{
			throw new InvalidOperationException($"{fileName} exited with code {processResult.ExitCode}.{Environment.NewLine}{processResult.Output}");
		}
	}

	// Robustly unload an offline registry hive.
	//
	// WHY THIS EXISTS: `reg unload` can fail transiently when antivirus / Windows Search /
	// the CLR still holds a handle on the freshly-loaded hive (very common with the large
	// SOFTWARE hive and per-user NTUSER.DAT). A FAILED unload silently DISCARDS every edit
	// made while the hive was loaded — the in-memory changes never reach the hive file on
	// the clone. This was the root cause of the missing first-boot RunOnce values: the
	// service (SYSTEM hive) happened to unload cleanly and persisted, while the SOFTWARE and
	// NTUSER.DAT RunOnce edits were lost because their unload silently failed.
	//
	// Returns true only when the hive was genuinely unloaded (edits committed to disk).
	private async Task<bool> UnloadRegistryHiveRobustAsync(string hiveRoot)
	{
		for (int attempt = 1; attempt <= 8; attempt++)
		{
			// Release any handle our own process might still hold on the hive (e.g. via a
			// finalizable RegistryKey) so reg.exe can take the exclusive lock it needs.
			GC.Collect();
			GC.WaitForPendingFinalizers();
			ProcessResult result = await RunProcessInternalAsync("reg.exe", "unload " + QuoteArgument(hiveRoot));
			if (result.ExitCode == 0)
			{
				return true;
			}
			// Back off to let the AV / Search indexer release its transient scan handle.
			await Task.Delay(400 * attempt);
		}
		return false;
	}

	private async Task<string> RunProcessCaptureAsync(string fileName, string arguments)
	{
		ProcessResult processResult = await RunProcessInternalAsync(fileName, arguments);
		if (processResult.ExitCode != 0)
		{
			throw new InvalidOperationException($"{fileName} exited with code {processResult.ExitCode}.{Environment.NewLine}{processResult.Output}");
		}
		return processResult.Output;
	}

	private async Task RunProcessWithArgumentListAsync(string fileName, IReadOnlyList<string> arguments, bool allowFailure = false)
	{
		ProcessResult processResult = await RunProcessWithArgumentListInternalAsync(fileName, arguments);
		if (processResult.ExitCode != 0 && !allowFailure)
		{
			throw new InvalidOperationException($"{fileName} exited with code {processResult.ExitCode}.{Environment.NewLine}{processResult.Output}");
		}
	}

	// Windows PowerShell writes redirected output in the OEM code page, while we read UTF-8: without this a volume
	// label, file name or path with accents arrives as '?' - and a garbled label was then written to the clone.
	private static string WithUtf8PowerShellOutput(string fileName, string arguments)
	{
		const string command = "-NoProfile -Command \"";
		return fileName == "powershell.exe" && arguments.StartsWith(command, StringComparison.Ordinal)
			? command + "[Console]::OutputEncoding=[Text.Encoding]::UTF8;" + arguments.Substring(command.Length)
			: arguments;
	}

	private Task<ProcessResult> RunProcessInternalAsync(string fileName, string arguments)
	{
		TaskCompletionSource<ProcessResult> completion = new TaskCompletionSource<ProcessResult>();
		StringBuilder output = new StringBuilder();
		bool processExited = false, completedOnce = false;
		bool outputClosed = false;
		bool errorClosed = false;
		int exitCode = -1;
		ProcessStartInfo startInfo = new ProcessStartInfo
		{
			FileName = ResolveSystemTool(fileName),   // absolute System32 path: a bare name lets CWD win the search
			Arguments = WithUtf8PowerShellOutput(fileName, arguments),
			WorkingDirectory = GetProcessWorkingDirectory(fileName),
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true,
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding = Encoding.UTF8
		};
		PrepareProcessEnvironment(startInfo);
		Process process = new Process
		{
			StartInfo = startInfo,
			EnableRaisingEvents = true
		};
		process.OutputDataReceived += delegate(object _, DataReceivedEventArgs e)
		{
			if (e.Data == null)
			{
				lock (completion) outputClosed = true;
				TryComplete();
			}
			else
			{
				AppendCapturedLine(output, e.Data);   // stdout and stderr arrive on two different pool threads
				QueueProcessLine(e.Data);
			}
		};
		process.ErrorDataReceived += delegate(object _, DataReceivedEventArgs e)
		{
			if (e.Data == null)
			{
				lock (completion) errorClosed = true;
				TryComplete();
			}
			else
			{
				AppendCapturedLine(output, e.Data);   // stdout and stderr arrive on two different pool threads
				QueueProcessLine(e.Data);
			}
		};
		process.Exited += delegate
		{
			exitCode = process.ExitCode;
			lock (completion) processExited = true;
			((DispatcherObject)this).Dispatcher.BeginInvoke((Action)delegate
			{
				Log($"{fileName} exited with code {exitCode}.");
			});
			TryComplete();
		};
		Log("> " + fileName + " " + arguments);
		lastProcessOutputUtc = DateTime.UtcNow;
		lastHeartbeatLogUtc = DateTime.UtcNow;
		process.Start();
		TrySetProcessPriority(process);
		activeProcess = process;
		process.BeginOutputReadLine();
		process.BeginErrorReadLine();
		return completion.Task;
		void TryComplete()
		{
			// The three flags are set on different threads, each followed by this check: without one lock around set and test, two of them can each
			// read the other's old value and neither completes, leaving the operation waiting for an exit it already had.
			bool ready;
			lock (completion) { ready = processExited && outputClosed && errorClosed && !completedOnce; if (ready) completedOnce = true; }
			if (ready)
			{
				if (ReferenceEquals(activeProcess, process))
				{
					activeProcess = null;
				}
				string captured; lock (output) captured = output.ToString();
				completion.TrySetResult(new ProcessResult(exitCode, captured));
				process.Dispose();
			}
		}
	}

	private Task<ProcessResult> RunProcessWithArgumentListInternalAsync(string fileName, IReadOnlyList<string> arguments)
	{
		TaskCompletionSource<ProcessResult> completion = new TaskCompletionSource<ProcessResult>();
		StringBuilder output = new StringBuilder();
		bool processExited = false, completedOnce = false;
		bool outputClosed = false;
		bool errorClosed = false;
		int exitCode = -1;
		ProcessStartInfo processStartInfo = new ProcessStartInfo
		{
			FileName = ResolveSystemTool(fileName),   // absolute System32 path: a bare name lets CWD win the search
			WorkingDirectory = GetProcessWorkingDirectory(fileName),
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true,
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding = Encoding.UTF8
		};
		PrepareProcessEnvironment(processStartInfo);
		foreach (string argument in arguments)
		{
			processStartInfo.ArgumentList.Add(argument);
		}
		Process process = new Process
		{
			StartInfo = processStartInfo,
			EnableRaisingEvents = true
		};
		process.OutputDataReceived += delegate(object _, DataReceivedEventArgs e)
		{
			if (e.Data == null)
			{
				lock (completion) outputClosed = true;
				TryComplete();
			}
			else
			{
				AppendCapturedLine(output, e.Data);   // stdout and stderr arrive on two different pool threads
				QueueProcessLine(e.Data);
			}
		};
		process.ErrorDataReceived += delegate(object _, DataReceivedEventArgs e)
		{
			if (e.Data == null)
			{
				lock (completion) errorClosed = true;
				TryComplete();
			}
			else
			{
				AppendCapturedLine(output, e.Data);   // stdout and stderr arrive on two different pool threads
				QueueProcessLine(e.Data);
			}
		};
		process.Exited += delegate
		{
			exitCode = process.ExitCode;
			lock (completion) processExited = true;
			((DispatcherObject)this).Dispatcher.BeginInvoke((Action)delegate
			{
				Log($"{fileName} exited with code {exitCode}.");
			});
			TryComplete();
		};
		Log("> " + fileName + " " + string.Join(" ", arguments.Select(QuoteForLog)));
		lastProcessOutputUtc = DateTime.UtcNow;
		lastHeartbeatLogUtc = DateTime.UtcNow;
		process.Start();
		TrySetProcessPriority(process);
		activeProcess = process;
		process.BeginOutputReadLine();
		process.BeginErrorReadLine();
		return completion.Task;
		void TryComplete()
		{
			// The three flags are set on different threads, each followed by this check: without one lock around set and test, two of them can each
			// read the other's old value and neither completes, leaving the operation waiting for an exit it already had.
			bool ready;
			lock (completion) { ready = processExited && outputClosed && errorClosed && !completedOnce; if (ready) completedOnce = true; }
			if (ready)
			{
				if (ReferenceEquals(activeProcess, process))
				{
					activeProcess = null;
				}
				process.Dispose();
				string captured; lock (output) captured = output.ToString();
				completion.TrySetResult(new ProcessResult(exitCode, captured));
			}
		}
	}

	private static string QuoteForLog(string argument)
	{
		if (!argument.Any(char.IsWhiteSpace))
		{
			return argument;
		}
		return QuoteArgument(argument);
	}

	private static void TrySetProcessPriority(Process process)
	{
		try
		{
			process.PriorityClass = ProcessPriorityClass.AboveNormal;
		}
		catch
		{
		}
	}

	// powershell.exe is the one Windows tool that does not live directly in System32.
	private static readonly Dictionary<string, string> SystemToolSubPath = new(StringComparer.OrdinalIgnoreCase)
	{
		["powershell.exe"] = @"WindowsPowerShell\v1.0\powershell.exe",
		["explorer.exe"] = @"..\explorer.exe",
	};

	/// <summary>
	/// Resolves a Windows-shipped tool name to its absolute path under System32.
	/// </summary>
	/// <remarks>
	/// Passing a bare name like "diskpart.exe" makes CreateProcess search for it, and that search reaches the
	/// process's CURRENT DIRECTORY before %SystemRoot%\System32. DriveForge always runs elevated and its current
	/// directory is whatever a file dialog last left it as, so a file named diskpart.exe, reg.exe or powershell.exe
	/// dropped in the wrong folder would be executed WITH ADMINISTRATOR RIGHTS in place of the real tool — by an app
	/// whose whole job is repartitioning disks. Anything that already carries a directory (wimlib, Ventoy, a
	/// user-chosen exe) is returned untouched, and an unresolvable name falls back to the original rather than
	/// breaking a machine where the tool lives somewhere unusual.
	/// </remarks>
	private static string ResolveSystemTool(string fileName)
	{
		if (string.IsNullOrEmpty(fileName) || fileName.IndexOfAny(new[] { '\\', '/' }) >= 0) return fileName;
		string systemDir = Environment.SystemDirectory;
		if (string.IsNullOrEmpty(systemDir)) return fileName;
		string relative = SystemToolSubPath.TryGetValue(fileName, out string? mapped) ? mapped : fileName;
		string full = Path.Combine(systemDir, relative);
		return File.Exists(full) ? full : fileName;
	}

	private static string GetProcessWorkingDirectory(string fileName)
	{
		string? directoryName = Path.GetDirectoryName(fileName);
		if (!string.IsNullOrWhiteSpace(directoryName) && Directory.Exists(directoryName))
		{
			return directoryName;
		}
		return Environment.CurrentDirectory;
	}

	private static void PrepareProcessEnvironment(ProcessStartInfo startInfo)
	{
		string? directoryName = Path.GetDirectoryName(startInfo.FileName);
		if (string.IsNullOrWhiteSpace(directoryName) || !Directory.Exists(directoryName))
		{
			return;
		}

		string currentPath = startInfo.Environment.TryGetValue("PATH", out string? path)
			? path ?? string.Empty
			: Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

		startInfo.Environment["PATH"] = directoryName + ";" + currentPath;
	}

	private void TrackProgressFromOutput(string line)
	{
		// wimlib apply reports the bytes it has written out of the real total, also when it reads from a pipe.
		if (TrackExtractedBytes(line)) return;
		// During the streaming clone the poller owns the bar/byte counter for the WRITE phase. But the first
		// minutes are wimlib SCANNING the source (building the file list) — nothing is written yet, so the
		// poller stays flat and the bar would look frozen. Surface only the scan progress here (not the
		// interleaved apply/% lines that used to make the bar bounce).
		if (_suppressLineProgress)
		{
			var sc = Regex.Match(line, @"(?<value>\d+(?:\.\d+)?)\s*(?<unit>GiB|MiB)\s+scanned", RegexOptions.IgnoreCase);
			if (sc.Success && progressDoneGiB < 0.3)
			{
				double g = ConvertToGiB(sc.Groups["value"].Value, sc.Groups["unit"].Value);
				double frac = progressTotalGiB > 0.5 ? Math.Min(1.0, g / progressTotalGiB) : 0.0;
				double target = 5.0 + frac * 33.0; // 5%..38% band while scanning
				if (target > ProgressBar.Value) ProgressBar.Value = target;
				StatusText.Text = string.Format(L("SxScanIndex"), g.ToString("F1"));
				ProgressPercentText.Text = $"{ProgressBar.Value:F0}%";
			}
			return;
		}
		Match creatingFiles = Regex.Match(line, @"Creating files:\s+\d+\s+of\s+\d+\s+\((?<percent>\d+(?:\.\d+)?)%\)", RegexOptions.IgnoreCase);
		if (creatingFiles.Success && double.TryParse(creatingFiles.Groups["percent"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double createPercent))
		{
			ProgressBar.Value = Math.Max(22.0, Math.Min(40.0, 22.0 + createPercent / 100.0 * 18.0));
			UpdateProgressStats();
			return;
		}
		// wimlib verify: "Verifying file data: 12 GiB of 169 GiB (7%) done". Real bytes, so the stats line gets a real speed and
		// "Remaining". It must NOT fall through to the generic "N%" rule below, which maps 0-100% onto the 20..82 bar band and
		// walked the bar up to 82% during a pre-write verify before the next stage sent it back to 10%. The bar moves only inside
		// _progressBand; with none set (a verify inside a flow that did not give one) it stays where it is.
		// An image with integrity info is verified in TWO passes, each counting from zero: first 'Verifying integrity of "<file>":
		// X MiB of Y MiB' over the compressed file, then 'Verifying file data:' over the uncompressed content. They are joined
		// into one rising number (pass 2 starts where pass 1 ended), so the bar, the speed window and the remaining time never
		// see a drop. During pass 1 the second total is not known yet: the caller's _verifyExpectedGiB, else 1.3x the first.
		// wimlib split: "Splitting WIM: 3 GiB of 5 GiB (60%) written". The progress of ONE preparation step, not of the whole task: the generic
		// "N%" rule below would have walked the bar to 82% before anything was confirmed or written. The bar stays where the flow put it.
		if (line.StartsWith("Splitting WIM", StringComparison.OrdinalIgnoreCase)) return;
		Match verifying = Regex.Match(line, @"Verifying (?<kind>file data|integrity of ""[^""]*""):\s+(?<done>\d+(?:\.\d+)?)\s*(?<doneUnit>GiB|MiB|KiB)\s+of\s+(?<total>\d+(?:\.\d+)?)\s*(?<totalUnit>GiB|MiB|KiB)", RegexOptions.IgnoreCase);
		if (verifying.Success)
		{
			double vDone = ConvertToGiB(verifying.Groups["done"].Value, verifying.Groups["doneUnit"].Value);
			double vTotal = ConvertToGiB(verifying.Groups["total"].Value, verifying.Groups["totalUnit"].Value);
			if (verifying.Groups["kind"].Value.StartsWith("integrity", StringComparison.OrdinalIgnoreCase))
			{
				_verifyIntegrityGiB = vTotal;
				progressDoneGiB = vDone;
				progressTotalGiB = Math.Max(0.5, vTotal + (_verifyExpectedGiB > 0.0 ? _verifyExpectedGiB : vTotal * 1.3));
			}
			else
			{
				progressDoneGiB = _verifyIntegrityGiB + vDone;
				progressTotalGiB = Math.Max(0.5, _verifyIntegrityGiB + vTotal);
			}
			_verifyPassDoneGiB = vDone; _verifyPassTotalGiB = vTotal;
			_checkingBytes = true;
			_progressBand ??= (ProgressBar.Value, ProgressBar.Value);
			UpdateProgressStats();
			return;
		}
		Match archiving = Regex.Match(line, @"Archiving file data:\s+(?<done>\d+(?:\.\d+)?)\s*(?<doneUnit>GiB|MiB)\s+of\s+(?<total>\d+(?:\.\d+)?)\s*(?<totalUnit>GiB|MiB)", RegexOptions.IgnoreCase);
		if (archiving.Success)
		{
			progressDoneGiB = ConvertToGiB(archiving.Groups["done"].Value, archiving.Groups["doneUnit"].Value);
			// Use the REAL total wimlib reports for this image (not the inflated pre-scan estimate), so the
			// "Remaining" time and the bar reflect the actual bytes left, not a guess.
			progressTotalGiB = ConvertToGiB(archiving.Groups["total"].Value, archiving.Groups["totalUnit"].Value);
			double dataPercent = progressDoneGiB / Math.Max(progressTotalGiB, 1.0);
			var (lo, hi) = _progressBand ?? (40.0, 82.0);
			ProgressBar.Value = Math.Max(ProgressBar.Value, lo + Math.Min(1.0, dataPercent) * (hi - lo));
			UpdateProgressStats();
			return;
		}
		// Closing step of a capture: its own 0-100 % must not be read as the progress of the whole operation.
		if (line.StartsWith("Calculating integrity table", StringComparison.OrdinalIgnoreCase) || line.StartsWith("Applying metadata", StringComparison.OrdinalIgnoreCase)) return;
		Match scanned = Regex.Match(line, @"(?<value>\d+(?:\.\d+)?)\s*(?<unit>GiB|MiB)\s+scanned", RegexOptions.IgnoreCase);
		if (scanned.Success)
		{
			double scannedGiB = ConvertToGiB(scanned.Groups["value"].Value, scanned.Groups["unit"].Value);
			ProgressBar.Value = Math.Max(18.0, Math.Min(22.0, 18.0 + scannedGiB / Math.Max(progressTotalGiB, 1.0) * 4.0));
			UpdateProgressStats();
			return;
		}
		Match applied = Regex.Match(line, @"(?<percent>\d+(?:\.\d+)?)\s*%", RegexOptions.IgnoreCase);
		if (applied.Success && double.TryParse(applied.Groups["percent"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double percent))
		{
			ProgressBar.Value = Math.Max(20.0, Math.Min(82.0, percent));
			UpdateProgressStats();
		}
	}

	private bool TrackExtractedBytes(string line)
	{
		Match m = Regex.Match(line, @"Extracting file data:\s+(?<done>\d+(?:\.\d+)?)\s*(?<doneUnit>GiB|MiB|KiB)\s+of\s+(?<total>\d+(?:\.\d+)?)\s*(?<totalUnit>GiB|MiB|KiB)", RegexOptions.IgnoreCase);
		if (!m.Success) return false;
		if (!_realByteProgress) { _realByteProgress = true; _speedWindow.Clear(); progressSpeedMb = 0.0; }
		progressDoneGiB = ConvertToGiB(m.Groups["done"].Value, m.Groups["doneUnit"].Value);
		progressTotalGiB = ConvertToGiB(m.Groups["total"].Value, m.Groups["totalUnit"].Value);
		_progressBand ??= (ProgressBar.Value, Math.Max(ProgressBar.Value, 82.0));
		UpdateProgressStats();
		return true;
	}

	private static double ConvertToGiB(string value, string unit)
	{
		if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
		{
			return 0.0;
		}
		if (unit.Equals("KiB", StringComparison.OrdinalIgnoreCase)) return number / 1048576.0;
		return unit.Equals("MiB", StringComparison.OrdinalIgnoreCase) ? number / 1024.0 : number;
	}

	// "hh\:mm\:ss" renders the hours-WITHIN-THE-DAY component, not the total: past 24 h it silently wraps, so a
	// 29-hour ETA printed as "05:07:38" and the Elapsed clock reset to zero once a day. Multi-pass wipes reach that
	// easily (a 3-pass wipe of a 1 TB drive over USB 2.0 is well over a day; Gutmann's 35 passes far more), so show
	// the day count as soon as there is one.
	private static string FormatDuration(TimeSpan t)
	{
		if (t < TimeSpan.Zero) t = TimeSpan.Zero;
		return t.Days > 0 ? t.ToString(@"d\.hh\:mm\:ss") : t.ToString(@"hh\:mm\:ss");
	}

	// Return the WHOLE progress row to a clean idle state. Several flows used to zero ProgressBar.Value alone, which
	// left the big "NN%" label and the stats line frozen on whatever the last timer tick sampled — an empty bar
	// sitting next to "86%" and "Progress: 85.7% …" long after the operation had finished.
	private void ResetProgressWidgets()
	{
		ProgressBar.IsIndeterminate = false;
		ProgressBar.Value = 0.0;
		if (ProgressPercentText != null) ProgressPercentText.Text = "0%";
		if (ProgressStatsText != null)
			ProgressStatsText.Text = string.Format(L("ProgStats"), "0.0", "", FormatDuration(operationStopwatch.Elapsed), "--:--:--");
		// Clear the Windows taskbar overlay too. SetBusy normally owns it, but the two analyzer flows flip `isBusy`
		// directly instead of calling SetBusy, so their taskbar bar kept scrolling after the scan had finished.
		if (TaskbarInfo != null) TaskbarInfo.ProgressState = System.Windows.Shell.TaskbarItemProgressState.None;
	}

	// How fast the BAR has really been moving over the last SpeedWindowSeconds, in percent per second (0 = not moving).
	// The old fallback extrapolated elapsed x (100 - p) / p, which treats every percentage as time-proportional. It is not:
	// stages sit on fixed values (verifying an image held the bar on 20% for 16 minutes and quoted "Remaining 03:36" from
	// the first minute). A bar that is not moving has no estimate, and a stage change (SetStage) empties the window so a
	// jump between stages is never read as speed.
	private readonly Queue<(DateTime Time, double Percent)> _barWindow = new Queue<(DateTime Time, double Percent)>();
	private double _barLastPercent;

	private double BarPercentPerSecond(DateTime nowUtc, double percent)
	{
		if (_barWindow.Count > 0 && percent < _barLastPercent - 0.01) _barWindow.Clear();   // the bar started over: a new operation
		_barLastPercent = percent;
		_barWindow.Enqueue((nowUtc, percent));
		while (_barWindow.Count > 1 && (nowUtc - _barWindow.Peek().Time).TotalSeconds > SpeedWindowSeconds) _barWindow.Dequeue();
		var oldest = _barWindow.Peek();
		double span = (nowUtc - oldest.Time).TotalSeconds;
		return span >= 10.0 && percent - oldest.Percent > 0.05 ? (percent - oldest.Percent) / span : 0.0;
	}

	private void UpdateProgressStats()
	{
		_progressRowIsXamlDefault = false;
		TimeSpan elapsed = operationStopwatch.Elapsed;
		// Indeterminate operations (no measurable %, e.g. file-system scan or FFU apply): show a ticking
		// Elapsed clock with "—%" instead of a misleading fixed percentage, and skip the byte/ETA maths.
		if (ProgressBar.IsIndeterminate)
		{
			ProgressStatsText.Text = string.Format(L("ProgStats"), "—", "", FormatDuration(elapsed), "--:--:--");
			ProgressPercentText.Text = "";
			if (TaskbarInfo != null)
				TaskbarInfo.ProgressState = isBusy ? System.Windows.Shell.TaskbarItemProgressState.Indeterminate : System.Windows.Shell.TaskbarItemProgressState.None;
			return;
		}
		double currentGiB = progressDoneGiB;
		// Snapshot the total BEFORE the block below, which may inflate it by 12%. The ETA must be computed against
		// the total as it stood on entry: at a completion call (the caller has just pinned done = total) inflating
		// first would make `progressTotalGiB > currentGiB` true again and quote a remaining time — several minutes
		// of phantom work — for an operation that has already finished.
		double totalBeforeBar = progressTotalGiB;

		// Drive the ProgressBar from byte progress when a data copy is active.
		// Maps 0–100% data fraction to the 40%–82% bar band (pre/post phases use 0–40 and 82–100).
		// Only advances the bar, never retreats, so pre-copy phase values are not reset.
		// Threshold of 0.3 GiB: a freshly-formatted NTFS target already reports ~0.1 GiB used (MFT/metadata),
		// which is NOT copied data. Don't jump the bar to the 40% write-band until real writing has begun.
		// MUST run BEFORE `percent` is read below: `percent` (and therefore the "N%" label, the stats line and
		// the taskbar) is derived from ProgressBar.Value, so computing it first left every one of them showing
		// the PREVIOUS tick's value. Invisible during a long operation that ticks every ~500 ms, but an op that
		// finishes inside a single tick (e.g. a Quick wipe: bar jumps from the 2% prep stage straight to done)
		// left the label frozen at the stale pre-jump percentage while the bar itself was full.
		if (currentGiB > 0.3 && progressTotalGiB > 0.5 && isBusy)
		{
			// Expand total estimate if actuals exceed projection (VSS/hardlink inflation) — but NOT for a fixed-total
			// op like a full-disk deep scan, where inflating would freeze the bar near 97%.
			// `currentGiB < progressTotalGiB` distinguishes mid-copy from COMPLETION. Mid-copy the ceiling always stays
			// ahead (it is pushed to current*1.12 from 97% on), so `current == total` is only ever reached when a
			// handler deliberately pins `progressDoneGiB = progressTotalGiB` to say "finished". Inflating there
			// permanently corrupted the field — the bar could not reach 100%, and any SECOND UpdateProgressStats call
			// (StartButton's finally, backup's own repaint) then read the already-inflated total and rendered a
			// completed clone as "100.0% (120.0 / 134.4 GiB)".
			// The arithmetic lives in ProgressMath (tested without a window); the reasons above still apply to it.
			progressTotalGiB = ProgressMath.InflatedTotal(currentGiB, progressTotalGiB, _progressFixedTotal, _realByteProgress);
			double barTarget = ProgressMath.BarTarget(currentGiB, progressTotalGiB, _progressBand, _progressFullRange);
			if (barTarget > ProgressBar.Value)
				ProgressBar.Value = barTarget;
		}

		double percent = Math.Max(0.0, Math.Min(100.0, ProgressBar.Value));

		// Sliding-window speed: push current sample, discard samples older than SpeedWindowSeconds,
		// then derive MB/s from (newest - oldest) in the surviving window.
		// This gives a stable 30-second trailing average that tracks real speed changes
		// (e.g. USB throttling mid-clone) without EWA lag or per-tick jitter.
		DateTime nowUtc = DateTime.UtcNow;
		if (elapsed.TotalSeconds > 1.0 && currentGiB > 0.0)
		{
			_speedWindow.Enqueue((nowUtc, currentGiB));
			while (_speedWindow.Count > 1 && (nowUtc - _speedWindow.Peek().Time).TotalSeconds > SpeedWindowSeconds)
				_speedWindow.Dequeue();
			if (_speedWindow.Count >= 2)
			{
				var oldest = _speedWindow.Peek();
				double windowSec = Math.Max(0.5, (nowUtc - oldest.Time).TotalSeconds);
				double windowGiB = currentGiB - oldest.GiB;
				if (windowGiB > 0.0)
					progressSpeedMb = windowGiB * 1024.0 / windowSec;
				else
				{
					// Not one byte moved in the WHOLE window, so there is no current speed - and quoting a remaining
					// time from the last one there was is how a 74-minute clone ended by announcing "Remaining:
					// 06:47:35" two minutes before it finished. The copy was over; the run was applying ACLs, which
					// moves no data, so the trailing average had decayed to about 1 MB/s and the arithmetic did the
					// rest. Zeroing it drops UpdateProgressStats to its elapsed-versus-percent estimate, which for
					// that same sample says six minutes. It also makes the speed read "--" during a real stall,
					// which is the truth.
					progressSpeedMb = 0.0;
				}
			}
		}
		progressPrevGiB = currentGiB;
		double barSlope = BarPercentPerSecond(nowUtc, percent);   // sampled every call, so the window is warm when the byte branch has no answer

		string remaining = "--:--:--";
		// `_progressNoEta`: the caller is rendering the end state of an operation that has already stopped. Both
		// branches below would happily quote a time — the surface test stops at, say, 12% with a genuine read speed
		// behind it — and that string is then snapshotted and restored over the row SetBusy(false) blanks, so a dead
		// operation ends up advertising a countdown that never moves again.
		// `percent < 99.95`: a full bar means the operation is over, so nothing remains. Some flows pin the bar to 100
		// WITHOUT pinning done = total (Create-USB sizes its total as used x 1.25), and the speed sample never decays,
		// so the completed run advertised a couple more minutes of work beside its "your USB is ready" dialog.
		if (!_progressNoEta)
		{
			if (progressSpeedMb > 0.5 && totalBeforeBar > currentGiB && percent < 99.95)
			{
				double remainingSeconds = (totalBeforeBar - currentGiB) * 1024.0 / progressSpeedMb;
				remaining = FormatDuration(EstimateSpan(remainingSeconds));
			}
			else if (barSlope > 0.0 && percent < 99.0)
			{
				double remainingSeconds = (100.0 - percent) / barSlope;
				remaining = FormatDuration(EstimateSpan(remainingSeconds));
			}
		}

		// Show "X.X / Y.Y GiB" when a data copy is active — gives concrete progress context.
		// Uses the pre-inflation snapshot, like the ETA: on a completion call (done pinned to total) the block above
		// would otherwise have just pushed the ceiling 12% ahead, so every successful clone/backup/export ended on a
		// line like "100.0% (120.0 / 134.4 GiB)" — a total larger than anything that was ever copied.
		// The capacity test makes two passes over the same free space (write, then read back), so its bar total is
		// twice the drive. Say which pass it is in, against the size of ONE pass: "476.7 GiB" on a 238 GiB drive read
		// as the test checking more than the drive holds.
		string sizeInfo;
		if (_capacityPassGiB > 0.5 && currentGiB > 0.3)
		{
			bool reading = currentGiB > _capacityPassGiB;
			double passDone = Math.Min(_capacityPassGiB, reading ? currentGiB - _capacityPassGiB : currentGiB);
			sizeInfo = " (" + string.Format(L(reading ? "ProgSizeChecked" : "ProgSizeData"), passDone.ToString("F1"), _capacityPassGiB.ToString("F1")) + ")";
		}
		else if (_checkingBytes && _verifyPassTotalGiB > 0.5 && currentGiB > 0.3)
			// A wimlib verify is two passes joined into one rising number for the bar. The text names ONE pass, so a 95 GiB
			// backup does not read "checked: 140 of 161 GiB" (66 GiB of compressed file plus 95 GiB of content).
			sizeInfo = " (" + string.Format(L("ProgSizeChecked"), Math.Min(_verifyPassDoneGiB, _verifyPassTotalGiB).ToString("F1"), _verifyPassTotalGiB.ToString("F1")) + ")";
		else
			sizeInfo = totalBeforeBar > 0.5 && currentGiB > 0.3
				? " (" + string.Format(L(_checkingBytes ? "ProgSizeChecked" : "ProgSizeData"), currentGiB.ToString("F1"), totalBeforeBar.ToString("F1")) + ")"
				: string.Empty;

		// Show GB/s for fast drives (NVMe, USB4), plain MB/s otherwise
		string speedText = progressSpeedMb >= 1024.0
			? $"{progressSpeedMb / 1024.0:F2} GB/s"
			: progressSpeedMb > 0.5
				? $"{progressSpeedMb:F0} MB/s"
				: "--";

		ProgressStatsText.Text = string.Format(L("ProgStats"), percent.ToString("F1"), sizeInfo, FormatDuration(elapsed), remaining);
		ProgressPercentText.Text = $"{percent:F0}%";

		// Mirror progress onto the Windows taskbar icon (green bar, like a file copy).
		if (TaskbarInfo != null)
		{
			if (isBusy)
			{
				TaskbarInfo.ProgressState = isPaused
					? System.Windows.Shell.TaskbarItemProgressState.Paused
					: System.Windows.Shell.TaskbarItemProgressState.Normal;
				TaskbarInfo.ProgressValue = Math.Max(0.0, Math.Min(1.0, percent / 100.0));
			}
			else
			{
				TaskbarInfo.ProgressState = System.Windows.Shell.TaskbarItemProgressState.None;
			}
		}
	}

	private void UpdateLongRunningHeartbeat()
	{
		if (!isBusy || activeProcess == null || isPaused || !operationStopwatch.IsRunning)
		{
			return;
		}
		DateTime now = DateTime.UtcNow;
		TimeSpan silentFor = now - lastProcessOutputUtc;
		if (silentFor.TotalSeconds < 45.0 || (now - lastHeartbeatLogUtc).TotalSeconds < 60.0)
		{
			return;
		}
		lastHeartbeatLogUtc = now;
		// Keep a quiet liveness mark in the log only — do not overwrite the on-screen status with a scary sentence.
		Log("Working…");
	}

	// What a child process prints is kept for the caller to read when it ends, and each line is also handed to the
	// window. Neither may grow without limit: a tool that prints ten million error lines used to be held in full
	// (gigabytes of text, plus one queued window callback per line) while it was still writing to a disk. The text
	// kept stops at 8M characters with a note, and at most 5,000 lines wait for the window at once; the rest are
	// still in the process's own output, not lost to the disk operation.
	private const int MaxCapturedOutputChars = 8 * 1024 * 1024;
	private const int MaxPendingProcessLines = 5000;
	private const string CapturedOutputCutNote = "[... further output was not kept ...]";
	private int _pendingProcessLines;

	private const int MaxCapturedLineChars = 64 * 1024;
	private static string CapLine(string line) =>
		line.Length <= MaxCapturedLineChars ? line
			: line.Substring(0, char.IsHighSurrogate(line[MaxCapturedLineChars - 1]) ? MaxCapturedLineChars - 1 : MaxCapturedLineChars) + " [... line cut ...]";

	private static void AppendCapturedLine(StringBuilder output, string line)
	{
		line = CapLine(line);   // one endless line must not be kept whole either
		lock (output)   // stdout and stderr call this from two pool threads
		{
			if (output.Length < MaxCapturedOutputChars) { output.AppendLine(line); return; }
			int n = CapturedOutputCutNote.Length;
			bool noted = output.Length >= n + 2;
			for (int i = 0; noted && i < n; i++) if (output[output.Length - 2 - n + i] != CapturedOutputCutNote[i]) noted = false;
			if (!noted) output.AppendLine(CapturedOutputCutNote);
		}
	}

	private void QueueProcessLine(string data)
	{
		data = CapLine(data);
		if (System.Threading.Interlocked.Increment(ref _pendingProcessLines) > MaxPendingProcessLines)
		{
			System.Threading.Interlocked.Decrement(ref _pendingProcessLines);
			return;
		}
		((DispatcherObject)this).Dispatcher.BeginInvoke((Action)delegate
		{
			System.Threading.Interlocked.Decrement(ref _pendingProcessLines);
			lastProcessOutputUtc = DateTime.UtcNow;
			try { TrackProgressFromOutput(data); } catch { }   // a line that cannot be understood must not take the window down
			LogProcessLine(data);
		});
	}

	// Seconds from an estimate that can be absurd (a total read from a child's output as 10^16 GiB): clamped to
	// 99 days, so TimeSpan.FromSeconds cannot throw and an unknown or NaN estimate reads as zero.
	private static TimeSpan EstimateSpan(double seconds)
		=> TimeSpan.FromSeconds(double.IsNaN(seconds) ? 0.0 : Math.Min(Math.Max(0.0, seconds), 99 * 86400.0));

	private async Task<IReadOnlyList<(int Pid, DateTime Start)>> GetProcessTreeIdsAsync(int rootPid)
		=> await Task.Run(() => BuildProcessTree(rootPid));

	// The processes under rootPid, each with the time it started. A process's recorded parent is only a number, and
	// Windows reuses numbers: a stranger whose old parent died and whose parent's number now belongs to our tool
	// would be listed as its child and suspended with it. A real child cannot be older than its parent, so one that
	// is, or whose start time cannot be read, is left out. The start time also travels with the entry, so Pause and
	// Resume can both check they are still talking to the same process.
	private static IReadOnlyList<(int Pid, DateTime Start)> BuildProcessTree(int rootPid)
	{
		var all = new Dictionary<int, (int Parent, DateTime Start)>();
		foreach (Process process in Process.GetProcesses())
		{
			using (process)
			{
				try { all[process.Id] = (GetParentProcessId(process.Id), process.StartTime.ToUniversalTime()); }
				catch { }   // gone already, or not ours to read: it cannot be shown to belong to the tree
			}
		}
		var children = all.Where(kv => kv.Value.Parent > 0).GroupBy(kv => kv.Value.Parent)
			.ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).ToList());
		var ids = new List<(int Pid, DateTime Start)>();
		var seen = new HashSet<int>();
		void AddTree(int pid)
		{
			if (!seen.Add(pid)) return;   // a reused PID can make the parent links circular
			ids.Add((pid, all[pid].Start));
			if (children.TryGetValue(pid, out List<int>? kids))
				foreach (int child in kids)
					if (all[child].Start >= all[pid].Start) AddTree(child);
		}
		if (all.ContainsKey(rootPid)) AddTree(rootPid);
		return ids;
	}

	private static bool IsSameProcess(int pid, DateTime startUtc)
	{
		try { using Process p = Process.GetProcessById(pid); return p.StartTime.ToUniversalTime() == startUtc; }
		catch { return false; }
	}

	private static int GetParentProcessId(int pid)
	{
		using Process process = Process.GetProcessById(pid);
		using SafeProcessHandle handle = OpenProcess(0x0400, false, pid);
		if (handle.IsInvalid)
		{
			return 0;
		}
		ProcessBasicInformation info = new ProcessBasicInformation();
		int status = NtQueryInformationProcess(handle, 0, ref info, Marshal.SizeOf<ProcessBasicInformation>(), out _);
		return status == 0 ? info.InheritedFromUniqueProcessId.ToInt32() : 0;
	}

	/// <summary>
	/// Is the process behind this OPEN handle the one that started at startUtc? Asked of the handle itself: a check made
	/// by number before OpenProcess leaves a gap in which the process can exit and its number go to another one.
	/// </summary>
	internal static bool HandleStartedAt(SafeProcessHandle handle, DateTime startUtc)
	{
		if (handle.IsInvalid || !GetProcessTimes(handle, out long creation, out _, out _, out _)) return false;
		return Math.Abs((DateTime.FromFileTimeUtc(creation) - startUtc).TotalMilliseconds) < 2;
	}

	private static void SuspendProcessById(int pid, DateTime startUtc)
	{
		if (!IsSameProcess(pid, startUtc)) return;   // the number now belongs to another process: not ours to freeze
		using SafeProcessHandle handle = OpenProcess(ProcessSuspendResume | 0x1000, false, pid);   // 0x1000 = query limited information
		if (!HandleStartedAt(handle, startUtc)) return;   // the number was reused between the check above and the open
		if (!handle.IsInvalid)
		{
			NtSuspendProcess(handle);
		}
	}

	private static void ResumeProcessById(int pid, DateTime startUtc)
	{
		if (!IsSameProcess(pid, startUtc)) return;   // the process we froze is gone and its number reused: do not thaw a stranger
		SafeProcessHandle handle = OpenProcess(ProcessSuspendResume | 0x1000, false, pid);
		if (handle.IsInvalid) { handle.Dispose(); handle = OpenProcess(ProcessSuspendResume, false, pid); }   // no query right: thaw on the number check alone - a frozen process is worse than a spare resume
		else if (!HandleStartedAt(handle, startUtc)) { handle.Dispose(); return; }   // the number was reused between the check above and the open
		using (handle)
		if (!handle.IsInvalid)
		{
			NtResumeProcess(handle);
		}
	}

	private async Task KillProcessTreeAsync(int pid)
	{
		await Task.Run(() =>
		{
			using Process? process = Process.Start(new ProcessStartInfo
			{
				FileName = ResolveSystemTool("taskkill.exe"),   // Stop's own kill path — the last place that should run an impostor
				Arguments = $"/PID {pid} /T /F",
				CreateNoWindow = true,
				UseShellExecute = false
			});
			process?.WaitForExit(5000);
		});
	}

}
