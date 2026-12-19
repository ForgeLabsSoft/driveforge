using System;
using System.IO;
using System.Text;
using Xunit;

namespace DriveForge.Tests;

public class MoveAndFat32Tests
{
	private const int Start = 1 << 20;

	private static byte[] Volume(string signature, int signatureAt, int backupSector)
	{
		var disk = new byte[2 << 20];
		var boot = new byte[512];
		Encoding.ASCII.GetBytes(signature).CopyTo(boot, signatureAt);
		BitConverter.GetBytes((ushort)512).CopyTo(boot, 0x0B);
		BitConverter.GetBytes(2048u).CopyTo(boot, 0x1C);
		boot[510] = 0x55; boot[511] = 0xAA;                                   // a real boot sector ends with its signature
		if (signatureAt == 0x52) BitConverter.GetBytes((ushort)32).CopyTo(boot, 0x0E);   // FAT32 reserved sectors: the backup lies inside them
		if (signatureAt == 3) BitConverter.GetBytes((long)backupSector).CopyTo(boot, 0x28);
		if (signatureAt == 0x52) BitConverter.GetBytes((ushort)backupSector).CopyTo(boot, 0x32);
		boot.CopyTo(disk, Start);
		if (backupSector > 0) boot.CopyTo(disk, Start + backupSector * 512);
		return disk;
	}

	private static int Patch(byte[] disk, long startSector)
	{
		using var stream = new MemoryStream(disk);
		return (int)Mw.Call("SetHiddenSectors", stream, (long)Start, (long)(1 << 20), startSector, 512)!;
	}

	[Theory]
	[InlineData("NTFS    ", 3, 2047)]
	[InlineData("FAT32   ", 0x52, 6)]
	[InlineData("FAT16   ", 0x36, 0)]
	public void MovedVolumeRecordsItsNewStart(string signature, int at, int backupSector)
	{
		byte[] disk = Volume(signature, at, backupSector);
		Assert.Equal(backupSector > 0 ? 2 : 1, Patch(disk, 4096));
		Assert.Equal(4096u, BitConverter.ToUInt32(disk, Start + 0x1C));
		if (backupSector > 0) Assert.Equal(4096u, BitConverter.ToUInt32(disk, Start + backupSector * 512 + 0x1C));
	}

	[Fact]
	public void UnknownFileSystemIsLeftAlone()
	{
		byte[] disk = Volume("EXT4    ", 3, 0);
		var before = (byte[])disk.Clone();
		Assert.Equal(0, Patch(disk, 4096));
		Assert.Equal(before, disk);
	}

	[Theory]
	[InlineData("FAT32", 5_000_000_000L, true)]
	[InlineData("FAT32", 4_000_000_000L, false)]
	[InlineData("NTFS", 5_000_000_000L, false)]
	[InlineData("exFAT", 5_000_000_000L, false)]
	[InlineData(null, 5_000_000_000L, false)]
	public void Fat32RefusesOnlyFilesOverFourGigabytes(string? fileSystem, long bytes, bool refused) =>
		Assert.Equal(refused, (bool)Mw.Call("TooBigForFileSystem", fileSystem!, bytes)!);
}
