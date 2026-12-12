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
			if (string.Equals(full, _bundleExtractBase, StringComparison.OrdinalIgnoreCase)) return true;
			return full.StartsWith(_bundleExtractBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
		}
		catch { return true; }
	}

	
	// Enumerates files safely (no throw) under a folder, optionally recursing, optionally by pattern.
	private static IEnumerable<string> SafeFiles(string dir, string pattern = "*", bool recurse = true)
	{
		if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) yield break;
		if (IsUnsafeCleanRoot(dir)) yield break;   // never enumerate a profile/root as a "temp" folder
		if (IsLiveProgramCodeDir(dir)) yield break;   // never sweep a running program out of its own folder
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
		string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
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
		string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
		string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
		switch (key)
		{
			case "Temp":
				foreach (var d in new[] { Path.GetTempPath(), Path.Combine(win, "Temp") })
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
		string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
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
		foreach (var root in CleanRecursiveRoots(key)) RemoveEmptyDirs(root);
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
			await Task.Run(() => SecureDeleteFile(path, overwrite));
			// With no overwrite this was an ordinary delete, and calling it a secure one is the claim the
			// dialog above had just declined to make. That dialog is read before deciding; this line is what
			// the person is left looking at.
			if (CleanStatusText != null) CleanStatusText.Text = L(overwrite ? "SecureDelDone" : "SecureDelDonePlain");
		}
		catch (Exception ex) { ShowError(L("SecureDelTitle"), ex); }
		finally { _cleanBusy = false; SetBusy(busy: false); }
	}

	private static void SecureDeleteFile(string path, bool overwrite)
	{
		if (overwrite && File.Exists(path))
		{
			// Overwrite the file's bytes in place before deleting (HDD). Do NOT swallow failures here: if the overwrite
			// can't complete (file locked for write, read-only ACL, disk full), we must NOT fall through and delete the
			// file while telling the user it was "securely erased". Let the exception propagate so the caller reports the
			// failure and the (un-wiped) file is left in place to retry — a false "secure delete done" defeats the feature.
			File.SetAttributes(path, FileAttributes.Normal);
			long len = new FileInfo(path).Length;
			byte[] buf = new byte[1 << 20];
			using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
			{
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
				catch { }
			}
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
		File.Delete(target);
	}

	// File-type categories used to colour the treemap "by type" and pick a folder's dominant kind.
	private const int CatCount = 6; // 0 Images, 1 Video, 2 Audio, 3 Documents, 4 Archives, 5 Other

	private static int CategoryOf(string path)
	{
		string e = Path.GetExtension(path).ToLowerInvariant();
		switch (e)
		{
			case ".jpg": case ".jpeg": case ".png": case ".gif": case ".bmp": case ".webp": case ".tif": case ".tiff":
			case ".heic": case ".heif": case ".ico": case ".svg": case ".raw": case ".cr2": case ".nef": case ".arw": case ".dng": return 0;
			case ".mp4": case ".mkv": case ".avi": case ".mov": case ".wmv": case ".flv": case ".webm": case ".m4v": case ".mpg": case ".mpeg": case ".3gp": case ".ts": return 1;
			case ".mp3": case ".wav": case ".flac": case ".aac": case ".ogg": case ".m4a": case ".wma": case ".aiff": case ".opus": return 2;
			case ".pdf": case ".doc": case ".docx": case ".xls": case ".xlsx": case ".ppt": case ".pptx": case ".txt": case ".rtf":
			case ".odt": case ".ods": case ".odp": case ".csv": case ".md": case ".epub": return 3;
			case ".zip": case ".rar": case ".7z": case ".tar": case ".gz": case ".bz2": case ".xz": case ".iso": case ".cab": return 4;
			default: return 5;
		}
	}

	private bool _analyzerBusy;

	private volatile bool _analyzerStop;

	private List<(string Name, long Size)> _treemapData = new();

	// Drill-down treemap state.
	private Dictionary<string, long> _folderSize = new(StringComparer.OrdinalIgnoreCase);

	private Dictionary<string, DateTime> _folderNewest = new(StringComparer.OrdinalIgnoreCase);

	private Dictionary<string, long[]> _folderCat = new(StringComparer.OrdinalIgnoreCase);

	private Dictionary<string, List<string>> _folderChildren = new(StringComparer.OrdinalIgnoreCase);

	private string _treemapRoot = "";

	private string _treemapCurrent = "";

	private int _colorLens; // 0 = size (categorical), 1 = type, 2 = age

	private void AnalyzeBrowse_Click(object sender, RoutedEventArgs e)
	{
		using var dlg = new Forms.FolderBrowserDialog { Description = L("AnalyzeFolderLabel"), UseDescriptionForTitle = true };
		if (!string.IsNullOrEmpty(AnalyzePathBox?.Text) && Directory.Exists(AnalyzePathBox.Text)) dlg.SelectedPath = AnalyzePathBox.Text;
		if (dlg.ShowDialog() == Forms.DialogResult.OK && AnalyzePathBox != null) AnalyzePathBox.Text = dlg.SelectedPath;
	}

	private void AnalyzeStop_Click(object sender, RoutedEventArgs e) => _analyzerStop = true;

	// Pick the "protected" (master) folder — files inside it are scanned but can never be deleted.
	private void AnalyzeMasterBrowse_Click(object sender, RoutedEventArgs e)
	{
		using var dlg = new Forms.FolderBrowserDialog { Description = L("AnalyzeMasterLabel"), UseDescriptionForTitle = true };
		if (!string.IsNullOrEmpty(AnalyzeMasterBox?.Text) && Directory.Exists(AnalyzeMasterBox.Text)) dlg.SelectedPath = AnalyzeMasterBox.Text;
		if (dlg.ShowDialog() == Forms.DialogResult.OK && AnalyzeMasterBox != null) AnalyzeMasterBox.Text = dlg.SelectedPath;
	}

	private void AnalyzeMasterClear_Click(object sender, RoutedEventArgs e) { if (AnalyzeMasterBox != null) AnalyzeMasterBox.Text = ""; }

	private async void AnalyzeScan_Click(object sender, RoutedEventArgs e) => await RunAnalyzeScanAsync();

	private async Task RunAnalyzeScanAsync()
	{
		if (_analyzerBusy) return;
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		string root = AnalyzePathBox?.Text ?? "";
		if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = L("AnalyzeNoFolder"); return; }
		_analyzerBusy = true; isBusy = true; _analyzerStop = false; _refreshOwnsBusy = false;
		UpdateSleepBlock();   // this flow drives isBusy directly instead of through SetBusy, so hook the sleep block here too
		if (AnalyzeScanButton != null) AnalyzeScanButton.IsEnabled = false;
		if (AnalyzeStopButton != null) AnalyzeStopButton.IsEnabled = true;
		if (AnalyzeBrowseButton != null) AnalyzeBrowseButton.IsEnabled = false;
		if (AnalyzeDeleteButton != null) AnalyzeDeleteButton.IsEnabled = false;
		if (AnalyzeKeepFirstButton != null) AnalyzeKeepFirstButton.IsEnabled = false;
		if (BigFilesGrid != null) BigFilesGrid.ItemsSource = null;
		if (DupesGrid != null) DupesGrid.ItemsSource = null;
		if (AnalyzeTreemap != null) AnalyzeTreemap.Children.Clear();
		if (AnalyzeEmptyHint != null) AnalyzeEmptyHint.Visibility = Visibility.Collapsed;
		var progress = new Progress<string>(s => { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = s; });
		// bar: negative = indeterminate (file walk, total unknown); 0..100 = determinate (hashing phase).
		var bar = new Progress<double>(v =>
		{
			if (v < 0) ProgressBar.IsIndeterminate = true;
			else { ProgressBar.IsIndeterminate = false; ProgressBar.Value = v; }
		});
		ProgressBar.Value = 0.0; progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
		operationStopwatch.Restart(); operationTimer.Start();
		try
		{
			var result = await Task.Run(() => AnalyzeScanCore(root, progress, bar));
			_treemapData = result.Folders;
			// Wire up the drill-down treemap: folder roll-ups + a parent->children index, start at the scan root.
			_folderSize = result.FolderSize; _folderNewest = result.FolderNewest; _folderCat = result.FolderCat;
			_treemapRoot = result.Root; _treemapCurrent = result.Root;
			_folderChildren = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
			foreach (var key in _folderSize.Keys)
			{
				if (string.Equals(key, _treemapRoot, StringComparison.OrdinalIgnoreCase)) continue;
				string par = (Path.GetDirectoryName(key) ?? "").TrimEnd('\\');
				if (par.Length == 0) continue;
				if (!_folderChildren.TryGetValue(par, out var lst)) { lst = new List<string>(); _folderChildren[par] = lst; }
				lst.Add(key);
			}
			PopulateColorLens();
			DrawTreemap();
			// Mark files inside the protected ("master") folder so they can never be deleted.
			StampProtected(result.Dupes);
			if (BigFilesGrid != null) BigFilesGrid.ItemsSource = result.Big;
			if (DupesGrid != null) DupesGrid.ItemsSource = result.Dupes;
			_dupesAreSimilar = false;   // byte-identical duplicates: safe to auto-select a keeper
			string topFolder = result.Folders.Count > 0 ? $"{result.Folders[0].Name} ({FormatBytes(result.Folders[0].Size)})" : "—";
			string msg = string.Format(L("AnalyzeResult"), result.FileCount, FormatBytes(result.TotalSize), topFolder);
			if (result.Dupes.Count > 0)
			{
				int groups = result.Dupes.Select(d => d.Group).Distinct().Count();
				msg += "  " + string.Format(L("AnalyzeDupResult"), groups, result.RedundantCount, FormatBytes(result.RedundantBytes));
			}
			if (result.Truncated) msg += "  ⚠ " + L("AnTruncated");
			if (AnalyzeStatusText != null) AnalyzeStatusText.Text = (_analyzerStop ? "■ " : "") + msg;
		}
		catch (Exception ex) { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = ex.Message; }
		finally
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			// Whole row, not just the bar: this flow clears isBusy directly instead of via SetBusy, so nothing else
			// repaints the label/stats line — and a scan that ended while the bar was INDETERMINATE left the big
			// label blank (UpdateProgressStats writes "" in that mode) until an unrelated operation was started.
			ResetProgressWidgets();
			_analyzerBusy = false; SetBusy(busy: false);   // via SetBusy, not a raw isBusy write: if a device-change refresh
			// claimed busy behind this flow's confirm dialog it left Create-kit/Check-drive/Tool-start DISABLED and
			// Pause/Stop enabled, and a raw clear never repaints them — the app looked idle with a frozen toolbar.
			if (AnalyzeScanButton != null) AnalyzeScanButton.IsEnabled = true;
			if (AnalyzeStopButton != null) AnalyzeStopButton.IsEnabled = false;
			if (AnalyzeBrowseButton != null) AnalyzeBrowseButton.IsEnabled = true;
			if (AnalyzeDeleteButton != null) AnalyzeDeleteButton.IsEnabled = true;
			if (AnalyzeKeepFirstButton != null) AnalyzeKeepFirstButton.IsEnabled = true;
		}
	}

	// Immediate sub-folder of root that contains the file (or "(files here)" if directly in root).
	private static string ImmediateBucket(string rootFull, string filePath)
	{
		try
		{
			string dir = Path.GetDirectoryName(filePath) ?? rootFull;
			string dirFull = Path.GetFullPath(dir).TrimEnd('\\');
			if (string.Equals(dirFull, rootFull, StringComparison.OrdinalIgnoreCase)) return "(files here)";
			if (!dirFull.StartsWith(rootFull + "\\", StringComparison.OrdinalIgnoreCase)) return "(other)";
			string rest = dirFull.Substring(rootFull.Length).TrimStart('\\');
			int slash = rest.IndexOf('\\');
			return slash >= 0 ? rest.Substring(0, slash) : rest;
		}
		catch { return "(other)"; }
	}

	// Duplicate-candidate caps (raised from the old 4096B floor / 4000-per-bucket / 400k total, which silently
	// dropped real duplicates). When a cap is hit we set res.Truncated so the UI can warn "results may be incomplete".
	private const long DupSizeFloor = 1;          // skip only empty files; tiny files CAN be duplicates

	private const int DupBucketCap = 20000;        // max files tracked per identical-size bucket

	private const int DupTotalCap = 1_000_000;     // max duplicate candidates total

	private static string DateCol(DateTime d) => d == DateTime.MinValue || d == default ? "" : d.ToString("yyyy-MM-dd HH:mm");

	// True when filePath is inside folderFull (or equal to it), case-insensitive.
	// Both sides are expanded past any 8.3 short-name components (e.g. PROGRA~1) so a short-name path
	// can't slip past the protected-folder guard by not textually matching the long-name master folder.
	private static bool UnderFolder(string filePath, string folderFull)
	{
		try
		{
			string p = LongPath(filePath);
			string f = LongPath(folderFull);
			return p.Equals(f, StringComparison.OrdinalIgnoreCase)
				|| p.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase);
		}
		catch { return false; }
	}

	/// <summary>
	/// Stamps IsReference on every row from the LIVE protected-folder box, and returns that folder's full
	/// path ("" when none is set). THE only reader of that box, so protection cannot mean one thing on one
	/// path and something else on another.
	///
	/// It has to be re-read, not remembered: the box is a control the user can fill in or change at any moment,
	/// including long after the scan that first stamped these rows. Measured - a protected folder chosen after
	/// the scan left "keep one per set" ticking the protected copy red and keeping another, while the delete
	/// (which did re-read it) then refused to touch it: the screen and the deed disagreed, and "keep 1" quietly
	/// became "keep 2".
	///
	/// Matched by PATH, not by existence: a master drive that is momentarily unplugged still protects.
	/// </summary>
	private string StampProtected(IEnumerable<DupRow>? rows)
	{
		string raw = AnalyzeMasterBox?.Text ?? "";
		string full = "";
		if (!string.IsNullOrWhiteSpace(raw)) { try { full = Path.GetFullPath(raw).TrimEnd('\\'); } catch { full = ""; } }
		if (rows != null) foreach (var d in rows) d.IsReference = full.Length > 0 && UnderFolder(d.FullPath, full);
		return full;
	}

	
	[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
	private static extern uint GetLongPathName(string lpszShortPath, System.Text.StringBuilder lpszLongPath, uint cchBuffer);

	// Canonical full path with any 8.3 short components expanded (falls back to GetFullPath when the path
	// doesn't exist or expansion fails). Used so a short-name path can't defeat a folder-prefix comparison.
	private static string LongPath(string path)
	{
		string full;
		try { full = Path.GetFullPath(path).TrimEnd('\\'); } catch { return path; }
		if (full.IndexOf('~') < 0) return full; // no 8.3 component -> nothing to expand
		try
		{
			var sb = new System.Text.StringBuilder(1024);
			uint r = GetLongPathName(full, sb, (uint)sb.Capacity);
			if (r > 0 && r < sb.Capacity) return sb.ToString().TrimEnd('\\');
		}
		catch { }
		return full;
	}

	private AnalyzeResult AnalyzeScanCore(string root, IProgress<string> progress, IProgress<double> bar)
	{
		var res = new AnalyzeResult();
		var folderSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
		var folderSize = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);   // full path -> cumulative subtree size
		var folderNewest = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
		var folderCat = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
		var bySize = new Dictionary<long, List<string>>();
		var candMtime = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase); // mtime captured in the single walk -> no second stat pass
		var top = new List<(string Path, long Size, DateTime Mt)>();
		long total = 0; int count = 0, sinceUi = 0, dupTracked = 0; bool truncated = false;
		string rootFull = Path.GetFullPath(root).TrimEnd('\\');
		bar.Report(-1.0); // file walk: total unknown -> indeterminate bar
		foreach (var f in SafeFiles(root))
		{
			if (_analyzerStop) break;
			long sz; DateTime mt;
			try { var fi = new FileInfo(f); sz = fi.Length; mt = fi.LastWriteTime; } catch { continue; }
			total += sz; count++;
			string bucket = ImmediateBucket(rootFull, f);
			folderSizes[bucket] = folderSizes.TryGetValue(bucket, out var cur) ? cur + sz : sz;
			// Roll the file's size/age/type up to every ancestor folder (file's dir -> ... -> scan root) for drill-down.
			int cat = CategoryOf(f);
			string node = (Path.GetDirectoryName(f) ?? rootFull).TrimEnd('\\');
			while (true)
			{
				folderSize[node] = folderSize.TryGetValue(node, out var fc) ? fc + sz : sz;
				if (!folderNewest.TryGetValue(node, out var old) || mt > old) folderNewest[node] = mt;
				if (!folderCat.TryGetValue(node, out var arr)) { arr = new long[CatCount]; folderCat[node] = arr; }
				arr[cat] += sz;
				if (string.Equals(node, rootFull, StringComparison.OrdinalIgnoreCase)) break;
				string? par = Path.GetDirectoryName(node);
				if (string.IsNullOrEmpty(par)) break;
				par = par.TrimEnd('\\');
				if (par.Length < rootFull.Length) break; // safety: never climb above the scan root
				node = par;
			}
			top.Add((f, sz, mt));
			if (top.Count >= 3000) { top.Sort((x, y) => y.Size.CompareTo(x.Size)); top.RemoveRange(600, top.Count - 600); }
			if (sz >= DupSizeFloor)
			{
				if (dupTracked < DupTotalCap)
				{
					if (!bySize.TryGetValue(sz, out var lst)) { lst = new List<string>(); bySize[sz] = lst; }
					if (lst.Count < DupBucketCap) { lst.Add(f); candMtime[f] = mt; dupTracked++; }
					else truncated = true;
				}
				else truncated = true;
			}
			if (++sinceUi >= 1500) { sinceUi = 0; progress.Report(string.Format(L("AnalyzeScanning"), $"{count:N0} files · {FormatBytes(total)}")); }
		}
		res.TotalSize = total; res.FileCount = count; res.Truncated = truncated;
		res.Root = rootFull; res.FolderSize = folderSize; res.FolderNewest = folderNewest; res.FolderCat = folderCat;
		res.Folders = folderSizes.Select(kv => (kv.Key, kv.Value)).OrderByDescending(kv => kv.Item2).ToList();
		top.Sort((x, y) => y.Size.CompareTo(x.Size));
		foreach (var (p, s, mt) in top.Take(300))
			res.Big.Add(new BigFileRow { Name = Path.GetFileName(p), Folder = Path.GetDirectoryName(p) ?? "", Size = s, SizeText = FormatBytes(s), FullPath = p, Modified = mt, DateText = DateCol(mt) });

		// ---- Duplicate detection: size groups -> head/tail partial hash -> full hash, hashing done in PARALLEL ----
		// The partial-hash funnel means only files that match on size AND head+tail get fully read; parallelism
		// across cores is the real speedup (the bottleneck was a strictly sequential hash loop). SHA-256 is kept
		// for the final comparison so there is zero risk of a hash collision causing a false "duplicate".
		int dop = Math.Max(2, Math.Min(Environment.ProcessorCount, 8));
		var pOpts = new ParallelOptions { MaxDegreeOfParallelism = dop };
		var candidates = bySize.Where(kv => kv.Value.Count >= 2)
			.SelectMany(kv => kv.Value.Select(p => (Path: p, Size: kv.Key))).ToList();
		int group = 0;
		if (candidates.Count > 0)
		{
			progress.Report(L("AnalyzeHashing")); bar.Report(0.0);
			// Stage A: partial hash (first 16KB + last 16KB) -> prune size-groups that only collide on size.
			var partial = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			int pdone = 0; int pn = candidates.Count;
			Parallel.ForEach(candidates, pOpts, c =>
			{
				if (_analyzerStop) return;
				string h = PartialHashFile(c.Path, c.Size);
				if (h.Length > 0) partial[c.Path] = h;
				int n = System.Threading.Interlocked.Increment(ref pdone);
				if (n % 64 == 0) { bar.Report(n * 50.0 / pn); progress.Report(L("AnalyzeHashing") + $" {n:N0} / {pn:N0}"); }
			});
			var afterPartial = candidates
				.Where(c => partial.ContainsKey(c.Path))
				.GroupBy(c => (c.Size, partial[c.Path]))
				.Where(g => System.Linq.Enumerable.Count(g) >= 2)
				.ToList();
			// Stage B: full hash only the survivors, in parallel.
			var survivors = afterPartial.SelectMany(g => g).Select(c => c.Path).ToList();
			var full = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			int fdone = 0; int fn = Math.Max(1, survivors.Count);
			Parallel.ForEach(survivors, pOpts, p =>
			{
				if (_analyzerStop) return;
				string h = HashFile(p);
				if (h.Length > 0) full[p] = h;
				int n = System.Threading.Interlocked.Increment(ref fdone);
				if (n % 32 == 0) { bar.Report(50.0 + n * 50.0 / fn); progress.Report(L("AnalyzeHashing") + $" {(pn + n):N0} / {(pn + fn):N0}"); }
			});
			foreach (var pg in afterPartial)
			{
				if (_analyzerStop) break;
				foreach (var hg in pg.Where(c => full.ContainsKey(c.Path)).GroupBy(c => full[c.Path]))
				{
					var list = hg.ToList();
					// Two names of ONE file are not two copies. Measured: a hard-linked pair came out as a duplicate set
					// of 2 and pushed "reclaimable" up by the whole file size, while deleting either name frees nothing -
					// the bytes are held by the name that stays. Collapse by physical identity BEFORE the set is counted,
					// so a set that was only ever one file disappears instead of being offered for deletion.
					if (list.Count >= 2) list = OneEntryPerFile(list, c => c.Path);
					if (list.Count < 2) continue;
					group++;
					long size = list[0].Size;
					foreach (var c in list)
					{
						DateTime mm = candMtime.TryGetValue(c.Path, out var v) ? v : SafeModified(c.Path);
						res.Dupes.Add(new DupRow { Group = group, Name = Path.GetFileName(c.Path), Folder = Path.GetDirectoryName(c.Path) ?? "", Size = size, SizeText = FormatBytes(size), FullPath = c.Path, Modified = mm, DateText = DateCol(mm) });
					}
					res.RedundantCount += list.Count - 1;
					res.RedundantBytes += size * (list.Count - 1);
				}
			}
		}
		res.Dupes = res.Dupes.OrderBy(x => x.Group).ThenByDescending(x => x.Modified).ToList(); // newest first within each set
		return res;
	}

	private static DateTime SafeModified(string path) { try { return File.GetLastWriteTime(path); } catch { return DateTime.MinValue; } }

	// Cheap pre-filter: SHA-256 of the first + last 16KB (or the whole file if it is that small).
	// Two files with the same size but a different head/tail can't be identical, so this skips most full reads.
	private static string PartialHashFile(string path, long size)
	{
		try
		{
			const int CHUNK = 16384;
			using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, CHUNK, FileOptions.SequentialScan);
			using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
			if (size <= CHUNK * 2L)
			{
				byte[] all = new byte[size];
				fs.ReadExactly(all, 0, (int)size);
				sha.AppendData(all);
			}
			else
			{
				byte[] head = new byte[CHUNK];
				fs.ReadExactly(head, 0, CHUNK);
				sha.AppendData(head);
				fs.Seek(-CHUNK, SeekOrigin.End);
				byte[] tail = new byte[CHUNK];
				fs.ReadExactly(tail, 0, CHUNK);
				sha.AppendData(tail);
			}
			return Convert.ToHexString(sha.GetHashAndReset());
		}
		catch { return ""; }
	}

	private static string HashFile(string path)
	{
		try
		{
			using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
			using var sha = System.Security.Cryptography.SHA256.Create();
			return Convert.ToHexString(sha.ComputeHash(fs));
		}
		catch { return ""; }
	}

	
	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION info);

	
	/// <summary>
	/// The file's PHYSICAL identity - volume serial number + file index - or "" when it cannot be read.
	///
	/// Two paths that share this key are two NAMES for one file (a hard link, or a symlink and its target),
	/// not two copies: the bytes exist once, and deleting one name frees nothing at all. Same size and same
	/// SHA-256 cannot tell them apart - of course they match, they are the same file - so the duplicate finder
	/// was counting directory entries where it had to measure distinct storage.
	///
	/// An unreadable key is deliberately NOT an identity: "" means "could not prove they are the same", and the
	/// caller then leaves the file where it was rather than quietly dropping a copy it never measured.
	/// </summary>
	private static string PhysicalFileKey(string path)
	{
		try
		{
			using SafeFileHandle h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			if (!GetFileInformationByHandle(h, out var inf)) return "";
			return inf.dwVolumeSerialNumber.ToString("X8") + ":" + inf.nFileIndexHigh.ToString("X8") + inf.nFileIndexLow.ToString("X8");
		}
		catch { return ""; }
	}

	
	/// <summary>
	/// Keeps one entry per PHYSICAL file: a path whose identity was already seen in this set is another name
	/// for a file that is already listed, so it is dropped. Paths whose identity cannot be read are kept.
	/// </summary>
	private static List<T2> OneEntryPerFile<T2>(IEnumerable<T2> items, Func<T2, string> pathOf)
	{
		var seenId = new HashSet<string>(StringComparer.Ordinal);
		var kept = new List<T2>();
		foreach (T2 it in items)
		{
			string id = PhysicalFileKey(pathOf(it));
			if (id.Length > 0 && !seenId.Add(id)) continue;
			kept.Add(it);
		}
		return kept;
	}

	
	// "Keep 1 per set" with a rule: keep the newest / oldest / shortest-path copy, tick the rest for deletion,
	// and mark the survivor green (Keep). Never leaves a set with everything ticked.
	// True when the Dupes grid currently holds perceptual near-duplicates (review-only), not byte-identical ones.
	private bool _dupesAreSimilar;

	private void AnalyzeKeepFirst_Click(object sender, RoutedEventArgs e)
	{
		if (DupesGrid?.ItemsSource is not IEnumerable<DupRow> rows || !rows.Any()) { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = L("AnSmartNoDupes"); return; }
		// Similar (not identical) results are review-only: auto-ticking "keep newest" could delete genuinely different
		// photos (burst shots / edits) that were only visually close. Send the user to review instead.
		if (_dupesAreSimilar) { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = L("AnSimReview"); if (AnalyzeDupesTab != null) AnalyzeDupesTab.IsSelected = true; return; }
		int? rule = ShowActionMenu(L("AnKeepTitle"), L("AnKeepPrompt"),
			new[] { L("AnKeepNewest"), L("AnKeepOldest"), L("AnKeepShortest") },
			new[] { 0xE74A, 0xE74B, 0xE71B }, new[] { false, false, false }, 0);
		if (rule == null) return;
		int sets = ApplyKeepRule(rule.Value);
		if (AnalyzeDupesTab != null) AnalyzeDupesTab.IsSelected = true;
		if (AnalyzeStatusText != null) AnalyzeStatusText.Text = string.Format(L("AnKeepApplied"), sets);
	}

	// Applies a keep rule (0=newest, 1=oldest, 2=shortest path) to every set: tick the rest, mark the survivor green.
	// Files in the protected (master) folder are ALWAYS kept and never ticked, whatever the rule.
	private int ApplyKeepRule(int rule)
	{
		if (DupesGrid?.ItemsSource is not IEnumerable<DupRow> rows) return 0;
		// The protected folder as it is RIGHT NOW, not as it was when these rows were scanned. Without this the
		// rule ticked the user's master copy red and kept a different one.
		StampProtected(rows);
		int sets = 0;
		foreach (var grp in rows.GroupBy(r => r.Group))
		{
			var members = grp.ToList();
			if (members.Count < 2) continue;
			var refs = members.Where(m => m.IsReference).ToList();
			DupRow keeper = refs.Count > 0
				? refs.OrderByDescending(r => r.Modified).First()
				: rule switch
				{
					0 => members.OrderByDescending(r => r.Modified).First(),
					1 => members.OrderBy(r => r.Modified).First(),
					_ => members.OrderBy(r => (r.FullPath ?? "").Length).ThenBy(r => r.FullPath).First(),
				};
			foreach (var m in members) { m.Keep = (m == keeper) || m.IsReference; m.Selected = (m != keeper) && !m.IsReference; }
			sets++;
		}
		DupesGrid.Items.Refresh();
		UpdateMarkedSummary();
		return sets;
	}

	// Shows "marked N file(s) (size) across M group(s)" in the status line after a selection rule runs.
	private void UpdateMarkedSummary()
	{
		if (DupesGrid?.ItemsSource is not IEnumerable<DupRow> rows) return;
		var sel = rows.Where(r => r.Selected).ToList();
		if (sel.Count == 0) return;
		long bytes = sel.Sum(r => r.Size);
		int groups = sel.Select(r => r.Group).Distinct().Count();
		if (AnalyzeStatusText != null) AnalyzeStatusText.Text = string.Format(L("AnMarkedSummary"), sel.Count, FormatBytes(bytes), groups);
	}

	// Beginner one-click: scan the chosen folder if needed, then auto-keep the newest copy in each set and show them.
	private async void AnalyzeSmartClean_Click(object sender, RoutedEventArgs e)
	{
		if (_analyzerBusy) return;
		bool hasResults = DupesGrid?.ItemsSource is IEnumerable<DupRow> r0 && r0.Any();
		if (!hasResults)
		{
			string root = AnalyzePathBox?.Text ?? "";
			if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = L("AnalyzeNoFolder"); return; }
			await RunAnalyzeScanAsync();
		}
		// If the grid currently holds perceptual near-duplicates (from "Find similar photos"), do NOT auto-tick — those
		// results are review-only, since "visually similar" isn't "identical". Send the user to review manually.
		if (_dupesAreSimilar) { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = L("AnSimReview"); if (AnalyzeDupesTab != null) AnalyzeDupesTab.IsSelected = true; return; }
		int sets = ApplyKeepRule(0); // keep the newest of each set — the safe default
		if (AnalyzeDupesTab != null) AnalyzeDupesTab.IsSelected = true;
		if (AnalyzeStatusText != null) AnalyzeStatusText.Text = sets > 0 ? string.Format(L("AnKeepApplied"), sets) : L("AnSmartNoDupes");
	}

	// ---------- Similar (near-duplicate) photos: perceptual dHash, review-only ----------
	// Finds photos that are the SAME picture even when resized / recompressed / cropped / re-saved — not just
	// byte-identical. Results are NOT pre-ticked: visually-similar isn't the same as identical, so the user reviews.
	private async void AnalyzeSimilar_Click(object sender, RoutedEventArgs e)
	{
		if (_analyzerBusy) return;
		string root = AnalyzePathBox?.Text ?? "";
		if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = L("AnalyzeNoFolder"); return; }
		int? pick = ShowActionMenu(L("AnSimTitle"), L("AnSimPrompt"),
			new[] { L("AnSimStrict"), L("AnSimBalanced"), L("AnSimLoose") },
			new[] { 0xE71B, 0xE71B, 0xE71B }, new[] { false, false, false }, 1);
		if (pick == null) return;
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		int threshold = pick == 0 ? 5 : pick == 2 ? 14 : 10;
		_analyzerBusy = true; isBusy = true; _analyzerStop = false; _refreshOwnsBusy = false;
		UpdateSleepBlock();   // this flow drives isBusy directly instead of through SetBusy, so hook the sleep block here too
		if (AnalyzeScanButton != null) AnalyzeScanButton.IsEnabled = false;
		if (AnalyzeStopButton != null) AnalyzeStopButton.IsEnabled = true;
		if (AnalyzeSimilarButton != null) AnalyzeSimilarButton.IsEnabled = false;
		if (AnalyzeDeleteButton != null) AnalyzeDeleteButton.IsEnabled = false;
		var progress = new Progress<string>(s => { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = s; });
		var bar = new Progress<double>(v => { if (v < 0) ProgressBar.IsIndeterminate = true; else { ProgressBar.IsIndeterminate = false; ProgressBar.Value = v; } });
		ProgressBar.Value = 0.0; progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
		operationStopwatch.Restart(); operationTimer.Start();
		try
		{
			var dupes = await Task.Run(() => FindSimilarImages(root, threshold, progress, bar));
			StampProtected(dupes);
			if (DupesGrid != null) DupesGrid.ItemsSource = dupes;
			_dupesAreSimilar = true;   // perceptual near-duplicates: NOT identical — must stay review-only
			if (AnalyzeDupesTab != null) AnalyzeDupesTab.IsSelected = true;
			int groups = dupes.Select(d => d.Group).Distinct().Count();
			if (AnalyzeStatusText != null)
				AnalyzeStatusText.Text = groups > 0 ? string.Format(L("AnSimResult"), groups, dupes.Count) + "  " + L("AnSimReview") : L("AnSimNone");
		}
		catch (Exception ex) { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = ex.Message; }
		finally
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			// Whole row, not just the bar: this flow clears isBusy directly instead of via SetBusy, so nothing else
			// repaints the label/stats line — and a scan that ended while the bar was INDETERMINATE left the big
			// label blank (UpdateProgressStats writes "" in that mode) until an unrelated operation was started.
			ResetProgressWidgets();
			_analyzerBusy = false; SetBusy(busy: false);   // via SetBusy, not a raw isBusy write: if a device-change refresh
			// claimed busy behind this flow's confirm dialog it left Create-kit/Check-drive/Tool-start DISABLED and
			// Pause/Stop enabled, and a raw clear never repaints them — the app looked idle with a frozen toolbar.
			if (AnalyzeScanButton != null) AnalyzeScanButton.IsEnabled = true;
			if (AnalyzeStopButton != null) AnalyzeStopButton.IsEnabled = false;
			if (AnalyzeSimilarButton != null) AnalyzeSimilarButton.IsEnabled = true;
			if (AnalyzeDeleteButton != null) AnalyzeDeleteButton.IsEnabled = true;
		}
	}

	private const int SimImageCap = 8000; // max images compared (keeps the O(n^2) cluster pass fast)

	private List<DupRow> FindSimilarImages(string root, int threshold, IProgress<string> progress, IProgress<double> bar)
	{
		bar.Report(-1.0);
		var imgs = new List<(string Path, long Size, DateTime Mt)>();
		int seen = 0;
		foreach (var f in SafeFiles(root))
		{
			if (_analyzerStop) break;
			if (CategoryOf(f) != 0) continue; // images only
			long sz; DateTime mt;
			try { var fi = new FileInfo(f); sz = fi.Length; mt = fi.LastWriteTime; } catch { continue; }
			imgs.Add((f, sz, mt));
			if (++seen % 200 == 0) progress.Report(string.Format(L("AnSimScanning"), seen));
			if (imgs.Count >= SimImageCap) break;
		}
		progress.Report(L("AnSimHashing")); bar.Report(0.0);
		int dop = Math.Max(2, Math.Min(Environment.ProcessorCount, 8));
		var hashes = new ulong?[imgs.Count];
		int done = 0; int n0 = Math.Max(1, imgs.Count);
		Parallel.For(0, imgs.Count, new ParallelOptions { MaxDegreeOfParallelism = dop }, i =>
		{
			if (_analyzerStop) return;
			hashes[i] = ComputeDHash(imgs[i].Path);
			int n = System.Threading.Interlocked.Increment(ref done);
			if (n % 32 == 0) bar.Report(n * 80.0 / n0);
		});
		progress.Report(L("AnSimClustering"));
		var valid = new List<int>();
		for (int i = 0; i < imgs.Count; i++) if (hashes[i].HasValue) valid.Add(i);
		int[] parent = new int[imgs.Count];
		for (int i = 0; i < imgs.Count; i++) parent[i] = i;
		int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
		void Union(int a, int b) { int ra = Find(a), rb = Find(b); if (ra != rb) parent[ra] = rb; }
		for (int a = 0; a < valid.Count; a++)
		{
			if (_analyzerStop) break;
			ulong ha = hashes[valid[a]]!.Value;
			for (int b = a + 1; b < valid.Count; b++)
			{
				ulong hb = hashes[valid[b]]!.Value;
				if (System.Numerics.BitOperations.PopCount(ha ^ hb) <= threshold) Union(valid[a], valid[b]);
			}
			if ((a & 63) == 0) bar.Report(80.0 + a * 20.0 / Math.Max(1, valid.Count));
		}
		var clusters = new Dictionary<int, List<int>>();
		foreach (int i in valid) { int r = Find(i); if (!clusters.TryGetValue(r, out var l)) { l = new List<int>(); clusters[r] = l; } l.Add(i); }
		var result = new List<DupRow>();
		int group = 0;
		foreach (var cl in clusters.Values.Where(v => v.Count >= 2))
		{
			// Same rule as the byte-identical finder next door: two names of one file are not two photos, and a
			// cluster that holds nothing else is not a cluster. Leaving this one path unguarded would put the same
			// picture in the gallery twice, each tile offering to delete "the other copy".
			var members = OneEntryPerFile(cl.OrderByDescending(i => imgs[i].Mt), i => imgs[i].Path);
			if (members.Count < 2) continue;
			group++;
			foreach (int i in members)
			{
				var it = imgs[i];
				result.Add(new DupRow { Group = group, Name = Path.GetFileName(it.Path), Folder = Path.GetDirectoryName(it.Path) ?? "", Size = it.Size, SizeText = FormatBytes(it.Size), FullPath = it.Path, Modified = it.Mt, DateText = DateCol(it.Mt) });
			}
		}
		return result.OrderBy(x => x.Group).ThenByDescending(x => x.Modified).ToList();
	}

	// 64-bit difference hash: downscale to 9x8 grayscale, set a bit where a pixel is brighter than its right neighbour.
	private static ulong? ComputeDHash(string path)
	{
		try
		{
			using var bmp = new System.Drawing.Bitmap(path);
			using var small = new System.Drawing.Bitmap(9, 8, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
			using (var g = System.Drawing.Graphics.FromImage(small))
			{
				g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
				g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
				g.DrawImage(bmp, 0, 0, 9, 8);
			}
			ulong hash = 0; int bit = 0;
			for (int y = 0; y < 8; y++)
				for (int x = 0; x < 8; x++)
				{
					var l = small.GetPixel(x, y); var r = small.GetPixel(x + 1, y);
					double gl = 0.299 * l.R + 0.587 * l.G + 0.114 * l.B;
					double gr = 0.299 * r.R + 0.587 * r.G + 0.114 * r.B;
					if (gl > gr) hash |= 1UL << bit;
					bit++;
				}
			return hash;
		}
		catch { return null; }
	}

	// Opens the folder of the focused row in Explorer (or the first selected/ticked one), with the file selected.
	private void AnalyzeOpenFolder_Click(object sender, RoutedEventArgs e)
	{
		string? path = (DupesGrid?.SelectedItem as DupRow)?.FullPath
			?? (BigFilesGrid?.SelectedItem as BigFileRow)?.FullPath;
		if (string.IsNullOrEmpty(path) && DupesGrid?.ItemsSource is IEnumerable<DupRow> dr) path = dr.FirstOrDefault(x => x.Selected)?.FullPath;
		if (string.IsNullOrEmpty(path) && BigFilesGrid?.ItemsSource is IEnumerable<BigFileRow> bf) path = bf.FirstOrDefault(x => x.Selected)?.FullPath;
		if (string.IsNullOrEmpty(path)) { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = L("AnPickRow"); return; }
		try { Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true }); } catch { }
	}

	private void AnalyzeRow_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
	{
		string? path = (DupesGrid?.SelectedItem as DupRow)?.FullPath ?? (BigFilesGrid?.SelectedItem as BigFileRow)?.FullPath;
		if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
		try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
	}

	private void AnalyzeGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		object? item = (sender as System.Windows.Controls.DataGrid)?.SelectedItem;
		string? path = null, info = null;
		if (item is DupRow d) { path = d.FullPath; info = d.Name + "\n" + d.Folder + "\n" + d.SizeText + (string.IsNullOrEmpty(d.DateText) ? "" : "  ·  " + d.DateText); }
		else if (item is BigFileRow b) { path = b.FullPath; info = b.Name + "\n" + b.Folder + "\n" + b.SizeText + (string.IsNullOrEmpty(b.DateText) ? "" : "  ·  " + b.DateText); }
		if (AnalyzePreviewInfo != null) AnalyzePreviewInfo.Text = info ?? "";
		LoadAnalyzePreview(path);
	}

	private string _previewPath = "";

	// Shows a Windows shell thumbnail for ANY file type — photos, videos (a frame), PDFs, documents (icon) —
	// the same preview Explorer shows. Loaded off the UI thread so first-time video thumbnails don't freeze it.
	private async void LoadAnalyzePreview(string? path)
	{
		if (AnalyzePreviewImage == null) return;
		AnalyzePreviewImage.Source = null;
		_previewPath = path ?? "";
		if (string.IsNullOrEmpty(path) || !File.Exists(path)) { if (AnalyzePreviewHint != null) AnalyzePreviewHint.Visibility = Visibility.Visible; return; }
		if (AnalyzePreviewHint != null) AnalyzePreviewHint.Visibility = Visibility.Collapsed;
		string p = path;
		var img = await Task.Run(() => GetShellThumbnail(p, 256));
		if (_previewPath != p) return; // the selection changed while the thumbnail was loading
		AnalyzePreviewImage.Source = img;
		if (img == null && AnalyzePreviewHint != null) AnalyzePreviewHint.Visibility = Visibility.Visible;
	}

	private static System.Windows.Media.ImageSource? GetShellThumbnail(string path, int size)
	{
		try
		{
			var iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"); // IID_IShellItemImageFactory
			SHCreateItemFromParsingName(path, IntPtr.Zero, iid, out var factory);
			if (factory == null) return null;
			int hr = factory.GetImage(new THUMBSIZE(size, size), 0x0 /*SIIGBF_RESIZETOFIT: thumbnail if available, else the file's icon*/, out IntPtr hbm);
			System.Runtime.InteropServices.Marshal.ReleaseComObject(factory);
			if (hr != 0 || hbm == IntPtr.Zero) return null;
			try
			{
				var src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, System.Windows.Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
				src.Freeze();
				return src;
			}
			finally { DeleteObject(hbm); }
		}
		catch { return null; }
	}

	[System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, PreserveSig = false)]
	private static extern void SHCreateItemFromParsingName(string pszPath, IntPtr pbc, in Guid riid, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Interface)] out IShellItemImageFactory ppv);

	[System.Runtime.InteropServices.DllImport("gdi32.dll")]
	private static extern bool DeleteObject(IntPtr hObject);

	[System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
	private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

	private const uint FO_DELETE = 0x0003;

	private const ushort FOF_NOCONFIRMATION = 0x0010;

	private const ushort FOF_ALLOWUNDO = 0x0040;

	private const ushort FOF_WANTNUKEWARNING = 0x4000;

	// ---------- Thumbnail gallery: see every duplicate photo/video at a glance before deleting ----------
	private static readonly Dictionary<string, System.Windows.Media.ImageSource> _thumbCache = new(StringComparer.OrdinalIgnoreCase);

	private void AnalyzeGallery_Click(object sender, RoutedEventArgs e)
	{
		if (DupesGrid?.ItemsSource is not IEnumerable<DupRow> rows) { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = L("AnSmartNoDupes"); return; }
		StampProtected(rows);   // the tiles colour and lock themselves from this flag - it has to be today's
		var media = rows.Where(r => { int c = CategoryOf(r.FullPath); return c == 0 || c == 1; }).ToList();
		if (media.Count == 0) { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = L("AnGalleryNone"); return; }
		ShowImageGallery(media);
	}

	private void ShowImageGallery(List<DupRow> media)
	{
		const int CAP = 500;
		bool capped = media.Count > CAP;
		var show = capped ? media.Take(CAP).ToList() : media;
		var white = System.Windows.Media.Brushes.White;
		var muted = (System.Windows.Media.Brush)FindResource("MutedBrush");
		var green = Frozen("#22C55E"); var red = Frozen("#EF4444"); var blue = Frozen("#3B82F6");
		var clearB = (System.Windows.Media.Brush)new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 255, 255, 255));

		var outer = new StackPanel();
		if (capped) outer.Children.Add(new TextBlock { Text = string.Format(L("AnGalleryCap"), CAP, media.Count), Foreground = (System.Windows.Media.Brush)FindResource("OrangeBrush"), FontSize = 12, Margin = new Thickness(2, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
		outer.Children.Add(new TextBlock { Text = L("AnGalleryTip"), Foreground = muted, FontSize = 12, Margin = new Thickness(2, 0, 0, 6), TextWrapping = TextWrapping.Wrap });

		var handlers = new List<(DupRow row, System.ComponentModel.PropertyChangedEventHandler h)>();
		var toLoad = new List<(string path, Image img)>();
		var win = new System.Windows.Window
		{
			Title = L("AnGalleryTitle"),
			Width = 980,
			Height = 700,
			Owner = this,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0B, 0x12, 0x20))
		};

		foreach (var grp in show.GroupBy(r => r.Group).OrderBy(g => g.Key))
		{
			var members = grp.ToList();
			outer.Children.Add(new TextBlock { Text = string.Format(L("AnGalleryGroup"), grp.Key, members.Count), Foreground = white, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
			var wrap = new WrapPanel();
			outer.Children.Add(wrap);
			foreach (var row in members)
			{
				var img = new Image { Height = 140, Stretch = System.Windows.Media.Stretch.Uniform, Margin = new Thickness(0, 0, 0, 6) };
				var sp = new StackPanel();
				sp.Children.Add(img);
				sp.Children.Add(new TextBlock { Text = row.Name, Foreground = white, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 156 });
				sp.Children.Add(new TextBlock { Text = row.SizeText + (string.IsNullOrEmpty(row.DateText) ? "" : " · " + row.DateText), Foreground = muted, FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 156 });
				// BOUND, not assigned: CanDelete follows IsReference, which the user can change behind this window
				// (the gallery is modeless) by picking or clearing the protected folder. The grid next door binds it,
				// and so does the tile's own border - a one-time read left the tick box alone saying yesterday's answer.
				var chk = new CheckBox { Content = L("AnGalleryDelete"), Foreground = white, FontSize = 11, Margin = new Thickness(0, 4, 0, 0) };
				chk.SetBinding(UIElement.IsEnabledProperty, new System.Windows.Data.Binding("CanDelete") { Source = row, Mode = System.Windows.Data.BindingMode.OneWay });
				chk.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding("Selected") { Source = row, Mode = System.Windows.Data.BindingMode.TwoWay });
				sp.Children.Add(chk);
				var tile = new Border { Width = 170, Margin = new Thickness(6), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(3), Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x29, 0x3B)), Padding = new Thickness(6), Child = sp };
				var rowRef = row;
				void Upd() => tile.BorderBrush = rowRef.IsReference ? blue : rowRef.Keep ? green : rowRef.Selected ? red : clearB;
				Upd();
				System.ComponentModel.PropertyChangedEventHandler h = (_, ev) => { if (ev.PropertyName is "Selected" or "Keep" or "IsReference") win.Dispatcher.Invoke(Upd); };
				rowRef.PropertyChanged += h; handlers.Add((rowRef, h));
				tile.MouseLeftButtonDown += (_, ev) => { if (ev.ClickCount == 2) { try { Process.Start(new ProcessStartInfo(rowRef.FullPath) { UseShellExecute = true }); } catch { } } };
				wrap.Children.Add(tile);
				toLoad.Add((row.FullPath, img));
			}
		}

		win.Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(12), Content = outer };
		// One CTS per window, not one shared field: with a single field, opening a second gallery cancelled the
		// first one's thumbnail loading, and closing EITHER window cancelled whichever was loading at the time.
		var galleryCts = new System.Threading.CancellationTokenSource();
		var ct = galleryCts.Token;
		_ = LoadGalleryThumbsAsync(toLoad, ct);
		win.Closed += (_, __) => { try { galleryCts.Cancel(); galleryCts.Dispose(); } catch { } foreach (var (r, hh) in handlers) r.PropertyChanged -= hh; DupesGrid?.Items.Refresh(); UpdateMarkedSummary(); };
		win.Show();
	}

	private static System.Windows.Media.Brush Frozen(string hex)
	{
		var b = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
		b.Freeze();
		return b;
	}

	// Loads shell thumbnails one at a time (serial -> avoids shell COM contention at scale) with a shared cache.
	private async Task LoadGalleryThumbsAsync(List<(string path, Image img)> items, System.Threading.CancellationToken ct)
	{
		foreach (var (path, img) in items)
		{
			if (ct.IsCancellationRequested) return;
			System.Windows.Media.ImageSource? src;
			lock (_thumbCache) _thumbCache.TryGetValue(path, out src);
			if (src == null)
			{
				try { src = await Task.Run(() => GetShellThumbnail(path, 200)); } catch { src = null; }
				// Bound the process-wide thumbnail cache so scanning many large folders can't grow it to multiple GB of
				// frozen bitmaps for the whole session. When it gets large, drop it wholesale (thumbs re-generate on demand).
				if (src != null) lock (_thumbCache) { if (_thumbCache.Count >= 3000) _thumbCache.Clear(); _thumbCache[path] = src; }
			}
			if (ct.IsCancellationRequested) return;
			if (src != null) { var s = src; img.Dispatcher.Invoke(() => img.Source = s); }
		}
	}

	private async void AnalyzeDelete_Click(object sender, RoutedEventArgs e)
	{
		if (_analyzerBusy) return;
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		// The master folder as it is RIGHT NOW. This flow always did re-read it; the rule and the gallery did not,
		// which is how the grid came to show a protected copy ticked red while this code quietly spared it.
		string amMasterFull = StampProtected(DupesGrid?.ItemsSource as IEnumerable<DupRow>);
		// Safety: never tick away the last copy of a set — if a whole set is ticked, un-tick its newest (keeper).
		var protectedGroups = new HashSet<int>(); // distinct dup-groups where a last copy was kept (for the confirm count)
		if (DupesGrid?.ItemsSource is IEnumerable<DupRow> drAll)
		{
			// Protected-folder files can never be deleted — force them un-ticked first.
			foreach (var r in drAll) if (r.IsReference && r.Selected) { r.Selected = false; r.Keep = true; }
			foreach (var grp in drAll.GroupBy(x => x.Group))
			{
				var members = grp.ToList();
				if (members.Count >= 2 && members.All(m => m.Selected))
				{
					var keeper = members.OrderByDescending(m => m.Modified).First();
					keeper.Selected = false; keeper.Keep = true; protectedGroups.Add(grp.Key);
				}
			}
			DupesGrid.Items.Refresh();
		}
		var paths = new List<(string Path, long Size)>();
		// Master-folder ("protected") filter for the Largest-files grid: a ticked big file inside the master folder must
		// NEVER be deleted. BigFileRow has no IsReference flag, so filter by the LIVE master path computed above.
		if (BigFilesGrid?.ItemsSource is IEnumerable<BigFileRow> bf) paths.AddRange(bf.Where(x => x.Selected && (amMasterFull.Length == 0 || !UnderFolder(x.FullPath, amMasterFull))).Select(x => (x.FullPath, x.Size)));
		if (DupesGrid?.ItemsSource is IEnumerable<DupRow> dr) paths.AddRange(dr.Where(x => x.Selected && !x.IsReference).Select(x => (x.FullPath, x.Size)));
		paths = paths.GroupBy(p => p.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
		// Cross-grid last-copy safety: a file can be in BOTH the Largest-files grid and a duplicate set. If EVERY copy of
		// a set is in the delete list (some via the dupes grid, some via the big-files grid), erasing all of them would
		// destroy the set. Keep one survivor (a protected/keeper row, else the newest) by dropping it from the list.
		if (DupesGrid?.ItemsSource is IEnumerable<DupRow> drKeep)
		{
			var deleteSet = new HashSet<string>(paths.Select(p => p.Path), StringComparer.OrdinalIgnoreCase);
			var forceKeep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var grp in drKeep.GroupBy(x => x.Group))
			{
				var members = grp.ToList();
				if (members.Count < 2) continue;
				int going = members.Count(m => !string.IsNullOrEmpty(m.FullPath) && deleteSet.Contains(m.FullPath));
				if (going < members.Count) continue; // at least one copy already survives
				DupRow survivor = members.Where(m => m.IsReference).OrderByDescending(m => m.Modified).FirstOrDefault()
					?? members.Where(m => m.Keep).OrderByDescending(m => m.Modified).FirstOrDefault()
					?? members.OrderByDescending(m => m.Modified).First();
				if (string.IsNullOrEmpty(survivor.FullPath)) continue;
				forceKeep.Add(survivor.FullPath);
				survivor.Selected = false; survivor.Keep = true; // un-tick so a later re-click can't delete the last copy
				protectedGroups.Add(grp.Key); // count the set once (may already be counted by the dupes-only guard above)
			}
			if (forceKeep.Count > 0)
			{
				paths = paths.Where(p => !forceKeep.Contains(p.Path)).ToList();
				// Un-tick the survivor's row in the Largest-files grid too (its Selected is independent of the DupRow),
				// so a second Delete click cannot re-add and recycle the copy we just preserved.
				if (BigFilesGrid?.ItemsSource is IEnumerable<BigFileRow> bfK) foreach (var b in bfK) if (forceKeep.Contains(b.FullPath)) b.Selected = false;
			}
		}
		if (paths.Count == 0) { if (AnalyzeStatusText != null) AnalyzeStatusText.Text = L("CleanNothingSelected"); return; }
		int protectedSets = protectedGroups.Count;
		long totalSel = paths.Sum(p => p.Size);
		string confirmMsg = string.Format(L("AnRecycleConfirm"), paths.Count, FormatBytes(totalSel)) + (protectedSets > 0 ? "\n\n" + string.Format(L("AnKeepProtected"), protectedSets) : "");
		if (MessageBox.Show(this, confirmMsg, L("AnalyzeDeleteTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
		_analyzerBusy = true; isBusy = true; _refreshOwnsBusy = false; UpdateSleepBlock();
		try
		{
			await Task.Yield(); // stay on the UI thread (so the nuke warning is parented) while keeping this method async
			// Recycle via SHFileOperation with FOF_WANTNUKEWARNING. The old FileSystem.DeleteFile(OnlyErrorDialogs) set
			// FOF_NOCONFIRMATION and SILENTLY permanently-deleted any file too big for the Recycle Bin (or on a volume
			// with no bin) — the exact large files this tool surfaces — with no prompt and no way to undo. The nuke
			// warning makes Windows ask before ANY permanent deletion, so the user can decline.
			IntPtr hwnd = IntPtr.Zero;
			try { hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle; } catch { }
			string multi = string.Join("\0", paths.Select(p => p.Path)) + "\0";
			IntPtr pFrom = System.Runtime.InteropServices.Marshal.StringToHGlobalUni(multi);
			try
			{
				var op = new SHFILEOPSTRUCT { hwnd = hwnd, wFunc = FO_DELETE, pFrom = pFrom, fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_WANTNUKEWARNING) };
				try { SHFileOperation(ref op); } catch { }
			}
			finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(pFrom); }
			// Ground truth: a file the user KEPT (declined the nuke warning) still exists; only files that are actually
			// gone count toward the total and the undo. This also stops the undo toast from promising recovery for a
			// file that was permanently deleted rather than recycled.
			//
			// It is `removed`, not `freed`, and that is the whole point: the operation above passes
			// FOF_ALLOWUNDO, so a file goes to $Recycle.Bin on the SAME volume. File.Exists goes false and not
			// one cluster comes back. Reporting it as freed contradicted the confirmation shown a moment earlier
			// ("...to the Recycle Bin? You can restore them from there") and the Undo button the toast carries,
			// and it is the opposite of what the Clean screen next door says for the same case
			// (CleanDoneRecycled, "no space is freed until you empty it").
			long removed = 0; int n = 0;
			var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var (p, s) in paths)
			{
				bool exists; try { exists = File.Exists(p); } catch { exists = true; }
				if (!exists) { removed += s; n++; gone.Add(p); }
			}
			if (AnalyzeStatusText != null) AnalyzeStatusText.Text = string.Format(L("AnalyzeDeleteDone"), n, FormatBytes(removed));
			if (n > 0) { _lastDeletedBatch = gone.ToList(); ShowUndoToast(n, removed); }
			// Filter against the deleted set (no per-row File.Exists stat on the UI thread).
			if (BigFilesGrid?.ItemsSource is IEnumerable<BigFileRow> bf2) BigFilesGrid.ItemsSource = bf2.Where(x => !gone.Contains(x.FullPath)).ToList();
			if (DupesGrid?.ItemsSource is IEnumerable<DupRow> dr2)
			{
				// Drop deleted rows, then drop duplicate groups that no longer have 2+ members.
				var kept = dr2.Where(x => !gone.Contains(x.FullPath)).ToList();
				DupesGrid.ItemsSource = kept.GroupBy(x => x.Group).Where(g => g.Count() >= 2).SelectMany(g => g).ToList();
			}
		}
		finally { _analyzerBusy = false; SetBusy(busy: false); }   // SetBusy, not a raw clear — see the sibling analyzer flows
	}

	// ---------- Undo toast: restore the last deleted batch from the Recycle Bin ----------
	private List<string> _lastDeletedBatch = new();

	private System.Windows.Threading.DispatcherTimer? _undoTimer;

	private void ShowUndoToast(int n, long removedBytes)
	{
		if (AnalyzeUndoBar == null) return;
		if (AnalyzeUndoText != null) AnalyzeUndoText.Text = string.Format(L("AnDeletedToast"), n, FormatBytes(removedBytes));
		AnalyzeUndoBar.Visibility = Visibility.Visible;
		_undoTimer ??= new System.Windows.Threading.DispatcherTimer();
		_undoTimer.Stop();
		_undoTimer.Interval = TimeSpan.FromSeconds(12);
		_undoTimer.Tick -= UndoTimer_Tick;
		_undoTimer.Tick += UndoTimer_Tick;
		_undoTimer.Start();
	}

	private void UndoTimer_Tick(object? sender, EventArgs e) { _undoTimer?.Stop(); if (AnalyzeUndoBar != null) AnalyzeUndoBar.Visibility = Visibility.Collapsed; }

	private void AnalyzeUndoDismiss_Click(object sender, RoutedEventArgs e) { _undoTimer?.Stop(); if (AnalyzeUndoBar != null) AnalyzeUndoBar.Visibility = Visibility.Collapsed; }

	private async void AnalyzeUndo_Click(object sender, RoutedEventArgs e)
	{
		_undoTimer?.Stop();
		if (AnalyzeUndoBar != null) AnalyzeUndoBar.Visibility = Visibility.Collapsed;
		if (_analyzerBusy) return;
		var batch = _lastDeletedBatch;
		if (batch.Count == 0) return;
		if (AnalyzeStatusText != null) AnalyzeStatusText.Text = L("AnUndoWorking");
		int restored = await Task.Run(() => RestoreFromRecycleBin(batch));
		if (AnalyzeStatusText != null)
			AnalyzeStatusText.Text = restored >= batch.Count ? string.Format(L("AnUndoDone"), restored)
				: restored > 0 ? string.Format(L("AnUndoPartial"), restored, batch.Count)
				: L("AnUndoNone");
	}

	// Is this Recycle Bin entry a copy of the file at wantedPath? The shown name loses its extension when "hide
	// extensions for known types" is on (the Windows default), so the name is accepted with or without it - and the
	// extension is then checked against the stored $R file, which always keeps the real one. Without that second
	// check photo.jpg and photo.png are the same entry.
	private static bool IsRecycledCopyOf(string wantedPath, string originalFolder, string shownName, string storedPath)
	{
		return string.Equals(Path.GetDirectoryName(wantedPath) ?? "", originalFolder, StringComparison.OrdinalIgnoreCase)
			&& (string.Equals(Path.GetFileName(wantedPath), shownName, StringComparison.OrdinalIgnoreCase)
				|| string.Equals(Path.GetFileNameWithoutExtension(wantedPath), shownName, StringComparison.OrdinalIgnoreCase))
			&& string.Equals(Path.GetExtension(wantedPath), Path.GetExtension(storedPath), StringComparison.OrdinalIgnoreCase);
	}

	// Best-effort restore-to-original-location via the Shell Recycle Bin. Matches recycled items to the original
	// full paths we just deleted, then invokes "undelete", the verb's canonical name, which is the same in every
	// Windows display language. If nothing comes back we report it and the files are still in the Recycle Bin.
	private static int RestoreFromRecycleBin(IList<string> originalPaths)
	{
		int restored = 0;
		try
		{
			var shellType = Type.GetTypeFromProgID("Shell.Application");
			if (shellType == null) return 0;
			dynamic shell = Activator.CreateInstance(shellType)!;
			dynamic recycler = shell.NameSpace(10); // ssfBITBUCKET
			if (recycler == null) return 0;
			var want = new List<string>(originalPaths);
			dynamic items = recycler.Items();
			int cnt = (int)items.Count;
			// For each wanted original path pick the BEST (most-recently-deleted) matching bin item, so an older
			// different-content copy already in the bin under the same path is not restored by mistake. The date is
			// read as a value: the "Date deleted" column is display text with invisible direction marks in it, which
			// no DateTime parser accepts.
			var best = new Dictionary<string, (dynamic item, DateTime when)>(StringComparer.OrdinalIgnoreCase);
			for (int i = 0; i < cnt; i++)
			{
				dynamic item = items.Item(i);
				string name = (string)item.Name;
				string origLoc = (string)recycler.GetDetailsOf(item, 1); // column 1 = "Original Location" (Vista+)
				if (string.IsNullOrEmpty(origLoc)) continue;
				string storedPath = (string)item.Path;
				string? match = want.FirstOrDefault(w => IsRecycledCopyOf(w, origLoc, name, storedPath));
				if (match == null) continue;
				DateTime when = DateTime.MinValue;
				try { if ((object)item.ExtendedProperty("System.Recycle.DateDeleted") is DateTime deleted) when = deleted; } catch { }
				if (!best.TryGetValue(match, out var cur) || when > cur.when) best[match] = (item, when);
			}
			foreach (var kv in best)
			{
				dynamic item = kv.Value.item;
				item.InvokeVerb("undelete");
				bool ok; try { ok = File.Exists(kv.Key); } catch { ok = true; }
				if (ok) restored++;
			}
		}
		catch { }
		return restored;
	}

	private void AnalyzeTreemap_SizeChanged(object sender, SizeChangedEventArgs e) => DrawTreemap();

	private static readonly string[] TreemapPalette = { "#2563EB", "#16A34A", "#D97706", "#DC2626", "#7C3AED", "#0891B2", "#DB2777", "#65A30D", "#EA580C", "#0D9488", "#9333EA", "#CA8A04" };

	// Splits items recursively into the rectangle, alternating along the longer axis — a simple, correct treemap.
	private static void TreemapSplit(List<(string name, long size, int idx)> items, System.Windows.Rect r, List<(System.Windows.Rect rect, int idx)> outRects)
	{
		if (items.Count == 0) return;
		if (items.Count == 1) { outRects.Add((r, items[0].idx)); return; }
		long total = 0; foreach (var it in items) total += it.size;
		long acc = 0; int split = 0;
		for (; split < items.Count - 1; split++) { acc += items[split].size; if (acc * 2 >= total) { split++; break; } }
		if (split <= 0) split = 1; if (split >= items.Count) split = items.Count - 1;
		var a = items.GetRange(0, split);
		var b = items.GetRange(split, items.Count - split);
		long aSum = 0; foreach (var it in a) aSum += it.size;
		double frac = total > 0 ? (double)aSum / total : 0.5;
		System.Windows.Rect ra, rb;
		if (r.Width >= r.Height) { double w = r.Width * frac; ra = new System.Windows.Rect(r.X, r.Y, w, r.Height); rb = new System.Windows.Rect(r.X + w, r.Y, r.Width - w, r.Height); }
		else { double hh = r.Height * frac; ra = new System.Windows.Rect(r.X, r.Y, r.Width, hh); rb = new System.Windows.Rect(r.X, r.Y + hh, r.Width, r.Height - hh); }
		TreemapSplit(a, ra, outRects);
		TreemapSplit(b, rb, outRects);
	}

	// Category colours for the "by type" lens (Images, Video, Audio, Documents, Archives, Other).
	private static readonly string[] CatPalette = { "#2563EB", "#DC2626", "#7C3AED", "#16A34A", "#D97706", "#64748B" };

	private void AnalyzeColorLens_Changed(object sender, SelectionChangedEventArgs e)
	{
		_colorLens = AnalyzeColorLens?.SelectedIndex ?? 0;
		if (_colorLens < 0) _colorLens = 0;
		DrawTreemap();
	}

	private void PopulateColorLens()
	{
		if (AnalyzeColorLens == null) return;
		int keep = AnalyzeColorLens.SelectedIndex;
		AnalyzeColorLens.SelectionChanged -= AnalyzeColorLens_Changed;
		AnalyzeColorLens.Items.Clear();
		AnalyzeColorLens.Items.Add(L("AnLensSize"));
		AnalyzeColorLens.Items.Add(L("AnLensType"));
		AnalyzeColorLens.Items.Add(L("AnLensAge"));
		AnalyzeColorLens.SelectedIndex = keep >= 0 && keep < 3 ? keep : 0;
		AnalyzeColorLens.SelectionChanged += AnalyzeColorLens_Changed;
	}

	private void AnalyzeBreadcrumb_Click(string target)
	{
		if (string.IsNullOrEmpty(target)) return;
		_treemapCurrent = target;
		DrawTreemap();
	}

	// Lightens (f>1) or darkens (f<1) a colour, clamped — used for the "cushion" radial gradient.
	private static System.Windows.Media.Color Shade(System.Windows.Media.Color b, double f)
	{
		byte Cl(double v) => (byte)Math.Max(0, Math.Min(255, v));
		return System.Windows.Media.Color.FromRgb(Cl(b.R * f), Cl(b.G * f), Cl(b.B * f));
	}

	private System.Windows.Media.Color LensColor(string folder, int idx)
	{
		if (_colorLens == 1) // by dominant file type
		{
			int best = 5; long bestV = -1;
			if (_folderCat.TryGetValue(folder, out var arr))
				for (int i = 0; i < arr.Length; i++) if (arr[i] > bestV) { bestV = arr[i]; best = i; }
			return (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(CatPalette[best % CatPalette.Length]);
		}
		if (_colorLens == 2) // by age of the newest file inside (warm = recent, cold = old)
		{
			double days = 99999;
			if (_folderNewest.TryGetValue(folder, out var mt) && mt != default) days = (DateTime.Now - mt).TotalDays;
			string hex = days < 30 ? "#DC2626" : days < 180 ? "#EA580C" : days < 365 ? "#D97706" : days < 730 ? "#0891B2" : "#1E40AF";
			return (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
		}
		return (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(TreemapPalette[idx % TreemapPalette.Length]); // by size: distinct palette
	}

	private void RebuildBreadcrumb()
	{
		var bc = AnalyzeBreadcrumb;
		if (bc == null) return;
		bc.Children.Clear();
		if (string.IsNullOrEmpty(_treemapRoot)) return;
		// Build the chain root -> ... -> current.
		var chain = new List<string>();
		string cur = _treemapCurrent;
		while (!string.IsNullOrEmpty(cur))
		{
			chain.Insert(0, cur);
			if (string.Equals(cur, _treemapRoot, StringComparison.OrdinalIgnoreCase)) break;
			string par = (Path.GetDirectoryName(cur) ?? "").TrimEnd('\\');
			if (par.Length < _treemapRoot.Length) break;
			cur = par;
		}
		for (int i = 0; i < chain.Count; i++)
		{
			string path = chain[i];
			string label = i == 0 ? (Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } n ? n : path) : Path.GetFileName(path);
			if (string.IsNullOrEmpty(label)) label = path;
			var link = new System.Windows.Controls.Button
			{
				Content = (i == 0 ? "🗀 " : "") + label,
				Tag = path,
				Foreground = i == chain.Count - 1 ? (System.Windows.Media.Brush)FindResource("TextBrush") : (System.Windows.Media.Brush)FindResource("BlueBrush"),
				Background = System.Windows.Media.Brushes.Transparent,
				BorderThickness = new Thickness(0),
				Padding = new Thickness(2, 0, 2, 0),
				FontSize = 12,
				Cursor = System.Windows.Input.Cursors.Hand,
				VerticalAlignment = VerticalAlignment.Center
			};
			link.Click += (_, __) => AnalyzeBreadcrumb_Click((string)link.Tag);
			bc.Children.Add(link);
			if (i < chain.Count - 1)
				bc.Children.Add(new TextBlock { Text = " ›", Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
		}
	}

	private void DrawTreemap()
	{
		RebuildBreadcrumb();
		var c = AnalyzeTreemap;
		if (c == null) return;
		c.Children.Clear();
		double W = c.ActualWidth, H = c.ActualHeight;
		if (W <= 4 || H <= 4 || string.IsNullOrEmpty(_treemapCurrent)) return;
		// Children of the current folder (drill-down), or fall back to the legacy immediate-bucket list.
		List<(string Name, long Size, string Path)> src;
		if (_folderChildren.TryGetValue(_treemapCurrent, out var kids) && kids.Count > 0)
			src = kids.Select(k => (Path.GetFileName(k), _folderSize.TryGetValue(k, out var s) ? s : 0L, k)).ToList();
		else
			src = _treemapData.Select(d => (d.Name, d.Size, "")).ToList();
		var items = src.Where(i => i.Size > 0).OrderByDescending(i => i.Size).Take(24)
			.Select((i, idx) => (i.Name, i.Size, idx)).ToList();
		if (items.Count == 0) return;
		var rects = new List<(System.Windows.Rect rect, int idx)>();
		TreemapSplit(items.Select(i => ((string)i.Name, (long)i.Size, i.idx)).ToList(), new System.Windows.Rect(0, 0, W, H), rects);
		foreach (var (rect, idx) in rects)
		{
			if (rect.Width < 1 || rect.Height < 1) continue;
			var item = items[idx];
			string childPath = src.FirstOrDefault(s => s.Name == item.Name && s.Size == item.Size).Path ?? "";
			var baseCol = LensColor(childPath, idx);
			// "Cushion" look: a soft radial gradient (lighter centre, darker edge) so folders read as raised tiles.
			var brush = new System.Windows.Media.RadialGradientBrush { GradientOrigin = new System.Windows.Point(0.4, 0.35), Center = new System.Windows.Point(0.5, 0.5), RadiusX = 0.75, RadiusY = 0.75 };
			brush.GradientStops.Add(new System.Windows.Media.GradientStop(Shade(baseCol, 1.28), 0));
			brush.GradientStops.Add(new System.Windows.Media.GradientStop(baseCol, 0.55));
			brush.GradientStops.Add(new System.Windows.Media.GradientStop(Shade(baseCol, 0.66), 1));
			brush.Freeze();
			bool hasKids = !string.IsNullOrEmpty(childPath) && _folderChildren.TryGetValue(childPath, out var ck) && ck.Count > 0;
			var rectShape = new System.Windows.Shapes.Rectangle
			{
				Width = rect.Width,
				Height = rect.Height,
				Fill = brush,
				Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(90, 0, 0, 0)),
				StrokeThickness = 1,
				Tag = childPath,
				ToolTip = $"{item.Name} · {FormatBytes(item.Size)}" + (hasKids ? "\n" + L("AnDrillHint") : ""),
				Cursor = hasKids ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow
			};
			rectShape.MouseEnter += (_, __) => rectShape.Stroke = System.Windows.Media.Brushes.White;
			rectShape.MouseLeave += (_, __) => rectShape.Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(90, 0, 0, 0));
			if (hasKids)
				rectShape.MouseLeftButtonDown += (_, ev) => { if (ev.ClickCount == 2) { _treemapCurrent = childPath; DrawTreemap(); } };
			Canvas.SetLeft(rectShape, rect.X); Canvas.SetTop(rectShape, rect.Y);
			c.Children.Add(rectShape);
			if (rect.Width > 54 && rect.Height > 26)
			{
				var tb = new TextBlock { Text = $"{item.Name}\n{FormatBytes(item.Size)}", Foreground = System.Windows.Media.Brushes.White, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 2, 2, 0), MaxWidth = rect.Width - 6, IsHitTestVisible = false };
				Canvas.SetLeft(tb, rect.X); Canvas.SetTop(tb, rect.Y);
				c.Children.Add(tb);
			}
		}
	}

}
