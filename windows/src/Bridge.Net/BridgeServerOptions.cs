namespace Bridge.Net;

public sealed class BridgeServerOptions
{
    public const int DefaultPort = 47820;

    /// <summary>TCP port for HTTPS and WebSocket. 0 picks a free port (tests).</summary>
    public int Port { get; set; } = DefaultPort;

    /// <summary>Where identity.json and devices.json live.</summary>
    public required string DataDirectory { get; set; }

    /// <summary>Where received files are saved.</summary>
    public required string SaveDirectory { get; set; }

    /// <summary>Accept file offers from paired devices without asking. Off by default.</summary>
    public bool AutoAcceptFiles { get; set; }

    /// <summary>Advertise the service on the LAN with mDNS.</summary>
    public bool EnableMdns { get; set; } = true;

    /// <summary>Listen on loopback only (tests and local development).</summary>
    public bool LoopbackOnly { get; set; }

    public string AppVersion { get; set; } = typeof(BridgeServerOptions).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
