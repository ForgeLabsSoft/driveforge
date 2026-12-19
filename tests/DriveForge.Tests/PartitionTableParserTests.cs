using System;
using System.IO;
using System.Reflection;
using System.Text;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// The partition mover rewrites bytes of sector 0 as if they were a table entry, so what counts as "a plain MBR" decides whether
/// it may touch a disk at all. Each case here is a sector 0 that is NOT one, or one the mover must not treat as movable.
/// </summary>
public sealed class PartitionTableParserTests
{
	private static byte[] Sector0(bool signature = true, params (int slot, byte flag, byte type, uint start, uint count)[] entries)
	{
		var b = new byte[512];
		if (signature) { b[510] = 0x55; b[511] = 0xAA; }
		foreach (var e in entries)
		{
			int o = 446 + e.slot * 16;
			b[o] = e.flag; b[o + 4] = e.type;
			BitConverter.GetBytes(e.start).CopyTo(b, o + 8);
			BitConverter.GetBytes(e.count).CopyTo(b, o + 12);
		}
		return b;
	}

	private static System.Collections.IList? Parse(byte[] s0, byte[]? s1 = null) =>
		(System.Collections.IList?)typeof(MainWindow).GetMethod("ParseMbrTable", BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Public)!
			.Invoke(null, new object[] { s0, s1 ?? new byte[512] });

	[Fact]
	public void APlainMbrWithOneNtfsPartitionIsAccepted()
	{
		var list = Parse(Sector0(true, (0, 0x80, 0x07, 2048, 8192)));
		Assert.NotNull(list);
		Assert.Single(list!);
	}

	[Fact]
	public void SectorZeroWithoutTheSignatureIsNotATable()
	{
		Assert.Null(Parse(Sector0(false, (0, 0x00, 0x07, 2048, 8192))));
	}

	[Fact]
	public void AnEntryWhoseBootFlagIsNeither00Nor80MeansThereIsNoTable()
	{
		Assert.Null(Parse(Sector0(true, (0, 0x41, 0x07, 2048, 8192))));
	}

	[Theory]
	[InlineData((byte)0xEE)]
	[InlineData((byte)0xEF)]
	public void AGptProtectiveEntryMeansTheDiskIsNotPlainMbr(byte type)
	{
		Assert.Null(Parse(Sector0(true, (0, 0x00, type, 1, 0xFFFFFFFF))));
	}

	[Fact]
	public void AGptHeaderAtLba1MeansTheDiskIsNotPlainMbrWhateverSectorZeroSays()
	{
		var s1 = new byte[512];
		Encoding.ASCII.GetBytes("EFI PART").CopyTo(s1, 0);
		Assert.Null(Parse(Sector0(true, (0, 0x00, 0x07, 2048, 8192)), s1));
	}

	[Theory]
	[InlineData((byte)0x05)]
	[InlineData((byte)0x0F)]
	[InlineData((byte)0x85)]
	public void AnExtendedContainerIsNotOfferedAsAMovablePartition(byte type)
	{
		var list = Parse(Sector0(true, (0, 0x00, 0x07, 2048, 8192), (1, 0x00, type, 20000, 100000)));
		Assert.NotNull(list);
		Assert.Single(list!);
	}

	[Fact]
	public void AFilesystemBootSectorIsNotATableEvenWithItsOwnSignature()
	{
		// An NTFS boot sector: code at 446.. and 55 AA at the end. The "entries" are boot code, so a flag is not 00/80.
		var b = new byte[512];
		for (int i = 446; i < 510; i++) b[i] = 0xB4;
		b[510] = 0x55; b[511] = 0xAA;
		Assert.Null(Parse(b));
	}

	private static long VbrBytes(byte[] sector)
	{
		var m = typeof(MainWindow).GetMethod("IdentifyVbr", BindingFlags.NonPublic | BindingFlags.Static)!;
		object? r = m.Invoke(null, new object[] { sector, 0L });
		return r == null ? -1 : (long)r.GetType().GetField("Bytes")!.GetValue(r)!;
	}

	[Fact]
	public void AnNtfsVolumeLengthThatWouldWrapIsNotReportedAsAPlausibleSize()
	{
		var b = new byte[512];
		Encoding.ASCII.GetBytes("NTFS").CopyTo(b, 3);
		BitConverter.GetBytes((ushort)512).CopyTo(b, 0x0B);
		BitConverter.GetBytes(0x0080_0000_0000_0800L).CopyTo(b, 0x28);   // x 512 wraps to a small positive number
		b[510] = 0x55; b[511] = 0xAA;
		Assert.Equal(0, VbrBytes(b));
	}

