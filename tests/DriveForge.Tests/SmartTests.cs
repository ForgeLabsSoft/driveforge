using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// The SMART rules and the command line that reports them. The numbers in the fixtures are invented; the JSON shape
/// is what the real script prints (Get-StorageReliabilityCounter, or nothing when the drive does not expose it).
/// </summary>
public class SmartTests
{
	// -------------------------------------------------- the rules (shared with the window)

	private static SmartVerdict Eval(string health = "Healthy", long ruc = -1, long wuc = -1, long rtot = -1, long wtot = -1, long wear = -1, long temp = -1) =>
		SmartAssessment.Evaluate(health, health, ruc, wuc, rtot, wtot, wear, temp);

	[Fact]
	public void NoCountersAtAll_IsUnknown_NotHealthy() => Assert.Equal(-1, Eval().Level);

	[Fact]
	public void CleanCounters_AreHealthy_WithNoReasons()
	{
		var v = Eval(ruc: 0, wuc: 0, rtot: 0, wtot: 0, wear: 3, temp: 35);
		Assert.Equal(0, v.Level);
		Assert.Empty(v.Reasons);
	}

	[Theory]
	[InlineData(69, -1)]   // one counter that looks fine is not enough to call a drive healthy
	[InlineData(70, 1)]
	[InlineData(89, 1)]
	[InlineData(90, 2)]
	[InlineData(100, 2)]
	public void Wear_HasWatchAt70AndReplaceAt90(int wear, int level) => Assert.Equal(level, Eval(wear: wear).Level);

	[Theory]
	[InlineData(59, -1)]
	[InlineData(60, 1)]
	public void Temperature_WatchesFrom60(int temp, int level) => Assert.Equal(level, Eval(temp: temp).Level);

	[Fact]
	public void ASingleHealthyCounter_IsNotEnoughData_ButTwoAreHealthy()
	{
		Assert.Equal(-1, Eval(wear: 3).Level);
		Assert.Equal(-1, Eval(ruc: 0).Level);
		Assert.Equal(0, Eval(wear: 3, temp: 35).Level);
		Assert.Equal(1, Eval(wear: 75).Level);   // a concern is reported even from one counter
	}

	[Fact]
	public void AnUncorrectedError_MeansReplace()
	{
		var v = Eval(ruc: 1, wuc: 0);
		Assert.Equal(2, v.Level);
		Assert.Equal("PredReasonUncorrected", v.Reasons.Single().Key);
	}

	[Fact]
	public void ManyLoggedErrors_WatchButDoNotReplace() => Assert.Equal(1, Eval(rtot: 101, wtot: 0, ruc: 0, wuc: 0).Level);

	[Fact]
	public void ManyLoggedErrors_AreNotReportedOnTopOfAReplace()
	{
		var v = Eval(rtot: 500, ruc: 2);
		Assert.Equal(2, v.Level);
		Assert.DoesNotContain(v.Reasons, r => r.Key == "PredReasonErrors");
	}

	/// <summary>"Unhealthy" and "Warning" alone are enough to say replace, with no counters read at all.</summary>
	[Theory]
	[InlineData("Unhealthy")]
	[InlineData("Warning")]
	public void ABadHealthLabel_IsEnoughToReplace(string label) => Assert.Equal(2, Eval(health: label).Level);

	[Fact]
	public void AGoodHealthLabel_DoesNotStandInForCounters() => Assert.Equal(-1, Eval(health: "Healthy").Level);

	// -------------------------------------------------- reading the counters

	private const string Counters = """
		[
		  { "Number": 0, "Status": "ok", "Temperature": 38, "TemperatureMax": 70, "Wear": 4, "PowerOnHours": 1200,
		    "ReadErrorsTotal": 0, "ReadErrorsUncorrected": 0, "WriteErrorsTotal": 0, "WriteErrorsUncorrected": 0 },
		  { "Number": 1, "Status": "none", "Temperature": null, "TemperatureMax": null, "Wear": null, "PowerOnHours": null,
		    "ReadErrorsTotal": null, "ReadErrorsUncorrected": null, "WriteErrorsTotal": null, "WriteErrorsUncorrected": null },
		  { "Number": 2, "Status": "denied", "Temperature": null, "Wear": null }
		]
		""";

