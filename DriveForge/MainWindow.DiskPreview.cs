using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DriveForge;

public partial class MainWindow
{
	private static readonly TimeSpan PreviewScanBudget = TimeSpan.FromSeconds(8);   // shared by all the volumes of one disk

	private sealed record ErasePreview(PreviewLayout Layout, IReadOnlyDictionary<string, PreviewScan> Scans);

	/// <summary>Reads what is on the disk that is about to be erased. Returns null when it cannot be read; the confirmation is then text only.</summary>
	private async Task<ErasePreview?> ReadErasePreviewAsync(int diskNumber)
	{
		System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
		try
		{
			Task<string> query = RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(DiskPreview.Script(diskNumber)));
			if (await Task.WhenAny(query, Task.Delay(TimeSpan.FromSeconds(30))) != query) { Log("The disk preview query did not answer; showing the text confirmation only."); return null; }
			string output = await query;
			PreviewLayout layout = DiskPreview.Parse(output);
			if (!DiskPreview.ListsPartitions(output, layout)) return null;
			// A failing drive can block inside one directory call, where no time check runs: the wait itself is bounded too.
			var found = new System.Collections.Concurrent.ConcurrentDictionary<string, PreviewScan>(StringComparer.OrdinalIgnoreCase);
			bool abandoned = false;
			Task walk = Task.Run(() =>
			{
				var clock = System.Diagnostics.Stopwatch.StartNew();
				foreach (PreviewPartition p in layout.Partitions.Where(DiskPreview.IsReadable))
					found[p.Letter] = DiskPreview.Scan(p.Letter + @":\", PreviewScanBudget - clock.Elapsed, () => (isBusy && stopRequested) || Volatile.Read(ref abandoned));
			});
			if (await Task.WhenAny(walk, Task.Delay(PreviewScanBudget + TimeSpan.FromSeconds(3))) == walk) await walk;
			else Volatile.Write(ref abandoned, true);
			return new ErasePreview(layout, new Dictionary<string, PreviewScan>(found, StringComparer.OrdinalIgnoreCase));
		}
		catch (Exception ex) { Log("Could not read the disk preview: " + ex.Message); return null; }
		finally { System.Windows.Input.Mouse.OverrideCursor = null; }
	}

	/// <summary>The "this disk currently contains" lines, with file counts and the largest folders.</summary>
	private string DescribeErasePreview(ErasePreview preview)
	{
		var lines = new List<string>();
		foreach (PreviewPartition p in preview.Layout.Partitions)
		{
			if (!DiskPreview.IsReadable(p))
			{
				lines.Add("   " + FormatBytes(p.Size) + " - " + L("PvUnreadable"));
				continue;
			}
			lines.Add("   " + p.Letter + ": " + (p.Label.Length > 0 ? p.Label : L("DiskNoLabel")) + " - " + FormatBytes(p.Size));
			if (!preview.Scans.TryGetValue(p.Letter, out PreviewScan? scan)) continue;
			lines.Add("      " + string.Format(L(scan.Complete ? "PvFiles" : "PvFilesAtLeast"), scan.Files.ToString("N0"), FormatBytes(scan.Complete ? scan.Bytes : Math.Max(scan.Bytes, p.Used))));
			if (scan.TopFolders.Count > 0)
				lines.Add("      " + string.Format(L("PvFolders"), string.Join(", ", scan.TopFolders.Select(f => f.Name + " (" + (scan.Complete ? "" : "\u2265 ") + FormatBytes(f.Bytes) + ")"))));
		}
		return lines.Count > 0 ? string.Join("\n", lines) : "   " + L("DiskEmpty");
	}

