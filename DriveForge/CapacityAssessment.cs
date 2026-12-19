namespace DriveForge;

/// <summary>What the capacity test concluded about a drive. The window turns each into its own sentence.</summary>
internal enum CapacityVerdict
{
	/// <summary>The person stopped the test: nothing is concluded.</summary>
	Stopped,
	/// <summary>Data written to the drive did not read back: it holds less than it claims, or is faulty.</summary>
	Fake,
	/// <summary>Everything written read back, and what was written covered (nearly) the whole claimed size.</summary>
	Genuine,
	/// <summary>Everything written read back, but the test reached only part of the claimed size.</summary>
	GenuinePartial,
}

/// <summary>
/// The decision at the end of the capacity test, apart from the window. The test can only write what the file system hands
/// it, which is the FREE space: on a drive with files on it most of the claimed capacity is never touched. Saying "the
/// capacity is real" then retracts the caveat the confirmation had just made, and the last message is the one that is
/// remembered. This is the one tool whose whole purpose is catching a drive that lies about its size, so it must not round
/// its own coverage up.
/// </summary>
internal static class CapacityAssessment
{
	/// <summary>How much of the claimed size must have been verified to call the whole drive genuine. 90% leaves room for file-system overhead on an otherwise empty drive.</summary>
	internal const double WholeDriveShare = 0.9;

	internal static bool CoversWholeDrive(long verifiedOk, long claimedSize) =>
		claimedSize > 0 && verifiedOk >= (long)(claimedSize * WholeDriveShare);

	internal static CapacityVerdict Evaluate(bool stopped, bool fake, long verifiedOk, long claimedSize)
	{
		if (stopped) return CapacityVerdict.Stopped;
		if (fake) return CapacityVerdict.Fake;
		return CoversWholeDrive(verifiedOk, claimedSize) ? CapacityVerdict.Genuine : CapacityVerdict.GenuinePartial;
	}
}
