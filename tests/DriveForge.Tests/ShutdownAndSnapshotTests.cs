using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Interop;
using Xunit;

namespace DriveForge.Tests;

/// <summary>Both cover what cannot be staged here: Windows shutting down, and a run cut off by a power cut.</summary>
[Collection("Wpf window")]
public sealed class ShutdownAndSnapshotTests
{
	private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool ShutdownBlockReasonQuery(IntPtr window, StringBuilder? buffer, ref uint size);

	private static bool HasReason(IntPtr window) { uint size = 0; return ShutdownBlockReasonQuery(window, null, ref size) && size > 0; }

	[Fact]
	public void ARunningOperationRefusesTheShutdownAndAFinishedOneLetsItGo()
	{
		ExceptionDispatchInfo? failure = null;
		var thread = new Thread(() =>
		{
			try
			{
				var window = new MainWindow();
				IntPtr handle = new WindowInteropHelper(window).EnsureHandle();
				MethodInfo busy = typeof(MainWindow).GetMethod("SetBusy", All)!;
				MethodInfo proc = typeof(MainWindow).GetMethod("DeviceChangeWndProc", All)!;
				bool Refused()
				{
					var args = new object[] { handle, 0x0011, IntPtr.Zero, IntPtr.Zero, false };
					proc.Invoke(window, args);
					return (bool)args[4];
				}

				Assert.False(Refused());
				busy.Invoke(window, new object?[] { true, "writing" });
				Assert.True(Refused());
				Assert.True(HasReason(handle));
				busy.Invoke(window, new object?[] { false, null });
				Assert.False(Refused());
				Assert.False(HasReason(handle));
			}
			catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
		});
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		thread.Join();
		failure?.Throw();
	}

	[Fact]
	public void OnlySnapshotsWhoseRunIsGoneAreCalledStranded()
	{
		string folder = Path.Combine(Path.GetTempPath(), "df-snap-" + Guid.NewGuid().ToString("N"));
		string mine = "{" + Guid.NewGuid() + "}", reused = "{" + Guid.NewGuid() + "}", dead = "{" + Guid.NewGuid() + "}";
		try
		{
			Directory.CreateDirectory(folder);
			File.WriteAllText(Path.Combine(folder, Guid.Parse(mine).ToString("N") + ".snapshot"), "1|100|" + mine);
			File.WriteAllText(Path.Combine(folder, Guid.Parse(reused).ToString("N") + ".snapshot"), "2|100|" + reused);
			File.WriteAllText(Path.Combine(folder, Guid.Parse(dead).ToString("N") + ".snapshot"), "3|100|" + dead);
			File.WriteAllText(Path.Combine(folder, "d.snapshot"), "3|100|'; Remove-Item C:\\ -Recurse; '");
			File.WriteAllText(Path.Combine(folder, "e.snapshot"), "garbage");
			File.WriteAllText(Path.Combine(folder, "f.snapshot"), "4|100|{" + Guid.NewGuid() + "}");   // its owner cannot be asked: stays
			Func<int, long?> started = pid => pid == 1 ? 100 : pid == 2 ? 999 : pid == 4 ? -1 : null;   // -1: Windows would not say
			var found = (List<string>)Mw.Method("StrandedSnapshots").Invoke(null, new object[] { folder, started })!;
			found.Sort(StringComparer.Ordinal);
			var expected = new List<string> { reused, dead };
			expected.Sort(StringComparer.Ordinal);
			Assert.Equal(expected, found);

			Mw.Method("NoteSnapshot").Invoke(null, new object[] { folder, mine });
			Mw.Method("ForgetSnapshot").Invoke(null, new object[] { folder, mine });
			Assert.Equal(5, Directory.GetFiles(folder).Length);   // the note for "mine" is now the very file NoteSnapshot writes, so forgetting it removes that one too
		}
		finally { Directory.Delete(folder, recursive: true); }
	}
}
