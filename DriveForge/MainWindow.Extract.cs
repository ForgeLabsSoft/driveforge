using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Forms = System.Windows.Forms;

namespace DriveForge;

/// <summary>Getting single files back out of a .wim backup, without restoring the whole image.</summary>
public partial class MainWindow
{
	private const int ExtractMatchesShown = 500;

	// The names come from the library, not from `wimlib-imagex dir`: the tool prints through the ANSI code page,
	// which drops every letter it cannot spell (a Romanian "ș" on a Western system) - and a dropped letter is a
	// path that no longer exists when asked for.
	[StructLayout(LayoutKind.Sequential)]
	private struct WimDirEntry
	{
		public IntPtr FileName, DosName, FullPath;
		public nint Depth;
		public IntPtr Security;
		public nint SecuritySize;
		public uint Attributes;
	}

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate int WimDirCallback(IntPtr entry, IntPtr context);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate int WimOpen([MarshalAs(UnmanagedType.LPWStr)] string file, int flags, out IntPtr wim);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate int WimIterate(IntPtr wim, int image, [MarshalAs(UnmanagedType.LPWStr)] string path, int flags, WimDirCallback callback, IntPtr context);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate void WimFree(IntPtr wim);

	private sealed record WimEntry(string Path, bool IsFolder)
	{
		public override string ToString() => IsFolder ? Path + "\\" : Path;
	}

	/// <summary>Every path in one image. <paramref name="dllPath"/> is the pinned, verified library.</summary>
	private static List<WimEntry> ListWimPaths(string dllPath, string wimPath, int image, Func<bool> stopped)
	{
		IntPtr library = NativeLibrary.Load(dllPath);
		try { return ListWimPathsFrom(library, wimPath, image, stopped); }
		finally { NativeLibrary.Free(library); }
	}

	private static List<WimEntry> ListWimPathsFrom(IntPtr library, string wimPath, int image, Func<bool> stopped)
	{
		T Function<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
		int code = Function<WimOpen>("wimlib_open_wim")(wimPath, 0, out IntPtr wim);
		if (code != 0) throw new UserFacingException(string.Format(L("XtBadBackup"), code));
		try
		{
			var entries = new List<WimEntry>();
			WimDirCallback collect = (pointer, _) =>
			{
				var entry = Marshal.PtrToStructure<WimDirEntry>(pointer);
				string? path = Marshal.PtrToStringUni(entry.FullPath);
				if (path != null && path.Length > 1) entries.Add(new WimEntry(path, (entry.Attributes & 0x10) != 0));
				return stopped() ? 1 : 0;
			};
			code = Function<WimIterate>("wimlib_iterate_dir_tree")(wim, image, "\\", 1 /* recursive */, collect, IntPtr.Zero);
			GC.KeepAlive(collect);
			if (stopped()) throw new StoppedException(L("OpStopped"));
			if (code != 0) throw new UserFacingException(string.Format(L("XtBadBackup"), code));
			return entries;
		}
		finally { Function<WimFree>("wimlib_free")(wim); }
	}