	[Fact]
	public void Parse_KeepsNumbers_AndTurnsNullIntoNull()
	{
		var list = SmartQuery.Parse(Counters);
		Assert.Equal(3, list.Count);
		Assert.Equal(4, list[0].Wear);
		Assert.Equal(1200, list[0].PowerOnHours);
		Assert.Null(list[1].Wear);
		Assert.Equal("denied", list[2].Status);
		Assert.Null(list[2].ReadErrorsTotal);          // a property that is missing altogether
	}

	[Fact]
	public void Parse_ATemperatureOfZero_IsNotAReading()
	{
		var s = SmartQuery.Parse("""{ "Number": 1, "Status": "ok", "Temperature": 0, "TemperatureMax": 0, "Wear": 0 }""").Single();
		Assert.Null(s.Temperature);
		Assert.Null(s.TemperatureMax);
		Assert.Equal(0, s.Wear);
	}

	[Fact]
	public void Parse_AcceptsASingleObject()
	{
		var list = SmartQuery.Parse("""{ "Number": 4, "Status": "ok", "Wear": 10 }""");
		Assert.Equal(4, list.Single().Number);
	}

	// -------------------------------------------------- the command line

	private const string Disks = """
		[
		  { "Number": 0, "FriendlyName": "Fast NVMe", "BusType": "NVMe", "MediaType": "SSD", "HealthStatus": "Healthy",
		    "OperationalStatus": "Online", "Size": 1000204886016, "IsBoot": true, "IsSystem": true, "PartitionStyle": "GPT", "DriveLetters": "C" },
		  { "Number": 1, "FriendlyName": "USB stick", "BusType": "USB", "MediaType": "Unknown", "HealthStatus": "Healthy",
		    "OperationalStatus": "Online", "Size": 32017047552, "IsBoot": false, "IsSystem": false, "PartitionStyle": "MBR", "DriveLetters": ["E"] },
		  { "Number": 2, "FriendlyName": "Locked down", "BusType": "SATA", "MediaType": "HDD", "HealthStatus": "Healthy",
		    "OperationalStatus": "Online", "Size": 500107862016, "IsBoot": false, "IsSystem": false, "PartitionStyle": "GPT", "DriveLetters": [] }
		]
		""";

	private static (int Code, string Out, string Err) Run(string disks, string smart, params string[] args)
	{
		var o = new StringWriter(); var e = new StringWriter();
		int code = Cli.Run(args, o, e, () => disks, () => smart);
		return (code, o.ToString(), e.ToString());
	}

	[Fact]
	public void HealthSmart_PrintsCountersAndAPrediction()
	{
		var r = Run(Disks, Counters, "health", "--smart", "--disk", "0");
		Assert.Equal(Cli.ExitOk, r.Code);
		Assert.Contains("temperature 38 C", r.Out);
		Assert.Contains("wear 4%", r.Out);
		Assert.Contains("power-on 1200 h", r.Out);
		Assert.Contains("Prediction: no failure signs", r.Out);
	}

	[Fact]
	public void HealthSmart_ADriveThatExposesNothing_IsSaidSo_NotCalledHealthy()
	{
		var r = Run(Disks, Counters, "health", "--smart", "--disk", "1");
		Assert.Equal(Cli.ExitOk, r.Code);
		Assert.Contains("not exposed by this drive or its controller", r.Out);
		Assert.Contains("not enough SMART data to predict", r.Out);
	}

	[Fact]
	public void HealthSmart_Denied_TellsTheUserToElevate()
	{
		var r = Run(Disks, Counters, "health", "--smart", "--disk", "2");
		Assert.Contains("access denied", r.Out);
	}

	[Fact]
	public void HealthSmart_WornOutDrive_ExitsTwoWithTheReason()
	{
		string worn = """[ { "Number": 0, "Status": "ok", "Wear": 95, "Temperature": 40, "ReadErrorsTotal": 0, "ReadErrorsUncorrected": 0, "WriteErrorsTotal": 0, "WriteErrorsUncorrected": 0 } ]""";
		var r = Run(Disks, worn, "health", "--smart", "--disk", "0");
		Assert.Equal(Cli.ExitProblem, r.Code);
		Assert.Contains("REPLACE SOON", r.Out);
		Assert.Contains("95% wear", r.Out);
	}

