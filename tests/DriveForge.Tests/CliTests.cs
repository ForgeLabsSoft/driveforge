using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// The command line is exercised without a console, PowerShell or a real disk: <see cref="Cli.Run"/> takes the
/// writers and the disk source as arguments. The JSON below has the shape the real listing script prints (checked
/// against a live machine), with made-up names and serials.
/// </summary>
public class CliTests
{
	private const string TwoDisks = """
		[
		  { "Number": 1, "FriendlyName": "SanDisk Cruzer", "SerialNumber": "AA11", "DevicePath": "x", "BusType": "USB", "MediaType": "Unknown",
		    "HealthStatus": "Healthy", "OperationalStatus": "Online", "Size": 32017047552, "IsBoot": false, "IsSystem": false,
		    "PartitionStyle": "MBR", "DriveLetters": ["E", "F"] },
		  { "Number": 0, "FriendlyName": "Samsung SSD", "SerialNumber": "BB22", "DevicePath": "y", "BusType": "NVMe", "MediaType": "SSD",
		    "HealthStatus": "Healthy", "OperationalStatus": "Online", "Size": 1024209543168, "IsBoot": true, "IsSystem": true,
		    "PartitionStyle": "GPT", "DriveLetters": "C" }
		]
		""";

	private const string OneFailing = """
		{ "Number": 2, "FriendlyName": "Old Disk", "BusType": "SATA", "MediaType": "HDD", "HealthStatus": "Unhealthy",
		  "OperationalStatus": "Online", "Size": 500107862016, "IsBoot": false, "IsSystem": false, "PartitionStyle": "GPT", "DriveLetters": [] }
		""";

	private static (int Code, string Out, string Err) Run(string json, params string[] args)
	{
		var o = new StringWriter(); var e = new StringWriter();
		int code = Cli.Run(args, o, e, () => json);
		return (code, o.ToString(), e.ToString());
	}

	[Theory]
	[InlineData("list-disks", true)]
	[InlineData("HEALTH", true)]
	[InlineData("--version", true)]
	[InlineData("/?", true)]
	[InlineData("--auto-clone", false)]      // a flag the window handles, never a CLI verb
	[InlineData("--diskname=X", false)]
	public void IsCliRequest_OnlyAnswersToItsOwnVerbs(string first, bool expected) =>
		Assert.Equal(expected, Cli.IsCliRequest(new[] { first }));

	[Fact]
	public void NoArguments_IsNotACliRequest() => Assert.False(Cli.IsCliRequest(Array.Empty<string>()));

	[Fact]
	public void Help_PrintsUsageAndSucceeds()
	{
		var r = Run("", "help");
		Assert.Equal(Cli.ExitOk, r.Code);
		Assert.Contains("list-disks", r.Out);
		Assert.Contains("Exit codes", r.Out);
	}

	[Fact]
	public void Version_PrintsTheProductName()
	{
		var r = Run("", "version");
		Assert.Equal(Cli.ExitOk, r.Code);
		Assert.StartsWith("DriveForge ", r.Out);
	}

	[Fact]
	public void ListDisks_PrintsATableSortedByDiskNumber()
	{
		var r = Run(TwoDisks, "list-disks");
		Assert.Equal(Cli.ExitOk, r.Code);
		string[] lines = r.Out.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
		Assert.StartsWith("Disk", lines[0]);
		Assert.Contains("Samsung SSD", lines[1]);    // disk 0 first although the script listed it second
		Assert.Contains("SanDisk Cruzer", lines[2]);
		Assert.Contains("E,F", lines[2]);
		Assert.Contains("32 GB", lines[2]);
		Assert.Contains("yes", lines[1]);            // the system disk is marked
	}

	[Fact]
	public void ListDisks_Json_IsValidAndCarriesEveryDisk()
	{
		var r = Run(TwoDisks, "list-disks", "--json");
		Assert.Equal(Cli.ExitOk, r.Code);
		using JsonDocument doc = JsonDocument.Parse(r.Out);
		Assert.Equal(2, doc.RootElement.GetArrayLength());
		var first = doc.RootElement[0];
		Assert.Equal(0, first.GetProperty("number").GetInt32());
		Assert.True(first.GetProperty("isSystem").GetBoolean());
		Assert.Equal("C", first.GetProperty("driveLetters")[0].GetString());
		Assert.Equal(32017047552, doc.RootElement[1].GetProperty("sizeBytes").GetInt64());
	}

	[Fact]
	public void Health_AllHealthy_ExitsZero()
	{
		var r = Run(TwoDisks, "health");
		Assert.Equal(Cli.ExitOk, r.Code);
		Assert.Contains("[ok]", r.Out);
	}

