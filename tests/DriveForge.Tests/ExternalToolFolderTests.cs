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

public class ExternalToolPermissionTests
{
    private static bool Trusted(string file) => (bool)Mw.Call("IsTrustedToolFile", file)!;

    [Fact]
    public void ASystemToolInAnAdminOnlyFolderIsTrusted()
    {
        Assert.True(Trusted(System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe")));
    }

    [Fact]
    public void AFileInAFolderAnyUserCanWriteIsNotTrustedEvenInsideTheWindowsFolder()
    {
        // C:\Windows\Temp passes the "starts with the Windows folder" test but every standard user may write there.
        string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
        string probe = System.IO.Path.Combine(dir, "df-trust-" + Guid.NewGuid().ToString("N") + ".exe");
        try { System.IO.File.WriteAllText(probe, "x"); }
        catch { return; }   // this account cannot create a file there: nothing to demonstrate
        try { Assert.False(Trusted(probe)); }
        finally { try { System.IO.File.Delete(probe); } catch { } }
    }

    [Fact]
    public void AToolInAUserFolderOrThatIsMissingIsNotTrusted()
    {
        string mine = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "df-trust-" + Guid.NewGuid().ToString("N") + ".exe");
        System.IO.File.WriteAllText(mine, "x");
        try { Assert.False(Trusted(mine)); }
        finally { System.IO.File.Delete(mine); }
        Assert.False(Trusted(System.IO.Path.Combine(Environment.SystemDirectory, "no-such-tool-" + Guid.NewGuid().ToString("N") + ".exe")));
    }
}
