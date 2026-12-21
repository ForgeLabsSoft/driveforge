using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// What the Windows Setup USB planner says about each real ISO that was mounted and measured (read-only, with wimlib 1.14.4),
/// on an 8, a 16 and a 32 GB stick. The manifests below are synthetic but keep the measured sizes of the files that decide
/// the outcome; the rest of each ISO is one filler of the remaining bytes, so the totals are the measured totals.
/// </summary>
public sealed class WindowsSetupUsbTests
{
	private const long GB8 = 8_000_000_000L, GB16 = 16_000_000_000L, GB32 = 32_000_000_000L;

	private sealed record Iso(string Name, long Total, long InstallWim, long BootWim, long Bootmgr, long Setup, long Bootsect, long Bcd, long? BootX64, string Info);

	private static string InfoBlock(int index, string name, string arch, int major, int minor, int build) =>
		$"Index:                  {index}\nName:                   {name}\nDescription:            {name}\nArchitecture:           {arch}\nMajor Version:          {major}\nMinor Version:          {minor}\nBuild:                  {build}\n\n";

	private static string Info(string arch, int major, int minor, int build, params string[] names) =>
		"WIM Information:\n----------------\nImage Count:    " + names.Length + "\nCompression:    LZX\n\n"
		+ string.Concat(names.Select((n, i) => InfoBlock(i + 1, n, arch, major, minor, build)));

	private static readonly Iso Win11 = new("Windows 11 26H2 x64", 9_041_688_765, 8_155_984_950, 612_018_500, 473_364, 99_896, 112_048, 16_384, 3_087_400,
		Info("x86_64", 10, 0, 26300, "Windows 11 Home", "Windows 11 Home N", "Windows 11 Pro"));
	private static readonly Iso Win10 = new("Windows 10 22H2 x64", 6_135_535_442, 5_181_270_654, 677_539_713, 413_738, 74_184, 110_392, 16_384, 1_588_056,
		Info("x86_64", 10, 0, 19041, "Windows 10 Home", "Windows 10 Pro"));
	private static readonly Iso Win81x64 = new("Windows 8.1 x64", 4_397_994_803, 3_688_781_133, 262_295_788, 404_250, 77_424, 109_408, 262_144, 1_618_240,
		Info("x86_64", 6, 3, 9600, "Windows 8.1", "Windows 8.1 Pro"));
	private static readonly Iso Win81x86 = new("Windows 8.1 x86", 3_254_090_043, 2_734_876_158, 216_844_772, 404_250, 79_976, 94_048, 262_144, null,
		Info("x86", 6, 3, 9600, "Windows 8.1", "Windows 8.1 Pro"));
	private static readonly Iso Win7 = new("Windows 7 SP1 x64", 3_337_339_271, 2_954_401_643, 168_645_371, 383_786, 106_768, 112_640, 262_144, null,
		Info("x86_64", 6, 1, 7601, "Windows 7 HOMEBASIC", "Windows 7 HOMEPREMIUM", "Windows 7 PROFESSIONAL", "Windows 7 ULTIMATE"));

	/// <summary>The files that matter, plus fillers (each under 1 GiB) making up the rest of the measured total.</summary>
	private static List<SetupEntry> Files(Iso iso, bool withBootX64 = true)
	{
		var files = new List<SetupEntry>
		{
			new("setup.exe", iso.Setup), new("bootmgr", iso.Bootmgr), new(@"boot\BCD", iso.Bcd), new(@"boot\boot.sdi", 3_170_304), new(@"boot\bootsect.exe", iso.Bootsect),
			new(@"sources\boot.wim", iso.BootWim), new(@"sources\install.wim", iso.InstallWim)
		};
		if (iso.BootX64 is long x && withBootX64) { files.Add(new SetupEntry(@"efi\boot\bootx64.efi", x)); files.Add(new SetupEntry(@"efi\microsoft\boot\bcd", 16_384)); }
		long known = files.Sum(f => f.Bytes), rest = iso.Total - known;
		if (iso.BootX64 is long x2 && !withBootX64) rest -= 0;   // the file is simply absent from this variant
		for (int i = 0; rest > 0; i++) { long part = Math.Min(rest, 1L << 30); files.Add(new SetupEntry($@"support\filler{i}.bin", part)); rest -= part; }
		return files;
	}

