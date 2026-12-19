using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// Synthetic damaged MFT data against the NTFS parser. Recovery runs on volumes that are already damaged, so each case here
/// is a record a bad sector could leave behind; none may crash the scan, read outside its attribute, or invent data.
/// </summary>
public sealed class NtfsParserBoundsTests
{
	private const BindingFlags All = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

	private static T Static<T>(string name, params object[] args) =>
		(T)typeof(MainWindow).GetMethod(name, All)!.Invoke(null, args)!;

	// ---- a minimal 1024-byte FILE record with a $FILE_NAME and an unnamed resident $DATA --------------------------------
	private static byte[] MakeRecord(string name, byte[]? data, int nameAttrLen = -1, int dataAttrLen = -1, int dataValueLen = -1)
	{
		var r = new byte[1024];
		Encoding.ASCII.GetBytes("FILE").CopyTo(r, 0);
		BitConverter.GetBytes((ushort)0x38).CopyTo(r, 0x14);          // first attribute at 0x38
		int pos = 0x38;

		// $FILE_NAME (0x30), resident
		byte[] nm = Encoding.Unicode.GetBytes(name);
		int fnValueLen = 0x42 + nm.Length;
		int fnLen = (0x18 + fnValueLen + 7) & ~7;
		BitConverter.GetBytes(0x30u).CopyTo(r, pos);
		BitConverter.GetBytes(nameAttrLen >= 0 ? nameAttrLen : fnLen).CopyTo(r, pos + 4);
		BitConverter.GetBytes(fnValueLen).CopyTo(r, pos + 0x10);
		BitConverter.GetBytes((ushort)0x18).CopyTo(r, pos + 0x14);
		int c = pos + 0x18;
		BitConverter.GetBytes(5L).CopyTo(r, c);                         // parent = root
		r[c + 0x40] = (byte)name.Length; r[c + 0x41] = 1;                // Win32 namespace
		nm.CopyTo(r, c + 0x42);
		pos += fnLen;

		if (data != null)
		{
			int dLen = (0x18 + data.Length + 7) & ~7;
			BitConverter.GetBytes(0x80u).CopyTo(r, pos);
			BitConverter.GetBytes(dataAttrLen >= 0 ? dataAttrLen : dLen).CopyTo(r, pos + 4);
			BitConverter.GetBytes(dataValueLen >= 0 ? dataValueLen : data.Length).CopyTo(r, pos + 0x10);
			BitConverter.GetBytes((ushort)0x18).CopyTo(r, pos + 0x14);
			data.CopyTo(r, pos + 0x18);
			pos += dLen;
		}
		BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(r, pos);
		return r;
	}

	private static (DeletedFileView? File, long Parent) Parse(byte[] rec)
	{
		var window = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
		var m = typeof(MainWindow).GetMethod("ParseDeletedRecord", All)!;
		var args = new object?[] { rec, 0, rec.Length, 0L };
		object? df = m.Invoke(window, args);
		return (df == null ? null : new DeletedFileView(df), (long)args[3]!);
	}

	private sealed class DeletedFileView
	{
		private readonly object _o;
		internal DeletedFileView(object o) { _o = o; }
		internal string Name => (string)_o.GetType().GetProperty("Name")!.GetValue(_o)!;
		internal bool Resident => (bool)_o.GetType().GetField("Resident")!.GetValue(_o)!;
		internal byte[]? Data => (byte[]?)_o.GetType().GetField("ResidentData")!.GetValue(_o);
		internal long Size => (long)_o.GetType().GetProperty("Size")!.GetValue(_o)!;
	}

	[Fact]
	public void AWellFormedRecordIsStillReadWithItsNameAndItsData()
	{
		var (f, parent) = Parse(MakeRecord("notes.txt", Encoding.ASCII.GetBytes("hello")));
		Assert.Equal("notes.txt", f!.Name);
		Assert.Equal(5, parent);
		Assert.True(f.Resident);
		Assert.Equal("hello", Encoding.ASCII.GetString(f.Data!));
	}

	[Fact]
	public void AnAttributeLengthNearIntMaxEndsTheWalkInsteadOfWrappingNegative()
	{
		// attrOff + attrLen overflows int to a negative number, which used to pass "attrOff + attrLen > end".
		var rec = MakeRecord("a.txt", Encoding.ASCII.GetBytes("x"), nameAttrLen: int.MaxValue - 4);
		var ex = Record.Exception(() => Parse(rec));
		Assert.Null(ex);
		Assert.False(Static<bool>("AttributeFits", 0x38, int.MaxValue - 4, 1024));
		Assert.False(Static<bool>("AttributeFits", 0x38, -1, 1024));
		Assert.True(Static<bool>("AttributeFits", 0x38, 0x70, 1024));
	}

