namespace Msmt.Gateway.Configuration;

/// <summary>ACP-128 message precedence, lowest to highest.</summary>
public enum Precedence
{
    Routine,
    Priority,
    Immediate,
    Flash,
    FlashOverride,
}

/// <summary>How a precedence maps onto MSMT send options.</summary>
public sealed class PrecedenceMapping
{
    /// <summary>MSMT queue priority among payloads to the same destination (higher goes first).</summary>
    public int Priority { get; set; }

    /// <summary>DSCP marking (0-63) applied to the packets of the send.</summary>
    public int Dscp { get; set; }
}
