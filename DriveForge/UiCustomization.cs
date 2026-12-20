using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace DriveForge;

// UI customization: multi-language localization + live theming (accent colour + base theme).
// Kept in a separate partial-class file so the cloning engine in MainWindow.cs is untouched.
public partial class MainWindow
{
	private sealed record LanguageOption(string Code, string Display);

	private static readonly LanguageOption[] AllLanguages = new[]
	{
		new LanguageOption("en", "English"),
		new LanguageOption("ro", "Română"),
		new LanguageOption("de", "Deutsch"),
		new LanguageOption("fr", "Français"),
		new LanguageOption("es", "Español"),
		new LanguageOption("it", "Italiano"),
		new LanguageOption("pt", "Português"),
		new LanguageOption("nl", "Nederlands"),
		new LanguageOption("ru", "Русский"),
		new LanguageOption("pl", "Polski"),
		new LanguageOption("tr", "Türkçe"),
		new LanguageOption("uk", "Українська"),
		new LanguageOption("zh", "中文"),
		new LanguageOption("ja", "日本語"),
		new LanguageOption("hi", "हिन्दी"),
		new LanguageOption("id", "Bahasa Indonesia"),
		new LanguageOption("ar", "العربية"),
	};

	// The list the dropdown shows: English pinned at the top, everything else by the name the user actually reads.
	//
	// Sorted here rather than hand-ordered in the literal above, so a language added later lands in its place
	// instead of at the end - which is how the old order drifted into no order at all.
	//
	// Ordinal, deliberately, not StringComparer.CurrentCulture: a culture-aware sort would order the list
	// differently on a Turkish or a Swedish machine, and the dropdown is the same list for everyone. The cost is
	// that names not written in the Latin alphabet collate after those that are, which is the only predictable
	// place to put them anyway.
	//
	// Safe to reorder: the saved setting holds the language CODE, and the selected index is recomputed from it
	// with Array.FindIndex, so nobody's language changes when this order does.
	//
	// Must stay BELOW AllLanguages. Static initialisers run in textual order, so declaring this first reads a null
	// AllLanguages and MainWindow then throws TypeInitializationException the first time anything touches it - the
	// entire window, not just the dropdown. The compiler does not warn; TheLanguageDropdownPutsEnglishFirst... does.
	private static readonly LanguageOption[] Languages =
		AllLanguages.Where(l => l.Code == "en")
			.Concat(AllLanguages.Where(l => l.Code != "en").OrderBy(l => l.Display, StringComparer.Ordinal))
			.ToArray();

	// Accent presets: label + hex.
	private static readonly (string Name, string Hex)[] AccentPresets = new[]
	{
		("Blue", "2563EB"), ("Indigo", "4F46E5"), ("Violet", "7C3AED"), ("Fuchsia", "C026D3"),
		("Pink", "DB2777"), ("Red", "DC2626"), ("Orange", "EA580C"), ("Amber", "D97706"),
		("Emerald", "059669"), ("Teal", "0D9488"), ("Cyan", "0891B2"), ("Sky", "0284C7"),
	};

	private static string currentLanguage = "en";   // static so the nested DiskItem can localise its own row
	private bool uiCustomizationReady;

