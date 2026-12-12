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

}
