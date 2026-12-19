using System.IO;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// The one way to run the tests exists, and both the contributor guide and CI use it. The reason it exists: a bare
/// `dotnet test` at the repository root runs zero tests and exits 0, which looks like a pass.
/// </summary>
public sealed class VerifyScriptTests
{
	private static string Read(string relative) => File.ReadAllText(Path.Combine(Mw.RepoRoot, relative));

	[Fact]
	public void TheScriptExistsAndNamesTheTestProjectAndRefusesAZeroTestRun()
	{
		string script = Read(@"tools\verify.ps1");
		Assert.Contains("tests/DriveForge.Tests/DriveForge.Tests.csproj", script);
		Assert.Contains("executed", script);
		Assert.Contains("exit 1", script);
	}

	[Fact]
	public void TheGuideAndTheWorkflowBothRunItInsteadOfABareDotnetTest()
	{
		Assert.Contains(@"tools\verify.ps1", Read("CONTRIBUTING.md"));
		string workflow = Read(@".github\workflows\build.yml");
		Assert.Contains("./tools/verify.ps1", workflow);
		Assert.DoesNotContain("dotnet test tests/", workflow.Replace("`dotnet test` at the repo root", ""));
	}
}

/// <summary>The release rehearsal exists and is read-only: it must never gain a way to write, tag or push.</summary>
public sealed class ReleaseCheckTests
{
	private static string Script => File.ReadAllText(Path.Combine(Mw.RepoRoot, "tools", "release.ps1"));

	[Fact]
	public void TheCheckModeExistsAndTheGuideNamesIt()
	{
		Assert.Contains("'check'", Script);
		Assert.Contains("release.ps1 check", Script);
	}

	[Fact]
	public void TheCheckBranchNeverWritesTagsOrPushes()
	{
		string s = Script;
		int start = s.IndexOf("if ($Mode -eq 'check')", System.StringComparison.Ordinal);
		int end = s.IndexOf("elseif ($Mode -eq 'prepare')", System.StringComparison.Ordinal);
		Assert.True(start >= 0 && end > start, "the check branch was not found");
		string branch = s[start..end];
		foreach (string forbidden in new[] { "WriteAllText", "Set-Content", "Out-File", "git tag v", "git push", "git commit", "git add", "Save-Text", "Write-Pending" })
			Assert.DoesNotContain(forbidden, branch);
	}
}
