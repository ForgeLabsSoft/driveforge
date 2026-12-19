using System;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using Xunit;

namespace DriveForge.Tests;

/// <summary>Measured on a real scheduled backup: closing the window that appeared ended it at 16%.</summary>
[Collection("Wpf window")]
public sealed class HeadlessWindowTests
{
	[Fact]
	public void ClosingTheWindowOfAnUnattendedRunDoesNothingUntilTheRunIsDone()
	{
		ExceptionDispatchInfo? failure = null;
		var thread = new Thread(() =>
		{
			try
			{
				const BindingFlags all = BindingFlags.NonPublic | BindingFlags.Instance;
				var window = new MainWindow();
				typeof(MainWindow).GetField("headlessRun", all)!.SetValue(window, true);
				MethodInfo closing = typeof(MainWindow).GetMethod("Window_Closing", all)!;
				var early = new CancelEventArgs();
				closing.Invoke(window, new object?[] { null, early });
				Assert.True(early.Cancel);
				typeof(MainWindow).GetField("_headlessFinished", all)!.SetValue(window, true);
				var done = new CancelEventArgs();
				closing.Invoke(window, new object?[] { null, done });
				Assert.False(done.Cancel);
			}
			catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
		});
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		thread.Join();
		failure?.Throw();
	}
}
