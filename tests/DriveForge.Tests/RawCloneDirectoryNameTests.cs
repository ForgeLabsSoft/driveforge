using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using DriveForge;
using Xunit;

namespace DriveForge.Tests;

public class RawCloneDirectoryNameTests
{
	private const int RecSize = 1024;

	private static byte[] Record(long baseRef, params byte[][] attributes)
	{
		var r = new byte[RecSize];
		Encoding.ASCII.GetBytes("FILE").CopyTo(r, 0);
		BitConverter.GetBytes((ushort)0x38).CopyTo(r, 0x14);   // first attribute
		BitConverter.GetBytes((ushort)0x03).CopyTo(r, 0x16);   // in use, directory
		BitConverter.GetBytes(baseRef).CopyTo(r, 0x20);
		int at = 0x38;
		foreach (byte[] a in attributes) { a.CopyTo(r, at); at += a.Length; }
		BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(r, at);
		return r;
	}

	private static byte[] Resident(uint type, byte[] value)
	{
		var a = new byte[(0x18 + value.Length + 7) / 8 * 8];
		BitConverter.GetBytes(type).CopyTo(a, 0);
		BitConverter.GetBytes(a.Length).CopyTo(a, 4);
		BitConverter.GetBytes(value.Length).CopyTo(a, 0x10);
		BitConverter.GetBytes((ushort)0x18).CopyTo(a, 0x14);
		value.CopyTo(a, 0x18);
		return a;
	}

	private static byte[] FileName(string name, byte nameSpace, long parent)
	{
		var v = new byte[0x42 + name.Length * 2];
		BitConverter.GetBytes(parent).CopyTo(v, 0);
		v[0x40] = (byte)name.Length; v[0x41] = nameSpace;
		Encoding.Unicode.GetBytes(name).CopyTo(v, 0x42);
		return Resident(0x30, v);
	}

	[Fact]
	public void A_long_folder_name_moved_to_an_extension_record_is_used_instead_of_the_8_3_name()
	{
		const string longName = "amd64_microsoft-windows-servicingstack_31bf3856ad364e35_none";
		var listEntry = new byte[0x20];
		BitConverter.GetBytes((ushort)0x20).CopyTo(listEntry, 4);
		BitConverter.GetBytes(1L).CopyTo(listEntry, 0x10);      // the extension is MFT record 1
		byte[] baseRecord = Record(0, Resident(0x20, listEntry), FileName("AM0012~1.-RS", 2, 30));

		string image = Path.GetTempFileName();
		try
		{
			var mft = new byte[4096];
			Record(40, FileName(longName, 1, 30)).CopyTo(mft, RecSize);
			File.WriteAllBytes(image, mft);

			const BindingFlags all = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
			Type readerType = typeof(MainWindow).GetNestedType("VolumeReader", BindingFlags.NonPublic)!;
			using var reader = (IDisposable)Activator.CreateInstance(readerType, all, null, new object[] { image }, null)!;
			object window = RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
			var result = ((string name, long parent))typeof(MainWindow).GetMethod("ReadDirectoryName", all)!.Invoke(window,
				new object[] { 40L, baseRecord, 0, reader, new List<(long Lcn, long Count)> { (0, 1) }, RecSize, 4096, 512, null! })!;

			Assert.Equal(longName, result.name);
			Assert.Equal(30, result.parent);
		}
		finally { File.Delete(image); }
	}
}
