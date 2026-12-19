using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// A disk that behaves like real hardware under a power cut: writes sit in a cache until a flush, and when the power goes
/// ANY subset of the unflushed writes may have reached the platter (here: none, all, or a random half).
/// </summary>
internal sealed class SimDisk : Stream
{
	private readonly byte[] _durable;
	private readonly byte[] _visible;
	private readonly List<(long Off, byte[] Data)> _pending = new();
	private long _pos;
	public int Writes { get; private set; }
	public int CrashAfterWrites { get; set; } = int.MaxValue;
	public SimDisk(byte[] content) { _durable = (byte[])content.Clone(); _visible = (byte[])content.Clone(); }
	public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => true;
	public override long Length => _visible.Length;
	public override long Position { get => _pos; set => _pos = value; }
	public override void Flush() { foreach (var (o, d) in _pending) Array.Copy(d, 0, _durable, o, d.Length); _pending.Clear(); }
	public override int Read(byte[] buffer, int offset, int count) { int n = (int)Math.Min(count, _visible.Length - _pos); if (n <= 0) return 0; Array.Copy(_visible, _pos, buffer, offset, n); _pos += n; return n; }
	public override long Seek(long offset, SeekOrigin origin) { _pos = origin == SeekOrigin.Begin ? offset : origin == SeekOrigin.Current ? _pos + offset : _visible.Length + offset; return _pos; }
	public override void SetLength(long value) => throw new NotSupportedException();
	public override void Write(byte[] buffer, int offset, int count)
	{
		if (Writes >= CrashAfterWrites) throw new IOException("power cut");
		Writes++;
		var d = new byte[count]; Array.Copy(buffer, offset, d, 0, count);
		Array.Copy(d, 0, _visible, _pos, count);
		_pending.Add((_pos, d)); _pos += count;
	}
	/// <summary>The disk as it is after the power comes back: what was flushed, plus a chosen part of what was not.</summary>
	public byte[] AfterPowerCut(int mode, int seed)
	{
		var result = (byte[])_durable.Clone();
		var rnd = new Random(seed);
		foreach (var (o, d) in _pending)
			if (mode == 1 || (mode == 2 && rnd.Next(2) == 0)) Array.Copy(d, 0, result, o, d.Length);
		return result;
	}
}

public sealed class MoveJournalTests
{
	private const int S = 512;

	private static byte[] Disk(int sectors)
	{
		var b = new byte[sectors * S];
		for (int s = 0; s < sectors; s++)
			for (int i = 0; i < S; i++) b[s * S + i] = (byte)((s * 31 + i * 7 + s / 5) & 0xFF);
		return b;
	}

	private static byte[] Slice(byte[] d, long sector, long count) => d.Skip((int)(sector * S)).Take((int)(count * S)).ToArray();

	/// <summary>Runs the move with a power cut after <paramref name="crashAt"/> writes, then continues from the last mark, on the disk as it was left.</summary>
	private static byte[] MoveWithPowerCut(byte[] original, long src, long sectors, long dst, int crashAt, int mode, int seed, int maxChunk)
	{
		var disk = new SimDisk(original) { CrashAfterWrites = crashAt };
		long mark = 0;
		bool crashed = false;
		try { OverlapSafeCopy.Run(disk, src, sectors, dst, 0, m => mark = m, disk.Flush, null, maxChunk); }
		catch (IOException) { crashed = true; }
		if (!crashed) { disk.Flush(); return disk.AfterPowerCut(0, 0); }
		var revived = new SimDisk(disk.AfterPowerCut(mode, seed));
		OverlapSafeCopy.Run(revived, src, sectors, dst, mark, m => { }, revived.Flush, null, maxChunk);
		revived.Flush();
		return revived.AfterPowerCut(0, 0);
	}