	/// <summary>"Unhealthy" contains "Healthy"; a substring test would call this disk fine and exit 0.</summary>
	[Fact]
	public void Health_AnUnhealthyDisk_ExitsTwo()
	{
		var r = Run(OneFailing, "health");
		Assert.Equal(Cli.ExitProblem, r.Code);
		Assert.Contains("PROBLEM", r.Out);
	}

	[Theory]
	[InlineData("Healthy", "Ok")]
	[InlineData("healthy", "Ok")]
	[InlineData("Unknown", "Unknown")]
	[InlineData("", "Unknown")]
	[InlineData("Unhealthy", "Problem")]
	[InlineData("Warning", "Problem")]
	[InlineData("Degraded", "Problem")]
	public void Classify_MatchesWholeWordsNotSubstrings(string status, string expected) =>
		Assert.Equal(expected, Cli.Classify(status).ToString());

	[Fact]
	public void Health_ForOneDisk_ReportsOnlyThatDisk()
	{
		var r = Run(TwoDisks, "health", "--disk", "1");
		Assert.Equal(Cli.ExitOk, r.Code);
		Assert.Contains("SanDisk", r.Out);
		Assert.DoesNotContain("Samsung", r.Out);
	}

	[Fact]
	public void Health_ForAMissingDisk_ExitsFour()
	{
		var r = Run(TwoDisks, "health", "--disk", "9");
		Assert.Equal(Cli.ExitNoSuchDisk, r.Code);
		Assert.Contains("No disk numbered 9", r.Err);
	}

	[Theory]
	[InlineData("health", "--disk")]
	[InlineData("health", "--disk", "abc")]
	[InlineData("health", "--disk", "-1")]
	[InlineData("list-disks", "--disk", "1")]   // --disk belongs to health only
	[InlineData("list-disks", "--bogus")]
	public void BadOptions_ExitOneAndSayWhy(params string[] args)
	{
		var r = Run(TwoDisks, args);
		Assert.Equal(Cli.ExitUsage, r.Code);
		Assert.NotEqual("", r.Err);
		Assert.Equal("", r.Out);
	}

	[Fact]
	public void UnknownVerb_PrintsUsageToTheErrorStream()
	{
		var r = Run(TwoDisks, "format", "E:");
		Assert.Equal(Cli.ExitUsage, r.Code);
		Assert.Contains("Unknown command: format", r.Err);
	}

	[Theory]
	[InlineData("")]
	[InlineData("some warning text and no json")]
	public void NoJsonAtAll_ExitsThree_NotAnEmptyList(string raw)
	{
		var r = Run(raw, "list-disks");
		Assert.Equal(Cli.ExitNoDisks, r.Code);
		Assert.Contains("did not return a disk list", r.Err);
	}

	[Fact]
	public void ADiskSourceThatThrows_ExitsThree()
	{
		var o = new StringWriter(); var e = new StringWriter();
		int code = Cli.Run(new[] { "list-disks" }, o, e, () => throw new InvalidOperationException("boom"));
		Assert.Equal(Cli.ExitNoDisks, code);
		Assert.Contains("boom", e.ToString());
	}

	[Fact]
	public void AWarningLineBeforeTheJson_IsSkipped()
	{
		var r = Run("WARNING: [x] something {odd}\r\n" + TwoDisks, "list-disks", "--json");
		Assert.Equal(Cli.ExitOk, r.Code);
		using JsonDocument doc = JsonDocument.Parse(r.Out);
		Assert.Equal(2, doc.RootElement.GetArrayLength());
	}

	[Theory]
	[InlineData(0, "0 B")]
	[InlineData(999, "999 B")]
	[InlineData(32017047552, "32 GB")]
	[InlineData(1024209543168, "1 TB")]
	[InlineData(500107862016, "500 GB")]
	public void FormatSize_UsesDecimalUnitsLikeDiskMakers(long bytes, string expected) =>
		Assert.Equal(expected, Cli.FormatSize(bytes));

	[Fact]
	public void TheWindowCodeDoesNotSwallowCliVerbs()
	{
		// The flags the window already understands must never be mistaken for a verb, or a Task Scheduler clone
		// entry would print usage and exit instead of cloning.
		string[] windowFlags = { "--auto-clone", "--diskname=x", "--diskserial=y", "--disksize=1", "--mode=portable" };
		Assert.All(windowFlags, f => Assert.False(Cli.IsCliRequest(new[] { f, "list-disks" })));
	}
}
