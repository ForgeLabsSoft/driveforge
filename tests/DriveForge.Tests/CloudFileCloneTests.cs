using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Xunit;

namespace DriveForge.Tests;

public class CloudFileCloneTests
{
	private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

	private static object Node(uint tag, long lcn, bool isDir = false)
	{
		Type nodeType = typeof(MainWindow).GetNestedType("RawNode", BindingFlags.NonPublic)!;
		Type streamType = typeof(MainWindow).GetNestedType("RawStream", BindingFlags.NonPublic)!;
		object node = Activator.CreateInstance(nodeType, true)!;
		object main = Activator.CreateInstance(streamType, true)!;
		streamType.GetField("SawVcnZero", All)!.SetValue(main, true);
		streamType.GetField("RealSize", All)!.SetValue(main, 4096L);
		streamType.GetField("ValidDataLength", All)!.SetValue(main, 4096L);
		var fragments = (IList)streamType.GetField("Fragments", All)!.GetValue(main)!;
		fragments.Add((0L, new List<(long Lcn, long Count)> { (lcn, 1L) }));
		((IDictionary)nodeType.GetField("Streams", All)!.GetValue(node)!)[""] = main;
		nodeType.GetField("ReparseTag", All)!.SetValue(node, tag);
		nodeType.GetField("IsDir", All)!.SetValue(node, isDir);
		return node;
	}

	[Theory]
	[InlineData(0x9000001Au, 100L, false)]   // OneDrive file kept on this PC: copied with its bytes
	[InlineData(0x9000601Au, 100L, false)]   // the other cloud variants
	[InlineData(0x9000001Au, -1L, true)]     // online-only placeholder
	[InlineData(0xA000000Cu, 100L, true)]    // symlink
	[InlineData(0x80000017u, 100L, false)]   // WOF
	[InlineData(0u, 100L, false)]
	public void OnlyRealLinksAndPlaceholdersAreReplayed(uint tag, long lcn, bool replayed)
		=> Assert.Equal(replayed, (bool)Mw.Call("ReplaysAsLink", Node(tag, lcn))!);
}