	[Fact]
	public void AResidentValueCannotReachIntoTheNextAttribute()
	{
		// The value claims 200 bytes but its attribute is only 0x20 long: the rest would be the bytes of whatever follows.
		var rec = MakeRecord("a.txt", Encoding.ASCII.GetBytes("12345678"), dataAttrLen: 0x20, dataValueLen: 200);
		var (f, _) = Parse(rec);
		Assert.True(f == null || f.Data == null || f.Data.Length <= 8, "the recovered value must not extend past its own attribute");
	}

	[Fact]
	public void ANameLongerThanItsAttributeIsNotReadFromTheBytesAfterIt()
	{
		// the name length byte claims 100 characters in an attribute that holds 2
		var rec = MakeRecord("ab", null);
		int c = 0x38 + 0x18;
		rec[c + 0x40] = 100;
		var (f, _) = Parse(rec);
		Assert.True(f == null || f.Name.Length <= 2, "a name must come from inside its own attribute");
	}

	// ---- the run decoder ----------------------------------------------------------------------------------------------
	private static List<(long Lcn, long Count)> Decode(params byte[] runs)
	{
		var rec = new byte[runs.Length + 8];
		runs.CopyTo(rec, 0);
		return Static<List<(long Lcn, long Count)>>("DecodeRuns", rec, 0, rec.Length);
	}

	[Fact]
	public void AnOrdinaryRunIsDecoded() =>
		Assert.Equal(new[] { (100L, 8L) }, Decode(0x11, 0x08, 0x64, 0x00).ToArray());

	[Fact]
	public void ASparseRunHasNoOffsetBytes() =>
		Assert.Equal(new[] { (-1L, 16L) }, Decode(0x01, 0x10, 0x00).ToArray());

	[Fact]
	public void ADeltaThatDrivesThePositionNegativeIsCorruptionAndNotASparseRun()
	{
		// run 1 at LCN 10, then a delta of -50: a real file cannot start before the volume
		var runs = Decode(0x11, 0x04, 0x0A, 0x11, 0x04, 0xCE, 0x00);
		Assert.Equal(new[] { (10L, 4L) }, runs.ToArray());
		Assert.DoesNotContain(runs, r => r.Lcn < 0);
	}

	[Fact]
	public void AZeroLengthRunStopsTheDecoding() =>
		Assert.Empty(Decode(0x11, 0x00, 0x05, 0x00));

	[Fact]
	public void ACountWithTheTopBitSetIsNotANegativeRun() =>
		Assert.Empty(Decode(0x18, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01, 0x00));

	// ---- MFT runs against the volume ----------------------------------------------------------------------------------
	[Fact]
	public void AnMftRunOfTwoToTheSixtyThreeClustersIsCutToTheVolume()
	{
		var runs = new List<(long Lcn, long Count)> { (4, long.MaxValue) };
		var kept = MainWindowClamp(runs, 1000);
		Assert.Equal(new[] { (4L, 996L) }, kept.ToArray());
	}

	[Fact]
	public void ARunBeyondTheVolumeIsDropped() =>
		Assert.Equal(new[] { (4L, 10L) }, MainWindowClamp(new() { (4, 10), (5000, 10) }, 1000).ToArray());

	[Fact]
	public void TheTotalScannedNeverExceedsTheVolume()
	{
		var kept = MainWindowClamp(new() { (0, 600), (600, 600) }, 1000);
		long sum = 0; foreach (var k in kept) sum += k.Count;
		Assert.Equal(1000, sum);
	}

	[Fact]
	public void AVolumeSizeThatCannotBeTrustedLeavesTheRunsAlone()
	{
		var runs = new List<(long Lcn, long Count)> { (4, 9999) };
		Assert.Equal(runs, MainWindowClamp(runs, 0));
	}

	private static List<(long Lcn, long Count)> MainWindowClamp(List<(long Lcn, long Count)> runs, long clusters) =>
		MainWindow.ClampMftRuns(runs, clusters);
}