	[Fact]
	public void HealthSmart_AWatchVerdict_DoesNotFailTheScript()
	{
		string warm = """[ { "Number": 0, "Status": "ok", "Wear": 75, "Temperature": 40, "ReadErrorsTotal": 0, "ReadErrorsUncorrected": 0, "WriteErrorsTotal": 0, "WriteErrorsUncorrected": 0 } ]""";
		var r = Run(Disks, warm, "health", "--smart", "--disk", "0");
		Assert.Equal(Cli.ExitOk, r.Code);
		Assert.Contains("watch this drive", r.Out);
	}

	[Fact]
	public void HealthWithoutSmart_NeverReadsTheCounters()
	{
		var o = new StringWriter(); var e = new StringWriter();
		int code = Cli.Run(new[] { "health" }, o, e, () => Disks, () => throw new InvalidOperationException("SMART must not be read"));
		Assert.Equal(Cli.ExitOk, code);
		Assert.DoesNotContain("SMART", o.ToString());
	}

	[Fact]
	public void HealthSmart_Json_CarriesCountersAndPrediction()
	{
		var r = Run(Disks, Counters, "health", "--smart", "--json");
		Assert.Equal(Cli.ExitOk, r.Code);
		using JsonDocument doc = JsonDocument.Parse(r.Out);
		var first = doc.RootElement[0];
		Assert.Equal("ok", first.GetProperty("smart").GetProperty("status").GetString());
		Assert.Equal(4, first.GetProperty("smart").GetProperty("wearPercent").GetInt32());
		Assert.Equal("ok", first.GetProperty("prediction").GetProperty("level").GetString());
		var usb = doc.RootElement[1];
		Assert.Equal(JsonValueKind.Null, usb.GetProperty("smart").GetProperty("wearPercent").ValueKind);
		Assert.Equal("unknown", usb.GetProperty("prediction").GetProperty("level").GetString());
	}

	[Fact]
	public void HealthSmart_WhenTheCountersCannotBeRead_ExitsThree()
	{
		var o = new StringWriter(); var e = new StringWriter();
		int code = Cli.Run(new[] { "health", "--smart" }, o, e, () => Disks, () => "");
		Assert.Equal(Cli.ExitNoDisks, code);
		Assert.Contains("did not return SMART data", e.ToString());
	}

	[Fact]
	public void Smart_IsAHealthOption_NotAListDisksOne()
	{
		var r = Run(Disks, Counters, "list-disks", "--smart");
		Assert.Equal(Cli.ExitUsage, r.Code);
	}

	// -------------------------------------------------- list-disks --csv

	[Fact]
	public void Csv_HasAHeaderAndOneRowPerDisk_WithCrlf()
	{
		var r = Run(Disks, Counters, "list-disks", "--csv");
		Assert.Equal(Cli.ExitOk, r.Code);
		string[] lines = r.Out.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
		Assert.Equal(4, lines.Length);
		Assert.StartsWith("number,name,sizeBytes,bus,media,health,partitionStyle,driveLetters,isSystem,serial", lines[0]);
		Assert.StartsWith("0,Fast NVMe,1000204886016,NVMe,SSD,Healthy,GPT,C,true,", lines[1]);
		Assert.StartsWith("1,USB stick,32017047552,USB,Unknown,Healthy,MBR,E,false,", lines[2]);
	}

	[Fact]
	public void Csv_QuotesCommasAndQuotes_AndDefusesFormulas()
	{
		string odd = """[ { "Number": 0, "FriendlyName": "=HYPERLINK(\"x\"), \"a\"", "BusType": "USB", "MediaType": "SSD", "HealthStatus": "Healthy", "Size": 1, "PartitionStyle": "GPT", "DriveLetters": [] } ]""";
		var r = Run(odd, Counters, "list-disks", "--csv");
		Assert.Contains("\"'=HYPERLINK(\"\"x\"\"), \"\"a\"\"\"", r.Out);
	}

	[Fact]
	public void Csv_AndJsonTogether_IsAUsageError() => Assert.Equal(Cli.ExitUsage, Run(Disks, Counters, "list-disks", "--csv", "--json").Code);