	private static SetupPlan Plan(Iso iso, long stick) => WindowsSetupUsbPlanner.BuildSetupPlan(Files(iso), iso.Info, stick);

	// ---------- the measured matrix ----------

	[Theory]
	[InlineData(GB8, "TooLargeForStick", 16)]
	[InlineData(GB16, "NeedsSplit", 16)]
	[InlineData(GB32, "NeedsSplit", 16)]
	public void Windows11_needs_a_16_GB_stick_and_is_split(long stick, string verdict, int recommended)
	{
		SetupPlan plan = Plan(Win11, stick);
		Assert.Equal(Enum.Parse<SetupVerdict>(verdict), plan.Verdict);
		Assert.Equal(recommended, plan.RecommendedGB);
		Assert.Equal(SetupStrategy.Split, plan.Strategy);
		Assert.Equal(3, plan.Space.EstimatedParts);
		Assert.True(plan.Space.RequiresStaging);   // an estimate until a real split has measured the parts
		Assert.Equal(SetupFirmware.BiosAndUefi, plan.Source.Firmware);
	}

	[Theory]
	[InlineData(GB8)]
	[InlineData(GB16)]
	[InlineData(GB32)]
	public void Windows10_is_split_and_fits_an_8_GB_stick(long stick)
	{
		SetupPlan plan = Plan(Win10, stick);
		Assert.Equal(SetupVerdict.NeedsSplit, plan.Verdict);
		Assert.Equal(2, plan.Space.EstimatedParts);
		Assert.Equal(8, plan.RecommendedGB);
		Assert.True(plan.Space.Required <= plan.UsableBytes);
		Assert.Equal(SetupFirmware.BiosAndUefi, plan.Source.Firmware);
	}

	[Theory]
	[InlineData(GB8)]
	[InlineData(GB16)]
	[InlineData(GB32)]
	public void Windows81_x64_is_copied_whole_and_starts_on_BIOS_and_UEFI(long stick)
	{
		SetupPlan plan = Plan(Win81x64, stick);
		Assert.Equal(SetupVerdict.Supported, plan.Verdict);
		Assert.Equal(SetupStrategy.Copy, plan.Strategy);
		Assert.Equal(0, plan.Space.EstimatedParts);
		Assert.False(plan.Space.RequiresStaging);
	}

	[Theory]
	[InlineData(GB8)]
	[InlineData(GB16)]
	[InlineData(GB32)]
	public void Windows81_x86_and_Windows7_are_copied_whole_and_BIOS_only(long stick)
	{
		foreach (Iso iso in new[] { Win81x86, Win7 })
		{
			SetupPlan plan = Plan(iso, stick);
			Assert.Equal(SetupVerdict.SupportedBiosOnly, plan.Verdict);
			Assert.Equal(SetupStrategy.Copy, plan.Strategy);
		}
	}

	[Fact]
	public void Windows7_32_bit_is_refused_because_only_the_64_bit_build_was_tested()
	{
		var files = Files(Win7);
		string x86 = Win7.Info.Replace("x86_64", "x86");
		Assert.Equal(SetupReason.UnsupportedArchitecture, WindowsSetupUsbPlanner.InspectSetupSource(files, x86).Error);
	}

	[Fact]
	public void An_unrelated_swm_file_in_a_subfolder_is_not_an_already_split_image()
	{
		var files = Files(Win81x64);
		files.Add(new SetupEntry(@"sources\installation-tools\recovery.swm", 1000));
		Assert.Equal(SetupReason.None, WindowsSetupUsbPlanner.InspectSetupSource(files, Win81x64.Info).Error);
		files.Add(new SetupEntry(@"sources\install2.swm", 1000));
		Assert.Equal(SetupReason.AmbiguousImage, WindowsSetupUsbPlanner.InspectSetupSource(files, Win81x64.Info).Error);
	}

