using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32.SafeHandles;
using Forms = System.Windows.Forms;

namespace DriveForge;

// File "undelete" for NTFS and exFAT volumes. Scans the file-system metadata for deleted file records, lists
// them with their ORIGINAL name, path, size and date, lets the user pick which to recover, and rebuilds each
// file by reading its data clusters straight off the raw volume. No third-party engine; no network access.
// Recovers files whose data clusters have not yet been overwritten (the normal undelete case).
public partial class MainWindow
{
	public sealed class DeletedFile : INotifyPropertyChanged
	{
		private bool _selected;
		public bool Selected { get => _selected; set { if (_selected != value) { _selected = value; Raise(nameof(Selected)); } } }
		public bool Deleted { get; set; } = true;
		public string Name { get; set; } = "";
		public string Path { get; set; } = "";
		public long Size { get; set; }
		public string SizeText { get; set; } = "";
		public DateTime? ModifiedUtc { get; set; }
		public string ModifiedText { get; set; } = "";
		// The row's status is a dictionary KEY, never a finished sentence. Baked in at scan time it was
		// pinned to the language of the scan: after an English scan, switching to Romanian translated the
		// column HEADER and left every row under it in English, with nothing able to re-render them. A key
		// also gives the recovery somewhere to write its verdict per row — until now that went into four
		// integers and one modal, which can say "5 could not be read" but never WHICH five.
		private string _statusKey = "";
		private string _statusText = "";
		public string StatusKey { get => _statusKey; set { _statusKey = value ?? ""; Raise(nameof(Status)); } }
		// Only a pre-v3 .dfscan sets this: those rows carry the sentence their own scan rendered, in
		// whatever language it ran in, and there is no key left to re-derive it from.
		public string StatusText { get => _statusText; set { _statusText = value ?? ""; Raise(nameof(Status)); } }
		public string Status => _statusKey.Length > 0 ? L(_statusKey) : _statusText;
		public bool Recoverable { get; set; }
		// Honest recoverability pill: StatusKind drives the colour dot (good/warn/bad/info), RecoverPercent the % text.
		// We never assert 100% on a carved or undelete result — the data could be partially overwritten.
		private string _statusKind = "info";
		private int _recoverPercent = -1;
		public string StatusKind { get => _statusKind; set { _statusKind = value; Raise(nameof(StatusKind)); } }
		public int RecoverPercent { get => _recoverPercent; set { _recoverPercent = value; Raise(nameof(PercentText)); } }
		public string PercentText => RecoverPercent >= 0 ? RecoverPercent + "%" : "";
		/// <summary>Re-read the three rendered members without changing any of them — what a language change calls.</summary>
		public void RaiseRendered() { Raise(nameof(Status)); Raise(nameof(StatusKind)); Raise(nameof(PercentText)); }
		// Recycle Bin recoveries: the data still exists as a $R file — recover = copy this path (zero risk).
		public string SourcePath = "";
		// NTFS payload:
		public bool Resident;
		public byte[]? ResidentData;
		public List<(long Lcn, long Count)> Runs = new();
		// exFAT payload:
		public bool ExFat;
		public long FirstCluster;
		public bool Contiguous;
		/// <summary>NTFS initialized size: bytes from here to <see cref="Size"/> read back as zeros whatever the clusters still hold. -1 = not known.</summary>
		public long InitializedSize = -1;
		// Deep-scan (carving) payload: an absolute byte offset on the volume.
		public bool Carved;
		public long ByteOffset;
		public event PropertyChangedEventHandler? PropertyChanged;
		private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
	}

	private sealed class NtfsScanResult
	{
		public char Letter;
		public string ImagePath = "";  // when set, the source is a disk-image file instead of a live volume
		public bool IsExFat;
		public int ClusterSize;
		public int BytesPerSector;
		public long DataAreaOffset;   // exFAT: byte offset of cluster #2
		public long FatOffset;        // exFAT: byte offset of the FAT
		public List<DeletedFile> Files = new();
		// Deep-scan checkpoint: byte offset where a (paused/stopped) carving scan left off, so it can resume later.
		public long ResumeOffset;
		public bool DeepPartial;      // true if a deep scan was stopped before reaching the end
		// MaxRecoverEntries is a cap, not a result. Every scanner simply stops adding when it is reached,
		// so the screen reported "200000 files found." — which reads as "that is all there is", the
		// very lie DeepPartial exists to prevent one line above. Derived from the count so a new cap site
		// cannot forget to set it; the NTFS scanner sets it explicitly as well, because its de-duplication
		// pass can take the count back BELOW the cap after the truncation has already happened.
		private bool _truncated;
		public bool Truncated { get => _truncated || Files.Count >= MaxRecoverEntries; set => _truncated = value; }
		// 512-byte boot sector captured at scan time — used to detect a stale session whose drive letter now points at a
		// different disk (removable letters get reused), so recovery/resume doesn't touch the wrong volume.
		public byte[]? BootSig;
		// A saved session of a live volume with no recorded boot fingerprint (an older session): nothing proves the letter still names
		// the drive it was made on, so nothing is read from the volume until the person confirms it. Not saved; set on load.
		public bool NeedsConfirmation;
		// File records whose update-sequence check failed (torn or half-written): their sector tails hold stale bytes, so what they
		// say about a file's data cannot be trusted. They are skipped and counted, never offered as recoverable.
		public int TornRecords;
		// What the scan could not see, so the screen never reads "all of it was searched" when it was not.
		public long UnreadableMftBytes;   // parts of the file table the drive would not give (bad or short reads)
		public bool MftGuessed;           // the file table could not be mapped; only a guessed stretch of it was searched
		public bool BitmapUnavailable;    // the allocation bitmap could not be read in full: recovery percentages are weaker
		public bool RecycleBinIssue;      // the Recycle Bin could not be enumerated or read in full
	}

	private NtfsScanResult? _lastScan;

	// Safety cap so listing existing + deleted files on a very large drive can't exhaust memory / freeze the grid.
	private const int MaxRecoverEntries = 200000;
	// The most directories one scan will walk. Each is read in full and its sub-directories queued, so a corrupt tree that keeps
	// producing new ones (cycles are stopped by the visited set, but a tree of fresh clusters is not) would run until the volume ends.
	private const int MaxScanDirectories = 500_000;

	// ---- Save / resume scan session (.dfscan) ----
	// Persists a whole scan (source + every file's recovery payload) so the user can close DriveForge and reopen
	// the results later, then recover without re-scanning — the source volume/image is reopened on demand.
	private sealed class SessionFileDto
	{
		public bool Deleted { get; set; }
		public string Name { get; set; } = "";
		public string Path { get; set; } = "";
		public long Size { get; set; }
		public string SizeText { get; set; } = "";
		public string ModifiedUtc { get; set; } = "";
		public string ModifiedText { get; set; } = "";
		public string Status { get; set; } = "";
		public bool Recoverable { get; set; }
		public bool Resident { get; set; }
		public string ResidentData { get; set; } = "";
		public List<long[]> Runs { get; set; } = new();
		public bool ExFat { get; set; }
		public long FirstCluster { get; set; }
		public bool Contiguous { get; set; }
		public long InitializedSize { get; set; } = -1;
		public bool Carved { get; set; }
		public long ByteOffset { get; set; }
		// SourcePath is the ENTIRE recovery payload of a Recycle Bin row (recover = copy that $R file). Omitting it
		// here used to reload those rows with an empty payload, which recovered every file as 0 bytes and still
		// reported success. StatusKind/RecoverPercent carry the honest health pill, which was likewise being lost.
		public string SourcePath { get; set; } = "";
		// v3: the status KEY. Status keeps carrying the rendered sentence, both for an older DriveForge
		// reading this file and for a v1/v2 file read by this one, where the key is all that is missing.
		public string StatusKey { get; set; } = "";
		public string StatusKind { get; set; } = "info";
		public int RecoverPercent { get; set; } = -1;
	}

	private sealed class SessionDto
	{
		// v2 added SourcePath/StatusKind/RecoverPercent. v1 files still load (their rows simply carry no SourcePath —
		// RecoverOne refuses those loudly instead of writing a 0-byte file and calling it a success).
		// v3 added StatusKey, so a reloaded row's status re-renders in the language in use rather than
		// staying in the one the scan ran in. A v1/v2 row keeps its stored sentence instead.
		public int Version { get; set; } = 3;
		public string Letter { get; set; } = "";
		public string ImagePath { get; set; } = "";
		public bool IsExFat { get; set; }
		public int ClusterSize { get; set; }
		public int BytesPerSector { get; set; }
		public long DataAreaOffset { get; set; }
		public long FatOffset { get; set; }
		public long ResumeOffset { get; set; }
		public bool DeepPartial { get; set; }
		public int TornRecords { get; set; }
		public long UnreadableMftBytes { get; set; }
		public bool MftGuessed { get; set; }
		public bool BitmapUnavailable { get; set; }
		public bool RecycleBinIssue { get; set; }
		// Truncated is DERIVED from Files.Count in memory, so a reload recomputes it by itself for as long as
		// the cap is still visible in the count. It is stored anyway for the one case the derivation cannot
		// see: the NTFS scanner's de-duplication pass can take the count back BELOW the cap after the
		// truncation has already happened, which is why that site sets it explicitly. Lost on reload, the
		// screen dropped its "only the first N are listed" suffix and read as "that is all there is" - the
		// very lie the flag exists to prevent.
		// Deliberately NOT a version bump: an older DriveForge ignores a field it does not know, whereas
		// Version = 4 would make it refuse the whole file. A v1-v3 session simply arrives without it, and a
		// missing value means false - which is exactly what happens today.
		public bool Truncated { get; set; }
		public string BootSig { get; set; } = ""; // base64 512-byte boot fingerprint, for stale-session (wrong-disk) detection
		public List<SessionFileDto> Files { get; set; } = new();
	}