	/// <summary>A folder that did not exist a moment ago: the name carries the second, and a counter when that is taken.
	/// Whatever is already there is never written over.</summary>
	private static string NewExtractFolder(string parent, DateTime when)
	{
		string baseName = Path.Combine(parent, "DriveForge-files-" + when.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture));
		for (int n = 0; n < 1000; n++)
		{
			string candidate = n == 0 ? baseName : baseName + "-" + n;
			if (Directory.Exists(candidate) || File.Exists(candidate)) continue;
			Directory.CreateDirectory(candidate);
			return candidate;
		}
		throw new IOException(baseName);
	}

	private static List<WimEntry> MatchingEntries(List<WimEntry> all, string text) =>
		all.Where(e => e.Path.Contains(text, StringComparison.CurrentCultureIgnoreCase)).Take(ExtractMatchesShown).ToList();

	/// <summary>The paths go through a list file: a few hundred of them do not fit on a command line.
	/// --no-globs, or a folder called "Documents [old]" would be read as a pattern.</summary>
	private static string[] ExtractArguments(string wimPath, int image, IEnumerable<string> paths, string destination, string listFile)
	{
		File.WriteAllLines(listFile, paths.Select(p => "\"" + p + "\""), Encoding.Unicode);
		return new[] { "extract", wimPath, image.ToString(), "@" + listFile, "--dest-dir=" + destination,
			"--preserve-dir-structure", "--no-acls", "--no-attributes", "--no-globs" };
	}

	private async void NavExtract_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy) return;
		var open = new Microsoft.Win32.OpenFileDialog { Filter = L("FltWim") + " (*.wim)|*.wim" };
		if (open.ShowDialog() != true) return;
		try { await ExtractFromBackupAsync(open.FileName); }
		catch (Exception ex)
		{
			if (stopRequested) MessageBox.Show(L("OpStopped"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Information);
			else ShowError(L("SbExtractT"), ex);
		}
		finally { SetBusy(busy: false); }
	}

	private async Task ExtractFromBackupAsync(string wimPath)
	{
		stopRequested = false;
		SetBusy(busy: true, L("XtReading"));
		ProgressBar.IsIndeterminate = true;
		string wimlibPath = await EnsureWimlibAsync();
		string info = await RunProcessCaptureAsync(wimlibPath, "info " + QuoteArgument(wimPath));
		List<string> points = Regex.Matches(info, @"Index:[ \t]*(\d+)[\s\S]*?Creation Time:[ \t]*([^\r\n]+)")
			.Select(m => m.Groups[1].Value + "  -  " + m.Groups[2].Value.Trim()).ToList();
		int image = 1;
		if (points.Count > 1)
		{
			int? chosen = ShowChooserDialog(L("SbExtractT"), L("XtPickPoint"), points.ToArray(), points.Count - 1);
			if (chosen == null) return;
			image = chosen.Value + 1;
		}
		string dllPath = Path.Combine(Path.GetDirectoryName(wimlibPath)!, "libwim-15.dll");
		List<WimEntry> all = await Task.Run(() => ListWimPaths(dllPath, wimPath, image, () => stopRequested));
		if (stopRequested) return;
		List<string>? wanted = ShowExtractDialog(all);
		if (wanted == null) return;

		using var folder = new Forms.FolderBrowserDialog { Description = L("XtPickFolder"), UseDescriptionForTitle = true };
		if (folder.ShowDialog() != Forms.DialogResult.OK) return;
		// A new folder every time, so nothing that is already there can be written over.
		string destination = NewExtractFolder(folder.SelectedPath, DateTime.Now);
		string listFile = Path.Combine(ElevatedTemp.Path, "driveforge-extract-" + Guid.NewGuid().ToString("N") + ".txt");
		try
		{
			SetBusy(busy: true, L("XtExtracting"));
			await RunProcessWithArgumentListAsync(wimlibPath, ExtractArguments(wimPath, image, wanted, destination, listFile));
		}
		finally { TryDeleteFile(listFile); }
		if (stopRequested) { MessageBox.Show(L("OpStopped"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Information); return; }
		if (MessageBox.Show(string.Format(L("XtDone"), destination), "DriveForge", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
			System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(destination) { UseShellExecute = true });
	}

	/// <summary>Search, pick, confirm. A backup holds hundreds of thousands of files, so there is no list until
	/// something is typed.</summary>
	private List<string>? ShowExtractDialog(List<WimEntry> all)
	{
		var win = new Window
		{
			Title = L("SbExtractT"), Width = 720, Height = 560, Owner = this, ShowInTaskbar = false,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Background = (System.Windows.Media.Brush)FindResource("PanelBrush")
		};
		var muted = (System.Windows.Media.Brush)FindResource("MutedBrush");
		var root = new DockPanel { Margin = new Thickness(16) };
		var head = new StackPanel();
		head.Children.Add(new TextBlock { Text = L("XtSearchHint"), Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
		var search = new TextBox { Height = 30, FontSize = 14, Margin = new Thickness(0, 0, 0, 8) };
		System.Windows.Automation.AutomationProperties.SetName(search, L("A11ySearch"));
		head.Children.Add(search);
		DockPanel.SetDock(head, Dock.Top);
		root.Children.Add(head);

		var foot = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
		var cancel = new Button { Content = L("BtnCancel"), IsCancel = true, Width = 110, Margin = new Thickness(8, 0, 0, 0), Style = (Style)FindResource("GhostButtonStyle") };
		var ok = new Button { Content = L("XtExtract"), IsEnabled = false, MinWidth = 110, Style = (Style)FindResource("GreenButtonStyle") };
		DockPanel.SetDock(cancel, Dock.Right);
		DockPanel.SetDock(ok, Dock.Right);
		var count = new TextBlock { Foreground = muted, VerticalAlignment = VerticalAlignment.Center };
		foot.Children.Add(cancel); foot.Children.Add(ok); foot.Children.Add(count);
		DockPanel.SetDock(foot, Dock.Bottom);
		root.Children.Add(foot);

		var list = new ListBox { SelectionMode = SelectionMode.Extended };
		root.Children.Add(list);
		// Waits for a pause in typing: a whole-image scan per keystroke makes the box lag.
		var pause = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
		pause.Tick += (_, __) =>
		{
			pause.Stop();
			string text = search.Text.Trim();
			List<WimEntry> found = text.Length < 2 ? new List<WimEntry>() : MatchingEntries(all, text);
			list.ItemsSource = found;
			count.Text = text.Length < 2 ? "" : string.Format(L(found.Count == ExtractMatchesShown ? "XtMatchesMore" : "XtMatches"), found.Count);
		};
		search.TextChanged += (_, __) => { pause.Stop(); pause.Start(); };
		list.SelectionChanged += (_, __) => ok.IsEnabled = list.SelectedItems.Count > 0;
		ok.Click += (_, __) => win.DialogResult = true;
		win.Content = root;
		win.Loaded += (_, __) => search.Focus();
		bool confirmed = win.ShowDialog() == true;
		pause.Stop();
		return confirmed ? list.SelectedItems.Cast<WimEntry>().Select(x => x.Path).ToList() : null;
	}
}
