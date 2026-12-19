using System.IO;

namespace DriveForge;

/// <summary>
/// Reads a small state file (a journal, a marker, a settings or history file) without trusting its size. These files are written by this
/// program and are a few hundred bytes to a few kilobytes; one that has grown to hundreds of megabytes is damaged or planted, and
/// reading it whole into a string at startup would stall or exhaust the machine before any of its content was looked at.
/// </summary>
internal static class BoundedText
{
	/// <summary>The text of the file; throws <see cref="InvalidDataException"/> when it is longer than <paramref name="maxBytes"/>.</summary>
	internal static string Read(string path, long maxBytes, System.Text.Encoding? encoding = null)
	{
		long length = new FileInfo(path).Length;
		if (length > maxBytes) throw new InvalidDataException(path);   // the path only: no sentence, because the callers keep this to themselves
		return encoding == null ? File.ReadAllText(path) : File.ReadAllText(path, encoding);
	}
}
