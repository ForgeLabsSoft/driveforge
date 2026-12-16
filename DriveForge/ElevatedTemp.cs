using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DriveForge;

// Where the files an elevated tool reads as instructions are written: diskpart and PowerShell scripts, the scheduled
// task XML, capture configurations and exported drivers. In %TEMP% any other program of the same user can rewrite one
// between the write and the run, and so have it executed as administrator.
internal static class ElevatedTemp
{
	internal const string FolderPrefix = "DriveForge-";

	// The name is random so that nobody can create the folder first and keep rights on it.
	private static readonly string ProtectedPath = System.IO.Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", FolderPrefix + Guid.NewGuid().ToString("N"));

	static ElevatedTemp() => AppDomain.CurrentDomain.ProcessExit += (_, __) =>
	{
		try { Directory.Delete(ProtectedPath, recursive: false); } catch { }   // only when nothing is left in it
	};

	// Not elevated (the test run; the app itself always is) means nothing is run with more rights than the caller has,
	// and a folder closed to everyone but administrators could not be written.
	public static string Path
	{
		get
		{
			if (!Environment.IsPrivilegedProcess) return System.IO.Path.GetTempPath();
			var folder = new DirectoryInfo(ProtectedPath);
			if (folder.Exists) return ProtectedPath;
			var security = new DirectorySecurity();
			security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
			foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
				security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
					InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
			folder.Create(security);
			return ProtectedPath;
		}
	}
}
