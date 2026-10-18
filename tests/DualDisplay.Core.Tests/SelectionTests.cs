using System.Net;
using DualDisplay.Core.Receivers;
using Xunit;

namespace DualDisplay.Core.Tests;

public class SelectionTests
{
    private static Receiver Tv(string id) => new(id, id, ReceiverProtocol.Dlna, IPAddress.Loopback, 80);

    [Fact]
    public void AllowsAtMostTwoReceivers()
    {
        var selection = new ReceiverSelection();

        Assert.True(selection.TrySelect(Tv("a")));
        Assert.True(selection.TrySelect(Tv("b")));
        Assert.False(selection.TrySelect(Tv("c")));
        Assert.Equal(["a", "b"], selection.Selected.Select(r => r.Id));
    }

    [Fact]
    public void DeselectFreesASlot()
    {
        var selection = new ReceiverSelection();
        selection.TrySelect(Tv("a"));
        selection.TrySelect(Tv("b"));

        selection.Deselect(Tv("a"));

        Assert.True(selection.TrySelect(Tv("c")));
    }
}
