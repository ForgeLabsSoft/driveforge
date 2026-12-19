using System;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// The scheduled clone's data contract against fixed text. The task runs unattended and can erase a drive, so the
/// identity it records (name, size, serial, mode) must come back exactly as it went in.
/// </summary>
public sealed class ScheduledCloneDefinitionTests
{
	private static string XmlFor(string arguments, string exe = @"C:\Program Files\DriveForge\DriveForge.exe") =>
		ScheduledCloneDefinition.BuildTaskXml(exe, arguments, daily: true, "S-1-5-21-1-2-3-1001", new DateTime(2026, 12, 19));

	[Fact]
	public void TheTaskNameIsTheOneTheOfferQueries() =>
		Assert.Equal("DriveForge Auto Clone", ScheduledCloneDefinition.TaskName);

	[Fact]
	public void TheCommandLineHasExactlyTheShapeEarlierVersionsWrote() =>
		Assert.Equal("--auto-clone --diskname=\"SanDisk Ultra\" --disksize=32000000000 --diskserial=\"ABC123\" --mode=portable",
			ScheduledCloneDefinition.FormatArguments(new ScheduledCloneRequest("SanDisk Ultra", "ABC123", 32000000000, false)));

	[Theory]
	[InlineData("SanDisk Ultra", "ABC123", 32000000000L, false)]
	[InlineData("Samsung SSD 970", "S4EVNX0M", 1000204886016L, true)]
	[InlineData("USB Stick ăîșț 日本語", "SN-ü-1", 15518924800L, false)]    // spaces and non-ASCII survive the round trip
	[InlineData("No Serial Drive", "", 8000000000L, true)]                   // a drive that exposes no serial
	public void WhatWasScheduledComesBackThroughTheTaskXml(string name, string serial, long size, bool internalMode)
	{
		var sent = new ScheduledCloneRequest(name, serial, size, internalMode);
		var read = ScheduledCloneDefinition.ReadFromTaskXml(XmlFor(ScheduledCloneDefinition.FormatArguments(sent)));
		Assert.Equal(sent, read);
	}

	[Fact]
	public void QuotesInTheNameAreDroppedSoTheyCannotBreakTheCommandLine()
	{
		string args = ScheduledCloneDefinition.FormatArguments(new ScheduledCloneRequest("My \"Best\" Drive", "S1", 100, false));
		Assert.DoesNotContain("\"Best\"", args);
		Assert.Equal("My Best Drive", ScheduledCloneDefinition.ReadFromCommand(args)!.DiskName);
	}

	[Fact]
	public void AVeryLongExecutablePathStillRoundTrips()
	{
		string exe = @"C:\Program Files\DriveForge\" + new string('x', 200) + @"\DriveForge.exe";
		var sent = new ScheduledCloneRequest("Stick", "S1", 5, false);
		Assert.Equal(sent, ScheduledCloneDefinition.ReadFromTaskXml(XmlFor(ScheduledCloneDefinition.FormatArguments(sent), exe)));
	}

	[Fact]
	public void AnOlderUnquotedCommandLineIsStillRead()
	{
		var r = ScheduledCloneDefinition.ReadFromCommand("\"C:\\a\\DriveForge.exe\" --auto-clone --diskname=Kingston --disksize=64000000000 --diskserial=K99 --mode=internal");
		Assert.Equal(new ScheduledCloneRequest("Kingston", "K99", 64000000000, true), r);
	}

	[Fact]
	public void AScheduleThatRecordedNoSizeOrSerialStillNamesItsDrive()
	{
		var r = ScheduledCloneDefinition.ReadFromCommand("DriveForge.exe --auto-clone --diskname=\"Old Stick\" --mode=portable");
		Assert.Equal(new ScheduledCloneRequest("Old Stick", "", 0, false), r);
	}

	[Fact]
	public void ThePrefixedXmlTextWithAByteOrderMarkIsStillParsed()
	{
		string xml = "\uFEFF\r\n" + XmlFor(ScheduledCloneDefinition.FormatArguments(new ScheduledCloneRequest("Stick", "S1", 7, false)));
		Assert.NotNull(ScheduledCloneDefinition.ReadFromTaskXml(xml));
	}

	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("this is not xml at all")]
	[InlineData("<Task><Unclosed>")]
	public void TextThatIsNotATaskDescribesNoRequest(string text) =>
		Assert.Null(ScheduledCloneDefinition.ReadFromTaskXml(text));

	[Fact]
	public void AnotherDriveForgeTaskIsNotAScheduledClone()
	{
		// The scheduled backup builds the same XML with other arguments; reading it as a clone must find nothing.
		Assert.Null(ScheduledCloneDefinition.ReadFromTaskXml(XmlFor("--auto-backup --folder=\"D:\\Backups\\.\" --keep=3")));
	}

	[Fact]
	public void ACloneCommandThatNamesNoDriveIsRefused() =>
		Assert.Null(ScheduledCloneDefinition.ReadFromCommand("DriveForge.exe --auto-clone --disksize=100 --mode=portable"));

	[Fact]
	public void TheXmlKeepsTheDailyAndWeeklyShapes()
	{
		string daily = ScheduledCloneDefinition.BuildTaskXml("a.exe", "x", true, "S-1", new DateTime(2026, 12, 19));
		string weekly = ScheduledCloneDefinition.BuildTaskXml("a.exe", "x", false, "S-1", new DateTime(2026, 12, 19));
		Assert.Contains("ScheduleByDay", daily); Assert.DoesNotContain("ScheduleByWeek", daily);
		Assert.Contains("ScheduleByWeek", weekly); Assert.Contains("Sunday", weekly);
		Assert.Contains("2026-12-19T02:00:00", daily);
		Assert.Contains("HighestAvailable", daily);
	}
}

public sealed class ScheduledCloneProblemTests
{
	[Fact]
	public void AnAbsentTaskIsNotAProblem()
	{
		Assert.Null(ScheduledCloneDefinition.Read("   ", out string? problem));
		Assert.Null(problem);
	}

	[Fact]
	public void AnUnreadableDefinitionSaysSoWithoutQuotingItsText()
	{
		string text = "<Task><Command>--diskname=\"Secret Stick\" --diskserial=\"SN-123\"</Unclosed>";
		Assert.Null(ScheduledCloneDefinition.Read(text, out string? problem));
		Assert.NotNull(problem);
		Assert.DoesNotContain("Secret", problem);
		Assert.DoesNotContain("SN-123", problem);
	}

	[Fact]
	public void AnotherTasksDefinitionIsReportedAsNotAClone()
	{
		string xml = ScheduledCloneDefinition.BuildTaskXml("a.exe", "--auto-backup --keep=3", true, "S-1", new System.DateTime(2026, 12, 19));
		Assert.Null(ScheduledCloneDefinition.Read(xml, out string? problem));
		Assert.NotNull(problem);
	}

	[Fact]
	public void ACloneTaskHasNoProblem()
	{
		string xml = ScheduledCloneDefinition.BuildTaskXml("a.exe",
			ScheduledCloneDefinition.FormatArguments(new ScheduledCloneRequest("Stick", "S1", 5, false)), true, "S-1", new System.DateTime(2026, 12, 19));
		Assert.NotNull(ScheduledCloneDefinition.Read(xml, out string? problem));
		Assert.Null(problem);
	}
}
