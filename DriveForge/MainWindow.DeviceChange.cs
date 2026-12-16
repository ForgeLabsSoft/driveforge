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
	// ---------- Auto-refresh the disk list on USB plug/unplug (WM_DEVICECHANGE) ----------
	private const int WM_DEVICECHANGE = 0x0219;

	private const int WM_POWERBROADCAST = 0x0218;         // resume notifications — a suspend can drop a held power request

	private const int PBT_APMRESUMESUSPEND = 0x0007;

	private const int PBT_APMRESUMEAUTOMATIC = 0x0012;

	private const int DBT_DEVICEARRIVAL = 0x8000;         // a device or piece of media has been inserted

	private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;  // a device or piece of media has been removed

	private System.Windows.Threading.DispatcherTimer? _deviceChangeDebounce;

	// Hooks the window message loop so the disk list refreshes itself when a drive is connected or removed,
	// instead of the user having to click Refresh. Best-effort: if the hook fails, the manual button still works.
	private void SetupDeviceChangeAutoRefresh()
	{
		try
		{
			IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
			System.Windows.Interop.HwndSource.FromHwnd(hwnd)?.AddHook(DeviceChangeWndProc);
			SetupShutdownGuard();
		}
		catch { /* non-fatal — the Refresh button remains available */ }
	}

	private IntPtr DeviceChangeWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
	{
		if (msg == WM_QUERYENDSESSION && BlocksShutdown()) { handled = true; return IntPtr.Zero; }   // FALSE: not now
		if (msg == WM_DEVICECHANGE)
		{
			int evt = wParam.ToInt32();
			if (evt == DBT_DEVICEARRIVAL || evt == DBT_DEVICEREMOVECOMPLETE)
				ScheduleDiskAutoRefresh();
		}
		else if (msg == WM_POWERBROADCAST)
		{
			// Coming back from a suspend can drop a held power request (this is why PowerToys' Awake re-applies it on
			// resume). If an operation somehow survived, re-take the request rather than silently running unprotected.
			//
			// RELEASE FIRST. The kernel REFCOUNTS PowerSetRequest per handle per type, so simply zeroing our own
			// bookkeeping and setting again would leave the count at 2 while teardown only ever decrements once —
			// stranding a request for the life of the process, i.e. a PC that never idle-sleeps again. That is the
			// exact opposite of what this feature is for. PowerClearRequest against a request Windows already
			// cancelled just returns false, which is harmless.
			// Only genuine RESUME events belong here: an AC<->battery change (PBT_APMPOWERSTATUSCHANGE) is not a
			// resume and does not disturb the request, so re-asserting on it was pure risk for no benefit.
			int evt = wParam.ToInt32();
			// Gate on the busy flags, NOT on _sleepBlocked: the single most useful thing this branch can do is leave
			// evidence that the machine suspended mid-operation, and that must be recorded even when the request was
			// never held (an admin override neutralises the request at policy level while PowerSetRequest still
			// returns true — exactly the case where a PC sleeps anyway and nothing else would say so).
			if (evt == PBT_APMRESUMEAUTOMATIC || evt == PBT_APMRESUMESUSPEND)
			{
				// Log on the FIRST event only: Windows sends PBT_APMRESUMEAUTOMATIC and then, if it sees user
				// activity, PBT_APMRESUMESUSPEND — so logging on both printed one wake as two suspends, in the one
				// place this is meant to be unambiguous evidence. Re-assert on both, which is harmless and balanced.
				if (evt == PBT_APMRESUMEAUTOMATIC && (isBusy || _cleanBusy || _analyzerBusy))
					Log("This PC suspended and resumed while an operation was running — re-applying the keep-awake request.");
				if (_sleepBlocked)
				{
					_sleepHeldTicks += UnbiasedTicksNow() - _sleepBlockStartTicks;   // bank the segment before rebasing
					ReleasePowerRequest();
					_sleepBlocked = false;   // so UpdateSleepBlock re-asserts instead of seeing "already held"
					_sleepReasserting = true;
					try { UpdateSleepBlock(); } finally { _sleepReasserting = false; }
				}
				else if (isBusy || _cleanBusy || _analyzerBusy)
				{
					// Nothing was held — this is the state left behind when acquiring FAILED earlier. A resume is a
					// natural retry point (the failure may well have been transient) and, without this, the message
					// above would promise a re-apply that never happened and no other attempt would occur before the
					// operation ends.
					UpdateSleepBlock();
				}
			}
		}
		return IntPtr.Zero;
	}

	// A single plug/unplug fires several WM_DEVICECHANGE messages; coalesce them into ONE refresh ~900 ms after the
	// last event. Never rescans while an operation is running (it uses SetBusy + the disk list) — retries after.
	private void ScheduleDiskAutoRefresh()
	{
		if (_deviceChangeDebounce == null)
		{
			_deviceChangeDebounce = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
			_deviceChangeDebounce.Tick += async (_, __) =>
			{
				_deviceChangeDebounce!.Stop();
				if (isBusy) { _deviceChangeDebounce!.Start(); return; }   // busy — retry after the operation finishes
				try { await RefreshDisksAsync(silent: true); } catch { }   // passive: never pop a modal from a background rescan
			};
		}
		_silentRescanRetries = 0;   // a genuine new device event earns a fresh auto-retry budget
		_deviceChangeDebounce.Stop();
		_deviceChangeDebounce.Start();
	}

	private async void RefreshDisks_Click(object sender, RoutedEventArgs e)
	{
		// Don't rescan while an operation owns the busy state: a manual refresh clears DiskBox and, via
		// RefreshDisksAsync's finally, would SetBusy(false) — stomping the running op (its Stop button, activeProcess).
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		await RefreshDisksAsync();
	}

}
