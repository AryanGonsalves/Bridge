using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Bridge.Net;

/// <summary>
/// A small mDNS / DNS-SD responder (RFC 6762, RFC 6763) that advertises <c>_bridge._tcp.local</c>.
/// It answers PTR, SRV, TXT and A queries for this service only. If port 5353 cannot be opened,
/// it logs a warning and the phone falls back to the address in the QR code.
/// </summary>
public sealed class MdnsAdvertiser : IDisposable
{
    public const string ServiceType = "_bridge._tcp.local";
    private const string ServicesMeta = "_services._dns-sd._udp.local";
    private static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.251"), 5353);

    private const ushort TypeA = 1, TypePtr = 12, TypeTxt = 16, TypeSrv = 33, TypeAny = 255;
    private const ushort ClassIn = 1, CacheFlush = 0x8000;

    private readonly string _instance;
    private readonly string _host;
    private readonly string _deviceId;
    private readonly int _port;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stop = new();
    private UdpClient? _udp;

    public MdnsAdvertiser(string name, string deviceId, int port, ILogger log)
    {
        _instance = $"{InstanceLabel(name)}.{ServiceType}";
        _host = $"bridge-{deviceId[..Math.Min(8, deviceId.Length)]}.local";
        _deviceId = deviceId;
        _port = port;
        _log = log;
    }