	[Fact]
	public void Csv_IsNotAHealthOption() => Assert.Equal(Cli.ExitUsage, Run(Disks, Counters, "health", "--csv").Code);

	// -------------------------------------------------- health --html

	private static (int Code, string Out, string Err) RunHtml(string disks, string smart, params string[] args)
	{
		var o = new StringWriter(); var e = new StringWriter();
		int code = Cli.Run(args, o, e, () => disks, () => smart, () => new DateTime(2026, 12, 12, 9, 30, 0));
		return (code, o.ToString(), e.ToString());
	}

	[Fact]
	public void Html_IsAStandalonePage_WithEveryDiskAndTheDate()
	{
		var r = RunHtml(Disks, Counters, "health", "--html");
		Assert.Equal(Cli.ExitOk, r.Code);
		Assert.StartsWith("<!DOCTYPE html>", r.Out);
		Assert.Contains("Generated 2026-12-12 09:30", r.Out);
		Assert.Contains("Disk 0 &ndash; Fast NVMe", r.Out);
		Assert.Contains("Disk 1 &ndash; USB stick", r.Out);
		Assert.Contains("wear 4%", r.Out);
		Assert.DoesNotContain("<script", r.Out, StringComparison.OrdinalIgnoreCase);
		Assert.DoesNotContain("src=", r.Out);
		Assert.Contains("default-src 'none'", r.Out);
	}

	[Fact]
	public void Html_AnUnknownDrive_IsLabelledUnknown_NotOk()
	{
		var r = RunHtml(Disks, Counters, "health", "--html", "--disk", "1");
		Assert.Contains("badge unknown\">Unknown<", r.Out);
		Assert.DoesNotContain("badge ok", r.Out);
		Assert.Contains("not every drive exposes SMART data", r.Out);
	}

	[Fact]
	public void Html_AWornDrive_IsFlaggedAndExitsTwo()
	{
		string worn = """[ { "Number": 0, "Status": "ok", "Wear": 95, "Temperature": 40, "ReadErrorsTotal": 0, "ReadErrorsUncorrected": 0, "WriteErrorsTotal": 0, "WriteErrorsUncorrected": 0 } ]""";
		var r = RunHtml(Disks, worn, "health", "--html", "--disk", "0");
		Assert.Equal(Cli.ExitProblem, r.Code);
		Assert.Contains("badge problem\">Needs attention<", r.Out);
		Assert.Contains("95% wear", r.Out);
	}

	[Fact]
	public void Html_EncodesWhatTheDeviceSays()
	{
		string evil = """[ { "Number": 0, "FriendlyName": "<img src=x onerror=alert(1)>", "BusType": "USB", "MediaType": "SSD", "HealthStatus": "Healthy", "Size": 1, "PartitionStyle": "GPT", "DriveLetters": [] } ]""";
		var r = RunHtml(evil, Counters, "health", "--html");
		Assert.DoesNotContain("<img", r.Out);
		Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", r.Out);
	}

	[Fact]
	public void Html_OutWritesAUtf8FileWithoutBom_AndSaysSo()
	{
		string path = Path.Combine(Path.GetTempPath(), "df-report-" + Guid.NewGuid().ToString("N") + ".html");
		try
		{
			var r = RunHtml(Disks, Counters, "health", "--html", "--out", path);
			Assert.Equal(Cli.ExitOk, r.Code);
			Assert.Contains("Wrote " + path, r.Out);
			byte[] bytes = File.ReadAllBytes(path);
			Assert.NotEqual(0xEF, bytes[0]);
			Assert.Contains("Disk 0", System.Text.Encoding.UTF8.GetString(bytes));
		}
		finally { File.Delete(path); }
	}

