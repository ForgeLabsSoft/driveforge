using System;
using System.Linq;
using System.Reflection;
using System.Windows;
using Xunit;

namespace DriveForge.Tests;

public class ThemedMessageBoxTests
{
	private static Type Box => typeof(MainWindow).Assembly.GetType("DriveForge.MessageBox")!;
	private static object? Call(string name, params object[] args) =>
		Box.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!.Invoke(null, args);

	[Fact]
	public void TheAppOwnsItsMessageWindowAndKeepsTheSameCallShape()
	{
		Assert.NotNull(Box);
		// Every existing call in the DriveForge namespace resolves to this class, not the white Windows one.
		var shows = Box.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name == "Show").ToList();
		Assert.Contains(shows, m => m.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(string), typeof(string), typeof(MessageBoxButton), typeof(MessageBoxImage) }));
		Assert.Contains(shows, m => m.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(string), typeof(string), typeof(MessageBoxButton), typeof(MessageBoxImage), typeof(MessageBoxResult) }));
		Assert.Contains(shows, m => m.GetParameters().Length == 4 && m.GetParameters()[0].ParameterType == typeof(Window));
	}

	[Fact]
	public void ColourFollowsTheKindOfMessage()
	{
		string Accent(MessageBoxImage i) => ((ValueTuple<string, string>)Call("KindOf", i)!).Item1;
		Assert.Equal("RedBrush", Accent(MessageBoxImage.Error));
		Assert.Equal("RedBrush", Accent(MessageBoxImage.Hand));      // same value as Stop
		Assert.Equal("OrangeBrush", Accent(MessageBoxImage.Warning));
		Assert.Equal("OrangeBrush", Accent(MessageBoxImage.Exclamation));
		Assert.Equal("BlueBrush", Accent(MessageBoxImage.Information));
		Assert.Equal("BlueBrush", Accent(MessageBoxImage.Question));
		Assert.Equal("BlueBrush", Accent(MessageBoxImage.None));
	}

	[Fact]
	public void EscapeNeverPicksTheDestructiveAnswerAndTheDefaultFollowsTheCaller()
	{
		Assert.Equal(MessageBoxResult.OK, Call("EscapeResultOf", MessageBoxButton.OK));
		Assert.Equal(MessageBoxResult.Cancel, Call("EscapeResultOf", MessageBoxButton.OKCancel));
		Assert.Equal(MessageBoxResult.No, Call("EscapeResultOf", MessageBoxButton.YesNo));
		Assert.Equal(MessageBoxResult.Cancel, Call("EscapeResultOf", MessageBoxButton.YesNoCancel));

		// an explicit safe default is honoured; none, or one that is not on the window, falls back to the first button
		Assert.Equal(MessageBoxResult.Cancel, Call("DefaultOf", MessageBoxButton.OKCancel, MessageBoxResult.Cancel));
		Assert.Equal(MessageBoxResult.No, Call("DefaultOf", MessageBoxButton.YesNo, MessageBoxResult.No));
		Assert.Equal(MessageBoxResult.OK, Call("DefaultOf", MessageBoxButton.OKCancel, MessageBoxResult.None));
		Assert.Equal(MessageBoxResult.Yes, Call("DefaultOf", MessageBoxButton.YesNo, MessageBoxResult.Cancel));
	}

	[Fact]
	public void ButtonSetsMatchWindowsAndEveryLabelIsTranslated()
	{
		var sets = new[] { MessageBoxButton.OK, MessageBoxButton.OKCancel, MessageBoxButton.YesNo, MessageBoxButton.YesNoCancel };
		var expected = new[] { 1, 2, 2, 3 };
		for (int i = 0; i < sets.Length; i++)
		{
			var list = (System.Collections.IEnumerable)Call("ButtonsOf", sets[i])!;
			Assert.Equal(expected[i], list.Cast<object>().Count());
		}
		foreach (var f in System.IO.Directory.GetFiles(System.IO.Path.Combine(Mw.RepoRoot, "DriveForge", "Strings"), "UiStrings.*.cs"))
		{
			string s = System.IO.File.ReadAllText(f);
			Assert.True(s.Contains("[\"BtnYes\"]") && s.Contains("[\"BtnNo\"]"), f);
		}
	}
}