    public void Start()
    {
        try
        {
            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
            foreach (var (_, address) in NetworkInfo.LanInterfaces())
            {
                try
                {
                    udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group.Address, address));
                }
                catch (SocketException)
                {
                    // Interface does not support multicast; skip it.
                }
            }
            udp.MulticastLoopback = true;
            _udp = udp;
        }
        catch (SocketException ex)
        {
            _log.LogWarning("mDNS disabled, could not open UDP 5353: {Message}", ex.Message);
            return;
        }

        _ = Task.Run(ReceiveLoopAsync);
        _ = Task.Run(AnnounceAsync);
        _log.LogInformation("mDNS advertising {Instance} on {Host}", _instance, _host);
    }

    private async Task AnnounceAsync()
    {
        for (int i = 0; i < 2 && !_stop.IsCancellationRequested; i++)
        {
            await SendAsync(BuildResponse(0, ttlScale: 1), Group).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token).ContinueWith(_ => { }).ConfigureAwait(false);
        }
    }

    private async Task ReceiveLoopAsync()
    {
        while (!_stop.IsCancellationRequested && _udp is not null)
        {
            UdpReceiveResult packet;
            try
            {
                packet = await _udp.ReceiveAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            try
            {
                if (!IsQueryForUs(packet.Buffer, out var id)) continue;
                var response = BuildResponse(packet.RemoteEndPoint.Port == 5353 ? (ushort)0 : id, ttlScale: 1);
                await SendAsync(response, Group).ConfigureAwait(false);
                if (packet.RemoteEndPoint.Port != 5353) // legacy unicast resolver
                    await SendAsync(response, packet.RemoteEndPoint).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException or FormatException)
            {
                // Malformed packet from someone else on the network.
            }
        }
    }

    private async Task SendAsync(byte[] payload, IPEndPoint target)
    {
        try
        {
            if (_udp is not null) await _udp.SendAsync(payload, target, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Best effort.
        }
    }

    internal bool IsQueryForUs(byte[] packet, out ushort id)
    {
        id = BinaryPrimitives.ReadUInt16BigEndian(packet);
        var flags = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2));
        if ((flags & 0x8000) != 0) return false; // a response, not a query
        int questions = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4));
        int offset = 12;
        for (int q = 0; q < questions; q++)
        {
            var name = ReadName(packet, ref offset);
            var type = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset));
            offset += 4; // type + class
            bool any = type == TypeAny;
            if (Eq(name, ServiceType) && (type == TypePtr || any)) return true;
            if (Eq(name, ServicesMeta) && (type == TypePtr || any)) return true;
            if (Eq(name, _instance) && (type is TypeSrv or TypeTxt || any)) return true;
            if (Eq(name, _host) && (type == TypeA || any)) return true;
        }
        return false;
    }

    internal byte[] BuildResponse(ushort id, int ttlScale)
    {
        var records = new List<byte[]>
        {
            Record(ServicesMeta, TypePtr, ClassIn, 4500u * (uint)ttlScale, EncodeName(ServiceType)),
            Record(ServiceType, TypePtr, ClassIn, 4500u * (uint)ttlScale, EncodeName(_instance)),
            Record(_instance, TypeSrv, ClassIn | CacheFlush, 120u * (uint)ttlScale, SrvData()),
            Record(_instance, TypeTxt, ClassIn | CacheFlush, 4500u * (uint)ttlScale, TxtData()),
        };
        foreach (var address in NetworkInfo.LanAddresses())
            records.Add(Record(_host, TypeA, ClassIn | CacheFlush, 120u * (uint)ttlScale, IPAddress.Parse(address).GetAddressBytes()));

        using var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header, id);
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], 0x8400); // response, authoritative
        BinaryPrimitives.WriteUInt16BigEndian(header[6..], (ushort)records.Count);
        ms.Write(header);
        foreach (var record in records) ms.Write(record);
        return ms.ToArray();
    }

    private byte[] SrvData()
    {
        var target = EncodeName(_host);
        var data = new byte[6 + target.Length];
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(4), (ushort)_port); // priority 0, weight 0
        target.CopyTo(data, 6);
        return data;
    }

    private byte[] TxtData()
    {
        using var ms = new MemoryStream();
        foreach (var entry in new[] { "v=1", $"id={_deviceId}" })
        {
            var bytes = Encoding.UTF8.GetBytes(entry);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        return ms.ToArray();
    }

    private static byte[] Record(string name, ushort type, ushort cls, uint ttl, byte[] data)
    {
        var encodedName = EncodeName(name);
        var record = new byte[encodedName.Length + 10 + data.Length];
        encodedName.CopyTo(record, 0);
        var span = record.AsSpan(encodedName.Length);
        BinaryPrimitives.WriteUInt16BigEndian(span, type);
        BinaryPrimitives.WriteUInt16BigEndian(span[2..], cls);
        BinaryPrimitives.WriteUInt32BigEndian(span[4..], ttl);
        BinaryPrimitives.WriteUInt16BigEndian(span[8..], (ushort)data.Length);
        data.CopyTo(record, encodedName.Length + 10);
        return record;
    }

    internal static byte[] EncodeName(string name)
    {
        using var ms = new MemoryStream();
        foreach (var label in SplitLabels(name))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0);
        return ms.ToArray();
    }

    /// <summary>Splits on dots, except the instance label which may itself contain none (we strip dots from it).</summary>
    private static IEnumerable<string> SplitLabels(string name) => name.TrimEnd('.').Split('.');

    internal static string ReadName(byte[] packet, ref int offset)
    {
        var labels = new List<string>();
        int position = offset;
        bool jumped = false;
        for (int guard = 0; guard < 128; guard++)
        {
            int length = packet[position];
            if (length == 0)
            {
                if (!jumped) offset = position + 1;
                return string.Join('.', labels);
            }
            if ((length & 0xC0) == 0xC0)
            {
                int pointer = ((length & 0x3F) << 8) | packet[position + 1];
                if (!jumped) offset = position + 2;
                jumped = true;
                position = pointer;
                continue;
            }
            labels.Add(Encoding.UTF8.GetString(packet, position + 1, length));
            position += length + 1;
        }
        throw new FormatException("DNS name too long or looping.");
    }

    private static bool Eq(string a, string b) => string.Equals(a.TrimEnd('.'), b, StringComparison.OrdinalIgnoreCase);

    /// <summary>DNS-SD instance label: the device name without dots, at most 63 UTF-8 bytes.</summary>
    internal static string InstanceLabel(string name)
    {
        var cleaned = new string(name.Where(c => c != '.' && !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0) cleaned = "Bridge PC";
        while (Encoding.UTF8.GetByteCount(cleaned) > 63) cleaned = cleaned[..^1];
        return cleaned;
    }

    public void Dispose()
    {
        if (_udp is not null)
        {
            try
            {
                // Goodbye packet: TTL 0 tells browsers to drop us right away.
                var goodbye = BuildResponse(0, ttlScale: 0);
                _udp.Send(goodbye, goodbye.Length, Group);
            }
            catch (SocketException)
            {
            }
        }
        _stop.Cancel();
        _udp?.Dispose();
        _stop.Dispose();
    }
}
