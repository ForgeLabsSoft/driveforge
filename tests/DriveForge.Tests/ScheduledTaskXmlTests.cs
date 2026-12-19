using System;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// The scheduled clone is registered from an XML definition because schtasks refuses a /TR over 261 characters,
/// which an exe in a deep folder plus the drive's name and serial exceeds.
/// </summary>
public class ScheduledTaskXmlTests
{
	private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

	private static XDocument Build(bool daily, string exe, string args) =>
		XDocument.Parse(ScheduledCloneDefinition.BuildTaskXml(exe, args, daily, "S-1-5-21-1-2-3-1001", new DateTime(2026, 12, 15)));

	[Fact]
	public void LongPathsAndQuotedArgumentsSurviveUnchanged()
	{
		string exe = @"C:\" + new string('a', 250) + @"\Drive & Forge\DriveForge.exe";
		string args = "--auto-clone --diskname=\"SSK <Port>\" --disksize=256060514304 --diskserial=\"DD56\" --mode=portable";
		XElement exec = Build(true, exe, args).Descendants(Ns + "Exec").Single();
		Assert.Equal(exe, exec.Element(Ns + "Command")!.Value);
		Assert.Equal(args, exec.Element(Ns + "Arguments")!.Value);
	}

	[Theory]
	[InlineData(true, "ScheduleByDay")]
	[InlineData(false, "ScheduleByWeek")]
	public void RunsAtTwoWithHighestPrivileges(bool daily, string schedule)
	{
		XDocument xml = Build(daily, @"C:\DriveForge.exe", "--auto-clone");
		Assert.Single(xml.Descendants(Ns + schedule));
		Assert.Equal("2026-12-15T02:00:00", xml.Descendants(Ns + "StartBoundary").Single().Value);
		Assert.Equal("HighestAvailable", xml.Descendants(Ns + "RunLevel").Single().Value);
		Assert.Equal("InteractiveToken", xml.Descendants(Ns + "LogonType").Single().Value);
		if (!daily) Assert.Single(xml.Descendants(Ns + "Sunday"));
	}
}
