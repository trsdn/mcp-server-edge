using EdgeMcp.Core;

namespace EdgeMcp.Tests;

public sealed class PageVersionTests
{
    [Fact]
    public void VersionChangesWhenControlsChangeButNotWithStableInternalIds()
    {
        var first = Observation(("button", "Find order", 7), ("link", "Help", 8));
        var sameAfterReobserve = Observation(("button", "Find order", 101), ("link", "Help", 102));
        var changed = Observation(("button", "Find order", 7), ("link", "Help", 8), ("button", "Show shipping details", 9));

        Assert.Equal(EdgeService.Version(first), EdgeService.Version(sameAfterReobserve));
        Assert.NotEqual(EdgeService.Version(first), EdgeService.Version(changed));
    }

    private static RunLoop.Observation Observation(params (string Role, string Name, int Id)[] controls) =>
        new("Orders", controls.Select(c => new RunLoop.Control(new ControlSummary
        {
            Name = c.Name,
            LocalizedControlType = c.Role,
            IsEnabled = true,
            RuntimeId = [c.Id],
            Patterns = ["Invoke"]
        }, 0)).ToList(), []);
}
