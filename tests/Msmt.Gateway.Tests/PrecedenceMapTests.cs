using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Tests;

public class PrecedenceMapTests
{
    [Theory]
    [InlineData(Precedence.FlashOverride, 4, 46)]
    [InlineData(Precedence.Flash, 3, 46)]
    [InlineData(Precedence.Immediate, 2, 34)]
    [InlineData(Precedence.Priority, 1, 26)]
    [InlineData(Precedence.Routine, 0, 0)]
    public void SendOptionsFor_UsesDefaultTable(Precedence precedence, int priority, int dscp)
    {
        var options = new GatewayOptions();

        var send = options.SendOptionsFor(precedence);

        Assert.Equal(priority, send.Priority);
        Assert.Equal(dscp, send.Dscp);
    }
}
