import BridgeKit
import CoreBluetooth
import Foundation
import UIKit

/// Bluetooth LE presence. Bridge stays connected (or has a pending connection) to the PC's Bridge service.
/// iOS keeps that link alive while the app is suspended and relaunches the app in the background when the PC
/// sends a ping, which it does whenever you copy something on the PC.
final class Presence: NSObject, CBCentralManagerDelegate, CBPeripheralDelegate {
    static let shared = Presence()

    // Shared with windows/src/Bridge.Windows/BlePresence.cs.
    static let serviceUUID = CBUUID(string: "6B1D0001-5A2E-4F6B-9C3D-2B1E7A90C4F1")
    static let identityUUID = CBUUID(string: "6B1D0002-5A2E-4F6B-9C3D-2B1E7A90C4F1")
    static let pingUUID = CBUUID(string: "6B1D0003-5A2E-4F6B-9C3D-2B1E7A90C4F1")

    private static let restoreIdentifier = "app.bridge.presence"
    private static let peripheralKey = "presencePeripheralID"

    private let queue = DispatchQueue(label: "app.bridge.presence")
    private var central: CBCentralManager?
    private var peripheral: CBPeripheral?
    private var lastPing: Date = .distantPast

    /// Set by the app while its Wi-Fi connection is open; pings are ignored then because the item already arrived.
    static var foregroundConnected: Bool {
        get { lock.withLock { _foregroundConnected } }
        set { lock.withLock { _foregroundConnected = newValue } }
    }
    private static let lock = NSLock()
    private static var _foregroundConnected = false

    /// Called at launch (including background relaunches by iOS) and after pairing.
    func start() {
        queue.async {
            guard self.central == nil else {
                self.reconnect()
                return
            }
            self.central = CBCentralManager(delegate: self, queue: self.queue, options: [
                CBCentralManagerOptionRestoreIdentifierKey: Presence.restoreIdentifier,
                CBCentralManagerOptionShowPowerAlertKey: false,
            ])
        }
    }

    /// Forget the PC (after unpairing).
    func forget() {
        queue.async {
            if let peripheral = self.peripheral { self.central?.cancelPeripheralConnection(peripheral) }
            self.peripheral = nil
            UserDefaults.standard.removeObject(forKey: Presence.peripheralKey)
            self.central?.stopScan()
        }
    }

    // MARK: - Connecting

    private func reconnect() {
        guard let central, central.state == .poweredOn, BridgeService.pairedPC != nil else { return }

        if let peripheral {
            if peripheral.state == .disconnected { central.connect(peripheral) }
            return
        }
        // Already connected by iOS on our behalf?
        if let connected = central.retrieveConnectedPeripherals(withServices: [Presence.serviceUUID]).first {
            attach(connected)
            return
        }
        if let saved = UserDefaults.standard.string(forKey: Presence.peripheralKey), let id = UUID(uuidString: saved),
           let known = central.retrievePeripherals(withIdentifiers: [id]).first {
            attach(known)
            return
        }
        Diagnostics.add("Bluetooth: scanning for your PC")
        central.scanForPeripherals(withServices: [Presence.serviceUUID])
    }

    private func attach(_ peripheral: CBPeripheral) {
        self.peripheral = peripheral
        peripheral.delegate = self
        // A pending connect never times out: iOS completes it whenever the PC comes into range,
        // even while Bridge is suspended, and wakes the app.
        if peripheral.state == .connected {
            peripheral.discoverServices([Presence.serviceUUID])
        } else {
            central?.connect(peripheral)
        }
    }

    func centralManager(_ central: CBCentralManager, willRestoreState dict: [String: Any]) {
        if let restored = (dict[CBCentralManagerRestoredStatePeripheralsKey] as? [CBPeripheral])?.first {
            peripheral = restored
            restored.delegate = self
            Diagnostics.add("Bluetooth: restored by iOS in the background")
        }
    }

    func centralManagerDidUpdateState(_ central: CBCentralManager) {
        switch central.state {
        case .poweredOn: reconnect()
        case .unauthorized: Diagnostics.add("Bluetooth: permission denied (Settings > Bridge > Bluetooth)")
        case .poweredOff: Diagnostics.add("Bluetooth: off")
        default: break
        }
    }

    func centralManager(_ central: CBCentralManager, didDiscover peripheral: CBPeripheral,
                        advertisementData: [String: Any], rssi RSSI: NSNumber) {
        central.stopScan()
        attach(peripheral)
    }

    func centralManager(_ central: CBCentralManager, didConnect peripheral: CBPeripheral) {
        peripheral.discoverServices([Presence.serviceUUID])
    }

    func centralManager(_ central: CBCentralManager, didFailToConnect peripheral: CBPeripheral, error: Error?) {
        Diagnostics.add("Bluetooth: connect failed (\(error?.localizedDescription ?? "unknown")), retrying")
        central.connect(peripheral)
    }

    func centralManager(_ central: CBCentralManager, didDisconnectPeripheral peripheral: CBPeripheral, error: Error?) {
        // Keep a pending connection so iOS reconnects and wakes us when the PC is back.
        if self.peripheral == peripheral, BridgeService.pairedPC != nil { central.connect(peripheral) }
    }

    // MARK: - Service

    func peripheral(_ peripheral: CBPeripheral, didDiscoverServices error: Error?) {
        guard let service = peripheral.services?.first(where: { $0.uuid == Presence.serviceUUID }) else {
            Diagnostics.add("Bluetooth: that device isn't running Bridge")
            forgetAndRescan(peripheral)
            return
        }
        peripheral.discoverCharacteristics([Presence.identityUUID, Presence.pingUUID], for: service)
    }

