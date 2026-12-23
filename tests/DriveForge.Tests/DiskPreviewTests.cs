using System;
using System.IO;
using DriveForge;
using Xunit;

namespace DriveForge.Tests;

public class DiskPreviewTests
{
	[Fact]
	public void Parse_reads_partitions_and_other_disks_and_keeps_pipes_in_names()
	{
		PreviewLayout l = DiskPreview.Parse("P|1000|E|FAT32|400|My|Stick\r\nP|500||||\r\nD|0|2000|C: D:|Disk | A\r\nwarning\r\n");
		Assert.Equal(2, l.Partitions.Count);
		Assert.Equal("My|Stick", l.Partitions[0].Label);
		Assert.True(DiskPreview.IsReadable(l.Partitions[0]));
		Assert.False(DiskPreview.IsReadable(l.Partitions[1]));
		Assert.Equal("Disk | A", Assert.Single(l.Others).Name);
	}

	[Theory]
	[InlineData("N|0", true)]
	[InlineData("N|1\nP|100|E|NTFS|1|x", true)]
	[InlineData("N|2", false)]
	[InlineData("N|2\nP|100|E|NTFS|1|x", false)]
	[InlineData("N|", false)]
	[InlineData("", false)]
	public void A_failed_partition_query_is_not_an_empty_disk(string output, bool trusted) =>
		Assert.Equal(trusted, DiskPreview.ListsPartitions(output, DiskPreview.Parse(output)));

	[Fact]
	public void Scan_counts_files_and_ranks_the_first_level_folders()
	{
		string root = Path.Combine(Path.GetTempPath(), "df-preview-" + Guid.NewGuid().ToString("N"));
		try
		{
			Directory.CreateDirectory(Path.Combine(root, "big", "deeper"));
			Directory.CreateDirectory(Path.Combine(root, "small"));
			File.WriteAllBytes(Path.Combine(root, "big", "deeper", "a.bin"), new byte[300]);
			File.WriteAllBytes(Path.Combine(root, "small", "b.bin"), new byte[10]);
			File.WriteAllBytes(Path.Combine(root, "c.bin"), new byte[5]);
			PreviewScan s = DiskPreview.Scan(root, TimeSpan.FromSeconds(30), () => false);
			Assert.Equal(3, s.Files);
			Assert.Equal(315, s.Bytes);
			Assert.Equal(new[] { ("big", 300L), ("small", 10L) }, s.TopFolders);
			Assert.True(s.Complete);
		}
		finally { Directory.Delete(root, true); }
	}

	[Fact]
	public void Scan_that_is_stopped_or_cannot_read_says_it_is_incomplete()
	{
		Assert.False(DiskPreview.Scan(Path.GetTempPath(), TimeSpan.FromSeconds(30), () => true).Complete);
		Assert.False(DiskPreview.Scan(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), TimeSpan.FromSeconds(30), () => false).Complete);
	}
}
