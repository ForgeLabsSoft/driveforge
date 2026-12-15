using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// Regression tests for the pure helpers. Every case marked REGRESSION reproduces a bug that actually shipped —
/// if one of these ever fails again, that exact defect is back.
/// All expected values were measured against the real implementation, not assumed.
/// </summary>
public class PureLogicTests
{
	// ---------------------------------------------------------------- VirtDisk.ParsePhysicalDriveNumber

	/// <summary>
	/// REGRESSION (issue #3) — VHDX export failed on a German Windows: the disk number was read from diskpart's
	/// translated "Associated disk#" line. It now comes from the physical path the Virtual Disk API returns.
	/// </summary>
	[Theory]
	[InlineData(@"\\.\PhysicalDrive0", 0)]
	[InlineData(@"\\.\PhysicalDrive2", 2)]
	[InlineData(@"\\.\PHYSICALDRIVE17", 17)]
	public void ParsePhysicalDriveNumber_ReadsTheNumber(string path, int expected) =>
		Assert.Equal(expected, (int)Mw.CallOn(PhysicalDriveParser(), path));

	[Theory]
	[InlineData("")]
	[InlineData(@"\\.\PhysicalDrive")]
	[InlineData(@"\\.\CdRom1")]
	[InlineData(@"\\.\PhysicalDrive-1")]
	public void ParsePhysicalDriveNumber_RefusesToGuess(string path) =>
		Assert.Throws<InvalidOperationException>(() => Mw.CallOn(PhysicalDriveParser(), path));

	private static MethodInfo PhysicalDriveParser() =>
		typeof(MainWindow).Assembly.GetType("DriveForge.VirtDisk", throwOnError: true)
			.GetMethod("ParsePhysicalDriveNumber", BindingFlags.NonPublic | BindingFlags.Static)
		?? throw new MissingMethodException("VirtDisk.ParsePhysicalDriveNumber not found");

	// ---------------------------------------------------------------- NaturalSortKey

	[Theory]
	[InlineData("22", "00000022")]
	[InlineData("22.1", "00000022.00000001")]
	[InlineData("abc", "abc")]
	[InlineData("", "")]
	[InlineData("v4.2.0", "v00000004.00000002.00000000")]
	public void NaturalSortKey_ZeroPadsDigitRuns(string input, string expected) =>
		Assert.Equal(expected, Mw.Call<string>("NaturalSortKey", input));

	/// <summary>
	/// REGRESSION — "Download an ISO" picked the OLDER Linux Mint release.
	///
	/// The catalog scraper sorted directory names with the trailing '/' still attached. Ordinal comparison puts
	/// '/' (0x2F) AFTER '.' (0x2E), so "22/" sorted after "22.1/" and .Last() returned the base release instead of
	/// the newest point release. The fix trims the slash BEFORE sorting. This test pins both halves: trimmed-first
	/// gives the right answer, and the untrimmed form is still wrong — so nobody "simplifies" the trim back out.
	/// </summary>
	[Fact]
	public void NaturalSortKey_Regression_TrailingSlashMustBeTrimmedBeforeSorting()
	{
		string[] dirs = { "22/", "22.1/" };

		string newestTrimmedFirst = dirs
			.Select(d => d.Trim('/'))
			.OrderBy(d => Mw.Call<string>("NaturalSortKey", d), StringComparer.Ordinal)
			.Last();
		Assert.Equal("22.1", newestTrimmedFirst);

		string newestUntrimmed = dirs
			.OrderBy(d => Mw.Call<string>("NaturalSortKey", d), StringComparer.Ordinal)
			.Last().Trim('/');
		Assert.Equal("22", newestUntrimmed);   // documents the defect: the base release wins
		Assert.NotEqual(newestTrimmedFirst, newestUntrimmed);
	}

	// ---------------------------------------------------------------- FormatDuration

	[Theory]
	[InlineData(0, "00:00:00")]
	[InlineData(5, "00:00:05")]
	[InlineData(5400, "01:30:00")]
	public void FormatDuration_FormatsClock(int seconds, string expected) =>
		Assert.Equal(expected, Mw.Call<string>("FormatDuration", TimeSpan.FromSeconds(seconds)));

	/// <summary>
	/// REGRESSION — elapsed/remaining silently dropped whole days.
	///
	/// `hh\:mm\:ss` renders the hours COMPONENT (0-23), not total hours, so a 30-hour multi-pass wipe displayed
	/// "06:00:00" and the elapsed clock wrapped to zero every 24 h. Reachable with a 7-pass wipe on a large HDD.
	/// </summary>
	[Theory]
	[InlineData(30, "1.06:00:00")]
	[InlineData(200, "8.08:00:00")]
	public void FormatDuration_Regression_KeepsDaysPast24h(int hours, string expected) =>
		Assert.Equal(expected, Mw.Call<string>("FormatDuration", TimeSpan.FromHours(hours)));

	[Fact]
	public void FormatDuration_ClampsNegativeToZero() =>
		Assert.Equal("00:00:00", Mw.Call<string>("FormatDuration", TimeSpan.FromSeconds(-5)));

