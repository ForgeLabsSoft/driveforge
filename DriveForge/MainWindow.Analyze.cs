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
			_bigFilesRoot = _dupesRoot = FullFolder(root);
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
	internal static bool UnderFolder(string filePath, string folderFull)
	{
		try
		{
			string p = LongPath(filePath);
			string f = LongPath(folderFull);
			string prefix = f.EndsWith("\\") ? f : f + "\\";   // a drive root already ends in one
			return p.TrimEnd('\\').Equals(f.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
				|| p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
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
	private string StampProtected(IEnumerable<DupRow>? rows) => StampProtected(rows, out _);

	/// <summary><paramref name="unreadable"/> is true when the box holds something that is not a full path, so no protection could be computed.</summary>
	private string StampProtected(IEnumerable<DupRow>? rows, out bool unreadable)
	{
		string raw = AnalyzeMasterBox?.Text ?? "";
		unreadable = !TryNormalizeProtectedFolder(raw, out string full);
		if (rows != null) foreach (var d in rows) d.IsReference = IsSystemFile(d.FullPath) || (full.Length > 0 && UnderFolder(d.FullPath, full));
		return full;
	}

	// Windows' own folders are always protected. A scan of a whole drive lists their duplicates like any other,
	// and the app runs elevated - "keep one per set" there would recycle parts of the system and installed programs.
	private static bool IsSystemFile(string path) =>
		new[]
		{
			Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
			Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
		}
		.Select(Environment.GetFolderPath)
		.Any(folder => folder.Length > 0 && UnderFolder(path, folder));

	[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
	private static extern uint GetLongPathName(string lpszShortPath, System.Text.StringBuilder lpszLongPath, uint cchBuffer);

	/// <summary>
	/// The path with every folder that is a junction or symbolic link replaced by where it really points. "D:\Scan\Documents\a.jpg" is
	/// inside "D:\Master" when Documents is a junction to it, and no text comparison of the two strings can say so. Walked per path,
	/// so it is for the few files about to be deleted, not for every row of a scan.
	/// </summary>
	internal static string ResolveLinks(string path)
	{
		try
		{
			string full = Path.GetFullPath(path);
			string root = Path.GetPathRoot(full) ?? "";
			string current = root;
			foreach (string part in full.Substring(root.Length).Split('\\', StringSplitOptions.RemoveEmptyEntries))
			{
				current = Path.Combine(current, part);
				FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
				if (info.Exists && info.LinkTarget != null)
				{
					FileSystemInfo? target = info.ResolveLinkTarget(true);
					if (target != null) current = target.FullName;
				}
			}
			return TrimSeparator(current);
		}
		catch { return path; }
	}

	/// <summary>Is the file inside the folder, by name OR once junctions are followed on both sides?</summary>
	internal static bool UnderFolderThroughLinks(string filePath, string folder) =>
		UnderFolder(filePath, folder) || UnderFolder(ResolveLinks(filePath), ResolveLinks(folder));

	/// <summary>Drops a trailing backslash, except on a drive root: "C:\" must stay "C:\", because "C:" means "the current folder of drive C".</summary>
	/// <summary>Empty means "no protected folder" (fine). Anything else must be a full path; "Documents" or "C:" or a path with illegal characters is refused.</summary>
	internal static bool TryNormalizeProtectedFolder(string raw, out string full)
	{
		full = "";
		if (string.IsNullOrWhiteSpace(raw)) return true;
		try
		{
			string text = raw.Trim();
			string afterDrive = text.StartsWith(@"\\?\", StringComparison.Ordinal) ? text.Substring(4) : text;
			if (afterDrive.IndexOfAny(new[] { '<', '>', '"', '|', '*', '?' }) >= 0) return false;
			if (!Path.IsPathFullyQualified(text)) return false;
			full = TrimSeparator(Path.GetFullPath(text));
			return true;
		}
		catch { full = ""; return false; }
	}

	internal static string TrimSeparator(string full) => full.Length <= 3 && full.EndsWith("\\") ? full : full.TrimEnd('\\');

	// Canonical full path with any 8.3 short components expanded (falls back to GetFullPath when the path
	// doesn't exist or expansion fails). Used so a short-name path can't defeat a folder-prefix comparison.
	private static string LongPath(string path)
	{
		string full;
		try { full = TrimSeparator(Path.GetFullPath(path)); } catch { return path; }
		if (full.IndexOf('~') < 0) return full; // no 8.3 component -> nothing to expand
		try
		{
			var sb = new System.Text.StringBuilder(1024);
			uint r = GetLongPathName(full, sb, (uint)sb.Capacity);
			if (r > 0 && r < sb.Capacity) return TrimSeparator(sb.ToString());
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
		foreach (var f in SafeFiles(root, forDeletion: false))   // a read-only walk of the folder the user chose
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
			var partial = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal); // exact paths: on a case-sensitive folder a.bin and A.bin are two files;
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
			var full = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal); // exact paths: on a case-sensitive folder a.bin and A.bin are two files;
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

	/// <summary>SHA-256 of the file, read in 1 MiB pieces so Stop is seen between them (one call over a 100 GB file could not be interrupted). Empty on a read failure or a stop.</summary>
	private string HashFile(string path)
	{
		try
		{
			using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
			using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
			byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 20);
			try
			{
				int read;
				while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
				{
					if (_analyzerStop) return "";
					sha.AppendData(buffer, 0, read);
				}
			}
			finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
			return Convert.ToHexString(sha.GetHashAndReset());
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
	private string _bigFilesRoot = "", _dupesRoot = "";   // the folder each result grid was produced from

	private static string FullFolder(string path) { try { return TrimSeparator(Path.GetFullPath(path.Trim())); } catch { return path; } }

	private async void AnalyzeSmartClean_Click(object sender, RoutedEventArgs e)
	{
		if (_analyzerBusy) return;
		// Results belong to the folder they were made from: those of another folder are not "the results" of the one named now.
		bool hasResults = DupesGrid?.ItemsSource is IEnumerable<DupRow> r0 && r0.Any()
			&& string.Equals(_dupesRoot, FullFolder(AnalyzePathBox?.Text ?? ""), StringComparison.OrdinalIgnoreCase);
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
			// The Largest-files grid belongs to the scan that made it. Left in place under another folder's similar-photo results, its
			// ticks would join this delete batch with nothing on screen to say so.
			string simRoot = FullFolder(root);
			if (!string.Equals(simRoot, _bigFilesRoot, StringComparison.OrdinalIgnoreCase)) { if (BigFilesGrid != null) BigFilesGrid.ItemsSource = null; _bigFilesRoot = ""; }
			_dupesRoot = simRoot;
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
		foreach (var f in SafeFiles(root, forDeletion: false))   // a read-only walk of the folder the user chose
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
	/// <summary>
	/// The copy that was to survive was chosen BEFORE the confirmation. If it has gone, or changed, since, the copies still listed may be the last
	/// ones: for each set whose every remaining copy is about to be deleted, the newest of them is taken off the list.
	/// </summary>
	private List<(string Path, long Size)> KeepALastCopyThatIsStillThere(List<(string Path, long Size)> paths, Func<string, bool> unchanged)
	{
		if (DupesGrid?.ItemsSource is not IEnumerable<DupRow> rows) return paths;
		var del = new HashSet<string>(paths.Select(p => p.Path), StringComparer.OrdinalIgnoreCase);
		foreach (var grp in rows.GroupBy(x => x.Group))
		{
			var ms = grp.Where(m => !string.IsNullOrEmpty(m.FullPath)).ToList();
			if (ms.Count < 2 || !ms.Any(m => del.Contains(m.FullPath))) continue;
			if (ms.Any(m => !del.Contains(m.FullPath) && unchanged(m.FullPath))) continue;   // a copy that stays is still there
			del.Remove(ms.Where(m => del.Contains(m.FullPath)).OrderByDescending(m => m.Modified).First().FullPath);
		}
		return paths.Where(p => del.Contains(p.Path)).ToList();
	}

	private const long MaxDecodedPixels = 120_000_000;   // a 30 000 x 4 000 picture; more is a decompression bomb or not a photo

	private static ulong? ComputeDHash(string path)
	{
		try
		{
			// The header says how big the picture is BEFORE it is decoded; a small file can declare a gigapixel canvas.
			// ONE open of the file for both the size check and the decode: opening the path a second time would decode whatever is there by then.
			using var header = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
			using (var probe = System.Drawing.Image.FromStream(header, false, false))
				if ((long)probe.Width * probe.Height > MaxDecodedPixels) return null;
			header.Position = 0;
			using var bmp = new System.Drawing.Bitmap(header);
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
		try { Process.Start(new ProcessStartInfo(ResolveSystemTool("explorer.exe"), "/select,\"" + path + "\"") { UseShellExecute = true }); } catch { }
	}

	/// <summary>Types Windows would RUN rather than show. A scan lists files from anywhere, this app is usually elevated, and a double-click
	/// in a list is not consent to execute whatever is in it.</summary>
	internal static bool WouldRunAsProgram(string path) =>
		Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".com" or ".bat" or ".cmd" or ".ps1" or ".psm1" or ".vbs" or ".vbe" or ".js" or ".jse"
			or ".wsf" or ".wsh" or ".msi" or ".msp" or ".scr" or ".pif" or ".lnk" or ".hta" or ".cpl" or ".reg" or ".jar" or ".msc" or ".gadget"
			or ".appx" or ".msix" or ".appinstaller" or ".application" or ".url" or ".chm" or ".inf" or ".sys" or ".dll";

	/// <summary>Opens a scanned file with its viewer - but only an ordinary file, and a program or script is shown in Explorer instead.</summary>
	private void OpenScannedFile(string path)
	{
		if (!IsPlainFile(path)) return;
		try
		{
			if (WouldRunAsProgram(path))
				Process.Start(new ProcessStartInfo(ResolveSystemTool("explorer.exe"), "/select,\"" + path + "\"") { UseShellExecute = true });
			else
				Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
		}
		catch { }
	}

	private void AnalyzeRow_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
	{
		string? path = ReferenceEquals(sender, BigFilesGrid) ? (BigFilesGrid?.SelectedItem as BigFileRow)?.FullPath
			: ReferenceEquals(sender, DupesGrid) ? (DupesGrid?.SelectedItem as DupRow)?.FullPath
			: null;   // the row of the grid that was clicked, never a selection another grid still holds
		if (string.IsNullOrEmpty(path)) return;
		OpenScannedFile(path);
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
				tile.MouseLeftButtonDown += (_, ev) => { if (ev.ClickCount == 2) OpenScannedFile(rowRef.FullPath); };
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

	/// <summary>A thumbnail is a picture OF a file, not of a path: the key carries the size and modified time, so a file replaced under the same name (or another disk under the same letter) is not shown with the old picture.</summary>
	internal static string ThumbnailKey(string path)
	{
		try { var fi = new FileInfo(path); return path + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks; }
		catch { return path; }
	}

	// Loads shell thumbnails one at a time (serial -> avoids shell COM contention at scale) with a shared cache.
	private async Task LoadGalleryThumbsAsync(List<(string path, Image img)> items, System.Threading.CancellationToken ct)
	{
		foreach (var (path, img) in items)
		{
			if (ct.IsCancellationRequested) return;
			System.Windows.Media.ImageSource? src;
			string cacheKey = ThumbnailKey(path);
			lock (_thumbCache) _thumbCache.TryGetValue(cacheKey, out src);
			if (src == null)
			{
				try { src = await Task.Run(() => GetShellThumbnail(path, 200)); } catch { src = null; }
				// Bound the process-wide thumbnail cache so scanning many large folders can't grow it to multiple GB of
				// frozen bitmaps for the whole session. When it gets large, drop it wholesale (thumbs re-generate on demand).
				if (src != null) lock (_thumbCache) { if (_thumbCache.Count >= 3000) _thumbCache.Clear(); _thumbCache[cacheKey] = src; }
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
		string amMasterFull = StampProtected(DupesGrid?.ItemsSource as IEnumerable<DupRow>, out bool masterUnreadable);
		// A protected-folder box that cannot be read as a folder used to mean "no protection" without a word.
		if (masterUnreadable) { MessageBox.Show(L("AnProtectedBad"), L("AnalyzeDeleteTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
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
		// A copy marked as the one to keep stays, however it got ticked - including through the Largest-files grid.
		var keptByDupes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		if (DupesGrid?.ItemsSource is IEnumerable<DupRow> drKept) foreach (var d in drKept) if (d.Keep || d.IsReference) keptByDupes.Add(d.FullPath);
		// What the scan saw, per path: the size and modified time the confirmation is about to describe.
		var scanned = new Dictionary<string, (long Size, DateTime Modified)>(StringComparer.OrdinalIgnoreCase);
		if (BigFilesGrid?.ItemsSource is IEnumerable<BigFileRow> bfS) foreach (var b in bfS) scanned[b.FullPath] = (b.Size, b.Modified);
		if (DupesGrid?.ItemsSource is IEnumerable<DupRow> drS) foreach (var d in drS) scanned[d.FullPath] = (d.Size, d.Modified);
		bool Unchanged(string path) => scanned.TryGetValue(path, out var s) && StillTheScannedFile(path, s.Size, s.Modified);
		// Master-folder ("protected") filter for the Largest-files grid: a ticked big file inside the master folder must
		// NEVER be deleted. BigFileRow has no IsReference flag, so filter by the LIVE master path computed above.
		if (BigFilesGrid?.ItemsSource is IEnumerable<BigFileRow> bf) paths.AddRange(bf.Where(x => x.Selected && !keptByDupes.Contains(x.FullPath) && !IsSystemFile(x.FullPath) && (amMasterFull.Length == 0 || !UnderFolder(x.FullPath, amMasterFull))).Select(x => (x.FullPath, x.Size)));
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
				int going = members.Count(m => !string.IsNullOrEmpty(m.FullPath) && (deleteSet.Contains(m.FullPath) || !Unchanged(m.FullPath)));
				if (going < members.Count) continue; // at least one copy already survives
				// A copy that changed since the scan is not a copy of the others any more. If none is left that still is, the whole set
				// stays: deleting the ticked ones would leave nothing identical to what was scanned.
				members = members.Where(m => Unchanged(m.FullPath)).ToList();
				if (members.Count == 0) { foreach (var m in grp) forceKeep.Add(m.FullPath); protectedGroups.Add(grp.Key); continue; }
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
			// The shell deletes whatever a path is NOW: a folder that took the place of a scanned file after the confirmation would go
			// with everything in it. Only ordinary files still standing there are handed over.
			int listed = paths.Count;
			paths = paths.Where(p => Unchanged(p.Path)).ToList();   // ordinary AND the file that was scanned: not replaced, not another disk's file under a reused letter
			paths = KeepALastCopyThatIsStillThere(paths, Unchanged);
			string[] guarded = new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData }
				.Select(Environment.GetFolderPath).Where(s => s.Length > 0).Append(amMasterFull).Where(s => s.Length > 0).ToArray();
			// A junction between the scan and now (or one the scan walked through) can put a listed file inside a protected folder.
			paths = paths.Where(p => !guarded.Any(g => UnderFolderThroughLinks(p.Path, g))).ToList();
			int left = listed - paths.Count;
			if (left > 0) Log($"Analyzer delete: {left} file(s) left alone - no longer the file that was scanned.");
			string multi = string.Join("\0", paths.Select(p => p.Path)) + "\0";
			IntPtr pFrom = System.Runtime.InteropServices.Marshal.StringToHGlobalUni(multi);
			DateTime deleteStarted = DateTime.Now;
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
			if (AnalyzeStatusText != null) AnalyzeStatusText.Text = string.Format(L("AnalyzeDeleteDone"), n, FormatBytes(removed)) + (left > 0 ? " " + string.Format(L("AnSkippedChanged"), left) : "");
			if (n > 0) { _lastDeletedBatch = gone.ToList(); _lastDeletedSince = deleteStarted; _lastDeletedSizes = paths.Where(p => gone.Contains(p.Path)).ToDictionary(p => p.Path, p => p.Size, StringComparer.OrdinalIgnoreCase); ShowUndoToast(n, removed); }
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
	private DateTime _lastDeletedSince;
	private Dictionary<string, long> _lastDeletedSizes = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>Is this Recycle Bin entry the one THIS deletion made: deleted after it began, and of the size that was deleted? An older
	/// item under the same path (another version, deleted last week) is neither.</summary>
	internal static bool IsThisDeletion(DateTime deletedAt, DateTime since, long itemSize, long expectedSize) =>
		deletedAt != DateTime.MinValue && itemSize == expectedSize
			// The shell does not say whether its date is local or UTC, so accept the start time in either reading.
			&& (deletedAt >= since - TimeSpan.FromSeconds(5) || deletedAt >= since.ToUniversalTime() - TimeSpan.FromSeconds(5));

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
		_analyzerBusy = true;   // a scan or a delete must not start while the Recycle Bin is being walked
		int restored;
		try { restored = await Task.Run(() => RestoreFromRecycleBin(batch, _lastDeletedSince, _lastDeletedSizes)); }
		finally { _analyzerBusy = false; }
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
	private static int RestoreFromRecycleBin(IList<string> originalPaths, DateTime since, IReadOnlyDictionary<string, long> sizes)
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
				long itemSize = -1; try { itemSize = (long)item.Size; } catch { }
				if (!sizes.TryGetValue(match, out long expected) || !IsThisDeletion(when, since, itemSize, expected)) continue;
				if (!best.TryGetValue(match, out var cur) || when > cur.when) best[match] = (item, when);
			}
			foreach (var kv in best)
			{
				dynamic item = kv.Value.item;
				if (File.Exists(kv.Key)) continue;   // something new lives there now: restoring would ask to overwrite it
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