	[Fact]
	public void A_64_GB_stick_is_recommended_when_a_32_GB_one_is_too_small()
	{
		var big = new List<SetupEntry> { new(@"sources\install.wim", 31L * 1024 * 1024 * 1024) };
		Assert.Equal(64, WindowsSetupUsbPlanner.RecommendStickGB(big, 0));
	}

	[Fact]
	public void The_UEFI_verdict_needs_the_UEFI_store_as_well_as_the_loader()
	{
		var files = Files(Win81x64);
		Assert.Equal(SetupFirmware.BiosAndUefi, WindowsSetupUsbPlanner.InspectSetupSource(files, Win81x64.Info).Firmware);
		files.RemoveAll(f => f.Path.EndsWith(@"boot\bcd", StringComparison.OrdinalIgnoreCase) && f.Path.StartsWith("efi", StringComparison.OrdinalIgnoreCase));
		Assert.Equal(SetupFirmware.BiosOnly, WindowsSetupUsbPlanner.InspectSetupSource(files, Win81x64.Info).Firmware);
	}

	[Theory]
	[InlineData("bootmgr")]
	[InlineData(@"boot\BCD")]
	[InlineData(@"sources\boot.wim")]
	[InlineData("setup.exe")]
	public void A_zero_length_boot_file_is_a_missing_boot_file(string path)
	{
		var files = Files(Win81x64);
		int at = files.FindIndex(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
		Assert.True(at >= 0, path);
		files[at] = new SetupEntry(files[at].Path, 0);
		Assert.Equal(SetupReason.MissingBootFiles, WindowsSetupUsbPlanner.InspectSetupSource(files, Win81x64.Info).Error);
	}

	[Fact]
	public void Windows7_stays_BIOS_only_even_when_the_image_carries_a_64_bit_loader()
	{
		var files = Files(Win7);
		files.Add(new SetupEntry(@"efi\boot\bootx64.efi", 1_000_000));
		Assert.Equal(SetupFirmware.BiosOnly, WindowsSetupUsbPlanner.InspectSetupSource(files, Win7.Info).Firmware);
	}

	[Fact]
	public void A_64_bit_Windows_10_without_the_UEFI_loader_is_BIOS_only_not_refused()
	{
		SetupPlan plan = WindowsSetupUsbPlanner.BuildSetupPlan(Files(Win10, withBootX64: false), Win10.Info, GB16);
		Assert.Equal(SetupVerdict.NeedsSplit, plan.Verdict);
		Assert.Equal(SetupFirmware.BiosOnly, plan.Source.Firmware);
	}

	[Theory]
	[InlineData(GB8)]
	[InlineData(GB16)]
	public void Windows_XP_is_refused_because_it_is_an_NT5_setup(long stick)
	{
		var xp = new List<SetupEntry> { new("setup.exe", 1_314_816), new(@"I386\ntldr", 250_048), new(@"I386\txtsetup.sif", 480_367), new(@"I386\winnt32.exe", 48_128) };
		SetupPlan plan = WindowsSetupUsbPlanner.BuildSetupPlan(xp, "", stick);
		Assert.Equal(SetupVerdict.Refused, plan.Verdict);
		Assert.Equal(SetupReason.XpNt5, plan.Reason);
	}

	// ---------- the stick ----------

	[Theory]
	[InlineData(8_000_000_000L, 7_998_537_728L)]
	[InlineData(16_000_000_000L, 15_998_124_032L)]
	[InlineData(32_000_000_000L, 31_998_345_216L)]
	[InlineData(64_000_000_000L, 34_359_738_368L)]   // capped at 32 GiB
	[InlineData(1_048_576L, 0L)]
	[InlineData(0L, 0L)]
	public void The_partition_is_the_stick_minus_1_MiB_in_whole_MiB_and_never_over_32_GiB(long stick, long partition) =>
		Assert.Equal(partition, WindowsSetupUsbPlanner.CalculateFat32PartitionBytes(stick));

	[Fact]
	public void A_stick_of_zero_bytes_is_not_a_capacity()
	{
		SetupPlan plan = WindowsSetupUsbPlanner.BuildSetupPlan(Files(Win10), Win10.Info, 0);
		Assert.Equal(SetupVerdict.Refused, plan.Verdict);
		Assert.Equal(SetupReason.InvalidCapacity, plan.Reason);
	}

	[Fact]
	public void Windows11_overflows_an_8_GB_partition_by_about_a_gigabyte_before_overhead()
	{
		SetupPlan plan = Plan(Win11, GB8);
		Assert.Equal(Win11.Total - 7_998_537_728L, plan.Space.Payload - plan.UsableBytes);
		Assert.True(plan.Space.Required > plan.UsableBytes);
	}

	// ---------- the 4 GiB boundary ----------

	[Theory]
	[InlineData(4_294_967_294L, "Copy")]
	[InlineData(4_294_967_295L, "Copy")]   // the largest file FAT32 holds
	[InlineData(4_294_967_296L, "Split")]
	public void A_WIM_is_split_only_when_it_is_over_the_FAT32_limit(long bytes, string expected) =>
		Assert.Equal(Enum.Parse<SetupStrategy>(expected), WindowsSetupUsbPlanner.ChooseInstallImageStrategy(new SetupEntry(@"sources\install.wim", bytes)).Action);

	[Fact]
	public void An_ESD_over_the_limit_is_refused_because_it_cannot_be_split()
	{
		(SetupStrategy action, SetupReason error) = WindowsSetupUsbPlanner.ChooseInstallImageStrategy(new SetupEntry(@"sources\install.esd", 5_000_000_000));
		Assert.Equal(SetupStrategy.Reject, action);
		Assert.Equal(SetupReason.OversizedEsd, error);
	}

	[Fact]
	public void A_file_other_than_the_image_over_the_limit_refuses_the_source()
	{
		var files = Files(Win81x64);
		files.Add(new SetupEntry(@"support\huge.bin", 4_294_967_296L));
		SetupPlan plan = WindowsSetupUsbPlanner.BuildSetupPlan(files, Win81x64.Info, GB32);
		Assert.Equal(SetupReason.OversizedFile, plan.Reason);
	}

	[Theory]
	[InlineData(3_984_588_800L, 1)]
	[InlineData(3_984_588_801L, 2)]
	[InlineData(8_155_984_950L, 3)]
	[InlineData(5_181_270_654L, 2)]
	[InlineData(0L, 0)]
	public void The_number_of_parts_is_the_image_over_3800_MiB_rounded_up(long wim, int parts) =>
		Assert.Equal(parts, WindowsSetupUsbPlanner.EstimateSplitPartCount(wim));

	[Fact]
	public void The_split_manifest_replaces_the_image_with_parts_that_each_fit_FAT32_and_add_up()
	{
		var files = Files(Win11);
		SetupEntry image = files.Single(f => f.Path == @"sources\install.wim");
		IReadOnlyList<SetupEntry> output = WindowsSetupUsbPlanner.BuildSetupCopyManifest(files, image, SetupStrategy.Split);
		Assert.DoesNotContain(output, f => f.Path == @"sources\install.wim");
		var parts = output.Where(f => f.Path.EndsWith(".swm")).ToList();
		Assert.Equal(new[] { @"sources\install.swm", @"sources\install2.swm", @"sources\install3.swm" }, parts.Select(p => p.Path).ToArray());
		Assert.All(parts, p => Assert.InRange(p.Bytes, 1, WindowsSetupUsbPlanner.Fat32MaxFileBytes));
		Assert.Equal(image.Bytes, parts.Sum(p => p.Bytes));
	}

	[Fact]
	public void The_real_two_part_split_that_was_measured_fits_FAT32()
	{
		// Measured with wimlib 1.14.4 on a single exported Pro image.
		Assert.All(new[] { 3_979_061_040L, 3_617_927_407L }, b => Assert.True(b <= WindowsSetupUsbPlanner.Fat32MaxFileBytes));
	}

	// ---------- the manifest and the info text ----------

	[Theory]
	[InlineData(@"C:\evil.exe")]
	[InlineData(@"\rooted.txt")]
	[InlineData(@"..\up.txt")]
	[InlineData(@"a\..\b.txt")]
	[InlineData(@"a\\b.txt")]
	[InlineData("")]
	public void A_manifest_with_an_unsafe_path_is_invalid(string path)
	{
		var files = Files(Win10);
		files.Add(new SetupEntry(path, 1));
		Assert.Equal(SetupReason.InvalidManifest, WindowsSetupUsbPlanner.ValidateManifest(files));
	}

	[Fact]
	public void A_repeated_path_in_another_case_is_invalid_and_so_is_a_negative_size()
	{
		var files = Files(Win10);
		files.Add(new SetupEntry(@"SETUP.EXE", 5));
		Assert.Equal(SetupReason.InvalidManifest, WindowsSetupUsbPlanner.ValidateManifest(files));
		Assert.Equal(SetupReason.InvalidManifest, WindowsSetupUsbPlanner.ValidateManifest(new[] { new SetupEntry("a.txt", -1) }));
		Assert.Equal(SetupReason.InvalidManifest, WindowsSetupUsbPlanner.ValidateManifest(Array.Empty<SetupEntry>()));
	}

	[Fact]
	public void Forward_slashes_are_the_same_path()
	{
		var files = Files(Win10);
		files[0] = new SetupEntry("sources/boot2.wim", 1);
		Assert.Equal(SetupReason.None, WindowsSetupUsbPlanner.ValidateManifest(files));
	}

	[Fact]
	public void Every_edition_is_read_with_its_architecture_and_version()
	{
		IReadOnlyList<SetupEdition> e = WindowsSetupUsbPlanner.ParseWimInfo(Win7.Info);
		Assert.Equal(4, e.Count);
		Assert.All(e, x => { Assert.Equal(new Version(6, 1, 7601), x.Version); Assert.Equal(SetupCpu.X64, x.Architecture); });
		Assert.Equal("Windows 7 ULTIMATE", e[3].Name);
	}

	[Theory]
	[InlineData("")]
	[InlineData("no image blocks here")]
	public void An_info_text_without_images_is_invalid_metadata(string info) =>
		Assert.Equal(SetupReason.InvalidMetadata, WindowsSetupUsbPlanner.InspectSetupSource(Files(Win10), info).Error);

	[Fact]
	public void An_image_block_missing_a_field_is_invalid_metadata()
	{
		string broken = "Index: 1\nName: Windows 10 Pro\nArchitecture: x86_64\nMajor Version: 10\nMinor Version: 0\n";   // no Build
		Assert.Equal(SetupReason.InvalidMetadata, WindowsSetupUsbPlanner.InspectSetupSource(Files(Win10), broken).Error);
	}

	[Fact]
	public void Editions_that_disagree_on_architecture_are_invalid_metadata()
	{
		string mixed = InfoBlock(1, "A", "x86_64", 10, 0, 19041) + InfoBlock(2, "B", "x86", 10, 0, 19041);
		Assert.Equal(SetupReason.InvalidMetadata, WindowsSetupUsbPlanner.InspectSetupSource(Files(Win10), mixed).Error);
	}

	[Theory]
	[InlineData("ARM64")]
	[InlineData("ia64")]
	public void Other_architectures_are_refused(string arch) =>
		Assert.Equal(SetupReason.UnsupportedArchitecture,
			WindowsSetupUsbPlanner.InspectSetupSource(Files(Win10), InfoBlock(1, "Windows 11 Pro", arch, 10, 0, 22621)).Error);

	[Theory]
	[InlineData(5, 1, 2600)]    // XP's own version number
	[InlineData(6, 0, 6002)]    // Vista
	[InlineData(6, 2, 9200)]    // Windows 8.0: not in the agreed set
	public void An_unlisted_Windows_version_is_refused(int major, int minor, int build) =>
		Assert.Equal(SetupReason.UnsupportedVersion,
			WindowsSetupUsbPlanner.InspectSetupSource(Files(Win10), InfoBlock(1, "Windows", "x86_64", major, minor, build)).Error);

	[Theory]
	[InlineData("setup.exe")]
	[InlineData("bootmgr")]
	[InlineData(@"boot\BCD")]
	[InlineData(@"boot\bootsect.exe")]
	[InlineData(@"boot\boot.sdi")]
	[InlineData(@"sources\boot.wim")]
	public void A_missing_boot_file_refuses_the_source_before_anything_is_erased(string missing)
	{
		var files = Files(Win10).Where(f => f.Path != missing).ToList();
		SetupPlan plan = WindowsSetupUsbPlanner.BuildSetupPlan(files, Win10.Info, GB16);
		Assert.Equal(SetupVerdict.Refused, plan.Verdict);
		Assert.Equal(SetupReason.MissingBootFiles, plan.Reason);
	}

	[Fact]
	public void Neither_an_install_wim_nor_an_esd_is_a_missing_image_and_both_is_ambiguous()
	{
		var none = Files(Win10).Where(f => f.Path != @"sources\install.wim").ToList();
		Assert.Equal(SetupReason.MissingImage, WindowsSetupUsbPlanner.InspectSetupSource(none, Win10.Info).Error);
		var both = Files(Win10);
		both.Add(new SetupEntry(@"sources\install.esd", 100));
		Assert.Equal(SetupReason.AmbiguousImage, WindowsSetupUsbPlanner.InspectSetupSource(both, Win10.Info).Error);
	}

	[Fact]
	public void An_image_that_is_already_split_is_not_accepted()
	{
		var files = Files(Win10).Where(f => f.Path != @"sources\install.wim").ToList();
		files.Add(new SetupEntry(@"sources\install.wim", 1_000));
		files.Add(new SetupEntry(@"sources\install.swm", 1_000));
		Assert.Equal(SetupReason.AmbiguousImage, WindowsSetupUsbPlanner.InspectSetupSource(files, Win10.Info).Error);
	}

	// ---------- the sums ----------

	[Theory]
	[InlineData(0, 32768, 0)]
	[InlineData(1, 32768, 32768)]
	[InlineData(32768, 32768, 32768)]
	[InlineData(32769, 32768, 65536)]
	public void RoundUp_goes_to_the_next_cluster(long bytes, long unit, long expected) =>
		Assert.Equal(expected, WindowsSetupUsbPlanner.RoundUp(bytes, unit));

	[Fact]
	public void RoundUp_overflow_is_an_error_not_a_wrapped_number() =>
		Assert.Throws<OverflowException>(() => WindowsSetupUsbPlanner.RoundUp(long.MaxValue, 32768));

	[Fact]
	public void Each_file_costs_a_whole_number_of_clusters()
	{
		var small = new[] { new SetupEntry("a.txt", 1), new SetupEntry(@"d\b.txt", 32769) };
		SetupSpace s = WindowsSetupUsbPlanner.EstimateSetupSpace(small, 0, 8_000_000_000L);
		Assert.Equal(32768 + 65536, s.Allocated);
		Assert.Equal(32770, s.Payload);
		Assert.True(s.Required > s.Allocated);
	}

	[Fact]
	public void A_directory_costs_at_least_one_cluster_and_its_parents_count_once()
	{
		long flat = WindowsSetupUsbPlanner.EstimateDirectoryBytes(new[] { new SetupEntry("a.txt", 1) });
		long nested = WindowsSetupUsbPlanner.EstimateDirectoryBytes(new[] { new SetupEntry(@"x\y\a.txt", 1) });
		Assert.Equal(WindowsSetupUsbPlanner.ClusterBytes, flat);              // root only
		Assert.Equal(3 * WindowsSetupUsbPlanner.ClusterBytes, nested);        // root, x and x\y
		long twoFiles = WindowsSetupUsbPlanner.EstimateDirectoryBytes(new[] { new SetupEntry(@"x\y\a.txt", 1), new SetupEntry(@"x\y\b.txt", 1) });
		Assert.Equal(nested, twoFiles);
	}

	[Fact]
	public void Splitting_reserves_room_for_the_parts_growing()
	{
		var files = Files(Win10);
		SetupEntry image = files.Single(f => f.Path == @"sources\install.wim");
		long partition = WindowsSetupUsbPlanner.CalculateFat32PartitionBytes(GB16);
		IReadOnlyList<SetupEntry> split = WindowsSetupUsbPlanner.BuildSetupCopyManifest(files, image, SetupStrategy.Split);
		long withParts = WindowsSetupUsbPlanner.EstimateSetupSpace(split, 2, partition).Overhead;
		long withoutParts = WindowsSetupUsbPlanner.EstimateSetupSpace(split, 0, partition).Overhead;
		Assert.Equal(64L * 1024 * 1024, withParts - withoutParts);
	}

	[Fact]
	public void The_recommendation_is_the_smallest_stick_that_fits_or_nothing()
	{
		Assert.Equal(8, Plan(Win10, GB32).RecommendedGB);
		Assert.Equal(16, Plan(Win11, GB32).RecommendedGB);
		var huge = Files(Win81x64);
		huge.Add(new SetupEntry(@"support\a.bin", 1L << 30));
		for (int i = 0; i < 40; i++) huge.Add(new SetupEntry($@"support\big{i}.bin", 1L << 30));
		Assert.Null(WindowsSetupUsbPlanner.BuildSetupPlan(huge, Win81x64.Info, GB32).RecommendedGB);
	}

	[Theory]
	[InlineData("Supported", "None", "SetupSupported")]
	[InlineData("SupportedBiosOnly", "None", "SetupBiosOnly")]
	[InlineData("NeedsSplit", "None", "SetupNeedsSplit")]
	[InlineData("TooLargeForStick", "None", "SetupTooLarge")]
	[InlineData("Refused", "XpNt5", "SetupRefusedXpNt5")]
	[InlineData("Refused", "OversizedEsd", "SetupRefusedOversizedEsd")]
	[InlineData("Refused", "InvalidFileName", "SetupRefusedInvalidFileName")]
	[InlineData("Refused", "SplitNeedsNewerWindows", "SetupRefusedSplitNeedsNewerWindows")]
	public void Each_verdict_has_its_own_translation_key(string verdictName, string reasonName, string key)
	{
		SetupVerdict verdict = Enum.Parse<SetupVerdict>(verdictName);
		SetupReason reason = Enum.Parse<SetupReason>(reasonName);
		var empty = new SetupSource(null, Array.Empty<SetupEdition>(), SetupFirmware.BiosOnly, reason, null, SetupCpu.Other);
		var plan = new SetupPlan(verdict, reason, empty, SetupStrategy.Copy, new SetupSpace(0, 0, 0, 0, 0, false), 0, null);
		Assert.Equal(key, WindowsSetupUsbPlanner.VerdictKey(plan));
	}

	[Fact]
	public void A_name_FAT32_cannot_hold_refuses_the_source_before_anything_is_erased()
	{
		var files = Files(Win10);
		files.Add(new SetupEntry(@"support\con.txt", 10));
		SetupPlan plan = WindowsSetupUsbPlanner.BuildSetupPlan(files, Win10.Info, GB16);
		Assert.Equal(SetupReason.InvalidFileName, plan.Reason);
	}

	[Fact]
	public void A_big_image_on_Windows_8_1_is_refused_because_split_sets_are_only_trusted_for_10_and_11()
	{
		var files = Files(Win81x64).Where(f => f.Path != @"sources\install.wim").ToList();
		files.Add(new SetupEntry(@"sources\install.wim", 4_500_000_000L));
		SetupPlan plan = WindowsSetupUsbPlanner.BuildSetupPlan(files, Win81x64.Info, GB16);
		Assert.Equal(SetupVerdict.Refused, plan.Verdict);
		Assert.Equal(SetupReason.SplitNeedsNewerWindows, plan.Reason);
	}

	[Fact]
	public void The_planner_touches_no_disk_no_process_and_no_window()
	{
		string src = File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "WindowsSetupUsbPlan.cs"));
		foreach (string banned in new[] { "System.IO", "Process", "System.Windows", "Diskpart", "File.", "Directory.", "bootsect \"", "wimlib-imagex.exe", "ProcessStartInfo" })
			Assert.DoesNotContain(banned, src);
	}
}
