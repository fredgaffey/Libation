import UIKit
import UniformTypeIdentifiers

/// "Libation" in the share sheet, as from Apple Podcasts' Share button: what was shared (a link, often with a title)
/// is handed to the app, which finds the podcast, opens it, and plays the episode.
///
/// It is left in the shared keychain, then the app is opened with a link that says to look there. Should iOS stop
/// the extension opening the app, the app still finds it the next time it comes to the front.
final class ShareViewController: UIViewController {
    private let label = UILabel()
    private var handled = false

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = .systemBackground
        label.text = "Opening in Libation…"
        label.font = .preferredFont(forTextStyle: .headline)
        label.textAlignment = .center
        label.numberOfLines = 0
        label.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(label)
        NSLayoutConstraint.activate([
            label.centerXAnchor.constraint(equalTo: view.centerXAnchor),
            label.centerYAnchor.constraint(equalTo: view.centerYAnchor),
            label.leadingAnchor.constraint(greaterThanOrEqualTo: view.leadingAnchor, constant: 24),
        ])
    }

    override func viewDidAppear(_ animated: Bool) {
        super.viewDidAppear(animated)
        guard !handled else { return }
        handled = true
        Task { await share() }
    }

    @MainActor
    private func share() async {
        let shared = await collect()
        guard !shared.isEmpty else {
            finish("Nothing to open was shared.")
            return
        }
        SharedKeychain.write("shared", Data(shared.utf8))
        if openApp(URL(string: "libation-player://shared")!) {
            extensionContext?.completeRequest(returningItems: nil)
        } else {
            finish("Open Libation to listen.")
        }
    }

    /// The link and any words with it: the post's text (often the title) and each URL or piece of text attached.
    private func collect() async -> String {
        var parts: [String] = []
        for case let item as NSExtensionItem in extensionContext?.inputItems ?? [] {
            if let text = item.attributedContentText?.string, !text.isEmpty { parts.append(text) }
            for provider in item.attachments ?? [] {
                if provider.hasItemConformingToTypeIdentifier(UTType.url.identifier),
                   let url = try? await provider.loadItem(forTypeIdentifier: UTType.url.identifier) as? URL {
                    parts.append(url.absoluteString)
                } else if provider.hasItemConformingToTypeIdentifier(UTType.plainText.identifier),
                          let text = try? await provider.loadItem(forTypeIdentifier: UTType.plainText.identifier) as? String {
                    parts.append(text)
                }
            }
        }
        // A title given twice, as both the post's text and an attachment, once.
        var seen = Set<String>()
        return parts.filter { seen.insert($0).inserted }.joined(separator: " ")
    }

    /// An extension may not open its app through any public call; UIApplication further up the responder chain does it.
    private func openApp(_ url: URL) -> Bool {
        var responder: UIResponder? = self
        while let current = responder {
            if let application = current as? UIApplication {
                application.open(url, options: [:], completionHandler: nil)
                return true
            }
            responder = current.next
        }
        return false
    }

    private func finish(_ message: String) {
        label.text = message
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { [weak self] in
            self?.extensionContext?.completeRequest(returningItems: nil)
        }
    }
}
