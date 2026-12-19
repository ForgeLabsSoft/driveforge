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
