using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// Tests that build a real MainWindow share one collection, so they run one after another. WPF loads the window's
/// markup into process-wide resources, and two threads doing that at once now and then fail with "the key
/// 'Resources' was not present" - a rare failure that has nothing to do with what the test checks.
/// </summary>
[CollectionDefinition("Wpf window", DisableParallelization = true)]
public sealed class WpfWindowCollection { }