	// ---------------------------------------------------------------- FormatBytes

	[Theory]
	[InlineData(0L, "0.0 B")]
	[InlineData(1023L, "1023.0 B")]
	[InlineData(1024L, "1.0 KB")]
	[InlineData(1048576L, "1.0 MB")]
	[InlineData(1073741824L, "1.0 GB")]
	[InlineData(512110190592L, "476.9 GB")]   // the 512 GB SSD used in hardware testing
	public void FormatBytes_ScalesUnits(long bytes, string expected) =>
		Assert.Equal(expected, Mw.Call<string>("FormatBytes", bytes));

	// ---------------------------------------------------------------- ExtractJsonPayload

	[Theory]
	[InlineData("[{\"a\":1}]", "[{\"a\":1}]")]
	[InlineData("{\"a\":1}", "{\"a\":1}")]                       // single object, not an array
	[InlineData("WARNING: noisy line\n[{\"a\":1}]", "[{\"a\":1}]")] // skips a pre-JSON warning
	public void ExtractJsonPayload_FindsPayload(string raw, string expected) =>
		Assert.Equal(expected, Mw.Call<string>("ExtractJsonPayload", raw));

	/// <summary>
	/// REGRESSION — "0 disks, Ready, no error" on a machine that could not enumerate disks at all.
	///
	/// PowerShell exits 0 when a cmdlet in a NON-final statement is missing, so on WinPE without StorageWMI
	/// `Get-Disk` failed non-terminatingly, nothing reached stdout, and this helper returned its "[]" sentinel.
	/// The caller could not tell that apart from a genuine empty result and reported a perfectly successful scan.
	/// GetDisksAsync now distinguishes the two by ALSO checking the raw output — this pins the sentinel behaviour
	/// that check depends on.
	/// </summary>
	[Theory]
	[InlineData("")]
	[InlineData("Get-Disk : The term 'Get-Disk' is not recognized...")]
	[InlineData("null")]
	public void ExtractJsonPayload_Regression_ReturnsSentinelWhenNoJson(string raw) =>
		Assert.Equal("[]", Mw.Call<string>("ExtractJsonPayload", raw));

	// ---------------------------------------------------------------- Crc32 (GPT headers)

	/// <summary>
	/// Known-answer test. This is CRC-32/ISO-HDLC (the zlib/PNG/GPT variant); its documented check value for the
	/// ASCII string "123456789" is 0xCBF43926. GPT header and partition-entry CRCs are computed with this — a wrong
	/// CRC makes a disk unbootable and makes the partition-table backup unrestorable, so it is worth pinning exactly.
	/// </summary>
	[Fact]
	public void Crc32_MatchesIsoHdlcCheckValue() =>
		Assert.Equal(0xCBF43926u, Mw.Call<uint>("Crc32", Encoding.ASCII.GetBytes("123456789"), 0, 9));

	[Fact]
	public void Crc32_EmptyRangeIsZero() =>
		Assert.Equal(0u, Mw.Call<uint>("Crc32", new byte[8], 0, 0));

	[Fact]
	public void Crc32_HonoursOffsetAndLength()
	{
		byte[] padded = new byte[] { 0xFF, 0xFF }.Concat(Encoding.ASCII.GetBytes("123456789")).Concat(new byte[] { 0xFF }).ToArray();
		Assert.Equal(0xCBF43926u, Mw.Call<uint>("Crc32", padded, 2, 9));
	}

	// ---------------------------------------------------------------- GPT header round-trip

	/// <summary>
	/// FixGptHeaderCrc must produce a header that VerifyGptHeader accepts. This pairing is what makes the
	/// partition-table backup written before a GPT partition move actually restorable — a stale CRC there means the
	/// backup fails its own self-check exactly when someone needs it.
	/// </summary>
	[Fact]
	public void GptHeader_FixThenVerify_RoundTrips()
	{
		byte[] entries = new byte[128 * 128];
		new Random(1234).NextBytes(entries);

		byte[] header = new byte[512];
		Encoding.ASCII.GetBytes("EFI PART").CopyTo(header, 0);       // signature
		Mw.Call("WriteUInt32", header, 8, 0x00010000u);              // revision 1.0
		Mw.Call("WriteUInt32", header, 12, 92u);                     // header size
		Mw.Call("WriteInt64", header, 24, 1L);                       // MyLBA
		Mw.Call("WriteUInt32", header, 80, 128u);                    // NumberOfPartitionEntries
		Mw.Call("WriteUInt32", header, 84, 128u);                    // SizeOfPartitionEntry

		Assert.False(Mw.Call<bool>("VerifyGptHeader", header, entries, 92));  // CRCs not written yet
		Mw.Call("FixGptHeaderCrc", header, entries, 92);
		Assert.True(Mw.Call<bool>("VerifyGptHeader", header, entries, 92));

		entries[0] ^= 0xFF;                                          // corrupt one entry byte
		Assert.False(Mw.Call<bool>("VerifyGptHeader", header, entries, 92));
	}

	// ---------------------------------------------------------------- Health verdict

