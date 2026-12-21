using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace DriveForge.Tests;

/// <summary>The pure rules of writing a Windows Setup USB: names, order, split set, diskpart text and the bytes of the boot sectors.</summary>
public sealed class WindowsSetupUsbLayoutTests
{
	// ---------- names ----------

	[Theory]
	[InlineData(@"sources\install.wim", true)]
	[InlineData(@"boot\boot.sdi", true)]
	[InlineData("autorun.inf", true)]
	[InlineData(@"support\logging\ünicode name.txt", true)]
	[InlineData(@"a/b/c.txt", true)]
	[InlineData(@"sources\con.txt", false)]       // reserved device name, with an extension
	[InlineData(@"sources\NUL", false)]
	[InlineData(@"x\com1.log", false)]
	[InlineData(@"x\lpt9", false)]
	[InlineData(@"x\console.txt", true)]          // only the exact reserved names
	[InlineData(@"x\bad:name.txt", false)]
	[InlineData(@"x\what?.txt", false)]
	[InlineData(@"x\star*.txt", false)]
	[InlineData("x\\pipe|.txt", false)]
	[InlineData("x\\quote\".txt", false)]
	[InlineData(@"x\trailing.", false)]
	[InlineData(@"x\trailing ", false)]
	[InlineData(@"x\\double.txt", false)]
	[InlineData("", false)]
	public void FAT32_names_are_checked_part_by_part(string path, bool safe) =>
		Assert.Equal(safe, WindowsSetupUsbLayout.IsFat32Safe(path));

