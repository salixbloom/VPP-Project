namespace ServiceDefaults;

/// <summary>
/// Assembly handle for Architecture.Tests (PLAN.md 0.1). Carries no behaviour.
/// Architecture.Tests resolves this assembly via typeof(AssemblyMarker), so removing this
/// type breaks that project's compilation (CS0400) rather than silently weakening the rules.
/// </summary>
public static class AssemblyMarker
{
}
