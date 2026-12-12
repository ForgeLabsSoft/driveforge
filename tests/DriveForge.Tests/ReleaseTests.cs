using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// A release touches AssemblyInfo, the CHANGELOG, the Scoop manifest and three winget manifests, and the numbers in
/// them have to agree or CI (which checks the tag against AssemblyInfo and takes notes from the CHANGELOG) or a
/// package manager breaks. tools/release.ps1 edits them together; these tests catch a hand edit that did not.
/// </summary>
public class ReleaseTests
{
	private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(new[] { Mw.RepoRoot }.Concat(parts).ToArray()));

	private static string One(string text, string pattern, string what)
	{
		var m = Regex.Matches(text, pattern);
		Assert.True(m.Count == 1, $"Expected exactly one {what}, found {m.Count}.");
		return m[0].Groups[1].Value;
	}

	private static string AssemblyInfo => Read("Properties", "AssemblyInfo.cs");

	[Fact]
	public void TheThreeAssemblyVersionsAgree()
	{
		string informational = One(AssemblyInfo, @"AssemblyInformationalVersion\(""([^""]+)""\)", "AssemblyInformationalVersion");
		Assert.Matches(@"^\d+\.\d+\.\d+$", informational);
		Assert.Equal(informational + ".0", One(AssemblyInfo, @"AssemblyVersion\(""([^""]+)""\)", "AssemblyVersion"));
		Assert.Equal(informational + ".0", One(AssemblyInfo, @"AssemblyFileVersion\(""([^""]+)""\)", "AssemblyFileVersion"));
	}

	[Fact]
	public void TheNewestChangelogHeadingIsTheAssemblyVersion()
	{
		string informational = One(AssemblyInfo, @"AssemblyInformationalVersion\(""([^""]+)""\)", "AssemblyInformationalVersion");
		string newest = Regex.Match(Read("CHANGELOG.md"), @"(?m)^## v(\d+\.\d+\.\d+) ").Groups[1].Value;
		Assert.True(newest == informational,
			$"CHANGELOG's newest released section is v{newest} but the assembly says {informational}. Run tools\\release.ps1 prepare, or fix one of them.");
	}

	[Fact]
	public void EveryChangelogReleaseHeadingHasADate()
	{
		var headings = Regex.Matches(Read("CHANGELOG.md"), @"(?m)^## (v\S+.*)$").Select(m => m.Groups[1].Value.TrimEnd()).ToList();
		Assert.NotEmpty(headings);
		foreach (string h in headings)
			Assert.Matches(@"^v\d+\.\d+\.\d+ — \d{4}-\d{2}-\d{2}$", h);
	}

	[Fact]
	public void ThereIsAtMostOneUnreleasedSection_AndItIsTheFirst()
	{
		string log = Read("CHANGELOG.md");
		var all = Regex.Matches(log, @"(?m)^## (Unreleased|v\d)").Select(m => m.Groups[1].Value).ToList();
		Assert.True(all.Count(x => x == "Unreleased") <= 1, "More than one '## Unreleased' section.");
		if (all.Contains("Unreleased")) Assert.Equal("Unreleased", all[0]);
	}

	/// <summary>Packaging may lag the assembly while a release is being cut (the hash only exists afterwards), but the
	/// four manifests must describe one and the same version, url and hash.</summary>
	[Fact]
	public void TheScoopAndWingetManifestsDescribeOneRelease()
	{
		string scoop = Read("packaging", "scoop", "driveforge.json");
		string version = One(scoop, @"""version"":\s*""([^""]+)""", "Scoop version");
		string scoopUrl = One(scoop, @"""url"":\s*""(https://github\.com/[^""]+/v[\d.]+/DriveForge\.exe)""", "Scoop url");
		string scoopHash = One(scoop, @"""hash"":\s*""([0-9a-f]{64})""", "Scoop hash");
		Assert.Contains("/v" + version + "/", scoopUrl);

		string dir = Path.Combine("packaging", "winget", "manifests");
		foreach (string name in new[] { "ForgeLabsSoft.DriveForge.yaml", "ForgeLabsSoft.DriveForge.installer.yaml", "ForgeLabsSoft.DriveForge.locale.en-US.yaml" })
			Assert.Equal(version, One(Read(dir, name), @"(?m)^PackageVersion:\s*(\S+)", "PackageVersion in " + name));

		string installer = Read(dir, "ForgeLabsSoft.DriveForge.installer.yaml");
		Assert.Equal(scoopUrl, One(installer, @"(?m)^\s*InstallerUrl:\s*(\S+)", "InstallerUrl"));
		Assert.Equal(scoopHash, One(installer, @"(?m)^\s*InstallerSha256:\s*([0-9A-Fa-f]{64})", "InstallerSha256").ToLowerInvariant());

		string locale = Read(dir, "ForgeLabsSoft.DriveForge.locale.en-US.yaml");
		Assert.EndsWith("/v" + version, One(locale, @"(?m)^ReleaseNotesUrl:\s*(\S+)", "ReleaseNotesUrl"));
	}

	/// <summary>winget v1.30 treats `driveforge` and `DriveForge.exe` as different files and the install fails; see
	/// packaging/winget/README.md. This is the check that README asks for.</summary>
	[Fact]
	public void TheWingetCommandHasTheSameCapitalsAsTheExe() =>
		Assert.Contains("Commands:\r\n- DriveForge\r\n", Read("packaging", "winget", "manifests", "ForgeLabsSoft.DriveForge.installer.yaml").Replace("\r\n", "\n").Replace("\n", "\r\n"));
}
