using System.Windows.Threading;
using System.Threading.Tasks;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Xunit;
using Xunit.Abstractions;

namespace DriveForge.Tests;

/// <summary>Runs only when DF_ADMIN_TESTS=1 (set by tools\admin-worker.ps1); skipped in every ordinary run.</summary>
public sealed class ElevatedFactAttribute : FactAttribute
{
	public ElevatedFactAttribute()
	{
		if (Environment.GetEnvironmentVariable("DF_ADMIN_TESTS") != "1") Skip = "needs the elevated worker (engine-tests job)";
	}
}

/// <summary>
/// The engines that need raw disk access, run against virtual disks this class creates in %TEMP% and deletes again.
/// Nothing here opens, partitions or formats a physical drive: every disk operation first checks that the disk
/// Windows reports for the image is file backed.
/// </summary>
public sealed class ElevatedDiskTests
{
	private readonly ITestOutputHelper _out;
	public ElevatedDiskTests(ITestOutputHelper output) => _out = output;

	private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

	[ElevatedFact]
	public void FastCloneReproducesEveryKindOfFile() => Sta(() =>
	{
		using var source = new VirtualNtfs(512, 512);
		using var target = new VirtualNtfs(512, 512);
		string s = source.Root, t = target.Root;

		var big = new byte[5 * 1024 * 1024 + 123];
		new Random(1).NextBytes(big);
		Directory.CreateDirectory(s + @"data\sub");
		File.WriteAllText(s + @"data\small.txt", "resident");
		File.WriteAllBytes(s + @"data\big.bin", big);
		File.WriteAllText(s + @"data\sub\ads.txt", "main");
		File.WriteAllText(s + @"data\sub\ads.txt:extra", "in the stream");
		Ps($"New-Item -ItemType HardLink -Path '{s}data\\hard.bin' -Target '{s}data\\big.bin' | Out-Null");
		Ps($"New-Item -ItemType Junction -Path '{s}data\\junction' -Target '{s}data\\sub' | Out-Null");
		Ps($"New-Item -ItemType SymbolicLink -Path '{s}data\\symlink.txt' -Target '{s}data\\small.txt' | Out-Null");
		File.WriteAllBytes(s + @"data\compressed.txt", Encoding.ASCII.GetBytes(new string('a', 500_000)));
		Run("compact.exe", $"/c \"{s}data\\compressed.txt\"");
		File.WriteAllText(s + @"data\sparse.bin", "");
		Run("fsutil.exe", $"sparse setflag \"{s}data\\sparse.bin\"");
		using (var fs = new FileStream(s + @"data\sparse.bin", FileMode.Open)) { fs.SetLength(20 * 1024 * 1024); fs.Seek(10 * 1024 * 1024, SeekOrigin.Begin); fs.WriteByte(7); }
		string deep = s + @"data\" + string.Join(@"\", Enumerable.Repeat(new string('d', 60), 6));
		Directory.CreateDirectory(deep);
		File.WriteAllText(deep + @"\deep.txt", "long path");
		Directory.CreateDirectory(s + "hidden");
		File.SetAttributes(s + "hidden", FileAttributes.Hidden);
		File.WriteAllText(s + @"data\readonly.txt", "ro");
		File.SetAttributes(s + @"data\readonly.txt", FileAttributes.ReadOnly);
		var acl = new FileInfo(s + @"data\small.txt").GetAccessControl();
		acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null), FileSystemRights.Write, AccessControlType.Deny));
		new FileInfo(s + @"data\small.txt").SetAccessControl(acl);

		var cloudContent = new byte[300_000];
		new Random(2).NextBytes(cloudContent);
		File.WriteAllBytes(s + @"data\cloud.bin", cloudContent);
		bool cloudTagged = TrySetReparseTag(s + @"data\cloud.bin", 0x9000001A);
		_out.WriteLine("cloud tag set on the source file: " + cloudTagged);

		source.Flush();
		object window = NewWindow();
		// The privileges the app enables before it runs this engine.
		foreach (string privilege in new[] { "SeBackupPrivilege", "SeRestorePrivilege", "SeSecurityPrivilege", "SeTakeOwnershipPrivilege", "SeCreateSymbolicLinkPrivilege" })
			Mw.Call("TryEnablePrivilege", privilege);
		object stats = Invoke(window, "RawNtfsWriteClone", source.Letter, t);
		object security = Invoke(window, "RawNtfsApplySecurity", source.Letter, t);
		foreach (var f in stats.GetType().GetFields(All).Where(f => !f.IsStatic)) _out.WriteLine($"  {f.Name} = {f.GetValue(stats)}");
		_out.WriteLine($"  security: applied {Field(security, "SecApplied")}, errors {Field(security, "SecErrors")}");

		var problems = new List<string>();
		void Check(bool ok, string what) { _out.WriteLine((ok ? "ok    " : "FAIL  ") + what); if (!ok) problems.Add(what); }
		Check((long)Field(stats, "Errors") == 0, "no write errors");
		Check(File.ReadAllText(t + @"data\small.txt") == "resident", "resident file");
		Check(File.ReadAllBytes(t + @"data\big.bin").SequenceEqual(big), "5 MB file, byte for byte");
		Check(File.ReadAllBytes(t + @"data\hard.bin").SequenceEqual(big) && (long)Field(stats, "Links") >= 1, "hardlink kept as a hardlink");
		Check(File.ReadAllText(t + @"data\sub\ads.txt:extra") == "in the stream", "alternate data stream");
		Check((File.GetAttributes(t + @"data\junction") & FileAttributes.ReparsePoint) != 0, "junction is still a junction");
		Check((File.GetAttributes(t + @"data\symlink.txt") & FileAttributes.ReparsePoint) != 0, "file symlink is still a symlink");
		Check(File.ReadAllText(t + @"data\compressed.txt") == new string('a', 500_000), "NTFS-compressed file");
		var sparse = File.ReadAllBytes(t + @"data\sparse.bin");
		Check(sparse.Length == 20 * 1024 * 1024 && sparse[10 * 1024 * 1024] == 7, "sparse file");
		Check(File.ReadAllText(t + deep.Substring(s.Length) + @"\deep.txt") == "long path", "path over 260 characters");
		Check((File.GetAttributes(t + "hidden") & FileAttributes.Hidden) != 0, "hidden folder stays hidden");
		Check((File.GetAttributes(t + @"data\readonly.txt") & FileAttributes.ReadOnly) != 0, "read-only file");
		Check(new FileInfo(t + @"data\small.txt").GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier))
			.Cast<FileSystemAccessRule>().Any(r => r.AccessControlType == AccessControlType.Deny), "explicit permission copied");
		if (cloudTagged)
		{
			bool same = false;
			try { same = File.ReadAllBytes(t + @"data\cloud.bin").SequenceEqual(cloudContent); } catch (Exception ex) { _out.WriteLine("cloud read: " + ex.Message); }
			Check(same, "cloud-tagged file kept on the PC has its bytes");
		}
		Assert.True(problems.Count == 0, "Fast Clone differences: " + string.Join("; ", problems));
	});

	[ElevatedFact]
	public void DeletedFileIsFoundByTheNtfsScan() => Sta(() =>
	{
		using var disk = new VirtualNtfs(256, 512);
		var content = new byte[200_000];
		new Random(3).NextBytes(content);
		File.WriteAllBytes(disk.Root + "gone.jpg", content);
		disk.Flush();
		File.Delete(disk.Root + "gone.jpg");
		disk.Flush();
		object window = NewWindow();
		object result = Invoke(window, "ScanDeletedFilesImage", $"\\\\.\\{disk.Letter}:", CancellationToken.None, (Action<int>)(_ => { }));
		var names = ((IEnumerable)Field(result, "Files")).Cast<object>().Select(f => (string)f.GetType().GetProperty("Name")!.GetValue(f)!).ToList();
		_out.WriteLine("found: " + string.Join(", ", names));
		Assert.Contains("gone.jpg", names);
	});

	[ElevatedFact]
	public void LostPartitionScanWorksOnA4KSectorDisk() => Sta(() =>
	{
		using var disk = new VirtualNtfs(512, 4096);
		disk.Flush();
		object window = NewWindow();
		var found = ((IEnumerable)Invoke(window, "ScanPhysicalForPartitions", disk.Number, disk.Size, (Action<int>)(_ => { }))).Cast<object>().ToList();
		foreach (var p in found) _out.WriteLine($"  {Field(p, "Fs")} at {Field(p, "Offset")}, {Field(p, "Bytes")} bytes");
		Assert.Contains(found, p => (string)Field(p, "Fs") == "NTFS");
	});

	[ElevatedFact]
	public void VolumeImageCoversTheWholeFat32Partition() => ImageCoversPartition("FAT32");

	[ElevatedFact]
	public void VolumeImageCoversTheWholeExFatPartition() => ImageCoversPartition("exFAT");

	[ElevatedFact]
	public void VolumeImageCoversTheWholeNtfsPartition() => ImageCoversPartition("NTFS");

	private void ImageCoversPartition(string fileSystem) => Sta(() =>
	{
		using var disk = new VirtualNtfs(600, 512, fileSystem: fileSystem);
		disk.Flush();
		long partition = long.Parse(Ps($"(Get-Partition -DriveLetter {disk.Letter}).Size").Trim());
		long forFiles = new DriveInfo(disk.Root).TotalSize;
		object window = NewWindow();
		long total = (long)Mw.Call("VolumeTotalBytes", disk.Letter)!;
		_out.WriteLine($"{fileSystem}: partition {partition}, space for files {forFiles}, imaged {total}");
		string image = Path.Combine(Path.GetTempPath(), "df-test-" + Guid.NewGuid().ToString("N") + ".img");
		try
		{
			long bad = (long)Invoke(window, "CreateDiskImage", disk.Letter, image, total, (Action<int>)(_ => { }));
			Assert.Equal(0, bad);
			Assert.Equal(partition, new FileInfo(image).Length);
		}
		finally { try { File.Delete(image); } catch { } }
	});

	[ElevatedFact]
	public void TaskSchedulerAcceptsTheScheduledBackupDefinition()
	{
		string xml = ScheduledCloneDefinition.BuildTaskXml(@"C:\Program Files\DriveForge\DriveForge.exe",
			"--auto-backup --folder=\"D:\\Copii\\.\" --keep=3", false, WindowsIdentity.GetCurrent().Name, DateTime.Today);
		dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
		service.Connect();
		service.GetFolder("\\").RegisterTask("DriveForge validation", (string)Mw.Call("WithCatchUp", xml), 1, null, null, 3, null);
	}

	[ElevatedFact]
	public void TaskSchedulerAcceptsTheScheduledCloneDefinition()
	{
		string xml = ScheduledCloneDefinition.BuildTaskXml(@"C:\Program Files\DriveForge\" + new string('x', 200) + @"\DriveForge.exe",
			"--clone \"A drive with a long name\" SERIAL123", true, WindowsIdentity.GetCurrent().Name, DateTime.Today);
		dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
		service.Connect();
		// TASK_VALIDATE_ONLY (1): the definition is checked and nothing is registered.
		service.GetFolder("\\").RegisterTask("DriveForge validation", xml, 1, null, null, 3, null);
	}

	[ElevatedFact]
	public void MovedMbrPartitionStillMountsAndKnowsWhereItStarts() => Sta(() =>
	{
		using var disk = new VirtualNtfs(512, 512, mbrPartitionMegabytes: 200);
		var content = new byte[3_000_000];
		new Random(4).NextBytes(content);
		File.WriteAllBytes(disk.Root + "kept.bin", content);
		disk.Flush();
		string[] r = Ps($"$p = Get-Partition -DriveLetter {disk.Letter}; Set-Disk -Number {disk.Number} -IsOffline $true; \"$($p.Offset)|$($p.Size)\"").Trim().Split('|');
		long start = long.Parse(r[0]) / 512, sectors = long.Parse(r[1]) / 512, moved = start + 100 * 2048;

		object window = NewWindow();
		object entry = ((IEnumerable)Invoke(window, "ReadMbrEntries", disk.Number)).Cast<object>().Single();
		Assert.Equal(start, (long)Field(entry, "StartLBA"));
		string journalFile = Path.Combine(Path.GetTempPath(), "df-journal-" + Guid.NewGuid().ToString("N") + ".json");
		var journal = new MoveJournal { Kind = "mbr", DiskNumber = disk.Number, Src = start, Sectors = sectors, Dst = moved, EntryIndex = (int)Field(entry, "Index"), Path = journalFile };
		journal.Save();
		Assert.True((bool)Invoke(window, "RunJournaledMove", journal, (Action<int>)(_ => { })));
		Assert.False(File.Exists(journalFile), "the record of a finished move must be removed");

		string letter = Ps($"Set-Disk -Number {disk.Number} -IsOffline $false; Update-Disk -Number {disk.Number}; " +
			$"$p = Get-Partition -DiskNumber {disk.Number} | Select-Object -First 1; " +
			"if (-not $p.DriveLetter) { $p | Add-PartitionAccessPath -AssignDriveLetter; $p = $p | Get-Partition }; " +
			"\"$($p.DriveLetter)|$($p.Offset)\"").Trim();
		_out.WriteLine("after the move: " + letter);
		Assert.Equal(moved * 512, long.Parse(letter.Split('|')[1]));
		char now = letter[0];
		Assert.Equal(content, File.ReadAllBytes(now + @":\kept.bin"));
		var boot = new byte[512];
		using (var volume = new FileStream(CreateFileW($@"\\.\{now}:", 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero), FileAccess.Read, 1))
			volume.ReadExactly(boot);
		Assert.Equal((uint)moved, BitConverter.ToUInt32(boot, 0x1C));
		_out.WriteLine(Run("chkdsk.exe", now + ":"));
	});

	[ElevatedFact]
	public void AnOverlappingMbrMoveCutShortIsFinishedFromItsRecordAndTheFilesSurvive() => Sta(() =>
	{
		using var disk = new VirtualNtfs(512, 512, mbrPartitionMegabytes: 400);
		var content = new byte[3_000_000];
		new Random(6).NextBytes(content);
		File.WriteAllBytes(disk.Root + "kept.bin", content);
		disk.Flush();
		string[] r = Ps($"$p = Get-Partition -DriveLetter {disk.Letter}; Set-Disk -Number {disk.Number} -IsOffline $true; \"$($p.Offset)|$($p.Size)\"").Trim().Split('|');
		long start = long.Parse(r[0]) / 512, sectors = long.Parse(r[1]) / 512, moved = start + 100 * 2048;   // 100 MB inside a 400 MB partition: it overlaps itself
		Assert.True(moved < start + sectors);

		var window = (MainWindow)NewWindow();
		object entry = ((IEnumerable)Invoke(window, "ReadMbrEntries", disk.Number)).Cast<object>().Single();
		string journalFile = Path.Combine(Path.GetTempPath(), "df-journal-" + Guid.NewGuid().ToString("N") + ".json");
		var journal = new MoveJournal { Kind = "mbr", DiskNumber = disk.Number, Src = start, Sectors = sectors, Dst = moved, EntryIndex = (int)Field(entry, "Index"), Path = journalFile };
		journal.Save();
		int marks = 0;
		window.MoveMarkHook = _ => { if (++marks == 3) throw new IOException("power cut"); };
		var cut = Assert.ThrowsAny<Exception>(() => Invoke(window, "RunJournaledMove", journal, (Action<int>)(_ => { })));
		_out.WriteLine("cut after 3 marks: " + cut.GetBaseException().Message);
		var left = MoveJournal.Load(journalFile)!;
		Assert.NotNull(left);
		Assert.Equal("copy", left.Phase);
		Assert.InRange(left.Done, 1, sectors - 1);
		_out.WriteLine($"record says {left.PercentDone}% done");

		// "restart": a fresh window reads the record and finishes
		var again = (MainWindow)NewWindow();
		left.Path = journalFile;
		Assert.True((bool)Invoke(again, "RunJournaledMove", left, (Action<int>)(_ => { })));
		Assert.False(File.Exists(journalFile));

		string letter = Ps($"Set-Disk -Number {disk.Number} -IsOffline $false; Update-Disk -Number {disk.Number}; " +
			$"$p = Get-Partition -DiskNumber {disk.Number} | Select-Object -First 1; " +
			"if (-not $p.DriveLetter) { $p | Add-PartitionAccessPath -AssignDriveLetter; $p = $p | Get-Partition }; " +
			"\"$($p.DriveLetter)|$($p.Offset)\"").Trim();
		_out.WriteLine("after the finished move: " + letter);
		Assert.Equal(moved * 512, long.Parse(letter.Split('|')[1]));
		Assert.Equal(content, File.ReadAllBytes(letter[0] + @":\kept.bin"));
		string chk = Run("chkdsk.exe", letter[0] + ":");
		_out.WriteLine(chk);
		Assert.DoesNotContain("errors found", chk.Replace("found no errors", "").Replace("no problems", ""), StringComparison.OrdinalIgnoreCase);
	});

	[ElevatedFact]
	public void ElevatedScriptsGoToAFolderOnlyAdministratorsCanTouch()
	{
		string folder = (string)typeof(MainWindow).Assembly.GetType("DriveForge.ElevatedTemp")!.GetProperty("Path")!.GetValue(null)!;
		var security = new DirectoryInfo(folder).GetAccessControl();
		var who = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
			.Select(r => r.IdentityReference.Value).Distinct().OrderBy(x => x).ToList();
		_out.WriteLine(folder + " -> " + string.Join(", ", who));
		Assert.Equal(new[] { "S-1-5-18", "S-1-5-32-544" }, who);
		string script = Path.Combine(folder, "list.txt");
		try
		{
			File.WriteAllText(script, "list disk\r\n", Encoding.ASCII);
			Assert.Contains("Disk 0", Run("diskpart.exe", $"/s \"{script}\""));
		}
		finally { File.Delete(script); Directory.Delete(folder); }
	}

	[ElevatedFact]
	public void MovedGptPartitionStillMountsOnA512ByteDisk() => MoveGpt(512);

	[ElevatedFact]
	public void MovedGptPartitionStillMountsOnA4KSectorDisk() => MoveGpt(4096);

	private void MoveGpt(int sectorSize) => Sta(() =>
	{
		using var disk = new VirtualNtfs(1024, sectorSize, gptPartitionMegabytes: 400);
		var content = new byte[3_000_000];
		new Random(5).NextBytes(content);
		File.WriteAllBytes(disk.Root + "kept.bin", content);
		disk.Flush();
		long offset = long.Parse(Ps($"$p = Get-Partition -DriveLetter {disk.Letter}; Set-Disk -Number {disk.Number} -IsOffline $true; $p.Offset").Trim());

		object window = NewWindow();
		Assert.True((bool)Invoke(window, "IsGptDisk", disk.Number), "not recognised as GPT");
		object gpt = Invoke(window, "ReadGpt", disk.Number);
		Assert.True((bool)Field(gpt, "Verified"), "checksums of the existing table do not verify");
		var entries = (byte[])Field(gpt, "Entries");
		int entrySize = (int)Field(gpt, "EntrySize"), count = (int)Field(gpt, "NumEntries");
		int index = Enumerable.Range(0, count).Single(i => BitConverter.ToInt64(entries, i * entrySize + 32) == offset / sectorSize);
		long first = offset / sectorSize, sectors = BitConverter.ToInt64(entries, index * entrySize + 40) - first + 1;
		long newFirst = first + 100L * 1048576 / sectorSize, conv = sectorSize / 512;
		string journalFile = Path.Combine(Path.GetTempPath(), "df-journal-" + Guid.NewGuid().ToString("N") + ".json");
		var journal = new MoveJournal { Kind = "gpt", DiskNumber = disk.Number, Src = first * conv, Sectors = sectors * conv, Dst = newFirst * conv, EntryIndex = index, NewFirst = newFirst, Count = sectors, Path = journalFile };
		journal.Save();
		Assert.True((bool)Invoke(window, "RunJournaledMove", journal, (Action<int>)(_ => { })));
		Assert.False(File.Exists(journalFile), "the record of a finished move must be removed");

		string after = Ps($"Set-Disk -Number {disk.Number} -IsOffline $false; Update-Disk -Number {disk.Number}; " +
			$"$p = Get-Partition -DiskNumber {disk.Number} | Where-Object Type -eq 'Basic'; " +
			"if (-not $p.DriveLetter) { $p | Add-PartitionAccessPath -AssignDriveLetter; $p = $p | Get-Partition }; " +
			"\"$($p.DriveLetter)|$($p.Offset)\"").Trim();
		_out.WriteLine($"{sectorSize}-byte sectors, after the move: {after}");
		Assert.Equal(newFirst * sectorSize, long.Parse(after.Split('|')[1]));
		Assert.Equal(content, File.ReadAllBytes(after[0] + @":\kept.bin"));
		Run("chkdsk.exe", after[0] + ":");
	});

	// ---- restore and Stop ----------------------------------------------------------------------------------------

	[ElevatedFact]
	public void AnImageWrittenToADiskReadsBackIdentical() => Sta(() =>
	{
		using var target = new VirtualNtfs(512, 512);
		string image = Path.Combine(Path.GetTempPath(), "df-image-" + Guid.NewGuid().ToString("N") + ".img");
		try
		{
			var bytes = new byte[40 * 1024 * 1024 + 123];
			new Random(3).NextBytes(bytes);
			File.WriteAllBytes(image, bytes);
			object window = NewWindow();
			object disk = DiskOf(window, target);
			Pump(() => (Task)Invoke(window, "RawWriteImageToDiskAsync", disk, image, (long)bytes.Length, 0L, null!));
			var (ok, mismatchAt) = ((bool, long))Invoke(window, "VerifyRawWrite", disk, image, (long)bytes.Length, 0L);
			Assert.True(ok, "first difference at byte " + mismatchAt);
		}
		finally { File.Delete(image); }
	});

	[ElevatedFact]
	public void StopPressedDuringTheEraseEndsTheOperation() => Sta(() =>
	{
		using var target = new VirtualNtfs(512, 512);
		object window = NewWindow();
		object disk = DiskOf(window, target);
		Exception ex = Assert.ThrowsAny<OperationCanceledException>(() => Pump(() =>
		{
			var erasing = (Task)Invoke(window, "CleanDiskAsync", target.Number);
			SetField(window, "stopRequested", true);   // the erase has started and not yet returned
			return erasing;
		}));
		Assert.Equal("StoppedException", ex.GetType().Name);
		Assert.NotNull(disk);
	});

	[ElevatedFact]
	public void StopBeforeTheEraseLeavesARestoreTargetUntouched() => Sta(() =>
	{
		using var target = new VirtualNtfs(32 * 1024, 512);
		string kept = target.Root + "kept.txt";
		File.WriteAllText(kept, "still here");
		target.Flush();
		string work = Path.Combine(Path.GetTempPath(), "df-wim-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(Path.Combine(work, "content"));
		try
		{
			File.WriteAllText(Path.Combine(work, "content", "a.txt"), "a");
			object window = NewWindow();
			SetField(window, "headlessRun", true);   // no dialog to answer
			object disk = DiskOf(window, target);
			var wimlib = (Task<string>)null!;
			Pump(() => wimlib = (Task<string>)Invoke(window, "EnsureWimlibAsync"));
			string wim = Path.Combine(work, "tiny.wim");
			Run(wimlib.Result, $"capture \"{Path.Combine(work, "content")}\" \"{wim}\"");

			Exception ex = Assert.ThrowsAny<OperationCanceledException>(() => Pump(() =>
			{
				var restoring = (Task)Invoke(window, "RestoreWimToDriveAsync", wim, disk);
				SetField(window, "stopRequested", true);
				return restoring;
			}));
			Assert.Equal("StoppedException", ex.GetType().Name);
			Assert.Equal("still here", File.ReadAllText(kept));
		}
		finally { try { Directory.Delete(work, recursive: true); } catch { } }
	});

	[ElevatedFact]
	public void ASnapshotLeftByADeadRunIsRemovedAtTheNextStart() => Sta(() =>
	{
		using var volume = new VirtualNtfs(2048, 512);
		File.WriteAllText(volume.Root + "a.txt", "content");
		volume.Flush();
		object window = NewWindow();
		object snapshot = null!;
		Pump(() =>
		{
			var task = (Task)Invoke(window, "CreateShadowCopyAsync", volume.Letter + ":\\");
			return task.ContinueWith(t => snapshot = t.GetType().GetProperty("Result")!.GetValue(t)!);
		});
		string id = (string)Property(snapshot, "Id");
		string note = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			"DriveForge", "snapshots", Guid.Parse(id).ToString("N") + ".snapshot");
		try
		{
			Assert.True(File.Exists(note), "no note was written");
			string Exists() => Ps($"@(Get-WmiObject Win32_ShadowCopy | Where-Object {{ $_.ID -eq '{id}' }}).Count").Trim();

			Pump(() => (Task)Invoke(window, "RemoveStrandedSnapshotsAsync"));
			Assert.Equal("1", Exists());   // the run that made it is this one, still alive

			File.WriteAllText(note, "999999999|1|" + id);
			Pump(() => (Task)Invoke(window, "RemoveStrandedSnapshotsAsync"));
			Assert.Equal("0", Exists());
			Assert.False(File.Exists(note), "the note outlived the snapshot");
		}
		finally { try { Ps($"Get-WmiObject Win32_ShadowCopy | Where-Object {{ $_.ID -eq '{id}' }} | ForEach-Object {{ $_.Delete() }}"); } catch { } File.Delete(note); }
	});

	/// <summary>The app's own entry for the test disk - refused unless it is the virtual one just created.</summary>
	private static object DiskOf(object window, VirtualNtfs image)
	{
		System.Collections.IEnumerable disks = null!;
		Pump(() =>
		{
			var task = (Task)Invoke(window, "GetDisksAsync");
			return task.ContinueWith(t => disks = (System.Collections.IEnumerable)t.GetType().GetProperty("Result")!.GetValue(t)!);
		});
		object disk = disks.Cast<object>().Single(d => (int)Property(d, "Number") == image.Number);
		Assert.Equal("File Backed Virtual", (string)Property(disk, "BusType"));
		Assert.Equal(image.Size, (long)Property(disk, "Size"));
		return disk;
	}

	private static object Property(object o, string name) => o.GetType().GetProperty(name)!.GetValue(o)!;

	private static void SetField(object o, string name, object value) => o.GetType().GetField(name, All)!.SetValue(o, value);

	/// <summary>Runs an async method of the window to its end on this thread, so its touches of controls are legal.</summary>
	private static void Pump(Func<Task> start)
	{
		SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
		Task task = start();
		var frame = new DispatcherFrame();
		task.ContinueWith(_ => frame.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
		Dispatcher.PushFrame(frame);
		task.GetAwaiter().GetResult();
	}

	// ---- helpers ------------------------------------------------------------------------------------------------

	private static object NewWindow() => Activator.CreateInstance(typeof(MainWindow))!;

	private static object Invoke(object window, string name, params object[] args)
	{
		MethodInfo m = typeof(MainWindow).GetMethods(All).Single(x => x.Name == name && x.GetParameters().Length == args.Length);
		try { return m.Invoke(window, args)!; }
		catch (TargetInvocationException ex) when (ex.InnerException != null) { ExceptionDispatchInfo.Capture(ex.InnerException).Throw(); throw; }
	}

	private static object Field(object o, string name) => o.GetType().GetField(name, All)!.GetValue(o)!;

	private static void Sta(Action body)
	{
		ExceptionDispatchInfo? failure = null;
		var thread = new Thread(() => { try { body(); } catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); } });
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		thread.Join();
		failure?.Throw();
	}

	private static string Run(string exe, string arguments)
	{
		var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe), arguments)
		{ UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
		using var p = Process.Start(psi)!;
		var error = p.StandardError.ReadToEndAsync();
		string output = p.StandardOutput.ReadToEnd();
		p.WaitForExit();
		if (p.ExitCode != 0) throw new InvalidOperationException($"{exe} {arguments} -> {p.ExitCode}: {output} {error.Result}");
		return output;
	}

	private static string Ps(string script) => Run(@"WindowsPowerShell\v1.0\powershell.exe",
		"-NoProfile -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes("$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; " + script)));

	/// <summary>A VHDX in %TEMP% with one NTFS volume, attached for the life of the object.</summary>
	private sealed class VirtualNtfs : IDisposable
	{
		private readonly string _path = Path.Combine(Path.GetTempPath(), "df-test-" + Guid.NewGuid().ToString("N") + ".vhdx");
		public char Letter { get; }
		public int Number { get; }
		public long Size { get; }
		public string Root => Letter + ":\\";

		public VirtualNtfs(int megabytes, int sectorSize, int mbrPartitionMegabytes = 0, int gptPartitionMegabytes = 0, string fileSystem = "NTFS")
		{
			CreateVhdx(_path, megabytes * 1024L * 1024, sectorSize);
			try
			{
				string[] r = Ps($@"Mount-DiskImage -ImagePath '{_path}' | Out-Null
$d = Get-DiskImage -ImagePath '{_path}' | Get-Disk
if ([string]$d.BusType -ne 'File Backed Virtual') {{ throw 'not a virtual disk' }}
Initialize-Disk -Number $d.Number -PartitionStyle {(mbrPartitionMegabytes > 0 ? "MBR" : "GPT")}
$p = New-Partition -DiskNumber $d.Number {(mbrPartitionMegabytes + gptPartitionMegabytes > 0 ? "-Size " + (mbrPartitionMegabytes + gptPartitionMegabytes) + "MB" : "-UseMaximumSize")} -AssignDriveLetter
Format-Volume -Partition $p -FileSystem {fileSystem} -Confirm:$false | Out-Null
""$($p.DriveLetter)|$($d.Number)|$($d.Size)""").Trim().Split('|');
				Letter = r[0][0];
				Number = int.Parse(r[1]);
				Size = long.Parse(r[2]);
			}
			catch { Dispose(); throw; }
		}

		public void Flush() => Ps($"Write-VolumeCache -DriveLetter {Letter}");

		public void Dispose()
		{
			try { Ps($"Dismount-DiskImage -ImagePath '{_path}' | Out-Null"); } catch { }
			try { File.Delete(_path); } catch { }
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct StorageType { public uint DeviceId; public Guid VendorId; }

	[StructLayout(LayoutKind.Sequential)]
	private struct CreateParameters
	{
		public int Version;
		public Guid UniqueId;
		public ulong MaximumSize;
		public uint BlockSizeInBytes;
		public uint SectorSizeInBytes;
		public IntPtr ParentPath;
		public IntPtr SourcePath;
	}

	[DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
	private static extern int CreateVirtualDisk(ref StorageType type, string path, uint accessMask, IntPtr securityDescriptor,
		uint flags, uint providerFlags, ref CreateParameters parameters, IntPtr overlapped, out SafeFileHandle handle);

	private static void CreateVhdx(string path, long bytes, int sectorSize)
	{
		var type = new StorageType { DeviceId = 3, VendorId = new Guid("EC984AEC-A0F9-47E9-901F-71415A66345B") };
		var parameters = new CreateParameters { Version = 1, MaximumSize = (ulong)bytes, SectorSizeInBytes = (uint)sectorSize };
		int error = CreateVirtualDisk(ref type, path, 0x00100000 /* CREATE */, IntPtr.Zero, 0, 0, ref parameters, IntPtr.Zero, out SafeFileHandle handle);
		if (error != 0) throw new InvalidOperationException("CreateVirtualDisk failed: " + error);
		handle.Dispose();
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

	private bool TrySetReparseTag(string path, uint tag)
	{
		var buffer = new byte[8 + 16];
		BitConverter.GetBytes(tag).CopyTo(buffer, 0);
		BitConverter.GetBytes((ushort)16).CopyTo(buffer, 4);
		using SafeFileHandle h = CreateFileW(path, 0x40000000, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
		bool ok = !h.IsInvalid && DeviceIoControl(h, 0x000900A4, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero);
		if (!ok) _out.WriteLine("setting the tag failed: " + Marshal.GetLastWin32Error());
		return ok;
	}
}