/// <summary>The limits of the FAT, exFAT and session-file side of the same parser.</summary>
public sealed class FatParserBoundsTests
{
	[Theory]
	[InlineData(2, 1000, true)]
	[InlineData(1001, 1000, true)]
	[InlineData(1002, 1000, false)]   // first cluster is 2, so the last one is 2 + 1000 - 1 = 1001
	[InlineData(1, 1000, false)]
	[InlineData(0, 1000, false)]
	[InlineData(0xFFFFFFF0, 1000, false)]
	[InlineData(5000, 0, true)]       // a volume size that is not known excludes nothing
	public void AClusterIsOnlyFollowedIfTheVolumeHasIt(long cluster, long count, bool expected) =>
		Assert.Equal(expected, MainWindow.ClusterExists(cluster, count));

	[Theory]
	[InlineData(1000, 1000, 1000)]   // fully written
	[InlineData(1000, 400, 400)]     // only the first 400 bytes were ever written
	[InlineData(1000, 0, 0)]         // reserved but never written
	[InlineData(1000, 5000, 1000)]   // a valid length past the data length is corruption: keep the data length
	[InlineData(1000, -1, 1000)]
	public void ExFatRecoversOnlyTheBytesThatWereWritten(long dataLength, long valid, long expected) =>
		Assert.Equal(expected, MainWindow.ExFatUsableLength(dataLength, valid));

	[Theory]
	[InlineData(4096, 512, 100L, 200L, 0L, true)]
	[InlineData(0, 0, 0L, 0L, 0L, true)]            // a v1 session records no geometry
	[InlineData(3000, 512, 0L, 0L, 0L, false)]      // not a power of two
	[InlineData(1 << 30, 512, 0L, 0L, 0L, false)]   // a 1 GiB cluster
	[InlineData(4096, 777, 0L, 0L, 0L, false)]
	[InlineData(4096, 512, -1L, 0L, 0L, false)]
	[InlineData(4096, 512, 0L, -1L, 0L, false)]
	[InlineData(4096, 512, 0L, 0L, -5L, false)]
	public void ASessionFileWithAnImpossibleGeometryIsRefused(int cluster, int sector, long data, long fat, long resume, bool ok) =>
		Assert.Equal(ok, MainWindow.SessionGeometryIsPlausible(cluster, sector, data, fat, resume));

