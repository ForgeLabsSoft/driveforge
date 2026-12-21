using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace DriveForge;

// Windows Setup USB, phase 2 - moving bytes: copying files onto the stick while hashing them, and reading them back.
// Both loops run on a worker thread, look at the Stop flag every chunk and report progress through the app's own
// progress widgets. They know nothing about disks, letters or boot code: the caller hands them a destination root
// (the stick's volume GUID path) and the list of files.
public partial class MainWindow
{
	private const int SetupChunkBytes = 1024 * 1024;

	/// <summary>Where a file's bytes come from and what it is called on the stick.</summary>
	private sealed record SetupCopyItem(string Relative, string SourcePath, long Bytes);

	/// <summary>Copies the items under <paramref name="destRoot"/>, returning the SHA-256 of each file as it was read from the source.</summary>
	private async Task<Dictionary<string, string>> CopySetupFilesAsync(IReadOnlyList<SetupCopyItem> items, string destRoot, double barFrom, double barTo)
	{
		long total = items.Sum(i => i.Bytes), done = 0;
		var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		var clock = System.Diagnostics.Stopwatch.StartNew();
		void Report(long soFar) => ReportSetupBytes(soFar, total, barFrom, barTo);
		await Task.Run(() =>
		{
			byte[] buffer = new byte[SetupChunkBytes];
			foreach (SetupCopyItem item in items)
			{
				if (stopRequested) throw new StoppedException(L("SetupStopped"));
				string dest = SetupDestPath(destRoot, item.Relative);
				Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
				using var hasher = SHA256.Create();
				using (var src = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, SetupChunkBytes, FileOptions.SequentialScan))
				using (var dst = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None, SetupChunkBytes, FileOptions.None))
				{
					int read;
					while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
					{
						if (stopRequested) throw new StoppedException(L("SetupStopped"));
						hasher.TransformBlock(buffer, 0, read, null, 0);
						dst.Write(buffer, 0, read);
						done += read;
						if (clock.ElapsedMilliseconds >= 250) { clock.Restart(); Report(done); }
					}
					hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
					dst.Flush(flushToDisk: true);
					if (dst.Length != item.Bytes) throw new UserFacingException(string.Format(L("SetupErrVerify"), item.Relative));
				}
				hashes[item.Relative] = Convert.ToHexString(hasher.Hash!);
				CopySetupAttributes(item.SourcePath, dest);
			}
		});
		Report(total);
		return hashes;
	}

	/// <summary>Reads every item back from the stick and compares its SHA-256 with the one taken while copying.</summary>
	private async Task VerifySetupFilesAsync(IReadOnlyList<SetupCopyItem> items, string destRoot, IReadOnlyDictionary<string, string> hashes, double barFrom, double barTo)
	{
		long total = items.Sum(i => i.Bytes), done = 0;
		var clock = System.Diagnostics.Stopwatch.StartNew();
		await Task.Run(() =>
		{
			byte[] buffer = new byte[SetupChunkBytes];
			foreach (SetupCopyItem item in items)
			{
				if (stopRequested) throw new StoppedException(L("SetupStopped"));
				string dest = SetupDestPath(destRoot, item.Relative);
				if (!File.Exists(dest) || new FileInfo(dest).Length != item.Bytes) throw new UserFacingException(string.Format(L("SetupErrVerify"), item.Relative));
				using var hasher = SHA256.Create();
				using (var dst = new FileStream(dest, FileMode.Open, FileAccess.Read, FileShare.Read, SetupChunkBytes, FileOptions.SequentialScan))
				{
					int read;
					while ((read = dst.Read(buffer, 0, buffer.Length)) > 0)
					{
						if (stopRequested) throw new StoppedException(L("SetupStopped"));
						hasher.TransformBlock(buffer, 0, read, null, 0);
						done += read;
						if (clock.ElapsedMilliseconds >= 250) { clock.Restart(); ReportSetupBytes(done, total, barFrom, barTo); }
					}
					hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
				}
				if (!hashes.TryGetValue(item.Relative, out string? expected) || !string.Equals(expected, Convert.ToHexString(hasher.Hash!), StringComparison.OrdinalIgnoreCase))
					throw new UserFacingException(string.Format(L("SetupErrVerify"), item.Relative));
			}
		});
		ReportSetupBytes(total, total, barFrom, barTo);
	}

	/// <summary>Path of a file on the stick. The root is the volume GUID path, so the letter is never part of a write.</summary>
	private static string SetupDestPath(string destRoot, string relative) =>
		Path.Combine(destRoot, WindowsSetupUsbPlanner.Normalize(relative));

	/// <summary>Carries over the attributes FAT32 can hold (read-only, hidden, system, archive). Timestamps are set by the copy's own close and are not compared: FAT keeps two-second precision.</summary>
	private static void CopySetupAttributes(string source, string dest)
	{
		try
		{
			File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(source));
			FileAttributes keep = File.GetAttributes(source) & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive);
			File.SetAttributes(dest, keep == 0 ? FileAttributes.Normal : keep);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* attributes are cosmetic: the bytes are what is checked */ }
	}

	/// <summary>Moves the progress bar and the speed/ETA line from a worker thread.</summary>
	private void ReportSetupBytes(long done, long total, double barFrom, double barTo)
	{
		// On the UI thread (the final report of a phase) it runs now: queued, it would land after the next stage had set its own band.
		void Apply()
		{
			if (!_realByteProgress) { _realByteProgress = true; _speedWindow.Clear(); progressSpeedMb = 0.0; }
			progressTotalGiB = Math.Max(total, 1L) / 1073741824.0;
			progressDoneGiB = done / 1073741824.0;
			_progressBand = (barFrom, barTo);   // without it UpdateProgressStats maps the bytes onto its default 40-82 band and the bar jumps to 82
			ProgressBar.Value = barFrom + (barTo - barFrom) * (total <= 0 ? 1.0 : Math.Min(1.0, (double)done / total));
			UpdateProgressStats();
		}
		if (Dispatcher.CheckAccess()) Apply(); else Dispatcher.InvokeAsync(Apply);
	}
}
