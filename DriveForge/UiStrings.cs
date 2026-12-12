using System.Collections.Generic;

namespace DriveForge;

// Localized UI strings. Keys that match a control's x:Name are applied automatically by ApplyLanguage
// (TextBlock/CheckBox/Button). Keys without a matching control are looked up in code via L(key) for the
// dynamic texts (mode descriptions, Start button, drive verdict, etc.). Missing keys fall back to English.
//
// This file is only the index. Each language lives in its own file, Strings\UiStrings.<code>.cs, as a method that
// returns that language's dictionary; add a language by adding a file and one line to the list below.
public partial class MainWindow
{
	private static readonly Dictionary<string, Dictionary<string, string>> Strings = MergeLanguages(
		StringsEn(),
		StringsRo(),
		StringsEs(),
		StringsFr(),
		StringsDe(),
		StringsIt(),
		StringsPt(),
		StringsNl(),
		StringsRu(),
		StringsPl(),
		StringsTr(),
		StringsUk(),
		StringsZh(),
		StringsJa(),
		StringsHi(),
		StringsId(),
		StringsAr()
	);

	private static Dictionary<string, Dictionary<string, string>> MergeLanguages(params Dictionary<string, Dictionary<string, string>>[] languages)
	{
		var all = new Dictionary<string, Dictionary<string, string>>();
		foreach (var one in languages)
			foreach (var (code, table) in one)
				all.Add(code, table);   // Add, not the indexer: a language declared twice must fail loudly
		return all;
	}
}