using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// The scanner the source-reading rules stand on, tested against small synthetic code. If it silently stopped seeing
/// something, every rule built on it would keep passing and protect nothing.
/// </summary>
public sealed class SourceModelTests
{
	private static string[] Signatures(string code) =>
		CSharpSyntaxTree.ParseText(code).GetRoot().DescendantNodes().OfType<BaseMethodDeclarationSyntax>()
			.Select(SourceModel.Signature).ToArray();

	[Fact]
	public void TwoOverloadsAreTwoDifferentMethods() =>
		Assert.Equal(new[] { "A.Run(int)", "A.Run(string, int)" },
			Signatures("class A { void Run(int a) {} void Run(string s, int a) {} }"));

	[Fact]
	public void TheSameNameInTwoClassesIsTwoDifferentMethods() =>
		Assert.Equal(new[] { "A.Run()", "B.Run()" },
			Signatures("class A { void Run() {} } class B { void Run() {} }"));

	[Fact]
	public void AMethodKeepsItsIdentityWhenItMovesToAnotherPartOfAPartialClass()
	{
		string one = Signatures("partial class MainWindow { void Go(char c) {} }").Single();
		string two = Signatures("partial class MainWindow { /* moved to another file */ void Go(char c) {} }").Single();
		Assert.Equal(one, two);
	}

	[Fact]
	public void AConstructorIsNamedAfterItsClass() =>
		Assert.Equal(new[] { "A.A(int)" }, Signatures("class A { A(int x) {} }"));

	[Fact]
	public void DiscoveryFindsSubfoldersButNotTranslationTablesOrBuildOutput()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-src-" + System.Guid.NewGuid().ToString("N"));
		try
		{
			foreach (string rel in new[] { "A.cs", @"Sub\B.cs", @"Sub\Deep\C.cs", @"Strings\UiStrings.en.cs", @"obj\D.cs", @"bin\E.cs" })
			{
				string p = Path.Combine(root, rel);
				Directory.CreateDirectory(Path.GetDirectoryName(p)!);
				File.WriteAllText(p, "class X {}");
			}
			var found = SourceModel.Discover(root).Select(f => Path.GetRelativePath(root, f)).OrderBy(f => f).ToArray();
			Assert.Equal(new[] { "A.cs", @"Sub\B.cs", @"Sub\Deep\C.cs" }, found);
		}
		finally { Directory.Delete(root, true); }
	}

	[Fact]
	public void TheRealSourceTreeIsFoundAndNoLanguageFileIsScanned()
	{
		Assert.True(SourceModel.SourceFiles.Length > 30);
		Assert.DoesNotContain(SourceModel.SourceFiles, f => f.Contains(@"\Strings\"));
		Assert.Contains(SourceModel.SourceFiles, f => f.EndsWith("MainWindow.cs"));
	}
}
