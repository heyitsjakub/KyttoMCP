import Foundation
import KyttoCore
import Testing
import WebKit
@testable import KyttoMCP

@MainActor
struct DiscoveryStabilityTests {
    @Test func crowdedDirectoryUpdatesMatrixAfterEachKindOfSave() async throws {
        let home = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        let dir = home.appending(path: ".cursor")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: home) }
        for i in 0..<140 {
            try Data("{}".utf8).write(to: dir.appending(path: "a-\(i).json"))
        }
        let config = dir.appending(path: "mcp.json")
        func write(_ command: String, atomic: Bool) throws {
            let bytes = Data(#"{"mcpServers":{"demo":{"command":"\#(command)"}}}"#.utf8)
            if atomic {
                try bytes.write(to: config, options: .atomic)
            } else {
                let handle = try FileHandle(forWritingTo: config)
                defer { try? handle.close() }
                try handle.truncate(atOffset: 0)
                try handle.write(contentsOf: bytes)
            }
        }
        let model = AppModel(home: home)
        try write("initial", atomic: true)
        #expect(model.current().servers.first?.command == "initial")
        for (command, atomic) in [("in-place", false), ("replaced", true), ("new-inode", false)] {
            try write(command, atomic: atomic)
            for _ in 0..<80 {
                if model.current().servers.first?.command == command { break }
                try await Task.sleep(for: .milliseconds(50))
            }
            try #require(model.current().servers.first?.command == command)
        }
    }

    @Test func visibleChecksContinueWhenOneRequestThrows() async throws {
        let config = WKWebViewConfiguration()
        let failSecondCheck = WKUserScript(source: """
            window.checkedIDs = [];
            Object.defineProperty(window, '__kyttoStub', { set(original) {
                Object.defineProperty(window, '__kyttoStub', { value: async (command, payload) => {
                    if (command === 'health.check') {
                        window.checkedIDs.push(payload.serverID);
                        if (window.checkedIDs.length === 2) throw new Error('test server disappeared');
                    }
                    return original(command, payload);
                } });
            }, configurable: true });
            """, injectionTime: .atDocumentStart, forMainFrameOnly: true)
        config.userContentController.addUserScript(failSecondCheck)
        config.setURLSchemeHandler(KyttoSchemeHandler(), forURLScheme: KyttoSchemeHandler.scheme)
        let view = WKWebView(frame: .zero, configuration: config)
        view.load(URLRequest(url: try #require(URL(string: "kytto://app/dev.html"))))
        let ready = "document.querySelector('[data-action=check-visible]') !== null"
        for _ in 0..<120 {
            if (try? await view.evaluateJavaScript(ready)) as? Bool == true { break }
            try await Task.sleep(for: .milliseconds(50))
        }
        try #require(try await view.evaluateJavaScript(ready) as? Bool == true)
        let outcome = try await view.callAsyncJavaScript("""
            const calls = window.checkedIDs;
            document.querySelector('[data-action=check-visible]').click();
            for (let i = 0; i < 160; i++) {
                if (calls.length && document.querySelector('[data-action=check-visible]')) break;
                await new Promise(resolve => setTimeout(resolve, 50));
            }
            const name = document.querySelector('[data-server-id="' + calls[1] + '"] .server-name')?.textContent;
            return calls.length > 2 && !!name && document.querySelector('.notice-message')?.textContent.includes(name);
            """, arguments: [:], in: nil, contentWorld: .page)
        #expect(outcome as? Bool == true)
    }
}
