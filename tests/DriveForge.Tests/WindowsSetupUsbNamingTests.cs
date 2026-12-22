using System;
using Xunit;

namespace DriveForge.Tests;

public class WindowsSetupUsbNamingTests
{
	[Theory]
	[InlineData(6, 1, 7601, "Windows 6.1")]
	[InlineData(6, 3, 9600, "Windows 6.3")]
	[InlineData(10, 0, 19045, "Windows 10")]
	[InlineData(10, 0, 22000, "Windows 11")]
	[InlineData(10, 0, 26300, "Windows 11")]
	public void TheBuildNumberDecidesBetweenWindows10And11(int major, int minor, int build, string expected)
		=> Assert.Equal(expected, WindowsSetupUsbLayout.WindowsName(new Version(major, minor, build)));
}
