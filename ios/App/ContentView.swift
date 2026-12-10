import BridgeKit
import Combine
import SwiftUI

struct ContentView: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        NavigationStack {
            Group {
                switch model.status {
                case .unpaired:
                    PairingIntroView()
                case .pairing(let code):
                    PairingCodeView(code: code)
                default:
                    PairedView()
                }
            }
            .navigationTitle("Bridge")
            .overlay(alignment: .bottom) { BannerView() }
        }
    }
}

// MARK: - Pairing

private struct PairingIntroView: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        VStack(spacing: 24) {
            Spacer()
            Image(systemName: "qrcode.viewfinder")
                .font(.system(size: 72, weight: .light))
                .foregroundStyle(.tint)
            Text("Pair with your PC")
                .font(.title2.bold())
            VStack(alignment: .leading, spacing: 12) {
                Label("Open Bridge on your Windows PC. A QR code appears.", systemImage: "1.circle")
                Label("Scan it with the iPhone **Camera** app and tap **Open in Bridge**.", systemImage: "2.circle")
                Label("Check that both screens show the same 6-digit code.", systemImage: "3.circle")
            }
            .font(.callout)
            .padding(.horizontal)
            Spacer()
            Button("Paste a pairing link instead") { model.pairFromClipboard() }
                .font(.footnote)
                .padding(.bottom)
        }
        .padding()
    }
}

private struct PairingCodeView: View {
    let code: String

    var body: some View {
        VStack(spacing: 20) {
            Spacer()
            Text("Confirm on your PC")
                .font(.title2.bold())
            Text("Click Yes on your PC if it shows this code:")
                .foregroundStyle(.secondary)
            Text("\(String(code.prefix(3))) \(String(code.suffix(3)))")
                .font(.system(size: 48, weight: .semibold, design: .monospaced))
                .padding(.vertical, 8)
            ProgressView()
            Spacer()
        }
        .padding()
    }
}

// MARK: - Paired

private struct PairedView: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        List {
            Section {
                StatusRow()
            }

            Section {
                Button {
                    model.sendClipboard()
                } label: {
                    Label(model.isSending ? "Sending…" : "Send clipboard to PC", systemImage: "arrow.up.doc.on.clipboard")
                        .font(.headline)
                }
                .disabled(model.isSending)
            } footer: {
                Text("Faster: Settings > Accessibility > Touch > Back Tap > Double Tap > Send Clipboard. Then copy anything and tap the back of your iPhone twice.")
            }

            Section("From your PC") {
                FromPCRow()
                Toggle("Copy automatically when I open Bridge", isOn: $model.autoCopyFromPC)
            }

            Section {
                Toggle("Notify when a background copy lands", isOn: Binding(
                    get: { UserDefaults.standard.object(forKey: "notifyBackgroundCopy") as? Bool ?? true },
                    set: { UserDefaults.standard.set($0, forKey: "notifyBackgroundCopy") }))
                NavigationLink("Diagnostics") { DiagnosticsView() }
            } header: {
                Text("Bluetooth wake-up")
            } footer: {
                Text("When you copy on your PC while Bridge is closed, the PC pings this iPhone over Bluetooth and Bridge tries to put the item on your clipboard in the background. Diagnostics shows whether iOS allowed it.")
            }

            Section {
                Button("Unpair this PC", role: .destructive) { model.unpair() }
            } footer: {
                Text("Received files are in Files > On My iPhone > Bridge > Received. To skip the paste prompt, set Settings > Bridge > Paste from Other Apps to Allow.")
            }
        }
    }
}

private struct StatusRow: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        HStack(spacing: 12) {
            Circle()
                .fill(color)
                .frame(width: 12, height: 12)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.headline)
                if let detail { Text(detail).font(.caption).foregroundStyle(.secondary).lineLimit(2) }
            }
            Spacer()
            if case .offline = model.status {
                Button("Retry") { model.connect() }
            }
        }
    }

    private var title: String {
        switch model.status {
        case .connected(let name): return "Connected to \(name)"
        case .connecting: return "Connecting…"
        case .offline: return model.pc.map { "\($0.name) is offline" } ?? "Offline"
        default: return ""
        }
    }

    private var detail: String? {
        if case .offline(let reason) = model.status { return reason }
        return model.pc.map { "Pinned key \(Fingerprint.pretty($0.fingerprint).prefix(19))…" }
    }

    private var color: Color {
        switch model.status {
        case .connected: return .green
        case .connecting: return .orange
        default: return .gray
        }
    }
}

private struct FromPCRow: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        if let item = model.fromPC {
            VStack(alignment: .leading, spacing: 8) {
                switch item.content {
                case .text(let text):
                    Text(text).lineLimit(6).textSelection(.enabled)
                case .image(let data):
                    if let image = UIImage(data: data) {
                        Image(uiImage: image).resizable().scaledToFit().frame(maxHeight: 200)
                    }
                }
                HStack {
                    Text(item.receivedAt, style: .relative).font(.caption).foregroundStyle(.secondary)
                    Spacer()
                    Button(item.copied ? "Copied" : "Copy") { model.copyFromPC() }
                        .buttonStyle(.bordered)
                        .disabled(item.copied)
                }
            }
        } else {
            Text("Copy something on your PC and it shows up here.")
                .foregroundStyle(.secondary)
        }
    }
}

private struct BannerView: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        if let message = model.banner {
            Text(message)
                .font(.callout)
                .padding(.horizontal, 16)
                .padding(.vertical, 10)
                .background(.thinMaterial, in: Capsule())
                .padding(.bottom, 24)
                .padding(.horizontal)
                .transition(.move(edge: .bottom).combined(with: .opacity))
                .task(id: message) {
                    try? await Task.sleep(nanoseconds: 4_000_000_000)
                    if model.banner == message { model.banner = nil }
                }
                .onTapGesture { model.banner = nil }
        }
    }
}

// MARK: - Diagnostics

private struct DiagnosticsView: View {
    @State private var lines = Diagnostics.lines

    var body: some View {
        List {
            if lines.isEmpty {
                Text("Nothing yet. Close Bridge, copy something on your PC, then come back here.")
                    .foregroundStyle(.secondary)
            }
            ForEach(Array(lines.enumerated()), id: \.offset) { _, line in
                Text(line).font(.caption.monospaced()).textSelection(.enabled)
            }
        }
        .navigationTitle("Diagnostics")
        .toolbar {
            ToolbarItem(placement: .topBarLeading) {
                ShareLink(item: lines.joined(separator: "\n")) { Image(systemName: "square.and.arrow.up") }
            }
            ToolbarItem(placement: .topBarTrailing) {
                Button("Clear") { Diagnostics.clear() }
            }
        }
        .onReceive(NotificationCenter.default.publisher(for: Diagnostics.didChange).receive(on: RunLoop.main)) { _ in
            lines = Diagnostics.lines
        }
    }
}
