using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// The disk analyzer walks with the same helper as the temp cleaner. The cleaner's guard (never treat a profile,
/// Documents, Desktop or a drive root as a temp folder) made the analyzer report 0 files for exactly those folders,
/// including the profile it pre-fills.
/// </summary>
public class AnalyzerWalkTests
{
	private static IEnumerable<string> Walk(string dir, bool forDeletion) =>
		Mw.Call<IEnumerable<string>>("SafeFiles", dir, "*", false, forDeletion);

	[Fact]
	public void TheAnalyzerSeesTheProfileFolderAndTheCleanerStillRefusesIt()
	{
		string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		Assert.NotEmpty(Walk(profile, forDeletion: false).Take(1));
		Assert.Empty(Walk(profile, forDeletion: true));
	}

	[Fact]
	public void BothAnalyzerWalksAskForTheReadOnlyWalk()
	{
		string src = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Analyze.cs"));
		Assert.Equal(2, src.Split("SafeFiles(root, forDeletion: false)").Length - 1);
	}
}

/// <summary>A whole-drive scan is now possible, so the system's own folders must never be offered for deletion.</summary>
public class AnalyzerSystemFileTests
{
	[Theory]
	[InlineData(Environment.SpecialFolder.Windows, true)]
	[InlineData(Environment.SpecialFolder.ProgramFiles, true)]
	[InlineData(Environment.SpecialFolder.CommonApplicationData, true)]
	[InlineData(Environment.SpecialFolder.MyDocuments, false)]
	[InlineData(Environment.SpecialFolder.UserProfile, false)]
	public void SystemFoldersAreProtected(Environment.SpecialFolder folder, bool expected) =>
		Assert.Equal(expected, Mw.Call<bool>("IsSystemFile", Path.Combine(Environment.GetFolderPath(folder), "sub", "a.bin")));
}