	[Fact]
	public void AnOrdinaryNtfsVolumeLengthStillComesOutRight()
	{
		var b = new byte[512];
		Encoding.ASCII.GetBytes("NTFS").CopyTo(b, 3);
		BitConverter.GetBytes((ushort)512).CopyTo(b, 0x0B);
		BitConverter.GetBytes(2048L).CopyTo(b, 0x28);
		b[510] = 0x55; b[511] = 0xAA;
		Assert.Equal(2048L * 512, VbrBytes(b));
	}

	[Fact]
	public void TheMoveAndResizeAmountsAreCappedBeforeAnyMultiplication()
	{
		string code = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "MainWindow.Partitions.cs"));
		Assert.Equal(6, System.Text.RegularExpressions.Regex.Matches(code, @"mb <= MaxPartitionMegabytes|mb > MaxPartitionMegabytes|addMb <= MaxPartitionMegabytes").Count);
		Assert.Contains("if (sector <= 0)", code);
		Assert.Contains("fp.Bytes <= total - pos", code);
	}
}

public sealed class BootSectorBackupTests
{
	private static byte[] Fat32Boot(ushort reserved = 32, ushort backupAt = 6)
	{
		var b = new byte[512];
		Encoding.ASCII.GetBytes("FAT32   ").CopyTo(b, 0x52);
		BitConverter.GetBytes((ushort)512).CopyTo(b, 0x0B);
		b[0x0D] = 8;
		BitConverter.GetBytes(reserved).CopyTo(b, 0x0E);
		BitConverter.GetBytes(1000u).CopyTo(b, 0x24);
		BitConverter.GetBytes(backupAt).CopyTo(b, 0x32);
		b[510] = 0x55; b[511] = 0xAA;
		return b;
	}

	private static int Set(MemoryStream disk, long partBytes) =>
		(int)typeof(MainWindow).GetMethod("SetHiddenSectors", BindingFlags.NonPublic | BindingFlags.Static)!
			.Invoke(null, new object[] { disk, 0L, partBytes, 4096L, 512 })!;

	[Fact]
	public void ARealBackupBootSectorIsRewrittenAlongsideThePrimary()
	{
		var image = new byte[512 * 64];
		Fat32Boot().CopyTo(image, 0);
		Fat32Boot().CopyTo(image, 6 * 512);
		var ms = new MemoryStream(image);
		Assert.Equal(2, Set(ms, image.Length));
		Assert.Equal(4096u, BitConverter.ToUInt32(image, 0x1C));
		Assert.Equal(4096u, BitConverter.ToUInt32(image, 6 * 512 + 0x1C));
	}

	[Fact]
	public void FileDataThatOnlySaysFat32AtTheRightOffsetIsLeftAlone()
	{
		var image = new byte[512 * 4096];
		Fat32Boot(32, 2048).CopyTo(image, 0);          // claims a backup far outside the reserved area...
		var junk = new byte[512];
		Encoding.ASCII.GetBytes("FAT32   ").CopyTo(junk, 0x52);   // ...where file data happens to say FAT32
		junk.CopyTo(image, 2048 * 512);
		var ms = new MemoryStream(image);
		Assert.Equal(1, Set(ms, image.Length));          // only the primary
		Assert.Equal(0u, BitConverter.ToUInt32(image, 2048 * 512 + 0x1C));
	}

	[Fact]
	public void ABackupThatDisagreesWithThePrimaryGeometryIsLeftAlone()
	{
		var image = new byte[512 * 64];
		Fat32Boot().CopyTo(image, 0);
		var other = Fat32Boot();
		other[0x0D] = 4;                                // different sectors per cluster
		other.CopyTo(image, 6 * 512);
		Assert.Equal(1, Set(new MemoryStream(image), image.Length));
		Assert.Equal(0u, BitConverter.ToUInt32(image, 6 * 512 + 0x1C));
	}

	[Fact]
	public void SomethingWithoutTheBootSignatureIsNotTouchedAtAll()
	{
		var image = new byte[512 * 64];
		var b = Fat32Boot(); b[510] = 0; b[511] = 0;
		b.CopyTo(image, 0);
		Assert.Equal(0, Set(new MemoryStream(image), image.Length));
	}
}
