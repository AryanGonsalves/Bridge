using System.Text.Json;
using Bridge.Core.Devices;
using Bridge.Core.Identity;
using Bridge.Core.Pairing;
using Bridge.Core.Protocol;
using Bridge.Net;
using Microsoft.Extensions.Logging;

// Bridge developer host: runs the server in a console so the protocol can be tested
// (with tools/fakephone or a real iPhone) before the Windows tray app exists.

var options = HostOptions.Parse(args);
if (options is null)
{
    HostOptions.PrintUsage();
    return 1;
}

Directory.CreateDirectory(options.DataDirectory);
Directory.CreateDirectory(options.SaveDirectory);

using var identity = new IdentityStore(options.DataDirectory).LoadOrCreate(Environment.MachineName);
var devices = new PairedDeviceStore(options.DataDirectory);

await using var server = new BridgeServer(new BridgeServerOptions
{
    Port = options.Port,
    DataDirectory = options.DataDirectory,
    SaveDirectory = options.SaveDirectory,
    AutoAcceptFiles = options.AutoAcceptFiles,
    EnableMdns = options.EnableMdns,
    LoopbackOnly = options.LoopbackOnly,
}, identity, devices);

var console = new ConsoleIo();

server.ConfirmPairing = async approval =>
{
    console.Line($"Pairing request from \"{approval.Name}\" ({approval.Platform}). Code on both screens: {approval.ConfirmationCode}");
    if (options.AutoConfirm)
    {
        console.Line("Auto-confirmed (--auto-confirm).");
        return true;
    }
    return await console.AskYesNoAsync("Does the code match? [y/N] ");
};

server.AcceptFileOffer = async (device, offer) =>
{
    var total = offer.Files.Sum(f => f.Size);
    console.Line($"{device.Name} wants to send {offer.Files.Count} file(s), {Format.Bytes(total)}: " +
                 string.Join(", ", offer.Files.Select(f => f.Name)));
    if (options.AutoAcceptFiles) return true;
    return await console.AskYesNoAsync("Accept? [y/N] ");
};

server.Paired += d => console.Line($"Paired with {d.Name}.");
server.DeviceConnected += c => console.Line($"{c.Device.Name} connected ({c.Hello?.Platform}, app {c.Hello?.AppVersion}).");
server.DeviceDisconnected += d => console.Line($"{d.Name} disconnected.");
server.UrlReceived += (d, url) => console.Line($"{d.Name} sent a link: {url.Url}");
server.FileReceived += f => console.Line($"Saved {f.File.Name} from {f.Device.Name} to {f.SavedPath}");
server.OutboundTransferFinished += (d, done) =>
    console.Line($"{d.Name} finished offer {done.OfferId}: " +
                 string.Join(", ", done.Results.Select(r => r.Ok ? $"{r.Name} ok" : $"{r.Name} failed ({r.Error})")));
server.ClipboardReceived += clip =>
{
    if (clip.ImageBytes is { } image)
    {
        var ext = clip.Clip.Mime switch { "image/jpeg" => ".jpg", "image/gif" => ".gif", "image/heic" => ".heic", _ => ".png" };
        var path = server.Transfers.UniqueSavePath($"clipboard-{DateTime.Now:yyyyMMdd-HHmmss}{ext}");
        File.WriteAllBytes(path, image);
        console.Line($"{clip.Device.Name} copied an image ({Format.Bytes(image.Length)}), saved to {path}");
    }
    else
    {
        console.Line($"{clip.Device.Name} copied {clip.Clip.Kind.ToString().ToLowerInvariant()}: {clip.Clip.Text}");
    }
};

await server.StartAsync(logging =>
{
    logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });
    logging.SetMinimumLevel(options.Verbose ? LogLevel.Debug : LogLevel.Information);
    logging.AddFilter("Microsoft", options.Verbose ? LogLevel.Information : LogLevel.Warning);
});