	/// <summary>Now / after bars for the target disk, the untouched disks, and the full confirmation text. True only on OK (or Yes).</summary>
	private bool ShowEraseConfirmation(string title, string text, ErasePreview? preview, DiskItem disk, IReadOnlyList<(string Name, string Detail, long Bytes)> result,
		MessageBoxButton buttons = MessageBoxButton.OKCancel)
	{
		bool yesNo = buttons == MessageBoxButton.YesNo;
		if (preview == null)
			return MessageBox.Show(text, title, buttons, MessageBoxImage.Warning, yesNo ? MessageBoxResult.No : MessageBoxResult.Cancel)
				== (yesNo ? MessageBoxResult.Yes : MessageBoxResult.OK);

		Brush textBrush = (Brush)FindResource("TextBrush");
		var body = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
		TextBlock Heading(string s) => new() { Text = s, Foreground = textBrush, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap };

		Color danger = Color.FromRgb(0x7F, 0x1D, 0x1D), kept = Color.FromRgb(0x33, 0x41, 0x55), fresh = Color.FromRgb(0x14, 0x53, 0x2D);
		var now = new List<(long, string, string, Color)>();
		long covered = 0;
		foreach (PreviewPartition p in preview.Layout.Partitions)
		{
			covered += p.Size;
			string name = p.Letter.Length == 1 ? p.Letter + ": " + p.Label : p.FileSystem;
			string detail = DiskPreview.IsReadable(p) ? FormatBytes(p.Used) + " / " + FormatBytes(p.Size) : FormatBytes(p.Size);
			now.Add((p.Size, name.Trim(), detail, danger));
		}
		if (disk.Size - covered > 64L * 1024 * 1024) now.Add((disk.Size - covered, L("PvUnallocated"), FormatBytes(disk.Size - covered), kept));

		var after = new List<(long, string, string, Color)>();
		foreach (var part in result) after.Add((part.Bytes, part.Name, part.Detail, fresh));
		long left = disk.Size - result.Sum(p => p.Bytes);
		if (left > 64L * 1024 * 1024) after.Add((left, L("PvUnallocated"), FormatBytes(left), kept));

		body.Children.Add(Heading(L("PvNow")));
		body.Children.Add(PreviewBar(now));
		body.Children.Add(Heading(L("PvAfter")));
		body.Children.Add(PreviewBar(after));

		if (preview.Layout.Others.Count > 0)
		{
			body.Children.Add(Heading(L("PvUntouched")));
			var chips = new WrapPanel { Margin = new Thickness(0, 0, 0, 14) };
			foreach (PreviewOtherDisk d in preview.Layout.Others)
				chips.Children.Add(new Border
				{
					Background = new SolidColorBrush(kept), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 6),
					Child = new TextBlock { Foreground = textBrush, Text = (d.Letters.Length > 0 ? d.Letters + "  " : "") + d.Name + ", " + FormatBytes(d.Size) },
				});
			body.Children.Add(chips);
		}

		body.Children.Add(new TextBlock { Text = text, Foreground = textBrush, FontSize = 14, TextWrapping = TextWrapping.Wrap });

		// The screen the main window is on, not the primary one: a second monitor may be shorter.
		var dpi = VisualTreeHelper.GetDpi(this);
		var work = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle).WorkingArea;
		var area = new Rect(work.Left / dpi.DpiScaleX, work.Top / dpi.DpiScaleY, work.Width / dpi.DpiScaleX, work.Height / dpi.DpiScaleY);
		var win = new Window
		{
			Title = title, Width = 680, SizeToContent = SizeToContent.Height,
			MaxHeight = Math.Max(480, area.Height - 40),
			ResizeMode = ResizeMode.NoResize, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Background = (Brush)FindResource("PanelBrush"), FlowDirection = FlowDirection,
		};
		var root = new DockPanel();
		var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
		var strip = new Border { Background = (Brush)FindResource("BoxBrush"), Padding = new Thickness(18, 12, 18, 12), Child = row };
		DockPanel.SetDock(strip, Dock.Bottom);
		var ok = new Button { Content = LocalizedText(yesNo ? "BtnYes" : "BtnOk"), MinWidth = 96, Padding = new Thickness(14, 6, 14, 6) };
		// Cancel is both the default and the Escape button: Enter must never erase a disk.
		var cancel = new Button { Content = LocalizedText(yesNo ? "BtnNo" : "BtnCancel"), MinWidth = 96, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(8, 0, 0, 0), IsDefault = true, IsCancel = true };
		if (TryFindResource("GhostButtonStyle") is Style ghost) { ok.Style = ghost; cancel.Style = ghost; }
		ok.Click += (_, _) => win.DialogResult = true;
		row.Children.Add(ok); row.Children.Add(cancel);
		root.Children.Add(strip);
		root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
		win.Content = root;
		win.Loaded += (_, _) =>
		{
			// Centred on the main window, a tall dialog can reach below the screen and hide its buttons.
			if (win.Top + win.ActualHeight > area.Bottom) win.Top = Math.Max(area.Top, area.Bottom - win.ActualHeight);
			cancel.Focus();
		};
		return win.ShowDialog() == true;
	}

	/// <summary>Segments in proportion to their size, with a floor so a small partition is still visible.</summary>
	private static Grid PreviewBar(IReadOnlyList<(long Bytes, string Name, string Detail, Color Fill)> segments)
	{
		var grid = new Grid { Height = 48, Margin = new Thickness(0, 0, 0, 14) };
		if (segments.Count == 0) return grid;
		long total = Math.Max(1, segments.Sum(s => s.Bytes));
		for (int i = 0; i < segments.Count; i++)
		{
			var s = segments[i];
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.12, (double)s.Bytes / total), GridUnitType.Star) });
			var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
			foreach (string line in new[] { s.Name, s.Detail })
				text.Children.Add(new TextBlock { Text = line, Foreground = Brushes.White, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
			var box = new Border
			{
				Background = new SolidColorBrush(s.Fill), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 2, 8, 2),
				Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0), Child = text, ToolTip = s.Name + "  " + s.Detail,
			};
			Grid.SetColumn(box, i);
			grid.Children.Add(box);
		}
		return grid;
	}
}
