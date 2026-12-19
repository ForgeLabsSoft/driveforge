using System;

namespace DriveForge;

/// <summary>What a scheduled run may conclude from the last backup the program made.</summary>
internal enum BackupTrust
{
	/// <summary>No run made AND verified this very file. Nothing may be deleted on the strength of it.</summary>
	NoVerifiedImage,
	/// <summary>The image exists and verified, but is missing files that could not be read: keep every older backup.</summary>
	Incomplete,
	/// <summary>A verified, complete image: older backups beyond the keep count may go.</summary>
	Complete,
}

/// <summary>
/// The result of a backup run that made and verified an image: where it is, and whether it is complete. One value instead of
/// a path field and a flag that had to be set and cleared together: "no run succeeded" is simply no value at all, so a path
/// left over from an earlier run cannot be read as this run's result.
/// </summary>
internal sealed record BackupOutcome(string Path, bool Degraded)
{
	/// <summary>
	/// What the unattended run may trust. File.Exists is not proof: only a run that made AND verified the very file it was
	/// asked to make says so, and a run for another file, or none, says nothing.
	/// </summary>
	internal static BackupTrust Judge(BackupOutcome? outcome, string expectedPath, bool fileExists)
	{
		if (outcome == null || !fileExists || !string.Equals(outcome.Path, expectedPath, StringComparison.OrdinalIgnoreCase))
			return BackupTrust.NoVerifiedImage;
		return outcome.Degraded ? BackupTrust.Incomplete : BackupTrust.Complete;
	}
}
