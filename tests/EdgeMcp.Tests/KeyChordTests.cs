using System.Text.Json;
using EdgeMcp.Core.Browser;

namespace EdgeMcp.Tests;

public sealed class KeyChordTests
{
    [Fact]
    public void EditingShortcutsCarryTheEditorCommand()
    {
        var chord = Assert.Single(KeyChords.Parse("Control+A"));
        var down = chord.Events(isDown: true).Select(e => JsonSerializer.SerializeToElement(e)).ToList();

        Assert.Equal("Control", down[0].GetProperty("key").GetString());
        Assert.Equal("selectAll", down[^1].GetProperty("commands")[0].GetString());
        Assert.Equal(2, down[^1].GetProperty("modifiers").GetInt32());
    }

    [Fact]
    public void SequencesAndNamedKeysParse()
    {
        var chords = KeyChords.Parse("Shift+Tab Enter a");

        Assert.Equal(["Tab", "Enter", "a"], chords.Select(c => c.Key));
        Assert.Equal(8, chords[0].Modifiers);
        Assert.Equal("\r", chords[1].Text);
        var up = chords[0].Events(isDown: false).Select(e => JsonSerializer.SerializeToElement(e)).ToList();
        Assert.Equal(0, up[^1].GetProperty("modifiers").GetInt32());
    }

    [Theory]
    [InlineData("Hyper+A")]
    [InlineData("Enterr")]
    [InlineData(" ")]
    public void UnknownKeysAreRejected(string keys) =>
        Assert.ThrowsAny<ArgumentException>(() => KeyChords.Parse(keys));
}