	[Theory]
	[InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(5)] [InlineData(8)] [InlineData(13)] [InlineData(40)]
	[InlineData(99)] [InlineData(100)] [InlineData(101)] [InlineData(250)]
	public void AMovePowerCutAtAnyWriteCanBeFinishedFromTheLastMark(int distance)
	{
		const int sectors = 100;
		foreach (bool right in new[] { false, true })
		{
			long src = right ? 150 : 150 + distance;                 // moving left: src is the higher one
			long dst = right ? 150 + distance : 150;
			if (!right) { src = 150 + distance; dst = 150; }
			byte[] original = Disk(700);
			byte[] expected = Slice(original, src, sectors);
			// how many writes does the whole move take with a small chunk?
			var probe = new SimDisk(original);
			OverlapSafeCopy.Run(probe, src, sectors, dst, 0, _ => { }, probe.Flush, null, 7);
			int total = probe.Writes;
			for (int crashAt = 0; crashAt <= total; crashAt++)
				foreach (int mode in new[] { 0, 1, 2 })
					for (int seed = 0; seed < (mode == 2 ? 3 : 1); seed++)
					{
						byte[] result = MoveWithPowerCut(original, src, sectors, dst, crashAt, mode, seed, 7);
						Assert.True(Slice(result, dst, sectors).SequenceEqual(expected),
							$"distance {distance}, right={right}, power cut after {crashAt} of {total} writes, unflushed mode {mode}/{seed}: the data did not arrive intact");
					}
		}
	}

	[Fact]
	public void WithoutTheMarksTheSameCutLosesData()
	{
		// the reason for the journal: restarting an overlapping move from the beginning after a cut is NOT safe
		const int sectors = 100; long src = 160, dst = 150;
		byte[] original = Disk(700);
		byte[] expected = Slice(original, src, sectors);
		bool anyLoss = false;
		var probe = new SimDisk(original);
		OverlapSafeCopy.Run(probe, src, sectors, dst, 0, _ => { }, probe.Flush, null, 7);
		for (int crashAt = 5; crashAt < probe.Writes; crashAt += 3)
		{
			var disk = new SimDisk(original) { CrashAfterWrites = crashAt };
			try { OverlapSafeCopy.Run(disk, src, sectors, dst, 0, _ => { }, disk.Flush, null, 7); } catch (IOException) { }
			var revived = new SimDisk(disk.AfterPowerCut(1, 0));
			OverlapSafeCopy.Run(revived, src, sectors, dst, 0, _ => { }, revived.Flush, null, 7);   // from the start, no mark
			revived.Flush();
			if (!Slice(revived.AfterPowerCut(0, 0), dst, sectors).SequenceEqual(expected)) { anyLoss = true; break; }
		}
		Assert.True(anyLoss, "if restarting from zero were safe the journal would not be needed");
	}

	[Theory]
	[InlineData(1L, 1000L, 1)]
	[InlineData(2L, 1000L, 1)]
	[InlineData(100L, 1000L, 50)]
	[InlineData(100000L, 1000000L, 16384)]
	[InlineData(5000000L, 1000000L, 16384)]
	public void TheChunkAndTheMarkIntervalNeverLetPendingWritesReachTheDistanceMoved(long distance, long sectors, int chunk)
	{
		var plan = OverlapSafeCopy.Plan(0, distance, sectors);
		if (distance < sectors)
		{
			Assert.Equal(chunk, plan.Chunk);
			Assert.True(plan.MarkEvery + plan.Chunk <= Math.Max(distance, plan.Chunk * 2L), "pending + one chunk must stay within the distance");
		}
		else Assert.Equal(131072L, plan.MarkEvery);
	}

	[Fact]
	public void TheJournalSurvivesSaveAndLoadAndRefusesImpossibleNumbers()
	{
		string dir = Path.Combine(Path.GetTempPath(), "df-j-" + Guid.NewGuid().ToString("N"));
		string p = Path.Combine(dir, "j.json");
		try
		{
			var j = new MoveJournal { Kind = "gpt", DiskNumber = 2, DiskKey = "SN|256000000000", Src = 2048, Sectors = 1000, Dst = 4096, Done = 400, EntryIndex = 1, NewFirst = 4096, Count = 1000, Phase = "copy" };
			j.Save(p);
			var back = MoveJournal.Load(p)!;
			Assert.Equal(400, back.Done); Assert.Equal("gpt", back.Kind); Assert.Equal("SN|256000000000", back.DiskKey);
			j.Done = 600; j.Save(p);   // replaces the old one
			Assert.Equal(600, MoveJournal.Load(p)!.Done);
			Assert.False(File.Exists(p + ".tmp"));
			foreach (var bad in new[] { "{}", "not json", "{\"Version\":1,\"Kind\":\"mbr\",\"Sectors\":10,\"Done\":11,\"Phase\":\"copy\"}", "{\"Version\":1,\"Kind\":\"zzz\",\"Sectors\":10,\"Phase\":\"copy\"}", "{\"Version\":1,\"Kind\":\"mbr\",\"Sectors\":10,\"Src\":-5,\"Phase\":\"copy\"}" })
			{
				File.WriteAllText(p, bad);
				Assert.Null(MoveJournal.Load(p));
			}
			MoveJournal.Delete(p);
			Assert.Null(MoveJournal.Load(p));
		}
		finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
	}
}

