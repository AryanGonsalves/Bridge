import UIKit
import UserNotifications

/// SwiftUI has no launch hook early enough for Bluetooth state restoration: iOS relaunches the app in the
/// background for a Bluetooth event and expects the central manager to be recreated in didFinishLaunching.
final class AppDelegate: NSObject, UIApplicationDelegate, UNUserNotificationCenterDelegate {
    func application(_ application: UIApplication,
                     didFinishLaunchingWithOptions launchOptions: [UIApplication.LaunchOptionsKey: Any]? = nil) -> Bool {
        UNUserNotificationCenter.current().delegate = self
        if BridgeService.pairedPC != nil { Presence.shared.start() }
        return true
    }

    // Show "Copied on PC" banners even while Bridge is open in the foreground.
    func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification,
                                withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void) {
        completionHandler([.banner, .sound])
    }
}