	/// <summary>
	/// REGRESSION — a failed drive was reported as healthy.
	///
	/// The gate used to be a substring test, and "Unhealthy" CONTAINS "healthy" — so the one status that means the
	/// media has failed read as fine. Any implementation that reintroduces a naive Contains fails this.
	/// </summary>
	[Theory]
	[InlineData("Healthy", true)]
	[InlineData("OK", true)]
	[InlineData("Unhealthy", false)]
	[InlineData("Warning", false)]
	[InlineData("", false)]
	[InlineData(null, false)]
	public void IsHealthy_Regression_UnhealthyIsNotHealthy(string? status, bool expected) =>
		Assert.Equal(expected, Mw.Call<bool>("IsHealthy", status));

	// ---------------------------------------------------------------- Process-argument quoting

	[Theory]
	[InlineData("plain", "\"plain\"")]
	[InlineData("has space", "\"has space\"")]
	[InlineData("", "\"\"")]
	public void QuoteArgument_AlwaysQuotes(string input, string expected) =>
		Assert.Equal(expected, Mw.Call<string>("QuoteArgument", input));

	/// <summary>
	/// Command-line injection guard: a path containing a quote, or ending in a backslash, must not be able to break
	/// out of its argument. These arguments reach diskpart/dism/wimlib, which act on whole disks.
	/// </summary>
	[Theory]
	[InlineData("quote\"inside", "\"quote\\\"inside\"")]
	[InlineData("trail\\", "\"trail\\\\\"")]
	public void QuoteArgument_EscapesQuotesAndTrailingBackslash(string input, string expected) =>
		Assert.Equal(expected, Mw.Call<string>("QuoteArgument", input));

	// ---------------------------------------------------------------- Misc pure helpers

	[Theory]
	[InlineData((byte)0x07, "NTFS/exFAT")]
	[InlineData((byte)0x0B, "FAT32")]
	[InlineData((byte)0xEE, "type 0xEE")]
	public void PartTypeName_NamesKnownTypes(byte type, string expected) =>
		Assert.Equal(expected, Mw.Call<string>("PartTypeName", type));

	[Theory]
	[InlineData("1024", "MiB", 1.0)]
	[InlineData("2", "GiB", 2.0)]
	[InlineData("512", "MiB", 0.5)]
	public void ConvertToGiB_Converts(string value, string unit, double expected) =>
		Assert.Equal(expected, Mw.Call<double>("ConvertToGiB", value, unit), 6);

	/// <summary>
	/// Progress parsing must be culture-invariant. A comma-decimal locale (ro-RO, de-DE) previously broke the
	/// speed/ETA readout entirely; this pins the invariant parse.
	/// </summary>
	[Fact]
	public void ConvertToGiB_IsCultureInvariant()
	{
		var prior = System.Globalization.CultureInfo.CurrentCulture;
		try
		{
			System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("ro-RO");
			Assert.Equal(1.5, Mw.Call<double>("ConvertToGiB", "1536", "MiB"), 6);
		}
		finally { System.Globalization.CultureInfo.CurrentCulture = prior; }
	}

	[Theory]
	[InlineData("abc", true)]
	[InlineData("ABC123 -_", true)]
	[InlineData("café", false)]
	[InlineData("日本", false)]
	public void IsPureAscii_DetectsNonAscii(string s, bool expected) =>
		Assert.Equal(expected, Mw.Call<bool>("IsPureAscii", s));

	/// <summary>
	/// Recovered files are written using names taken from a damaged filesystem. A name like "CON" or "COM1" is a
	/// reserved DOS device and cannot be created on Windows — recovery must rename rather than fail or, worse,
	/// write to the device.
	/// </summary>
	[Theory]
	[InlineData("CON")]
	[InlineData("com1")]
	[InlineData("AUX")]
	[InlineData("NUL")]
	public void MakeNonReservedFileName_RewritesReservedDeviceNames(string name) =>
		Assert.NotEqual(name, Mw.Call<string>("MakeNonReservedFileName", name));

	[Theory]
	[InlineData("normal.txt")]
	[InlineData("console.log")]   // merely CONTAINS a device name — must be left alone
	public void MakeNonReservedFileName_LeavesOrdinaryNames(string name) =>
		Assert.Equal(name, Mw.Call<string>("MakeNonReservedFileName", name));

	/// <summary>
	/// Path-traversal guard: a filename harvested from a damaged filesystem must never be able to escape the
	/// recovery output folder.
	/// </summary>
	[Theory]
	[InlineData("..\\..\\Windows\\System32")]
	[InlineData("C:\\Windows")]
	[InlineData("/etc/passwd")]
	public void SanitizeRelativeDir_NeverEscapesTheOutputFolder(string input)
	{
		string result = Mw.Call<string>("SanitizeRelativeDir", input);
		Assert.DoesNotContain("..", result);
		Assert.False(System.IO.Path.IsPathRooted(result), $"'{result}' is rooted — it would escape the output folder");
	}

	// ------------------------------------------------- DiskItem.IsLikelyUsbOrExternal

