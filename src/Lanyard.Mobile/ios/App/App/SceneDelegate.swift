import UIKit
import AppShortcutsPlugin

// SwiftUI owns the window, and a scene delegate that implements scene(_:openURLContexts:) would
// take URL delivery away from App.swift's .onOpenURL, so that one stays out. This exists for the
// per-scene UIKit APIs that SwiftUI does not surface.
//
// The one in use: the shortcuts under the app's icon (hold the icon down). iOS hands the one that
// was tapped to the scene, either as the app starts or while it is already running, and the
// shortcuts plugin keeps it until the site is listening (lanyardMobile.js).
class SceneDelegate: UIResponder, UIWindowSceneDelegate {
    func scene(_ scene: UIScene, willConnectTo session: UISceneSession, options connectionOptions: UIScene.ConnectionOptions) {
        if let shortcutItem = connectionOptions.shortcutItem {
            AppShortcutsPlugin.handleShortcutItem(shortcutItem)
        }
    }

    func windowScene(
        _ windowScene: UIWindowScene,
        performActionFor shortcutItem: UIApplicationShortcutItem,
        completionHandler: @escaping (Bool) -> Void
    ) {
        AppShortcutsPlugin.handleShortcutItem(shortcutItem)
        completionHandler(true)
    }
}