	[Fact]
	public void A_control_character_or_a_part_over_255_characters_is_refused()
	{
		Assert.False(WindowsSetupUsbLayout.IsFat32Safe("x\\tab\there.txt"));
		Assert.True(WindowsSetupUsbLayout.IsFat32Safe(@"x\" + new string('a', 255)));
		Assert.False(WindowsSetupUsbLayout.IsFat32Safe(@"x\" + new string('a', 256)));
	}

	// ---------- order ----------

	private static List<SetupEntry> Sample() => new()
	{
		new("efi\\boot\\bootx64.efi", 10), new("sources\\install2.swm", 5), new("bootmgr", 3), new("setup.exe", 2),
		new("boot\\bcd", 1), new("efi\\microsoft\\boot\\bcd", 1), new("sources\\boot.wim", 9), new("sources\\install.swm", 5),
		new("bootmgr.efi", 3), new("boot\\boot.sdi", 4), new("support\\readme.txt", 1), new("autorun.inf", 1)
	};

	[Fact]
	public void Boot_files_are_separated_from_the_payload_and_nothing_is_lost()
	{
		(IReadOnlyList<SetupEntry> payload, IReadOnlyList<SetupEntry> boot) = WindowsSetupUsbLayout.SplitCopyOrder(Sample());
		Assert.Equal(12, payload.Count + boot.Count);
		Assert.All(boot, b => Assert.True(WindowsSetupUsbLayout.IsBootEntry(b.Path)));
		Assert.All(payload, p => Assert.False(WindowsSetupUsbLayout.IsBootEntry(p.Path)));
		Assert.Contains(payload, p => p.Path == "setup.exe");
		Assert.Contains(boot, b => b.Path == "bootmgr");
	}

	[Fact]
	public void The_install_image_is_the_last_of_the_payload_and_the_UEFI_loader_is_the_very_last_file()
	{
		(IReadOnlyList<SetupEntry> payload, IReadOnlyList<SetupEntry> boot) = WindowsSetupUsbLayout.SplitCopyOrder(Sample());
		Assert.Equal(new[] { "sources\\install.swm", "sources\\install2.swm" }, payload.TakeLast(2).Select(p => p.Path).ToArray());
		Assert.Equal("efi\\boot\\bootx64.efi", boot[^1].Path);
		Assert.True(boot.ToList().FindIndex(b => b.Path == "bootmgr") < boot.ToList().FindIndex(b => b.Path == "efi\\microsoft\\boot\\bcd"));
	}

	[Theory]
	[InlineData("bootmgr", true)]
	[InlineData("BOOTMGR.EFI", true)]
	[InlineData(@"boot\fonts\x.ttf", true)]
	[InlineData(@"efi\boot\bootia32.efi", true)]
	[InlineData("bootmgr.txt", false)]
	[InlineData(@"bootstrap\x", false)]
	[InlineData(@"sources\boot.wim", false)]      // the installer's own image is payload, not a boot entry point
	public void Only_the_files_that_start_a_PC_are_boot_entries(string path, bool boot) =>
		Assert.Equal(boot, WindowsSetupUsbLayout.IsBootEntry(path));

	// ---------- the split set ----------

	[Theory]
	[InlineData(1, "install.swm")]
	[InlineData(2, "install2.swm")]
	[InlineData(9, "install9.swm")]
	[InlineData(10, "install10.swm")]
	public void Parts_are_named_the_way_wimlib_writes_them(int n, string name) =>
		Assert.Equal(name, WindowsSetupUsbLayout.SwmName(n));

	[Fact]
	public void A_sound_split_set_is_accepted_including_part_ten()
	{
		var parts = Enumerable.Range(1, 10).Select(i => new SetupEntry(@"X:\sources\" + WindowsSetupUsbLayout.SwmName(i), 3_000_000_000L)).ToList();
		Assert.Null(WindowsSetupUsbLayout.ValidateSwmSet(parts));
	}

	[Fact]
	public void The_measured_two_part_set_is_accepted()
	{
		var parts = new[] { new SetupEntry("install.swm", 3_979_061_040L), new SetupEntry("install2.swm", 3_617_927_407L) };
		Assert.Null(WindowsSetupUsbLayout.ValidateSwmSet(parts));
	}

	[Fact]
	public void A_gap_an_empty_part_an_oversized_part_a_repeat_or_no_parts_are_all_refused()
	{
		Assert.NotNull(WindowsSetupUsbLayout.ValidateSwmSet(Array.Empty<SetupEntry>()));
		Assert.NotNull(WindowsSetupUsbLayout.ValidateSwmSet(new[] { new SetupEntry("install.swm", 5), new SetupEntry("install3.swm", 5) }));
		Assert.NotNull(WindowsSetupUsbLayout.ValidateSwmSet(new[] { new SetupEntry("install.swm", 0) }));
		Assert.NotNull(WindowsSetupUsbLayout.ValidateSwmSet(new[] { new SetupEntry("install.swm", 4_294_967_296L) }));
		Assert.Null(WindowsSetupUsbLayout.ValidateSwmSet(new[] { new SetupEntry("install.swm", 4_294_967_295L) }));
		Assert.NotNull(WindowsSetupUsbLayout.ValidateSwmSet(new[] { new SetupEntry(@"a\install.swm", 5), new SetupEntry(@"b\install.swm", 5) }));
		Assert.NotNull(WindowsSetupUsbLayout.ValidateSwmSet(new[] { new SetupEntry("install2.swm", 5) }));   // no first part
	}

	[Fact]
	public void The_real_parts_replace_the_estimated_ones_and_nothing_else_changes()
	{
		var output = new List<SetupEntry> { new("setup.exe", 2), new(@"sources\install.swm", 3_984_588_800L), new(@"sources\install2.swm", 3_984_588_800L), new(@"sources\install3.swm", 187_000_000L) };
		var real = new[] { new SetupEntry(@"D:\scratch\install.swm", 3_979_061_040L), new SetupEntry(@"D:\scratch\install2.swm", 3_617_927_407L) };
		IReadOnlyList<SetupEntry> result = WindowsSetupUsbLayout.WithRealSplitParts(output, real);
		Assert.Equal(3, result.Count);
		Assert.Contains(result, e => e.Path == "setup.exe");
		Assert.Equal(3_979_061_040L, result.Single(e => e.Path == @"sources\install.swm").Bytes);
		Assert.DoesNotContain(result, e => e.Path == @"sources\install3.swm");
	}

	// ---------- diskpart and bootsect ----------

	[Fact]
	public void The_diskpart_script_makes_one_FAT32_partition_of_an_explicit_size_and_leaves_it_inactive()
	{
		string script = DiskpartScript.BuildSetupUsbDiskpartScript(2, 'S', 32768);
		Assert.Equal("select disk 2\r\nconvert mbr noerr\r\ncreate partition primary size=32768 align=1024\r\nformat quick fs=fat32 label=\"WINSETUP\"\r\nassign letter=S\r\nexit\r\n", script);
		Assert.DoesNotContain("clean", script);       // CleanDiskAsync does that, and checks it
		Assert.DoesNotContain("active", script);      // activated only after the payload is verified
	}

	[Theory]
	[InlineData('S', "/nt60 S: /mbr")]
	[InlineData('Z', "/nt60 Z: /mbr")]
	public void Bootsect_is_asked_for_BOOTMGR_boot_code_and_never_forced(char letter, string expected)
	{
		Assert.Equal(expected, WindowsSetupUsbLayout.BootsectArguments(letter));
		Assert.DoesNotContain("force", WindowsSetupUsbLayout.BootsectArguments(letter), StringComparison.OrdinalIgnoreCase);
	}

	[Theory]
	[InlineData('s')]
	[InlineData('1')]
	[InlineData(':')]
	public void Bootsect_takes_only_a_capital_drive_letter(char letter) =>
		Assert.Throws<ArgumentOutOfRangeException>(() => WindowsSetupUsbLayout.BootsectArguments(letter));

	// ---------- the bytes ----------

	private const long Start = 2048, Count = 15_620_096;

	private static byte[] Mbr(bool active = false, byte type = 0x0C, long start = Start, long count = Count)
	{
		var b = new byte[512];
		for (int i = 0; i < 440; i++) b[i] = (byte)(i % 251 + 1);   // "boot code"
		b[0] = 0x33; b[1] = 0xC0;   // xor ax,ax: how every NT6 MBR begins
		System.Text.Encoding.ASCII.GetBytes("Invalid partition table").CopyTo(b, 200);   // the standard message every Windows MBR carries
		b[446] = active ? (byte)0x80 : (byte)0x00;
		b[446 + 4] = type;
		BitConverter.GetBytes((uint)start).CopyTo(b, 446 + 8);
		BitConverter.GetBytes((uint)count).CopyTo(b, 446 + 12);
		b[510] = 0x55; b[511] = 0xAA;
		return b;
	}

	private static byte[] Vbr(long count = Count)
	{
		var b = new byte[512];
		b[0] = 0xEB; b[1] = 0x58; b[2] = 0x90;
		BitConverter.GetBytes((ushort)512).CopyTo(b, 0x0B);
		BitConverter.GetBytes((uint)Start).CopyTo(b, 0x1C);
		BitConverter.GetBytes((uint)15_300).CopyTo(b, 0x24);   // a FAT big enough for the ~1.95 M clusters
		BitConverter.GetBytes((uint)2).CopyTo(b, 0x2C);
		b[0x0D] = 8;
		BitConverter.GetBytes((ushort)32).CopyTo(b, 0x0E);
		b[0x10] = 2;
		BitConverter.GetBytes((uint)count).CopyTo(b, 0x20);
		System.Text.Encoding.ASCII.GetBytes("FAT32   ").CopyTo(b, 0x52);
		for (int i = 0x5A; i < 0x1FE; i++) b[i] = 0x90;   // boot code
		System.Text.Encoding.ASCII.GetBytes("BOOTMGR is missing").CopyTo(b, 0x170);
		b[510] = 0x55; b[511] = 0xAA;
		return b;
	}

	[Fact]
	public void Good_sectors_pass_inactive_before_activation_and_active_after() 
	{
		Assert.Null(WindowsSetupUsbLayout.CheckBootStructures(Mbr(false), Vbr(), Start, Count, expectActive: false));
		Assert.Null(WindowsSetupUsbLayout.CheckBootStructures(Mbr(true), Vbr(), Start, Count, expectActive: true));
		Assert.NotNull(WindowsSetupUsbLayout.CheckBootStructures(Mbr(false), Vbr(), Start, Count, expectActive: true));
		Assert.NotNull(WindowsSetupUsbLayout.CheckBootStructures(Mbr(true), Vbr(), Start, Count, expectActive: false));
	}

	[Fact]
	public void Each_structural_fault_is_reported()
	{
		string? Check(byte[] m, byte[] v, long s = Start, long c = Count) => WindowsSetupUsbLayout.CheckBootStructures(m, v, s, c, false);
		byte[] m = Mbr(); m[510] = 0;                       Assert.Contains("55AA", Check(m, Vbr())!);
		m = Mbr(); Array.Clear(m, 0, 440);                  Assert.Contains("boot code", Check(m, Vbr())!);
		m = Mbr(type: 0x07);                                Assert.Contains("FAT32", Check(m, Vbr())!);
		Assert.Contains("start", Check(Mbr(start: 4096), Vbr())!);
		Assert.Contains("size", Check(Mbr(count: Count - 1), Vbr())!);
		m = Mbr(); m[446 + 16 + 4] = 0x07;                  Assert.Contains("more than one", Check(m, Vbr())!);
		m = Mbr(); m[446] = 0x41;                           Assert.Contains("active flag", Check(m, Vbr())!);
		byte[] v = Vbr(); v[510] = 0;                       Assert.Contains("boot sector has no 55AA", Check(Mbr(), v)!);
		v = Vbr(); v[0x0D] = 3;                             Assert.Contains("power of two", Check(Mbr(), v)!);
		v = Vbr(); v[0x10] = 1;                             Assert.Contains("two FAT", Check(Mbr(), v)!);
		v = Vbr(); v[0x16] = 5;                             Assert.Contains("not FAT32", Check(Mbr(), v)!);
		Assert.Contains("disagrees", Check(Mbr(), Vbr(count: Count + 8))!);
		v = Vbr(); v[0x52] = (byte)'N';                     Assert.Contains("name FAT32", Check(Mbr(), v)!);
		v = Vbr(); Array.Clear(v, 0x170, 20);               Assert.Contains("BOOTMGR", Check(Mbr(), v)!);
		Assert.Contains("could not be read", Check(new byte[10], Vbr())!);
		Assert.Contains("could not be read", Check(Mbr(), new byte[10])!);
	}
	[Theory]
	[InlineData(@"sources\install.swm", true)]
	[InlineData(@"sources\install2.swm", true)]
	[InlineData(@"sources\install10.swm", true)]
	[InlineData(@"SOURCES\INSTALL3.SWM", true)]
	[InlineData(@"sources\install1.swm", false)]
	[InlineData(@"sources\install0.swm", false)]
	[InlineData(@"sources\installation.swm", false)]
	[InlineData(@"sources\install-extra.swm", false)]
	[InlineData(@"recovery\install2.swm", false)]
	[InlineData(@"sources\sub\install2.swm", false)]
	[InlineData(@"sources\install.wim", false)]
	public void Only_the_names_wimlib_generates_count_as_split_parts(string path, bool expected)
		=> Assert.Equal(expected, WindowsSetupUsbLayout.IsGeneratedSwmPart(path));

	[Fact]
	public void Real_split_parts_replace_only_the_placeholders_and_keep_look_alike_files()
	{
		var output = new List<SetupEntry>
		{
			new(@"sources\boot.wim", 100), new(@"sources\install.swm", 3000), new(@"sources\install2.swm", 3000),
			new(@"sources\installation.swm", 5), new(@"recovery\custom.swm", 7)
		};
		var real = new List<SetupEntry> { new(@"C:\scratch\install.swm", 3800), new(@"C:\scratch\install2.swm", 2200) };
		var result = WindowsSetupUsbLayout.WithRealSplitParts(output, real).Select(e => e.Path + ":" + e.Bytes).ToList();
		Assert.Contains(@"sources\installation.swm:5", result);
		Assert.Contains(@"recovery\custom.swm:7", result);
		Assert.Contains(@"sources\install.swm:3800", result);
		Assert.Contains(@"sources\install2.swm:2200", result);
		Assert.DoesNotContain(@"sources\install.swm:3000", result);
	}

	[Theory]
	[InlineData("COM\u00B9.txt")]
	[InlineData("LPT\u00B2")]
	[InlineData("com\u00B3.dat")]
	public void Superscript_device_names_are_not_FAT32_safe(string name)
		=> Assert.False(WindowsSetupUsbLayout.IsFat32Safe(name));

	[Fact]
	public void Boot_sector_geometry_faults_are_reported()
	{
		byte[] vbr = Vbr(); BitConverter.GetBytes((uint)0).CopyTo(vbr, 0x1C);
		Assert.Contains("hidden-sector", WindowsSetupUsbLayout.CheckBootStructures(Mbr(true), vbr, Start, Count, true));
		vbr = Vbr(); BitConverter.GetBytes((uint)0).CopyTo(vbr, 0x24);
		Assert.Contains("empty FAT", WindowsSetupUsbLayout.CheckBootStructures(Mbr(true), vbr, Start, Count, true));
		vbr = Vbr(); BitConverter.GetBytes((uint)0).CopyTo(vbr, 0x2C);
		Assert.Contains("root cluster", WindowsSetupUsbLayout.CheckBootStructures(Mbr(true), vbr, Start, Count, true));
		vbr = Vbr(); vbr[0] = 0x00;
		Assert.Contains("jump", WindowsSetupUsbLayout.CheckBootStructures(Mbr(true), vbr, Start, Count, true));
	}

	[Theory]
	[InlineData("44F6A4A6B40416FDB8D642AF0C36A44D70EF25A5B87F4E9A9BB4DBE0C1CEE653", true)]
	[InlineData("44f6a4a6b40416fdb8d642af0c36a44d70ef25a5b87f4e9a9bb4dbe0c1cee653", true)]
	[InlineData("44F6A4A6B40416FDB8D642AF0C36A44D70EF25A5B87F4E9A9BB4DBE0C1CEE654", false)]
	[InlineData("", false)]
	[InlineData("  ", false)]
	public void Only_the_pinned_Microsoft_bootsect_is_accepted_without_a_signature(string hash, bool expected)
		=> Assert.Equal(expected, WindowsSetupUsbLayout.IsKnownUnsignedBootsect(hash));

	[Theory]
	[InlineData("x exited with code 1.\r\nThis tool can only be run on systems booted using a PC/AT BIOS.  This system was booted using EFI", true)]
	[InlineData("this tool can only be run on systems booted using a pc/at bios", true)]
	[InlineData("x exited with code 5. Access is denied.", false)]
	[InlineData("", false)]
	[InlineData(null, false)]
	public void Only_the_UEFI_host_refusal_of_bootsect_is_recognised(string? message, bool expected)
		=> Assert.Equal(expected, WindowsSetupUsbLayout.IsBootsectBiosOnlyRefusal(message));

	[Fact]
	public void A_lone_active_flag_in_an_unused_MBR_entry_is_refused()
	{
		byte[] mbr = Mbr(true); mbr[462] = 0x80;
		Assert.Contains("more than one partition", WindowsSetupUsbLayout.CheckBootStructures(mbr, Vbr(), Start, Count, true));
	}

	[Fact]
	public void Destroyed_MBR_or_boot_sector_code_is_refused_even_when_the_signature_and_names_survive()
	{
		byte[] mbr = Mbr(true); for (int i = 2; i < 440; i++) mbr[i] = 0;
		Assert.Contains("damaged", WindowsSetupUsbLayout.CheckBootStructures(mbr, Vbr(), Start, Count, true));
		byte[] vbr = Vbr(); for (int i = 0x5A; i < 0x1FE; i++) if (i < 0x170 || i > 0x190) vbr[i] = 0;
		Assert.Contains("no boot code", WindowsSetupUsbLayout.CheckBootStructures(Mbr(true), vbr, Start, Count, true));
	}

	[Fact]
	public void A_root_cluster_beyond_the_data_area_and_contradictory_sector_totals_are_refused()
	{
		byte[] vbr = Vbr(); BitConverter.GetBytes((uint)(Count / 8)).CopyTo(vbr, 0x2C);
		Assert.Contains("root cluster", WindowsSetupUsbLayout.CheckBootStructures(Mbr(true), vbr, Start, Count, true));
		vbr = Vbr(); vbr[0x13] = 1;
		Assert.Contains("not FAT32", WindowsSetupUsbLayout.CheckBootStructures(Mbr(true), vbr, Start, Count, true));
	}

	[Fact]
	public void Impossible_FAT_geometry_is_refused()
	{
		byte[] vbr = Vbr(); BitConverter.GetBytes(uint.MaxValue).CopyTo(vbr, 0x24);
		Assert.Contains("do not fit", WindowsSetupUsbLayout.CheckBootStructures(Mbr(true), vbr, Start, Count, true));
		vbr = Vbr(); BitConverter.GetBytes(uint.MaxValue).CopyTo(vbr, 0x2C);
		Assert.Contains("root cluster", WindowsSetupUsbLayout.CheckBootStructures(Mbr(true), vbr, Start, Count, true));
	}

	[Fact]
	public void An_MBR_whose_code_is_not_the_Windows_boot_code_is_refused()
	{
		byte[] mbr = Mbr(true); mbr[0] = 0xF4; mbr[1] = 0x00;
		Assert.Contains("not the Windows boot code", WindowsSetupUsbLayout.CheckBootStructures(mbr, Vbr(), Start, Count, true));
	}

}
