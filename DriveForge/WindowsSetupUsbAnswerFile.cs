using System;
using System.Collections.Generic;
using System.Linq;
using System.Security;
using System.Text;

namespace DriveForge;

/// <summary>
/// The optional answer file ("autounattend.xml") for a Windows Setup USB. Windows Setup reads it from the root of the stick and
/// skips the questions it answers. Only Windows 10 and 11 get one: older Setup builds reject answer files that name settings
/// they do not know, and a rejected file stops the installation.
/// </summary>
internal static class SetupAnswerFile
{
	internal const string FileName = "autounattend.xml";

	/// <summary>Windows 10 and 11 only (both report NT 10.0).</summary>
	internal static bool AppliesTo(Version version) => version.Major == 10;

	/// <summary>The characters Windows refuses in a local account name (the same list the Portable flow's dialog checks).</summary>
	private static readonly char[] ForbiddenNameChars = { '\\', '/', '"', '[', ']', ':', ';', '|', '=', ',', '+', '*', '?', '<', '>', '@', '%' };   // Microsoft's list for LocalAccount\Name, plus the percent sign it forbids too

	private static readonly HashSet<string> BuiltInNames = new(StringComparer.OrdinalIgnoreCase)
	{
		"Administrator", "Guest", "DefaultAccount", "WDAGUtilityAccount", "SYSTEM", "Everyone", "Network", "Interactive", "Administrators", "Users", "Guests",
		"Power Users", "Backup Operators", "Replicator", "Remote Desktop Users", "Network Configuration Operators", "Performance Monitor Users",
		"Performance Log Users", "Distributed COM Users", "IIS_IUSRS", "Cryptographic Operators", "Event Log Readers", "Certificate Service DCOM Access",
		"Hyper-V Administrators", "Access Control Assistance Operators", "Remote Management Users", "Storage Replica Administrators", "System Managed Accounts Group",
		"Device Owners", "Print Operators", "Authenticated Users"
	};

	internal static bool IsValidAccountName(string name)
	{
		if (name.Length is 0 or > 20 || name.IndexOfAny(ForbiddenNameChars) >= 0 || name.Trim() != name || name.EndsWith('.')) return false;
		if (string.Equals(name, "NONE", StringComparison.OrdinalIgnoreCase)) return false;   // reserved by Windows for unattended local accounts
		if (BuiltInNames.Contains(name)) return false;   // a user or group that already exists in a fresh Windows cannot be created again
		if (name.Any(char.IsControl)) return false;   // a control character would make the XML (or the account) invalid
		try { System.Xml.XmlConvert.VerifyXmlChars(name); } catch (System.Xml.XmlException) { return false; }
		return true;
	}