	// The disk pickers are sorted so the DEFAULT selection is a drive it is safe to erase, and this property is
	// what decides. Reached by reflection because DiskItem is a private nested record - see Mw's note on why the
	// production code is not widened for tests.
	private static bool IsExternal(string friendlyName, string busType)
	{
		Type t = typeof(DriveForge.MainWindow).GetNestedType("DiskItem",
			System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
			?? throw new MissingMemberException("MainWindow.DiskItem not found");
		object disk = Activator.CreateInstance(t, 0, friendlyName, busType, "SSD", "Healthy", "Online",
			1_000_000_000L, "GPT", false, new System.Collections.Generic.List<char>())!;
		return (bool)t.GetProperty("IsLikelyUsbOrExternal")!.GetValue(disk)!;
	}

	/// <summary>
	/// REGRESSION: the machine's own internal drive must never rank as "external".
	///
	/// The test used to answer yes for anything on SATA and for any model name containing "SSD" - which is how
	/// internal drives describe themselves. On the machine this was found on, that put the internal 954 GB NVMe
	/// at the top of the list and pre-selected it for Create Windows USB, Clone, Restore, Format and Wipe.
	/// </summary>
	[Theory]
	[InlineData("INTEL SSDPEKNU010TZ", "NVMe", false)]          // the measured case
	[InlineData("Samsung SSD 970 EVO Plus", "NVMe", false)]
	[InlineData("CT500MX500SSD1", "SATA", false)]
	[InlineData("WDC WDS100T2B0A", "SATA", false)]
	[InlineData("Msft Virtual Disk", "File Backed Virtual", false)]
	[InlineData("SanDisk Extreme 55DD", "USB", true)]
	[InlineData("SSK Port able SSD 256", "USB", true)]
	[InlineData("Generic MassStorageClass", "SD", true)]
	[InlineData("WD My Passport 25E2", "USB", true)]
	[InlineData("Seagate External Drive", "SATA", true)]        // the name says so for itself
	public void IsLikelyUsbOrExternal_OnlyCountsDrivesAttachedByCable(string name, string bus, bool expected) =>
		Assert.Equal(expected, IsExternal(name, bus));

	// ---------------------------------------------------------------- the clean sweep's reach

	/// <summary>
	/// REGRESSION (reported from the field, reproduced on this machine): closing DriveForge after cleaning
	/// traces raised "Dll was not found." out of a mixed-mode module's CRT teardown.
	///
	/// The release exe is PublishSingleFile + IncludeNativeLibrariesForSelfExtract, so at startup it unpacks its
	/// native libraries into %TEMP%\.net\&lt;app&gt;\&lt;hash&gt;\ and RUNS them from there - and the
	/// "Temporary files" category walks Path.GetTempPath() recursively. Measured on the published build: 12 of
	/// the 15 extracted files were deletable under the live process, vcruntime140_cor3.dll among them, and the
	/// crash log that followed matched the user's byte for byte.
	///
	/// Both guards are measured here, because they fire on different paths: the extraction base is normally
	/// reached as a CHILD of the temp folder (the reported case), while a direct call on the base itself is the
	/// other way in. A test that only did one of them would leave the reported path uncovered.
	/// </summary>
	[Fact]
	public void TheCleanSweepDoesNotCarryOffARunningProgramsOwnCode()
	{
		string temp = Path.GetTempPath();
		string baza = Path.Combine(temp, ".net");   // the single-file extraction base
		string tag = "dftest-" + Guid.NewGuid().ToString("N");
		string inCod = Path.Combine(baza, tag);       // stands in for a running app's unpacked code
		string inGunoi = Path.Combine(temp, tag);     // ordinary temp rubbish, fair game
		string fCod = Path.Combine(inCod, "vcruntime140_cor3.dll");
		// A file sitting DIRECTLY in the base. Without it the descent guard hides whether the entry guard
		// exists at all: the base holds only sub-folders, and those are skipped on the way down anyway -
		// so "nothing came back" would be true either way. Measured with a mutation, not assumed.
		string fInBaza = Path.Combine(baza, tag + ".probe");
		string fGunoi = Path.Combine(inGunoi, "leftover.tmp");
		try
		{
			Directory.CreateDirectory(inCod);
			Directory.CreateDirectory(inGunoi);
			File.WriteAllText(fCod, "x");
			File.WriteAllText(fGunoi, "x");
			File.WriteAllText(fInBaza, "x");

			// The sweep, exactly as the Temp category runs it.
			var swept = new HashSet<string>(
				Mw.Call<IEnumerable<string>>("SafeFiles", temp, "*", true, true), StringComparer.OrdinalIgnoreCase);

			Assert.True(swept.Contains(fGunoi),
				"The sweep no longer picks up ordinary temp files, so this test is proving nothing. "
					+ "Re-read it rather than leaving it passing over a scope that has moved.");
			Assert.False(swept.Contains(fCod),
				$"The clean sweep still reaches into {baza} - the folder a single-file .NET app unpacks itself "
					+ "into and runs from. Deleting that under a live process is what made a user's DriveForge throw "
					+ "DllNotFoundException on exit, and it would do the same to any other single-file app running.");

			// And the other way in: handed the base directly, it must refuse to enumerate it at all.
			var direct = new HashSet<string>(
				Mw.Call<IEnumerable<string>>("SafeFiles", baza, "*", true, true), StringComparer.OrdinalIgnoreCase);
			Assert.False(direct.Contains(fInBaza),
				$"Called straight on {baza}, the sweep handed back a file lying in it - the entry guard is missing, "
					+ "so any category naming that folder itself would empty a running app's code.");
		}
		finally
		{
			try { Directory.Delete(inCod, true); } catch { }
			try { Directory.Delete(inGunoi, true); } catch { }
			try { File.Delete(fInBaza); } catch { }
		}
	}

	// ---------------------------------------------------------------- the disk-space analyzer

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr sec);