	[Fact]
	public void ALongNameThatKeepsGoingPastTwentySlotsRestartsInsteadOfGrowingForever()
	{
		var dir = new byte[32];
		dir[0x0B] = 0x0F; dir[0x0D] = 0x77;
		var lfn = new List<string>();
		int chk = -1;
		var add = typeof(MainWindow).GetMethod("AddLfnSlot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
		for (int i = 0; i < 5000; i++)
		{
			var args = new object[] { lfn, chk, dir, 0 };
			add.Invoke(null, args);
			chk = (int)args[1];
		}
		Assert.True(lfn.Count <= MainWindow.MaxLfnSlots, $"collected {lfn.Count} slots");
	}

	[Fact]
	public void ASlotWithAnotherChecksumStartsANewName()
	{
		var lfn = new List<string>();
		int chk = -1;
		var add = typeof(MainWindow).GetMethod("AddLfnSlot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
		foreach (byte c in new byte[] { 1, 1, 2 })
		{
			var d = new byte[32]; d[0x0B] = 0x0F; d[0x0D] = c;
			var args = new object[] { lfn, chk, d, 0 };
			add.Invoke(null, args); chk = (int)args[1];
		}
		Assert.Single(lfn);
	}
}

/// <summary>Carving from a raw image: a header that claims more than the image holds must not hide what is really there.</summary>
[Collection("Wpf window")]
public sealed class CarveBoundsTests
{
	private static List<(string Ext, long Size)> Carve(byte[] image)
	{
		List<(string Ext, long Size)>? result = null; Exception? failure = null;
		var thread = new Thread(() => { try { result = CarveOnThisThread(image); } catch (Exception ex) { failure = ex; } });
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start(); thread.Join();
		if (failure != null) throw new InvalidOperationException("carve failed", failure);
		return result!;
	}
	private static List<(string Ext, long Size)> CarveOnThisThread(byte[] image)
	{
		string p = Path.Combine(Path.GetTempPath(), "df-carve-" + Guid.NewGuid().ToString("N") + ".img");
		File.WriteAllBytes(p, image);
		try
		{
			var w = new MainWindow();
			var m = typeof(MainWindow).GetMethod("DeepScanImage", BindingFlags.NonPublic | BindingFlags.Instance)!;
			object res = m.Invoke(w, new object?[] { p, CancellationToken.None, (Action<int>)(_ => { }), 0L, 0, 0L })!;
			var files = (System.Collections.IEnumerable)res.GetType().GetField("Files")!.GetValue(res)!;
			var list = new List<(string, long)>();
			foreach (object f in files)
			{
				string name = (string)f.GetType().GetProperty("Name")!.GetValue(f)!;
				list.Add((Path.GetExtension(name), (long)f.GetType().GetProperty("Size")!.GetValue(f)!));
			}
			return list;
		}
		finally { File.Delete(p); }
	}

	private static byte[] Zip(int commentLength)
	{
		var b = new List<byte> { 0x50, 0x4B, 0x03, 0x04 };
		b.AddRange(new byte[100]);
		b.AddRange(new byte[] { 0x50, 0x4B, 0x05, 0x06 });
		b.AddRange(new byte[16]);
		b.Add((byte)(commentLength & 0xFF)); b.Add((byte)(commentLength >> 8));
		b.AddRange(Enumerable.Repeat((byte)'c', commentLength));
		return b.ToArray();
	}

	[Theory]
	[InlineData(0)]
	[InlineData(9)]
	public void AZipEndsAtItsEndRecordAndKeepsItsComment(int comment)
	{
		byte[] zip = Zip(comment);
		var image = new byte[64 * 1024];
		zip.CopyTo(image, 0);
		var found = Carve(image);
		Assert.Contains(found, f => f.Size == zip.Length);   // 4 + 100 + 22 + comment, not 4 bytes more and not less
	}

	[Fact]
	public void ARiffHeaderClaimingMoreThanTheImageDoesNotHideTheJpegBehindIt()
	{
		var image = new byte[64 * 1024];
		Encoding.ASCII.GetBytes("RIFF").CopyTo(image, 0);
		BitConverter.GetBytes(0x3FFFFF00).CopyTo(image, 4);   // ~1 GiB
		Encoding.ASCII.GetBytes("WAVE").CopyTo(image, 8);
		int at = 4096;
		new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.CopyTo(image, at);
		new byte[] { 0xFF, 0xD9 }.CopyTo(image, at + 300);
		var found = Carve(image);
		Assert.DoesNotContain(found, f => f.Size > image.Length);
		Assert.Contains(found, f => f.Ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase));
	}
}

public sealed class SessionSourceAndCopyTests
{
	[Theory]
	[InlineData(@"E:\$Recycle.Bin\S-1-5-21\$R123456.txt", true)]
	[InlineData(@"e:\$recycle.bin\S-1\$RABC", true)]
	[InlineData(@"\\server\share\accounts.xlsx", false)]
	[InlineData(@"C:\Users\x\accounts.xlsx", false)]
	[InlineData(@"relative\$Recycle.Bin\x", false)]
	[InlineData(@"E:\Stuff\$Recycle.Bin.bak\x", false)]
	[InlineData("", false)]
	[InlineData(null, false)]
	public void OnlyALocalRecycleBinPathIsBelievedFromASavedSession(string? path, bool expected) =>
		Assert.Equal(expected, MainWindow.IsRecycleBinPath(path));

	[Fact]
	public void RecoveringAFolderIntoItsOwnChildCopiesItOnce()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-copy-" + Guid.NewGuid().ToString("N"));
		string src = Path.Combine(root, "src");
		Directory.CreateDirectory(Path.Combine(src, "a"));
		File.WriteAllText(Path.Combine(src, "top.txt"), "t");
		File.WriteAllText(Path.Combine(src, "a", "deep.txt"), "d");
		try
		{
			string dest = Path.Combine(src, "Recovered");        // output INSIDE the folder being copied
			MainWindow.CopyDirectory(src, dest);
			Assert.True(File.Exists(Path.Combine(dest, "top.txt")));
			Assert.True(File.Exists(Path.Combine(dest, "a", "deep.txt")));
			Assert.False(Directory.Exists(Path.Combine(dest, "Recovered")));

			string dest2 = Path.Combine(src, "a", "out");        // output deeper down
			MainWindow.CopyDirectory(src, dest2);
			Assert.True(File.Exists(Path.Combine(dest2, "a", "deep.txt")));
			Assert.False(Directory.Exists(Path.Combine(dest2, "a", "out")));
		}
		finally { Directory.Delete(root, true); }
	}
}

public sealed class HonestVerdictSourceTests
{
	private static string Code => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", "NtfsRecovery.cs"));

	[Fact]
	public void AnUnreadableBootSectorIsNeverTurnedIntoAFingerprint()
	{
		string c = Code;
		Assert.DoesNotContain("catch { curBoot = new byte[512]; }", c);
		Assert.Contains("curBoot == null || !curBoot.AsSpan().SequenceEqual(expectedBootSig)", c);
	}

