using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// tools/translations-same-as-english.txt lists values that are meant to equal English in a language, so the
/// "still untranslated" report stays honest. An entry must not outlive its reason: if the key was renamed, or the
/// language now has a real translation, the entry would silently hide a future untranslated string.
/// </summary>
public sealed class TranslationExemptionTests
{
	private static readonly Dictionary<string, Dictionary<string, string>> Strings =
		(Dictionary<string, Dictionary<string, string>>)Mw.Field("Strings");

	[Fact]
	public void EveryExemptionStillNamesAKeyThatIsReallyIdenticalToEnglish()
	{
		string path = Path.Combine(Mw.RepoRoot, "tools", "translations-same-as-english.txt");
		var problems = new List<string>();
		int entries = 0;
		foreach (string raw in File.ReadAllLines(path))
		{
			string body = raw.Contains('#') ? raw[..raw.IndexOf('#')].Trim() : raw.Trim();
			if (body.Length == 0) continue;
			string[] parts = body.Split((char[]?)null, System.StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length != 2) { problems.Add($"not 'Key lang,lang': {body}"); continue; }
			foreach (string lang in parts[1].Split(','))
			{
				entries++;
				if (!Strings.TryGetValue(lang, out var table)) problems.Add($"{parts[0]}: unknown language '{lang}'");
				else if (!Strings["en"].ContainsKey(parts[0])) problems.Add($"{parts[0]}: no such key in English any more");
				else if (!table.TryGetValue(parts[0], out string? value)) problems.Add($"{parts[0]} [{lang}]: key missing");
				else if (value != Strings["en"][parts[0]]) problems.Add($"{parts[0]} [{lang}]: now translated, remove it from the list");
			}
		}
		Assert.True(entries > 0, "the exemption list is empty or unread");
		Assert.True(problems.Count == 0, "Stale entries in tools/translations-same-as-english.txt:\n  " + string.Join("\n  ", problems));
	}
}