	private void SaveSession(string path)
	{
		if (_lastScan == null) return;
		var dto = new SessionDto
		{
			Letter = _lastScan.Letter == '\0' ? "" : _lastScan.Letter.ToString(),
			ImagePath = _lastScan.ImagePath, IsExFat = _lastScan.IsExFat,
			ClusterSize = _lastScan.ClusterSize, BytesPerSector = _lastScan.BytesPerSector,
			DataAreaOffset = _lastScan.DataAreaOffset, FatOffset = _lastScan.FatOffset,
			ResumeOffset = _lastScan.ResumeOffset, DeepPartial = _lastScan.DeepPartial, Truncated = _lastScan.Truncated, TornRecords = _lastScan.TornRecords, UnreadableMftBytes = _lastScan.UnreadableMftBytes, MftGuessed = _lastScan.MftGuessed, BitmapUnavailable = _lastScan.BitmapUnavailable, RecycleBinIssue = _lastScan.RecycleBinIssue,
			BootSig = _lastScan.BootSig != null ? Convert.ToBase64String(_lastScan.BootSig) : "",
		};
		foreach (var f in _lastScan.Files)
			dto.Files.Add(new SessionFileDto
			{
				Deleted = f.Deleted, Name = f.Name, Path = f.Path, Size = f.Size, SizeText = f.SizeText,
				ModifiedUtc = f.ModifiedUtc?.ToString("o") ?? "", ModifiedText = f.ModifiedText, Status = f.Status,
				Recoverable = f.Recoverable, Resident = f.Resident,
				ResidentData = f.ResidentData != null ? Convert.ToBase64String(f.ResidentData) : "",
				Runs = f.Runs.Select(r => new[] { r.Lcn, r.Count }).ToList(),
				InitializedSize = f.InitializedSize, ExFat = f.ExFat, FirstCluster = f.FirstCluster, Contiguous = f.Contiguous, Carved = f.Carved, ByteOffset = f.ByteOffset,
				SourcePath = f.SourcePath, StatusKey = f.StatusKey, StatusKind = f.StatusKind, RecoverPercent = f.RecoverPercent,
			});
		// Into a sibling first, then swapped in: a full disk or a crash halfway must not leave a half-written file where the last good session was.
		string tmp = path + ".tmp";
		try
		{
			File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(dto));
			File.Move(tmp, path, true);
		}
		catch { try { File.Delete(tmp); } catch { } throw; }
	}

	private const int MaxSessionRunsPerFile = 100_000;
	private const long MaxSessionBytes = 256L << 20;

	/// <summary>Could a real volume have this geometry? Zero means "not recorded" (a v1 session), which is allowed.</summary>
	internal static bool SessionGeometryIsPlausible(int clusterSize, int bytesPerSector, long dataAreaOffset, long fatOffset, long resumeOffset) =>
		(clusterSize == 0 || (clusterSize >= 512 && clusterSize <= 32 * 1024 * 1024 && (clusterSize & (clusterSize - 1)) == 0))
		&& (bytesPerSector == 0 || bytesPerSector is 512 or 1024 or 2048 or 4096)
		&& dataAreaOffset >= 0 && fatOffset >= 0 && resumeOffset >= 0;

	private NtfsScanResult LoadSession(string path)
	{
		// A session is a few megabytes at most; one far beyond that is read into a string, then an object graph several times its size, before any cap applies.
		if (new FileInfo(path).Length > MaxSessionBytes) throw new UserFacingIoException(L("ErrSessionBad"));
		var dto = System.Text.Json.JsonSerializer.Deserialize<SessionDto>(File.ReadAllText(path)) ?? throw new UserFacingIoException(L("ErrSessionBad"));
		if (dto.Version > 3) throw new UserFacingIoException(string.Format(L("ErrSessionNewer"), dto.Version));
		// A session file is as untrusted as the disk it describes (it can be edited, truncated, or come from somewhere else). Every number
		// below is later used as a length, an offset or a loop bound, so a geometry no real volume has is refused before it is used.
		if (!SessionGeometryIsPlausible(dto.ClusterSize, dto.BytesPerSector, dto.DataAreaOffset, dto.FatOffset, dto.ResumeOffset)) throw new UserFacingIoException(L("ErrSessionBad"));
		var scan = new NtfsScanResult
		{
			Letter = string.IsNullOrEmpty(dto.Letter) ? '\0' : dto.Letter[0],
			ImagePath = dto.ImagePath ?? "", IsExFat = dto.IsExFat,
			ClusterSize = dto.ClusterSize, BytesPerSector = dto.BytesPerSector,
			DataAreaOffset = dto.DataAreaOffset, FatOffset = dto.FatOffset,
			ResumeOffset = dto.ResumeOffset, DeepPartial = dto.DeepPartial, Truncated = dto.Truncated, TornRecords = dto.TornRecords, UnreadableMftBytes = dto.UnreadableMftBytes, MftGuessed = dto.MftGuessed, BitmapUnavailable = dto.BitmapUnavailable, RecycleBinIssue = dto.RecycleBinIssue,
			BootSig = string.IsNullOrEmpty(dto.BootSig) ? null : Convert.FromBase64String(dto.BootSig),
		};
		if (dto.Files.Count > MaxRecoverEntries) scan.Truncated = true;   // the cap the scans obey; a file past it is not read
		foreach (var d in dto.Files.Take(MaxRecoverEntries))
		{
			if (d.Size < 0 || d.FirstCluster < 0 || d.ByteOffset < 0) continue;   // no real row has a negative length or position
			var f = new DeletedFile
			{
				Deleted = d.Deleted, Name = d.Name, Path = d.Path, Size = d.Size, SizeText = d.SizeText,
				ModifiedUtc = DateTime.TryParse(d.ModifiedUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt) ? dt : null,
				ModifiedText = d.ModifiedText, StatusKey = d.StatusKey ?? "", StatusText = d.Status ?? "", Recoverable = d.Recoverable, Resident = d.Resident,
				ResidentData = string.IsNullOrEmpty(d.ResidentData) ? null : Convert.FromBase64String(d.ResidentData),
				InitializedSize = d.InitializedSize, ExFat = d.ExFat, FirstCluster = d.FirstCluster, Contiguous = d.Contiguous, Carved = d.Carved, ByteOffset = d.ByteOffset,
				SourcePath = IsRecycleBinPath(d.SourcePath) ? d.SourcePath! : "", StatusKind = string.IsNullOrEmpty(d.StatusKind) ? "info" : d.StatusKind,
				RecoverPercent = d.RecoverPercent,
			};
			if (d.Runs != null) foreach (var r in d.Runs.Take(MaxSessionRunsPerFile)) if (r.Length >= 2 && r[1] > 0 && r[0] >= -1) f.Runs.Add((r[0], r[1]));
			scan.Files.Add(f);
		}
		// Rows that need the volume (not plain Recycle Bin copies) cannot be trusted to a drive letter alone.
		scan.NeedsConfirmation = scan.Letter != '\0' && string.IsNullOrEmpty(scan.ImagePath)
			&& (scan.BootSig == null || scan.BootSig.Length != 512) && scan.Files.Any(f => string.IsNullOrEmpty(f.SourcePath));
		return scan;
	}

	// Raw, sector-aligned reader over a volume handle (\\.\X:).
	private sealed class VolumeReader : IDisposable
	{
		private readonly FileStream _fs;
		public VolumeReader(SafeFileHandle handle) { _fs = new FileStream(handle, FileAccess.Read); }
		public VolumeReader(string imagePath) { _fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20); }
		public byte[] Read(long offset, int length) => Read(offset, length, out _);
		// Like Read, but reports how many real bytes were available (the tail is still zero-padded). Callers that
		// must not invent data past end-of-device / a bad sector use `got` to stop instead of trusting the buffer.
		public byte[] Read(long offset, int length, out int got)
		{
			// Align to 4096, not 512: a \\.\X: volume handle does non-cached I/O, which requires the offset AND length to
			// be multiples of the LOGICAL sector size. 4096-aligned reads are also 512-aligned, so this is correct on
			// 512n/512e drives yet also works on true 4Kn (4096 logical-sector) drives where 512 alignment throws.
			const int sector = 4096;
			long alignedStart = offset - (offset % sector);
			int pad = (int)(offset - alignedStart);
			int toRead = ((pad + length + sector - 1) / sector) * sector;
			byte[] raw = new byte[toRead];
			_fs.Seek(alignedStart, SeekOrigin.Begin);
			int read = 0;
			while (read < toRead) { int r = _fs.Read(raw, read, toRead - read); if (r <= 0) break; read += r; }
			byte[] result = new byte[length];
			got = Math.Min(length, Math.Max(0, read - pad));
			Array.Copy(raw, pad, result, 0, got);
			return result;
		}
		// Reads straight into a caller buffer at a sector-aligned offset (used for fast bulk MFT reads).
		public int ReadInto(long alignedOffset, byte[] buffer, int count)
		{
			_fs.Seek(alignedOffset, SeekOrigin.Begin);
			int got = 0;
			while (got < count) { int r = _fs.Read(buffer, got, count - got); if (r <= 0) break; got += r; }
			return got;
		}
		public void Dispose() => _fs.Dispose();
	}

	// A read that survives bad sectors, for the scans: the whole range at once when the drive allows it, otherwise
	// in 64 KiB pieces and then 4 KiB ones, with zeros only where nothing could be read. Without it one bad sector
	// threw out of the scan and took every file already found with it — on the failing drives this screen is for.
	// nothingReadable says the whole range failed, which is what a drive that has been unplugged looks like.
	private static byte[] ReadAroundBadSectors(Func<long, int, byte[]> read, long offset, int length, Func<bool> giveUp,
		out int badPieces, out bool nothingReadable)
	{
		badPieces = 0; nothingReadable = false;
		try { return read(offset, length); }
		catch (IOException) { }
		var result = new byte[length];
		int goodPieces = 0;
		for (int big = 0; big < length && !giveUp(); big += 64 << 10)
		{
			int bigLen = Math.Min(64 << 10, length - big);
			try { Array.Copy(read(offset + big, bigLen), 0, result, big, bigLen); goodPieces++; continue; }
			catch (IOException) { }
			for (int off = big; off < big + bigLen && !giveUp(); off += 4096)
			{
				int len = Math.Min(4096, big + bigLen - off);
				try { Array.Copy(read(offset + off, len), 0, result, off, len); goodPieces++; }
				catch (IOException) { badPieces++; }
			}
		}
		nothingReadable = goodPieces == 0 && badPieces > 0;
		return result;
	}

	private VolumeReader OpenVolume(char letter)
	{
		var h = CreateFile($"\\\\.\\{char.ToUpperInvariant(letter)}:", GenericRead, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
		if (h.IsInvalid) throw new UserFacingIoException(string.Format(L("ErrOpenVolumeRead"), letter));
		// Without this the file system refuses reads past its own end (NTFS keeps a copy of the boot sector there).
		DeviceIoControl(h, 0x00090083u /*FSCTL_ALLOW_EXTENDED_DASD_IO*/, null, 0, Array.Empty<byte>(), 0, out _, IntPtr.Zero);
		return new VolumeReader(h);
	}

	// The whole drive, not one partition of it. Same wrapper: VolumeReader already aligns every read to 4096, which
	// a raw device handle requires just as a volume handle does.
	private VolumeReader OpenPhysicalDisk(int diskNumber)
	{
		var h = CreateFile($"\\\\.\\PhysicalDrive{diskNumber}", GenericRead, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
		if (h.IsInvalid) throw new UserFacingIoException(string.Format(L("ErrOpenDiskNumRead"), diskNumber));
		return new VolumeReader(h);
	}

	// Opens whichever source a scan came from: a live volume, or a disk-image file.
	private VolumeReader OpenSource(NtfsScanResult g)
	{
		if (!string.IsNullOrEmpty(g.ImagePath)) return new VolumeReader(g.ImagePath);
		if (g.NeedsConfirmation) throw new UserFacingIoException(string.Format(L("ErrNoFingerprint"), g.Letter));
		var vr = OpenVolume(g.Letter);
		// A saved session can be reopened after the original drive is gone; removable-media letters get reused, so the
		// letter may now point to a DIFFERENT disk. Recovering with the saved raw offsets against the wrong volume yields
		// garbage counted as success — verify the boot sector still matches the one captured at scan time.
		if (g.BootSig != null && g.BootSig.Length == 512)
		{
			byte[] cur = vr.Read(0, 512);
			if (!cur.AsSpan().SequenceEqual(g.BootSig))
			{
				vr.Dispose();
				throw new UserFacingIoException(string.Format(L("ErrWrongDiskRecover"), g.Letter));
			}
		}
		return vr;
	}

	// Returns false if a sector's update-sequence sentinel does NOT match the record USN — a torn / partially-updated
	// record whose sector tails hold stale bytes. Callers that must not parse inconsistent data (the destructive clone)
	// skip such a record; the recovery scanner ignores the result (best-effort). true = consistent / nothing to verify.
	private static bool ApplyFixup(byte[] rec, int baseOff, int recSize, int bytesPerSector)
	{
		int usaOff = BitConverter.ToUInt16(rec, baseOff + 0x04);
		int usaCount = BitConverter.ToUInt16(rec, baseOff + 0x06);
		if (usaCount < 1) return true;
		// usaOff comes from the (possibly corrupt) record header; a garbage value would read the USN out of bounds and
		// crash the whole scan on a damaged volume — the exact case recovery runs on. Skip the fixup best-effort instead.
		if (baseOff + usaOff + 2 > rec.Length || baseOff + usaOff < 0) return true;
		if (usaOff < 0x2A || usaOff + 2 * usaCount > recSize) return false;   // the array lies inside the record, after its header (0x2A on old NTFS 1.2 volumes, 0x30 since); one that reaches into the next record is not a record
		ushort usn = BitConverter.ToUInt16(rec, baseOff + usaOff);
		bool consistent = true;
		for (int i = 1; i < usaCount; i++)
		{
			int sectorEnd = baseOff + i * bytesPerSector - 2;
			int usaEntry = baseOff + usaOff + i * 2;
			if (sectorEnd + 2 > baseOff + recSize || usaEntry + 2 > rec.Length || sectorEnd + 2 > rec.Length) break;
			if (BitConverter.ToUInt16(rec, sectorEnd) == usn)
			{
				rec[sectorEnd] = rec[usaEntry];
				rec[sectorEnd + 1] = rec[usaEntry + 1];
			}
			else consistent = false;   // sentinel mismatch = torn / partially-updated multi-sector record
		}
		return consistent;
	}

	/// <summary>
	/// Does an attribute of <paramref name="attrLen"/> bytes at <paramref name="attrOff"/> end inside the record that ends at
	/// <paramref name="end"/>? Compared as <c>attrLen > end - attrOff</c>: the sum <c>attrOff + attrLen</c> wraps to a negative number for a
	/// length near int.MaxValue, which then passed the old check and made the walk read before the buffer.
	/// </summary>
	/// <summary>
	/// Keeps the MFT runs that lie inside a volume of <paramref name="volumeClusters"/> clusters and shortens the last one that would
	/// run past the end; the total scanned never exceeds the volume. A volume size that is zero or negative (a damaged boot sector)
	/// leaves the runs alone: the cap is for runs that contradict a size we can trust, and recovery on a damaged volume is the case it is for.
	/// </summary>
	internal static List<(long Lcn, long Count)> ClampMftRuns(List<(long Lcn, long Count)> runs, long volumeClusters)
	{
		if (volumeClusters <= 0) return runs;
		var kept = new List<(long Lcn, long Count)>();
		long total = 0;
		foreach (var (lcn, count) in runs)
		{
			if (total >= volumeClusters) break;
			long room = volumeClusters - total;
			if (lcn >= 0 && lcn >= volumeClusters) continue;   // starts beyond the volume
			long take = Math.Min(count, room);
			if (lcn >= 0) take = Math.Min(take, volumeClusters - lcn);
			if (take <= 0) continue;
			kept.Add((lcn, take));
			total += take;
		}
		return kept;
	}

	private static bool AttributeFits(int attrOff, int attrLen, int end) => attrLen > 0 && attrOff >= 0 && attrOff <= end && attrLen <= end - attrOff;

	private static List<(long Lcn, long Count)> DecodeRuns(byte[] rec, int pos, int end)
	{
		var runs = new List<(long, long)>();
		long lcn = 0;
		while (pos < end && pos < rec.Length)
		{
			byte header = rec[pos++];
			if (header == 0) break;
			int lenBytes = header & 0x0F, offBytes = (header >> 4) & 0x0F;
			// Bound against the attribute's own mapping-pairs end, not the whole record — otherwise a run header at
			// the tail with no 0x00 terminator decodes length/offset bytes out of the NEXT attribute into a bogus run.
			// A real run length/offset field is at most 8 bytes; a nibble >8 (corruption/bit-rot) would make the shift
			// below reach >=64 and wrap (C# masks the count &0x3F), silently corrupting the count/LCN — reject it.
			if (lenBytes == 0 || lenBytes > 8 || offBytes > 8 || pos + lenBytes + offBytes > end || pos + lenBytes + offBytes > rec.Length) break;
			long count = 0;
			for (int i = 0; i < lenBytes; i++) count |= (long)rec[pos + i] << (8 * i);
			pos += lenBytes;
			// A length of zero or one that has wrapped negative is corruption, not a run; stop here rather than build on it.
			if (count <= 0) break;
			if (offBytes == 0) { runs.Add((-1, count)); }
			else
			{
				long delta = 0;
				for (int i = 0; i < offBytes; i++) delta |= (long)rec[pos + i] << (8 * i);
				if (offBytes < 8 && (rec[pos + offBytes - 1] & 0x80) != 0) delta |= -1L << (8 * offBytes);   // offBytes==8: the full 64-bit delta is already assembled, no sign-extend (and -1L<<64 would wrap to -1)
				pos += offBytes;
				// A negative position is not a SPARSE run (sparse is "no offset bytes"): it is a corrupt delta, and treating it as
				// sparse made recovery write zeros for data that was never there. An overflowing sum is the same corruption.
				long next;
				try { next = checked(lcn + delta); } catch (OverflowException) { break; }
				if (next < 0) break;
				lcn = next;
				runs.Add((lcn, count));
			}
		}
		return runs;
	}

	/// <summary>Byte position on the volume of MFT record <paramref name="record"/>, found through the MFT's own extents; -1 when no extent covers it. Without any extent (nothing to go by) it answers -1 and the allocation check is simply skipped, as it is when the bitmap cannot be read.</summary>
	/// <summary>Where the files carved BEFORE a resume point end. A resumed scan starts with a clean skip range, so a 100 MB file carved up to the stop would be scanned again inside, listing every embedded picture as a separate result and spending the entry limit on them.</summary>
	internal static long CarvedUntil(IEnumerable<DeletedFile> files, long resumeOffset)
	{
		long end = 0;
		foreach (var f in files)
			if (f.Carved && f.ByteOffset >= 0 && f.ByteOffset < resumeOffset && f.Size > 0 && f.Size <= long.MaxValue - f.ByteOffset)
				end = Math.Max(end, f.ByteOffset + f.Size);
		return end;
	}

	internal static long MftRecordOffset(List<(long Lcn, long Count)>? mftRuns, int clusterSize, long record, int recSize)
	{
		if (clusterSize <= 0 || recSize <= 0 || record < 0) return -1;
		if (mftRuns == null || mftRuns.Count == 0) return -1;
		long inMft = record * recSize;
		foreach (var (lcn, count) in mftRuns)
		{
			if (lcn < 0 || count <= 0) continue;
			long runBytes = count * (long)clusterSize;
			if (inMft + recSize <= runBytes) return lcn * (long)clusterSize + inMft;
			if (inMft < runBytes) return -1;   // a record straddling two extents is not one we can read in one piece
			inMft -= runBytes;
		}
		return -1;
	}

	private static List<(long Lcn, long Count)> ReadMftRuns(VolumeReader vr, long mftByteOffset, int mftRecordSize, int bytesPerSector)
	{
		byte[] rec = vr.Read(mftByteOffset, mftRecordSize);
		if (rec.Length < 4 || rec[0] != (byte)'F' || rec[1] != (byte)'I' || rec[2] != (byte)'L' || rec[3] != (byte)'E') return new List<(long Lcn, long Count)>();   // not an MFT record: no runs to believe
		ApplyFixup(rec, 0, mftRecordSize, bytesPerSector);
		int attrOff = BitConverter.ToUInt16(rec, 0x14);
		int guard = 0;
		while (attrOff + 8 <= rec.Length && guard++ < 64)
		{
			uint type = BitConverter.ToUInt32(rec, attrOff);
			if (type == 0xFFFFFFFF) break;
			int attrLen = BitConverter.ToInt32(rec, attrOff + 0x04);
			if (!AttributeFits(attrOff, attrLen, rec.Length)) break;   // don't overrun the record on a malformed attrLen
			if (type == 0x80 && attrOff + 0x22 <= rec.Length && rec[attrOff + 0x08] != 0)   // bound the non-res flag + mapping-pairs-offset reads
			{
				int runOff = BitConverter.ToUInt16(rec, attrOff + 0x20);
				return DecodeRuns(rec, attrOff + runOff, attrOff + attrLen);
			}
			attrOff += attrLen;
		}
		return new List<(long, long)>();
	}

	private static DateTime? FileTimeToDate(long ft)
	{
		try { return ft > 0 ? DateTime.FromFileTimeUtc(ft) : (DateTime?)null; } catch { return null; }
	}

	// ---- NTFS scan (bulk-read for speed; resolves paths and dates) ----
	private NtfsScanResult ScanNtfs(char letter, VolumeReader vr, byte[] boot, CancellationToken ct, Action<int> progress)
	{
		int bytesPerSector = BitConverter.ToUInt16(boot, 0x0B);
		int sectorsPerCluster = boot[0x0D];
		// Real geometry only: a damaged boot sector can claim 65 535-byte sectors and 255-sector clusters, and the buffers sized from that run to gigabytes.
		if (bytesPerSector is not (512 or 1024 or 2048 or 4096) || sectorsPerCluster == 0 || sectorsPerCluster > 128 || (sectorsPerCluster & (sectorsPerCluster - 1)) != 0) throw new UserFacingIoException(string.Format(L("ErrBootSector"), "NTFS"));
		int clusterSize = bytesPerSector * sectorsPerCluster;
		long mftStartCluster = BitConverter.ToInt64(boot, 0x30);
		sbyte cpr = unchecked((sbyte)boot[0x40]);
		// A negative value is a shift count, and C# masks those: 0xE0 (-32) would give 1. Only real record sizes (256 B to 1 MiB) count.
		int recSize = cpr > 0 ? cpr * clusterSize : (-cpr >= 8 && -cpr <= 20 ? 1 << (-cpr) : 1024);
		if (recSize < 512 || recSize > 1 << 20) recSize = 1024;

		long mftByteOffset = mftStartCluster * (long)clusterSize;
		var mftRuns = ReadMftRuns(vr, mftByteOffset, recSize, bytesPerSector);
		// The boot sector says how many sectors the volume has; a run that starts beyond it, or a count that would take the scan past
		// it, is damage. Without this a single run count of 2^63 made the scan walk nonexistent clusters until it was cancelled.
		mftRuns = ClampMftRuns(mftRuns, BitConverter.ToInt64(boot, 0x28) / sectorsPerCluster);
		bool mftGuessed = mftRuns.Count == 0;
		if (mftGuessed) mftRuns.Add((mftStartCluster, 64)); // fallback

		var result = new NtfsScanResult { Letter = letter, ClusterSize = clusterSize, BytesPerSector = bytesPerSector, MftGuessed = mftGuessed };
		var deleted = new List<(DeletedFile f, long parent)>();
		var dirNames = new Dictionary<long, (string name, long parent)>();

		long totalClusters = mftRuns.Where(r => r.Lcn >= 0).Sum(r => r.Count);
		long doneClusters = 0;
		int recsPerCluster = Math.Max(1, clusterSize / recSize);
		long globalIndex = 0;
		// Read the MFT run by run, in big chunks (fast sequential I/O instead of per-record seeks).
		const int chunkClusters = 256;
		foreach (var (lcn, count) in mftRuns)
		{
			if (ct.IsCancellationRequested) break;
			if (lcn < 0) { globalIndex += count * recsPerCluster; continue; }
			long c = 0;
			while (c < count)
			{
				if (ct.IsCancellationRequested) break;
				int take = (int)Math.Min(chunkClusters, count - c);
				int bytes = take * clusterSize;
				// Bad sectors inside the file table cost the records in them, not the whole scan.
				// A read that returns fewer bytes than asked is a bad read too: the rest would be zero padding that parses as empty records.
				byte[] buf = ReadAroundBadSectors((o, l) => { var b = vr.Read(o, l, out int got); if (got < l) throw new IOException(); return b; },
					(lcn + c) * (long)clusterSize, bytes, () => ct.IsCancellationRequested, out int badPieces, out bool nothingReadable);
				result.UnreadableMftBytes += nothingReadable ? bytes : badPieces * 4096L;
				int recsInBuf = bytes / recSize;
				for (int r = 0; r < recsInBuf; r++)
				{
					long idx = globalIndex + r;
					int off = r * recSize;
					if (off + 0x30 > buf.Length) break;
					if (buf[off] != (byte)'F' || buf[off + 1] != (byte)'I' || buf[off + 2] != (byte)'L' || buf[off + 3] != (byte)'E') continue;
					if (!ApplyFixup(buf, off, recSize, bytesPerSector)) { result.TornRecords++; continue; }
					ushort flags = BitConverter.ToUInt16(buf, off + 0x16);
					bool inUse = (flags & 0x01) != 0;
					bool isDir = (flags & 0x02) != 0;

					// Collect directory names (in-use or not) so we can rebuild paths.
					if (isDir)
					{
						var (dn, dp) = ReadNameAndParent(buf, off, recSize);
						if (!string.IsNullOrEmpty(dn)) dirNames[idx] = (dn, dp);
						continue;
					}
					if (inUse) continue;

					if (idx < 16) continue; // skip NTFS metafiles ($MFT, $LogFile, …)
					var df = ParseDeletedRecord(buf, off, recSize, out long parent);
					if (df == null || string.IsNullOrWhiteSpace(df.Name) || df.Name.StartsWith("$")) continue;
					if (df.Size <= 0 && !df.Resident) continue; // nothing to recover
					if (deleted.Count < MaxRecoverEntries) deleted.Add((df, parent));
				}
				globalIndex += recsInBuf;
				c += take; doneClusters += take;
				if (totalClusters > 0) progress((int)(doneClusters * 100 / totalClusters));
			}
		}

		// The collecting loop above stopped adding at the cap. Record it HERE, before the de-duplication pass:
		// that pass can bring Files.Count back under the cap, at which point nothing is left to notice.
		if (deleted.Count >= MaxRecoverEntries) result.Truncated = true;
		// Resolve full paths from the parent chain (root = index 5).
		foreach (var (f, parent) in deleted)
		{
			f.Path = ResolvePath(parent, dirNames) + f.Name;
			result.Files.Add(f);
		}
		result.BitmapUnavailable = !AnnotateNtfsHealth(vr, mftByteOffset, recSize, bytesPerSector, clusterSize, result.Files, mftRuns);
		result.Files = result.Files
			.GroupBy(f => f.Path + "|" + f.Size)
			// Pick the BEST record in each duplicate group, not whichever the MFT happened to list first. Repeatedly
			// saving+deleting the same path at the same size (config/office/DB temp files) leaves several deleted
			// records; taking First() let a stale, unrecoverable one shadow a perfectly recoverable copy. Health is
			// already annotated above, so Recoverable/RecoverPercent are meaningful here.
			.Select(g => g.OrderByDescending(f => f.Recoverable)
						  .ThenByDescending(f => f.RecoverPercent)
						  .ThenByDescending(f => f.ModifiedUtc ?? DateTime.MinValue)
						  .First())
			.OrderByDescending(f => f.Recoverable).ThenByDescending(f => f.ModifiedUtc ?? DateTime.MinValue).ToList();
		progress(100);
		return result;
	}

	private static string ResolvePath(long parent, Dictionary<long, (string name, long parent)> dirs)
	{
		var parts = new List<string>();
		var seen = new HashSet<long>();
		long cur = parent;
		// Walk parent->root. A visited-set gives O(1) cycle protection (corrupt MFT parent loop) WITHOUT capping
		// legitimate depth — the old fixed `guard < 64` silently dropped the top of trees deeper than 64 levels,
		// misplacing files (the raw clone engine reuses this to build target paths).
		while (cur != 5 && seen.Add(cur) && dirs.TryGetValue(cur, out var d))
		{
			parts.Add(d.name);
			cur = d.parent;
		}
		parts.Reverse();
		return parts.Count > 0 ? string.Join("\\", parts) + "\\" : "";
	}

	private static (string name, long parent) ReadNameAndParent(byte[] buf, int baseOff, int recSize)
	{
		int attrOff = baseOff + BitConverter.ToUInt16(buf, baseOff + 0x14);
		int end = baseOff + recSize;
		string best = ""; int bestRank = -1; long parent = 5; int guard = 0;
		while (attrOff + 8 <= end && guard++ < 64)
		{
			uint type = BitConverter.ToUInt32(buf, attrOff);
			if (type == 0xFFFFFFFF) break;
			int attrLen = BitConverter.ToInt32(buf, attrOff + 0x04);
			if (!AttributeFits(attrOff, attrLen, end)) break;
			if (type == 0x30)
			{
				int c = attrLen >= 0x16 ? attrOff + BitConverter.ToUInt16(buf, attrOff + 0x14) : attrOff + attrLen;   // a stub too short to hold the field has no value
				if (c + 0x42 <= attrOff + attrLen)
				{
					int nameLen = buf[c + 0x40]; int ns = buf[c + 0x41]; int nb = nameLen * 2;
					if (c + 0x42 + nb <= attrOff + attrLen)
					{
						string nm = Encoding.Unicode.GetString(buf, c + 0x42, nb);
						int rank = ns == 1 || ns == 3 ? 3 : ns == 0 ? 2 : 1;
						if (rank > bestRank) { bestRank = rank; best = nm; parent = BitConverter.ToInt64(buf, c) & 0xFFFFFFFFFFFF; }
					}
				}
			}
			attrOff += attrLen;
		}
		return (best, parent);
	}

	private DeletedFile? ParseDeletedRecord(byte[] buf, int baseOff, int recSize, out long parent)
	{
		parent = 5;
		var df = new DeletedFile();
		string bestName = ""; int bestNs = -1; bool haveData = false;
		int attrOff = baseOff + BitConverter.ToUInt16(buf, baseOff + 0x14);
		int end = baseOff + recSize;
		int guard = 0;
		while (attrOff + 8 <= end && guard++ < 96)
		{
			uint type = BitConverter.ToUInt32(buf, attrOff);
			if (type == 0xFFFFFFFF) break;
			int attrLen = BitConverter.ToInt32(buf, attrOff + 0x04);
			if (!AttributeFits(attrOff, attrLen, end)) break;
			int attrEnd = attrOff + attrLen;   // every value below must lie inside THIS attribute, not merely inside the buffer

			if (type == 0x10) // $STANDARD_INFORMATION → timestamps
			{
				int c = attrLen >= 0x16 ? attrOff + BitConverter.ToUInt16(buf, attrOff + 0x14) : attrOff + attrLen;   // a stub too short to hold the field has no value
				if (c + 0x20 <= attrEnd)
				{
					var modified = FileTimeToDate(BitConverter.ToInt64(buf, c + 0x08));
					if (modified.HasValue) df.ModifiedUtc = modified;
				}
			}
			else if (type == 0x30) // $FILE_NAME
			{
				int c = attrLen >= 0x16 ? attrOff + BitConverter.ToUInt16(buf, attrOff + 0x14) : attrOff + attrLen;   // a stub too short to hold the field has no value
				if (c + 0x42 <= attrEnd)
				{
					int nameLen = buf[c + 0x40]; int ns = buf[c + 0x41]; int nb = nameLen * 2;
					if (c + 0x42 + nb <= attrEnd)
					{
						string nm = Encoding.Unicode.GetString(buf, c + 0x42, nb);
						int rank = ns == 1 || ns == 3 ? 3 : ns == 0 ? 2 : 1;
						if (rank > bestNs) { bestNs = rank; bestName = nm; parent = BitConverter.ToInt64(buf, c) & 0xFFFFFFFFFFFF; }
					}
				}
			}
			else if (type == 0x80 && attrOff + 0x0E <= end && buf[attrOff + 0x09] == 0) // unnamed $DATA
			{
				ushort af = BitConverter.ToUInt16(buf, attrOff + 0x0C);
				bool compEnc = (af & 0x4001) != 0;
				bool nonRes = buf[attrOff + 0x08] != 0;
				if (!nonRes && attrOff + 0x16 <= end)   // resident header reads reach attrOff+0x16; bound them (torn record with a tiny attrLen)
				{
					int len = BitConverter.ToInt32(buf, attrOff + 0x10);
					int c = attrLen >= 0x16 ? attrOff + BitConverter.ToUInt16(buf, attrOff + 0x14) : attrOff + attrLen;   // a stub too short to hold the field has no value
					// Bound the resident value by the END OF THE MFT RECORD, not the 1 MB read chunk: a corrupt length
					// field on a torn MFT would otherwise pass and copy up to ~1 MB of the NEXT records' bytes into a
					// bogus "notes.txt". Compute in LONG so a near-int.MaxValue `len` can't overflow c+len to a
					// negative int that slips under the bound and then throws OutOfMemory on new byte[len].
					if (len >= 0 && (long)c + len <= Math.Min((long)buf.Length, (long)attrEnd))
					{
						df.Resident = true; df.ResidentData = new byte[len];
						Array.Copy(buf, c, df.ResidentData, 0, len);
						df.Size = len; df.Recoverable = !compEnc;
						df.StatusKey = compEnc ? "RfStCompEnc" : "RfStResident";
						haveData = true;
					}
				}
				else if (nonRes && attrOff + 0x38 <= end)   // non-resident reads reach attrOff+0x38 (real size @ +0x30, 8 bytes)
				{
					long real = BitConverter.ToInt64(buf, attrOff + 0x30);
					int runOff = BitConverter.ToUInt16(buf, attrOff + 0x20);
					df.Runs = DecodeRuns(buf, attrOff + runOff, attrOff + attrLen);
					df.Size = real;
					if (attrOff + 0x40 <= end) { long init = BitConverter.ToInt64(buf, attrOff + 0x38); if (init >= 0 && init < real) df.InitializedSize = init; }
					bool sparse = df.Runs.Any(r => r.Lcn < 0);
					df.Recoverable = !compEnc && df.Runs.Count > 0;
					df.StatusKey = compEnc ? "RfStCompEnc" : sparse ? "RfStSparse" : df.Runs.Count > 1 ? "RfStFragmented" : "RfStOk";
					haveData = true;
				}
			}
			attrOff += attrLen;
		}
		if (!haveData) { df.Recoverable = false; df.StatusKey = "RfStNoData"; }
		df.Name = bestName;
		df.SizeText = FormatBytes(df.Size);
		if (df.ModifiedUtc.HasValue) df.ModifiedText = df.ModifiedUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
		return df;
	}

	// ---- Honest recoverability scoring ----
	// Conservative on purpose: free clusters can already have been partially rewritten and re-freed, so we never
	// claim 100% for an undelete. overwrittenFrac<0 means "unknown" (no bitmap) -> a heuristic from how it was found.
	private static void ApplyHealth(DeletedFile f, double overwrittenFrac, bool fragmented)
	{
		if (f.Carved) { f.StatusKind = "warn"; f.RecoverPercent = 70; return; }     // carving can't prove the bytes aren't fragmented
		if (!f.Recoverable) { f.StatusKind = "bad"; f.RecoverPercent = 0; return; }
		if (overwrittenFrac < 0) { f.StatusKind = "good"; f.RecoverPercent = fragmented ? 80 : 90; return; }
		if (overwrittenFrac <= 0.001) { f.StatusKind = "good"; f.RecoverPercent = fragmented ? 85 : 95; }
		else if (overwrittenFrac < 0.5) { f.StatusKind = "warn"; f.RecoverPercent = (int)Math.Round((1 - overwrittenFrac) * 90); }
		else { f.StatusKind = "bad"; f.RecoverPercent = (int)Math.Round((1 - overwrittenFrac) * 60); }
	}

	// NTFS: read the $Bitmap metafile (MFT entry 6) and check each deleted file's clusters — any now-allocated
	// cluster means the data was partially reused, so the recoverability score drops honestly.
	// Returns whether the allocation bitmap could be read IN FULL; without it the percentages rest on less evidence.
	private bool AnnotateNtfsHealth(VolumeReader vr, long mftByteOffset, int recSize, int bytesPerSector, int clusterSize, List<DeletedFile> files, List<(long Lcn, long Count)>? mftRuns = null)
	{
		byte[]? bm = null;
		try
		{
			// Entry 6 is $Bitmap, and it lives wherever the MFT puts record 6: in a fragmented MFT that is not "6 records after the first cluster".
			long bitmapRecord = MftRecordOffset(mftRuns, clusterSize, 6, recSize);
			var runs = bitmapRecord >= 0 ? ReadMftRuns(vr, bitmapRecord, recSize, bytesPerSector) : new List<(long Lcn, long Count)>();
			if (runs.Count > 0)
			{
				using var ms = new MemoryStream();
				foreach (var (lcn, count) in runs)
				{
					if (lcn < 0) continue;
					long bytes = count * (long)clusterSize, off = lcn * (long)clusterSize, done = 0;
					while (done < bytes && ms.Length < (512L << 20)) { int chunk = (int)Math.Min(4 << 20, bytes - done); var piece = vr.Read(off + done, chunk, out int got); if (got < chunk) throw new IOException(); ms.Write(piece, 0, chunk); done += chunk; }   // a short read pads with zeros, which would read as "free"
				}
				bm = ms.ToArray(); // raw allocation bitmap, tested manually — BitArray's ctor overflows Int32 past ~256MB
			}
		}
		catch { bm = null; }
		bool IsUsed(long c) => bm != null && c >= 0 && (c >> 3) < bm.LongLength && (bm[(int)(c >> 3)] & (1 << (int)(c & 7))) != 0;
		foreach (var f in files)
		{
			if (f.Carved) { ApplyHealth(f, -1, false); continue; }
			if (f.Resident) { f.StatusKind = f.Recoverable ? "good" : "bad"; f.RecoverPercent = f.Recoverable ? 92 : 0; continue; }
			bool fragmented = f.Runs.Count(r => r.Lcn >= 0) > 1;
			if (bm == null || !f.Recoverable || f.Runs.Count == 0) { ApplyHealth(f, -1, fragmented); continue; }
			long totalC = 0, usedC = 0;
			foreach (var (lcn, count) in f.Runs)
			{
				if (lcn < 0) continue;
				// Bound the walk to the volume's real cluster count (bitmap size): a corrupt data-run length (DecodeRuns
				// does not clamp `count`, which can be up to 2^63) would otherwise spin this loop for hours on a damaged
				// volume — the exact case recovery runs on. Clusters past the volume can't be allocated anyway.
				for (long c = lcn; c < lcn + count && (c >> 3) < bm.LongLength; c++) { totalC++; if (IsUsed(c)) usedC++; }
			}
			ApplyHealth(f, totalC > 0 ? (double)usedC / totalC : -1, fragmented);
		}
		return bm != null;
	}

	// exFAT / FAT: bitmap reuse for a deleted file is unreliable (the chain is wiped on delete), so score by how
	// the file was found — existing-on-drive = 100, contiguous deleted = good, chained = partial, wiped = bad.
	private static void AnnotateGenericHealth(List<DeletedFile> files)
	{
		foreach (var f in files)
		{
			if (!f.Deleted) { if (f.Recoverable) { f.StatusKind = "good"; f.RecoverPercent = 100; } else { f.StatusKind = "info"; f.RecoverPercent = 0; } continue; }
			ApplyHealth(f, -1, f.ExFat && !f.Contiguous);
		}
	}

	// ---- exFAT scan ----
	private NtfsScanResult ScanExFat(char letter, VolumeReader vr, byte[] boot, CancellationToken ct, Action<int> progress)
	{
		int bytesPerSectorShift = boot[0x6C];
		int sectorsPerClusterShift = boot[0x6D];
		// Validate against the exFAT spec (bytesPerSectorShift 9-12 = 512..4096; clusterSize <= 32 MB) BEFORE shifting:
		// a corrupt boot could otherwise make `1 << shift` negative or huge, and that value becomes a VolumeReader.Read
		// length -> OverflowException/OutOfMemory that aborts the scan. Mirrors ScanFat32's boot-sector guard.
		if (bytesPerSectorShift < 9 || bytesPerSectorShift > 12 || sectorsPerClusterShift > 25 - bytesPerSectorShift)
			throw new UserFacingIoException(string.Format(L("ErrBootSector"), "exFAT"));
		int bytesPerSector = 1 << bytesPerSectorShift;
		int clusterSize = bytesPerSector << sectorsPerClusterShift;
		long fatOffsetSec = BitConverter.ToUInt32(boot, 0x50);
		long clusterHeapOffsetSec = BitConverter.ToUInt32(boot, 0x58);
		long clusterCount = BitConverter.ToUInt32(boot, 0x5C);
		long rootDirCluster = BitConverter.ToUInt32(boot, 0x60);

		long fatOffset = fatOffsetSec * bytesPerSector;
		long dataOffset = clusterHeapOffsetSec * bytesPerSector; // byte offset of cluster #2
		long ClusterToByte(long cl) => dataOffset + (cl - 2) * (long)clusterSize;

		var result = new NtfsScanResult { Letter = letter, IsExFat = true, ClusterSize = clusterSize, BytesPerSector = bytesPerSector, DataAreaOffset = dataOffset, FatOffset = fatOffset };

		// Walk directories breadth-first starting at root, collecting deleted file entries.
		// Carry each directory's NoFatChain flag + length: a contiguously-allocated directory has no valid FAT
		// chain, so reading it via the FAT truncated it to its first cluster and hid every file past ~1 cluster.
		var toVisit = new Queue<(long cluster, string path, bool contiguous, long length)>();
		var visited = new HashSet<long>();
		var queued = new HashSet<long>();   // a directory is queued ONCE however many entries point at it: the queue (and its path strings) stays as small as the disk
		toVisit.Enqueue((rootDirCluster, "", false, 0));   // the root directory always uses a real FAT chain
		int processed = 0;

		while (toVisit.Count > 0)
		{
			if (ct.IsCancellationRequested) break;
			if (processed >= MaxScanDirectories) { result.Truncated = true; break; }
			var (startCluster, path, dirContiguous, dirLength) = toVisit.Dequeue();
			if (startCluster < 2 || !visited.Add(startCluster)) continue;
			byte[] dir = ReadExFatChain(vr, startCluster, fatOffset, ClusterToByte, clusterSize, 64L * 1024 * 1024, dirContiguous, dirLength, clusterCount);
			processed++;
			// `processed` is a COUNT of directories, not a percentage: a volume with 40 directories used to stop the
			// bar at 40% and a volume with 500 pegged it at 95% within seconds. The true total is unknown until the
			// walk finishes, so report the fraction of the tree discovered SO FAR that has been processed - a real
			// measure that self-corrects as the queue grows, rather than a number that happens to look like one.

			int p = 0;
			while (p + 32 <= dir.Length)
			{
				byte entryType = dir[p];
				if (entryType == 0x00) break; // end of directory
				bool inUse = (entryType & 0x80) != 0;
				byte baseType = (byte)(entryType & 0x7F);

				if (baseType == 0x05) // File directory entry (0x85 in use / 0x05 deleted)
				{
					int secondaryCount = dir[p + 1];
					// A valid File entry has >=1 secondary (the stream extension). A corrupt/zeroed count at the last
					// slot would otherwise let sp=p+32 index past the buffer end (IndexOutOfRange aborts the whole scan).
					if (secondaryCount < 1 || p + 32 * (secondaryCount + 1) > dir.Length) { p += 32; continue; }
					// Stream extension = next entry
					int sp = p + 32;
					byte streamType = (byte)(dir[sp] & 0x7F);
					if (streamType == 0x40)
					{
						byte secFlags = dir[sp + 1];
						bool noFatChain = (secFlags & 0x02) != 0;
						long firstCluster = BitConverter.ToUInt32(dir, sp + 0x14);
						long dataLength = BitConverter.ToInt64(dir, sp + 0x18);
							// ValidDataLength: what was really written. Past it the spec says reads return zeros whatever the clusters hold, so recovering
							// the full DataLength would hand back stale bytes of an earlier file as if they belonged to this one.
							// The file keeps its full length (what Windows shows); the bytes past ValidDataLength are recovered as zeros, never as what the clusters still hold.
							long validLength = ExFatUsableLength(dataLength, BitConverter.ToInt64(dir, sp + 0x08));
						int nameLen = dir[sp + 0x03];
						// File name entries follow
						var sb = new StringBuilder();
						for (int n = 0; n < secondaryCount - 1 && sb.Length < nameLen; n++)
						{
							int np = p + 32 * (2 + n);
							if (np + 32 > dir.Length) break;
							if ((dir[np] & 0x7F) != 0x41) break;
							sb.Append(Encoding.Unicode.GetString(dir, np + 2, 30));
						}
						string name = sb.ToString();
						if (name.Length > nameLen) name = name.Substring(0, nameLen);
						bool isDir = (BitConverter.ToUInt16(dir, p + 0x04) & 0x10) != 0; // file attributes

						bool clusterOk = firstCluster >= 2 && firstCluster < 2 + clusterCount;
						// DataLength comes straight off disk and drives the recovery write loop, so a corrupt/stale
						// value (power loss mid-metadata-write is the normal hazard on removable media) could ask for
						// hundreds of GB. Trust it only if the volume could physically hold it — and, for a contiguous
						// file, only if it fits between firstCluster and the end of the cluster heap.
						long volumeBytes = clusterCount * (long)clusterSize;
						bool lengthOk = dataLength > 0 && dataLength <= volumeBytes
							&& (!noFatChain || (firstCluster - 2) + (dataLength + clusterSize - 1) / clusterSize <= clusterCount);
						if (isDir)
						{
							if (clusterOk && !visited.Contains(firstCluster) && queued.Add(firstCluster)) toVisit.Enqueue((firstCluster, path + name + "\\", noFatChain, dataLength));
						}
						else if (!string.IsNullOrWhiteSpace(name) && result.Files.Count < MaxRecoverEntries) // file: list both deleted ones and existing ones (on drive)
						{
							bool canRec = clusterOk && lengthOk;
							result.Files.Add(new DeletedFile
							{
								ExFat = true, Deleted = !inUse, Name = name, Path = path + name,
								Size = dataLength, SizeText = FormatBytes(dataLength), InitializedSize = validLength < dataLength ? validLength : -1,
								FirstCluster = firstCluster, Contiguous = noFatChain,
								Recoverable = canRec,
								StatusKey = inUse ? "RfStOnDrive" : (canRec ? (noFatChain ? "RfStOk" : "RfStChained") : (dataLength == 0 ? "RfStEmpty" : "RfStWiped"))
							});
						}
					}
					p += 32 * (secondaryCount + 1);
					continue;
				}
				p += 32;
			}
			// Reported AFTER this directory's children are queued. Called before, the root is 1 processed with 0
			// still queued - 100% on the very first directory - and the bar then walks backwards as children appear.
			progress((int)Math.Min(95, processed * 100L / Math.Max(1, processed + toVisit.Count)));
		}

		AnnotateGenericHealth(result.Files);
		bool reachedCap = result.Files.Count >= MaxRecoverEntries;   // judged BEFORE de-duplication: merging twins must not make a cut-off list look complete
		result.Files = result.Files
			.GroupBy(f => f.Path + "|" + f.Size + "|" + f.FirstCluster).Select(g => g.First())
			.OrderByDescending(f => f.Deleted).ThenByDescending(f => f.Recoverable).ThenByDescending(f => f.Size).ToList();
		if (reachedCap) result.Truncated = true;
		progress(100);
		return result;
	}

	// Reads an exFAT cluster chain into memory (follows the FAT unless it runs away), capped at maxBytes.
	// contiguous = the entry's NoFatChain flag: such an allocation does NOT maintain its FAT entries, so following
	// the FAT there stops at the first cluster (silently truncating the data) — read it sequentially instead.
	private byte[] ReadExFatChain(VolumeReader vr, long firstCluster, long fatOffset, Func<long, long> clusterToByte, int clusterSize, long maxBytes, bool contiguous = false, long contiguousLength = 0, long clusterCount = 0)
	{
		var ms = new MemoryStream();
		if (contiguous && contiguousLength > 0)
		{
			long remaining = Math.Min(contiguousLength, maxBytes), c = firstCluster;
			while (remaining > 0 && c >= 2 && ClusterExists(c, clusterCount))
			{
				if (stopRequested) break;
				int chunk = (int)Math.Min(clusterSize, remaining);
				byte[] d = vr.Read(clusterToByte(c), chunk, out int got);
				if (got <= 0) break;
				ms.Write(d, 0, got);
				remaining -= got;
				if (got < chunk) break;
				c++;
			}
			return ms.ToArray();
		}
		long cl = firstCluster; int guard = 0;
		var seen = new HashSet<long>();
		while (cl >= 2 && ClusterExists(cl, clusterCount) && ms.Length < maxBytes && guard++ < 1_000_000 && seen.Add(cl))
		{
			if (stopRequested) break;
			byte[] data = vr.Read(clusterToByte(cl), clusterSize);
			ms.Write(data, 0, data.Length);
			byte[] fatEntry = vr.Read(fatOffset + cl * 4, 4);
			long next = BitConverter.ToUInt32(fatEntry, 0);
			if (next >= 0xFFFFFFF8 || next < 2) break; // end of chain
			cl = next;
		}
		return ms.ToArray();
	}

	// ---- FAT32 scan ----
	// On FAT32 the cluster chain is wiped from the FAT when a file is deleted, so deleted files are recovered by
	// reading clusters CONTIGUOUSLY from the first cluster stored in the directory entry (the common case for
	// recently written files). Directory trees are walked via the FAT (valid for still-existing directories).
	private NtfsScanResult ScanFat32(char letter, VolumeReader vr, byte[] boot, CancellationToken ct, Action<int> progress)
	{
		int bytesPerSector = BitConverter.ToUInt16(boot, 0x0B);
		int sectorsPerCluster = boot[0x0D];
		int reservedSectors = BitConverter.ToUInt16(boot, 0x0E);
		int numFats = boot[0x10];
		long fatSize32 = BitConverter.ToUInt32(boot, 0x24);
		long rootCluster = BitConverter.ToUInt32(boot, 0x2C);
		if (bytesPerSector == 0 || sectorsPerCluster == 0 || fatSize32 == 0) throw new UserFacingIoException(string.Format(L("ErrBootSector"), "FAT32"));
		int clusterSize = bytesPerSector * sectorsPerCluster;
		long fatOffset = (long)reservedSectors * bytesPerSector;
		long dataOffset = (reservedSectors + (long)numFats * fatSize32) * bytesPerSector; // byte offset of cluster #2

		long ClusterToByte(long cl) => dataOffset + (cl - 2) * (long)clusterSize;
		// Cluster count bounds the stale first-cluster/size fields of deleted entries (FAT32 has no root-dir region).
		long totalSectors32 = BitConverter.ToUInt16(boot, 0x13);
		if (totalSectors32 == 0) totalSectors32 = BitConverter.ToUInt32(boot, 0x20);
		long dataSectors32 = totalSectors32 - (reservedSectors + (long)numFats * fatSize32);
		long clusterCount = dataSectors32 > 0 ? dataSectors32 / sectorsPerCluster : 0;
		var result = new NtfsScanResult { Letter = letter, IsExFat = false, ClusterSize = clusterSize, BytesPerSector = bytesPerSector, DataAreaOffset = dataOffset, FatOffset = fatOffset };

		var toVisit = new Queue<(long cluster, string path)>();
		var visited = new HashSet<long>();
		var queued = new HashSet<long>();   // queued once however many entries point at a directory
		toVisit.Enqueue((rootCluster, ""));
		int processed = 0;

		while (toVisit.Count > 0)
		{
			if (ct.IsCancellationRequested) break;
			if (processed >= MaxScanDirectories) { result.Truncated = true; break; }
			var (startCluster, path) = toVisit.Dequeue();
			if (startCluster < 2 || !visited.Add(startCluster)) continue;
			byte[] dir = ReadFat32Chain(vr, startCluster, fatOffset, ClusterToByte, clusterSize, 32L * 1024 * 1024, clusterCount);
			processed++;
			// `processed` is a COUNT of directories, not a percentage: a volume with 40 directories used to stop the
			// bar at 40% and a volume with 500 pegged it at 95% within seconds. The true total is unknown until the
			// walk finishes, so report the fraction of the tree discovered SO FAR that has been processed - a real
			// measure that self-corrects as the queue grows, rather than a number that happens to look like one.

			var lfn = new List<string>();
			int lfnChk = -1;
			for (int p = 0; p + 32 <= dir.Length; p += 32)
			{
				byte first = dir[p];
				if (first == 0x00) break; // end of directory
				byte attr = dir[p + 0x0B];
				if (attr == 0x0F) // long-file-name entry
				{
					// Group by the CHECKSUM byte (0x0D), which survives deletion — NOT the sequence byte (0), which
					// deletion overwrites with 0xE5. Same logic as ParseFatDirBuffer; keying on the sequence discarded
					// the long name of every deleted file.
					AddLfnSlot(lfn, ref lfnChk, dir, p);
					continue;
				}
				if (attr == 0x08) { lfn.Clear(); lfnChk = -1; continue; } // volume label
				bool deleted = first == 0xE5;
				bool isDir = (attr & 0x10) != 0;
				long firstCluster = ((long)BitConverter.ToUInt16(dir, p + 0x14) << 16) | BitConverter.ToUInt16(dir, p + 0x1A);
				long size = BitConverter.ToUInt32(dir, p + 0x1C);

				// Assemble the name: trust the same-checksum run if verifiable against this LIVE short entry, or accept
				// it best-effort for a DELETED entry (whose short name's first byte is 0xE5); else the 8.3 short name.
				string name = "";
				if (lfn.Count > 0 && (deleted || LfnChecksum(dir, p) == lfnChk)) { lfn.Reverse(); name = string.Concat(lfn).TrimEnd('￿', '\0', ' '); }
				lfn.Clear(); lfnChk = -1;
				if (string.IsNullOrEmpty(name)) name = ShortName(dir, p, deleted);

				if (string.IsNullOrWhiteSpace(name) || name == "." || name == "..") continue;

				if (isDir)
				{
					if (!deleted && firstCluster >= 2 && !visited.Contains(firstCluster) && queued.Add(firstCluster))
						toVisit.Enqueue((firstCluster, path + name + "\\"));
					continue;
				}
				if (deleted)
				{
					// Honour the shared memory/UI cap — this loop was the only scanner that ignored it, so a
					// high-churn FAT32 drive could blow past the limit the constant exists to enforce.
					if (result.Files.Count >= MaxRecoverEntries) continue;
					// List EVERY deleted file, even when its data location was wiped by the OS on delete — that
					// way nothing silently disappears; unrecoverable ones are shown with a clear reason.
					// Bound the stale first-cluster/size fields by what the volume can physically hold, or an entry
					// pointing far past the end of the device gets a green "recoverable" pill.
					bool canRec = firstCluster >= 2 && (clusterCount <= 0 || firstCluster < 2 + clusterCount)
						&& size > 0 && (clusterCount <= 0 || size <= clusterCount * (long)clusterSize);
					result.Files.Add(new DeletedFile
					{
						ExFat = true, Contiguous = true, // recover by reading contiguous clusters via shared geometry
						Name = name, Path = path + name,
						Size = size, SizeText = FormatBytes(size),
						FirstCluster = firstCluster,
						ModifiedUtc = FatDateTime(dir, p),
						ModifiedText = FatDateTime(dir, p)?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "",
						Recoverable = canRec,
						StatusKey = canRec ? "RfStContiguous" : (size == 0 ? "RfStEmpty" : "RfStWiped")
					});
				}
			}
			// Reported AFTER this directory's children are queued. Called before, the root is 1 processed with 0
			// still queued - 100% on the very first directory - and the bar then walks backwards as children appear.
			progress((int)Math.Min(95, processed * 100L / Math.Max(1, processed + toVisit.Count)));
		}

		AnnotateGenericHealth(result.Files);
		bool reachedCap = result.Files.Count >= MaxRecoverEntries;   // judged BEFORE de-duplication: merging twins must not make a cut-off list look complete
		result.Files = result.Files
			.GroupBy(f => f.Path + "|" + f.Size + "|" + f.FirstCluster).Select(g => g.First())
			.OrderByDescending(f => f.Deleted).ThenByDescending(f => f.Recoverable).ThenByDescending(f => f.ModifiedUtc ?? DateTime.MinValue).ToList();
		if (reachedCap) result.Truncated = true;
		progress(100);
		return result;
	}

	/// <summary>
	/// Adds one long-name slot to the run being collected. Slots of one name share a checksum, so a different checksum starts a new
	/// run. A name has at most 20 slots (255 characters, 13 to a slot): a longer run is corruption or an orphan chain, and was
	/// collected without limit before - on a directory of millions of such slots, millions of strings.
	/// </summary>
	/// <summary>Is <paramref name="cluster"/> one the volume has? A count of zero means the volume size is not known, and nothing is excluded.</summary>
	internal static bool ClusterExists(long cluster, long clusterCount) => cluster >= 2 && (clusterCount <= 0 || cluster < 2 + clusterCount);

	internal static long ExFatUsableLength(long dataLength, long validDataLength) =>
		validDataLength >= 0 && validDataLength < dataLength ? validDataLength : dataLength;

	internal const int MaxLfnSlots = 20;
	private static void AddLfnSlot(List<string> lfn, ref int lfnChk, byte[] dir, int p)
	{
		int chk = dir[p + 0x0D];
		if (lfn.Count > 0 && (chk != lfnChk || lfn.Count >= MaxLfnSlots)) lfn.Clear();
		lfnChk = chk;
		lfn.Add(ReadLfnChars(dir, p));
	}

	private static string ReadLfnChars(byte[] dir, int p)
	{
		var sb = new StringBuilder();
		void grab(int off, int count) { for (int i = 0; i < count; i++) { int o = p + off + i * 2; if (o + 1 < dir.Length) { char c = (char)BitConverter.ToUInt16(dir, o); if (c == 0xFFFF || c == 0) return; sb.Append(c); } } }
		grab(0x01, 5); grab(0x0E, 6); grab(0x1C, 2);
		return sb.ToString();
	}

	// The LFN checksum every long-name slot of a chain carries at offset 0x0D: a rotate-right-add over the entry's
	// 11-byte 8.3 name. Lets us verify a chain belongs to a LIVE short entry (its first byte is intact); for a DELETED
	// entry the first byte is 0xE5 so the result won't match — callers accept the same-checksum run best-effort there.
	private static int LfnChecksum(byte[] dir, int p)
	{
		int sum = 0;
		for (int i = 0; i < 11; i++)
			sum = ((((sum & 1) != 0) ? 0x80 : 0) + (sum >> 1) + dir[p + i]) & 0xFF;
		return sum;
	}

	private static string ShortName(byte[] dir, int p, bool deleted)
	{
		string baseName = Encoding.ASCII.GetString(dir, p, 8).TrimEnd(' ');
		string ext = Encoding.ASCII.GetString(dir, p + 8, 3).TrimEnd(' ');
		if (deleted && baseName.Length > 0) baseName = "_" + baseName.Substring(1); // first char was overwritten by 0xE5
		return ext.Length > 0 ? baseName + "." + ext : baseName;
	}

	private static DateTime? FatDateTime(byte[] dir, int p)
	{
		try
		{
			int t = BitConverter.ToUInt16(dir, p + 0x16);
			int d = BitConverter.ToUInt16(dir, p + 0x18);
			if (d == 0) return null;
			int year = ((d >> 9) & 0x7F) + 1980, month = (d >> 5) & 0x0F, day = d & 0x1F;
			int hour = (t >> 11) & 0x1F, min = (t >> 5) & 0x3F, sec = (t & 0x1F) * 2;
			if (month < 1 || month > 12 || day < 1 || day > 31) return null;
			return new DateTime(year, month, day, Math.Min(23, hour), Math.Min(59, min), Math.Min(59, sec), DateTimeKind.Local).ToUniversalTime();
		}
		catch { return null; }
	}

	private byte[] ReadFat32Chain(VolumeReader vr, long firstCluster, long fatOffset, Func<long, long> clusterToByte, int clusterSize, long maxBytes, long clusterCount = 0)
	{
		var ms = new MemoryStream();
		long cl = firstCluster; int guard = 0;
		var seen = new HashSet<long>();
		while (cl >= 2 && ClusterExists(cl, clusterCount) && ms.Length < maxBytes && guard++ < 1_000_000 && seen.Add(cl))
		{
			if (stopRequested) break;
			ms.Write(vr.Read(clusterToByte(cl), clusterSize), 0, clusterSize);
			long next = BitConverter.ToUInt32(vr.Read(fatOffset + cl * 4, 4), 0) & 0x0FFFFFFF;
			if (next >= 0x0FFFFFF8 || next < 2) break;
			cl = next;
		}
		return ms.ToArray();
	}

	// ---- Recycle Bin ($I / $R) ----
	// The fastest, safest, highest-fidelity recovery: files in the Recycle Bin still exist on disk as $R files,
	// with the original name/path/date stored in the matching $I file. Recovery = a plain copy. (Win10 $I = v2.)
	private NtfsScanResult ScanRecycleBin(char letter)
	{
		var result = new NtfsScanResult { Letter = letter };
		string root = char.ToUpperInvariant(letter) + ":\\$Recycle.Bin";
		string[] sidDirs;
		try { sidDirs = Directory.GetDirectories(root); }
		catch (DirectoryNotFoundException) { return result; }   // no Recycle Bin on this volume: nothing to report
		catch { result.RecycleBinIssue = true; return result; }   // it is there and could not be read: not the same as empty
		foreach (var sidDir in sidDirs)
		{
			string[] iFiles;
			try { iFiles = Directory.GetFiles(sidDir, "$I*"); } catch { result.RecycleBinIssue = true; continue; }
			foreach (var iPath in iFiles)
			{
				try
				{
					// A real $I record is a few hundred bytes (24 + a path of at most 32 767 characters). Anything bigger is not one, and reading it whole could take gigabytes.
					if (new FileInfo(iPath).Length > 70_000) continue;
					byte[] b = File.ReadAllBytes(iPath);
					if (b.Length < 24) continue;
					long ver = BitConverter.ToInt64(b, 0);
					long size = BitConverter.ToInt64(b, 8);
					var dt = FileTimeToDate(BitConverter.ToInt64(b, 16));
					string orig;
					if (ver == 2 && b.Length >= 28)
					{
						int nch = BitConverter.ToInt32(b, 24);
						long wanted = Math.Max(0L, (long)nch - 1) * 2;   // long: 0x7FFFFFFF characters must not wrap to a negative count
						int nb = (int)Math.Min(wanted, Math.Max(0, b.Length - 28));
						orig = Encoding.Unicode.GetString(b, 28, nb);
					}
					else
					{
						int avail = Math.Min(520, b.Length - 24);
						orig = Encoding.Unicode.GetString(b, 24, Math.Max(0, avail));
					}
					orig = orig.Replace("\0", "");
					// $IXXXXXX.ext -> $RXXXXXX.ext (the actual data)
					string rPath = Path.Combine(Path.GetDirectoryName(iPath)!, "$R" + Path.GetFileName(iPath).Substring(2));
					bool isDir = Directory.Exists(rPath);
					if (!File.Exists(rPath) && !isDir) continue;
					long realSize = size; int recycledPercent = 100; string recycledKind = "good";
					try
					{
						if (!isDir)
						{
							long fl = new FileInfo(rPath).Length;   // what is actually there, not what the $I record remembers
							if (size > 0 && fl < size) { recycledPercent = (int)(fl * 100 / size); recycledKind = "warn"; }
							realSize = fl;
						}
					}
					catch { }
					string name = string.IsNullOrEmpty(orig) ? Path.GetFileName(rPath) : Path.GetFileName(orig.TrimEnd('\\'));
					if (string.IsNullOrEmpty(name)) name = Path.GetFileName(rPath);
					if (result.Files.Count >= MaxRecoverEntries) break;
					result.Files.Add(new DeletedFile
					{
						Deleted = true, Name = name, Path = string.IsNullOrEmpty(orig) ? name : orig,
						Size = realSize, SizeText = FormatBytes(realSize),
						ModifiedUtc = dt, ModifiedText = dt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "",
						Recoverable = isDir || realSize > 0, SourcePath = rPath, StatusKind = recycledKind, RecoverPercent = recycledPercent, StatusKey = "RfStRecycle"
					});
				}
				catch { }
			}
		}
		result.Files = result.Files.OrderByDescending(f => f.ModifiedUtc ?? DateTime.MinValue).ToList();
		return result;
	}

	// ---- Deep scan (signature carving) ----
	// Reads the whole volume and recovers files by their content signatures (header + footer), even when the
	// file system has no record of them. Best for photos and documents (clear headers/footers). Carved files
	// have no original name and large fragmented files may come out incomplete — that's inherent to carving.
	private sealed class Sig
	{
		public string Name = ""; public string Ext = "";
		public byte[] Header = Array.Empty<byte>();
		public byte[] Footer = Array.Empty<byte>();
		public long MaxLen; public int FooterTail;
		public int SizeAt = -1; public int SizeBytes; // size-from-header carving (BMP bfSize is the whole file, so no addend)
		public bool Riff;                                                  // RIFF container (WAV/AVI/WEBP)
		public bool Mp4;                                                   // ISO-BMFF container (MP4/MOV/M4V/HEIC) — length by box-walk
		public bool Sqlite;                                               // SQLite database — length from page-size x page-count
		public int HeadBack;                                              // bytes the real file starts before the matched header
	}

	private static readonly Sig[] CarveSigs =
	{
		new Sig { Name = "JPEG image", Ext = ".jpg", Header = new byte[]{0xFF,0xD8,0xFF}, Footer = new byte[]{0xFF,0xD9}, MaxLen = 64L<<20 },
		new Sig { Name = "PNG image", Ext = ".png", Header = new byte[]{0x89,0x50,0x4E,0x47,0x0D,0x0A,0x1A,0x0A}, Footer = new byte[]{0x49,0x45,0x4E,0x44,0xAE,0x42,0x60,0x82}, MaxLen = 64L<<20 },
		new Sig { Name = "GIF image", Ext = ".gif", Header = new byte[]{0x47,0x49,0x46,0x38}, Footer = new byte[]{0x00,0x3B}, MaxLen = 32L<<20 },
		new Sig { Name = "BMP image", Ext = ".bmp", Header = new byte[]{0x42,0x4D}, SizeAt = 2, SizeBytes = 4, MaxLen = 64L<<20 },
		new Sig { Name = "PDF document", Ext = ".pdf", Header = new byte[]{0x25,0x50,0x44,0x46}, Footer = new byte[]{0x25,0x25,0x45,0x4F,0x46}, MaxLen = 256L<<20, FooterTail = 2 },
		new Sig { Name = "ZIP / Office", Ext = ".zip", Header = new byte[]{0x50,0x4B,0x03,0x04}, Footer = new byte[]{0x50,0x4B,0x05,0x06}, MaxLen = 512L<<20, FooterTail = 18 },
		new Sig { Name = "RIFF (WAV/AVI/WEBP)", Ext = ".riff", Header = new byte[]{0x52,0x49,0x46,0x46}, Riff = true, MaxLen = 1024L<<20 },
		new Sig { Name = "ISO-BMFF (MP4/MOV/HEIC)", Ext = ".mp4", Header = new byte[]{0x66,0x74,0x79,0x70}, Mp4 = true, HeadBack = 4, MaxLen = 4096L<<20 },
		new Sig { Name = "SQLite database", Ext = ".sqlite", Header = new byte[]{0x53,0x51,0x4C,0x69,0x74,0x65,0x20,0x66,0x6F,0x72,0x6D,0x61,0x74,0x20,0x33,0x00}, Sqlite = true, MaxLen = 2048L<<20 },
	};

	private NtfsScanResult DeepScan(char letter, CancellationToken ct, Action<int> progress, long startOffset = 0, int startCount = 0, byte[]? expectedBootSig = null, long carvedUntil = 0)
	{
		var result = new NtfsScanResult { Letter = letter };
		var vr = OpenVolume(letter);
		byte[]? curBoot; try { curBoot = vr.Read(0, 512); } catch { curBoot = null; }   // unreadable is NOT a fingerprint: 512 zeros from two different dead drives would compare equal
		// Resuming a saved deep-scan session: refuse if the drive letter now points at a different disk than it did when
		// the scan was started (removable letters get reused), so we never scan/recover from the wrong drive.
		if (expectedBootSig != null && expectedBootSig.Length == 512 && (curBoot == null || !curBoot.AsSpan().SequenceEqual(expectedBootSig)))
		{ vr.Dispose(); throw new UserFacingIoException(string.Format(L("ErrWrongDiskDeep"), letter)); }
		result.BootSig = curBoot;
		long total = 0, pos = startOffset;
		try
		{
			total = VolumeTotalBytes(letter);
			if (total <= 0) total = 256L << 30;
			const int block = 32 << 20;
			int maxHeader = CarveSigs.Max(s => s.Header.Length);
			int count = startCount;
			long lastPush = 0;
			long skipUntil = carvedUntil; // absolute byte offset a prior carved file extends to — skip re-scanning its interior across 32 MB blocks
			int deadBlocks = 0, badPieces = 0;
			pos -= pos % block; // resume on a block boundary
			while (pos < total && !stopRequested)
			{
				while (_recoverPaused && !stopRequested) System.Threading.Thread.Sleep(150); // pause/resume
				if (stopRequested) break;
				int want = (int)Math.Min(block + maxHeader, total - pos);
				if (want <= maxHeader) break;
				byte[] chunk = ReadAroundBadSectors(vr.Read, pos, want, () => stopRequested, out int bad, out bool dead);
				if (stopRequested) break;
				badPieces += bad;
				// Four blocks in a row with nothing at all in them is a drive that is gone, not a bad patch. Stop
				// there and keep what was found: the checkpoint goes back to the first of them, so it can resume.
				deadBlocks = dead ? deadBlocks + 1 : 0;
				if (deadBlocks >= 4) { pos -= (deadBlocks - 1) * (long)block; break; }
				int limit = want - maxHeader;
				int blkStartFiles; lock (result.Files) blkStartFiles = result.Files.Count;
				int blkStartCount = count; // roll-back anchors: if Stop lands mid-block we undo this block and re-scan it on resume
				// Skip the tail of a carved file that began in an earlier 32 MB block: otherwise block N+1 starts inside
				// the still-open file and re-scans its interior, emitting spurious carves that can exhaust the entry cap.
				int i0 = skipUntil > pos ? (int)Math.Min((long)limit, (skipUntil - pos + 511) & ~511L) : 0;
				for (int i = i0; i < limit; i += 512) // pos is always 512-aligned, so step whole sectors: deleted data starts on a sector boundary; far less loop overhead than testing every byte
				{
					// every i lands on a sector boundary because the loop steps by 512 and pos is 512-aligned
					Sig? hit = null;
					// Match the signature at i+HeadBack: a carved file starts on the sector boundary (pos+i), but some
					// containers put their magic a few bytes in (ISO-BMFF 'ftyp' is at file offset 4). Since the scan
					// steps whole 512-byte sectors, testing only i would NEVER see 'ftyp' at i+4 — the whole MP4/MOV/
					// HEIC/AVIF/3GP/M4A family would silently never carve.
					foreach (var s in CarveSigs) if (StartsWith(chunk, i + s.HeadBack, s.Header)) { hit = s; break; }
					if (hit == null) continue;
					long fileStart = pos + i;   // file starts at the sector boundary; the header sits HeadBack bytes into it
					long len = 0;
					string ext = hit.Ext;
					if (hit.Mp4) { len = Mp4Length(vr, fileStart, hit.MaxLen); if (len > 0) ext = Mp4BrandExt(chunk, i + hit.HeadBack + 4); }
					else if (hit.Sqlite) { len = SqliteLen(chunk, i); }
					else if (hit.Riff || hit.SizeAt >= 0) { len = HeaderDerivedLen(hit, chunk, i, ref ext); }
					else
					{
						long end = CarveByFooter(vr, fileStart, hit, total);
						if (end > fileStart) len = end - fileStart;
					}
					if (len >= hit.Header.Length && len <= hit.MaxLen && fileStart + len <= total)
					{
						count++;
						lock (result.Files) { if (result.Files.Count < MaxRecoverEntries) result.Files.Add(new DeletedFile
						{
							Carved = true, ByteOffset = fileStart, Size = len, SizeText = FormatBytes(len),
							Name = $"deepscan_{count:D5}{ext}", Path = "(deep scan)",
							Recoverable = true, StatusKey = "RfStCarved", StatusKind = "warn", RecoverPercent = 70
						}); } // cap carved entries like every other scanner, so a noisy disk can't exhaust memory
						skipUntil = Math.Max(skipUntil, fileStart + len); // carry the carved file's end across the 32 MB block boundary
						long advance = (fileStart + len) - pos;
						if (advance > i + 512) { long next = (advance + 511) & ~511L; i = (int)(Math.Min((long)limit, next) - 512); } // resume at the next sector past the carved file (-512 offsets the loop's += 512)
					}
				}
				if (stopRequested)
				{
					// Stop landed mid-block. The footer/box length-resolvers (FindFooter, Mp4Length) bail to 0 the
					// instant stopRequested is set, so every remaining JPEG/PNG/PDF/MP4/… in this block would silently
					// fail to carve — and advancing pos would checkpoint PAST this half-searched block, so resume would
					// skip those files forever. Undo this block's partial carves and leave pos at its START so resume
					// re-scans it cleanly. (Header-only signatures already carved this block are re-found on resume.)
					lock (result.Files) { if (result.Files.Count > blkStartFiles) result.Files.RemoveRange(blkStartFiles, result.Files.Count - blkStartFiles); }
					count = blkStartCount;
					break;
				}
				pos += block;
				// Live feedback: the percent rounds to 0 for a long time on big drives, so also show bytes + count,
				// and stream the carved rows into the grid (snapshot under lock) so results appear as they're found.
				progress(total > 0 ? (int)Math.Min(99, pos * 100 / total) : 0);
				if (Environment.TickCount64 - lastPush > 500)
				{
					lastPush = Environment.TickCount64;
					long scanned = Math.Min(pos, total); int found = count;
					Volatile.Write(ref _progressDoneBytes, scanned); // drives the byte-based bar + real ETA + MB/s via the progress timer
					// Only the live COUNT is pushed to the grid (cheap). Re-binding the whole grid every tick caused
					// an O(n^2) render storm that made big scans crawl near the end; results bind once when done.
					Dispatcher.Invoke(() => { if (RecoverStatusText != null) RecoverStatusText.Text = string.Format(L("RfDeepLive"), FormatBytes(scanned), found); });
				}
			}
			if (badPieces > 0)
				Dispatcher.Invoke(() => Log($"WARNING: deep scan of {letter}: could not read {badPieces} block(s) of 4 KB; files in them may be missing or damaged."));
		}
		finally { vr.Dispose(); }
		result.ResumeOffset = pos; result.DeepPartial = pos < total;
		progress(100);
		return result;
	}

	// Deep scan (carving) over a disk-image file instead of a live volume.
	private NtfsScanResult DeepScanImage(string imagePath, CancellationToken ct, Action<int> progress, long startOffset = 0, int startCount = 0, long carvedUntil = 0)
	{
		var result = new NtfsScanResult { ImagePath = imagePath };
		var vr = new VolumeReader(imagePath);
		long total = 0, pos = startOffset;
		try
		{
			try { total = new FileInfo(imagePath).Length; } catch { }
			if (total <= 0) total = 256L << 30;
			const int block = 32 << 20;
			int maxHeader = CarveSigs.Max(s => s.Header.Length);
			int count = startCount; long lastPush = 0;
			long skipUntil = carvedUntil; // absolute byte offset a prior carved file extends to — skip re-scanning its interior across 32 MB blocks
			pos -= pos % block;
			while (pos < total && !stopRequested)
			{
				while (_recoverPaused && !stopRequested) System.Threading.Thread.Sleep(150);
				if (stopRequested) break;
				int want = (int)Math.Min(block + maxHeader, total - pos);
				if (want <= maxHeader) break;
				byte[] chunk = vr.Read(pos, want);
				int limit = want - maxHeader;
				int blkStartFiles; lock (result.Files) blkStartFiles = result.Files.Count;
				int blkStartCount = count; // roll-back anchors: if Stop lands mid-block we undo this block and re-scan it on resume
				// Skip the tail of a carved file that began in an earlier 32 MB block: otherwise block N+1 starts inside
				// the still-open file and re-scans its interior, emitting spurious carves that can exhaust the entry cap.
				int i0 = skipUntil > pos ? (int)Math.Min((long)limit, (skipUntil - pos + 511) & ~511L) : 0;
				for (int i = i0; i < limit; i += 512) // pos is always 512-aligned, so step whole sectors: deleted data starts on a sector boundary; far less loop overhead than testing every byte
				{
					// every i lands on a sector boundary because the loop steps by 512 and pos is 512-aligned
					Sig? hit = null;
					// Match the signature at i+HeadBack: a carved file starts on the sector boundary (pos+i), but some
					// containers put their magic a few bytes in (ISO-BMFF 'ftyp' is at file offset 4). Since the scan
					// steps whole 512-byte sectors, testing only i would NEVER see 'ftyp' at i+4 — the whole MP4/MOV/
					// HEIC/AVIF/3GP/M4A family would silently never carve.
					foreach (var s in CarveSigs) if (StartsWith(chunk, i + s.HeadBack, s.Header)) { hit = s; break; }
					if (hit == null) continue;
					long fileStart = pos + i;   // file starts at the sector boundary; the header sits HeadBack bytes into it
					long len = 0;
					string ext = hit.Ext;
					if (hit.Mp4) { len = Mp4Length(vr, fileStart, hit.MaxLen); if (len > 0) ext = Mp4BrandExt(chunk, i + hit.HeadBack + 4); }
					else if (hit.Sqlite) { len = SqliteLen(chunk, i); }
					else if (hit.Riff || hit.SizeAt >= 0) { len = HeaderDerivedLen(hit, chunk, i, ref ext); }
					else
					{
						long end = CarveByFooter(vr, fileStart, hit, total);
						if (end > fileStart) len = end - fileStart;
					}
					if (len >= hit.Header.Length && len <= hit.MaxLen && fileStart + len <= total)
					{
						count++;
						lock (result.Files) { if (result.Files.Count < MaxRecoverEntries) result.Files.Add(new DeletedFile
						{
							Carved = true, ByteOffset = fileStart, Size = len, SizeText = FormatBytes(len),
							Name = $"deepscan_{count:D5}{ext}", Path = "(deep scan)",
							Recoverable = true, StatusKey = "RfStCarved", StatusKind = "warn", RecoverPercent = 70
						}); } // cap carved entries like every other scanner, so a noisy disk can't exhaust memory
						skipUntil = Math.Max(skipUntil, fileStart + len); // carry the carved file's end across the 32 MB block boundary
						long advance = (fileStart + len) - pos;
						if (advance > i + 512) { long next = (advance + 511) & ~511L; i = (int)(Math.Min((long)limit, next) - 512); } // resume at the next sector past the carved file (-512 offsets the loop's += 512)
					}
				}
				if (stopRequested)
				{
					// Stop landed mid-block. The footer/box length-resolvers (FindFooter, Mp4Length) bail to 0 the
					// instant stopRequested is set, so every remaining JPEG/PNG/PDF/MP4/… in this block would silently
					// fail to carve — and advancing pos would checkpoint PAST this half-searched block, so resume would
					// skip those files forever. Undo this block's partial carves and leave pos at its START so resume
					// re-scans it cleanly. (Header-only signatures already carved this block are re-found on resume.)
					lock (result.Files) { if (result.Files.Count > blkStartFiles) result.Files.RemoveRange(blkStartFiles, result.Files.Count - blkStartFiles); }
					count = blkStartCount;
					break;
				}
				pos += block;
				progress(total > 0 ? (int)Math.Min(99, pos * 100 / total) : 0);
				if (Environment.TickCount64 - lastPush > 500)
				{
					lastPush = Environment.TickCount64;
					long scanned = Math.Min(pos, total); int found = count;
					Volatile.Write(ref _progressDoneBytes, scanned); // drives the byte-based bar + real ETA + MB/s via the progress timer
					// Only the live COUNT is pushed to the grid (cheap). Re-binding the whole grid every tick caused
					// an O(n^2) render storm that made big scans crawl near the end; results bind once when done.
					Dispatcher.Invoke(() => { if (RecoverStatusText != null) RecoverStatusText.Text = string.Format(L("RfDeepLive"), FormatBytes(scanned), found); });
				}
			}
		}
		finally { vr.Dispose(); }
		result.ResumeOffset = pos; result.DeepPartial = pos < total;
		progress(100);
		return result;
	}

	// Creates a raw sector-by-sector image (.img) of a volume so recovery can be run on the copy, protecting a
	// failing drive (read once). Returns when done; honours Stop.
	/// <returns>The number of 4 KiB sectors that could not be read and were written to the image as zeros.</returns>
	/// <remarks>
	/// Bad-sector tolerance is the whole point of this feature: it exists to get one read off a DYING drive so the
	/// recovery work can happen on the copy. It used to call vr.Read(pos, want) and write the buffer blind — so an
	/// unreadable sector either threw and aborted the imaging outright, or came back silently zero-padded and was
	/// written as if it were real data. Both are wrong on exactly the drives this is for: one gives up at the first
	/// bad sector, the other hides how much of the image is fiction. Now a block that does not read in full is
	/// retried sector by sector, only the sectors that genuinely fail are zero-filled, and the count comes back so
	/// the caller can tell the user how much of the image is missing.
	/// </remarks>
	private long CreateDiskImage(char letter, string destPath, long totalSize, Action<int> progress)
	{
		using var vr = OpenVolume(letter);
		return ImageKeepingThePreviousOne(vr, destPath, totalSize, progress);
	}

	/// <summary>
	/// Images the whole of a physical drive — every sector from the first to the last, partition table and boot
	/// sector included.
	/// </summary>
	/// <remarks>
	/// A volume image holds one partition's bytes and nothing else, so a copy written from it has no partition table
	/// and no boot sector: the data is all there, and it will not boot. That is fine for recovery, which is what the
	/// volume version is for, and useless for duplicating a stick. This reads the drive exactly as it lies, which is
	/// the only thing a duplicate can be written from. Everything else — the sector-by-sector retry around a bad
	/// block, the zero-fill, the count that comes back — is shared with the volume path, so both report an incomplete
	/// image the same way.
	/// </remarks>
	private long CreateWholeDiskImage(int diskNumber, string destPath, long totalSize, Action<int> progress)
	{
		using var vr = OpenPhysicalDisk(diskNumber);
		return ImageKeepingThePreviousOne(vr, destPath, totalSize, progress);
	}

	/// <summary>
	/// An image written over an existing file is staged beside it and swapped in only when it is whole: a Stop or a failure half way used to leave
	/// a short image under the name of the complete one it had replaced. With nothing to protect it is written straight to the name.
	/// </summary>
	/// <summary>Set when the last image run left an existing file untouched and threw its own result away: the message that follows says so.</summary>
	private bool _imageKeptThePreviousOne;

	private long ImageKeepingThePreviousOne(VolumeReader vr, string destPath, long totalSize, Action<int> progress)
	{
		_imageKeptThePreviousOne = false;
		if (!File.Exists(destPath)) return CreateImageFromReader(vr, destPath, totalSize, progress);
		string staging = destPath + ".dfnew";
		bool whole = false;
		try
		{
			long bad = CreateImageFromReader(vr, staging, totalSize, progress);
			whole = !stopRequested && new FileInfo(staging).Length >= totalSize;
			if (whole) File.Move(staging, destPath, true);
			return bad;
		}
		finally { if (!whole) { _imageKeptThePreviousOne = true; try { File.Delete(staging); } catch { } } }
	}

	private long CreateImageFromReader(VolumeReader vr, string destPath, long totalSize, Action<int> progress)
	{
		using var outFs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
		const int block = 8 << 20;
		const int sector = 4096;
		long pos = 0;
		long badSectors = 0;
		while (pos < totalSize && !stopRequested)
		{
			int want = (int)Math.Min(block, totalSize - pos);
			byte[] data;
			int got;
			try { data = vr.Read(pos, want, out got); }
			catch { data = new byte[want]; got = 0; }

			if (got < want)
			{
				// Something in this block is unreadable. Narrow it down instead of losing the whole 8 MiB: the bad
				// area is usually a handful of sectors, and everything around them is still perfectly good data.
				for (int off = got / sector * sector; off < want; off += sector)   // from the first sector the block read did not fully deliver: what it delivered is kept
				{
					if (stopRequested) break;   // up to 2048 slow retries per block: Stop must not wait for all of them
					int len = Math.Min(sector, want - off);
					byte[] one;
					int oneGot;
					try { one = vr.Read(pos + off, len, out oneGot); }
					catch { one = new byte[len]; oneGot = 0; }
					if (oneGot < len)
					{
						Array.Clear(one, oneGot, len - oneGot);   // zero-fill ONLY the part that could not be read
						badSectors++;
					}
					Array.Copy(one, 0, data, off, len);
				}
			}

			if (stopRequested) break;   // a block cut short in the middle of its retries is not written as if it were whole
			outFs.Write(data, 0, want);
			pos += want;
			if (totalSize > 0) progress((int)Math.Min(100, pos * 100 / totalSize));
		}
		outFs.Flush();
		return badSectors;
	}

	// Computes a carved file's length from header fields (RIFF size, BMP size), validating the structure so a
	// random "BM"/"RIFF" byte match doesn't create a bogus result. Returns 0 to reject the match.
	private static long HeaderDerivedLen(Sig hit, byte[] chunk, int i, ref string ext)
	{
		if (hit.Riff)
		{
			if (i + 12 > chunk.Length) return 0;
			string sub = Encoding.ASCII.GetString(chunk, i + 8, 4);
			if (sub != "WEBP" && sub != "WAVE" && sub != "AVI ") return 0; // only known RIFF subtypes
			ext = sub == "WEBP" ? ".webp" : sub == "WAVE" ? ".wav" : ".avi";
			return (uint)BitConverter.ToInt32(chunk, i + 4) + 8L;
		}
		if (hit.SizeAt >= 0) // BMP: validate the DIB header size before trusting the file size
		{
			if (i + 18 > chunk.Length) return 0;
			int dib = BitConverter.ToInt32(chunk, i + 14);
			if (!(dib == 12 || dib == 40 || dib == 52 || dib == 56 || dib == 64 || dib == 108 || dib == 124)) return 0;
			long val = 0;
			for (int k = 0; k < hit.SizeBytes; k++) val |= (long)chunk[i + hit.SizeAt + k] << (8 * k);
			return val >= 54 ? val : 0;
		}
		return 0;
	}

	// Maps an ISO-BMFF major brand (the 4 bytes after 'ftyp') to the right extension, so HEIC phone photos and
	// MOV / M4A / 3GP come out named correctly instead of every container being ".mp4".
	private static string Mp4BrandExt(byte[] chunk, int brandPos)
	{
		if (brandPos + 4 > chunk.Length) return ".mp4";
		string b = Encoding.ASCII.GetString(chunk, brandPos, 4);
		string b3 = b.Length >= 3 ? b.Substring(0, 3) : b;
		if (b.StartsWith("hei") || b == "mif1" || b == "msf1" || b == "hevc" || b == "heim" || b == "heis" || b == "heix") return ".heic";
		if (b == "avif" || b == "avis") return ".avif";
		if (b == "qt  ") return ".mov";
		if (b == "M4A " || b == "M4B ") return ".m4a";
		if (b == "M4V ") return ".m4v";
		if (b3 == "3gp" || b3 == "3g2") return ".3gp";
		return ".mp4";
	}

	// SQLite file size = page-size (offset 16, big-endian; 1 means 65536) x page-count (offset 28, big-endian).
	private static long SqliteLen(byte[] chunk, int i)
	{
		if (i + 32 > chunk.Length) return 0;
		int ps = (chunk[i + 16] << 8) | chunk[i + 17];
		long pageSize = ps == 1 ? 65536 : ps;
		if (pageSize < 512 || (pageSize & (pageSize - 1)) != 0) return 0; // must be a power of two >= 512
		long pageCount = ((long)chunk[i + 28] << 24) | ((long)chunk[i + 29] << 16) | ((long)chunk[i + 30] << 8) | chunk[i + 31];
		long len = pageSize * pageCount;
		return len >= 512 ? len : 0;
	}

	private static bool StartsWith(byte[] data, int at, byte[] sig)
	{
		if (at + sig.Length > data.Length) return false;
		for (int i = 0; i < sig.Length; i++) if (data[at + i] != sig[i]) return false;
		return true;
	}

	// Scans forward from `start` for the footer pattern; returns the absolute offset just past the footer
	// (plus FooterTail bytes), or -1/0 if not found within maxLen.
	/// <summary>
	/// Where the picture data of a JPEG begins (just after its first start-of-scan header), found by stepping over the header segments by their
	/// declared lengths. An EXIF block carries a whole thumbnail with its own end marker; looking for the first end marker from the start
	/// of the file stops at the thumbnail and hands back a file with the metadata and no picture. Null when the segments cannot be followed.
	/// </summary>
	private static long? JpegScanStart(VolumeReader vr, long fileStart, long room)
	{
		try
		{
			long pos = fileStart + 2;   // past FF D8
			for (int seg = 0; seg < 512; seg++)
			{
				if (pos + 4 > fileStart + room) return null;
				byte[] h = vr.Read(pos, 4, out int got);
				if (got < 4 || h[0] != 0xFF) return null;
				byte m = h[1];
				if (m == 0xFF) { pos += 1; continue; }                                       // fill byte
				if (m == 0xD8 || m == 0x01 || (m >= 0xD0 && m <= 0xD7)) { pos += 2; continue; }   // markers that carry no length
				int len = (h[2] << 8) | h[3];
				if (len < 2) return null;
				pos += 2 + len;
				if (m == 0xDA) return pos;   // start of scan: the picture data follows
			}
		}
		catch (IOException) { }
		return null;
	}

	/// <summary>End of a footer-delimited file, or 0. Never reaches past the end of the source, and a ZIP also takes its trailing comment (the 22-byte end record ends with the comment length), so the file is neither cut short nor padded with the next four bytes.</summary>
	private long CarveByFooter(VolumeReader vr, long fileStart, Sig hit, long sourceLength)
	{
		long room = sourceLength - fileStart;
		if (room <= hit.Header.Length) return 0;
		long searchFrom = fileStart + hit.Header.Length;
		if (hit.Ext == ".jpg" && JpegScanStart(vr, fileStart, room) is long scanStart && scanStart > searchFrom) searchFrom = scanStart;
		long end = FindFooter(vr, searchFrom, hit.Footer, Math.Min(hit.MaxLen, room) - (searchFrom - fileStart - hit.Header.Length), hit.FooterTail);
		if (end <= fileStart) return 0;
		if (hit.Ext == ".zip")
		{
			try { byte[] c = vr.Read(end - 2, 2); end += c[0] | (c[1] << 8); } catch (IOException) { return 0; }
		}
		return end <= sourceLength ? end : 0;
	}

	private long FindFooter(VolumeReader vr, long start, byte[] footer, long maxLen, int footerTail)
	{
		const int step = 4 << 20;
		long pos = start;
		long limit = start + maxLen;
		int overlap = footer.Length - 1;
		byte[] prev = Array.Empty<byte>();
		while (pos < limit && !stopRequested)
		{
			int want = (int)Math.Min(step, limit - pos);
			byte[] b;
			try { b = vr.Read(pos, want); } catch (IOException) { return 0; }   // no footer to be had past a bad sector
			// build a small joined view across the boundary
			if (prev.Length > 0)
			{
				byte[] join = new byte[prev.Length + Math.Min(footer.Length, b.Length)];
				Array.Copy(prev, 0, join, 0, prev.Length);
				Array.Copy(b, 0, join, prev.Length, join.Length - prev.Length);
				int jf = IndexOf(join, footer, 0);
				if (jf >= 0) return (pos - prev.Length) + jf + footer.Length + footerTail;
			}
			int f = IndexOf(b, footer, 0);
			if (f >= 0) return pos + f + footer.Length + footerTail;
			prev = overlap > 0 && b.Length >= overlap ? b[^overlap..] : Array.Empty<byte>();
			pos += want;
			if (want < step) break;
		}
		return 0;
	}

	private static int IndexOf(byte[] hay, byte[] needle, int from)
	{
		int end = hay.Length - needle.Length;
		for (int i = from; i <= end; i++)
		{
			int j = 0;
			while (j < needle.Length && hay[i + j] == needle[j]) j++;
			if (j == needle.Length) return i;
		}
		return -1;
	}

	// Computes an MP4/MOV (ISO base-media) file length by walking its top-level boxes from `start`.
	// Each box is [4-byte big-endian size][4-byte ASCII type]; size==1 means a 64-bit size follows the type.
	// Returns 0 (reject) unless the chain starts with a valid 'ftyp' and has at least one more known box,
	// so a stray "ftyp" inside another file can't produce a bogus carve.
	private long Mp4Length(VolumeReader vr, long start, long maxLen)
	{
		long pos = start;
		long limit = start + maxLen;
		bool sawFtyp = false;
		int boxes = 0;
		while (pos + 8 <= limit && !stopRequested)
		{
			byte[] h;
			try { h = vr.Read(pos, 16); } catch (IOException) { return 0; }
			long size = ((long)h[0] << 24) | ((long)h[1] << 16) | ((long)h[2] << 8) | h[3];
			string type = Encoding.ASCII.GetString(h, 4, 4);
			if (!IsMp4BoxType(type)) break;
			if (boxes == 0 && type != "ftyp") break;            // a real file leads with ftyp
			if (type == "ftyp") sawFtyp = true;
			if (size == 1)                                       // 64-bit extended size
				size = ((long)h[8] << 56) | ((long)h[9] << 48) | ((long)h[10] << 40) | ((long)h[11] << 32)
				     | ((long)h[12] << 24) | ((long)h[13] << 16) | ((long)h[14] << 8) | h[15];
			if (size < 8) break;                                // size 0 (to-EOF) or malformed → can't bound it
			if (h[0] == 0 && h[1] == 0 && h[2] == 0 && h[3] == 1 && size < 16) break;   // an extended-size box carries a 16-byte header
			if (size > limit - pos) return 0;                  // would run past the file: also keeps pos + size from wrapping
			pos += size;
			boxes++;
			if (boxes > 200000) break;
		}
		long len = pos - start;
		if (!sawFtyp || boxes < 2 || len < 16) return 0;
		return len <= maxLen ? len : 0;
	}

	// True for the small set of top-level boxes legitimately found at the start of / between MP4/MOV files.
	private static bool IsMp4BoxType(string t)
	{
		switch (t)
		{
			case "ftyp": case "moov": case "mdat": case "free": case "skip": case "wide":
			case "pdin": case "moof": case "mfra": case "meta": case "uuid": case "styp":
			case "sidx": case "ssix": case "prft":
				return true;
			default:
				return false;
		}
	}

	// ---- FAT16 / FAT12 scan ----
	// Like FAT32 but the root directory is a fixed region (not a cluster chain) and the first-cluster field is
	// only the low 16 bits. Used by smaller cards/sticks (a ~1 GB card formatted "FAT" is FAT16).
	private NtfsScanResult ScanFat16(char letter, VolumeReader vr, byte[] boot, CancellationToken ct, Action<int> progress)
	{
		int bytesPerSector = BitConverter.ToUInt16(boot, 0x0B);
		int sectorsPerCluster = boot[0x0D];
		int reservedSectors = BitConverter.ToUInt16(boot, 0x0E);
		int numFats = boot[0x10];
		int rootEntCount = BitConverter.ToUInt16(boot, 0x11);
		int sectorsPerFat = BitConverter.ToUInt16(boot, 0x16);
		if (bytesPerSector == 0 || sectorsPerCluster == 0 || sectorsPerFat == 0) throw new UserFacingIoException(string.Format(L("ErrBootSector"), "FAT"));
		int clusterSize = bytesPerSector * sectorsPerCluster;
		long fatOffset = (long)reservedSectors * bytesPerSector;
		int rootDirSectors = ((rootEntCount * 32) + (bytesPerSector - 1)) / bytesPerSector;
		long rootDirOffset = ((long)reservedSectors + (long)numFats * sectorsPerFat) * bytesPerSector;
		long dataOffset = rootDirOffset + (long)rootDirSectors * bytesPerSector; // byte offset of cluster #2
		long ClusterToByte(long cl) => dataOffset + (cl - 2) * (long)clusterSize;

		// FAT12 vs FAT16 is decided by CLUSTER COUNT (<4085 = FAT12), per the spec — the "FAT12"/"FAT16" string in the
		// boot sector is documented as informational only. Both land here, but their FAT entry widths differ.
		long totalSectors = BitConverter.ToUInt16(boot, 0x13);
		if (totalSectors == 0) totalSectors = BitConverter.ToUInt32(boot, 0x20);
		long dataSectors = totalSectors - (reservedSectors + (long)numFats * sectorsPerFat + rootDirSectors);
		long clusterCount = dataSectors > 0 ? dataSectors / sectorsPerCluster : 0;
		bool fat12 = clusterCount > 0 && clusterCount < 4085;

		var result = new NtfsScanResult { Letter = letter, ClusterSize = clusterSize, BytesPerSector = bytesPerSector, DataAreaOffset = dataOffset, FatOffset = fatOffset };

		// Parse the fixed-size root directory first, then walk sub-directories via the FAT.
		byte[] root = vr.Read(rootDirOffset, rootDirSectors * bytesPerSector);
		var subdirs = new Queue<(long cluster, string path)>();
		ParseFatDirBuffer(root, "", false, subdirs, result.Files, clusterCount, clusterSize);
		progress(50);

		var visited = new HashSet<long>();
		while (subdirs.Count > 0 && !ct.IsCancellationRequested)
		{
			var (cl, path) = subdirs.Dequeue();
			if (cl < 2 || !visited.Add(cl)) continue;
			byte[] dir = ReadFat16Chain(vr, cl, fatOffset, ClusterToByte, clusterSize, 16L * 1024 * 1024, fat12, clusterCount);
			ParseFatDirBuffer(dir, path, false, subdirs, result.Files, clusterCount, clusterSize);
		}

		AnnotateGenericHealth(result.Files);
		bool reachedCap = result.Files.Count >= MaxRecoverEntries;   // judged BEFORE de-duplication: merging twins must not make a cut-off list look complete
		result.Files = result.Files
			.GroupBy(f => f.Path + "|" + f.Size + "|" + f.FirstCluster).Select(g => g.First())
			.OrderByDescending(f => f.Deleted).ThenByDescending(f => f.Recoverable).ThenByDescending(f => f.ModifiedUtc ?? DateTime.MinValue).ToList();
		if (reachedCap) result.Truncated = true;
		progress(100);
		return result;
	}

	// Walks a FAT16 *or* FAT12 cluster chain. FAT12 packs each entry into 12 bits (entry n starts at byte n*3/2 and
	// is the low or high 12 bits depending on n's parity) — reading those as 16-bit values, as this used to, returns
	// a neighbouring entry's bits and walks a garbage chain.
	private byte[] ReadFat16Chain(VolumeReader vr, long firstCluster, long fatOffset, Func<long, long> clusterToByte, int clusterSize, long maxBytes, bool fat12 = false, long clusterCount = 0)
	{
		var ms = new MemoryStream();
		long eocMin = fat12 ? 0xFF8 : 0xFFF8, badMax = fat12 ? 0xFF0 : 0xFFF0;
		long cl = firstCluster; int guard = 0; var seen = new HashSet<long>();
		while (cl >= 2 && cl < badMax && ClusterExists(cl, clusterCount) && ms.Length < maxBytes && guard++ < 200000 && seen.Add(cl))
		{
			if (stopRequested) break;
			ms.Write(vr.Read(clusterToByte(cl), clusterSize), 0, clusterSize);
			long next;
			if (fat12)
			{
				byte[] two = vr.Read(fatOffset + (cl * 3) / 2, 2);
				if (two.Length < 2) break;
				int raw = BitConverter.ToUInt16(two, 0);
				next = (cl & 1) == 0 ? (raw & 0x0FFF) : (raw >> 4);
			}
			else next = BitConverter.ToUInt16(vr.Read(fatOffset + cl * 2, 2), 0);
			if (next >= eocMin || next < 2) break;
			cl = next;
		}
		return ms.ToArray();
	}

	// Shared FAT directory-entry parser (FAT16 root region and FAT16/FAT32 sub-directories). fat32 selects how
	// the starting cluster is read (FAT32 uses the high word too).
	private void ParseFatDirBuffer(byte[] dir, string path, bool fat32, Queue<(long cluster, string path)> subdirs, List<DeletedFile> files, long clusterCount = 0, int clusterSizeBytes = 0)
	{
		var lfn = new List<string>();
		int lfnChk = -1;
		for (int p = 0; p + 32 <= dir.Length; p += 32)
		{
			byte first = dir[p];
			if (first == 0x00) break; // end of directory
			byte attr = dir[p + 0x0B];
			if (attr == 0x0F)
			{
				// Group long-name slots by the CHECKSUM byte (0x0D), NOT the sequence byte (0). Deletion overwrites
				// byte 0 of the short entry AND of every LFN slot with 0xE5, so the sequence / last-slot bits are gone
				// for deleted files — the whole point of this feature — but the checksum byte, the 0x0F attribute and
				// the name characters all survive. Slots of one chain share one checksum; reset the run when it changes
				// (an orphan chain from an earlier file abutting this one). The name is assembled at the short entry.
				AddLfnSlot(lfn, ref lfnChk, dir, p);
				continue;
			}
			if (attr == 0x08) { lfn.Clear(); lfnChk = -1; continue; } // volume label
			bool deleted = first == 0xE5;
			bool isDir = (attr & 0x10) != 0;
			long lo = BitConverter.ToUInt16(dir, p + 0x1A);
			long firstCluster = fat32 ? (((long)BitConverter.ToUInt16(dir, p + 0x14) << 16) | lo) : lo;
			long size = BitConverter.ToUInt32(dir, p + 0x1C);

			string name = "";
			// Trust the assembled long name when the same-checksum run is (a) verifiable against this LIVE short
			// entry's computed checksum (proving the slots belong to it, not an orphan chain) or (b) the entry is
			// DELETED, whose short name's first byte is 0xE5 so the checksum can't be recomputed — accept the run
			// best-effort (standard undelete behaviour; the shared-checksum grouping already rejects unrelated chains).
			if (lfn.Count > 0 && (deleted || LfnChecksum(dir, p) == lfnChk)) { lfn.Reverse(); name = string.Concat(lfn).TrimEnd('￿', '\0', ' '); }
			lfn.Clear(); lfnChk = -1;
			if (string.IsNullOrEmpty(name)) name = ShortName(dir, p, deleted);
			if (string.IsNullOrWhiteSpace(name) || name == "." || name == "..") continue;

			if (isDir)
			{
				if (!deleted && firstCluster >= 2) subdirs.Enqueue((firstCluster, path + name + "\\"));
				continue;
			}
			if (files.Count >= MaxRecoverEntries) continue;
			// The first-cluster and size fields of a DELETED entry are frequently stale garbage. Bound both by what
			// the volume can physically hold — otherwise a green "90% recoverable" pill is shown for an entry whose
			// first cluster is far past the end of the device and whose data can never be read.
			bool clusterInRange = firstCluster >= 2 && (clusterCount <= 0 || firstCluster < 2 + clusterCount);
			bool sizeInRange = size > 0 && (clusterCount <= 0 || clusterSizeBytes <= 0 || size <= clusterCount * (long)clusterSizeBytes);
			bool canRec = clusterInRange && sizeInRange;
			// Contiguity/recoverability must respect the FAT width. RecoverOne's chain-walk (NtfsRecovery.cs ~1413)
			// reads 32-bit FAT entries — correct for FAT32/exFAT, WRONG for FAT16/12. So:
			//  - DELETED file → contiguous best-effort (the FAT chain is usually wiped on delete anyway);
			//  - LIVE file on FAT32 → follow the intact 32-bit chain (correct even if fragmented);
			//  - LIVE file on FAT16/12 → the 32-bit chain-walk can't reconstruct it and a contiguous read would
			//    silently CORRUPT a fragmented live file; it's reachable in Explorer anyway, so don't offer recovery.
			bool safeRecover = canRec && (deleted || fat32);
			files.Add(new DeletedFile
			{
				ExFat = true, Contiguous = deleted,   // deleted → contiguous best-effort; live → follow the intact chain
				Deleted = deleted,
				Name = name, Path = path + name,
				Size = size, SizeText = FormatBytes(size),
				FirstCluster = firstCluster,
				ModifiedUtc = FatDateTime(dir, p),
				ModifiedText = FatDateTime(dir, p)?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "",
				Recoverable = safeRecover,
				StatusKey = !deleted ? "RfStOnDrive" : (canRec ? "RfStContiguous" : (size == 0 ? "RfStEmpty" : "RfStWiped"))
			});
		}
	}

	private NtfsScanResult ScanDeletedFiles(char letter, CancellationToken ct, Action<int> progress)
	{
		using var vr = OpenVolume(letter);
		return DispatchScan(vr, letter, ct, progress);
	}

	private NtfsScanResult ScanDeletedFilesImage(string imagePath, CancellationToken ct, Action<int> progress)
	{
		using var vr = new VolumeReader(imagePath);
		var r = DispatchScan(vr, '\0', ct, progress);
		r.ImagePath = imagePath;
		return r;
	}

	private NtfsScanResult DispatchScan(VolumeReader vr, char letter, CancellationToken ct, Action<int> progress)
	{
		byte[] boot = vr.Read(0, 512);
		bool isNtfs = boot.Length >= 8 && boot[3] == 'N' && boot[4] == 'T' && boot[5] == 'F' && boot[6] == 'S';
		bool isExFat = boot.Length >= 11 && boot[3] == 'E' && boot[4] == 'X' && boot[5] == 'F' && boot[6] == 'A' && boot[7] == 'T';
		bool isFat32 = boot.Length >= 0x5A && boot[0x52] == 'F' && boot[0x53] == 'A' && boot[0x54] == 'T' && boot[0x55] == '3' && boot[0x56] == '2';
		bool isFat16 = boot.Length >= 0x3B && boot[0x36] == 'F' && boot[0x37] == 'A' && boot[0x38] == 'T'; // FAT12 / FAT16
		NtfsScanResult r =
			isNtfs ? ScanNtfs(letter, vr, boot, ct, progress) :
			isExFat ? ScanExFat(letter, vr, boot, ct, progress) :
			isFat32 ? ScanFat32(letter, vr, boot, ct, progress) :
			isFat16 ? ScanFat16(letter, vr, boot, ct, progress) :
			throw new UserFacingIoException(L("ErrUnsupportedVolume"));
		r.BootSig = boot; // fingerprint for stale-session (wrong-disk) detection at recover time
		return r;
	}

	// Rebuilds one deleted file onto disk by reading its clusters off the raw volume.
	/// <summary>A saved session is a file someone could have edited: its source path is only believed when it is a local drive path that lies inside a Recycle Bin folder. A UNC path, a relative path or an ordinary folder is dropped, so recovery copies nothing from it.</summary>
	internal static bool IsRecycleBinPath(string? path)
	{
		if (string.IsNullOrWhiteSpace(path)) return false;
		try
		{
			if (!Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal)) return false;
			string full = Path.GetFullPath(path);
			return full.Length > 3 && char.IsLetter(full[0]) && full[1] == ':'
				&& full.IndexOf("\\$Recycle.Bin\\", 2, StringComparison.OrdinalIgnoreCase) == 2;
		}
		catch { return false; }
	}

	// Copies one file in pieces so Stop is heard between them: File.Copy is one call that cannot be interrupted, and a Recycle Bin file can
	// be hundreds of GB. Returns false when it stopped early (the destination then holds what had been copied). Without a stop check it is File.Copy.
	internal static bool CopyFileStoppable(string src, string dest, bool overwrite, Func<bool>? stop)
	{
		if (stop == null) { File.Copy(src, dest, overwrite); return true; }
		using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20))
		using (var output = new FileStream(dest, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
		{
			var buf = new byte[4 << 20];
			int n;
			while ((n = input.Read(buf, 0, buf.Length)) > 0)
			{
				output.Write(buf, 0, n);
				if (stop()) return false;
			}
		}
		try { File.SetAttributes(dest, File.GetAttributes(src)); File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(src)); } catch { }   // what File.Copy keeps
		return true;
	}

	// True when the whole folder was copied, false when Stop ended it early.
	internal static bool CopyDirectory(string src, string destDir, string? outputRoot = null, Func<bool>? stop = null, List<string>? skippedLinks = null)
	{
		Directory.CreateDirectory(destDir);
		// A folder in the destination that is a link would send the copy wherever it leads, and every file is written with overwrite on.
		if ((File.GetAttributes(destDir) & FileAttributes.ReparsePoint) != 0) throw new IOException(L("ErrCopyIntoLink"));
		outputRoot ??= Path.TrimEndingDirectorySeparator(Path.GetFullPath(destDir));   // the folder the whole copy writes into, fixed at the top
		foreach (var file in Directory.GetFiles(src))
			if (stop?.Invoke() == true || !CopyFileStoppable(file, Path.Combine(destDir, Path.GetFileName(file)), true, stop)) return false;
		foreach (var sub in Directory.GetDirectories(src))
		{
			if (stop?.Invoke() == true) return false;
			// Recovering a folder into itself would find the output folder while walking the source and copy it into itself forever.
			string subFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sub));
			if (string.Equals(subFull, outputRoot, StringComparison.OrdinalIgnoreCase) || subFull.StartsWith(outputRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
			// A junction would pull in whatever it points at - possibly a whole drive, or itself.
			if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) { skippedLinks?.Add(sub); continue; }   // not followed (it could lead anywhere), and said so
			if (!CopyDirectory(sub, Path.Combine(destDir, Path.GetFileName(sub)), outputRoot, stop, skippedLinks)) return false;
		}
		return true;
	}

	// `allZero` is true when every byte that came back was zero. The file name, the size and the path can all
	// survive in the file system's own records long after the drive has erased what they point at - an SSD does
	// exactly that, within seconds, on TRIM. The read is faithful; there is simply nothing there. Without this
	// the caller counted a full-length file of zeros as a clean recovery and told the user so.
	private long RecoverOne(VolumeReader vr, DeletedFile f, NtfsScanResult g, string outPath, out bool allZero)
	{
		allZero = false;   // a real copy (Recycle Bin) and every early return keep this
		bool sawData = false;
		// Recycle Bin entry: the data still exists as a real $R file/folder — just copy it. Zero-risk recovery.
		if (!string.IsNullOrEmpty(f.SourcePath))
		{
			// The scan wrote a path that LOOKS like a Recycle Bin entry; what is there now may be a link (or a link swapped in) leading anywhere.
			try { if ((File.GetAttributes(f.SourcePath) & FileAttributes.ReparsePoint) != 0) throw new IOException(L("ErrCopyFromLink")); }
			catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
			// A folder copy is complete or it throws — report the full size so the caller doesn't read 0 as "truncated".
			// A Stop ends the copy early; the short length that comes back is how the caller sees it (0 for a folder cut short).
			if (Directory.Exists(f.SourcePath))
			{
				var links = new List<string>();
				bool whole = CopyDirectory(f.SourcePath, outPath, null, () => stopRequested, links);
				if (links.Count > 0) Log($"Recycle Bin folder copy: {links.Count} link(s) inside were not followed and are not in the copy (first: {links[0]}).");
				return whole ? f.Size : 0;
			}
			CopyFileStoppable(f.SourcePath, outPath, false, () => stopRequested);
			return new FileInfo(outPath).Length;   // if the copy cannot be measured it cannot be called a success: let the failure show
		}
		// No recovery payload at all — e.g. a Recycle Bin row reloaded from a v1 .dfscan, which stored no SourcePath.
		// Refuse LOUDLY and BEFORE creating the output file: silently writing a 0-byte file that the caller counts as
		// a success is what invites the user to delete the only surviving copy. Its own exception type, because the
		// caller writes this one into the row that caused it: the advice in it is useless inside a failure count,
		// which is where the caller's bare catch has been putting it.
		if (!f.Carved && !f.Resident && !f.ExFat && f.Runs.Count == 0 && f.Size > 0)
			throw new NoRecoveryPayloadException(L("RfStNoPayload"));
		using var outFs = new FileStream(outPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
		int clusterSize = g.ClusterSize;

		if (f.Carved)
		{
			long remaining = f.Size, off = f.ByteOffset, wrote = 0;
			while (remaining > 0)
			{
				if (stopRequested) break;   // Stop is honoured between pieces, not only between files: one file can be hundreds of GB
				int chunk = (int)Math.Min(4L << 20, remaining);
				byte[] data = vr.Read(off, chunk, out int got);
				if (got <= 0) break;
				outFs.Write(data, 0, got);
				sawData |= AnyNonZero(data, got);
				off += got; remaining -= got; wrote += got;
				if (got < chunk) break; // reached end of source / unreadable region — don't invent zeros
			}
			allZero = wrote > 0 && !sawData;
			return wrote;
		}

		if (f.Resident && f.ResidentData != null)
		{
			outFs.Write(f.ResidentData, 0, f.ResidentData.Length);
			allZero = f.ResidentData.Length > 0 && !AnyNonZero(f.ResidentData, f.ResidentData.Length);
			return f.ResidentData.Length;
		}

		if (f.ExFat)
		{
			long remaining = f.Size, cl = f.FirstCluster; int guard = 0;
			long zeroFromEx = f.InitializedSize >= 0 && f.InitializedSize < f.Size ? f.InitializedSize : long.MaxValue;
			var seen = new HashSet<long>();
			while (remaining > 0 && cl >= 2 && guard++ < 10_000_000 && seen.Add(cl))
			{
				if (stopRequested) break;
				int chunk = (int)Math.Min(clusterSize, remaining);
				// Use the checked read: the old unchecked one wrote `chunk` bytes regardless, so an unreadable or
				// out-of-range cluster was silently ZERO-FILLED and still counted toward a "full size" success.
				byte[] data = vr.Read(g.DataAreaOffset + (cl - 2) * (long)clusterSize, chunk, out int got);
				if (got <= 0) break;                 // unreadable / past the end of the volume — stop, never invent zeros
				{ long at = f.Size - remaining; if (at + got > zeroFromEx) { int keep = (int)Math.Max(0, Math.Min(got, zeroFromEx - at)); Array.Clear(data, keep, got - keep); } }   // past the valid length the file reads as zeros
				outFs.Write(data, 0, got);
				sawData |= AnyNonZero(data, got);
				remaining -= got;
				if (got < chunk) break;              // short read — the rest of this cluster is unreadable
				if (f.Contiguous) { cl++; }
				else { long next = BitConverter.ToUInt32(vr.Read(g.FatOffset + cl * 4, 4), 0); if (next >= 0xFFFFFFF8 || next < 2) break; cl = next; }
			}
			allZero = (f.Size - remaining) > 0 && !sawData;
			return f.Size - remaining;   // now reflects what was ACTUALLY written
		}

		// NTFS: walk data runs (absolute LCNs).
		long left = f.Size, written = 0;
		long zeroFrom = f.InitializedSize >= 0 && f.InitializedSize < f.Size ? f.InitializedSize : long.MaxValue;
		foreach (var (lcn, count) in f.Runs)
		{
			if (left <= 0 || stopRequested) break;
			// A corrupt run count times the cluster size can wrap negative or past long; saturate instead of reading from nonsense.
			long runBytes = count > long.MaxValue / clusterSize ? long.MaxValue : count * clusterSize;
			if (lcn < 0)
			{
				long z = Math.Min(runBytes, left);
				// A sparse run is written out as real zeros. A damaged record can claim an enormous one; filling the destination with
				// zeros until it is full would take the person's drive with it. Refuse a run the destination cannot hold.
				if (z > FreeBytesAt(outPath) - (64L << 20)) throw new UserFacingIoException(L("ErrOutOfSpaceTarget"));
				byte[] zeros = new byte[(int)Math.Min(1 << 20, z)];
				long rem = z; while (rem > 0 && !stopRequested) { int w = (int)Math.Min(zeros.Length, rem); outFs.Write(zeros, 0, w); rem -= w; }
				written += z; left -= z; continue;
			}
			if (lcn > long.MaxValue / clusterSize) { left = 0; break; }   // the position does not exist: stop, never read from a wrapped offset
			long off = lcn * (long)clusterSize, pos = 0, take = Math.Min(runBytes, left);
			if (off > long.MaxValue - take) { left = 0; break; }
			while (take > 0)
			{
				if (stopRequested) { left = 0; break; }
				int chunk = (int)Math.Min(4L << 20, take);
				byte[] data = vr.Read(off + pos, chunk, out int got);
				if (got <= 0) { left = 0; break; }          // unreadable cluster — stop rather than zero-pad
				if (written + got > zeroFrom) Array.Clear(data, (int)Math.Max(0, Math.Min(got, zeroFrom - written)), got - (int)Math.Max(0, Math.Min(got, zeroFrom - written)));   // past the initialized size the file reads as zeros, not as what the cluster still holds
				outFs.Write(data, 0, got);
				sawData |= AnyNonZero(data, got);
				pos += got; take -= got; written += got; left -= got;
				if (got < chunk) { left = 0; break; }
			}
		}
		allZero = written > 0 && !sawData;
		return written;
	}

	/// <summary>Free bytes on the volume that holds <paramref name="path"/>; unlimited when that cannot be read.</summary>
	internal static long FreeBytesAt(string path)
	{
		try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
		catch { return long.MaxValue; }
	}

	// Vectorised: IndexOfAnyExcept walks the span with SIMD, so this costs a fraction of the read it follows.
	private static bool AnyNonZero(byte[] buffer, int length) =>
		length > 0 && buffer.AsSpan(0, length).IndexOfAnyExcept((byte)0) >= 0;
}
