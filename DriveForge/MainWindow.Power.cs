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
	// ---------- Keep the machine awake while an operation is running ----------
	// A wipe, clone, surface scan or backup can run for hours. If Windows idles into sleep or hibernation half-way
	// through, the operation dies with a disk left in an indeterminate state — a partially overwritten drive, a
	// half-written clone. So hold a power request for as long as ANY operation is in flight.
	//
	// Why PowerCreateRequest and not the older SetThreadExecutionState: the legacy call is per-THREAD (it must be
	// cleared from the exact thread that set it, and is dropped when that thread ends) and the OS keeps no count for
	// it, so overlapping/unbalanced calls have to be hand-tracked. A power request is a process-wide handle that any
	// thread can drive, the kernel refcounts it, and it carries a reason string that `powercfg /requests` prints — so
	// an admin asking "why won't this PC sleep?" gets a direct answer instead of a bare exe path.
	//
	// SystemRequired holds the system idle timer, which gates idle-sleep AND idle-hibernate — one flag covers both.
	// ExecutionRequired additionally stops Modern Standby from suspending the process once the screen goes dark.
	// DisplayRequired is deliberately NOT taken: the screen is allowed to turn off, only sleep is held off.
	//
	// Two things this CANNOT do, by OS design — do not promise them: it does not block a sleep the user ASKS for
	// (lid close, power button, Start > Sleep), and on a Modern Standby laptop running on BATTERY Windows terminates
	// the request 5 minutes after the sleep timeout expires regardless. Long jobs belong on mains power.
	private const uint PowerRequestContextVersion = 0;

	private const uint PowerRequestContextSimpleString = 0x1;

	private const int PowerRequestSystemRequired = 1;

	private const int PowerRequestExecutionRequired = 3;   // Windows 8+; ignored gracefully if refused

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool PowerSetRequest(IntPtr powerRequest, int requestType);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool PowerClearRequest(IntPtr powerRequest, int requestType);

	private IntPtr _powerRequest = IntPtr.Zero;   // process-wide request handle, created on first use

	private bool _sleepBlocked;                   // mirrors whether the requests below are currently held

	private bool _powerSysHeld, _powerExecHeld;   // which request types actually took, so teardown clears only those

	// UNBIASED time, not wall-clock and not tick count. This feature cannot block a sleep the USER asks for, so a hold
	// genuinely can span a suspend — and both DateTime.UtcNow AND Environment.TickCount64 would count the hours the
	// machine spent asleep as time it was "kept awake", which is the opposite of the truth. (On .NET 10
	// Environment.TickCount64 is GetTickCount64, which IS biased; it only becomes unbiased on Windows in .NET 11.)
	// QueryUnbiasedInterruptTime excludes sleep by definition. Units are 100 ns — one TimeSpan tick.
	[DllImport("kernel32.dll")]
	private static extern bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);

	private static long UnbiasedTicksNow()
	{
		if (QueryUnbiasedInterruptTime(out ulong t)) return (long)t;
		return Environment.TickCount64 * TimeSpan.TicksPerMillisecond;   // same units, biased — only if the call fails
	}

	private long _sleepBlockStartTicks;           // unbiased tick at the start of the CURRENT hold segment

	private long _sleepHeldTicks;                 // segments already banked, so a re-assert across a resume still totals correctly

	private bool _sleepReasserting;               // set by the resume path: keep the running total instead of restarting it

	private bool _powerUnavailableLogged;         // the "cannot keep this PC awake" note is worth saying once, not per operation

	// Re-derives the desired state from the busy flags instead of counting set/clear calls. That is deliberate:
	// SetBusy's true/false calls are NOT balanced across the app (the VHDX export re-asserts busy five times with one
	// matching release; the clone and several other flows release twice), so any counter would either stick above
	// zero and block sleep forever, or underflow and release mid-operation. Re-evaluating three booleans is immune to
	// both, and makes every redundant call a no-op.
	private void UpdateSleepBlock()
	{
		bool keepAwake = isBusy || _cleanBusy || _analyzerBusy;
		UpdateShutdownBlock(keepAwake && BlocksShutdown());
		if (keepAwake == _sleepBlocked) return;
		if (keepAwake)
		{
			IntPtr h = EnsurePowerRequest();
			// Both failure modes report ONCE per session, not per operation: unreported, the feature would be silently
			// off forever; reported every time, a single affected machine gets one line per disk refresh, per USB
			// plug/unplug and per health read — which is the log-drowning the release-side threshold exists to avoid.
			if (h == IntPtr.Zero)
			{
				NotePowerRequestUnavailable("Windows would not create the keep-awake request");
				return;   // leave _sleepBlocked false so the next operation retries
			}
			_powerSysHeld = PowerSetRequest(h, PowerRequestSystemRequired);
			_powerExecHeld = PowerSetRequest(h, PowerRequestExecutionRequired);
			if (!_powerSysHeld && !_powerExecHeld)
			{
				// An administrator can neutralise power requests (powercfg /requestsoverride). Never fail the
				// operation over it — just say so, so a sleep mid-wipe is not a mystery afterwards.
				NotePowerRequestUnavailable("Windows refused the keep-awake request");
				return;
			}
			_sleepBlocked = true;
			// Do NOT announce the hold here. Every trivial operation transitions this — a disk refresh, a health
			// read, each USB plug/unplug — so logging on acquire buried the log in pairs of lines, starting with a
			// pair at startup before the user had done anything, which reads like a bug. Report it on release
			// instead, and only when the hold actually lasted long enough to have mattered.
			if (!_sleepReasserting) _sleepHeldTicks = 0;   // a fresh hold starts the total over; a resume re-assert continues it
			_sleepBlockStartTicks = UnbiasedTicksNow();
		}
		else
		{
			ReleasePowerRequest();
			_sleepBlocked = false;
			TimeSpan held = TimeSpan.FromTicks(Math.Max(0, _sleepHeldTicks + (UnbiasedTicksNow() - _sleepBlockStartTicks)));
			_sleepHeldTicks = 0;
			if (held >= TimeSpan.FromMinutes(1))
				Log($"Kept this PC awake for {FormatDuration(held)} while the operation ran; normal sleep behaviour is restored.");
		}
	}

	private void NotePowerRequestUnavailable(string what)
	{
		if (_powerUnavailableLogged) return;
		_powerUnavailableLogged = true;
		Log($"Note: {what} — this PC may still go to sleep during a long operation. Check `powercfg /requests` from an elevated prompt.");
	}

	private IntPtr EnsurePowerRequest()
	{
		if (_powerRequest != IntPtr.Zero) return _powerRequest;
		try
		{
			ReasonContext ctx = new ReasonContext
			{
				Version = PowerRequestContextVersion,
				Flags = PowerRequestContextSimpleString,
				SimpleReasonString = "DriveForge: a disk operation is running"
			};
			IntPtr h = PowerCreateRequest(ref ctx);
			// Failure is reported as INVALID_HANDLE_VALUE (-1), NOT a null handle.
			if (h == IntPtr.Zero || h == new IntPtr(-1)) return IntPtr.Zero;
			_powerRequest = h;
		}
		catch { return IntPtr.Zero; }   // unsupported OS — degrade to "the PC may sleep", never break the operation
		return _powerRequest;
	}

	private void ReleasePowerRequest()
	{
		if (_powerRequest == IntPtr.Zero) return;
		try
		{
			if (_powerExecHeld) { PowerClearRequest(_powerRequest, PowerRequestExecutionRequired); _powerExecHeld = false; }
			if (_powerSysHeld) { PowerClearRequest(_powerRequest, PowerRequestSystemRequired); _powerSysHeld = false; }
		}
		catch { }
	}

}