public sealed class MoveJournalWiringTests
{
	private static string Src(string file) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", file));

	[Fact]
	public void BothMoveFlowsWriteTheRecordBeforeTheFirstSectorMovesAndShareOneRunner()
	{
		string text = Src("MainWindow.Partitions.cs");
		Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(text, @"journal\.Save\(\);").Count);
		Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(text, @"RunJournaledMove\(journal").Count);
		foreach (string kind in new[] { "\"mbr\"", "\"gpt\"" }) Assert.Contains("Kind = " + kind, text);
		Assert.DoesNotContain("RawMovePartition", text + Src("MainWindow.MoveResume.cs"));
		// the table is changed only by the runner, after the copy and its final mark
		Assert.DoesNotContain("UpdateMbrEntryStart(", text.Replace("private void UpdateMbrEntryStart(", ""));
	}

	[Fact]
	public void ARecordedMoveIsOfferedAtStartupAndMatchedToTheDiskByIdentityNotByNumber()
	{
		Assert.Contains("OfferInterruptedMoveAsync();", Src("MainWindow.cs"));
		string resume = Src("MainWindow.MoveResume.cs");
		Assert.Contains("DiskIdentityKey(d) == j.DiskKey", resume);
		Assert.Contains("j.DiskNumber = disk.Number", resume);
		Assert.Contains("disk.IsSystem", resume);
		// no record on the way out of a failed run: the record is deleted only after the table has been written
		int apply = resume.IndexOf("ApplyMovedTable(j);", StringComparison.Ordinal), del = resume.IndexOf("MoveJournal.Delete(j.Path);", StringComparison.Ordinal);
		Assert.True(apply > 0 && del > apply);
	}
}

public sealed class DeviceFlushTests
{
	private static string Src(string file) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", file));

	[Fact]
	public void NoPartitionOrJournalStepIgnoresTheResultOfAFlush()
	{
		foreach (string file in new[] { "MainWindow.Partitions.cs", "MainWindow.MoveResume.cs" })
		{
			string text = Src(file);
			// the only place that may call it bare is the helper that checks the result
			int bare = System.Text.RegularExpressions.Regex.Matches(text, @"(?<!if \(!)FlushFileBuffers\(h\);").Count;
			Assert.True(bare == 0, $"{file}: a FlushFileBuffers result is dropped");
		}
		Assert.Contains("if (!FlushFileBuffers(h)) throw new IOException(", Src("MainWindow.Partitions.cs"));
		Assert.Contains("flushDevice: () => FlushToDevice(fs, h)", Src("MainWindow.MoveResume.cs"));
	}

	[Fact]
	public void TheGptPrimaryCopyIsDurableBeforeTheBackupIsTouched()
	{
		string text = Src("MainWindow.Partitions.cs");
		int primary = text.IndexOf("W(1, g.PrimaryHeader, ss, \"primary-header\");", StringComparison.Ordinal);
		int flush = text.IndexOf("one good copy is durable before the other is touched", StringComparison.Ordinal);
		int backup = text.IndexOf("W(g.BackupEntriesLBA", StringComparison.Ordinal);
		Assert.True(primary > 0 && flush > primary && backup > flush);
	}

	[Fact]
	public void AFailedBootSectorCorrectionIsAFailedMoveNotAWarning()
	{
		string text = Src("MainWindow.Partitions.cs");
		int at = text.IndexOf("private void UpdateHiddenSectors", StringComparison.Ordinal);
		string body = text.Substring(at, text.IndexOf("private async Task MovePartitionFlow", at, StringComparison.Ordinal) - at);
		Assert.DoesNotContain("catch", body);
		Assert.Contains("throw new UserFacingIoException", body);
		Assert.DoesNotContain("WARNING", body);
	}
}
