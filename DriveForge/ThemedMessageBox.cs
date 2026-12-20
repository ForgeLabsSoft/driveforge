using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace DriveForge;

/// <summary>
/// The app's own message window. Every <c>MessageBox.Show(...)</c> in this namespace resolves to this class instead of
/// the white Windows one (a type in the enclosing namespace wins over one imported with <c>using System.Windows</c>), so
/// the 279 existing calls keep their text, buttons, icon and default button - only the look changes: the app's dark
/// theme, with an accent colour for the kind of message (blue = information or question, amber = warning, red = error).
///
/// Falls back to the native window when there is no app window to take the theme from (start-up, a crash before the
/// main window exists, unit tests), so a message is never lost.
/// </summary>
internal static class MessageBox
{
	public static MessageBoxResult Show(string text) =>
		Show(null, text, "", MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);
	public static MessageBoxResult Show(string text, string caption) =>
		Show(null, text, caption, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);
	public static MessageBoxResult Show(string text, string caption, MessageBoxButton button) =>
		Show(null, text, caption, button, MessageBoxImage.None, MessageBoxResult.None);
	public static MessageBoxResult Show(string text, string caption, MessageBoxButton button, MessageBoxImage icon) =>
		Show(null, text, caption, button, icon, MessageBoxResult.None);
	public static MessageBoxResult Show(string text, string caption, MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult) =>
		Show(null, text, caption, button, icon, defaultResult);
	public static MessageBoxResult Show(Window? owner, string text) =>
		Show(owner, text, "", MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);
	public static MessageBoxResult Show(Window? owner, string text, string caption) =>
		Show(owner, text, caption, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);
	public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton button) =>
		Show(owner, text, caption, button, MessageBoxImage.None, MessageBoxResult.None);
	public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon) =>
		Show(owner, text, caption, button, icon, MessageBoxResult.None);

	public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult)
	{
		var app = Application.Current;
		if (app == null) return NativeShow(owner, text, caption, button, icon, defaultResult);
		// A message may be raised from a worker thread; the window must be built on the UI thread. This comes FIRST:
		// Application.MainWindow belongs to the UI thread and throws when read from any other.
		if (!app.Dispatcher.CheckAccess())
			return app.Dispatcher.Invoke(() => Show(owner, text, caption, button, icon, defaultResult));
		if (app.MainWindow == null || !app.MainWindow.IsLoaded)
			return NativeShow(owner, text, caption, button, icon, defaultResult);
		try { return ShowThemed(app, owner, text, caption, button, icon, defaultResult); }
		catch (Exception) { return NativeShow(owner, text, caption, button, icon, defaultResult); }
	}

	private static MessageBoxResult NativeShow(Window? owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult) =>
		owner != null
			? System.Windows.MessageBox.Show(owner, text, caption, button, icon, defaultResult)
			: System.Windows.MessageBox.Show(text, caption, button, icon, defaultResult);

	/// <summary>Accent colour key and icon glyph for a message kind.</summary>
	internal static (string Accent, string Glyph) KindOf(MessageBoxImage icon) => icon switch
	{
		MessageBoxImage.Error => ("RedBrush", "\uEA39"),            // also Hand and Stop
		MessageBoxImage.Warning => ("OrangeBrush", "\uE7BA"),       // also Exclamation
		MessageBoxImage.Question => ("BlueBrush", "\uE897"),
		MessageBoxImage.Information => ("BlueBrush", "\uE946"),     // also Asterisk
		_ => ("BlueBrush", "\uE946"),
	};

	/// <summary>The buttons for a native button set, in display order, with the result each returns.</summary>
	internal static List<(MessageBoxResult Result, string Key)> ButtonsOf(MessageBoxButton button) => button switch
	{
		MessageBoxButton.OKCancel => new() { (MessageBoxResult.OK, "BtnOk"), (MessageBoxResult.Cancel, "BtnCancel") },
		MessageBoxButton.YesNo => new() { (MessageBoxResult.Yes, "BtnYes"), (MessageBoxResult.No, "BtnNo") },
		MessageBoxButton.YesNoCancel => new() { (MessageBoxResult.Yes, "BtnYes"), (MessageBoxResult.No, "BtnNo"), (MessageBoxResult.Cancel, "BtnCancel") },
		_ => new() { (MessageBoxResult.OK, "BtnOk") },
	};

	/// <summary>What Esc and the close box return: the "no / cancel" answer, never the destructive one.</summary>
	internal static MessageBoxResult EscapeResultOf(MessageBoxButton button) => button switch
	{
		MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
		MessageBoxButton.YesNo => MessageBoxResult.No,
		MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
		_ => MessageBoxResult.OK,
	};

	/// <summary>The default button: the one asked for if it is on the window, otherwise the first (as Windows does).</summary>
	internal static MessageBoxResult DefaultOf(MessageBoxButton button, MessageBoxResult requested)
	{
		var list = ButtonsOf(button);
		return list.Any(b => b.Result == requested) ? requested : list[0].Result;
	}

	private static MessageBoxResult ShowThemed(Application app, Window? owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon, MessageBoxResult defaultResult)
	{
		var main = app.MainWindow!;
		Brush Res(string key, Brush fallback) => main.TryFindResource(key) as Brush ?? fallback;
		Brush panel = Res("PanelBrush", new SolidColorBrush(Color.FromRgb(0x11, 0x18, 0x27)));
		Brush box = Res("BoxBrush", new SolidColorBrush(Color.FromRgb(0x0B, 0x12, 0x20)));
		Brush textBrush = Res("TextBrush", Brushes.White);
		var (accentKey, glyph) = KindOf(icon);
		Brush accent = Res(accentKey, Brushes.RoyalBlue);

		// Take the owner only if it can actually own a dialog now.
		Window? win0 = owner ?? app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? main;
		if (win0 != null && (!win0.IsVisible || win0.WindowState == WindowState.Minimized)) win0 = null;

		var win = new Window
		{
			Title = string.IsNullOrWhiteSpace(caption) ? "DriveForge" : caption,
			SizeToContent = SizeToContent.WidthAndHeight,
			MaxWidth = 640,
			MaxHeight = 760,
			ResizeMode = ResizeMode.NoResize,
			ShowInTaskbar = win0 == null,
			Background = panel,
			Owner = win0,
			WindowStartupLocation = win0 != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
		};

		var root = new Grid();
		root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

		// message area: accent bar on the left, icon, then the text (scrolls if it is long)
		var body = new Grid { Margin = new Thickness(0) };
		body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
		body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		var bar = new Border { Background = accent };
		Grid.SetColumn(bar, 0);
		var glyphBlock = new TextBlock
		{
			Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 30, Foreground = accent,
			VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(20, 22, 0, 0),
		};
		Grid.SetColumn(glyphBlock, 1);
		var message = new TextBlock { Text = text, Foreground = textBrush, FontSize = 14, TextWrapping = TextWrapping.Wrap, MaxWidth = 500 };
		var scroll = new ScrollViewer
		{
			Content = message, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(16, 22, 24, 20), MaxHeight = 620,
		};
		Grid.SetColumn(scroll, 2);
		body.Children.Add(bar); body.Children.Add(glyphBlock); body.Children.Add(scroll);
		Grid.SetRow(body, 0);

		// button row on a darker strip
		var strip = new Border { Background = box, Padding = new Thickness(18, 12, 18, 12) };
		var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
		strip.Child = row;
		Grid.SetRow(strip, 1);

		var result = EscapeResultOf(button);
		var defaultOne = DefaultOf(button, defaultResult);
		var esc = EscapeResultOf(button);
		Style? ghost = main.TryFindResource("GhostButtonStyle") as Style;
		Button? defaultButton = null;
		foreach (var (res, key) in ButtonsOf(button))
		{
			var b = new Button
			{
				Content = MainWindow.LocalizedText(key), MinWidth = 96, Margin = new Thickness(row.Children.Count == 0 ? 0 : 8, 0, 0, 0),
				Padding = new Thickness(14, 6, 14, 6),
			};
			if (ghost != null) b.Style = ghost;
			var captured = res;
			b.Click += (_, __) => { result = captured; win.Close(); };
			if (res == defaultOne) { b.IsDefault = true; b.BorderBrush = accent; b.BorderThickness = new Thickness(2); defaultButton = b; }
			if (res == esc) b.IsCancel = true;
			row.Children.Add(b);
		}

		root.Children.Add(body); root.Children.Add(strip);
		win.Content = root;
		win.Loaded += (_, __) => defaultButton?.Focus();
		win.ShowDialog();
		return result;
	}
}

public partial class MainWindow
{
	/// <summary>The localized text for a key, for the message window (which lives outside this class).</summary>
	internal static string LocalizedText(string key) => L(key);
}
