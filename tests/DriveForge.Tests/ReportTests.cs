using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// The corners the hardware run could not reach: problem and no-counter states, a SMART source that fails, names with
/// commas and quotes, and the wording of the report and of the one-line descriptions. Fixtures are invented.
/// </summary>
public class ReportTests
{
	private static string Disk(int n, string name = "Drive", string health = "Healthy", string extra = "") =>
		"{ \"Number\": " + n + ", \"FriendlyName\": " + JsonSerializer.Serialize(name) + ", \"BusType\": \"SATA\", \"MediaType\": \"SSD\", \"HealthStatus\": \"" + health +
		"\", \"OperationalStatus\": \"Online\", \"Size\": 500107862016, \"PartitionStyle\": \"GPT\", \"DriveLetters\": [\"D\"]" + extra + " }";

	private static string Disks(params string[] items) => "[" + string.Join(",", items) + "]";

	private static string Counter(int n, string status = "ok", string wear = "5", string temp = "35", string ruc = "0", string wuc = "0", string rtot = "0", string wtot = "0") =>
		"{ \"Number\": " + n + ", \"Status\": \"" + status + "\", \"Wear\": " + wear + ", \"Temperature\": " + temp + ", \"PowerOnHours\": 100, " +
		"\"ReadErrorsTotal\": " + rtot + ", \"ReadErrorsUncorrected\": " + ruc + ", \"WriteErrorsTotal\": " + wtot + ", \"WriteErrorsUncorrected\": " + wuc + " }";

	private static (int Code, string Out, string Err) Run(string disks, Func<string> smart, params string[] args)
	{
		var o = new StringWriter(); var e = new StringWriter();
		int code = Cli.Run(args, o, e, () => disks, smart, () => new DateTime(2026, 1, 2, 3, 4, 0));
		return (code, o.ToString(), e.ToString());
	}

	// -------------------------------------------------- the SMART source fails

	[Fact]
	public void SmartSourceThatThrows_ExitsThree_WithAMessage()
	{
		var r = Run(Disks(Disk(0)), () => throw new InvalidOperationException("boom"), "health", "--smart");
		Assert.Equal(Cli.ExitNoDisks, r.Code);
		Assert.Contains("Could not read SMART data: boom", r.Err);
	}

	[Fact]
	public void SmartSourceThatReturnsGarbage_ExitsThree_NotACrash()
	{
		var r = Run(Disks(Disk(0)), () => "{ this is not json", "health", "--smart");
		Assert.Equal(Cli.ExitNoDisks, r.Code);
	}

	[Fact]
	public void SmartRowWithoutANumber_ExitsThree_NotACrash()
	{
		var r = Run(Disks(Disk(0)), () => "[ { \"Status\": \"ok\" } ]", "health", "--smart");
		Assert.Equal(Cli.ExitNoDisks, r.Code);
	}

	[Fact]
	public void NoSmartSourceAtAll_SaysSo()
	{
		var o = new StringWriter(); var e = new StringWriter();
		int code = Cli.Run(new[] { "health", "--smart" }, o, e, () => Disks(Disk(0)), null);
		Assert.Equal(Cli.ExitNoDisks, code);
		Assert.Contains("not available in this build", e.ToString());
	}

	[Fact]
	public void SmartWithNoCounterForADisk_IsReportedAsNotExposed()
	{
		var r = Run(Disks(Disk(0), Disk(1)), () => "[" + Counter(0) + "]", "health", "--smart");
		Assert.Equal(Cli.ExitOk, r.Code);
		Assert.Contains("not exposed by this drive or its controller", r.Out);
		Assert.Contains("not enough SMART data to predict", r.Out);
	}

	// -------------------------------------------------- exit code two

	[Fact]
	public void AnUncorrectedErrorAlone_ExitsTwo_EvenWhenWindowsSaysHealthy()
	{
		var r = Run(Disks(Disk(0)), () => "[" + Counter(0, ruc: "3") + "]", "health", "--smart");
		Assert.Equal(Cli.ExitProblem, r.Code);
		Assert.Contains("3 read / 0 write uncorrectable errors", r.Out);
	}

	[Fact]
	public void OneBadDiskAmongGoodOnes_ExitsTwo_AndOthersStillListed()
	{
		var r = Run(Disks(Disk(0, "Good"), Disk(1, "Bad", "Unhealthy")), () => "[" + Counter(0) + "," + Counter(1) + "]", "health", "--smart");
		Assert.Equal(Cli.ExitProblem, r.Code);
		Assert.Contains("Good", r.Out);
		Assert.Contains("Bad", r.Out);
		Assert.Contains("REPLACE SOON", r.Out);
		Assert.Contains("reported Unhealthy", r.Out);
	}

