using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// How a chkdsk run is classed. The exit code and "is this the running system disk" are locale-independent; the English
/// phrases only add certainty on an English Windows. The localized fixtures below pin what happens on a translated
/// one: a busy non-system drive is NOT recognised as "needs an offline check" and lands in Issues, which the window
/// words honestly. If a measurement on a localized Windows ever shows chkdsk's real text, add it here as a Theory row.
/// </summary>
public class ChkdskVerdictTests
{
	private const string EnglishBusy = "Cannot lock current drive.\r\nChkdsk cannot run because the volume is in use by another process.";
	private const string GermanBusy = "Das aktuelle Laufwerk kann nicht gesperrt werden.\r\nChkdsk kann nicht ausgeführt werden, da das Volume von einem anderen Prozess verwendet wird.";
	private const string RomanianBusy = "Nu se poate bloca unitatea curentă.\r\nChkdsk nu poate rula deoarece volumul este utilizat de alt proces.";

	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	[InlineData(true, true)]
	public void ExitZero_IsAlwaysClean(bool repair, bool system) =>
		Assert.Equal(ChkdskOutcome.Clean, ChkdskVerdict.Classify(0, "anything", repair, system));

	[Fact]
	public void ExitZero_IsCleanEvenWhenTheTextMentionsAnOfflineScan() =>
		Assert.Equal(ChkdskOutcome.Clean, ChkdskVerdict.Classify(0, "Windows can schedule this volume to be checked on restart; offline scan and fix", false, false));

	[Fact]
	public void English_Busy_IsOfflineRequired() =>
		Assert.Equal(ChkdskOutcome.OfflineRequired, ChkdskVerdict.Classify(3, EnglishBusy, repair: true, isSystemDisk: false));

	[Theory]
	[InlineData("OFFLINE SCAN AND FIX")]
	[InlineData("snapshot error while creating the shadow copy")]
	[InlineData("Shadow copying the specified volume is not supported")]
	[InlineData("Do you want to schedule this volume to be checked the next time the system restarts?")]
	public void EnglishSignals_AreMatchedCaseInsensitively(string text) =>
		Assert.Equal(ChkdskOutcome.OfflineRequired, ChkdskVerdict.Classify(1, text, false, false));

	[Fact]
	public void TheRunningSystemDisk_NeedsAnOfflineCheck_OnAnyLanguageAndAnyNonzeroExit()
	{
		Assert.Equal(ChkdskOutcome.OfflineRequired, ChkdskVerdict.Classify(1, GermanBusy, repair: true, isSystemDisk: true));
		Assert.Equal(ChkdskOutcome.OfflineRequired, ChkdskVerdict.Classify(3, "", repair: false, isSystemDisk: true));
	}

	[Fact]
	public void OnTheSystemDisk_ExitOneIsScheduledNotFixed() =>
		Assert.Equal(ChkdskOutcome.OfflineRequired, ChkdskVerdict.Classify(1, "", repair: true, isSystemDisk: true));

	[Fact]
	public void ARepairThatExitsOne_FixedSomething() =>
		Assert.Equal(ChkdskOutcome.Repaired, ChkdskVerdict.Classify(1, "Windows has made corrections to the file system.", repair: true, isSystemDisk: false));

	[Fact]
	public void AScanThatExitsOne_NeverClaimsAFix() =>
		Assert.Equal(ChkdskOutcome.Issues, ChkdskVerdict.Classify(1, "errors found", repair: false, isSystemDisk: false));

	[Fact]
	public void ARepairThatExitsThree_IsIssues() =>
		Assert.Equal(ChkdskOutcome.Issues, ChkdskVerdict.Classify(3, "errors found", repair: true, isSystemDisk: false));

	/// <summary>The known limit, pinned so it is a decision and not a surprise: translated "busy" text is not recognised.</summary>
	[Theory]
	[InlineData(GermanBusy)]
	[InlineData(RomanianBusy)]
	public void TranslatedBusyText_IsNotRecognised_AndLandsInIssues(string text) =>
		Assert.Equal(ChkdskOutcome.Issues, ChkdskVerdict.Classify(3, text, repair: true, isSystemDisk: false));

	[Fact]
	public void NullOutput_IsSafe() =>
		Assert.Equal(ChkdskOutcome.Issues, ChkdskVerdict.Classify(2, null, false, false));

	/// <summary>The window reads the outcome as a number (0 ok, 1 offline, 2 repaired, 3 issues); the cast must stay valid.</summary>
	[Fact]
	public void TheOutcomeValuesMatchTheWindowsSwitch()
	{
		Assert.Equal(0, (int)ChkdskOutcome.Clean);
		Assert.Equal(1, (int)ChkdskOutcome.OfflineRequired);
		Assert.Equal(2, (int)ChkdskOutcome.Repaired);
		Assert.Equal(3, (int)ChkdskOutcome.Issues);
	}
}
