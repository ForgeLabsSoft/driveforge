using Xunit;

namespace DriveForge.Tests;

public class PowerShellTextTests
{
	[Fact]
	public void CommandsAskForUtf8Output()
	{
		string args = (string)Mw.Call("WithUtf8PowerShellOutput", "powershell.exe", "-NoProfile -Command \"Get-Volume\"")!;
		Assert.Equal("-NoProfile -Command \"[Console]::OutputEncoding=[Text.Encoding]::UTF8;Get-Volume\"", args);
		Assert.Equal("/s x", (string)Mw.Call("WithUtf8PowerShellOutput", "diskpart.exe", "/s x")!);
	}

	[Theory]
	[InlineData("a'b", "'a''b'")]
	[InlineData("Paul’s.iso", "'Paul’’s.iso'")]
	[InlineData("‘x", "'‘‘x'")]
	public void QuotesDoubleEveryKindOfSingleQuote(string value, string quoted) =>
		Assert.Equal(quoted, (string)Mw.Call("PsQuote", value)!);
}