	/// <summary>
	/// Runs the analyzer's REAL scan engine over a folder and hands back what it found.
	///
	/// AnalyzeScanCore is an instance method (it reads the stop flag), so <see cref="Mw"/> - which only reaches
	/// static members - cannot call it. An uninitialized MainWindow is enough and needs no UI thread: the core
	/// touches no control and no dispatcher, only static helpers and that one bool, which defaults to false.
	/// </summary>
	private static (int Files, long Total, int RedundantCount, long RedundantBytes, List<(int Group, string Path)> Dupes) Scan(string root)
	{
		var mw = (MainWindow)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
		GC.SuppressFinalize(mw);
		MethodInfo mi = typeof(MainWindow).GetMethod("AnalyzeScanCore", BindingFlags.NonPublic | BindingFlags.Instance)
			?? throw new MissingMethodException("MainWindow.AnalyzeScanCore (private instance) not found");
		object res = mi.Invoke(mw, new object[] { root, new Progress<string>(_ => { }), new Progress<double>(_ => { }) })!;
		Type t = res.GetType();
		object Fld(string n) => t.GetField(n)!.GetValue(res)!;
		var dupes = new List<(int, string)>();
		foreach (object d in (System.Collections.IEnumerable)Fld("Dupes"))
		{
			Type dt = d.GetType();
			dupes.Add(((int)dt.GetProperty("Group")!.GetValue(d)!, (string)dt.GetProperty("FullPath")!.GetValue(d)!));
		}
		return ((int)Fld("FileCount"), (long)Fld("TotalSize"), (int)Fld("RedundantCount"), (long)Fld("RedundantBytes"), dupes);
	}

	private static void Bytes(string path, byte b, int n)
	{
		var buf = new byte[n];
		for (int i = 0; i < n; i++) buf[i] = b;
		File.WriteAllBytes(path, buf);
	}

