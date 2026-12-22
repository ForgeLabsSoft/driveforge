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
	private static string UserSettingsPath =>
		Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveForge", "settings.json");

	private bool isFirstRun = false;

	// Persist the option checkboxes and window placement between runs.
	private void SaveUserSettings()
	{
		try
		{
			var bounds = (WindowState == WindowState.Normal)
				? new Rect(Left, Top, Width, Height)
				: RestoreBounds;
			var settings = new AppSettings
			{
				BypassRequirements = BypassRequirementsCheck.IsChecked == true && ModeBox.SelectedIndex != ModeWindowsSetupUsb,   // a tick made for the Setup task is not the Portable task's setting
				BypassAccount = BypassAccountCheck.IsChecked == true && ModeBox.SelectedIndex != ModeWindowsSetupUsb,
				DataPartition = DataPartitionCheck.IsChecked == true,
				VerifyContent = VerifyContentCheck.IsChecked == true,
				VerifyImageWrite = VerifyImageWriteCheck.IsChecked == true,
				CompactImage = CompactImageCheck.IsChecked == true,
				HasRunBefore = true,
				SoundOnFinish = SoundOnFinishCheck.IsChecked == true,
				FlashOnFinish = FlashOnFinishCheck.IsChecked == true,
				RememberLastTask = RememberTaskCheck.IsChecked == true,
				LastTask = ModeBox.SelectedIndex,
				ShowDonatePrompt = ShowDonatePromptCheck.IsChecked == true,
				SuccessCount = _successCount,
				LastCloneMbps = _lastCloneMbps,
				WinLeft = bounds.Left,
				WinTop = bounds.Top,
				WinWidth = bounds.Width,
				WinHeight = bounds.Height,
				WinMaximized = WindowState == WindowState.Maximized
			};
			Directory.CreateDirectory(Path.GetDirectoryName(UserSettingsPath)!);
			WriteStateFileSafely(UserSettingsPath, JsonSerializer.Serialize(settings), Encoding.UTF8);
		}
		catch { }
	}

	private void LoadUserSettings()
	{
		try
		{
			if (!File.Exists(UserSettingsPath))
			{
				isFirstRun = true;
				return;
			}
			var s = JsonSerializer.Deserialize<AppSettings>(BoundedText.Read(UserSettingsPath, 1L << 20, Encoding.UTF8));
			if (s == null) return;
			DataPartitionCheck.IsChecked = s.DataPartition;
			VerifyContentCheck.IsChecked = s.VerifyContent;
			VerifyImageWriteCheck.IsChecked = s.VerifyImageWrite;
			CompactImageCheck.IsChecked = s.CompactImage;
			SoundOnFinishCheck.IsChecked = s.SoundOnFinish;
			FlashOnFinishCheck.IsChecked = s.FlashOnFinish;
			RememberTaskCheck.IsChecked = s.RememberLastTask;
			ShowDonatePromptCheck.IsChecked = s.ShowDonatePrompt;
			_successCount = s.SuccessCount;
			// A hand-edited or corrupt figure must not become a promise: only a plausible rate is kept.
			_lastCloneMbps = s.LastCloneMbps is >= 1 and <= 5000 ? s.LastCloneMbps : 0;
			// Restore the last task only if the user opted in and the saved index is valid.
			if (s.RememberLastTask && s.LastTask >= 0 && s.LastTask < ModeBox.Items.Count)
				ModeBox.SelectedIndex = s.LastTask;
			// AFTER the task is restored: the app opens on Setup, and switching tasks away from it clears both ticks.
			if (ModeBox.SelectedIndex != ModeWindowsSetupUsb)   // saved for the Portable task, not for Setup
			{
				BypassRequirementsCheck.IsChecked = s.BypassRequirements;
				BypassAccountCheck.IsChecked = s.BypassAccount;
			}
			isFirstRun = !s.HasRunBefore;
			// Restore window placement if it was saved and is on-screen.
			if (!double.IsNaN(s.WinWidth) && s.WinWidth > 200 && !double.IsNaN(s.WinHeight) && s.WinHeight > 200)
			{
				double vw = SystemParameters.VirtualScreenWidth, vh = SystemParameters.VirtualScreenHeight;
				if (!double.IsNaN(s.WinLeft) && !double.IsNaN(s.WinTop) && s.WinLeft > -50 && s.WinTop > -50 && s.WinLeft < vw - 100 && s.WinTop < vh - 100)
				{
					WindowStartupLocation = WindowStartupLocation.Manual;
					Left = s.WinLeft; Top = s.WinTop;
				}
				Width = s.WinWidth; Height = s.WinHeight;
			}
			WindowState = s.WinMaximized ? WindowState.Maximized : WindowState.Normal;
		}
		catch { }
	}

}
