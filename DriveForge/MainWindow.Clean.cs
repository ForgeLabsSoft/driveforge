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
	[System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
	private static extern int SHQueryRecycleBin(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

	[System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
	private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

	private bool _cleanBusy;

	private List<CleanCategory> BuildCleanCategories() => new()
	{
		// System
		new() { Key = "Temp",      LabelKey = "ChkCleanTemp",      GroupKey = "CcGrpSystem",  DescKey = "CcDescTemp",     Risk = 0, IsChecked = true },
		new() { Key = "Thumbs",    LabelKey = "ChkCleanThumbs",    GroupKey = "CcGrpSystem",  DescKey = "CcDescThumbs",   Risk = 0, IsChecked = true },
		new() { Key = "Recycle",   LabelKey = "ChkCleanRecycle",   GroupKey = "CcGrpSystem",  DescKey = "CcDescRecycle",  Risk = 0, RecycleBin = true, IsChecked = true },
		new() { Key = "Crashes",   LabelKey = "CcCrashes",         GroupKey = "CcGrpSystem",  DescKey = "CcDescCrashes",  Risk = 0 },
		new() { Key = "Prefetch",  LabelKey = "ChkCleanPrefetch",  GroupKey = "CcGrpSystem",  DescKey = "CcDescPrefetch", Risk = 1 },
		new() { Key = "FontCache", LabelKey = "CcFontCache",       GroupKey = "CcGrpSystem",  DescKey = "CcDescFontCache",Risk = 1 },
		// Windows
		new() { Key = "Update",      LabelKey = "ChkCleanUpdate", GroupKey = "CcGrpWindows", DescKey = "CcDescUpdate",      Risk = 1 },
		new() { Key = "DeliveryOpt", LabelKey = "CcDeliveryOpt",  GroupKey = "CcGrpWindows", DescKey = "CcDescDeliveryOpt", Risk = 1 },
		new() { Key = "WinLogs",     LabelKey = "CcWinLogs",      GroupKey = "CcGrpWindows", DescKey = "CcDescWinLogs",     Risk = 1 },
		// Browsers
		new() { Key = "Browser",   LabelKey = "ChkCleanBrowser",   GroupKey = "CcGrpBrowsers", DescKey = "CcDescBrowser",  Risk = 1 },
		// Apps
		new() { Key = "AppCache",  LabelKey = "CcAppCache",        GroupKey = "CcGrpApps",     DescKey = "CcDescAppCache", Risk = 1 },
		// Privacy
		new() { Key = "Recent",        LabelKey = "ChkCleanRecent",    GroupKey = "CcGrpPrivacy", DescKey = "CcDescRecent",    Risk = 1 },
		new() { Key = "Dns",           LabelKey = "ChkCleanDns",       GroupKey = "CcGrpPrivacy", DescKey = "CcDescDns",       Risk = 0, DnsCache = true },
		new() { Key = "Clipboard",     LabelKey = "ChkCleanClipboard", GroupKey = "CcGrpPrivacy", DescKey = "CcDescClipboard", Risk = 0, Clipboard = true },
		new() { Key = "ActivityHist",  LabelKey = "CcActivityHist",    GroupKey = "CcGrpPrivacy", DescKey = "CcDescActivity",  Risk = 2 },
		new() { Key = "MruHistory",    LabelKey = "CcMruHistory",      GroupKey = "CcGrpPrivacy", DescKey = "CcDescMru",       Risk = 2,
			RegKeys = new[] {
				@"Software\Microsoft\Windows\CurrentVersion\Explorer\RunMRU",
				@"Software\Microsoft\Windows\CurrentVersion\Explorer\RecentDocs",
				@"Software\Microsoft\Windows\CurrentVersion\Explorer\TypedPaths",
				@"Software\Microsoft\Windows\CurrentVersion\Explorer\WordWheelQuery",
				@"Software\Microsoft\Windows\CurrentVersion\Explorer\ComDlg32\OpenSavePidlMRU",
				@"Software\Microsoft\Windows\CurrentVersion\Explorer\ComDlg32\LastVisitedPidlMRU",
			} },
	};

	private System.Collections.ObjectModel.ObservableCollection<CleanCategory>? _cleanCats;

	private System.ComponentModel.ICollectionView? _cleanView;

	private bool _cleanAdvanced;

	// Builds the data-driven category list once and binds it (grouped, advanced-filtered) to the tree ItemsControl.
	private void EnsureCleanCategories()
	{
		if (_cleanCats == null)
		{
			_cleanCats = new System.Collections.ObjectModel.ObservableCollection<CleanCategory>(BuildCleanCategories());
			foreach (var c in _cleanCats) c.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(CleanCategory.IsChecked)) RecomputeCleanTotal(); };
			var cvs = new System.Windows.Data.CollectionViewSource { Source = _cleanCats };
			cvs.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(CleanCategory.Group)));
			_cleanView = cvs.View;
			_cleanView.Filter = o => o is CleanCategory cc && IsCleanVisible(cc);
			if (CleanCatItems != null) CleanCatItems.ItemsSource = _cleanView;
		}
		RefreshCleanLabels();
		RecomputeCleanTotal();
	}

	// Re-applies localized label/desc/group on each category (call on language change too).
	private void RefreshCleanLabels()
	{
		if (_cleanCats == null) return;
		foreach (var c in _cleanCats) { c.Label = L(c.LabelKey); c.Desc = L(c.DescKey); c.Group = L(c.GroupKey); }
		_cleanView?.Refresh();
	}

	/// <summary>Is this category on screen? One predicate: the view's filter, Select all, and the total
	/// on the button all ask the same question, so none of them can answer it differently.</summary>
	private bool IsCleanVisible(CleanCategory c) => _cleanAdvanced || c.Risk == 0;

	/// <summary>Exactly what a run would clean: ticked AND on screen. The run always used this rule; the
	/// button's total and Select all each had their own, which is how the button came to promise bytes
	/// the run would not touch.</summary>
	private IEnumerable<CleanCategory> SelectedCleanCategories() =>
		_cleanCats == null ? Enumerable.Empty<CleanCategory>()
			: _cleanCats.Where(c => c.IsChecked && IsCleanVisible(c));

	private void RecomputeCleanTotal()
	{
		if (_cleanCats == null || CleanRunButton == null) return;
		long sum = SelectedCleanCategories().Where(c => c.Size > 0).Sum(c => c.Size);
		CleanRunButton.Content = sum > 0 ? string.Format(L("CleanBtnTotal"), FormatBytes(sum)) : L("CleanRunButton");
	}

	// The line Analyze last wrote, so toggling Advanced afterwards rewrites ITS line and leaves a run's
	// "Done - freed ..." or a Stop notice alone.
	private string _cleanAnalyzeLine = "";

	// The last run's numbers, so a language change can re-format its line instead of replacing it with a
	// different claim. ApplyLanguage used to overwrite it with Analyze's sentence: finish a clean, change
	// the language, and "Done - freed 1.2 GB (431 files removed)." became "About 3.4 GB can be freed."
	private (long Freed, int Files, long Binned, int BinnedFiles, int NotCleaned, bool Stopped)? _lastCleanRun;

	/// <summary>The finished run's line, built from the numbers rather than remembered as a sentence.
	/// Null when no run has finished since the last analysis.</summary>
	private string? CleanRunResultLine()
	{
		if (_lastCleanRun == null) return null;
		var r = _lastCleanRun.Value;
		string msg = r.Stopped
			? string.Format(L("CleanStopped"), FormatBytes(r.Freed), r.Files, r.NotCleaned)
			: string.Format(L("CleanDone"), FormatBytes(r.Freed), r.Files);
		if (r.BinnedFiles > 0)
			msg += " " + string.Format(L("CleanDoneRecycled"), FormatBytes(r.Binned), r.BinnedFiles);
		return msg;
	}

	/// <summary>
	/// Re-states what this screen can free. "About X can be freed." used to be the sum of EVERY
	/// category, including the ones hidden behind Advanced - a promise the Clean button had no way of
	/// keeping, since a run only ever touched what was on screen. The actionable total goes first and
	/// what is behind Advanced is named rather than folded in.
	///
	/// Re-derived from the sizes already measured, so flipping Advanced costs nothing.
	/// </summary>
	private void UpdateCleanAnalyzeLine(bool force = false)
	{
		if (_cleanCats == null || CleanStatusText == null || _cleanAnalyzeLine.Length == 0 && !force) return;
		if (!force && !string.Equals(CleanStatusText.Text, _cleanAnalyzeLine, StringComparison.Ordinal))
			return;
		long here = _cleanCats.Where(c => IsCleanVisible(c) && c.Size > 0).Sum(c => c.Size);
		long hidden = _cleanCats.Where(c => !IsCleanVisible(c) && c.Size > 0).Sum(c => c.Size);
		string line = string.Format(L("CleanAnalyzeResult"), FormatBytes(here));
		if (hidden > 0) line += " " + string.Format(L("CleanAnalyzeAdvanced"), FormatBytes(hidden));
		_cleanAnalyzeLine = line;
		CleanStatusText.Text = line;
	}

	private void CleanRecommended_Click(object sender, RoutedEventArgs e)
	{
		EnsureCleanCategories();
		if (_cleanCats == null) return;
		foreach (var c in _cleanCats) c.IsChecked = c.Risk == 0; // green only
	}

	private void CleanAdvancedToggle_Click(object sender, RoutedEventArgs e)
	{
		_cleanAdvanced = (sender as CheckBox)?.IsChecked == true;
		_cleanView?.Refresh();
		// Both numbers on this screen depend on what is visible, so neither may survive the toggle unchanged.
		RecomputeCleanTotal();
		UpdateCleanAnalyzeLine();
	}

	private void ShowCleanView()
	{
		if (LeftPanelScroll == null) return;
		_toolsView = false;
		LeftPanelScroll.Visibility = Visibility.Collapsed;
		DiagnosticPanel.Visibility = Visibility.Collapsed;
		if (MultiBootPanel != null) MultiBootPanel.Visibility = Visibility.Collapsed;
		if (ExportVhdxPanel != null) ExportVhdxPanel.Visibility = Visibility.Collapsed;
		if (DownloadIsoPanel != null) DownloadIsoPanel.Visibility = Visibility.Collapsed;
		if (RecoverPanel != null) RecoverPanel.Visibility = Visibility.Collapsed;
		if (CleanPanel != null) CleanPanel.Visibility = Visibility.Visible;
		StartButton.Visibility = Visibility.Collapsed;
		PauseButton.Visibility = Visibility.Collapsed;
		StopButton.Visibility = Visibility.Collapsed;
		StartHintText.Visibility = Visibility.Collapsed;
	}

	private void NavClean_Click(object sender, RoutedEventArgs e)
	{
		ShowCleanView();
		EnsureCleanCategories();
		HighlightNav(NavClean);
		if (AnalyzePathBox != null && string.IsNullOrEmpty(AnalyzePathBox.Text))
			AnalyzePathBox.Text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
	}

	private void CleanSelectAll_Click(object sender, RoutedEventArgs e)
	{
		EnsureCleanCategories();
		if (_cleanCats == null) return;
		foreach (var c in _cleanCats) if (IsCleanVisible(c)) c.IsChecked = true;   // only what's visible
	}

	// HARD SAFETY GUARD for every clean target. Refuses a path that IS a drive root, the user profile, the Windows
	// directory, or a top-level user-data / AppData folder — never their children.
	// Why this must exist: Path.GetTempPath() is documented to fall back TMP -> TEMP -> USERPROFILE -> Windows dir.
	// If TMP and TEMP are both unset (a scrubbed/corrupt environment, or a user editing them by hand), it returns
	// %USERPROFILE% — and the "Temp" category is green, "safe to delete", ticked by DEFAULT and part of Recommended.
	// Without this guard, one ordinary click would recursively delete Documents, Desktop, Pictures and Downloads.
	// Fail CLOSED: anything we cannot resolve is treated as unsafe.
	private static bool IsUnsafeCleanRoot(string dir)
	{
		try
		{
			if (string.IsNullOrWhiteSpace(dir)) return true;
			string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			if (full.Length <= 2) return true;                                             // "C:" and shorter
			string root = (Path.GetPathRoot(full) ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return true; // a bare drive root
			foreach (var sf in new[]
			{
				Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.Windows, Environment.SpecialFolder.System,
				Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.Desktop, Environment.SpecialFolder.DesktopDirectory,
				Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos,
				Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
				Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData,
				Environment.SpecialFolder.CommonApplicationData,
			})
			{
				string p = Environment.GetFolderPath(sf);
				if (string.IsNullOrEmpty(p)) continue;
				string pf = Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
				if (string.Equals(full, pf, StringComparison.OrdinalIgnoreCase)) return true;
				// A folder that CONTAINS one of these is no temp folder either: TMP=C:\Users would walk into every profile.
				if (pf.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
			}
			// ...and nothing a temp sweep is for lives inside the system folder, Program Files or the person's own document folders.
			foreach (var sf in new[] { Environment.SpecialFolder.System, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.MyDocuments,
				Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos })
			{
				string p = Environment.GetFolderPath(sf);
				if (string.IsNullOrEmpty(p)) continue;
				string pf = Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
				if (full.StartsWith(pf + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
			}
			return false;
		}
		catch { return true; }
	}

	// The folder a .NET single-file app unpacks itself into, and runs from.
	//
	// DriveForge's own release IS such an exe (PublishSingleFile + IncludeNativeLibrariesForSelfExtract), so at
	// startup it writes its native libraries and mixed-mode assemblies under %TEMP%\.net\<app>\<hash>\ and
	// executes them from there. The "Temporary files" category walks Path.GetTempPath() recursively - so the
	// sweep was deleting the code of the very process running it. MEASURED on the published exe: 12 of the 15
	// extracted files went, vcruntime140_cor3.dll among them, and closing the app then threw
	// DllNotFoundException out of a mixed-mode module's CRT teardown - which is what a user reported, with a
	// crash log identical to the one reproduced here.
	//
	// Not only ours, either: every single-file .NET app on the machine extracts under the same base, and the
	// name is theirs to choose (DOTNET_BUNDLE_EXTRACT_BASE_DIR), so that variable is read before the default.
	// What lives there is a running program's code, not rubbish, and the few MB are not worth breaking one.
	private static readonly string _bundleExtractBase = BundleExtractBase();

	private static string BundleExtractBase()
	{
		try
		{
			string b = Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR") ?? "";
			if (b.Trim().Length == 0) b = Path.Combine(Path.GetTempPath(), ".net");
			return Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		}
		catch { return ""; }
	}


	/// <summary>True for the single-file extraction base itself and anything under it. Fails CLOSED.</summary>
	private static bool IsLiveProgramCodeDir(string dir)
	{
		if (_bundleExtractBase.Length == 0) return false;   // could not resolve it: nothing to exclude
		try
		{
			string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			if (System.IO.Path.GetFileName(full).StartsWith(ElevatedTemp.FolderPrefix, StringComparison.OrdinalIgnoreCase)) return true;
			if (string.Equals(full, _bundleExtractBase, StringComparison.OrdinalIgnoreCase)) return true;
			return full.StartsWith(_bundleExtractBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
		}
		catch { return true; }
	}


	// Enumerates files safely (no throw) under a folder, optionally recursing, optionally by pattern.
	private static IEnumerable<string> SafeFiles(string dir, string pattern = "*", bool recurse = true, bool forDeletion = true)
	{
		if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) yield break;
		if (forDeletion && IsUnsafeCleanRoot(dir)) yield break;   // never enumerate a profile/root as a "temp" folder
		if (IsLiveProgramCodeDir(dir)) yield break;   // never sweep a running program out of its own folder
		if (forDeletion && IsReparseDirectory(dir)) yield break;   // a "temp" folder that is a link would be emptied out of wherever it leads
		var stack = new Stack<string>();
		stack.Push(dir);
		while (stack.Count > 0)
		{
			string cur = stack.Pop();
			string[] files;
			try { files = Directory.GetFiles(cur, pattern); } catch { files = Array.Empty<string>(); }
			foreach (var f in files) yield return f;
			if (recurse)
			{
				string[] subs;
				try { subs = Directory.GetDirectories(cur); } catch { subs = Array.Empty<string>(); }
				// Skip junctions / symlinks: they double-count files and a cyclic reparse point would loop forever.
				foreach (var s in subs)
				{
					try { if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0) continue; } catch { }
					// Checked on the way DOWN as well: %TEMP%\.net is reached as a CHILD of the temp folder, so a
					// guard only at the entry point would never see it.
					if (IsLiveProgramCodeDir(s)) continue;
					stack.Push(s);
				}
			}
		}
	}

	// Chromium + Firefox on-disk cache folders that actually exist on this PC.
	private static List<string> BrowserCacheDirs()
	{
		string local = UserAppDataRoots().Local;
		var dirs = new List<string>();
		var bases = new[]
		{
			Path.Combine(local, @"Microsoft\Edge\User Data"),
			Path.Combine(local, @"Google\Chrome\User Data"),
			Path.Combine(local, @"BraveSoftware\Brave-Browser\User Data"),
			Path.Combine(local, @"Vivaldi\User Data"),
		};
		foreach (var b in bases)
		{
			if (!Directory.Exists(b)) continue;
			var profiles = new List<string> { "Default" };
			try { profiles.AddRange(Directory.GetDirectories(b, "Profile *").Select(Path.GetFileName).Where(n => n != null)!); } catch { }
			foreach (var p in profiles)
				foreach (var sub in new[] { "Cache", "Code Cache", "GPUCache" })
				{
					string c = Path.Combine(b, p, sub);
					if (Directory.Exists(c)) dirs.Add(c);
				}
		}
		string ffProfiles = Path.Combine(local, @"Mozilla\Firefox\Profiles");
		if (Directory.Exists(ffProfiles))
			try { foreach (var prof in Directory.GetDirectories(ffProfiles)) { string c = Path.Combine(prof, "cache2"); if (Directory.Exists(c)) dirs.Add(c); } } catch { }
		return dirs;
	}

	/// <summary>The Recycle Bin across ALL drives (a null root means every drive, which is also what
	/// SHEmptyRecycleBin is called with): its size and how many items are in it.</summary>
	private static (long Bytes, long Items) RecycleBinContents()
	{
		var info = new SHQUERYRBINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<SHQUERYRBINFO>() };
		try { if (SHQueryRecycleBin(null, ref info) == 0) return (info.i64Size, info.i64NumItems); } catch { }
		return (0L, 0L);
	}

	private static long RecycleBinSize() => RecycleBinContents().Bytes;

	private static long CategorySize(CleanCategory c)
	{
		if (c.RecycleBin) return RecycleBinSize();
		if (c.DnsCache || c.Clipboard || c.RegKeys.Length > 0) return 0;
		long total = 0;
		foreach (var f in StaticCleanTargets(c.Key)) { try { total += new FileInfo(f).Length; } catch { } }
		return total;
	}

	// Static mirror used from background threads (CleanTargets touches no instance state, but keep it explicit).
	private static IEnumerable<string> StaticCleanTargets(string key)
	{
		var (local, roaming) = UserAppDataRoots();
		string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
		switch (key)
		{
			case "Temp":
				// This account's %TEMP%, the person at the keyboard's (when that is someone else), and Windows's - each once.
				foreach (var d in new[] { Path.GetTempPath(), Path.Combine(local, "Temp"), Path.Combine(win, "Temp") }
					.Select(p => p.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase))
					foreach (var f in SafeFiles(d)) yield return f;
				break;
			case "Recent":
			{
				// NON-recursive on purpose. Recent\ has two subfolders: AutomaticDestinations (the "recent" half of
				// jump lists = history, fair game) and CustomDestinations (the user's PINNED jump-list items). A
				// recursive sweep deleted the pinned ones too — contradicting this category's own description, which
				// promises only to clear recent-documents HISTORY.
				string recent = Path.Combine(roaming, @"Microsoft\Windows\Recent");
				foreach (var f in SafeFiles(recent, "*", false)) yield return f;
				foreach (var f in SafeFiles(Path.Combine(recent, "AutomaticDestinations"), "*", false)) yield return f;
				break;
			}
			case "Thumbs":
			{
				string ex = Path.Combine(local, @"Microsoft\Windows\Explorer");
				foreach (var f in SafeFiles(ex, "thumbcache_*.db", false)) yield return f;
				foreach (var f in SafeFiles(ex, "iconcache_*.db", false)) yield return f;
				break;
			}
			case "Browser":
				foreach (var d in BrowserCacheDirs())
					foreach (var f in SafeFiles(d)) yield return f;
				break;
			case "Prefetch":
				foreach (var f in SafeFiles(Path.Combine(win, "Prefetch"), "*.pf", false)) yield return f;
				break;
			case "Update":
				foreach (var f in SafeFiles(Path.Combine(win, @"SoftwareDistribution\Download"))) yield return f;
				break;
			case "Crashes":
			{
				string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
				foreach (var d in new[]
				{
					Path.Combine(local, "CrashDumps"),
					Path.Combine(local, @"Microsoft\Windows\WER\ReportArchive"),
					Path.Combine(local, @"Microsoft\Windows\WER\ReportQueue"),
					Path.Combine(pd, @"Microsoft\Windows\WER\ReportArchive"),
					Path.Combine(pd, @"Microsoft\Windows\WER\ReportQueue"),
					Path.Combine(win, "Minidump"),
				})
					foreach (var f in SafeFiles(d)) yield return f;
				string memdmp = Path.Combine(win, "MEMORY.DMP");
				if (File.Exists(memdmp)) yield return memdmp;
				break;
			}
			case "FontCache":
			{
				// The Windows font cache lives in the FontCache SERVICE's own profile — NOT in the user's
				// LocalAppData, where this used to look. That path does not exist on modern Windows, so the
				// category was a permanent no-op that still advertised itself as needing administrator.
				foreach (var f in SafeFiles(Path.Combine(win, @"ServiceProfiles\LocalService\AppData\Local\FontCache"), "*", false)) yield return f;
				string fntCache = Path.Combine(win, @"System32\FNTCACHE.DAT");
				if (File.Exists(fntCache)) yield return fntCache;
				break;
			}
			case "DeliveryOpt":
			{
				string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
				foreach (var f in SafeFiles(Path.Combine(pd, @"Microsoft\Windows\DeliveryOptimization\Cache"))) yield return f;
				break;
			}
			case "WinLogs":
			{
				foreach (var d in new[] { Path.Combine(win, @"Logs\CBS"), Path.Combine(win, @"Logs\DISM"), Path.Combine(win, "Panther") })
					foreach (var f in SafeFiles(d)) yield return f;
				break;
			}
			case "AppCache":
				foreach (var d in AppCacheDirs())
					foreach (var f in SafeFiles(d)) yield return f;
				break;
			case "ActivityHist":
				foreach (var f in SafeFiles(Path.Combine(local, "ConnectedDevicesPlatform"), "ActivitiesCache.db*", true)) yield return f;
				break;
		}
	}

	// Electron/app cache folders (Teams, Discord, Spotify, VS Code) that actually exist — they can reach multiple GB.
	private static List<string> AppCacheDirs()
	{
		var (local, roaming) = UserAppDataRoots();
		var cand = new[]
		{
			Path.Combine(roaming, @"discord\Cache"), Path.Combine(roaming, @"discord\Code Cache"), Path.Combine(roaming, @"discord\GPUCache"),
			Path.Combine(local, @"Spotify\Data"), Path.Combine(local, @"Spotify\Storage"),
			Path.Combine(roaming, @"Code\Cache"), Path.Combine(roaming, @"Code\CachedData"), Path.Combine(roaming, @"Code\Code Cache"), Path.Combine(roaming, @"Code\GPUCache"),
			Path.Combine(local, @"Packages\MSTeams_8wekyb3d8bbwe\LocalCache\Microsoft\MSTeams\EBWebView\Default\Cache"),
			Path.Combine(local, @"Microsoft\Teams\Cache"),
		};
		return cand.Where(Directory.Exists).ToList();
	}

	// Instance (not static) so the loop can poll stopRequested — a clean must be abortable.
	private (long Bytes, int Count) DeleteTargets(string key, bool toRecycle)
	{
		long bytes = 0; int count = 0;
		foreach (var f in StaticCleanTargets(key))
		{
			if (stopRequested) break;   // a 40 GB %TEMP% clean was previously unstoppable once started
			try
			{
				long len = 0; try { len = new FileInfo(f).Length; } catch { }
				try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
				if (toRecycle) Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(f, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
				else File.Delete(f);
				bytes += len; count++;
			}
			catch { } // file in use or access denied → skip it
		}
		// Tidy up the empty sub-folder skeleton left behind, so %TEMP% etc. don't look "uncleaned" afterwards.
		if (!stopRequested) foreach (var root in CleanRecursiveRoots(key)) RemoveEmptyDirs(root);   // Stop ends the tidy-up too
		return (bytes, count);
	}

	// Recursive roots whose now-empty sub-folders are worth removing after a clean (never the root itself).
	private static IEnumerable<string> CleanRecursiveRoots(string key)
	{
		string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
		string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
		switch (key)
		{
			case "Temp": yield return Path.GetTempPath(); yield return Path.Combine(win, "Temp"); break;
			case "Browser": foreach (var d in BrowserCacheDirs()) yield return d; break;
			case "Update": yield return Path.Combine(win, @"SoftwareDistribution\Download"); break;
			case "AppCache": foreach (var d in AppCacheDirs()) yield return d; break;
			case "DeliveryOpt": yield return Path.Combine(pd, @"Microsoft\Windows\DeliveryOptimization\Cache"); break;
			case "WinLogs": yield return Path.Combine(win, @"Logs\CBS"); yield return Path.Combine(win, @"Logs\DISM"); break;
		}
	}

	// Deletes empty sub-directories under root (deepest first), skipping junctions; never removes root itself.
	private static void RemoveEmptyDirs(string root)
	{
		if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;
		if (IsUnsafeCleanRoot(root)) return;   // same guard as SafeFiles: never strip the profile's folder skeleton
		if (IsReparseDirectory(root)) return;   // a root that is a link would have the empty folders of wherever it leads removed
		var all = new List<string>();
		var stack = new Stack<string>(); stack.Push(root);
		int guard = 0;
		while (stack.Count > 0 && guard++ < 200000)
		{
			string cur = stack.Pop();
			string[] subs; try { subs = Directory.GetDirectories(cur); } catch { continue; }
			foreach (var s in subs)
			{
				try { if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0) continue; } catch { }
				all.Add(s); stack.Push(s);
			}
		}
		foreach (var d in all.OrderByDescending(x => x.Length))
			try { if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d, false); } catch { }
	}

	private static void FlushDns()
	{
		try
		{
			var psi = new ProcessStartInfo(ResolveSystemTool("ipconfig.exe"), "/flushdns") { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden };
			using var p = Process.Start(psi); p?.WaitForExit(8000);
		}
		catch { }
	}

	private async void CleanAnalyze_Click(object sender, RoutedEventArgs e)
	{
		if (_cleanBusy) return;
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		EnsureCleanCategories();
		if (_cleanCats == null) return;
		_cleanBusy = true; UpdateSleepBlock();   // sizing every category can take a while and never goes through SetBusy
		if (CleanAnalyzeButton != null) CleanAnalyzeButton.IsEnabled = false;
		if (CleanRunButton != null) CleanRunButton.IsEnabled = false;
		try
		{
			var cats = _cleanCats.ToList();
			// A new measurement supersedes the previous run's line, so a later language change re-derives
		// what this screen is claiming now rather than a stale result.
		_lastCleanRun = null;
		if (CleanStatusText != null) CleanStatusText.Text = L("CleanAnalyzing");
			foreach (var c in cats) if (!c.DnsCache && !c.Clipboard && c.RegKeys.Length == 0) c.SizeText = "…";
			// Size every category concurrently (CategorySize is static + side-effect-free), update labels as they land.
			var jobs = cats.Select(c => (cat: c, task: Task.Run(() => CategorySize(c)))).ToList();
			long grand = 0;
			foreach (var (cat, task) in jobs)
			{
				long size = await task;
				grand += size;   // every category, including the ones Advanced hides
				cat.Size = size;
				cat.SizeText = (cat.DnsCache || cat.Clipboard || cat.RegKeys.Length > 0) ? "" : FormatBytes(size);
			}
			RecomputeCleanTotal();
			// grand is every category's size, which is what the list needs; the LINE states what this screen
			// can actually free, plus what is sitting behind Advanced.
			UpdateCleanAnalyzeLine(force: true);
		}
		finally
		{
			_cleanBusy = false; UpdateSleepBlock();
			if (CleanAnalyzeButton != null) CleanAnalyzeButton.IsEnabled = true;
			if (CleanRunButton != null) CleanRunButton.IsEnabled = true;
		}
	}

	private async void CleanRun_Click(object sender, RoutedEventArgs e)
	{
		if (_cleanBusy) return;
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		EnsureCleanCategories();
		if (_cleanCats == null) return;
		// Ticked AND on screen - hidden advanced items are not acted on. This rule now lives in one place,
		// because the button's total and Select all each used to carry their own copy of it.
		var cats = SelectedCleanCategories().ToList();
		if (cats.Count == 0) { if (CleanStatusText != null) CleanStatusText.Text = L("CleanNothingSelected"); return; }
		string sel = string.Join("\n", cats.Select(c => "• " + c.Label));
		// Extra warning when an advanced (red) privacy item is included.
		string warn = cats.Any(c => c.Risk == 2) ? "\n\n⚠ " + L("CleanRedWarn") : "";
		if (MessageBox.Show(this, L("CleanConfirmBody") + "\n\n" + sel + warn, L("CleanConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
		bool toRecycle = CleanToRecycleCheck?.IsChecked == true;
		// Go through SetBusy, not the raw field: setting isBusy directly left every other destructive tool (Start,
		// drive tools, kit) still ENABLED during a multi-minute clean, and left Stop greyed out so the run could not
		// be aborted. SetBusy disables those and enables Stop, which the delete loop now polls.
		_cleanBusy = true; stopRequested = false;
		SetBusy(busy: true, L("BzCleaning"));
		// SetBusy enables Pause for ops that support it — the clean loop does NOT honour isPaused, so leaving it
		// enabled would let the user press Pause, see "Paused", and have files keep being deleted anyway. Also make
		// Stop actually REACHABLE: ShowCleanView collapses the shared Start/Pause/Stop row, so SetBusy was only
		// enabling an invisible button and the loop's stopRequested poll could never fire.
		if (PauseButton != null) PauseButton.IsEnabled = false;
		if (StopButton != null) { StopButton.Visibility = Visibility.Visible; StopButton.IsEnabled = true; }
		if (CleanAnalyzeButton != null) CleanAnalyzeButton.IsEnabled = false;
		if (CleanRunButton != null) CleanRunButton.IsEnabled = false;
		try
		{
			long freed = 0; int filesDeleted = 0;
			long binnedBytes = 0; int binnedFiles = 0;   // moved to the Recycle Bin: relocated, NOT freed
			ProgressBar.Value = 0.0; progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			int doneCats = 0;
			if (cats.Any(c => c.Clipboard)) { try { Clipboard.Clear(); } catch { } }
			foreach (var c in cats)
			{
				// Stop must abort the IRREVERSIBLE categories too, not just the file loop: emptying the Recycle Bin
				// and clearing registry MRUs cannot be undone, so continuing them after Stop is the worst outcome.
				if (stopRequested) break;
				ProgressBar.Value = 100.0 * doneCats++ / cats.Count;
				if (CleanStatusText != null) CleanStatusText.Text = string.Format(L("CleanCleaningX"), c.Label);
				if (c.RecycleBin)
				{
					// "Send to Recycle Bin (so I can restore)" + the Recycle Bin category in the SAME run is a direct
					// contradiction: we would move the user's files to the bin for safekeeping and then empty the bin
					// (all drives, no confirmation) seconds later, destroying exactly what they asked to keep — while
					// the summary still told them it was restorable. Honour the safety net: skip emptying the bin.
					if (toRecycle) { if (CleanStatusText != null) CleanStatusText.Text = L("CleanBinKept"); continue; }
					// Count the bin's ITEMS too. Only its bytes were added, so a run that emptied a 2 GB bin and
					// nothing else reported "Done - freed 2.0 GB (0 files removed)" - freeing gigabytes by removing
					// nothing. SHQUERYRBINFO has carried i64NumItems all along; it was never read.
					var (before, beforeItems) = RecycleBinContents();
					int hr = await Task.Run(() => { try { return SHEmptyRecycleBin(IntPtr.Zero, null, 0x7u); } catch { return -1; } });
					if (hr == 0) { freed += before; filesDeleted += (int)Math.Min(int.MaxValue, beforeItems); }
					c.Size = 0; c.SizeText = FormatBytes(hr == 0 ? 0 : RecycleBinSize());
					continue;
				}
				if (c.DnsCache) { await Task.Run(FlushDns); continue; }
				if (c.Clipboard) continue;
				if (c.RegKeys.Length > 0) { string[] rk = c.RegKeys; await Task.Run(() => ClearRegistryValues(rk)); continue; }
				string key = c.Key; bool rec = toRecycle;
				var res = await Task.Run(() => DeleteTargets(key, rec));
				// Recycling MOVES bytes into $Recycle.Bin — it frees NOTHING. Counting them as "freed" both lied and
				// double-counted them: the Recycle Bin category later empties the bin and counts the same bytes again.
				if (rec) { binnedBytes += res.Bytes; binnedFiles += res.Count; }
				else { freed += res.Bytes; filesDeleted += res.Count; }
				// Show what is actually LEFT (locked/in-use files are skipped), instead of flatly claiming 0 B and
				// contradicting the status line that just said some files could not be removed.
				long leftover = Math.Max(0, c.Size - res.Bytes);
				c.Size = leftover; c.SizeText = FormatBytes(leftover);
				if (stopRequested) doneCats--;   // Stop pressed while this category was being cleaned: it was cut short, so it is not counted as done
			}
			// A run the person stopped is not a finished one. The bar must not read 100% and the line must not
			// say "Done" while the items it never reached are still sitting in the list, ticked, looking as
			// though they had been dealt with. doneCats counts the ones that actually completed.
			int notCleaned = Math.Max(0, cats.Count - doneCats);
			if (!stopRequested) ProgressBar.Value = 100.0;
			RecomputeCleanTotal();
			_lastCleanRun = (freed, filesDeleted, binnedBytes, binnedFiles, notCleaned, stopRequested);
			if (CleanStatusText != null) CleanStatusText.Text = CleanRunResultLine() ?? "";
		}
		finally
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			ResetProgressWidgets();   // bar AND label AND stats line — zeroing only the bar left e.g. "86%" beside an empty one
			_cleanBusy = false; SetBusy(busy: false);
			// Only hide it if the CLEAN view is still the one on screen. StopButton is the shared footer control, so
			// collapsing it unconditionally from this operation's finally left the next destructive operation with no
			// abort control at all: start a Clean, switch to a workflow task while it finishes, and the wipe or clone
			// you start next has no Stop button until you re-select the task in the sidebar.
			if (StopButton != null && CleanPanel?.Visibility == Visibility.Visible)
				StopButton.Visibility = Visibility.Collapsed;
			if (CleanAnalyzeButton != null) CleanAnalyzeButton.IsEnabled = true;
			if (CleanRunButton != null) CleanRunButton.IsEnabled = true;
		}
	}

	[System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

	[System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

	[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool CloseHandle(IntPtr h);

	// SID of the user actually sitting at the machine, taken from the owner of explorer.exe. Needed because this app
	// is requireAdministrator: when a STANDARD user elevates it with a DIFFERENT admin account's credentials, the
	// process token belongs to that ADMIN — so Registry.CurrentUser is the admin's hive, not the real user's.
	[System.Runtime.InteropServices.DllImport("kernel32.dll")]
	private static extern uint WTSGetActiveConsoleSessionId();

	private static string? TryGetInteractiveUserSid()
	{
		try
		{
			// Only the CONSOLE session's explorer.exe. Taking the first explorer found would, with fast user switching
			// or RDP, resolve a DIFFERENT logged-on user — and we would then clear THAT person's history instead of
			// the one sitting at the machine. If we can't identify the console session, resolve nothing and let the
			// caller fall back to HKCU rather than guess at someone's hive.
			uint consoleSession = WTSGetActiveConsoleSessionId();
			if (consoleSession == 0xFFFFFFFF) return null;
			foreach (var p in Process.GetProcessesByName("explorer"))
			{
				try
				{
					using (p)
					{
						if (p.SessionId != consoleSession) continue;
						if (!OpenProcessToken(p.Handle, 0x0008 /* TOKEN_QUERY */, out IntPtr tok)) continue;
						try
						{
							GetTokenInformation(tok, 1 /* TokenUser */, IntPtr.Zero, 0, out int len);
							if (len <= 0) continue;
							IntPtr buf = System.Runtime.InteropServices.Marshal.AllocHGlobal(len);
							try
							{
								if (!GetTokenInformation(tok, 1, buf, len, out _)) continue;
								IntPtr sidPtr = System.Runtime.InteropServices.Marshal.ReadIntPtr(buf); // TOKEN_USER.User.Sid
								return new System.Security.Principal.SecurityIdentifier(sidPtr).Value;
							}
							finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buf); }
						}
						finally { CloseHandle(tok); }
					}
				}
				catch { }
			}
		}
		catch { }
		return null;
	}

	// Where the person at the keyboard keeps their files. The app runs elevated, and when a standard user elevates it with
	// a DIFFERENT admin account, Environment.GetFolderPath answers for the ADMIN: "Clean" would measure and delete the
	// admin's browser caches and recent-file lists while the real user's stayed, and report success. The registry
	// categories already target the interactive user's hive (ClearRegistryValues); this is the same decision for files.
	// Pure so it can be tried: when the interactive SID is known and is not ours, and its profile folder is known, the
	// roots are under that profile; in every other case (same user, or no way to tell) they are the process's own.
	internal static (string Local, string Roaming) ResolveAppDataRoots(string? interactiveSid, string? ownSid, string? interactiveProfile, string ownLocal, string ownRoaming)
	{
		bool other = interactiveSid != null && ownSid != null && !string.Equals(interactiveSid, ownSid, StringComparison.OrdinalIgnoreCase);
		if (!other || string.IsNullOrWhiteSpace(interactiveProfile)) return (ownLocal, ownRoaming);
		return (Path.Combine(interactiveProfile, @"AppData\Local"), Path.Combine(interactiveProfile, @"AppData\Roaming"));
	}

	private static (string Local, string Roaming) UserAppDataRoots()
	{
		string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
		try
		{
			string? sid = TryGetInteractiveUserSid();
			string? mine = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
			string? profile = null;
			if (sid != null && mine != null && !string.Equals(sid, mine, StringComparison.OrdinalIgnoreCase))
			{
				using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid);
				profile = k?.GetValue("ProfileImagePath") as string;
				if (profile != null && !Directory.Exists(profile)) profile = null;   // a stale entry is not a folder to clean
			}
			return ResolveAppDataRoots(sid, mine, profile, local, roaming);
		}
		catch { return (local, roaming); }
	}

	// Clears the values + subkeys under the user's MRU keys (Run history, recent docs, typed paths, search terms). The
	// shell rebuilds them. Pinned items (CustomDestinations) are deliberately NOT touched.
	// The app always runs ELEVATED, so Registry.CurrentUser is the hive of whoever's credentials elevated it. On a
	// shared PC (standard user + separate admin account) that is the ADMIN's hive: the real user's history would be
	// left untouched while we reported success, and a stranger's history would be cleared instead. So target the
	// interactive user's hive explicitly whenever it differs; fall back to HKCU when we can't tell (the common
	// split-token case, where the SID is identical anyway).
	private static void ClearRegistryValues(string[] subkeys)
	{
		string? interactiveSid = TryGetInteractiveUserSid();
		string? mySid = null;
		try { mySid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value; } catch { }
		bool useHku = interactiveSid != null && mySid != null && !string.Equals(interactiveSid, mySid, StringComparison.OrdinalIgnoreCase);
		foreach (var sk in subkeys)
		{
			try
			{
				using var k = useHku
					? Microsoft.Win32.Registry.Users.OpenSubKey(interactiveSid + "\\" + sk, writable: true)
					: Microsoft.Win32.Registry.CurrentUser.OpenSubKey(sk, writable: true);
				if (k == null) continue;
				foreach (var v in k.GetValueNames()) { try { if (!string.IsNullOrEmpty(v)) k.DeleteValue(v, false); } catch { } }
				foreach (var sub in k.GetSubKeyNames()) { try { k.DeleteSubKeyTree(sub, false); } catch { } }
			}
			catch { }
		}
	}

	// Media type for an arbitrary path's drive, via the disk picker list (so secure-delete can be honest on SSD).
	private WipeMedia MediaForPath(string path)
	{
		try
		{
			// Resolve the path's REAL volume -> physical disk first. Keying off the drive LETTER alone reported the
			// HOST drive's media for anything under a mounted folder (e.g. C:\Vault, an NVMe volume with no letter of
			// its own, on a spinning C:) — which would claim a genuine in-place overwrite on flash.
			int diskNo = PhysicalDiskOfPath(path);
			if (diskNo >= 0)
				foreach (var it in DiskBox.Items)
					if (it is DiskItem dd && dd.Number == diskNo) return DetectWipeMedia(dd);
			char letter = char.ToUpperInvariant(Path.GetPathRoot(path)?.FirstOrDefault() ?? '\0');
			if (letter == '\0') return WipeMedia.Unknown;
			foreach (var it in DiskBox.Items)
				if (it is DiskItem d && d.DriveLetters.Any(c => char.ToUpperInvariant(c) == letter)) return DetectWipeMedia(d);
		}
		catch { }
		return WipeMedia.Unknown;
	}

	// True when an in-place overwrite CANNOT reach the file's original clusters. NTFS compressed, sparse and EFS-
	// encrypted files are relocated/re-allocated on write, so the original data stays on disk untouched — writing
	// zeros over them and reporting "securely erased" would be a lie.
	private static bool OverwriteCannotReachClusters(string path)
	{
		try
		{
			var a = File.GetAttributes(path);
			return (a & (FileAttributes.Compressed | FileAttributes.Encrypted | FileAttributes.SparseFile)) != 0;
		}
		catch { return false; }
	}

	// Securely erase a single file: overwrite-in-place then delete on HDD; on SSD/unknown just delete (overwrite
	// can't guarantee erasure on flash, and even on NTFS small/resident files + journal copies may remain).
	private async void CleanSecureDelete_Click(object sender, RoutedEventArgs e)
	{
		if (_cleanBusy) return;
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		var dlg = new Microsoft.Win32.OpenFileDialog { Title = L("SecureDelTitle"), CheckFileExists = true };
		if (dlg.ShowDialog(this) != true) return;
		string path = dlg.FileName;
		// A LINK is refused outright, as the folder shredder refuses one (ShredOne), whose comment states the
		// harm: overwriting through a link writes onto its TARGET, which may be on another drive, destroying
		// a file the person never selected, after which only the link is deleted.
		//
		// MEASURED on hardware, and the measurement narrowed the claim: handed a symbolic link, THIS picker
		// never passes it on. Microsoft.Win32.OpenFileDialog has DereferenceLinks = true by default, so the
		// path that arrives here is the TARGET's - the confirmation named the target, and the target is what
		// was erased. Honest, and not the disaster above. So this guard is defence in depth, not a live
		// bug fix: it covers any other way a path can reach this method (a drop, a path from elsewhere, a
		// future caller) and keeps the two shredders symmetrical. In the folder shredder the paths come
		// from walking a directory rather than from a picker, which is where it does happen.
		// IsFileLink, not the ReparsePoint attribute, for the reason that guard already records: the
		// attribute is also set on OneDrive placeholders, which are ordinary files.
		if (IsFileLink(path))
		{
			MessageBox.Show(this, string.Format(L("MbShredLinks"), 1).TrimStart(), L("SecureDelTitle"),
				MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}
		var media = MediaForPath(path);
		string expectedKey = PhysicalFileKey(path);   // which file this is, as the person saw it: the worker opens the path later and must find the same one
		// An in-place overwrite is only meaningful on a spinning disk AND on a file whose clusters it can actually
		// reach — a compressed/sparse/EFS file gets re-allocated on write, leaving the original clusters intact.
		bool noReach = OverwriteCannotReachClusters(path);
		string body = string.Format(L("SecureDelBody"), Path.GetFileName(path))
			+ (media != WipeMedia.Hdd ? "\n\n" + L("SecureDelSsdNote") : "")
			+ (noReach ? "\n\n" + L("SecureDelNoReachNote") : "");
		if (MessageBox.Show(this, body, L("SecureDelTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		_cleanBusy = true; SetBusy(busy: true, L("SecureDelWorking"));   // via SetBusy so other destructive tools are locked out
		try
		{
			if (CleanStatusText != null) CleanStatusText.Text = L("SecureDelWorking");
			bool overwrite = media == WipeMedia.Hdd && !noReach;
			await Task.Run(() => SecureDeleteFile(path, overwrite, expectedKey));
			// With no overwrite this was an ordinary delete, and calling it a secure one is the claim the
			// dialog above had just declined to make. That dialog is read before deciding; this line is what
			// the person is left looking at.
			if (CleanStatusText != null) CleanStatusText.Text = L(overwrite ? "SecureDelDone" : "SecureDelDonePlain");
		}
		catch (Exception ex) { ShowError(L("SecureDelTitle"), ex); }
		finally { _cleanBusy = false; SetBusy(busy: false); }
	}

	private static void SecureDeleteFile(string path, bool overwrite, string expectedKey = "")
	{
		int adsFailed = 0;
		if (overwrite && File.Exists(path))
		{
			// Overwrite the file's bytes in place before deleting (HDD). Do NOT swallow failures here: if the overwrite
			// can't complete (file locked for write, read-only ACL, disk full), we must NOT fall through and delete the
			// file while telling the user it was "securely erased". Let the exception propagate so the caller reports the
			// failure and the (un-wiped) file is left in place to retry — a false "secure delete done" defeats the feature.
			// A second name for the same file would be emptied too - in a folder nobody selected.
			if (HardLinkCount(path) > 1)
				throw new UserFacingException(L("HardLinkRefused"));
			File.SetAttributes(path, FileAttributes.Normal);
			long len = new FileInfo(path).Length;
			byte[] buf = new byte[1 << 20];
			using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
			{
				// The name may have been given to another file since the confirmation; overwriting that one would destroy something nobody chose.
				if (expectedKey.Length > 0 && PhysicalFileKeyOfHandle(fs.SafeFileHandle) != expectedKey) throw new UserFacingException(L("SecureDelReplaced"));
				long rem = len;
				while (rem > 0) { int chunk = (int)Math.Min(buf.Length, rem); fs.Write(buf, 0, chunk); rem -= chunk; }
				fs.Flush(flushToDisk: true);
			}
			// And every ALTERNATE data stream, for the reason the folder shredder records: an ADS keeps its data
			// in its OWN clusters, which File.Delete frees WITHOUT overwriting - so zeroing just the main stream
			// leaves the hidden content fully recoverable under a message that says the file was securely
			// deleted. Failures here are swallowed, as they are there: a stream that cannot be opened must not
			// abort a delete whose main stream is already gone.
			foreach (string adsPath in EnumerateAdsOpenPaths(path))
			{
				try
				{
					long alen;
					using (var ain = new FileStream(adsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
						alen = ain.Length;
					if (alen <= 0) continue;
					using var afs = new FileStream(adsPath, FileMode.Open, FileAccess.Write, FileShare.None);
					long arem = alen;
					while (arem > 0) { int chunk = (int)Math.Min(buf.Length, arem); afs.Write(buf, 0, chunk); arem -= chunk; }
					afs.Flush(flushToDisk: true);
				}
				catch { adsFailed++; }   // said at the end: the file is gone, but a stream of it may not be
			}
			// The bytes are overwritten; the NAME is about to be changed and deleted, so it has to be the same file still.
			if (expectedKey.Length > 0 && PhysicalFileKey(path) != expectedKey) throw new UserFacingException(L("SecureDelReplaced"));
		}
		try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
		// Rename to a random name BEFORE deleting, as the folder shredder does: the file NAME lives in the
		// directory index and in the MFT record, which File.Delete frees without overwriting either. Without
		// this the name of the "securely deleted" file is still sitting there to be found - and DriveForge's
		// own Recover screen is exactly what finds it. Overwriting the bytes and leaving the name is half a
		// secret. Best effort: if the rename fails the bytes are already gone, so it is deleted under its own
		// name - but the DELETE itself is not swallowed, because the caller reports what happened.
		string target = path;
		try
		{
			string dir = Path.GetDirectoryName(path) ?? "";
			string masked = Path.Combine(dir, Guid.NewGuid().ToString("N"));
			File.Move(path, masked);
			target = masked;
		}
		catch { }
		// A delete that fails after the rename would leave the overwritten file under a random name nobody was told: put its own name back.
		try { File.Delete(target); }
		catch { if (target != path) { try { File.Move(target, path); } catch { } } throw; }
		if (adsFailed > 0) throw new UserFacingException(L("SecureDelStreamFailed"));
	}

}