	/// <summary>
	/// Builds the file, or null when no option is asked for. No password is ever written: a stick is passed around, and the answer file
	/// is plain text. The local account is created without one and Windows asks for a password the first time it is wanted.
	/// </summary>
	internal static string? Build(SetupCpu cpu, bool bypassRequirements, bool skipMicrosoftAccount, string accountName, bool skipPrivacyQuestions)
	{
		if (!bypassRequirements && !skipMicrosoftAccount && !skipPrivacyQuestions) return null;
		if (skipMicrosoftAccount && !IsValidAccountName(accountName)) throw new ArgumentException(null, nameof(accountName));   // never a half-done account bypass
		string arch = cpu == SetupCpu.X86 ? "x86" : "amd64";
		string component(string name) => $"<component name=\"{name}\" processorArchitecture=\"{arch}\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\" "
			+ "xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">";
		var sb = new StringBuilder();
		sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n");
		sb.Append("<!-- Written by DriveForge (Windows Setup USB). Delete this file from the stick to get the stock questions back. -->\r\n");
		sb.Append("<unattend xmlns=\"urn:schemas-microsoft-com:unattend\">\r\n");
		if (bypassRequirements)
		{
			sb.Append("\t<settings pass=\"windowsPE\">\r\n\t\t").Append(component("Microsoft-Windows-Setup")).Append("\r\n");
			// The Windows 10 generation of Setup refuses a windowsPE Microsoft-Windows-Setup section without a ProductKey element ("cannot read
			// the <ProductKey> setting"), so it gets an EMPTY one: no key is chosen for anyone, and the licence is still shown to be accepted.
			sb.Append("\t\t\t<UserData>\r\n\t\t\t\t<ProductKey>\r\n\t\t\t\t\t<Key></Key>\r\n\t\t\t\t</ProductKey>\r\n\t\t\t</UserData>\r\n");
			sb.Append("\t\t\t<RunSynchronous>\r\n");
			int order = 1;
			foreach (string value in new[] { "BypassTPMCheck", "BypassSecureBootCheck", "BypassRAMCheck", "BypassCPUCheck", "BypassStorageCheck" })
			{
				sb.Append("\t\t\t\t<RunSynchronousCommand wcm:action=\"add\">\r\n");
				sb.Append("\t\t\t\t\t<Order>").Append(order++).Append("</Order>\r\n");
				sb.Append("\t\t\t\t\t<Path>reg.exe add HKLM\\SYSTEM\\Setup\\LabConfig /v ").Append(value).Append(" /t REG_DWORD /d 1 /f</Path>\r\n");
				sb.Append("\t\t\t\t</RunSynchronousCommand>\r\n");
			}
			sb.Append("\t\t\t</RunSynchronous>\r\n\t\t</component>\r\n\t</settings>\r\n");
		}
		if (skipPrivacyQuestions)
		{
			// ProtectYourPC alone does not hide the privacy screen (seen on Windows 10 22H2). This is the policy that does, set in the
			// installed system before OOBE starts; it stays there, which the option's tooltip says.
			sb.Append("\t<settings pass=\"specialize\">\r\n\t\t").Append(component("Microsoft-Windows-Deployment")).Append("\r\n\t\t\t<RunSynchronous>\r\n");
			sb.Append("\t\t\t\t<RunSynchronousCommand wcm:action=\"add\">\r\n\t\t\t\t\t<Order>1</Order>\r\n");
			sb.Append("\t\t\t\t\t<Path>reg.exe add HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\OOBE /v DisablePrivacyExperience /t REG_DWORD /d 1 /f</Path>\r\n");
			sb.Append("\t\t\t\t</RunSynchronousCommand>\r\n\t\t\t</RunSynchronous>\r\n\t\t</component>\r\n\t</settings>\r\n");
		}
		if (skipMicrosoftAccount || skipPrivacyQuestions)
		{
			sb.Append("\t<settings pass=\"oobeSystem\">\r\n\t\t").Append(component("Microsoft-Windows-Shell-Setup")).Append("\r\n");
			sb.Append("\t\t\t<OOBE>\r\n");
			if (skipMicrosoftAccount) sb.Append("\t\t\t\t<HideOnlineAccountScreens>true</HideOnlineAccountScreens>\r\n");
			if (skipPrivacyQuestions) sb.Append("\t\t\t\t<ProtectYourPC>3</ProtectYourPC>\r\n");
			sb.Append("\t\t\t</OOBE>\r\n");
			if (skipMicrosoftAccount)
			{
				string n = SecurityElement.Escape(accountName)!;
				sb.Append("\t\t\t<UserAccounts>\r\n\t\t\t\t<LocalAccounts>\r\n\t\t\t\t\t<LocalAccount wcm:action=\"add\">\r\n");
				sb.Append("\t\t\t\t\t\t<Name>").Append(n).Append("</Name>\r\n");
				sb.Append("\t\t\t\t\t\t<DisplayName>").Append(n).Append("</DisplayName>\r\n");
				sb.Append("\t\t\t\t\t\t<Group>Administrators</Group>\r\n");
				sb.Append("\t\t\t\t\t</LocalAccount>\r\n\t\t\t\t</LocalAccounts>\r\n\t\t\t</UserAccounts>\r\n");
			}
			sb.Append("\t\t</component>\r\n\t</settings>\r\n");
		}
		sb.Append("</unattend>\r\n");
		return sb.ToString();
	}

	/// <summary>The requirement checks are Windows 11's own. A Windows 10 ISO gets no setup-phase section at all, which also keeps it on Setup's stock path.</summary>
	internal static bool BypassApplies(Version v) => v.Major == 10 && v.Build >= 22000;

	/// <summary>The names of the chosen options, for the confirmation text.</summary>
	internal static List<string> Describe(bool bypassRequirements, bool skipMicrosoftAccount, bool skipPrivacyQuestions, Func<string, string> text)
	{
		var list = new List<string>();
		if (bypassRequirements) list.Add(text("CoOptBypassReq"));
		if (skipMicrosoftAccount) list.Add(text("CoOptLocalAcct"));
		if (skipPrivacyQuestions) list.Add(text("CoOptSkipPrivacy"));
		return list;
	}
}
