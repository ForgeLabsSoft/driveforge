using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Xunit;

namespace DriveForge.Tests;

/// <summary>The write retry and the on-disk session log: both exist for failures that cannot be produced on demand.</summary>
public sealed class ReliabilityTests
{
	/// <summary>Fails the first <c>failures</c> writes after taking half the block, as a dropped USB write can.</summary>
	private sealed class FlakyStream : MemoryStream
	{
		private int _failures;
		public FlakyStream(int failures) => _failures = failures;
		public override void Write(byte[] buffer, int offset, int count)
		{
			if (_failures-- > 0) { base.Write(buffer, offset, count / 2); throw new IOException("dropped"); }
			base.Write(buffer, offset, count);
		}
	}

	private static void Write(Stream target, byte[] block, long offset, bool stopped, List<string> log)
	{
		MethodInfo m = Mw.Method("WriteChunkWithRetry");
		try { m.Invoke(null, new object[] { target, block, block.Length, offset, (Func<bool>)(() => stopped), (Action<string>)log.Add, 0 }); }
		catch (TargetInvocationException ex) { throw ex.InnerException!; }
	}

	private static byte[] Block() => Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray();

	[Fact]
	public void AFailedWriteIsRetriedAtTheSameOffset()
	{
		var target = new FlakyStream(failures: 0);
		var log = new List<string>();
		Write(target, Block(), 0, false, log);
		var flaky = new FlakyStream(failures: 2);
		flaky.SetLength(0);
		Write(flaky, Block(), 0, false, log);
		Assert.Equal(target.ToArray(), flaky.ToArray());
		Assert.Equal(2, log.Count);
	}

	[Fact]
	public void ADriveThatKeepsFailingStillFails()
	{
		var log = new List<string>();
		Assert.Throws<IOException>(() => Write(new FlakyStream(failures: 100), Block(), 0, false, log));
		Assert.Equal(3, log.Count);
	}

	[Fact]
	public void StopEndsTheRetries()
	{
		var log = new List<string>();
		Assert.Throws<IOException>(() => Write(new FlakyStream(failures: 1), Block(), 0, true, log));
		Assert.Empty(log);
	}

	[Fact]
	public void TheSessionLogKeepsOnlyTheNewestFilesAndHasTheLineAtOnce()
	{
		string folder = Path.Combine(Path.GetTempPath(), "df-log-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		try
		{
			for (int i = 0; i < 30; i++) File.WriteAllText(Path.Combine(folder, $"session-20000101-0000{i:00}-1.log"), "");
			File.WriteAllText(Path.Combine(folder, "notes.txt"), "not ours");
			using var writer = (StreamWriter)Mw.Method("OpenSessionLog").Invoke(null, new object[] { folder })!;
			writer.WriteLine("first line");
			string[] logs = Directory.GetFiles(folder, "session-*.log").OrderBy(f => f, StringComparer.Ordinal).ToArray();
			Assert.Equal(20, logs.Length);
			Assert.True(File.Exists(Path.Combine(folder, "notes.txt")));
			using var reader = new StreamReader(new FileStream(logs[^1], FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
			Assert.Equal("first line", reader.ReadLine());
		}
		finally { Directory.Delete(folder, recursive: true); }
	}
}
