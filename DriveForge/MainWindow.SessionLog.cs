using System;
using System.IO;
using System.Linq;
using System.Text;

namespace DriveForge;

public partial class MainWindow
{
	// The log window dies with the process, and the copy on the Desktop is written only when a failure is caught.
	// A power cut, a hang or a forced close left nothing to look at, so every line also goes straight to a file.
	// Off unless the program itself turns it on: a test that builds a window must not write into the user's profile.
	internal static bool SessionLogEnabled;

	private const int SessionLogsKept = 20;
	private StreamWriter? _sessionLog;
	private bool _sessionLogFailed;

	private static string SessionLogFolder => Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveForge", "logs");

	/// <summary>
	/// How a swallowed failure is handled, in three kinds (see ARCHITECTURE.md): an EXPECTED absence or a cancel returns quietly;
	/// an UNEXPECTED failure of an optional feature is recorded here and the program carries on; the failure of an operation
	/// the person asked for is shown (ShowError) and logged. A missing scheduled task is the first kind and must not be logged
	/// at every start. Give a stable <paramref name="operation"/> name and the KIND of problem, never the command line, a
	/// path or a serial. Never throws.
	/// </summary>
	private void LogOptionalFailure(string operation, string problem)
	{
		try { Log(operation + ": " + problem); } catch { /* a log must not be what fails the feature */ }
	}

	/// <summary>Takes the line already redacted by Log. Never throws: a log must not be what fails an operation.</summary>
	private void WriteSessionLog(string line)
	{
		if (!SessionLogEnabled || _sessionLogFailed) return;
		try
		{
			_sessionLog ??= OpenSessionLog(SessionLogFolder);
			_sessionLog.WriteLine(line);
		}
		catch { _sessionLogFailed = true; }
	}

	private static StreamWriter OpenSessionLog(string folder)
	{
		Directory.CreateDirectory(folder);
		// The names sort by date, so everything before the newest ones is the oldest.
		foreach (string old in Directory.GetFiles(folder, "session-*.log").OrderByDescending(f => f, StringComparer.Ordinal).Skip(SessionLogsKept - 1))
			TryDeleteFile(old);
		string path = Path.Combine(folder, $"session-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log");
		// WriteThrough: the line has to be on the disk when the power goes, not in the system's cache.
		var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
		return new StreamWriter(stream, Encoding.UTF8) { AutoFlush = true };
	}
}
