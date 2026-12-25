import Foundation
import Testing
@testable import KyttoCore

@Suite("Agent import and MCP library")
struct ImportTests {
    @Test("strict agent JSON accepts env keys but never env values")
    func strictImport() throws {
        let document = try AgentImportDocument(json: #"""
        {
          "schemaVersion": 1,
          "servers": [{
            "name": "demo",
            "transport": "stdio",
            "command": "python3",
            "args": ["server.py"],
            "env": ["API_KEY"]
          }]
        }
        """#)

        let server = try #require(document.servers.first)
        #expect(server.name == "demo")
        #expect(server.envKeys == ["API_KEY"])
        #expect(server.draft.env.isEmpty)
    }

    @Test("agent import rejects unknown fields duplicates and literal secret values")
    func strictImportRejectsUnsafeShapes() {
        #expect(throws: AgentImportError.self) {
            try AgentImportDocument(json: #"{"schemaVersion":1,"extra":true,"servers":[]}"#)
        }
        #expect(throws: AgentImportError.self) {
            try AgentImportDocument(json: #"{"schemaVersion":1,"servers":[{"name":"a","transport":"stdio","command":"x"},{"name":"A","transport":"stdio","command":"y"}]}"#)
        }
        #expect(throws: AgentImportError.self) {
            try AgentImportDocument(json: #"{"schemaVersion":1,"servers":[{"name":"a","transport":"stdio","command":"x","env":{"TOKEN":"secret"}}]}"#)
        }
        #expect(throws: AgentImportError.self) {
            try AgentImportDocument(json: #"{"schemaVersion":1,"servers":[{"name":"a","transport":"stdio","command":"x",},]}"#)
        }
    }

    @Test("library scan finds known maps and safe entry-point suggestions without executing them")
    func libraryScan() throws {
        let root = FileManager.default.temporaryDirectory
            .appending(path: "KyttoLibraryTests-\(UUID().uuidString)", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }

        let config = root.appending(path: ".cursor/mcp.json")
        try FileManager.default.createDirectory(at: config.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Data(#"{"mcpServers":{"workspace":{"command":"node","args":["server.js"],"env":{"TOKEN":"secret"}}}}"#.utf8)
            .write(to: config)
        try Data("from mcp.server.fastmcp import FastMCP\n".utf8)
            .write(to: root.appending(path: "server.py"))

        let result = MCPLibraryScanner(root: root).scan()
        let mapped = try #require(result.candidates.first { $0.name == "workspace" })
        #expect(mapped.detectedClientIDs == [.cursor])
        #expect(mapped.missingClientIDs.contains(.claudeCode))
        #expect(mapped.envKeys == ["TOKEN"])

        let entry = try #require(result.candidates.first { $0.name == "server" })
        #expect(entry.commandSummary.contains("python3"))
        #expect(entry.warnings.contains { $0.contains("did not execute") })
    }

    @Test("library scan skips files over the size cap and says so")
    func libraryScanSkipsOversizedFiles() throws {
        let root = FileManager.default.temporaryDirectory
            .appending(path: "KyttoLibraryTests-\(UUID().uuidString)", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }

        let map = #"{"mcpServers":{"huge":{"command":"node","args":["server.js"]}}}"#
        let padding = String(repeating: " ", count: MCPLibraryScanner.maxFileBytes)
        try Data((map + padding).utf8).write(to: root.appending(path: "mcp.json"))
        try Data(#"{"mcpServers":{"small":{"command":"node"}}}"#.utf8)
            .write(to: root.appending(path: "small.json"))

        let result = MCPLibraryScanner(root: root).scan()
        #expect(result.candidates.map(\.name) == ["small"])
        #expect(result.warnings.contains { $0.contains("larger than 1 MB") })
    }

    @Test("a package suggests each command inside the folder, and known servers name their clients")
    func libraryPackageCommands() throws {
        let harness = try ToggleHarness()
        defer { harness.cleanUp() }
        let root = FileManager.default.temporaryDirectory
            .appending(path: "KyttoLibraryBins-\(UUID().uuidString)", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        try Data(#"{"name":"@x/tools","main":"lib.js","bin":{"fetch":"fetch.js","alpha":"bin/a.js","away":"../out.js","root":"/etc/x.js"}}"#.utf8)
            .write(to: root.appending(path: "package.json"))
        try harness.home.write(#"{"mcpServers":{"Fetch":{"command":"uvx"}}}"#, to: ".cursor/mcp.json")

        let result = MCPLibraryScanner(root: root, configuredServers: harness.discover().servers).scan()
        try #require(result.candidates.map(\.name) == ["alpha", "fetch"])
        #expect(result.candidates[0].draft.args.first?.hasSuffix("/\(root.lastPathComponent)/bin/a.js") == true)
        #expect(result.candidates[0].detectedClientIDs.isEmpty)
        #expect(result.candidates[1].detectedClientIDs == [.cursor])
        #expect(!result.candidates[1].missingClientIDs.contains(.cursor))
    }
}
