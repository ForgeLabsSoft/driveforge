using System;
using System.Reflection;
using System.Threading;
using Xunit;

namespace DriveForge.Tests;

/// <summary>The lines are what wimlib 1.14 prints when its output is piped, measured 2026-12-16.</summary>
[Collection("Wpf window")]
public class BackupProgressTests
{
	private const BindingFlags All = BindingFlags.NonPublic | BindingFlags.Instance;

	[Fact]
	public void CaptureLinesDriveTheByteCountersAndTheClosingStepDoesNotMoveTheBar()
	{
		Exception? failure = null;
		var thread = new Thread(() =>
		{
			try
			{
				var window = new MainWindow();
				object Get(string field) => typeof(MainWindow).GetField(field, All)!.GetValue(window)!;
				object Prop(string name) => typeof(MainWindow).GetProperty(name, All)!.GetValue(window)!;
				void Feed(string line) => typeof(MainWindow).GetMethod("TrackProgressFromOutput", All)!.Invoke(window, new object[] { line });
				var bar = (System.Windows.Controls.ProgressBar)Get("ProgressBar");

				// Restore and clone: what wimlib apply prints, also with line progress switched off.
				typeof(MainWindow).GetField("_suppressLineProgress", All)!.SetValue(window, true);
				Feed("Extracting file data: 20 GiB of 80 GiB (25%) done");
				Assert.Equal(20.0, (double)Prop("progressDoneGiB"), 3);
				Assert.Equal(80.0, (double)Get("progressTotalGiB"), 3);
				Assert.True((bool)Get("_realByteProgress"));
				typeof(MainWindow).GetField("_suppressLineProgress", All)!.SetValue(window, false);
				typeof(MainWindow).GetField("_progressBand", All)!.SetValue(window, null);
				bar.Value = 0;

				Feed("Archiving file data: 30 GiB of 60 GiB (50%) done");
				Assert.Equal(30.0, (double)Prop("progressDoneGiB"), 3);
				Assert.Equal(61.0, bar.Value, 3);
				Feed("Calculating integrity table for WIM: 10 MiB of 100 MiB (10%) done");
				Assert.Equal(61.0, bar.Value, 3);
			}
			catch (Exception ex) { failure = ex; }
		});
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		thread.Join();
		Assert.True(failure == null, failure?.ToString());
	}
}