	private string SettingsFilePath => Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
		"DriveForge", "ui-settings.ini");

	private void InitializeUiCustomization()
	{
		// Language dropdown
		LanguageBox.Items.Clear();
		foreach (LanguageOption lang in Languages)
		{
			LanguageBox.Items.Add(lang.Display);
		}

		// Accent swatches
		AccentPresetsPanel.Children.Clear();
		foreach ((string name, string hex) in AccentPresets)
		{
			Button swatch = new Button
			{
				Width = 40,
				Height = 40,
				Margin = new Thickness(0, 0, 8, 8),
				Tag = hex,
				ToolTip = name,
				Background = new SolidColorBrush(HexToColor(hex)),
				BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
			};
			swatch.Click += AccentPreset_Click;
			AccentPresetsPanel.Children.Add(swatch);
		}

		// The About line carried a version typed into the XAML by hand, so it drifted the moment a release went out:
		// it read "DriveForge 4.3.3" in a 4.4.0 build, telling every user the wrong version and making any bug report
		// based on it misleading. Read it from the assembly instead, where the release tag is already checked against
		// it in CI, and it can never disagree again.
		if (AboutVersionText != null) { AboutVersionText.Text = "DriveForge " + AppVersionString(); }

		(string savedLang, string? savedAccent, string? savedBase, string savedTheme) = LoadSettings();
		// First launch (no settings file yet): default to the OS display language so users see their own language.
		if (!File.Exists(SettingsFilePath))
		{
			string osLang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
			if (Array.FindIndex(Languages, l => l.Code == osLang) >= 0) { savedLang = osLang; }
		}
		// Restoring saved settings is not a user choice, so nothing in here may write settings back.
		//
		// uiCustomizationReady used to go up BEFORE the line below, which defeated the only thing it is for. Setting
		// SelectedIndex raises SelectionChanged synchronously, that handler calls SaveSettings, and it ran while the
		// theme and accent were still the built-in dark blue - they are applied further down. So every start quietly
		// overwrote the user's saved appearance with the defaults. The window still looked right for the rest of the
		// session, because the correct values were applied to it a moment later; the loss only showed on the NEXT
		// start. Any Light mode, accent or base colour therefore survived exactly one restart.
		//
		// The flag now means what it says - "the user is in control from here" - and goes up last. The language is
		// applied explicitly, since the handler that used to do it is correctly suppressed during start-up.
		int langIndex = Array.FindIndex(Languages, l => l.Code == savedLang);
		int index = langIndex >= 0 ? langIndex : 0;
		LanguageBox.SelectedIndex = index;
		currentLanguage = Languages[index].Code;
		ApplyLanguage(currentLanguage);
		ApplyAppTheme(savedTheme, persist: false);
		// Base-theme presets are dark variants — only apply them when not in Light mode.
		if (!IsLightTheme(savedTheme) && !string.IsNullOrEmpty(savedBase)) { ApplyBaseTheme(HexToColor(savedBase!), persist: false); }
		if (!string.IsNullOrEmpty(savedAccent)) { ApplyAccent(HexToColor(savedAccent!), persist: false); }
		uiCustomizationReady = true;
	}

	private string currentThemeMode = "dark";

	private void Theme_Click(object sender, RoutedEventArgs e)
	{
		if (sender is Button b && b.Tag is string mode) { ApplyAppTheme(mode, persist: true); }
	}

	private static bool SystemUsesLightTheme()
	{
		try
		{
			using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
			return k?.GetValue("AppsUseLightTheme") is int v && v == 1;
		}
		catch { return false; }
	}

	private bool IsLightTheme(string mode) => mode == "light" || (mode == "system" && SystemUsesLightTheme());

	// Swaps the whole color palette for Dark or Light (System follows Windows).
	private void ApplyAppTheme(string mode, bool persist = true)
	{
		currentThemeMode = (mode == "light" || mode == "system") ? mode : "dark";
		bool light = IsLightTheme(currentThemeMode);
		if (light)
		{
			MutateBrush("NavyBrush", HexToColor("EEF2F7"));
			MutateBrush("PanelBrush", HexToColor("FFFFFF"));
			MutateBrush("PanelAltBrush", HexToColor("F1F5F9"));
			MutateBrush("TextBrush", HexToColor("0F172A"));
			MutateBrush("MutedBrush", HexToColor("475569"));
			MutateBrush("BoxBrush", HexToColor("E8EEF5"));
			MutateBrush("DividerBrush", HexToColor("CBD5E1"));
			MutateBrush("Border2Brush", HexToColor("D1D5DB"));
			MutateBrush("DangerFgBrush", HexToColor("B91C1C"));
			MutateBrush("DangerSoftBrush", HexToColor("FEE2E2"));
			MutateBrush("CautionFgBrush", HexToColor("92400E"));
			MutateBrush("CautionSoftBrush", HexToColor("FEF3C7"));
		}
		else
		{
			MutateBrush("NavyBrush", HexToColor("0F172A"));
			MutateBrush("PanelBrush", HexToColor("111827"));
			MutateBrush("PanelAltBrush", HexToColor("172033"));
			MutateBrush("TextBrush", HexToColor("F8FAFC"));
			MutateBrush("MutedBrush", HexToColor("CBD5E1"));
			MutateBrush("BoxBrush", HexToColor("0B1220"));
			MutateBrush("DividerBrush", HexToColor("1E3A5F"));
			MutateBrush("Border2Brush", HexToColor("334155"));
			MutateBrush("DangerFgBrush", HexToColor("F87171"));
			MutateBrush("DangerSoftBrush", HexToColor("2A1418"));
			MutateBrush("CautionFgBrush", HexToColor("FBBF24"));
			MutateBrush("CautionSoftBrush", HexToColor("2A2112"));
		}
		if (persist) { SaveSettings(); }
	}

	// ---------- Localization ----------

	private void LanguageBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (!uiCustomizationReady || LanguageBox.SelectedIndex < 0) { return; }
		currentLanguage = Languages[LanguageBox.SelectedIndex].Code;
		ApplyLanguage(currentLanguage);
		SaveSettings();
	}

	// Looks up a localized string for the current language, falling back to English then the key itself.
	private static string L(string key) => ExpandTaskRefs(LRaw(key));

	/// <summary>The stored text for a key, with no reference expansion. Falls back to English, then to the key.</summary>
	private static string LRaw(string key)
	{
		if (Strings.TryGetValue(currentLanguage, out Dictionary<string, string>? d) && d.TryGetValue(key, out string? v))
			return v;
		if (Strings["en"].TryGetValue(key, out string? e))
			return e;
		return key;
	}

	private static readonly Regex TaskRefPattern = new Regex(@"\[\[([A-Za-z0-9_]+)\]\]", RegexOptions.Compiled);

	/// <summary>
	/// Fills in [[SomeKey]] with that key's text, so a sentence can name another task without freezing its name.
	///
	/// A handful of strings point the reader somewhere else — "…use 'Restore image' instead". Writing the name into
	/// the sentence meant the sentence got translated and the name did not, so sixteen languages sent people to a
	/// button whose label reads something different. The reference is resolved from the SAME key the sidebar uses,
	/// so a rename moves both at once.
	///
	/// LRaw, not L: one level of expansion only, so a reference cannot resolve into another and loop. A reference to
	/// a key that does not exist resolves to the key's own name, which is visible and harmless rather than a crash.
	/// </summary>
	private static string ExpandTaskRefs(string text)
	{
		if (text.IndexOf("[[", StringComparison.Ordinal) < 0) return text;   // the overwhelmingly common case
		return TaskRefPattern.Replace(text, m => LRaw(m.Groups[1].Value));
	}

	private void ApplyLanguage(string lang)
	{
		if (!Strings.TryGetValue(lang, out Dictionary<string, string>? dict))
		{
			dict = Strings["en"];
		}
		Dictionary<string, string> fallback = Strings["en"];
		// Resolved against THIS dictionary, not through L(): the parameter decides the language here, and a
		// renderer that reads a global instead of its own argument is one refactor away from being wrong.
		string Text(string k) => dict.TryGetValue(k, out string? dv) ? dv
			: fallback.TryGetValue(k, out string? ev) ? ev : k;
		foreach (string key in fallback.Keys)
		{
			// Expand [[OtherKey]] here too. This loop wrote the RAW dictionary value into the control, so a
			// sentence that names another control by reference - the mechanism that exists precisely so the name
			// follows the language - reached the screen as literal markup: the duplicate-files hint read
			// 'apasă „[[AnalyzeKeepFirstButton]]”'. References only ever worked for keys rendered through L(),
			// and nothing said which keys those were. One level, like ExpandTaskRefs, so none can loop.
			string text = TaskRefPattern.Replace(Text(key), m => Text(m.Groups[1].Value));
			object? control = FindName(key);
			switch (control)
			{
				case TextBlock tb: tb.Text = text; break;
				case CheckBox cb: cb.Content = text; break;
				case System.Windows.Controls.Expander ex: ex.Header = text; break;
				case System.Windows.Controls.TabItem ti: ti.Header = text; break;
				case System.Windows.Controls.GroupBox gb: gb.Header = text; break;
				case Button btn: btn.Content = text; break;
			}
		}
		// Right-to-left languages (Arabic) flip the whole layout.
		FlowDirection = lang == "ar" ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
		// Re-apply the texts that are set dynamically in code so they follow the language too.
		RefreshLocalizedDynamicText();
		ApplyAccessibilityNames();
		ApplyToolTips();
		RefreshCleanLabels(); // data-driven clean categories follow the language too
		// CleanRunButton is BOTH a control name and a string key, so the loop above resets it to the static
		// "Clean now" — throwing away the computed size ("Clean now — 4.2 GB") that Analyze put there.
		RecomputeCleanTotal();
		// The two RESULT lines are written once, when the work finishes, and then sit on screen — so they stayed in
		// the language they were written in. Measured: "About 2.0 GB can be freed." and "20 deleted files" were still
		// English under an otherwise Romanian window. Both are re-derived from live state rather than remembered as
		// sentences, so there is nothing to go stale.
		//
		// Only while idle: during a run these same labels carry progress ("Cleaning temporary files…"), and
		// overwriting that with a finished-looking total would be a worse lie than the wrong language.
		// Re-derive whichever line is actually on screen. This used to always rebuild ANALYZE's sentence:
		// it summed every category including the ones Advanced hides, it summed the -1 sentinel of every
		// row that had not been measured, and after a clean it replaced the run's own result with a
		// different claim rather than translating it.
		if (!isBusy && CleanStatusText != null)
		{
			string? ran = CleanRunResultLine();
			if (ran != null) CleanStatusText.Text = ran;
			else UpdateCleanAnalyzeLine(force: true);
		}
		if (!isBusy && _lastScan != null)
		{
			UpdateRecoverSelectionInfo();
			// Every row's status is a dictionary key now, so the whole column re-renders in the new language.
			// It used to be a sentence baked in at scan time: the header above it translated (just below) and
			// every row under that header stayed in whatever language the scan had run in.
			foreach (var f in _lastScan.Files) f.RaiseRendered();
		}
		// The same trap, and it swallowed the whole Drive tools card. ToolHealthText, ToolDriveTitleText,
		// ToolSerialText, ToolFirmwareText, ToolInterfaceText, ToolSizeText and ToolRecommendationDetailText are all
		// control names AND string keys, so the loop above overwrote the selected drive's real readings with the
		// static placeholders — "Unknown" where its health had been.
		//
		// Measured: open Drive tools (health reads "Good"), switch language, come back — "Unknown". And it stayed
		// Unknown afterwards, because the overview only re-renders when the SELECTED DISK changes, which it had not.
		// Clearing that guard forces the re-render, and it restores the cached SMART report and speed result in the
		// new language too, since the overview already knows how to do both.
		_lastOverviewDiskKey = "\0uninitialized";
		UpdateDriveToolOverview();
		InvalidateLayoutAfterLanguageChange();
	}

	// A button whose label gets longer in the new language kept the width it had for the old one: in Russian
	// "Safely remove" became "Безопасно извлечь" and the Restore / Clone pages showed it cut off ("…зопасно извле…").
	// Measured, not guessed: the text itself asked for 118 px, the button around it was still sized for 83. A plain
	// InvalidateMeasure on the button did not help - some layer in between kept its cached size - but invalidating the
	// whole tree once does. Done when the window is idle, so it runs after the texts above have all been applied and
	// not in the middle of a layout pass, and only on a language change, so it costs nothing while the app is in use.
	private void InvalidateLayoutAfterLanguageChange()
	{
		static void Invalidate(DependencyObject d)
		{
			if (d is UIElement u) u.InvalidateMeasure();
			for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(d); i++)
				Invalidate(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
		}
		Dispatcher.BeginInvoke(new Action(() => { Invalidate(this); UpdateLayout(); }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
	}

	// Localizes hover tooltips. ApplyLanguage only sets .Text/.Content/.Header, never .ToolTip, so the
	// tooltips are handled here: each named control gets its tooltip from the "<Name>Tip" key. Controls
	// whose key isn't translated yet fall back to English via L(); a missing element is skipped.
	private static readonly string[] _toolTipNames =
	{
		"HelpButton", "SettingsButton", "VerifyIsoButton", "DiskBox", "EjectDriveButton",
		"BypassRequirementsCheck", "BypassAccountCheck", "DebloatCheck", "AddNetworkDriversCheck",
		"AddAllDriversCheck", "BitLockerCheck", "BitLockerResumeCheck", "DataPartitionCheck",
		"CloneOtherPartitionsCheck", "VerifyContentCheck", "VerifyImageWriteCheck", "DuplicateToManyCheck", "CompactImageCheck", "EjectWhenDoneCheck",
		"ScheduleCloneButton", "ScheduleBackupButton", "HealthToolButton", "SpeedToolButton", "ScanToolButton", "SurfaceToolButton",
		"CapacityToolButton", "FormatToolButton", "PartitionToolButton", "TestBootToolButton",
		"WipeToolButton", "ShredToolButton", "DiagDiskBox", "RecoverDeepScanButton", "RecoverMoreButton",
		"RecoverZipButton", "DonateButton", "ReportProblemButton", "SourceButton", "AnalyzeMasterBox", "AnalyzeSimilarButton", "AnalyzeGalleryButton",
		"RecoverRecycleButton", "RecoverGalleryButton",
	};

	private void ApplyToolTips()
	{
		var en = Strings["en"];
		foreach (string name in _toolTipNames)
		{
			if (FindName(name) is System.Windows.FrameworkElement el)
			{
				string key = name + "Tip";
				// Only override if we actually have a string for it (keeps the XAML English tooltip otherwise).
				if (en.ContainsKey(key)) el.ToolTip = L(key);
			}
		}
	}

	// Gives icon-only buttons and label-less inputs a localized screen-reader name (AutomationProperties.Name),
	// so the app is usable with Narrator / NVDA. Re-runs on language change so the names stay localized.
	private void ApplyAccessibilityNames()
	{
		void Set(System.Windows.DependencyObject? c, string key)
		{
			if (c != null) System.Windows.Automation.AutomationProperties.SetName(c, L(key));
		}
		Set(FindName("HelpButton") as System.Windows.DependencyObject, "A11yHelp");
		Set(FindName("SettingsButton") as System.Windows.DependencyObject, "SbSettingsT");
		Set(FindName("NavCreate") as System.Windows.DependencyObject, "SbCreateT");
		Set(FindName("NavClonePortable") as System.Windows.DependencyObject, "SbClonePT");
		Set(FindName("NavCloneInternal") as System.Windows.DependencyObject, "SbCloneIT");
		Set(FindName("NavExportVhdx") as System.Windows.DependencyObject, "TbExportVhdx");
		Set(FindName("NavBackup") as System.Windows.DependencyObject, "SbBackupT");
		Set(FindName("NavRestore") as System.Windows.DependencyObject, "SbRestoreT");
		Set(FindName("NavExtract") as System.Windows.DependencyObject, "SbExtractT");
		Set(FindName("NavLinux") as System.Windows.DependencyObject, "SbLinuxT");
		Set(FindName("NavDownloadIso") as System.Windows.DependencyObject, "SbDownloadT");
		Set(FindName("NavMultiBoot") as System.Windows.DependencyObject, "SbMultiBootT");
		Set(FindName("NavTools") as System.Windows.DependencyObject, "SbToolsT");
		Set(FindName("NavRecover") as System.Windows.DependencyObject, "SbRecoverT");
		Set(FindName("NavClean") as System.Windows.DependencyObject, "SbCleanT");
		Set(FindName("RecoverVolumeBox") as System.Windows.DependencyObject, "RecVolumeLabel");
		Set(FindName("RecoverSearchBox") as System.Windows.DependencyObject, "A11ySearch");
		Set(FindName("RecoverTypeBox") as System.Windows.DependencyObject, "A11yTypeFilter");
		Set(FindName("RecoverGrid") as System.Windows.DependencyObject, "RecPanelTitle");
		Set(FindName("AnalyzePathBox") as System.Windows.DependencyObject, "AnalyzeFolderLabel");
		Set(FindName("AnalyzeTreemap") as System.Windows.DependencyObject, "A11yTreemap");
		Set(FindName("BigFilesGrid") as System.Windows.DependencyObject, "AnalyzeBigFilesTab");
		Set(FindName("DupesGrid") as System.Windows.DependencyObject, "AnalyzeDupesTab");
		Set(FindName("IsoUrlBox") as System.Windows.DependencyObject, "DlUrlHint");
		Set(FindName("DistroBox") as System.Windows.DependencyObject, "DlAutoLabel");
	}

	// Re-applies localized text for controls whose content is chosen at runtime (mode descriptions, Start
	// button, drive verdict, readiness hint). Safe to call after the window is built.
	private void RefreshLocalizedDynamicText()
	{
		if (ModeBox == null) return;
		int mode = ModeBox.SelectedIndex;
		bool cloneMode = mode == ModeCloneCurrentWindows || mode == ModeCloneInternal;
		bool backupMode = mode == ModeBackupImage;
		bool isoWriteMode = mode == ModeWriteIsoImage;
		bool restoreMode = mode == ModeRestoreSavedClone;
		if (SourceHelpText != null)
		{
			SourceHelpText.Text = isoWriteMode ? L("DescIsoWrite") : backupMode ? (L("DescBackup") + "\n\n" + L("DescBackupVhdxHint")) : cloneMode ? L("DescClone")
				: restoreMode ? L("DescRestore") : L("DescInstall");
		}
		// Step-2 heading: keep the per-mode override alive after a language switch (the generic FindName loop resets it).
		if (Step2Title != null) Step2Title.Text = isoWriteMode ? L("Step2IsoImage") : restoreMode ? L("Step2ImageFile") : L("Step2Title");
		// The task header and the admin badge are both control-name-vs-string-key mismatches, so the FindName loop
		// skips them and they kept the language they were written in at startup — the header stayed English in a
		// fully German window, and the badge with it.
		if (TaskTitleText != null) TaskTitleText.Text = LocalizedTaskTitle();
		// The duplicator's two code-set labels. The button reuses the Recover panel's existing select-all pair
		// rather than inventing a third translation of the same two words.
		RefreshDupLabels();
		UpdateAdminStatus();
		// The stats row carries an English design-time default from the XAML that nothing overwrites until the first
		// operation runs, so switching language on a freshly-started app left exactly one English line
		// ("Progress: 0.0% | Elapsed: ... | Remaining: ...") in an otherwise fully translated window. Only refresh it
		// only while the row is still that untouched default — once any operation has written it, the numbers there
		// are real (including the partial verdict a stopped surface test deliberately leaves behind) and must survive.
		if (ProgressStatsText != null && _progressRowIsXamlDefault)
			ProgressStatsText.Text = string.Format(L("ProgStats"), "0.0", "", "00:00:00", "--:--:--");
		if (BootModeText != null) BootModeText.Text = L("BootModeText");
		// Export-to-VHDX panel: its controls have x:Names that don't match string keys, so ApplyLanguage's FindName
		// loop skips them. Re-localize here so switching language while the panel is open updates it immediately.
		if (ExPanelTitle != null) ExPanelTitle.Text = L("TbExportVhdx");
		if (ExPanelDesc != null) ExPanelDesc.Text = L("SbExportVhdxS") + "\n\n" + L("ExportVhdxBackupHint");
		if (ExportVhdxRunButton != null) ExportVhdxRunButton.Content = L("TbExportVhdx");
		// Pause buttons encode LIVE STATE in their caption, so the generic FindName loop above (which writes the
		// static "Pause" key) makes them lie: switch language while an operation is paused and the button that
		// resumes it starts reading "Pause". RecoverPauseButton has the mirror-image bug — it is not a string key at
		// all, so the loop never touches it and it keeps the PREVIOUS language's caption until the next state change.
		if (PauseButton != null) PauseButton.Content = L(isPaused ? "BtnResume" : "BtnPause");
		if (ToolPauseButton != null) ToolPauseButton.Content = L(isPaused ? "BtnResume" : "BtnPause");
		if (RecoverPauseButton != null) RecoverPauseButton.Content = L(_recoverPaused ? "BtnResume" : "BtnPause");
		if (StartButton != null)
		{
			StartButton.Content = backupMode ? L("StartBackup") : cloneMode ? L("StartClone")
				: mode == ModeRestoreSavedClone ? L("StartRestore") : L("StartInstall");
		}
		UpdateDriveVerdict();
		UpdateStartReadiness();
		// SMART table: localize the column headers, and relabel its rows in the new language if a
		// report is already loaded (BuildSmartRows is side-effect-free, so this is safe to re-run).
		if (SmartGrid != null && SmartGrid.Columns.Count >= 3)
		{
			SmartGrid.Columns[0].Header = L("SmColAttr");
			SmartGrid.Columns[1].Header = L("SmColValue");
			SmartGrid.Columns[2].Header = L("SmColStatus");
			if (_diagDisk != null && _diagReport != null) SmartGrid.ItemsSource = BuildSmartRows(_diagDisk, _diagReport);
		}
		// Recover-deleted-files table: localize its column headers (the row Status text is localized at scan time).
		if (RecoverGrid != null && RecoverGrid.Columns.Count >= 6)
		{
			RecoverGrid.Columns[0].Header = L("RfColRecover");
			RecoverGrid.Columns[1].Header = L("RfColName");
			RecoverGrid.Columns[2].Header = L("RfColFolder");
			RecoverGrid.Columns[3].Header = L("RfColSize");
			RecoverGrid.Columns[4].Header = L("RfColModified");
			RecoverGrid.Columns[5].Header = L("RfColStatus");
		}
		// Disk-space analyzer grids.
		if (BigFilesGrid != null && BigFilesGrid.Columns.Count >= 5)
		{
			BigFilesGrid.Columns[0].Header = L("AnDel");
			BigFilesGrid.Columns[1].Header = L("AnFileName");
			BigFilesGrid.Columns[2].Header = L("AnFolder");
			BigFilesGrid.Columns[3].Header = L("AnModified");
			BigFilesGrid.Columns[4].Header = L("AnSize");
		}
		if (DupesGrid != null && DupesGrid.Columns.Count >= 6)
		{
			DupesGrid.Columns[0].Header = L("AnDel");
			DupesGrid.Columns[1].Header = L("AnGroup");
			DupesGrid.Columns[2].Header = L("AnFileName");
			DupesGrid.Columns[3].Header = L("AnFolder");
			DupesGrid.Columns[4].Header = L("AnModified");
			DupesGrid.Columns[5].Header = L("AnSize");
		}
		// A RUNNING operation's progress row is written from code, so it has to follow the language like every other
		// dynamic string - measured on screen: switching to Arabic mirrored the whole window and changed every label
		// around a row still reading "Progress: ... | Elapsed: ... | Remaining: ..." in English.
		//
		// An IDLE row is deliberately left alone. The guarded write above already repaints it while it is still the
		// untouched XAML default, which is the only idle case that needs it; once an operation has written the row,
		// what is there may be a VERDICT - the clone and the image write put "Failed after hh:mm:ss" there after
		// SetBusy(false) and clear stopRequested so nothing can wipe it, and a stopped surface test restores its
		// partial bar so the row agrees with the "not a verdict either way" dialog. Blanking those to "0.0%" turns
		// a failed run into an idle one, which is worse than a row whose labels are a language behind.
		if (ProgressBar != null && isBusy) UpdateProgressStats();

		// Recover "⋯ More" overflow menu items (ContextMenu is a separate namescope, so set by index).
		if (RecoverMoreButton?.ContextMenu != null && RecoverMoreButton.ContextMenu.Items.Count >= 6)
		{
			if (RecoverMoreButton.ContextMenu.Items[0] is System.Windows.Controls.MenuItem mi0) mi0.Header = L("CreateImageButton");
			if (RecoverMoreButton.ContextMenu.Items[1] is System.Windows.Controls.MenuItem mi1) mi1.Header = L("CreateWholeImageButton");
			if (RecoverMoreButton.ContextMenu.Items[2] is System.Windows.Controls.MenuItem mi2) mi2.Header = L("OpenImageButton");
			if (RecoverMoreButton.ContextMenu.Items[4] is System.Windows.Controls.MenuItem mi4) mi4.Header = L("RecoverSaveSessionButton");
			if (RecoverMoreButton.ContextMenu.Items[5] is System.Windows.Controls.MenuItem mi5) mi5.Header = L("RecoverOpenSessionButton");
		}
	}

	// ---------- Theming ----------

	private void SettingsButton_Click(object sender, RoutedEventArgs e) => SettingsOverlay.Visibility = Visibility.Visible;
	private void SettingsClose_Click(object sender, RoutedEventArgs e) => SettingsOverlay.Visibility = Visibility.Collapsed;

	private void AccentPreset_Click(object sender, RoutedEventArgs e)
	{
		if (sender is Button b && b.Tag is string hex) { ApplyAccent(HexToColor(hex)); }
	}

	private void BaseTheme_Click(object sender, RoutedEventArgs e)
	{
		if (!(sender is Button b && b.Tag is string hex)) { return; }
		// Base presets are DARK backgrounds, and ApplyBaseTheme repaints only the window and panels — the text
		// colour belongs to the light/dark mode. Clicking one while in Light mode therefore left near-black panels
		// carrying Light mode's near-black text: measured at 1.01:1 contrast, a window that cannot be read, with no
		// way back except restarting. Start-up already refuses to restore a dark base in Light mode for exactly this
		// reason; the click handlers did not.
		//
		// Switching the mode rather than ignoring the click: picking a dark colour is a clear request for the dark
		// look, and a button that silently does nothing is its own defect.
		if (IsLightTheme(currentThemeMode)) { ApplyAppTheme("dark", persist: false); }
		ApplyBaseTheme(HexToColor(hex));
	}

	private void ColorSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		// Fires during XAML load as each slider gets its initial value — the other sliders and the
		// preview brush may not exist yet, so null-guard every field before touching them.
		if (CustomPreviewBrush == null || RedSlider == null || GreenSlider == null || BlueSlider == null) { return; }
		CustomPreviewBrush.Color = Color.FromRgb((byte)RedSlider.Value, (byte)GreenSlider.Value, (byte)BlueSlider.Value);
	}

	private void ApplyCustomAccent_Click(object sender, RoutedEventArgs e)
	{
		ApplyAccent(Color.FromRgb((byte)RedSlider.Value, (byte)GreenSlider.Value, (byte)BlueSlider.Value));
	}

	private void ResetTheme_Click(object sender, RoutedEventArgs e)
	{
		// Reset has to include the light/dark mode, not just the two colours. Restoring the default DARK base while
		// Light mode stayed on painted every panel #0F172A — the exact colour Light mode uses for its text. 1.00:1:
		// the window was still there, and completely invisible.
		ApplyAppTheme("dark", persist: false);
		ApplyAccent(HexToColor("2563EB"));
		ApplyBaseTheme(HexToColor("0F172A"));
	}

	private void ApplyAccent(Color color, bool persist = true)
	{
		MutateBrush("BlueBrush", color);
		if (RedSlider != null && GreenSlider != null && BlueSlider != null) { RedSlider.Value = color.R; GreenSlider.Value = color.G; BlueSlider.Value = color.B; }
		if (CustomPreviewBrush != null) { CustomPreviewBrush.Color = color; }
		if (persist) { SaveSettings(); }
	}

	private void ApplyBaseTheme(Color baseColor, bool persist = true)
	{
		// Derive panel shades a few steps lighter than the base background for depth.
		MutateBrush("NavyBrush", baseColor);
		MutateBrush("PanelBrush", Lighten(baseColor, 0.06));
		MutateBrush("PanelAltBrush", Lighten(baseColor, 0.10));
		HighlightThemeButtons();
		if (persist) { SaveSettings(); }
	}

	// Fills the active Appearance button so the choice (incl. System) is visible even if colors don't change.
	private void HighlightThemeButtons()
	{
		var map = new (Button b, string mode)[] { (ThemeDarkButton, "dark"), (ThemeLightButton, "light"), (ThemeSystemButton, "system") };
		var accent = Resources["BlueBrush"] as Brush;
		foreach (var (b, mode) in map)
		{
			if (b == null) continue;
			bool active = mode == currentThemeMode;
			b.Background = active ? accent : Brushes.Transparent;
			b.BorderBrush = accent;
			b.Foreground = active ? Brushes.White : (Resources["TextBrush"] as Brush);
		}
	}

	private void MutateBrush(string key, Color color)
	{
		// XAML resource brushes get FROZEN once the styles that reference them are sealed, so their .Color
		// can no longer be mutated. Instead replace the resource entry with a fresh brush — every themeable
		// usage references it via DynamicResource, so the swap propagates live across the whole window.
		Resources[key] = new SolidColorBrush(color);
	}

	private static Color Lighten(Color c, double amount)
	{
		byte L(byte v) => (byte)Math.Min(255, v + (255 - v) * amount);
		return Color.FromRgb(L(c.R), L(c.G), L(c.B));
	}

	private static Color HexToColor(string hex)
	{
		hex = hex.TrimStart('#');
		if (hex.Length == 6)
		{
			try
			{
				return Color.FromRgb(
					Convert.ToByte(hex.Substring(0, 2), 16),
					Convert.ToByte(hex.Substring(2, 2), 16),
					Convert.ToByte(hex.Substring(4, 2), 16));
			}
			catch { /* corrupted (non-hex) settings value — fall back to the default accent below */ }
		}
		return Color.FromRgb(0x25, 0x63, 0xEB);
	}

	private static string ColorToHex(Color c) => $"{c.R:X2}{c.G:X2}{c.B:X2}";

	// ---------- Persistence ----------

	private (string lang, string? accent, string? baseTheme, string theme) LoadSettings()
	{
		try
		{
			if (File.Exists(SettingsFilePath))
			{
				string lang = "en"; string? accent = null; string? baseTheme = null; string theme = "dark";
				foreach (string line in BoundedText.Read(SettingsFilePath, 1L << 20).Split('\n'))
				{
					int eq = line.IndexOf('=');
					if (eq <= 0) { continue; }
					string k = line.Substring(0, eq).Trim();
					string val = line.Substring(eq + 1).Trim();
					if (k == "lang") { lang = val; }
					else if (k == "accent") { accent = val; }
					else if (k == "base") { baseTheme = val; }
					else if (k == "theme") { theme = val; }
				}
				return (lang, accent, baseTheme, theme);
			}
		}
		catch { }
		return ("en", null, null, "dark");
	}

	private void SaveSettings()
	{
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(SettingsFilePath)!);
			string accent = Resources["BlueBrush"] is SolidColorBrush a ? ColorToHex(a.Color) : "2563EB";
			// In Light mode the NavyBrush holds a light value; don't overwrite the user's saved DARK base with it.
			string baseTheme = IsLightTheme(currentThemeMode)
				? (LoadSettings().baseTheme ?? "0F172A")
				: (Resources["NavyBrush"] is SolidColorBrush n ? ColorToHex(n.Color) : "0F172A");
			WriteStateFileSafely(SettingsFilePath, string.Join(Environment.NewLine, new[]
			{
				"lang=" + currentLanguage,
				"accent=" + accent,
				"base=" + baseTheme,
				"theme=" + currentThemeMode,
			}) + Environment.NewLine, new System.Text.UTF8Encoding(false));
		}
		catch { }
	}

	// ---------- Live diagnostic progress ----------

	private DispatcherTimer? liveTestTimer;
	private string liveTestLabel = "";

	// Start an animated progress bar on the Speed tab so the user sees the HDD/USB test is working.
	// The real measurement is a black box, so we ease toward 95% and snap to 100% when it finishes.
	private void StartLiveTest(string label)
	{
		liveTestLabel = label;
		if (LiveTestBar == null) { return; }
		MutateBrushLocal(LiveTestBar, Resources["BlueBrush"] as SolidColorBrush);
		LiveTestBar.Value = 0;
		LiveTestPercentText.Text = label + " 0%";
		liveTestTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
		liveTestTimer.Tick -= LiveTestTick;
		liveTestTimer.Tick += LiveTestTick;
		liveTestTimer.Start();
	}

	private void LiveTestTick(object? sender, EventArgs e)
	{
		if (LiveTestBar == null) { return; }
		double v = LiveTestBar.Value;
		double next = v + (95.0 - v) * 0.06 + 0.4;
		if (next > 95.0) { next = 95.0; }
		LiveTestBar.Value = next;
		LiveTestPercentText.Text = $"{liveTestLabel} {next:F0}%";
	}

	private void StopLiveTest(bool success)
	{
		liveTestTimer?.Stop();
		if (LiveTestBar == null) { return; }
		LiveTestBar.Value = 100;
		LiveTestBar.Foreground = new SolidColorBrush(success ? Color.FromRgb(0x16, 0xA3, 0x4A) : Color.FromRgb(0xDC, 0x26, 0x26));
		LiveTestPercentText.Text = success ? L("LiveCompleted") : L("LiveStopped");
	}

	private static void MutateBrushLocal(ProgressBar bar, SolidColorBrush? brush)
	{
		if (brush != null) { bar.Foreground = new SolidColorBrush(brush.Color); }
	}
}
