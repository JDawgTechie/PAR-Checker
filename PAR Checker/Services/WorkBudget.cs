namespace ParChecker;

internal static class WorkBudget
{
    internal const int MaximumPercent = 80;
    internal const int MinimumPercent = 5;
    internal static int LogicalProcessors { get; } = Environment.ProcessorCount;

    internal static int Percent(int percent) => Math.Clamp(percent, MinimumPercent, MaximumPercent);

    internal static int Workers(int percent) => Math.Max(1, LogicalProcessors * Percent(percent) / 100);

}
