using System.Collections.Generic;
using Xunit;

namespace DriveForge.Tests;

public class KeyFolderTests
{
	[Theory]
	[InlineData(@"E:\keys", true)]
	[InlineData(@"e:\", true)]
	[InlineData(@"C:\keys", false)]
	[InlineData(@"\\server\share\keys", false)]
	public void RecoveryKeyFolderOnTheTargetIsRecognised(string folder, bool onTarget)
		=> Assert.Equal(onTarget, (bool)Mw.Call("IsFolderOnDrive", folder, new List<char> { 'E', 'F' })!);
}