	[Theory]
	[InlineData("list-disks", "--csv")]
	[InlineData("list-disks", "--json")]
	[InlineData("health", "--json")]
	public void Out_SavesCsvAndJsonToo(string command, string format)
	{
		string path = Path.Combine(Path.GetTempPath(), "df-out-" + Guid.NewGuid().ToString("N") + ".txt");
		try
		{
			var r = Run(Disks, Counters, command, format, "--out", path);
			Assert.Equal(Cli.ExitOk, r.Code);
			Assert.Contains("Wrote", r.Out);
			string saved = File.ReadAllText(path);
			Assert.Contains("Fast NVMe", saved);
			Assert.DoesNotContain("Fast NVMe", r.Out);   // saved, not also printed
		}
		finally { File.Delete(path); }
	}
	[Fact]
	public void Html_OutToAnImpossiblePath_IsAnErrorNotACrash()
	{
		var r = RunHtml(Disks, Counters, "health", "--html", "--out", Path.Combine(Path.GetTempPath(), "no-such-dir-" + Guid.NewGuid().ToString("N"), "r.html"));
		Assert.Equal(Cli.ExitIo, r.Code);
		Assert.Contains("Could not write", r.Err);
	}

	[Theory]
	[InlineData("--json")]
	[InlineData("--csv")]
	public void Html_OptionCombinationsThatMakeNoSense_AreUsageErrors(string other) =>
		Assert.Equal(Cli.ExitUsage, RunHtml(Disks, Counters, "health", "--html", other).Code);

	[Fact]
	public void Out_WithoutHtml_IsAUsageError() => Assert.Equal(Cli.ExitUsage, RunHtml(Disks, Counters, "health", "--out", "x.html").Code);

	// -------------------------------------------------- fixes from the independent review

	[Fact]
	public void ATemperatureOfZeroAlone_IsNotEnoughData_InTheSharedRules() => Assert.Equal(-1, Eval(temp: 0).Level);

	[Fact]
	public void AHugeCounter_IsNotCutDownToASmallNumber()
	{
		// (int)2_147_483_648 is negative: it would read as "no wear" and say healthy.
		Assert.Equal(2, Eval(wear: 2_147_483_648).Level);
		// (int)(2^32 + 5) is 5: it would read as a cold drive and say healthy.
		Assert.Equal(1, Eval(temp: 4_294_967_296 + 5).Level);
	}

	[Fact]
	public void Out_RefusesAnOptionNameWhereTheFileNameShouldBe()
	{
		var bad = RunHtml(Disks, Counters, "health", "--html", "--out", "--smart");
		Assert.Equal(Cli.ExitUsage, bad.Code);
		Assert.Contains("--out needs a file name", bad.Err);
	}

	[Fact]
	public void Out_AcceptsAFileNameThatStartsWithADash()
	{
		string path = Path.Combine(Path.GetTempPath(), "-df-" + Guid.NewGuid().ToString("N") + ".html");
		try { Assert.Equal(Cli.ExitOk, RunHtml(Disks, Counters, "health", "--html", "--out", path).Code); }
		finally { File.Delete(path); }
	}

	[Fact]
	public void Out_ToAnImpossiblePath_ExitsWithTheIoCode()
	{
		var r = RunHtml(Disks, Counters, "health", "--html", "--out", Path.Combine(Path.GetTempPath(), "no-such-dir-" + Guid.NewGuid().ToString("N"), "r.html"));
		Assert.Equal(Cli.ExitIo, r.Code);
	}

	[Theory]
	[InlineData("\tcmd")]
	[InlineData("\rcmd")]
	public void Csv_DefusesALeadingTabOrCarriageReturn(string name)
	{
		string json = "[ { \"Number\": 0, \"FriendlyName\": " + JsonSerializer.Serialize(name) + ", \"BusType\": \"USB\", \"MediaType\": \"SSD\", \"HealthStatus\": \"Healthy\", \"Size\": 1, \"PartitionStyle\": \"GPT\", \"DriveLetters\": [] } ]";
		var r = Run(json, Counters, "list-disks", "--csv");
		Assert.Contains(",'" + name, r.Out.Replace(",\"'" + name, ",'" + name));   // quoted or not, the apostrophe comes first
		Assert.DoesNotContain("," + name, r.Out);
	}

	[Fact]
	public void Usage_ListsEveryExitCode_AndTheHtmlOption()
	{
		string u = Cli.Usage();
		foreach (string code in new[] { "0 ok", "1 usage error", "2 a disk", "3 disks", "4 no such disk", "5 a report file" }) Assert.Contains(code, u);
		Assert.Contains("--html", u);
	}
}