	[Fact]
	public void WithoutSmart_AWornDriveStillExitsZero_BecauseNothingWasAsked()
	{
		var o = new StringWriter(); var e = new StringWriter();
		int code = Cli.Run(new[] { "health" }, o, e, () => Disks(Disk(0)), () => throw new InvalidOperationException("must not be read"));
		Assert.Equal(Cli.ExitOk, code);
	}

	// -------------------------------------------------- the descriptions

	[Fact]
	public void DescribeSmart_ShowsOnlyWhatWasRead()
	{
		var s = new SmartInfo(0, "ok", null, null, 12, null, null, null, null, null);
		Assert.Equal("wear 12%", Cli.DescribeSmart(s));
	}

	[Fact]
	public void DescribeSmart_AnOkStatusWithNothingInIt_SaysTheDriveReportsNoCounters()
	{
		var s = new SmartInfo(0, "ok", null, null, null, null, null, null, null, null);
		Assert.Equal("the drive reports no counters", Cli.DescribeSmart(s));
	}

	[Fact]
	public void DescribeSmart_ShowsErrorsWithTheirUncorrectedCount()
	{
		var s = new SmartInfo(0, "ok", 40, 70, 1, 900, 7, 2, 3, 1);
		string d = Cli.DescribeSmart(s);
		Assert.Contains("temperature 40 C", d);
		Assert.Contains("power-on 900 h", d);
		Assert.Contains("read errors 7 (2 uncorrected)", d);
		Assert.Contains("write errors 3 (1 uncorrected)", d);
	}

	[Fact]
	public void DescribePrediction_JoinsSeveralReasons()
	{
		var v = SmartAssessment.Evaluate("Healthy", "Healthy", 1, 0, 0, 0, 95, 65);
		string d = Cli.DescribePrediction(v);
		Assert.StartsWith("REPLACE SOON - ", d);
		Assert.Contains("1 read / 0 write uncorrectable errors", d);
		Assert.Contains("95% wear", d);
		Assert.Contains("running hot (65 C)", d);
	}

	// -------------------------------------------------- JSON carries the verdict

	[Fact]
	public void HealthSmartJson_ForAProblem_SaysReplace()
	{
		var r = Run(Disks(Disk(0)), () => "[" + Counter(0, wear: "99") + "]", "health", "--smart", "--json");
		using var doc = JsonDocument.Parse(r.Out);
		Assert.Equal("replace", doc.RootElement[0].GetProperty("prediction").GetProperty("level").GetString());
		Assert.Equal(Cli.ExitProblem, r.Code);
	}

	[Fact]
	public void HealthJsonWithoutSmart_HasNoSmartOrPredictionKeys()
	{
		var r = Run(Disks(Disk(0)), () => "[]", "health", "--json");
		using var doc = JsonDocument.Parse(r.Out);
		Assert.False(doc.RootElement[0].TryGetProperty("smart", out _));
		Assert.False(doc.RootElement[0].TryGetProperty("prediction", out _));
	}

	// -------------------------------------------------- CSV quoting

	[Fact]
	public void Csv_QuotesACommaAndDoublesAQuote_WithoutTouchingTheText()
	{
		var r = Run(Disks(Disk(0, "Vendor, \"Pro\" 1TB")), () => "[]", "list-disks", "--csv");
		Assert.Contains(",\"Vendor, \"\"Pro\"\" 1TB\",", r.Out);
	}

	[Fact]
	public void Csv_JoinsSeveralDriveLettersWithSemicolons()
	{
		string two = Disk(0).Replace("[\"D\"]", "[\"D\",\"E\"]");
		var r = Run(Disks(two), () => "[]", "list-disks", "--csv");
		Assert.Contains(",D;E,", r.Out);
	}

	[Fact]
	public void Csv_IsParsedBackToTheSameRowCount_ByASimpleRfc4180Reader()
	{
		var r = Run(Disks(Disk(0, "a,b"), Disk(1, "c\"d"), Disk(2, "plain")), () => "[]", "list-disks", "--csv");
		Assert.Equal(4, ReadCsv(r.Out).Count);
		Assert.All(ReadCsv(r.Out), row => Assert.Equal(10, row.Count));
	}

