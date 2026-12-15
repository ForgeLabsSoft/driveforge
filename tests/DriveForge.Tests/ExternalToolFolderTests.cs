using System;
using Xunit;

namespace DriveForge.Tests;

/// <summary>The elevated app only runs a helper it found somewhere a standard user cannot write.</summary>
public class ExternalToolFolderTests
{
    private static bool AdminOnly(string dir) => (bool)Mw.Call("IsAdminOnlyFolder", dir)!;

    [Fact]
    public void ProgramFilesAndWindowsCount()
    {
        Assert.True(AdminOnly(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\qemu"));
        Assert.True(AdminOnly(Environment.SystemDirectory));
    }

    [Theory]
    [InlineData(@"C:\qemu")]
    [InlineData(@"C:\Program Files Extra\qemu")]
    [InlineData(@"C:\Program Files\..\qemu")]
    [InlineData(@"tools")]
    public void FoldersAnyoneCanFillDoNot(string dir) => Assert.False(AdminOnly(dir));
}
