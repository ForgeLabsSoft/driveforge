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
	// Lets the user choose the local account (name + optional password) created during OOBE so the install
	// never asks for a Microsoft account. This is the only reliable Microsoft-account bypass on Win11 24H2/25H2
	// (the old BypassNRO registry tweak was removed). Stored in localAccountName/localAccountPassword.
	private void PromptLocalAccount(bool askPassword = true)
	{
		localAccountName = "";
		localAccountPassword = "";
		var dialog = new Window
		{
			Title = L("DlgLocalAccount"),
			Width = 460,
			SizeToContent = SizeToContent.Height,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			ResizeMode = ResizeMode.NoResize,
			Background = (Brush)FindResource("NavyBrush")
		};
		var panel = new StackPanel { Margin = new Thickness(16) };
		panel.Children.Add(new TextBlock
		{
			Text = L(askPassword ? "LocAcctIntro" : "LocAcctIntroNoPw"),
			TextWrapping = TextWrapping.Wrap,
			Foreground = (Brush)FindResource("TextBrush"),
			Margin = new Thickness(0, 0, 0, 10)
		});
		panel.Children.Add(new TextBlock { Text = L("LocAcctName"), Foreground = (Brush)FindResource("TextBrush") });
		var nameBox = new TextBox { Margin = new Thickness(0, 2, 0, 8), MinHeight = 26 };
		panel.Children.Add(nameBox);
		int pwStart = panel.Children.Count;   // the password rows start here (they are left out when no password is asked for)
		panel.Children.Add(new TextBlock { Text = L("LocAcctPwOpt"), Foreground = (Brush)FindResource("TextBrush") });
		var pw1 = new PasswordBox { Margin = new Thickness(0, 2, 0, 8), MinHeight = 26 };
		var pw1Plain = new TextBox { Margin = new Thickness(0, 2, 0, 8), MinHeight = 26, Visibility = Visibility.Collapsed };
		panel.Children.Add(pw1);
		panel.Children.Add(pw1Plain);
		panel.Children.Add(new TextBlock { Text = L("PwConfirmLabel"), Foreground = (Brush)FindResource("TextBrush") });
		var pw2 = new PasswordBox { Margin = new Thickness(0, 2, 0, 8), MinHeight = 26 };
		var pw2Plain = new TextBox { Margin = new Thickness(0, 2, 0, 8), MinHeight = 26, Visibility = Visibility.Collapsed };
		panel.Children.Add(pw2);
		panel.Children.Add(pw2Plain);
		var showCheck = new CheckBox { Content = L("ShowPwLabel"), Foreground = (Brush)FindResource("TextBrush"), Margin = new Thickness(0, 0, 0, 4) };
		panel.Children.Add(showCheck);
		showCheck.Checked += delegate
		{
			pw1Plain.Text = pw1.Password; pw2Plain.Text = pw2.Password;
			pw1.Visibility = Visibility.Collapsed; pw2.Visibility = Visibility.Collapsed;
			pw1Plain.Visibility = Visibility.Visible; pw2Plain.Visibility = Visibility.Visible;
		};
		showCheck.Unchecked += delegate
		{
			pw1.Password = pw1Plain.Text; pw2.Password = pw2Plain.Text;
			pw1Plain.Visibility = Visibility.Collapsed; pw2Plain.Visibility = Visibility.Collapsed;
			pw1.Visibility = Visibility.Visible; pw2.Visibility = Visibility.Visible;
		};
		var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
		var okButton = new Button { Content = L("BtnOk"), Width = 110 };
		buttons.Children.Add(okButton);
		panel.Children.Add(buttons);
		dialog.Content = panel;
		if (!askPassword) panel.Children.RemoveRange(pwStart, panel.Children.IndexOf(buttons) - pwStart);   // no password rows: the answer file never stores one
		okButton.Click += delegate
		{
			bool revealed = showCheck.IsChecked == true;
			string name = nameBox.Text.Trim();
			if (name.Length == 0) name = "User"; // empty box defaults to "User" (no need to pre-fill/clear it)
			string entered = revealed ? pw1Plain.Text : pw1.Password;
			string confirm = revealed ? pw2Plain.Text : pw2.Password;
			if (name.IndexOfAny(new[] { '\\', '/', '"', '[', ']', ':', ';', '|', '=', ',', '+', '*', '?', '<', '>', '@' }) >= 0)
			{
				MessageBox.Show(L("Mb012"), L("MbLocalAcctTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
				return;
			}
			if (!askPassword && !SetupAnswerFile.IsValidAccountName(name))   // the Setup task writes this name into an answer file: say so here, while it can still be corrected
			{
				MessageBox.Show(L("SetupErrAnswerName"), L("MbLocalAcctTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
				return;
			}
			if (entered != confirm)
			{
				MessageBox.Show(L("Mb013"), L("MbLocalAcctTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
				return;
			}
			localAccountName = name;
			localAccountPassword = entered;
			dialog.DialogResult = true;
		};
		dialog.ShowDialog();
		Log(string.IsNullOrEmpty(localAccountName)
			? "Microsoft-account bypass: no local account chosen (OOBE may still ask for an account)."
			: $"Microsoft-account bypass: local account '{localAccountName}' will be created at first boot" + (localAccountPassword.Length > 0 ? " (with password)." : " (no password)."));
	}

	// Lets the user type a BitLocker unlock password (optional). Stored in bitLockerPassword; empty means
	// "use only the recovery key". A small code-built modal with two PasswordBoxes (no plaintext on screen).
	private void PromptBitLockerPassword()
	{
		bitLockerPassword = "";
		var dialog = new Window
		{
			Title = L("DlgBitLockerPwd"),
			Width = 440,
			SizeToContent = SizeToContent.Height,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			ResizeMode = ResizeMode.NoResize,
			Background = (Brush)FindResource("NavyBrush")
		};
		var panel = new StackPanel { Margin = new Thickness(16) };
		panel.Children.Add(new TextBlock
		{
			Text = L("BlkPwdIntro"),
			TextWrapping = TextWrapping.Wrap,
			Foreground = (Brush)FindResource("TextBrush"),
			Margin = new Thickness(0, 0, 0, 10)
		});
		// Each field has a masked PasswordBox + a plain TextBox stacked; "Show password" toggles which one
		// is visible, on BOTH fields, keeping their values in sync.
		panel.Children.Add(new TextBlock { Text = L("BlkPwdLabel"), Foreground = (Brush)FindResource("TextBrush") });
		var pw1 = new PasswordBox { Margin = new Thickness(0, 2, 0, 8), MinHeight = 26 };
		var pw1Plain = new TextBox { Margin = new Thickness(0, 2, 0, 8), MinHeight = 26, Visibility = Visibility.Collapsed };
		panel.Children.Add(pw1);
		panel.Children.Add(pw1Plain);
		panel.Children.Add(new TextBlock { Text = L("PwConfirmLabel"), Foreground = (Brush)FindResource("TextBrush") });
		var pw2 = new PasswordBox { Margin = new Thickness(0, 2, 0, 8), MinHeight = 26 };
		var pw2Plain = new TextBox { Margin = new Thickness(0, 2, 0, 8), MinHeight = 26, Visibility = Visibility.Collapsed };
		panel.Children.Add(pw2);
		panel.Children.Add(pw2Plain);
		var showCheck = new CheckBox { Content = L("ShowPwLabel"), Foreground = (Brush)FindResource("TextBrush"), Margin = new Thickness(0, 0, 0, 4) };
		panel.Children.Add(showCheck);
		showCheck.Checked += delegate
		{
			pw1Plain.Text = pw1.Password; pw2Plain.Text = pw2.Password;
			pw1.Visibility = Visibility.Collapsed; pw2.Visibility = Visibility.Collapsed;
			pw1Plain.Visibility = Visibility.Visible; pw2Plain.Visibility = Visibility.Visible;
		};
		showCheck.Unchecked += delegate
		{
			pw1.Password = pw1Plain.Text; pw2.Password = pw2Plain.Text;
			pw1Plain.Visibility = Visibility.Collapsed; pw2Plain.Visibility = Visibility.Collapsed;
			pw1.Visibility = Visibility.Visible; pw2.Visibility = Visibility.Visible;
		};
		var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
		var okButton = new Button { Content = L("BtnOk"), Width = 110 };
		buttons.Children.Add(okButton);
		panel.Children.Add(buttons);
		dialog.Content = panel;
		okButton.Click += delegate
		{
			bool revealed = showCheck.IsChecked == true;
			string entered = revealed ? pw1Plain.Text : pw1.Password;
			string confirm = revealed ? pw2Plain.Text : pw2.Password;
			// Both empty = the user wants recovery-key-only protection. Proceed with no password.
			if (entered.Length == 0 && confirm.Length == 0)
			{
				bitLockerPassword = "";
				dialog.DialogResult = true;
				return;
			}
			if (entered != confirm)
			{
				MessageBox.Show(L("Mb013"), L("DlgBitLockerPwd"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
				return;
			}
			if (entered.Length < 8)
			{
				MessageBox.Show(L("Mb014"), L("DlgBitLockerPwd"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
				return;
			}
			bitLockerPassword = entered;
			dialog.DialogResult = true;
		};
		dialog.ShowDialog();
		Log(string.IsNullOrEmpty(bitLockerPassword)
			? "BitLocker: no password chosen — the recovery key will be the only protector."
			: "BitLocker: a custom unlock password was set (plus a recovery key as backup).");
	}

	private bool ChooseBitLockerRecoveryFolder()
	{
		using Forms.FolderBrowserDialog folderBrowserDialog = new Forms.FolderBrowserDialog
		{
			Description = L("DlgBitLockerKeyFolder"),
			UseDescriptionForTitle = true
		};
		if (folderBrowserDialog.ShowDialog() != Forms.DialogResult.OK || string.IsNullOrWhiteSpace(folderBrowserDialog.SelectedPath))
		{
			return false;
		}
		bitLockerRecoveryFolder = folderBrowserDialog.SelectedPath;
		Log("BitLocker recovery key folder: " + bitLockerRecoveryFolder);
		return true;
	}

	private async Task ApplyInstallBypassOptionsAsync(char windowsLetter, bool bypassRequirements, bool bypassAccount, bool debloat)
	{
		if (!bypassRequirements && !bypassAccount && !debloat)
		{
			return;
		}
		if (bypassRequirements)
		{
			SetStage(L("StgBypassCompat"), 88.0);
			string systemHive = $"{windowsLetter}:\\Windows\\System32\\config\\SYSTEM";
			string hiveName = "DriveForgeSetup" + Guid.NewGuid().ToString("N");
			string hiveRoot = "HKLM\\" + hiveName;
			bool loaded = false;
			try
			{
				loaded = await TryLoadRegistryHiveAsync(hiveRoot, systemHive, L("CoOptBypassReq"));
				if (loaded)
				{
					string labConfig = $"{hiveRoot}\\Setup\\LabConfig";
					foreach (string valueName in new[] { "BypassTPMCheck", "BypassSecureBootCheck", "BypassRAMCheck", "BypassCPUCheck", "BypassStorageCheck" })
					{
						await RunProcessAsync("reg.exe", $"add \"{labConfig}\" /v {valueName} /t REG_DWORD /d 1 /f", allowFailure: true);
					}
					Log("Windows 11 system requirement bypass keys applied.");
				}
			}
			finally
			{
				if (loaded)
				{
					// Robust unload: a silently-failed unload discards the edits above (in-memory only).
					if (!await UnloadRegistryHiveRobustAsync(hiveRoot))
					{
						Log("WARNING: registry hive did not unload cleanly; some offline settings may not have been committed: " + hiveRoot);
					}
				}
			}
		}
		if (bypassAccount)
		{
			SetStage(L("StgBypassAccount"), 89.0);
			string softwareHive = $"{windowsLetter}:\\Windows\\System32\\config\\SOFTWARE";
			string hiveName = "DriveForgeSoftware" + Guid.NewGuid().ToString("N");
			string hiveRoot = "HKLM\\" + hiveName;
			bool loaded = false;
			try
			{
				loaded = await TryLoadRegistryHiveAsync(hiveRoot, softwareHive, L("CoOptLocalAcct"));
				if (loaded)
				{
					await RunProcessAsync("reg.exe", $"add \"{hiveRoot}\\Microsoft\\Windows\\CurrentVersion\\OOBE\" /v BypassNRO /t REG_DWORD /d 1 /f", allowFailure: true);
					Log("Microsoft account bypass key applied.");
				}
			}
			finally
			{
				if (loaded)
				{
					// Robust unload: a silently-failed unload discards the edits above (in-memory only).
					if (!await UnloadRegistryHiveRobustAsync(hiveRoot))
					{
						Log("WARNING: registry hive did not unload cleanly; some offline settings may not have been committed: " + hiveRoot);
					}
				}
			}
		}
		if (debloat)
		{
			await ApplyDebloatToImageAsync(windowsLetter);
		}
	}

	// Writes Microsoft's own group-policy values into the install image's offline SOFTWARE hive to turn off
	// Copilot, the Teams/Chat icon, suggested apps & ads, Start web search, the advertising ID, and to set
	// telemetry to the minimum. These are official policy keys — nothing is removed or broken, and every change
	// can be reverted later in Settings/Group Policy. Best-effort: failures are logged, never fatal.
	private async Task ApplyDebloatToImageAsync(char windowsLetter)
	{
		SetStage(L("StgRemoveBloat"), 90.0);
		string softwareHive = $"{windowsLetter}:\\Windows\\System32\\config\\SOFTWARE";
		if (!File.Exists(softwareHive)) { Log("WARNING: could not find the install SOFTWARE hive for debloat."); return; }
		string hiveRoot = "HKLM\\DriveForgeDebloat" + Guid.NewGuid().ToString("N");
		bool loaded = false;
		bool wroteKeys = false;
		try
		{
			if (!await TryLoadRegistryHiveAsync(hiveRoot, softwareHive, L("DebloatCheck"))) return;
			loaded = true;
			string P = hiveRoot + "\\Policies\\Microsoft";
			(string key, string name, int data)[] keys =
			{
				($"{P}\\Windows\\WindowsCopilot", "TurnOffWindowsCopilot", 1),
				($"{P}\\Windows\\CloudContent", "DisableWindowsConsumerFeatures", 1),
				($"{P}\\Windows\\CloudContent", "DisableConsumerAccountStateContent", 1),
				($"{P}\\Windows\\CloudContent", "DisableSoftLanding", 1),
				($"{P}\\Windows\\DataCollection", "AllowTelemetry", 0),
				($"{P}\\Windows\\Windows Chat", "ChatIcon", 3),
				($"{P}\\Windows\\Explorer", "DisableSearchBoxSuggestions", 1),
				($"{P}\\Windows\\AdvertisingInfo", "DisabledByGroupPolicy", 1),
			};
			foreach (var (key, name, data) in keys)
				await RunProcessAsync("reg.exe", $"add \"{key}\" /v {name} /t REG_DWORD /d {data} /f", allowFailure: true);
			wroteKeys = true;
			Log("Debloat policy keys applied to the install image.");
		}
		catch (Exception ex) { Log("Debloat step failed (non-fatal): " + ex.Message); }
		finally
		{
			// The edits live in an offline hive and only reach the image when it UNLOADS. Setting the "applied" flag
			// before the unload meant a failed unload — which the line below already knows discards the settings —
			// still put "Debloat applied" in the completion summary. Claim it only once the hive is committed.
			bool unloaded = true;
			if (loaded && !await UnloadRegistryHiveRobustAsync(hiveRoot))
			{
				unloaded = false;
				Log("WARNING: debloat registry hive did not unload cleanly; some settings may not have been committed: " + hiveRoot);
			}
			_lastDebloatApplied = wroteKeys && unloaded;
		}
	}

	// Writes the BitLocker "allow without compatible TPM" policy into the clone's offline SOFTWARE hive so a
	// password (or startup key) is accepted as pre-boot authentication. A portable USB clone has no usable
	// TPM, so without this BitLocker ignores the password protector at boot and demands the recovery key.
	private async Task ApplyBitLockerNoTpmPolicyToCloneAsync(char windowsLetter)
	{
		string softwareHive = $"{windowsLetter}:\\Windows\\System32\\config\\SOFTWARE";
		if (!File.Exists(softwareHive))
		{
			Log("WARNING: could not find the clone SOFTWARE hive to write the BitLocker no-TPM policy.");
			return;
		}
		string hiveName = "DriveForgeFVE" + Guid.NewGuid().ToString("N");
		string hiveRoot = "HKLM\\" + hiveName;
		string fve = hiveRoot + "\\Policies\\Microsoft\\FVE";
		bool loaded = false;
		try
		{
			if (!await TryLoadRegistryHiveAsync(hiveRoot, softwareHive, L("CoOptBitLocker"))) return;
			loaded = true;
			await RunProcessAsync("reg.exe", "add " + QuoteArgument(fve) + " /v UseAdvancedStartup /t REG_DWORD /d 1 /f", allowFailure: true);
			await RunProcessAsync("reg.exe", "add " + QuoteArgument(fve) + " /v EnableBDEWithNoTPM /t REG_DWORD /d 1 /f", allowFailure: true);
			await RunProcessAsync("reg.exe", "add " + QuoteArgument(fve) + " /v UseTPM /t REG_DWORD /d 2 /f", allowFailure: true);
			await RunProcessAsync("reg.exe", "add " + QuoteArgument(fve) + " /v UseTPMPIN /t REG_DWORD /d 2 /f", allowFailure: true);
			await RunProcessAsync("reg.exe", "add " + QuoteArgument(fve) + " /v UseTPMKey /t REG_DWORD /d 2 /f", allowFailure: true);
			await RunProcessAsync("reg.exe", "add " + QuoteArgument(fve) + " /v UseTPMKeyPIN /t REG_DWORD /d 2 /f", allowFailure: true);
			await RunProcessAsync("reg.exe", "add " + QuoteArgument(fve) + " /v OSEnablePrebootInputProtectorsOnSlates /t REG_DWORD /d 1 /f", allowFailure: true);
			Log("BitLocker no-TPM pre-boot policy written to the clone (UseAdvancedStartup, EnableBDEWithNoTPM).");
		}
		catch (Exception ex)
		{
			Log("WARNING: could not write the BitLocker no-TPM policy: " + ex.Message);
		}
		finally
		{
			if (loaded) await UnloadRegistryHiveRobustAsync(hiveRoot);
		}
	}

	// Adds a BitLocker password protector via PowerShell's Add-BitLockerKeyProtector. manage-bde's -Password
	// prompt reads from the console directly (NOT redirected stdin), so feeding it the password through stdin
	// silently does nothing — that is why earlier clones ended up with "Password protector: no". The password
	// is handed to PowerShell through a child-process-only environment variable, so it never appears on a
	// command line or in the global environment.
	private async Task<bool> AddBitLockerPasswordProtectorAsync(char windowsLetter, string password)
	{
		string script =
			"$ErrorActionPreference='Stop'; try { " +
			"$s = ConvertTo-SecureString $env:WUM_BLPW -AsPlainText -Force; " +
			"Add-BitLockerKeyProtector -MountPoint '" + windowsLetter + ":' -PasswordProtector -Password $s | Out-Null; " +
			"'PROTECTOR_OK' } catch { 'PROTECTOR_FAIL: ' + $_.Exception.Message }";
		var psi = new ProcessStartInfo
		{
			FileName = ResolveSystemTool("powershell.exe"),   // this one is also handed the user's BitLocker password on stdin
			Arguments = "-NoProfile -Command " + QuoteArgument(script),
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		};
		psi.EnvironmentVariables["WUM_BLPW"] = password;
		using var proc = Process.Start(psi)!;   // UseShellExecute is false, so a started process is returned
		// Both pipes are drained together: reading one to its end while the other fills up stops the child for good.
		Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
		Task<string> errTask = proc.StandardError.ReadToEndAsync();
		await Task.WhenAll(outTask, errTask);
		string outp = outTask.Result, err = errTask.Result;
		await proc.WaitForExitAsync();
		string combined = (outp + " " + err).Trim();
		if (!string.IsNullOrWhiteSpace(combined)) Log("BitLocker password protector: " + combined);
		return combined.Contains("PROTECTOR_OK", StringComparison.OrdinalIgnoreCase);
	}

	// Windows Home carries no BitLocker management, so manage-bde answers 0x8031005A (FVE_E_NO_FEATURE_LICENSE):
	// "this version of Windows does not support this feature". Pro, Enterprise and Education do carry it.
	//
	// This answers WARN, not BLOCK. The whole test is one registry string, and a string lookup cannot know about
	// an edition released after it was written; refusing to run on a false negative would be a worse failure than
	// the late one this exists to prevent. Unreadable or unrecognised therefore means "let it try".
	private static bool HostEditionCanTurnOnBitLocker()
	{
		try
		{
			using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
			string edition = key?.GetValue("EditionID") as string ?? "";
			// Core, CoreN, CoreSingleLanguage, CoreCountrySpecific - the Home family, and only the Home family,
			// starts with "Core". Professional*, Enterprise*, Education* and the server editions all have BitLocker.
			return edition.Length == 0 || !edition.StartsWith("Core", StringComparison.OrdinalIgnoreCase);
		}
		catch { return true; }
	}

	// PowerShell writes the number into a string with a dot whatever the Windows culture is, so it is read that way.
	// Read with the current culture, "45.5" is 455 wherever the dot groups thousands. Printed with a dot as well:
	// it goes into an English log line. "" when there is no number to report.
	private static string FormatEncryptionPercentage(string raw)
	{
		return double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
			? value.ToString("0.#", CultureInfo.InvariantCulture) + "%"
			: "";
	}

	// resumeAfterBoot is the CALLER's answer, not this method's to look up. It runs at 96% of a clone - up to an hour
	// after the confirmation - and it was the last control read the clone's snapshot block did not cover, because it
	// happens one method down. The clone passes what it read before any work started; the install passes its own.
	private async Task EnableBitLockerAsync(char windowsLetter, bool resumeAfterBoot)
	{
		if (string.IsNullOrWhiteSpace(bitLockerRecoveryFolder))
		{
			throw new InvalidOperationException("Choose a folder for the BitLocker recovery key first.");
		}
		SetStage(L("StgEnableBitlocker"), 96.0);
		// Always add a recovery password (numerical key) as the guaranteed fallback protector.
		string protectorOutput = await RunProcessCaptureAsync("manage-bde.exe", $"-protectors -add {windowsLetter}: -RecoveryPassword");
		Match recoveryMatch = Regex.Match(protectorOutput, "\\d{6}(?:-\\d{6}){7}");
		// Without the key in hand, encrypting would lock a drive with a key nobody wrote down.
		if (!recoveryMatch.Success) throw new InvalidOperationException("BitLocker was not turned on: the recovery key could not be read from the manage-bde output.");
		string recoveryKey = recoveryMatch.Value;

		// If the user chose a password, add a password protector too. The password is fed through stdin so
		// it never appears on a command line. At clone time the target is a mounted data volume, so a
		// password protector is accepted; when the clone boots as the OS it can prompt for this password
		// (and the recovery key always works as a fallback).
		bool passwordProtectorAdded = false;
		if (!string.IsNullOrEmpty(bitLockerPassword))
		{
			// CRITICAL for pre-boot password: a portable clone has no usable TPM, so by default BitLocker
			// would demand the recovery key at boot instead of the password. Write the BitLocker policy into
			// the CLONE's own SOFTWARE hive so that at its boot time it allows "BitLocker without a TPM" with
			// a password/startup key (UseAdvancedStartup + EnableBDEWithNoTPM). Without this the password
			// protector exists but the firmware path falls back to the recovery key.
			await ApplyBitLockerNoTpmPolicyToCloneAsync(windowsLetter);

			passwordProtectorAdded = await AddBitLockerPasswordProtectorAsync(windowsLetter, bitLockerPassword);
			Log(passwordProtectorAdded
				? "BitLocker password protector added (no-TPM pre-boot password policy written to the clone)."
				: "WARNING: could not add the BitLocker password protector. The recovery key still protects the drive.");
		}

		Directory.CreateDirectory(bitLockerRecoveryFolder);
		string keyStamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
		string keyPath = Path.Combine(bitLockerRecoveryFolder, "DriveForge-BitLocker-Recovery-" + keyStamp + ".txt");
		// A recovery key is never written over another one: two drives in the same second, or a clock set back, would lose the first.
		string keyText =
			"DriveForge BitLocker Recovery Key\r\n\r\nDrive: " + windowsLetter + ":\r\nRecovery key: " + recoveryKey + "\r\n" +
			"Password protector: " + (passwordProtectorAdded ? "yes (the password you entered)" : "no") + "\r\n";
		// CreateNew, not "look, then write": two runs in the same second can both see the name free, and the second must not replace the first key.
		string keyBase = keyPath;
		for (int n = 0; ; n++)
		{
			keyPath = n == 0 ? keyBase : Path.Combine(bitLockerRecoveryFolder, "DriveForge-BitLocker-Recovery-" + keyStamp + "-" + n + ".txt");
			try
			{
				using (var kfs = new FileStream(keyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
				break;
			}
			catch (IOException ex) when (IsNameAlreadyTaken(ex) && n < 1000) { }
		}
		await File.WriteAllTextAsync(keyPath, keyText, Encoding.UTF8);
		Log("BitLocker recovery key saved: " + keyPath);
		// Clear the password from memory once used.
		bitLockerPassword = "";

		// Start encryption and CAPTURE the result so a failure is visible instead of silent.
		SetStage(L("StgStartBitlocker"), 97.0);
		string onOutput = "";
		bool onOk = false;
		try { onOutput = await RunProcessCaptureAsync("manage-bde.exe", $"-on {windowsLetter}: -UsedSpaceOnly"); onOk = true; }
		catch (Exception ex) { onOutput = "manage-bde -on failed: " + ex.Message; }
		Log("BitLocker enable output: " + onOutput.Trim());

		// Verify via a LOCALE-INDEPENDENT source. manage-bde -status prints localized text, so parsing English phrases
		// mis-reads EVERY non-English Windows as "not encrypted" - which would wrongly clear bitLockerEncrypting and let
		// an "eject when done" force-dismount the drive mid-conversion. Get-BitLockerVolume returns a VolumeStatus enum
		// (its .ToString() is invariant) plus a numeric EncryptionPercentage.
		await Task.Delay(2500);
		string volStatus = "", pctVal = "";
		try
		{
			string psOut = await RunProcessCaptureAsync("powershell.exe",
				"-NoProfile -Command " + QuoteArgument(
					$"$v=Get-BitLockerVolume -MountPoint '{windowsLetter}:'; \"$($v.VolumeStatus)|$($v.EncryptionPercentage)\""));
			var parts = psOut.Trim().Split('|');
			volStatus = parts.Length > 0 ? parts[0].Trim() : "";
			pctVal = parts.Length > 1 ? FormatEncryptionPercentage(parts[1]) : "";
		}
		catch (Exception ex) { Log("Get-BitLockerVolume status query failed: " + ex.Message); }
		Log("BitLocker status: " + (volStatus.Length > 0 ? volStatus + (pctVal.Length > 0 ? " (" + pctVal + " done)" : "") : "(status query unavailable)"));

		bool inProgress = volStatus.Equals("EncryptionInProgress", StringComparison.OrdinalIgnoreCase);
		bool encrypting = inProgress || volStatus.Equals("FullyEncrypted", StringComparison.OrdinalIgnoreCase);
		// Status query returned nothing recognizable but `-on` succeeded -> assume conversion started (it begins
		// immediately) rather than falsely reporting "not encrypted" and auto-ejecting the drive mid-encryption.
		if (!encrypting && onOk && volStatus.Length == 0) { inProgress = true; encrypting = true; }
		Match pct = Regex.Match(pctVal, @"([\d\.]+%)");
		// If the user opted to remove the drive early, a non-paused conversion resumes automatically when the
		// clone boots (BitLocker's Drive Encryption service picks up unfinished, unpaused conversions on mount).
		if (inProgress && resumeAfterBoot)
		{
			bitLockerEncrypting = false; // safe to remove — it will continue on the clone
			Log("BitLocker encryption started on " + windowsLetter + ":" + (pct.Success ? " (" + pct.Groups[1].Value + " done)" : "") + ". You can remove the drive now — Windows will resume encryption automatically the first time the clone boots.");
		}
		else if (inProgress)
		{
			bitLockerEncrypting = true; // keep connected until 100%
			Log("BitLocker encryption is ACTIVE on " + windowsLetter + ":" + (pct.Success ? " (" + pct.Groups[1].Value + " done)" : "") + ". It continues in the background; do not unplug until it reaches 100% (manage-bde -status).");
		}
		else if (encrypting)
		{
			bitLockerEncrypting = false;
			Log("BitLocker reports the drive is already fully encrypted.");
		}
		else
		{
			bitLockerEncrypting = false;
			Log("WARNING: BitLocker encryption did NOT start on " + windowsLetter + ": — see the status above. The drive is NOT encrypted.");
			// The user asked for BitLocker and a recovery-key file was already written (implying the drive is
			// encrypted). If it is NOT actually being encrypted, surface it loudly instead of letting the caller
			// report success and auto-eject a stick the user believes is protected.
			throw new InvalidOperationException("BitLocker encryption did not start on " + windowsLetter + ": — the drive was created but is NOT encrypted, even though a recovery-key file was saved (" + keyPath + "). " + (onOutput.Trim().Length > 0 ? "manage-bde: " + onOutput.Trim() : "See the log for details."));
		}
	}

}
