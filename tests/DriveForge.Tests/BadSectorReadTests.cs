using System;
using System.IO;
using Xunit;

namespace DriveForge.Tests;

/// <summary>A bad sector costs the scan that sector, not every file it had already found.</summary>
public class BadSectorReadTests
{
    private static (byte[] Data, int Bad, bool Nothing) Read(Func<long, int, byte[]> read, long offset, int length)
    {
        object?[] args = { read, offset, length, (Func<bool>)(() => false), 0, false };
        byte[] data = (byte[])Mw.Call("ReadAroundBadSectors", args)!;
        return (data, (int)args[4]!, (bool)args[5]!);
    }

    private static Func<long, int, byte[]> Drive(Func<long, bool> isBad) => (offset, length) =>
    {
        var buffer = new byte[length];
        for (int i = 0; i < length; i++)
        {
            if (isBad(offset + i)) throw new IOException("CRC");
            buffer[i] = 7;
        }
        return buffer;
    };

    [Fact]
    public void OneBadSectorZeroesOnlyItsOwnBlock()
    {
        var (data, bad, nothing) = Read(Drive(at => at == 100_000), 0, 256 * 1024);

        Assert.Equal(1, bad);
        Assert.False(nothing);
        for (int i = 0; i < data.Length; i++)
            Assert.Equal(i >= 98_304 && i < 102_400 ? 0 : 7, data[i]);
    }

    [Fact]
    public void AGoodRangeIsReadAsItIs()
    {
        var (data, bad, nothing) = Read(Drive(_ => false), 4096, 8192);

        Assert.Equal(0, bad);
        Assert.False(nothing);
        Assert.All(data, b => Assert.Equal(7, b));
    }

    [Fact]
    public void ADriveThatIsGoneIsReportedAsNothingReadable()
    {
        var (_, bad, nothing) = Read(Drive(_ => true), 0, 128 * 1024);

        Assert.Equal(32, bad);
        Assert.True(nothing);
    }
}
