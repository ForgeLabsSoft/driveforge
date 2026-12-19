using Xunit;

namespace DriveForge.Tests;

/// <summary>What the unattended backup may trust, and so whether it may delete older backups. A mistake here deletes the only good copy.</summary>
public sealed class BackupOutcomeTests
{
	private const string Path = @"D:\Backups\DriveForge-auto-PC-20261220-020000.wim";

	[Fact]
	public void AVerifiedCompleteImageOfThisFileIsTrusted() =>
		Assert.Equal(BackupTrust.Complete, BackupOutcome.Judge(new BackupOutcome(Path, false), Path, fileExists: true));

	[Fact]
	public void AnImageMissingUnreadableFilesIsKeptButNeverTrustedToReplaceOlderOnes() =>
		Assert.Equal(BackupTrust.Incomplete, BackupOutcome.Judge(new BackupOutcome(Path, true), Path, true));

	[Fact]
	public void NoResultAtAllMeansNoVerifiedImage() =>
		Assert.Equal(BackupTrust.NoVerifiedImage, BackupOutcome.Judge(null, Path, true));

	[Fact]
	public void AResultForAnotherFileIsNotThisRunsResult() =>
		// the previous run's path must never vouch for the file this run was asked to make
		Assert.Equal(BackupTrust.NoVerifiedImage,
			BackupOutcome.Judge(new BackupOutcome(@"D:\Backups\DriveForge-auto-PC-20261219-020000.wim", false), Path, true));

	[Fact]
	public void AVerifiedFileThatIsGoneIsNotTrusted() =>
		Assert.Equal(BackupTrust.NoVerifiedImage, BackupOutcome.Judge(new BackupOutcome(Path, false), Path, fileExists: false));

	[Fact]
	public void ThePathComparisonIgnoresCase() =>
		Assert.Equal(BackupTrust.Complete, BackupOutcome.Judge(new BackupOutcome(Path.ToUpperInvariant(), false), Path, true));

	[Fact]
	public void ADegradedResultStaysDegradedEvenWhenItIsTheOnlyOneForThisFile()
	{
		var o = new BackupOutcome(Path, true);
		Assert.Equal(BackupTrust.Incomplete, BackupOutcome.Judge(o, Path, true));
		Assert.Equal(BackupTrust.NoVerifiedImage, BackupOutcome.Judge(o, Path, false));   // no file, no trust, degraded or not
	}
}
