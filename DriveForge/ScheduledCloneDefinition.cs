using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DriveForge;

/// <summary>
/// Which drive a scheduled clone was set up for, as it is written into the Task Scheduler command line and read back
/// from it. The size and the serial are what tell two drives of the same model apart; they travel with the name.
/// </summary>
internal sealed record ScheduledCloneRequest(string DiskName, string Serial, long Size, bool InternalMode);

/// <summary>
/// The data contract of the scheduled clone: the task's name, the command line the task runs, the task XML, and the
/// reading of both back. It exists apart from the window so the format is written down once and can be tested against
/// fixed text. Nothing here shows a dialog, starts a process, or decides which connected disk the request means:
/// that stays in MainWindow.Scheduled.cs (ResolveScheduledTarget and the identity re-check before anything is erased).
/// </summary>
internal static class ScheduledCloneDefinition
{
	/// <summary>The Task Scheduler name. The manual-run offer queries it by this name, so create and query must agree.</summary>
	internal const string TaskName = "DriveForge Auto Clone";

	/// <summary>The switch that tells a started DriveForge it was launched by this task.</summary>
	internal const string AutoCloneSwitch = "--auto-clone";

	/// <summary>
	/// The arguments the task passes to DriveForge. Double quotes are stripped from the name so they cannot break the
	/// quoted command line or the --auto-clone re-parse.
	/// </summary>
	internal static string FormatArguments(ScheduledCloneRequest r)
	{
		string safeName = (r.DiskName ?? "").Replace("\"", "");
		string safeSerial = (r.Serial ?? "").Replace("\"", "");   // a quote would end the argument early and leave a shorter serial than the drive has
		return $"{AutoCloneSwitch} --diskname=\"{safeName}\" --disksize={r.Size} --diskserial=\"{safeSerial}\" --mode={(r.InternalMode ? "internal" : "portable")}";
	}

	/// <summary>
	/// The task definition: 02:00 daily or every Sunday, highest privileges, only while that user is logged on. The
	/// settings left out keep Task Scheduler's defaults, which are what the former /SC command line produced. Shared by
	/// the scheduled backup, which differs only in the arguments it passes.
	/// </summary>
	internal static string BuildTaskXml(string exe, string arguments, bool daily, string userId, DateTime startDate)
	{
		XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
		XElement E(string name, params object[] content) => new(ns + name, content);
		var schedule = daily
			? E("ScheduleByDay", E("DaysInterval", 1))
			: E("ScheduleByWeek", E("DaysOfWeek", E("Sunday")), E("WeeksInterval", 1));
		return E("Task", new XAttribute("version", "1.2"),
			E("Triggers", E("CalendarTrigger",
				E("StartBoundary", startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T02:00:00"),
				schedule)),
			E("Principals", E("Principal", new XAttribute("id", "Author"),
				E("UserId", userId), E("LogonType", "InteractiveToken"), E("RunLevel", "HighestAvailable"))),
			E("Actions", new XAttribute("Context", "Author"),
				E("Exec", E("Command", exe), E("Arguments", arguments)))).ToString();
	}

	/// <summary>
	/// The request a task's XML describes, or null when it describes none: the text is not XML, has no command, is not
	/// an --auto-clone command, or names no drive. Reads the XML that `schtasks /Query /XML` prints, whose element names
	/// are fixed whatever the Windows language is (the /V labels are translated, which once silently disabled the
	/// startup offer on every non-English install).
	/// </summary>
	internal static ScheduledCloneRequest? ReadFromTaskXml(string xmlText) => Read(xmlText, out _);

	/// <summary>
	/// Like <see cref="ReadFromTaskXml"/>, and says why when it finds nothing, for the session log. The reason never contains
	/// the task's own text (it holds a drive's name and serial): only what kind of problem it was. Null when the text is
	/// blank, which is an absent task and not a problem.
	/// </summary>
	internal static ScheduledCloneRequest? Read(string xmlText, out string? problem)
	{
		problem = null;
		if (string.IsNullOrWhiteSpace(xmlText)) return null;
		string cmd;
		try
		{
			var xml = XDocument.Parse(xmlText.TrimStart('\uFEFF', '\r', '\n', ' ', '\t'));
			XNamespace ns = xml.Root?.GetDefaultNamespace() ?? XNamespace.None;
			var exec = xml.Descendants(ns + "Exec").FirstOrDefault();
			cmd = ((exec?.Element(ns + "Command")?.Value ?? "") + " " + (exec?.Element(ns + "Arguments")?.Value ?? "")).Trim();
		}
		catch (Exception) { problem = "the scheduled task's definition could not be read as XML"; return null; }
		var request = ReadFromCommand(cmd);
		if (request == null) problem = "the scheduled task is not a DriveForge clone that names a drive";
		return request;
	}

	/// <summary>The request a command line describes, or null (see <see cref="ReadFromTaskXml"/>).</summary>
	internal static ScheduledCloneRequest? ReadFromCommand(string cmd)
	{
		if (string.IsNullOrWhiteSpace(cmd)) return null;
		if (cmd.IndexOf(AutoCloneSwitch, StringComparison.OrdinalIgnoreCase) < 0) return null;
		string name = Regex.Match(cmd, "--diskname=\"([^\"]*)\"").Groups[1].Value;
		if (string.IsNullOrWhiteSpace(name)) name = Regex.Match(cmd, @"--diskname=(\S+)").Groups[1].Value.Trim('"');
		if (string.IsNullOrWhiteSpace(name)) return null;
		bool internalMode = Regex.Match(cmd, @"--mode=(\w+)").Groups[1].Value.Equals("internal", StringComparison.OrdinalIgnoreCase);
		string serial = Regex.Match(cmd, "--diskserial=\"([^\"]*)\"").Groups[1].Value;
		if (string.IsNullOrWhiteSpace(serial)) serial = Regex.Match(cmd, @"--diskserial=(\S+)").Groups[1].Value.Trim('"');
		string rawSize = Regex.Match(cmd, @"--disksize=(\S*)").Groups[1].Value.Trim('"');
		long size = 0;   // no size at all: an old schedule
		if (rawSize.Length > 0 && !(long.TryParse(rawSize, out size) && size > 0)) size = -1;   // one that is there but unreadable matches no disk
		return new ScheduledCloneRequest(name, serial, size, internalMode);
	}
}
