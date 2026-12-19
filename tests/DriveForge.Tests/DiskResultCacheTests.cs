using System.Collections.Generic;
using Xunit;

namespace DriveForge.Tests;

/// <summary>Windows recycles disk numbers; a measured result must follow the drive, never the number.</summary>
public sealed class DiskResultCacheTests
{
	private sealed record Measured(double Mb);

	private static Dictionary<int, string?> Now(params (int Number, string? Identity)[] drives)
	{
		var d = new Dictionary<int, string?>();
		foreach (var (n, i) in drives) d[n] = i;
		return d;
	}

	private static int Prune(DiskResultCache<Measured> cache, Dictionary<int, string?> now) =>
		cache.Prune(n => now.GetValueOrDefault(n));

	[Fact]
	public void AStoredResultIsReadBackForItsNumber()
	{
		var cache = new DiskResultCache<Measured>();
		cache.Set(3, "SN1|100", new Measured(250));
		Assert.True(cache.TryGet(3, out var m));
		Assert.Equal(250, m!.Mb);
		Assert.True(cache.Contains(3));
		Assert.False(cache.Contains(4));
		Assert.False(cache.TryGet(4, out var none)); Assert.Null(none);
	}

	[Fact]
	public void ARescanThatFindsTheSameDriveKeepsItsResult()
	{
		var cache = new DiskResultCache<Measured>();
		cache.Set(3, "SN1|100", new Measured(250));
		Assert.Equal(0, Prune(cache, Now((3, "SN1|100"))));
		Assert.True(cache.Contains(3));
	}

	[Fact]
	public void TheIdentityComparisonIgnoresCase()
	{
		var cache = new DiskResultCache<Measured>();
		cache.Set(3, "abc|100", new Measured(250));
		Assert.Equal(0, Prune(cache, Now((3, "ABC|100"))));
	}

	[Fact]
	public void ADifferentDriveReusingTheNumberDoesNotInheritTheResult()
	{
		var cache = new DiskResultCache<Measured>();
		cache.Set(3, "FastStick|64000000000", new Measured(250));
		Assert.Equal(1, Prune(cache, Now((3, "SlowStick|64000000000"))));
		Assert.False(cache.Contains(3));   // so the pre-flight measures it instead of skipping it
	}

	[Fact]
	public void ADriveThatIsGoneTakesItsResultWithIt()
	{
		var cache = new DiskResultCache<Measured>();
		cache.Set(3, "SN1|100", new Measured(250));
		Assert.Equal(1, Prune(cache, Now()));
		Assert.Equal(0, cache.Count);
	}

	[Fact]
	public void OnlyTheEntriesThatChangedAreDropped()
	{
		var cache = new DiskResultCache<Measured>();
		cache.Set(1, "A|1", new Measured(1)); cache.Set(2, "B|2", new Measured(2)); cache.Set(3, "C|3", new Measured(3));
		Assert.Equal(2, Prune(cache, Now((1, "A|1"), (3, "OTHER|3"))));
		Assert.True(cache.Contains(1)); Assert.False(cache.Contains(2)); Assert.False(cache.Contains(3));
	}

	[Fact]
	public void MeasuringAgainReplacesTheOldResultAndItsIdentityTogether()
	{
		var cache = new DiskResultCache<Measured>();
		cache.Set(3, "Old|1", new Measured(10));
		cache.Set(3, "New|1", new Measured(99));
		Assert.Equal(0, Prune(cache, Now((3, "New|1"))));   // the identity moved with the result
		Assert.Equal(99, cache.TryGet(3, out var m) ? m!.Mb : -1);
	}
}
