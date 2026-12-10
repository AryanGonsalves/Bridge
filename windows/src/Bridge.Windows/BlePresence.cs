using System.Runtime.InteropServices;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace Bridge.Windows;

/// <summary>
/// Bluetooth LE presence: the PC acts as a peripheral advertising the Bridge service. The iPhone app stays
/// subscribed in the background, so a notification on the ping characteristic makes iOS wake Bridge for a few
/// seconds. The ping carries only a counter; clipboard content still travels over the pinned TLS connection.
/// </summary>
internal sealed class BlePresence : IDisposable
{
    // Shared with ios/App/Presence.swift. Changing these breaks existing installs.
    public static readonly Guid ServiceUuid = new("6b1d0001-5a2e-4f6b-9c3d-2b1e7a90c4f1");
    public static readonly Guid IdentityUuid = new("6b1d0002-5a2e-4f6b-9c3d-2b1e7a90c4f1");
    public static readonly Guid PingUuid = new("6b1d0003-5a2e-4f6b-9c3d-2b1e7a90c4f1");

    private GattServiceProvider? _provider;
    private GattLocalCharacteristic? _ping;
    private uint _counter;

    /// <summary>Why Bluetooth presence is off, or null while it is running.</summary>
    public string? Problem { get; private set; } = "Not started";

    public int SubscriberCount => _ping?.SubscribedClients.Count ?? 0;

    public event Action? StateChanged;

    public async Task StartAsync(string pcDeviceId)
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter is null)
            {
                SetProblem("This PC has no Bluetooth adapter, or Bluetooth is off.");
                return;
            }
            if (!adapter.IsLowEnergySupported)
            {
                SetProblem("This PC's Bluetooth adapter doesn't support Bluetooth Low Energy.");
                return;
            }
            if (!adapter.IsPeripheralRoleSupported)
            {
                SetProblem("This PC's Bluetooth adapter can't act as a peripheral, so the iPhone can't be woken over Bluetooth.");
                return;
            }

            var created = await GattServiceProvider.CreateAsync(ServiceUuid);
            if (created.Error != BluetoothError.Success)
            {
                SetProblem($"Bluetooth service could not be created ({created.Error}). Is Bluetooth turned on?");
                return;
            }
            _provider = created.ServiceProvider;

            var identity = await _provider.Service.CreateCharacteristicAsync(IdentityUuid, new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Read,
                ReadProtectionLevel = GattProtectionLevel.Plain,
                StaticValue = Buffer(System.Text.Encoding.UTF8.GetBytes(pcDeviceId)),
                UserDescription = "Bridge PC id",
            });
            if (identity.Error != BluetoothError.Success)
            {
                SetProblem($"Bluetooth identity characteristic failed ({identity.Error}).");
                return;
            }

            var ping = await _provider.Service.CreateCharacteristicAsync(PingUuid, new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Notify | GattCharacteristicProperties.Read,
                ReadProtectionLevel = GattProtectionLevel.Plain,
                UserDescription = "Bridge clipboard ping",
            });
            if (ping.Error != BluetoothError.Success)
            {
                SetProblem($"Bluetooth ping characteristic failed ({ping.Error}).");
                return;
            }
            _ping = ping.Characteristic;
            _ping.ReadRequested += OnPingRead;
            _ping.SubscribedClientsChanged += (_, _) =>
            {
                AppLog.Info($"Bluetooth subscribers: {SubscriberCount}");
                StateChanged?.Invoke();
            };

            _provider.AdvertisementStatusChanged += (_, e) =>
            {
                AppLog.Info($"Bluetooth advertising: {e.Status} ({e.Error})");
                if (e.Status == GattServiceProviderAdvertisementStatus.Aborted)
                    SetProblem($"Bluetooth advertising stopped ({e.Error}).");
            };
            _provider.StartAdvertising(new GattServiceProviderAdvertisingParameters
            {
                IsConnectable = true,
                IsDiscoverable = true,
            });

            Problem = null;
            AppLog.Info("Bluetooth presence started");
            StateChanged?.Invoke();
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppLog.Error("Bluetooth presence failed", ex);
            SetProblem($"Bluetooth unavailable: {ex.Message}");
        }
    }

    /// <summary>Tells subscribed iPhones that the PC clipboard changed. Safe to call when Bluetooth is off.</summary>
    public async Task PingAsync()
    {
        if (_ping is null || _ping.SubscribedClients.Count == 0) return;
        try
        {
            _counter++;
            var results = await _ping.NotifyValueAsync(Buffer(BitConverter.GetBytes(_counter)));
            AppLog.Info($"Bluetooth ping {_counter} sent to {results.Count} device(s)");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            AppLog.Error("Bluetooth ping failed", ex);
        }
    }

    private async void OnPingRead(GattLocalCharacteristic sender, GattReadRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        try
        {
            var request = await args.GetRequestAsync();
            request?.RespondWithValue(Buffer(BitConverter.GetBytes(_counter)));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            AppLog.Error("Bluetooth read failed", ex);
        }
    }

    private static IBuffer Buffer(byte[] bytes)
    {
        using var writer = new DataWriter();
        writer.WriteBytes(bytes);
        return writer.DetachBuffer();
    }

    private void SetProblem(string message)
    {
        Problem = message;
        AppLog.Info(message);
        StateChanged?.Invoke();
    }

    public void Dispose()
    {
        try
        {
            _provider?.StopAdvertising();
        }
        catch (COMException)
        {
        }
        _provider = null;
        _ping = null;
    }
}
