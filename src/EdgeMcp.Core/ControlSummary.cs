namespace EdgeMcp.Core;

/// <summary>One actionable page control as the decision loop sees it. Values are never included.</summary>
internal sealed class ControlSummary
{
    public string Name { get; init; } = string.Empty;

    public int ControlType { get; init; }

    public string LocalizedControlType { get; init; } = string.Empty;

    public string AutomationId { get; init; } = string.Empty;

    public string? LabeledBy { get; init; }

    public bool IsEnabled { get; init; }

    public bool IsOffscreen { get; init; }

    public bool IsPassword { get; init; }

    public int[] RuntimeId { get; init; } = [];

    public string[] Patterns { get; init; } = [];
}
