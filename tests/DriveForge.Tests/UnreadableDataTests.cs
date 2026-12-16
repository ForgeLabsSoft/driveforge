using System;
using System.IO;
using Xunit;

namespace DriveForge.Tests;

/// <summary>A damaged source cannot be staged, so the recognition is pinned on the texts the tools produce.</summary>
public sealed class UnreadableDataTests
{
	private static bool Unreadable(Exception ex) => (bool)Mw.Method("IsUnreadableData").Invoke(null, new object[] { ex })!;

	[Theory]
	[InlineData("dism.exe exited with code 23.\nError: 23\nData error (cyclic redundancy check).", true)]
	[InlineData("dism.exe exited with code 1117.", true)]
	[InlineData("wimlib-imagex.exe exited with code 50.\n[ERROR] Error reading data", true)]
	[InlineData("robocopy failed (0x80070017)", true)]
	[InlineData("dism.exe exited with code 5.\nError: 5\nAccess is denied.", false)]
	[InlineData("dism.exe exited with code 50.", false)]        // DISM's 50 is "not supported"
	[InlineData("diskpart.exe exited with code 23.", false)]
	[InlineData("wimlib-imagex.exe exited with code 47.", false)]
	public void ReadErrorsAreRecognisedByTheirNumbers(string message, bool expected) =>
		Assert.Equal(expected, Unreadable(new InvalidOperationException(message)));

	[Fact]
	public void AWindowsReadErrorIsRecognisedInsideAnotherException()
	{
		var crc = new IOException("Datenfehler", unchecked((int)0x80070017));
		Assert.True(Unreadable(new InvalidOperationException("copy failed", crc)));
		Assert.False(Unreadable(new IOException("disk full", unchecked((int)0x80070070))));
	}
}
