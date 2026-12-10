import Foundation
import UserNotifications

/// A short rolling log shown in the app (Diagnostics section), so test results can be read off the phone.
enum Diagnostics {
    private static let key = "diagnosticsLog"
    private static let lock = NSLock()
    static let didChange = Notification.Name("BridgeDiagnosticsChanged")

    static func add(_ line: String) {
        let stamp = DateFormatter.localizedString(from: Date(), dateStyle: .none, timeStyle: .medium)
        lock.withLock {
            var lines = UserDefaults.standard.stringArray(forKey: key) ?? []
            lines.insert("\(stamp)  \(line)", at: 0)
            UserDefaults.standard.set(Array(lines.prefix(40)), forKey: key)
        }
        NotificationCenter.default.post(name: didChange, object: nil)
    }

    static var lines: [String] { lock.withLock { UserDefaults.standard.stringArray(forKey: key) ?? [] } }

    static func clear() {
        lock.withLock { UserDefaults.standard.removeObject(forKey: key) }
        NotificationCenter.default.post(name: didChange, object: nil)
    }
}

enum Notify {
    static func requestPermission() {
        UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound]) { _, _ in }
    }

    static func post(title: String, body: String) {
        let content = UNMutableNotificationContent()
        content.title = title
        content.body = body
        content.threadIdentifier = "clipboard"
        // Same identifier: a newer copy replaces the older notification instead of stacking.
        UNUserNotificationCenter.current().add(UNNotificationRequest(identifier: "clipboard", content: content, trigger: nil))
    }
}