    func peripheral(_ peripheral: CBPeripheral, didDiscoverCharacteristicsFor service: CBService, error: Error?) {
        if let identity = service.characteristics?.first(where: { $0.uuid == Presence.identityUUID }) {
            peripheral.readValue(for: identity) // verified before subscribing to pings
        }
    }

    func peripheral(_ peripheral: CBPeripheral, didUpdateValueFor characteristic: CBCharacteristic, error: Error?) {
        if characteristic.uuid == Presence.identityUUID {
            let id = characteristic.value.map { String(decoding: $0, as: UTF8.self) }
            guard let id, id == BridgeService.pairedPC?.deviceId else {
                Diagnostics.add("Bluetooth: found a different Bridge PC, ignoring it")
                forgetAndRescan(peripheral)
                return
            }
            UserDefaults.standard.set(peripheral.identifier.uuidString, forKey: Presence.peripheralKey)
            if let ping = characteristic.service?.characteristics?.first(where: { $0.uuid == Presence.pingUUID }) {
                peripheral.setNotifyValue(true, for: ping)
            }
            Diagnostics.add("Bluetooth: linked to your PC")
        } else if characteristic.uuid == Presence.pingUUID, characteristic.isNotifying {
            handlePing()
        }
    }

    private func forgetAndRescan(_ peripheral: CBPeripheral) {
        central?.cancelPeripheralConnection(peripheral)
        if self.peripheral == peripheral { self.peripheral = nil }
        UserDefaults.standard.removeObject(forKey: Presence.peripheralKey)
        central?.scanForPeripherals(withServices: [Presence.serviceUUID])
    }

    // MARK: - Ping

    private func handlePing() {
        // Copies often come in bursts (several clipboard formats, quick edits); one fetch is enough.
        guard Date().timeIntervalSince(lastPing) > 1 else { return }
        lastPing = Date()
        guard !Presence.foregroundConnected else { return }
        let state = DispatchQueue.main.sync { UIApplication.shared.applicationState }
        Diagnostics.add("Bluetooth ping received (app \(state.label))")
        Task { @MainActor in await BackgroundClipboard.fetchAndApply() }
    }
}

/// Runs when a ping wakes the app: fetch the PC's clipboard over Wi-Fi and try to put it on the iPhone clipboard.
/// The result is recorded in Diagnostics, because whether iOS allows a clipboard write in the background is the
/// question this prototype answers.
@MainActor
enum BackgroundClipboard {
    static func fetchAndApply() async {
        let task = UIApplication.shared.beginBackgroundTask(withName: "Bridge clipboard")
        defer { UIApplication.shared.endBackgroundTask(task) }

        guard let pc = BridgeService.pairedPC else { return }
        let received = ReceivedBox()
        do {
            let credentials = try BridgeService.credentials()
            let connection = BridgeConnection(pc: pc, identity: credentials.identity, secIdentity: credentials.secIdentity,
                                              hello: BridgeService.hello())
            connection.onEvent = { event in
                if case .clipboard(let clip, let image) = event { received.set(clip, image) }
            }
            try await connection.connect(timeout: 4)
            // The PC sends any queued clipboard item right after hello.
            for _ in 0..<30 where received.get() == nil {
                try await Task.sleep(nanoseconds: 100_000_000)
            }
            try await Task.sleep(nanoseconds: 300_000_000) // let the ack go out
            connection.disconnect(reason: "background fetch done")
        } catch {
            Diagnostics.add("Background fetch failed: \((error as? CustomStringConvertible)?.description ?? error.localizedDescription)")
            return
        }

        guard let result = received.get() else {
            Diagnostics.add("Background fetch: nothing new on the PC")
            return
        }
        let (clip, image) = result

        let state = UIApplication.shared.applicationState
        let before = UIPasteboard.general.changeCount
        if let image, let uiImage = UIImage(data: image) {
            UIPasteboard.general.image = uiImage
        } else if let text = clip.text {
            UIPasteboard.general.string = text
        }
        let wrote = UIPasteboard.general.changeCount != before
        Diagnostics.add("Clipboard write while app \(state.label): \(wrote ? "WORKED" : "blocked by iOS")")

        if wrote {
            BridgeService.pendingClipText = nil
            BridgeService.pendingClipImage = nil
            if UserDefaults.standard.object(forKey: "notifyBackgroundCopy") as? Bool ?? true {
                Notify.post(title: "On your clipboard", body: summary(clip, image: image))
            }
        } else {
            if let image { BridgeService.pendingClipImage = image } else { BridgeService.pendingClipText = clip.text }
            Notify.post(title: "Copied on PC", body: summary(clip, image: image) + "\nOpen Bridge to paste it here.")
        }
    }

    private static func summary(_ clip: ClipPushBody, image: Data?) -> String {
        if image != nil { return "An image from your PC." }
        let text = clip.text ?? ""
        return text.count > 120 ? String(text.prefix(120)) + "…" : text
    }

    /// Thread-safe holder for the first clipboard event.
    final class ReceivedBox: @unchecked Sendable {
        private let lock = NSLock()
        private var value: (ClipPushBody, Data?)?
        func set(_ clip: ClipPushBody, _ image: Data?) { lock.withLock { if value == nil { value = (clip, image) } } }
        func get() -> (ClipPushBody, Data?)? { lock.withLock { value } }
    }
}

extension UIApplication.State {
    var label: String {
        switch self {
        case .active: return "open"
        case .inactive: return "inactive"
        case .background: return "in background"
        @unknown default: return "unknown"
        }
    }
}
