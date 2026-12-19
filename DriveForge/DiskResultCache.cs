using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace DriveForge;

/// <summary>
/// A result measured on one physical drive, kept by disk number. Windows RECYCLES disk numbers when a removable drive is
/// unplugged and another is inserted, so a cache keyed by the number alone would hand the fast drive's measured speed
/// (and its green verdict) to a slow stick that was never tested, and would even let the pre-flight skip measuring it.
/// Each entry therefore carries the identity of the drive it was measured on, in the SAME record: there is no second
/// dictionary to forget to update, and <see cref="Prune"/> drops whatever the number no longer points at.
/// </summary>
internal sealed class DiskResultCache<T> where T : class
{
	private readonly Dictionary<int, (string Identity, T Value)> _items = new();

	/// <summary>Records <paramref name="value"/> for the drive now at <paramref name="diskNumber"/>, replacing an older one.</summary>
	internal void Set(int diskNumber, string identity, T value) => _items[diskNumber] = (identity, value);

	internal bool TryGet(int diskNumber, [NotNullWhen(true)] out T? value)
	{
		if (_items.TryGetValue(diskNumber, out var entry)) { value = entry.Value; return true; }
		value = null;
		return false;
	}

	internal bool Contains(int diskNumber) => _items.ContainsKey(diskNumber);

	internal int Count => _items.Count;

	/// <summary>
	/// After a rescan: removes every entry whose disk number is gone, or now points at a different drive.
	/// <paramref name="identityNow"/> gives the identity of the drive currently at a number, or null when there is none.
	/// Returns how many were removed.
	/// </summary>
	internal int Prune(Func<int, string?> identityNow)
	{
		int removed = 0;
		foreach (int number in _items.Keys.ToList())
		{
			string? now = identityNow(number);
			if (now == null || !string.Equals(_items[number].Identity, now, StringComparison.OrdinalIgnoreCase))
			{
				_items.Remove(number);
				removed++;
			}
		}
		return removed;
	}
}