	/// <summary>Just enough of RFC 4180 to prove the output round-trips: quoted fields, doubled quotes, CRLF rows.</summary>
	private static System.Collections.Generic.List<System.Collections.Generic.List<string>> ReadCsv(string text)
	{
		var rows = new System.Collections.Generic.List<System.Collections.Generic.List<string>>();
		var row = new System.Collections.Generic.List<string>(); var cell = new System.Text.StringBuilder(); bool quoted = false;
		for (int i = 0; i < text.Length; i++)
		{
			char c = text[i];
			if (quoted)
			{
				if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
				else if (c == '"') quoted = false;
				else cell.Append(c);
			}
			else if (c == '"') quoted = true;
			else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
			else if (c == '\r') { }
			else if (c == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = new System.Collections.Generic.List<string>(); }
			else cell.Append(c);
		}
		return rows;
	}

	// -------------------------------------------------- the HTML wording

	[Fact]
	public void Html_AllGood_SaysNoFailureSigns()
	{
		var r = Run(Disks(Disk(0)), () => "[" + Counter(0) + "]", "health", "--html");
		Assert.Contains("class=\"banner ok\"", r.Out);
		Assert.Contains("No drive shows failure signs.", r.Out);
	}

	[Fact]
	public void Html_AWatchDrive_GivesAWatchBanner_AndExitsZero()
	{
		var r = Run(Disks(Disk(0)), () => "[" + Counter(0, wear: "75") + "]", "health", "--html");
		Assert.Equal(Cli.ExitOk, r.Code);
		Assert.Contains("class=\"banner watch\"", r.Out);
		Assert.Contains("should be watched", r.Out);
	}

	[Fact]
	public void Html_AProblemBeatsEverythingElseInTheBanner()
	{
		var r = Run(Disks(Disk(0), Disk(1, health: "Unhealthy"), Disk(2)), () => "[" + Counter(0) + "," + Counter(1) + "]", "health", "--html");
		Assert.Contains("class=\"banner problem\"", r.Out);
		Assert.Contains("At least one drive needs attention.", r.Out);
		Assert.Contains("badge unknown\">Unknown<", r.Out);   // disk 2 has no counters and is still said to be unknown
	}

	[Fact]
	public void Html_ADriveWithoutCounters_IsNeverShownAsOk()
	{
		var r = Run(Disks(Disk(0)), () => "[]", "health", "--html");
		Assert.DoesNotContain("badge ok", r.Out);
		Assert.DoesNotContain("class=\"banner ok\"", r.Out);
	}

	[Fact]
	public void Html_ASerialNumberIsShownWhenThereIsOne_AndOmittedWhenNot()
	{
		var with = Run(Disks(Disk(0, extra: ", \"SerialNumber\": \"ABC123\"")), () => "[" + Counter(0) + "]", "health", "--html");
		var without = Run(Disks(Disk(0)), () => "[" + Counter(0) + "]", "health", "--html");
		Assert.Contains("ABC123", with.Out);
		Assert.DoesNotContain("Serial number", without.Out);
	}

	[Fact]
	public void Html_HasBalancedSectionTags_OnePerDisk()
	{
		var r = Run(Disks(Disk(0), Disk(1), Disk(2)), () => "[]", "health", "--html");
		Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(r.Out, "<section ").Count);
		Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(r.Out, "</section>").Count);
		Assert.EndsWith("</html>\n", r.Out);
	}

	// -------------------------------------------------- the queries themselves

	[Fact]
	public void SmartScript_AsksForEveryDiskAndEmitsEveryFieldTheParserReads()
	{
		foreach (string f in new[] { "Number", "Status", "Temperature", "TemperatureMax", "Wear", "PowerOnHours",
			"ReadErrorsTotal", "ReadErrorsUncorrected", "WriteErrorsTotal", "WriteErrorsUncorrected" })
			Assert.Contains(f + " =", SmartQuery.Script);
		Assert.Contains("ConvertTo-Json -InputObject", SmartQuery.Script);   // always an array, even for one disk
		Assert.Contains("PermissionDenied", SmartQuery.Script);
	}

	[Fact]
	public void Parse_AnEmptyArrayAndBlankText_GiveNoRows()
	{
		Assert.Empty(SmartQuery.Parse("[]"));
		Assert.Empty(SmartQuery.Parse("  "));
	}

	[Fact]
	public void Parse_ANonNumericCounter_BecomesNull_NotAnException()
	{
		var s = SmartQuery.Parse("[ { \"Number\": 1, \"Status\": \"ok\", \"Wear\": \"n/a\", \"PowerOnHours\": 1.5 } ]").Single();
		Assert.Null(s.Wear);
		Assert.Null(s.PowerOnHours);
	}
}