	[Fact]
	public void EveryFatScannerJudgesTheCapBeforeDeduplicationMergesTheTwins()
	{
		string c = Code;
		Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(c, "bool reachedCap = result.Files.Count >= MaxRecoverEntries;").Count);
		Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(c, "if \\(reachedCap\\) result.Truncated = true;").Count);
	}

	[Fact]
	public void ARecycleBinRowShowsTheFileThatIsThereNotTheOneTheRecordRemembers()
	{
		string c = Code;
		Assert.Contains("realSize = fl;", c);
		Assert.Contains("recycledPercent = (int)(fl * 100 / size)", c);
		Assert.Contains("Recoverable = isDir || realSize > 0", c);
	}

	[Fact]
	public void ACopyThatCannotBeMeasuredIsNotReportedAsTheExpectedSize()
	{
		string c = Code;
		Assert.DoesNotContain("catch { return f.Size; }", c);
	}
}

public sealed class FragmentedMftAndResumeTests
{
	private static long Offset(System.Collections.Generic.List<(long, long)> runs, int cluster, long record, int rec) =>
		(long)typeof(MainWindow).GetMethod("MftRecordOffset", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object?[] { runs, cluster, record, rec })!;

	[Fact]
	public void RecordSixInASecondExtentIsFoundThereNotAfterTheFirstCluster()
	{
		// one 4096-byte cluster = four 1024-byte records; the next extent is far away
		var runs = new System.Collections.Generic.List<(long, long)> { (100, 1), (9000, 4) };
		Assert.Equal(100L * 4096 + 3 * 1024, Offset(runs, 4096, 3, 1024));   // record 3 is the last one of the first extent
		Assert.Equal(9000L * 4096 + 2 * 1024, Offset(runs, 4096, 6, 1024));  // record 6 is the 3rd record of the second extent (records 0-3 are in the first)
	}

	[Fact]
	public void ARecordPastEveryExtentOrAStraddlingOneIsNotGuessedAt()
	{
		var runs = new System.Collections.Generic.List<(long, long)> { (100, 1) };
		Assert.Equal(-1, Offset(runs, 4096, 6, 1024));
		Assert.Equal(-1, Offset(new System.Collections.Generic.List<(long, long)>(), 4096, 0, 1024));
		// 2048-byte records, 3 per 6000-byte extent boundary cannot arise on real volumes, but a record that crosses two extents must not be guessed
		var odd = new System.Collections.Generic.List<(long, long)> { (100, 1), (500, 1) };
		Assert.Equal(-1, Offset(odd, 4096, 1, 3000));   // bytes 3000..5999 cross the end of the first 4096-byte extent
	}

	[Fact]
	public void TheEndOfAnEarlierCarvedFileSurvivesTheResume()
	{
		var m = typeof(MainWindow).GetMethod("CarvedUntil", BindingFlags.NonPublic | BindingFlags.Static)!;
		var list = (System.Collections.IList)Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType((typeof(MainWindow).Assembly.GetType("DriveForge.DeletedFile") ?? typeof(MainWindow).Assembly.GetType("DriveForge.MainWindow+DeletedFile"))!))!;
		var t = (typeof(MainWindow).Assembly.GetType("DriveForge.DeletedFile") ?? typeof(MainWindow).Assembly.GetType("DriveForge.MainWindow+DeletedFile"))!;
		void Set(object o, string name, object v) { var p = t.GetProperty(name); if (p != null) p.SetValue(o, v); else t.GetField(name)!.SetValue(o, v); }
		object Make(bool carved, long at, long size) { object o = Activator.CreateInstance(t)!; Set(o, "Carved", carved); Set(o, "ByteOffset", at); Set(o, "Size", size); return o; }
		list.Add(Make(true, 0, 100L << 20));            // a 100 MB file starting at zero
		list.Add(Make(true, 40L << 20, 1L << 20));      // starts before the resume point, ends inside the first
		list.Add(Make(true, 200L << 20, 5L << 20));     // starts after the resume point: not counted
		list.Add(Make(false, 0, 999L << 20));           // not carved: not counted
		Assert.Equal(100L << 20, (long)m.Invoke(null, new object[] { list, 32L << 20 })!);
		Assert.Equal(0L, (long)m.Invoke(null, new object[] { list, 0L })!);   // resuming from zero: nothing precedes it
	}

}
