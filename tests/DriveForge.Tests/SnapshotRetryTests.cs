using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace DriveForge.Tests;

/// <summary>The snapshot retry: Windows refuses a second snapshot while one is being made, which no test can stage.</summary>
public sealed class SnapshotRetryTests
{
	private static Task<string> Run(Func<Task<string>> create, List<string> log, bool stopped = false) =>
		(Task<string>)Mw.Method("RunSnapshotScriptAsync").Invoke(null, new object[] { create, (Func<bool>)(() => stopped), (Action<string>)log.Add, 0 })!;

	private static Func<Task<string>> Failing(int code, int times, List<int> calls) => () =>
	{
		calls.Add(code);
		return calls.Count <= times
			? Task.FromException<string>(new InvalidOperationException($"powershell.exe exited with code 1.\nVSS snapshot failed with code {code}\nAt line:4"))
			: Task.FromResult("done");
	};

	[Fact]
	public async Task ABusySnapshotServiceIsTriedAgain()
	{
		var calls = new List<int>();
		Assert.Equal("done", await Run(Failing(9, 2, calls), new List<string>()));
		Assert.Equal(3, calls.Count);
	}

	[Theory]
	[InlineData(9, 5)]   // still busy after every try
	[InlineData(6, 1)]   // no space: waiting cannot help
	public async Task ARealFailureIsReportedInWords(int code, int expectedCalls)
	{
		var calls = new List<int>();
		Exception ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Run(Failing(code, 99, calls), new List<string>()));
		Assert.Equal("UserFacingException", ex.GetType().Name);
		Assert.Contains(code.ToString(), ex.Message);
		Assert.Equal(expectedCalls, calls.Count);
	}

	[Fact]
	public async Task StopEndsTheWait()
	{
		var calls = new List<int>();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(Failing(9, 99, calls), new List<string>(), stopped: true));
		Assert.Single(calls);
	}
}