	/// <summary>
	/// REGRESSION - the duplicate finder offered a hard-linked pair as "2 copies" and added the whole file size
	/// to the reclaimable total. Deleting either name frees nothing: the bytes are held by the name that stays.
	/// Measured on a real tree - 28,675 reclaimable claimed where 16,387 was the truth.
	/// </summary>
	[Fact]
	public void TwoNamesForOneFileAreNotOfferedAsTwoCopies()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-an-" + Guid.NewGuid().ToString("N")[..8]);
		try
		{
			Directory.CreateDirectory(Path.Combine(root, "a"));
			Directory.CreateDirectory(Path.Combine(root, "b"));
			// Two genuine copies - the positive control. If these stop being found the rest proves nothing.
			string c1 = Path.Combine(root, "a", "copie.bin"), c2 = Path.Combine(root, "b", "copie.bin");
			Bytes(c1, 0x41, 8192);
			File.Copy(c1, c2);
			// One file, two names.
			string l1 = Path.Combine(root, "legatura1.bin"), l2 = Path.Combine(root, "legatura2.bin");
			Bytes(l1, 0x5A, 12288);
			bool linked = CreateHardLinkW(l2, l1, IntPtr.Zero);
			Assert.True(linked, $"Could not create a hard link in {Path.GetTempPath()} (Win32 {Marshal.GetLastWin32Error()}). "
				+ "This test measures nothing without one - it needs an NTFS temp folder.");

			var scan = Scan(root);

			var real = scan.Dupes.Where(d => d.Path.Equals(c1, StringComparison.OrdinalIgnoreCase)
				|| d.Path.Equals(c2, StringComparison.OrdinalIgnoreCase)).ToList();
			Assert.True(real.Count == 2 && real[0].Group == real[1].Group,
				"The two genuine copies are no longer reported as one duplicate set, so this test is proving "
				+ "nothing about hard links. Re-read it rather than leaving it passing over a scope that has moved.");

			Assert.DoesNotContain(scan.Dupes, d => d.Path.Equals(l1, StringComparison.OrdinalIgnoreCase)
				|| d.Path.Equals(l2, StringComparison.OrdinalIgnoreCase));
			Assert.True(scan.RedundantBytes == 8192,
				$"The analyzer says {scan.RedundantBytes} bytes are reclaimable; only 8192 are. Two names for one "
				+ "file were counted as a second copy, and deleting one of them frees nothing at all.");
			Assert.True(scan.RedundantCount == 1, $"Expected 1 extra copy, the analyzer counted {scan.RedundantCount}.");
		}
		finally { try { Directory.Delete(root, true); } catch { } }
	}

	/// <summary>
	/// The funnel (same size -> same head+tail -> same SHA-256) must separate files that only LOOK alike, find
	/// the tiny ones, ignore the empty ones, and never walk through a junction. All five measured together on
	/// one real tree, because they are one promise: a row in that grid is a file you can delete.
	/// </summary>
	[Fact]
	public void TheDuplicateFunnelOnlyGroupsFilesThatReallyMatch()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-an-" + Guid.NewGuid().ToString("N")[..8]);
		string outside = Path.Combine(Path.GetTempPath(), "df-afara-" + Guid.NewGuid().ToString("N")[..8]);
		string junction = Path.Combine(root, "jonctiune");
		try
		{
			Directory.CreateDirectory(root);
			Directory.CreateDirectory(outside);
			// Same size, same first 16KB AND same last 16KB, different in the middle: only a FULL hash can tell
			// these apart, so this is what stops the cheap pre-filter from being trusted as an answer.
			foreach ((string name, byte mid) in new[] { ("mijloc-A.bin", (byte)0x41), ("mijloc-B.bin", (byte)0x42) })
			{
				var buf = new byte[40960];
				for (int i = 16384; i < 16384 + 8192; i++) buf[i] = mid;
				File.WriteAllBytes(Path.Combine(root, name), buf);
			}
			Bytes(Path.Combine(root, "egal1.bin"), 0x01, 5000);   // same size, different from the first byte
			Bytes(Path.Combine(root, "egal2.bin"), 0x02, 5000);
			File.WriteAllText(Path.Combine(root, "mic1.txt"), "abc");  // 3 bytes - the floor is 1, so these count
			File.WriteAllText(Path.Combine(root, "mic2.txt"), "abc");
			File.WriteAllBytes(Path.Combine(root, "gol1.dat"), Array.Empty<byte>());
			File.WriteAllBytes(Path.Combine(root, "gol2.dat"), Array.Empty<byte>());
			// A junction holding a third copy: walking into it would double-count files that are not in this tree.
			File.WriteAllText(Path.Combine(outside, "mic3.txt"), "abc");
			var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
				$"/c mklink /J \"{junction}\" \"{outside}\"") { UseShellExecute = false, CreateNoWindow = true });
			mk!.WaitForExit();
			Assert.True(Directory.Exists(junction), "Could not create the junction, so the walk is unmeasured here.");

			var scan = Scan(root);
			var paths = scan.Dupes.Select(d => Path.GetFileName(d.Path)).ToList();

			Assert.True(paths.Count(p => p == "mic1.txt" || p == "mic2.txt") == 2,
				"The two 3-byte duplicates were not found, so nothing below is being measured. The size floor is 1 "
				+ "byte on purpose: a tiny file is still a duplicate.");
			Assert.DoesNotContain("mijloc-A.bin", paths);
			Assert.DoesNotContain("mijloc-B.bin", paths);
			Assert.DoesNotContain("egal1.bin", paths);
			Assert.DoesNotContain("egal2.bin", paths);
			Assert.DoesNotContain("gol1.dat", paths);
			Assert.DoesNotContain("mic3.txt", paths);
			Assert.True(scan.Files == 8, $"Expected the 8 files of this tree, the scan counted {scan.Files} - "
				+ "a junction is a door into another folder, not part of this one.");
		}
		finally
		{
			try { Directory.Delete(junction); } catch { }
			try { Directory.Delete(root, true); } catch { }
			try { Directory.Delete(outside, true); } catch { }
		}
	}

	/// <summary>
	/// REGRESSION - the scheduled clone decided "is this my drive?" with a flat ±1 GiB window, so a 32 MB disk
	/// answered for a 1 GB one and the unattended run took it as its target. Measured on hardware: the offer and
	/// the headless run both landed on a 32 MB virtual disk that belonged to something else entirely.
	/// </summary>
	[Theory]
	// the measured case: 32 MB is not a 1 GB drive, however generous you are feeling
	[InlineData(33554432L, 1073741824L, false)]
	// the same drive, reported by the same API - this has to keep working
	[InlineData(1073741824L, 1073741824L, true)]
	// a terabyte drive may report a little differently; 64 MiB of slack is the most it ever gets
	[InlineData(1000204886016L - 64L * 1024 * 1024, 1000204886016L, true)]
	[InlineData(1000204886016L - 100L * 1024 * 1024, 1000204886016L, false)]
	// half a gigabyte apart is two different drives, not reporting jitter
	[InlineData(1610612736L, 1073741824L, false)]
	// an old schedule that recorded no size at all: nothing to compare against, so the name has to carry it
	[InlineData(12345L, 0L, true)]
	public void AScheduledCloneOnlyRecognisesADriveOfTheRecordedSize(long actual, long recorded, bool expected) =>
		Assert.Equal(expected, Mw.Call<bool>("ScheduledSizeMatches", actual, recorded));

	/// <summary>
	/// REGRESSION - Undo matched a bin item by folder and displayed name only. With extensions hidden (the Windows
	/// default) photo.jpg and photo.png are both shown as "photo", so asking for the first restored the second.
	/// </summary>
	[Theory]
	[InlineData(@"C:\d\photo.jpg", @"C:\d", "photo", @"C:\$Recycle.Bin\S-1\$RAB12CD.jpg", true)]
	[InlineData(@"C:\d\photo.jpg", @"C:\d", "photo.jpg", @"C:\$Recycle.Bin\S-1\$RAB12CD.JPG", true)]
	[InlineData(@"C:\d\photo.jpg", @"C:\d", "photo", @"C:\$Recycle.Bin\S-1\$RAB12CD.png", false)]
	[InlineData(@"C:\d\notes.txt", @"C:\d", "notes.txt", @"C:\$Recycle.Bin\S-1\$RAB12CD.bak", false)]
	[InlineData(@"C:\d\README", @"C:\d", "README", @"C:\$Recycle.Bin\S-1\$RAB12CD", true)]
	[InlineData(@"C:\d\README", @"C:\d", "README", @"C:\$Recycle.Bin\S-1\$RAB12CD.md", false)]
	[InlineData(@"C:\d\photo.jpg", @"C:\other", "photo", @"C:\$Recycle.Bin\S-1\$RAB12CD.jpg", false)]
	[InlineData(@"C:\d\photo.jpg", @"c:\D", "PHOTO", @"C:\$Recycle.Bin\S-1\$RAB12CD.jpg", true)]
	public void UndoOnlyAcceptsACopyOfTheFileItDeleted(string wanted, string folder, string shown, string stored, bool expected) =>
		Assert.Equal(expected, Mw.Call<bool>("IsRecycledCopyOf", wanted, folder, shown, stored));

	/// <summary>
	/// REGRESSION - PowerShell hands over the encryption percentage with a dot ("45.5") and it was parsed with the
	/// Windows culture. Where the dot groups thousands (Romanian, German) the log said 455%.
	/// </summary>
	[Theory]
	[InlineData("en-US", "45.5", "45.5%")]
	[InlineData("ro-RO", "45.5", "45.5%")]
	[InlineData("de-DE", " 45.5\r\n", "45.5%")]
	[InlineData("fr-FR", "100", "100%")]
	[InlineData("ro-RO", "0", "0%")]
	[InlineData("ro-RO", "", "")]
	[InlineData("ro-RO", "n/a", "")]
	public void TheEncryptionPercentageIsReadTheSameInEveryCulture(string culture, string raw, string expected)
	{
		var before = System.Globalization.CultureInfo.CurrentCulture;
		try
		{
			System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
			Assert.Equal(expected, Mw.Call<string>("FormatEncryptionPercentage", raw));
		}
		finally { System.Globalization.CultureInfo.CurrentCulture = before; }
	}

	/// <summary>
	/// REGRESSION - the fast clone engine created folders bare, so ProgramData, AppData and the compatibility
	/// junctions (All Users, Documents and Settings...) showed up in Explorer on the copy. Reported from a booted clone.
	/// </summary>
	[Theory]
	[InlineData(0x0002u, FileAttributes.Hidden)]
	[InlineData(0x0006u, FileAttributes.Hidden | FileAttributes.System)]
	[InlineData(0x2007u, FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed)]
	// the directory and reparse bits of the source record are not settable, and "temporary" is refused on a folder
	[InlineData(0x10000502u, FileAttributes.Hidden)]
	[InlineData(0x0000u, (FileAttributes)0)]
	public void AClonedFolderGetsTheSourceAttributes(uint source, FileAttributes expected)
	{
		string dir = Path.Combine(Path.GetTempPath(), "df-attr-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			Assert.True(Mw.Call<bool>("ApplyCloneAttributes", dir, source));
			Assert.Equal(FileAttributes.Directory | expected, File.GetAttributes(dir));
		}
		finally { File.SetAttributes(dir, FileAttributes.Directory); Directory.Delete(dir); }
	}

	/// <summary>
	/// The attributes belong to the junction, never to what it points at: on a clone, "All Users" points at a path
	/// that resolves to the live PC's C:\ProgramData.
	/// </summary>
	[Fact]
	public void AttributesOnAClonedJunctionStayOnTheJunction()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-link-" + Guid.NewGuid().ToString("N"));
		string target = Path.Combine(root, "target"), link = Path.Combine(root, "link");
		Directory.CreateDirectory(target);
		try
		{
			using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
				Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/c mklink /J \"{link}\" \"{target}\"")
				{ UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
				mk.WaitForExit();
			Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint), "no junction was created");

			Assert.True(Mw.Call<bool>("ApplyCloneAttributes", link, 0x0406u));

			Assert.Equal(FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
				File.GetAttributes(link));
			Assert.Equal(FileAttributes.Directory, File.GetAttributes(target));
		}
		finally
		{
			if (Directory.Exists(link)) { File.SetAttributes(link, FileAttributes.Directory); Directory.Delete(link); }
			Directory.Delete(root, true);
		}
	}

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool GetKernelObjectSecurity(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint info, byte[] sd, int length, out int needed);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

	/// <summary>The DACL of the object itself: a reparse point is opened, never followed.</summary>
	private static string OwnDacl(string path)
	{
		using var h = CreateFileW(path, 0x20000 /*READ_CONTROL*/, 7, IntPtr.Zero, 3, 0x02200000 /*BACKUP_SEMANTICS|OPEN_REPARSE_POINT*/, IntPtr.Zero);
		Assert.False(h.IsInvalid, "cannot open " + path);
		var sd = new byte[8192];
		Assert.True(GetKernelObjectSecurity(h, 4 /*DACL*/, sd, sd.Length, out _));
		return new System.Security.AccessControl.RawSecurityDescriptor(sd, 0)
			.GetSddlForm(System.Security.AccessControl.AccessControlSections.Access);
	}

	private static byte[] DenyListingDescriptor()
	{
		string me = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
		var raw = new System.Security.AccessControl.RawSecurityDescriptor($"D:P(D;;0x1;;;WD)(A;;FA;;;{me})(A;;FA;;;SY)");
		var bytes = new byte[raw.BinaryLength];
		raw.GetBinaryForm(bytes, 0);
		return bytes;
	}

	/// <summary>
	/// The compatibility junctions of Windows refuse listing. The clone skipped their permissions altogether, because
	/// setting them by path would have rewritten the folder they point at.
	/// </summary>
	[Fact]
	public void PermissionsOnAClonedJunctionStayOnTheJunction()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-acl-" + Guid.NewGuid().ToString("N"));
		string target = Path.Combine(root, "target"), link = Path.Combine(root, "link"), child = Path.Combine(target, "child");
		Directory.CreateDirectory(child);
		try
		{
			using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
				Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/c mklink /J \"{link}\" \"{target}\"")
				{ UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
				mk.WaitForExit();
			string targetBefore = OwnDacl(target), childBefore = OwnDacl(child);

			Assert.True(Mw.Call<bool>("ApplyLinkSecurity", link, DenyListingDescriptor()));

			string onLink = OwnDacl(link);
			Assert.StartsWith("D:P", onLink);
			Assert.Contains("(D;;CC;;;WD)", onLink);
			Assert.Equal(targetBefore, OwnDacl(target));
			Assert.Equal(childBefore, OwnDacl(child));
		}
		finally
		{
			if (Directory.Exists(link)) Directory.Delete(link);
			Directory.Delete(root, true);
		}
	}

	/// <summary>A link that could not be recreated leaves a plain folder there. It must not inherit a link's lock.</summary>
	[Fact]
	public void LinkPermissionsAreRefusedOnAnythingThatIsNotALink()
	{
		string dir = Path.Combine(Path.GetTempPath(), "df-acl-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		try
		{
			string before = OwnDacl(dir);
			Assert.False(Mw.Call<bool>("ApplyLinkSecurity", dir, DenyListingDescriptor()));
			Assert.Equal(before, OwnDacl(dir));
		}
		finally { Directory.Delete(dir); }
	}

	/// <summary>
	/// Which disks a portable clone must find offline. SanPolicy only governs disks Windows has not met, and a clone
	/// remembers the source PC's disks, so they came up online. Anything doubtful is left alone: marking the
	/// clone's own disk would be far worse than marking nothing.
	/// </summary>
	[Theory]
	[InlineData("TARGET|1\r\n0|NVMe|SCSI\\DISK&VEN_NVME&PROD_X\\5&AB&0&000000\r\n1|USB|SCSI\\DISK&VEN_SANDISK\\6&CD&0&000000", "SCSI\\DISK&VEN_NVME&PROD_X\\5&AB&0&000000")]
	[InlineData("TARGET|2\n0|SATA|SCSI\\DISK&VEN_A\\1\n1|RAID|SCSI\\DISK&VEN_B\\2\n2|SATA|SCSI\\DISK&VEN_C\\3\n3|SAS|SCSI\\DISK&VEN_D\\4", "SCSI\\DISK&VEN_A\\1;SCSI\\DISK&VEN_B\\2;SCSI\\DISK&VEN_D\\4")]
	// USB, virtual, SD and unknown buses are never touched
	[InlineData("TARGET|9\n0|USB|USBSTOR\\DISK&VEN_A\\1\n1|File Backed Virtual|SCSI\\DISK&VEN_MSFT\\2\n2|SD|SD\\DISK\\3\n3|Unknown|SCSI\\DISK&VEN_E\\4", "")]
	// without knowing which disk is the clone, nothing is marked
	[InlineData("0|NVMe|SCSI\\DISK&VEN_A\\1", "")]
	[InlineData("TARGET|\n0|NVMe|SCSI\\DISK&VEN_A\\1", "")]
	// no id, a malformed id, or one that could break out of the command line
	[InlineData("TARGET|9\n0|NVMe|\n1|NVMe|SCSI\n2|NVMe|SCSI\\DISK\\..\\..\n3|NVMe|SCSI\\DISK\\a\" /f", "")]
	public void OnlyTheSourcePcsInternalDisksAreKeptOffline(string listing, string expected) =>
		Assert.Equal(expected, string.Join(";", Mw.Call<List<string>>("HostInternalDiskIds", listing)));
}
