using System.Net;

namespace DualDisplay.Core.Receivers;

/// <summary>Wire protocol a receiver speaks.</summary>
public enum ReceiverProtocol
{
    Dlna,
    GoogleCast,
    AirPlay,
    Miracast,

    /// <summary>A web browser (on a Mac, TV, phone...) that opened the Dual Display viewer page.</summary>
    Browser,
}

/// <summary>A TV or streaming device found on the local network.</summary>
/// <param name="Id">Stable identifier (UPnP UDN, Cast id, or AirPlay device id).</param>
public sealed record Receiver(
    string Id,
    string Name,
    ReceiverProtocol Protocol,
    IPAddress Address,
    int Port,
    string? DescriptionUrl = null,
    string? Model = null)
{
    public override string ToString() => $"{Name} ({Protocol}, {Address})";
}
