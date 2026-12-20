using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Buffers;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace DriveForge;

public partial class MainWindow
{
	// Refresh the drive list whenever the dropdown is opened, so a card / USB inserted after opening this
	// screen still shows up.
	// ---------- Clean traces (temp / caches / recent / Recycle Bin) ----------

	[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
	private struct SHQUERYRBINFO { public int cbSize; public long i64Size; public long i64NumItems; }

	[StructLayout(LayoutKind.Sequential)]
	private struct BY_HANDLE_FILE_INFORMATION
	{
		public uint dwFileAttributes;
		public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime, ftLastAccessTime, ftLastWriteTime;
		public uint dwVolumeSerialNumber, nFileSizeHigh, nFileSizeLow, nNumberOfLinks, nFileIndexHigh, nFileIndexLow;
	}

	[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
	private struct THUMBSIZE { public int cx; public int cy; public THUMBSIZE(int x, int y) { cx = x; cy = y; } }

	[System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
	private interface IShellItemImageFactory
	{
		[System.Runtime.InteropServices.PreserveSig] int GetImage(THUMBSIZE size, int flags, out IntPtr phbm);
	}

	// Recycle-Bin delete with an explicit "about to permanently delete" (nuke) warning. See AnalyzeDelete_Click.
	[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
	private struct SHFILEOPSTRUCT
	{
		public IntPtr hwnd;
		public uint wFunc;
		public IntPtr pFrom;
		public IntPtr pTo;
		public ushort fFlags;
		[System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] public bool fAnyOperationsAborted;
		public IntPtr hNameMappings;
		public IntPtr lpszProgressTitle;
	}

	[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
	private struct STORAGE_DEVICE_NUMBER { public int DeviceType; public int DeviceNumber; public int PartitionNumber; }

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct WIN32_FIND_STREAM_DATA
	{
		public long StreamSize;
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string cStreamName;
	}

	/// <summary>
	/// Gives a freshly cleaned disk the partition style the caller needs, and says whether it got it.
	///
	/// diskpart's `convert gpt` converts an EMPTY MBR disk into GPT. After `clean` a disk has no partition table at
	/// all, so there is nothing to convert. Most Windows builds wave it through and initialise the disk anyway;
	/// 26300 does not — it answers "The disk you specified is not MBR formatted", which aborts the whole diskpart
	/// script and leaves the drive wiped and unusable. Measured on 26200: `clean` leaves the disk RAW there too, so
	/// the builds differ only in how forgiving `convert` is, which is not something to depend on.
	///
	/// Tolerating the failure with `noerr` would be worse than the bug. Measured: with no convert, the following
	/// `create partition` initialises the disk as MBR — so a 4 TB SSD would come back formatted to 2 TB, reported
	/// as a success. Ask for the style with the API meant for an uninitialised disk, then CHECK it.
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	private struct STORAGE_PROPERTY_QUERY { public uint PropertyId; public uint QueryType; public uint AdditionalParameters; }

	[StructLayout(LayoutKind.Sequential)]
	private struct DEVICE_TRIM_DESCRIPTOR { public uint Version; public uint Size; public byte TrimEnabled; }

	[StructLayout(LayoutKind.Sequential)]
	private struct FLASHWINFO
	{
		public uint cbSize;
		public IntPtr hwnd;
		public uint dwFlags;
		public uint uCount;
		public uint dwTimeout;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct FFileTime { public uint Low; public uint High; }

	[StructLayout(LayoutKind.Sequential)]
	private struct Luid
	{
		public uint LowPart;
		public int HighPart;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct TokenPrivileges
	{
		public uint PrivilegeCount;
		public Luid Luid;
		public uint Attributes;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct FileTimeNative
	{
		public uint LowDateTime;
		public uint HighDateTime;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct ProcessBasicInformation
	{
		public IntPtr Reserved1;
		public IntPtr PebBaseAddress;
		public IntPtr Reserved2;
		public IntPtr Reserved3;
		public IntPtr UniqueProcessId;
		public IntPtr InheritedFromUniqueProcessId;
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool DefineDosDevice(uint dwFlags, string lpDeviceName, string lpTargetPath);

	[DllImport("user32.dll")]
	private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

	// FILE_FLAG_NO_BUFFERING: reads bypass the OS/filesystem cache and hit the actual media. A verify MUST use this, or a
	// counterfeit/fake-capacity or failing drive whose just-written bytes are still in RAM would falsely pass. It requires
	// the file offset, the read length AND the buffer address to all be sector-aligned; callers align to 4096 (a multiple
	// of both 512-byte and 4Kn sectors).
	private const uint FileFlagNoBuffering = 0x20000000;

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool ReadFile(SafeFileHandle hFile, IntPtr lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool SetFilePointerEx(SafeFileHandle hFile, long liDistanceToMove, out long lpNewFilePointer, uint dwMoveMethod);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, FileShare dwShareMode, IntPtr lpSecurityAttributes, FileMode dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, byte[]? lpInBuffer, int nInBufferSize, byte[]? lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

	[DllImport("kernel32.dll")]
	private static extern IntPtr GetCurrentProcess();

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out SafeFileHandle tokenHandle);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out Luid lpLuid);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool AdjustTokenPrivileges(SafeFileHandle tokenHandle, bool disableAllPrivileges, ref TokenPrivileges newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GetProcessTimes(SafeProcessHandle hProcess, out long creation, out long exit, out long kernel, out long user);

	[DllImport("ntdll.dll")]
	private static extern int NtSuspendProcess(SafeProcessHandle processHandle);

	[DllImport("ntdll.dll")]
	private static extern int NtResumeProcess(SafeProcessHandle processHandle);

	[DllImport("ntdll.dll")]
	private static extern int NtQueryInformationProcess(SafeProcessHandle processHandle, int processInformationClass, ref ProcessBasicInformation processInformation, int processInformationLength, out int returnLength);

	// SetFileTime — set creation + lastwrite timestamps on an already-open file handle,
	// avoiding a separate CreateFile/CloseHandle round-trip per timestamp.
	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool SetFileTime(SafeFileHandle hFile, ref FFileTime lpCreationTime, IntPtr lpLastAccessTime, ref FFileTime lpLastWriteTime);

}
