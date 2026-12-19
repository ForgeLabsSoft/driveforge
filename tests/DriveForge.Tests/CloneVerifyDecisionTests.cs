using Xunit;

namespace DriveForge.Tests;

public sealed class CloneVerifyDecisionTests
{
	private const long Small = 1L * 1024 * 1024;
	private const long Large = 65L * 1024 * 1024;   // one byte-megabyte past the full-compare threshold

	[Fact]
	public void ABootCriticalFileIsAlwaysCompared()
	{
		long i = 1;
		Assert.True(MainWindow.ContentComparisonDue(true, Small, ref i));
	}

	[Fact]
	public void EveryFileOverTheThresholdIsComparedNotJustOneInEight()
	{
		long i = 1;   // 1 % 8 != 0: a small file would be skipped here
		for (int n = 0; n < 20; n++) Assert.True(MainWindow.ContentComparisonDue(false, Large, ref i));
	}

	[Fact]
	public void SmallFilesFollowTheRotatingSampleAndOnlyTheyAdvanceIt()
	{
		long i = 0; int due = 0;
		for (int n = 0; n < 80; n++) if (MainWindow.ContentComparisonDue(false, Small, ref i)) due++;
		Assert.Equal(10, due);        // 1 in 8 of 80
		Assert.Equal(80, i);

		long before = i;
		MainWindow.ContentComparisonDue(false, Large, ref i);
		MainWindow.ContentComparisonDue(true, Small, ref i);
		Assert.Equal(before, i);      // a large or boot-critical file does not shift the rotation
	}

	[Fact]
	public void TheSizeAndMissingFileChecksStillRunBeforeAnyContentCompare()
	{
		string code = System.IO.File.ReadAllText(System.IO.Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.CloneVerify.cs"));
		int size = code.IndexOf("size differs from source");
		int content = code.IndexOf("ContentComparisonDue(");
		Assert.True(size > 0 && content > size, "the size check must come before the content compare");
		Assert.Contains("MISSING from the clone", code);
	}
}