console.Line($"Bridge host {typeof(Program).Assembly.GetName().Version?.ToString(3)} on port {server.Port}");
console.Line($"Device:      {identity.Name} ({identity.DeviceId})");
console.Line($"Fingerprint: {Fingerprints.Pretty(identity.Fingerprint)}");
console.Line($"Data:        {options.DataDirectory}");
console.Line($"Saves to:    {options.SaveDirectory}");

if (options.PairOnStart) ShowPairing();

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) => shutdown.Cancel();

if (options.Headless)
{
    console.Line("Running headless. Press Ctrl+C to stop.");
    await Task.Delay(Timeout.Infinite, shutdown.Token).ContinueWith(_ => { });
    return 0;
}

console.Line("Type 'help' for commands.");
while (!shutdown.IsCancellationRequested)
{
    var line = await console.ReadCommandAsync(shutdown.Token);
    if (line is null) break;
    if (line.Length == 0) continue;

    var (command, rest) = SplitCommand(line);
    try
    {
        switch (command)
        {
            case "help":
                console.Line("pair | devices | clip <text> | image <path> | url <url> | send <path> [deviceId] | unpair <deviceId> | quit");
                break;
            case "pair":
                ShowPairing();
                break;
            case "devices":
                var connected = server.Connections.Select(c => c.DeviceId).ToHashSet();
                if (devices.All.Count == 0) console.Line("No paired devices.");
                foreach (var d in devices.All)
                    console.Line($"  {d.DeviceId}  {d.Name} ({d.Platform})  {(connected.Contains(d.DeviceId) ? "connected" : "offline")}" +
                                 $"  pending: {server.PendingFor(d.DeviceId)}");
                break;
            case "clip":
                await server.SendClipTextAsync(rest);
                console.Line("Sent to clipboard of paired devices.");
                break;
            case "image":
                var bytes = await File.ReadAllBytesAsync(rest);
                await server.SendClipImageAsync(bytes, MimeTypes.For(rest));
                console.Line($"Sent image ({Format.Bytes(bytes.Length)}).");
                break;
            case "url":
                var reached = await server.SendUrlAsync(rest);
                console.Line(reached == 0 ? "No device connected." : $"Sent to {reached} device(s).");
                break;
            case "send":
                var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                var path = parts.Length > 0 ? parts[0].Trim('"') : "";
                var target = parts.Length > 1 ? parts[1] : server.Connections.FirstOrDefault()?.DeviceId;
                if (target is null)
                {
                    console.Line("No device connected.");
                    break;
                }
                var offer = await server.SendFilesAsync(target, [path]);
                console.Line($"Offered {Path.GetFileName(path)} (offer {offer.OfferId}).");
                break;
            case "unpair":
                console.Line(await server.UnpairAsync(rest) ? "Unpaired." : "No such device.");
                break;
            case "quit" or "exit":
                shutdown.Cancel();
                break;
            default:
                console.Line($"Unknown command '{command}'. Type 'help'.");
                break;
        }
    }
    catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
    {
        console.Line($"Error: {ex.Message}");
    }
}

return 0;

void ShowPairing()
{
    var qr = server.BeginPairing();
    var json = JsonSerializer.Serialize(qr);
    var link = "bridge://pair?d=" + Base64Url.Encode(System.Text.Encoding.UTF8.GetBytes(json));
    var file = options.PairingFile ?? Path.Combine(options.DataDirectory, "pairing.json");
    File.WriteAllText(file, json);
    console.Line("Pairing open for 2 minutes. Scan this with the Bridge app:");
    console.Line(Bridge.Core.Qr.QrCode.EncodeText(json).ToTerminalString());
    console.Line("QR payload:");
    console.Line("  " + json);
    console.Line("  " + link);
    console.Line($"  (also written to {file})");
}

static (string Command, string Args) SplitCommand(string line)
{
    var space = line.IndexOf(' ');
    return space < 0 ? (line.ToLowerInvariant(), "") : (line[..space].ToLowerInvariant(), line[(space + 1)..].Trim());
}

