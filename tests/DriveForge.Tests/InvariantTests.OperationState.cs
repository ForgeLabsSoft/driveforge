using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace DriveForge.Tests;

/// <summary>The OperationState rules of the invariant suite; same class as InvariantTests, split by subject only.</summary>
public partial class InvariantTests
{
	/// <summary>
	/// RULE 1 — every raise of a paired flag is matched by a lowering in a finally of the same method.
	///
	/// This is the single highest-value structural rule for this app: leaked flags caused a stuck progress bar, a
	/// permanently held keep-awake request, and a toolbar frozen mid-session.
	/// </summary>
	[Fact]
	public void EveryPairedFlagRaiseIsClearedInAFinally()
	{
		var violations = new List<string>();

		foreach (var (file, method, name) in SourceModel.Methods())
		{
			if (method.Body == null && method.ExpressionBody == null) continue;

			foreach (string flag in PairedFlags)
			{
				if (PairedFlagExemptions.Contains((name, flag))) continue;

				AssignmentExpressionSyntax[] assignments = SourceModel.AssignmentsTo(method, flag).ToArray();
				// A raise is any assignment that is not a literal `false` — this deliberately catches
				// `_progressFixedTotal = sizeKnown;`, which a `= true` pattern would miss entirely.
				AssignmentExpressionSyntax[] raises = assignments
					.Where(a => !SourceModel.AssignsFalse(a) && !SourceModel.IsInsideFinally(a, method))
					.ToArray();
				if (raises.Length == 0) continue;

				bool clearedInFinally = assignments.Any(a =>
					SourceModel.AssignsFalse(a) && SourceModel.IsInsideFinally(a, method));

				if (!clearedInFinally)
					violations.Add($"{SourceModel.Where(file, raises[0])}  {name}: raises {flag} but never clears it in a finally");
			}
		}

		Assert.True(violations.Count == 0,
			"Paired flag raised without a guaranteed release:\n  " + string.Join("\n  ", violations));
	}

	/// <summary>
	/// RULE 2 — a handler that CHECKS a reentrancy guard must also ARM it.
	///
	/// Reading `_toolOpStarting` without ever setting it makes the guard inert: the whole pre-write window (file
	/// pickers, action menus, the confirm dialog — all of which pump the message loop) runs with nothing stopping a
	/// second destructive operation from starting on the same disk.
	/// </summary>
	[Fact]
	public void EveryHandlerThatChecksTheReentrancyGuardAlsoArmsIt()
	{
		const string Guard = "_toolOpStarting";
		var violations = new List<string>();

		foreach (var (file, method, name) in SourceModel.Methods())
		{
			bool reads = method.DescendantNodes().OfType<IdentifierNameSyntax>()
				.Any(id => id.Identifier.Text == Guard && id.Parent is not AssignmentExpressionSyntax);
			if (!reads) continue;

			bool arms = SourceModel.AssignmentsTo(method, Guard).Any(SourceModel.AssignsTrue);
			if (!arms)
				violations.Add($"{SourceModel.Where(file, method)}  {name}: checks {Guard} but never sets it — the guard is inert");
		}

		Assert.True(violations.Count == 0,
			"Reentrancy guard read but never armed:\n  " + string.Join("\n  ", violations));
	}

