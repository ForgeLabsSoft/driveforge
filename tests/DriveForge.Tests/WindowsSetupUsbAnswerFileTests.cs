using System;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace DriveForge.Tests;

public class WindowsSetupUsbAnswerFileTests
{
	private static string Build(bool req = false, bool acct = false, string name = "", bool privacy = false, SetupCpu cpu = SetupCpu.X64) =>
		SetupAnswerFile.Build(cpu, req, acct, name, privacy) ?? "";

	[Fact]
	public void Nothing_ticked_writes_no_file()
	{
		Assert.Null(SetupAnswerFile.Build(SetupCpu.X64, false, false, "x", false));
	}

	[Fact]
	public void Every_combination_is_well_formed_XML_with_the_expected_passes()
	{
		foreach (bool req in new[] { false, true })
		foreach (bool acct in new[] { false, true })
		foreach (bool privacy in new[] { false, true })
		{
			if (!req && !acct && !privacy) continue;
			XDocument doc = XDocument.Parse(Build(req, acct, "Paul", privacy));
			XNamespace u = "urn:schemas-microsoft-com:unattend";
			var passes = doc.Root!.Elements(u + "settings").Select(s => (string?)s.Attribute("pass")).ToList();
			Assert.Equal(req, passes.Contains("windowsPE"));
			Assert.Equal(acct || privacy, passes.Contains("oobeSystem"));
		}
	}

	[Fact]
	public void The_five_requirement_checks_are_all_bypassed_in_order()
	{
		string xml = Build(req: true);
		string[] names = { "BypassTPMCheck", "BypassSecureBootCheck", "BypassRAMCheck", "BypassCPUCheck", "BypassStorageCheck" };
		int last = -1;
		foreach (string n in names)
		{
			int at = xml.IndexOf("HKLM\\SYSTEM\\Setup\\LabConfig /v " + n + " /t REG_DWORD /d 1 /f", StringComparison.Ordinal);
			Assert.True(at > last, n);
			last = at;
		}
		Assert.DoesNotContain("oobeSystem", xml);
	}

	[Fact]
	public void The_local_account_has_no_password_and_a_hostile_name_is_escaped()
	{
		string xml = Build(acct: true, name: "A&B'x");
		Assert.DoesNotContain("<Password", xml);
		Assert.Contains("<Name>A&amp;B&apos;x</Name>", xml);
		Assert.Contains("<HideOnlineAccountScreens>true</HideOnlineAccountScreens>", xml);
		XDocument.Parse(xml);   // still parses
	}

	[Theory]
	[InlineData("")]
	[InlineData("a\\b")]
	[InlineData("who@home")]
	[InlineData(" lead")]
	[InlineData("trail.")]
	[InlineData("123456789012345678901")]
	public void An_invalid_account_name_creates_no_account_but_still_hides_the_online_screens(string name)
	{
		Assert.False(SetupAnswerFile.IsValidAccountName(name));
		string xml = Build(acct: true, name: name);
		Assert.DoesNotContain("<LocalAccount ", xml);
		Assert.Contains("HideOnlineAccountScreens", xml);
	}

	[Fact]
	public void Privacy_questions_are_skipped_with_ProtectYourPC_3_and_the_architecture_follows_the_image()
	{
		Assert.Contains("<ProtectYourPC>3</ProtectYourPC>", Build(privacy: true));
		Assert.Contains("processorArchitecture=\"amd64\"", Build(privacy: true));
		Assert.Contains("processorArchitecture=\"x86\"", Build(privacy: true, cpu: SetupCpu.X86));
	}

	[Theory]
	[InlineData(6, 1, false)]
	[InlineData(6, 3, false)]
	[InlineData(10, 0, true)]
	public void Only_Windows_10_and_11_get_an_answer_file(int major, int minor, bool expected)
	{
		Assert.Equal(expected, SetupAnswerFile.AppliesTo(new Version(major, minor, 1)));
	}
}