internal sealed record HostOptions(
    string DataDirectory,
    string SaveDirectory,
    int Port,
    bool AutoAcceptFiles,
    bool AutoConfirm,
    bool EnableMdns,
    bool LoopbackOnly,
    bool PairOnStart,
    bool Headless,
    bool Verbose,
    string? PairingFile)
{
    public static HostOptions? Parse(string[] args)
    {
        var data = DefaultDataDirectory();
        var save = DefaultSaveDirectory();
        int port = BridgeServerOptions.DefaultPort;
        bool autoAccept = false, autoConfirm = false, mdns = true, loopback = false, pair = false, headless = false, verbose = false;
        string? pairingFile = null;

        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            try
            {
                switch (args[i])
                {
                    case "--data": data = Path.GetFullPath(Next()); break;
                    case "--save": save = Path.GetFullPath(Next()); break;
                    case "--port": port = int.Parse(Next()); break;
                    case "--pairing-file": pairingFile = Path.GetFullPath(Next()); break;
                    case "--auto-accept": autoAccept = true; break;
                    case "--auto-confirm": autoConfirm = true; break;
                    case "--no-mdns": mdns = false; break;
                    case "--loopback": loopback = true; break;
                    case "--pair": pair = true; break;
                    case "--headless": headless = true; break;
                    case "--verbose": verbose = true; break;
                    case "-h" or "--help": return null;
                    default: throw new ArgumentException($"Unknown option {args[i]}.");
                }
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                Console.Error.WriteLine(ex.Message);
                return null;
            }
        }
        return new HostOptions(data, save, port, autoAccept, autoConfirm, mdns, loopback, pair, headless, verbose, pairingFile);
    }

    public static void PrintUsage() => Console.WriteLine("""
        Usage: bridge-host [options]
          --data <dir>          Identity and paired devices (default: %LOCALAPPDATA%\Bridge or ~/.bridge-dev)
          --save <dir>          Where received files go (default: Downloads\Bridge)
          --port <n>            Listen port (default 47820, 0 = any free port)
          --pair                Open a pairing window at startup
          --pairing-file <path> Where to write the QR payload JSON (default: <data>/pairing.json)
          --auto-accept         Accept file offers without asking
          --auto-confirm        Approve pairing without asking (tests only)
          --loopback            Listen on 127.0.0.1 only
          --no-mdns             Do not advertise on the network
          --headless            No command prompt; run until Ctrl+C
          --verbose             Debug logging
        """);

    private static string DefaultDataDirectory() => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bridge")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bridge-dev");

    private static string DefaultSaveDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Bridge");
}

/// <summary>Console I/O where a pending yes/no question takes the next typed line.</summary>
internal sealed class ConsoleIo
{
    private readonly object _gate = new();
    private TaskCompletionSource<bool>? _question;

    public void Line(string text)
    {
        lock (_gate) Console.WriteLine(text);
    }

    public Task<bool> AskYesNoAsync(string prompt)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _question?.TrySetResult(false);
            _question = tcs;
            Console.Write(prompt);
        }
        // Pairing requests time out on the phone after a while; do not hang forever.
        _ = Task.Delay(TimeSpan.FromSeconds(60)).ContinueWith(_ => tcs.TrySetResult(false));
        return tcs.Task;
    }

    public async Task<string?> ReadCommandAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await Task.Run(Console.ReadLine, cancellationToken).WaitAsync(cancellationToken).ContinueWith(
                t => t.IsCompletedSuccessfully ? t.Result : null);
            if (line is null) return null;

            TaskCompletionSource<bool>? question;
            lock (_gate)
            {
                question = _question;
                _question = null;
            }
            if (question is not null)
            {
                question.TrySetResult(line.Trim().Equals("y", StringComparison.OrdinalIgnoreCase)
                                      || line.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase));
                continue;
            }
            return line.Trim();
        }
    }
}

internal static class Format
{
    public static string Bytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };
}