	/// <summary>
	/// RULE 6 — clearing the speed WINDOW must also clear the speed DERIVED from it.
	///
	/// <c>_speedWindow</c> holds the samples; <c>progressSpeedMb</c> holds the value computed from them, and nothing
	/// decays it. Clearing only the window leaves the previous operation's throughput in the field, and
	/// UpdateProgressStats divides by it — so the new operation's first "Remaining" is computed from the speed of the
	/// last one.
	///
	/// This rule was first written, seen to report 17 violations, and withdrawn on the assumption that the callers
	/// reset the state one frame up. That was true for two of them and wrong for the rest: seven were Click handlers
	/// wired straight from XAML with no wrapper at all. Checking two cases and generalising from them is how the bug
	/// survived. All 17 now reset it, so the invariant holds everywhere and the rule can be stated plainly.
	/// </summary>
	[Fact]
	public void ClearingTheSpeedWindowAlsoResetsTheSpeed()
	{
		var violations = new List<string>();

		foreach (var (file, root) in SourceModel.Parsed)
			foreach (InvocationExpressionSyntax call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
			{
				if (call.Expression is not MemberAccessExpressionSyntax ma
					|| ma.Name.Identifier.Text != "Clear"
					|| ma.Expression is not IdentifierNameSyntax w || w.Identifier.Text != "_speedWindow") continue;

				// Quantified per CLEAR SITE, not per method. Checking "does this method assign progressSpeedMb
				// anywhere" passes a method that resets once and then clears the window a SECOND time for a later
				// phase — which is exactly what the clone does when it re-points the bar at the verify pass, and
				// that second site went unnoticed until a reviewer read it.
				StatementSyntax? statement = call.FirstAncestorOrSelf<StatementSyntax>();
				if (statement?.Parent is not BlockSyntax block) continue;

				var statements = block.Statements;
				int at = statements.IndexOf(statement);
				const int Window = 3;   // the reset is conventionally on the same line or immediately around it
				bool resetNearby = Enumerable
					.Range(Math.Max(0, at - Window), Math.Min(statements.Count, at + Window + 1) - Math.Max(0, at - Window))
					.Any(k => SourceModel.AssignmentsTo(statements[k], "progressSpeedMb").Any());

				if (!resetNearby)
					violations.Add($"{SourceModel.Where(file, call)}  clears _speedWindow with no progressSpeedMb reset " +
						"beside it — this phase's first ETA is computed from the previous phase's throughput");
			}

		Assert.True(violations.Count == 0,
			"Speed window cleared without resetting the derived speed:\n  " + string.Join("\n  ", violations));
	}

	/// <summary>
	/// RULE 6b — a flow entered DIRECTLY, with no wrapper above it, must also zero the progress bar itself.
	///
	/// The bar only ever advances, so a flow that does not zero it inherits the previous operation's position — and
	/// an operation that ended at 100% leaves a full bar for the whole next run, with the ETA suppressed on top
	/// (percent >= 99.95 disables it). Unlike the speed rule this one genuinely cannot be stated for every method:
	/// most progress flows are inner methods whose caller zeroes the bar one frame up. So this lists the flows
	/// invoked straight from a dialog branch, with nothing above them. Add an entry when a new one appears.
	/// </summary>
	[Fact]
	public void DirectlyEnteredProgressFlowsZeroTheBar()
	{
		// RunImageWriteQueueAsync is entered straight from two front ends and owns the bar for a whole run of
		// drives; inheriting the previous operation's position would leave a batch of twenty starting at 100%.
		string[] directlyEntered = { "ResumeDeepScanAsync", "RunImageWriteQueueAsync" };
		var violations = new List<string>();

		foreach (string target in directlyEntered)
		{
			var found = SourceModel.Methods().Where(m => m.Name == target).ToList();
			Assert.True(found.Count == 1, $"Expected exactly one {target}; found {found.Count}");
			var (file, method, name) = found[0];

			bool zeroesBar = method.DescendantNodes().OfType<AssignmentExpressionSyntax>()
				.Any(a => a.Left is MemberAccessExpressionSyntax ma
					&& ma.Name.Identifier.Text == "Value"
					&& ma.Expression is IdentifierNameSyntax bar && bar.Identifier.Text == "ProgressBar"
					&& a.Right is LiteralExpressionSyntax v && v.Token.ValueText is "0" or "0.0");
			if (!zeroesBar)
				violations.Add($"{SourceModel.Where(file, method)}  {name}: never zeroes ProgressBar.Value — the bar only " +
					"advances, so a resume after a completed operation sits at 100% for the whole scan");
		}

		Assert.True(violations.Count == 0,
			"Directly-entered progress flow that inherits the previous operation's bar:\n  " + string.Join("\n  ", violations));
	}

	/// <summary>
	/// RULE - a chooser does not offer an option the run will silently replace.
	///
	/// The export's size chooser offered Auto / 128 / 256 / 512 / 1024 GB, and the core then computed
	/// Math.Max(the choice, EstimateExportVhdxMaximumMb()) - so on any machine with more than ~88 GB of
	/// data, "128 GB" was a button that did nothing it said. Measured on the machine this was found on:
	/// 442.6 GB of data, "128 GB" chosen, and Get-Disk reported the created virtual disk at 483.5 GB.
	/// The only record of the substitution was a log line - on the diagnostics page, inside a collapsed
	/// expander, which is not where someone is looking while they pick a size.
	///
	/// So the list is built from the same estimate the core enforces, and the impossible entries are not
	/// offered. Checked by POSITION: the estimate must be read before the chooser is shown, and no fixed
	/// size may be passed to it as a literal - a literal cannot have been filtered.
	/// </summary>
	[Fact]
	public void AChooserDoesNotOfferWhatTheRunWillReplace()
	{
		var core = SourceModel.Methods().Where(m => m.Name == "ExportBootableVhdxCoreAsync").ToArray();
		Assert.True(core.Length == 1, $"expected one ExportBootableVhdxCoreAsync, found {core.Length}");
		Assert.True(Regex.IsMatch(core[0].Method.ToString(),
			@"Math\.Max\(\s*maxMbOverride\s*,\s*EstimateExportVhdxMaximumMb\(\)\s*\)"),
			"The core no longer raises the chosen size to its own estimate. That raise is the reason this "
			+ "rule exists; if it is gone, re-read the rule rather than leaving it passing over a scope that "
			+ "has moved.");

		var click = SourceModel.Methods().Where(m => m.Name == "ExportVhdx_Click").ToArray();
		Assert.True(click.Length == 1, $"expected one ExportVhdx_Click, found {click.Length}");
		var chooser = click[0].Method.DescendantNodes().OfType<InvocationExpressionSyntax>()
			.Where(i => i.Expression.ToString().EndsWith("ShowChooserDialog", StringComparison.Ordinal)).ToArray();
		Assert.True(chooser.Length == 1,
			$"ExportVhdx_Click should show exactly one chooser; found {chooser.Length}.");

		// The estimate has to be read BEFORE the list is shown, or the list cannot have been filtered by it.
		var estimates = click[0].Method.DescendantNodes().OfType<InvocationExpressionSyntax>()
			.Where(i => i.Expression.ToString().EndsWith("EstimateExportVhdxMaximumMb", StringComparison.Ordinal))
			.Where(i => i.SpanStart < chooser[0].SpanStart).ToArray();
		Assert.True(estimates.Length >= 1,
			"ExportVhdx_Click shows the size chooser without reading EstimateExportVhdxMaximumMb first, so "
			+ "it is offering sizes the core will raise. Build the list from the estimate.");

		// ...and no fixed size is handed to the chooser as a literal: a literal was never filtered.
		var literals = chooser[0].ArgumentList.DescendantNodes().OfType<LiteralExpressionSyntax>()
			.Where(l => Regex.IsMatch(l.Token.ValueText ?? "", @"^\s*\d+\s*(GB|MB|TB)\s*$", RegexOptions.IgnoreCase))
			.Select(l => l.Token.ValueText).ToArray();
		Assert.True(literals.Length == 0,
			"These sizes are offered as literals, so nothing can have checked whether the run would honour "
			+ "them:\n  " + string.Join("\n  ", literals));
	}

}
