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
	// Small reusable modal dialog with a dropdown — returns the chosen index, or null if cancelled.
	private int? ShowChooserDialog(string title, string prompt, string[] options, int defaultIndex)
	{
		var win = new Window
		{
			Title = title,
			SizeToContent = SizeToContent.WidthAndHeight,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			ResizeMode = ResizeMode.NoResize,
			ShowInTaskbar = false,
			Background = (System.Windows.Media.Brush)FindResource("PanelBrush")
		};
		var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(22) };
		panel.Children.Add(new System.Windows.Controls.TextBlock
		{
			Text = prompt, Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"),
			TextWrapping = TextWrapping.Wrap, MaxWidth = 420, Margin = new Thickness(0, 0, 0, 14), FontSize = 14
		});
		var combo = new System.Windows.Controls.ComboBox { Height = 32, FontSize = 13 };
		foreach (var o in options) combo.Items.Add(o);
		combo.SelectedIndex = (defaultIndex >= 0 && defaultIndex < options.Length) ? defaultIndex : 0;
		panel.Children.Add(combo);
		var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
		var ok = new System.Windows.Controls.Button { Content = L("BtnOk"), Width = 96, Style = (Style)FindResource("GreenButtonStyle") };
		var cancel = new System.Windows.Controls.Button { Content = L("BtnCancel"), IsCancel = true, Width = 96, Margin = new Thickness(8, 0, 0, 0), Style = (Style)FindResource("GhostButtonStyle") };
		ok.Click += (_, __) => { win.DialogResult = true; };
		cancel.Click += (_, __) => { win.DialogResult = false; };
		row.Children.Add(ok); row.Children.Add(cancel);
		panel.Children.Add(row);
		win.Content = panel;
		return win.ShowDialog() == true ? combo.SelectedIndex : (int?)null;
	}

	// Richer command-style chooser: one clickable row per action (icon + title + description),
	// destructive rows tinted red. Reuses the existing localized labels — splits them into a
	// title and a muted description on " (...)" or " — ", so no new translation keys are needed.
	// glyphs/danger may be null. Returns the chosen index, or null if cancelled.
	private int? ShowActionMenu(string title, string prompt, string[] options, int[] glyphs, bool[]? danger, int defaultIndex)
	{
		var win = new Window
		{
			Title = title,
			SizeToContent = SizeToContent.Height,
			Width = 470,
			MaxHeight = 680,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			ResizeMode = ResizeMode.NoResize,
			ShowInTaskbar = false,
			Background = (System.Windows.Media.Brush)FindResource("PanelBrush")
		};
		var root = new System.Windows.Controls.DockPanel();

		// Header band (title + optional context prompt).
		var hdr = new System.Windows.Controls.Border
		{
			Background = (System.Windows.Media.Brush)FindResource("BlueBrush"),
			Padding = new Thickness(16, 12, 16, 12)
		};
		var hdrStack = new System.Windows.Controls.StackPanel();
		hdrStack.Children.Add(new System.Windows.Controls.TextBlock
		{
			Text = title, Foreground = System.Windows.Media.Brushes.White,
			FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
		});
		if (!string.IsNullOrWhiteSpace(prompt))
			hdrStack.Children.Add(new System.Windows.Controls.TextBlock
			{
				Text = prompt, Foreground = System.Windows.Media.Brushes.White, Opacity = 0.85,
				FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0)
			});
		hdr.Child = hdrStack;
		System.Windows.Controls.DockPanel.SetDock(hdr, System.Windows.Controls.Dock.Top);
		root.Children.Add(hdr);

		// Footer (Cancel).
		var ftr = new System.Windows.Controls.Border
		{
			Padding = new Thickness(14, 10, 14, 12),
			BorderBrush = (System.Windows.Media.Brush)FindResource("Border2Brush"),
			BorderThickness = new Thickness(0, 1, 0, 0)
		};
		var cancelBtn = new System.Windows.Controls.Button
		{
			Content = L("BtnCancel"), IsCancel = true, Width = 100, HorizontalAlignment = HorizontalAlignment.Right,
			Style = (Style)FindResource("GhostButtonStyle")
		};
		ftr.Child = cancelBtn;
		System.Windows.Controls.DockPanel.SetDock(ftr, System.Windows.Controls.Dock.Bottom);
		root.Children.Add(ftr);

		// Scrollable list of action rows (fills the remaining space).
		var sv = new System.Windows.Controls.ScrollViewer { VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto };
		var list = new System.Windows.Controls.StackPanel { Margin = new Thickness(10, 8, 10, 8) };
		var muted = (System.Windows.Media.Brush)FindResource("MutedBrush");
		var txtb = (System.Windows.Media.Brush)FindResource("TextBrush");
		var iconNormalBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x16, 0x24, 0x3F));
		var iconDangerBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2C, 0x17, 0x17));
		var iconNormalFg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xBC, 0xD2, 0xEE));
		var iconDangerFg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF0, 0xA6, 0xA6));
		var dangerTitleFg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF2, 0xC0, 0xC0));
		var hoverBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x15, 0x29, 0x4A));
		int? result = null;

		// Build the row button template once: a full-width Border whose content stretches (so the chevron
		// sits on the right edge) and which highlights on hover. GhostButtonStyle can't do either.
		var rowTemplate = new System.Windows.Controls.ControlTemplate(typeof(System.Windows.Controls.Button));
		var bdf = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.Border), "Bd");
		bdf.SetValue(System.Windows.Controls.Border.CornerRadiusProperty, new CornerRadius(8));
		bdf.SetValue(System.Windows.Controls.Border.BackgroundProperty, System.Windows.Media.Brushes.Transparent);
		bdf.SetBinding(System.Windows.Controls.Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
		bdf.SetBinding(System.Windows.Controls.Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
		bdf.SetBinding(System.Windows.Controls.Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
		var cpf = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.ContentPresenter));
		cpf.SetValue(System.Windows.Controls.ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
		cpf.SetValue(System.Windows.Controls.ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
		bdf.AppendChild(cpf);
		rowTemplate.VisualTree = bdf;
		var hoverTrig = new System.Windows.Trigger { Property = System.Windows.UIElement.IsMouseOverProperty, Value = true };
		hoverTrig.Setters.Add(new Setter(System.Windows.Controls.Border.BackgroundProperty, hoverBg, "Bd"));
		rowTemplate.Triggers.Add(hoverTrig);

		for (int i = 0; i < options.Length; i++)
		{
			int idx = i;
			string lab = options[i] ?? "";
			string tt = lab, ds = "";
			// Prefer the parenthetical as the description when the label ends with ")"; otherwise split on em-dash.
			int op = lab.IndexOf(" (", StringComparison.Ordinal);
			int em = lab.IndexOf(" — ", StringComparison.Ordinal);
			if (op > 0 && lab.EndsWith(")", StringComparison.Ordinal))
			{
				tt = lab.Substring(0, op);
				ds = lab.Substring(op + 2, lab.Length - op - 3);
			}
			else if (em > 0)
			{
				tt = lab.Substring(0, em);
				ds = lab.Substring(em + 3);
			}
			bool dg = danger != null && i < danger.Length && danger[i];

			var btn = new System.Windows.Controls.Button
			{
				Template = rowTemplate,
				Background = System.Windows.Media.Brushes.Transparent,
				Foreground = txtb,
				BorderThickness = new Thickness(0),
				HorizontalContentAlignment = HorizontalAlignment.Stretch,
				Cursor = System.Windows.Input.Cursors.Hand,
				Padding = new Thickness(9, 8, 9, 8),
				Margin = new Thickness(0, 0, 0, 3),
				SnapsToDevicePixels = true
			};
			if (idx == defaultIndex)
			{
				btn.BorderBrush = (System.Windows.Media.Brush)FindResource("BlueBrush");
				btn.BorderThickness = new Thickness(1);
			}

			var g = new System.Windows.Controls.Grid();
			g.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });
			g.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			g.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });

			var ib = new System.Windows.Controls.Border
			{
				Width = 30, Height = 30, CornerRadius = new CornerRadius(7),
				Margin = new Thickness(0, 0, 11, 0),
				VerticalAlignment = VerticalAlignment.Center,
				Background = dg ? iconDangerBg : iconNormalBg
			};
			ib.Child = new System.Windows.Controls.TextBlock
			{
				Text = (glyphs != null && i < glyphs.Length && glyphs[i] != 0) ? char.ConvertFromUtf32(glyphs[i]) : char.ConvertFromUtf32(0xE7F4),
				FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
				FontSize = 15, Foreground = dg ? iconDangerFg : iconNormalFg,
				HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
			};
			System.Windows.Controls.Grid.SetColumn(ib, 0);
			g.Children.Add(ib);

			var sp = new System.Windows.Controls.StackPanel { VerticalAlignment = VerticalAlignment.Center };
			sp.Children.Add(new System.Windows.Controls.TextBlock
			{
				Text = tt, FontSize = 13, Foreground = dg ? dangerTitleFg : txtb, TextWrapping = TextWrapping.Wrap
			});
			if (ds.Length > 0)
				sp.Children.Add(new System.Windows.Controls.TextBlock
				{
					Text = ds, FontSize = 11.5, Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0)
				});
			System.Windows.Controls.Grid.SetColumn(sp, 1);
			g.Children.Add(sp);

			var ch = new System.Windows.Controls.TextBlock
			{
				Text = char.ConvertFromUtf32(0xE76C), FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
				FontSize = 12, Foreground = muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0)
			};
			System.Windows.Controls.Grid.SetColumn(ch, 2);
			g.Children.Add(ch);

			btn.Content = g;
			// The row's content is a Grid of TextBlocks, from which WPF derives no name at all - so a screen
			// reader announced this menu as a column of identical "button"s, including the one that picks which
			// disk gets erased. `lab` is already the whole sentence the row displays, in the user's language.
			System.Windows.Automation.AutomationProperties.SetName(btn, lab);
			btn.Click += (_, __) => { result = idx; win.DialogResult = true; };
			list.Children.Add(btn);
		}
		sv.Content = list;
		root.Children.Add(sv);
		cancelBtn.Click += (_, __) => { win.DialogResult = false; };
		win.Content = root;
		return win.ShowDialog() == true ? result : (int?)null;
	}

	// Simple single-line text/number input dialog (themed like ShowChooserDialog). Returns null on Cancel.
	private string? ShowInputDialog(string title, string prompt, string defaultText)
	{
		var win = new Window
		{
			Title = title,
			SizeToContent = SizeToContent.WidthAndHeight,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			ResizeMode = ResizeMode.NoResize,
			ShowInTaskbar = false,
			Background = (System.Windows.Media.Brush)FindResource("PanelBrush")
		};
		var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(22) };
		panel.Children.Add(new System.Windows.Controls.TextBlock
		{
			Text = prompt, Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"),
			TextWrapping = TextWrapping.Wrap, MaxWidth = 440, Margin = new Thickness(0, 0, 0, 12), FontSize = 14
		});
		var box = new System.Windows.Controls.TextBox { Height = 32, FontSize = 13, Text = defaultText ?? "" };
		panel.Children.Add(box);
		var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
		var ok = new System.Windows.Controls.Button { Content = L("BtnOk"), IsDefault = true, Width = 96, Style = (Style)FindResource("GreenButtonStyle") };
		var cancel = new System.Windows.Controls.Button { Content = L("BtnCancel"), IsCancel = true, Width = 96, Margin = new Thickness(8, 0, 0, 0), Style = (Style)FindResource("GhostButtonStyle") };
		ok.Click += (_, __) => { win.DialogResult = true; };
		cancel.Click += (_, __) => { win.DialogResult = false; };
		row.Children.Add(ok); row.Children.Add(cancel);
		panel.Children.Add(row);
		win.Content = panel;
		box.Loaded += (_, __) => { box.Focus(); box.SelectAll(); };
		return win.ShowDialog() == true ? box.Text : null;
	}

}
