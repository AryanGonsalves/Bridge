import AppIntents
import BridgeKit
import Foundation

/// "Send Clipboard to PC". Runs without opening the app, so it works from Back Tap
/// (Settings > Accessibility > Touch > Back Tap), the Action Button, Shortcuts and Siri.
struct SendClipboardIntent: AppIntent {
    static var title: LocalizedStringResource = "Send Clipboard to PC"
    static var description = IntentDescription("Sends whatever you copied on this iPhone to your paired PC.")
    static var openAppWhenRun: Bool = false

    @MainActor
    func perform() async throws -> some IntentResult & ProvidesDialog {
        do {
            let summary = try await BridgeService.sendClipboardOnce()
            return .result(dialog: IntentDialog(stringLiteral: "Sent \(summary) to your PC."))
        } catch {
            let message = (error as? LocalizedError)?.errorDescription ?? String(describing: error)
            return .result(dialog: IntentDialog(stringLiteral: "Couldn't send: \(message)"))
        }
    }
}

/// Opens the app, which puts the PC's latest clipboard item on the iPhone clipboard.
struct GetPCClipboardIntent: AppIntent {
    static var title: LocalizedStringResource = "Get PC Clipboard"
    static var description = IntentDescription("Opens Bridge and copies the latest item from your PC.")
    static var openAppWhenRun: Bool = true

    @MainActor
    func perform() async throws -> some IntentResult {
        .result()
    }
}

/// Makes the intents show up in Shortcuts and the Back Tap / Action Button pickers with no setup.
struct BridgeShortcuts: AppShortcutsProvider {
    static var appShortcuts: [AppShortcut] {
        AppShortcut(
            intent: SendClipboardIntent(),
            phrases: ["Send clipboard to PC with \(.applicationName)", "\(.applicationName) send clipboard"],
            shortTitle: "Send Clipboard",
            systemImageName: "arrow.up.doc.on.clipboard"
        )
        AppShortcut(
            intent: GetPCClipboardIntent(),
            phrases: ["Get PC clipboard with \(.applicationName)"],
            shortTitle: "Get PC Clipboard",
            systemImageName: "arrow.down.doc"
        )
    }
}
