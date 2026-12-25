import Foundation

/// What the write pipeline needs to know about a config file, whatever it is
/// spelled in.
///
/// Deliberately tiny. The interesting operations — set this key, remove that
/// table — differ enough between JSON and TOML that pretending they are the same
/// call would produce a worst-of-both abstraction. What genuinely is the same is
/// the §6 pipeline around them: read, check nobody else moved it, transform,
/// check the result still parses, write atomically. That is all this covers.
public protocol ConfigDocument: Sendable {
    /// What a client that has never configured MCP starts from.
    static var emptySource: String { get }
    /// For the message when an edit produces something unparseable.
    static var formatName: String { get }

    static func parse(_ text: String) throws -> Self

    var sourceText: String { get }
}

extension JSONDocument: ConfigDocument {
    /// An object, because every JSON client's config is one and a bare `{}` is a
    /// valid starting point for splicing a servers key into.
    public static var emptySource: String { "{}\n" }
    public static var formatName: String { "JSON" }
}

extension TOMLDocument: ConfigDocument {
    /// Nothing. An empty TOML file is a valid TOML file holding no tables, and
    /// unlike JSON there is no punctuation to seed.
    public static var emptySource: String { "" }
    public static var formatName: String { "TOML" }
}

// MARK: - Finding a server by identity

extension JSONDocument {
    /// The client's server map. Two of them at the top level are refused: the
    /// client reads the last, so an edit to the first would do nothing.
    private func serverMap(under serversKey: String) throws -> JSONNode? {
        try Self.soleMember(serversKey, in: root.members ?? [], at: [])?.value
    }

    /// The nested server map, when this file has one: OpenCode v2's
    /// `mcp.servers`. A v1 server that happens to be called `servers` is told
    /// apart the way OpenCode does it, by its `type`. Two of them are refused
    /// like any other duplicate key (§6.3).
    func nestedServerMap(under serversKey: String, schema: ServerSchema) throws -> JSONNode? {
        guard let nested = schema.nestedServersKey,
              let node = try Self.soleMember(nested, in: serverMap(under: serversKey)?.members ?? [], at: [serversKey])?.value,
              !Self.isDirectEntry(node)
        else { return nil }
        return node
    }

    private static func isDirectEntry(_ node: JSONNode) -> Bool {
        ["local", "remote"].contains(node["type"]?.stringValue)
    }

    /// Every entry of the server map with the path it sits at. Where a client
    /// reads two maps, the one that wins comes first, and settings that share
    /// the outer map (`mcp.timeout`) are not entries.
    func serverEntries(under serversKey: String, schema: ServerSchema) throws -> [(path: [String], member: JSONMember)] {
        let outer = try serverMap(under: serversKey)?.members ?? []
        guard let nested = schema.nestedServersKey else {
            return outer.map { (path: [serversKey, $0.key], member: $0) }
        }
        let inner = try nestedServerMap(under: serversKey, schema: schema)?.members ?? []
        return inner.map { (path: [serversKey, nested, $0.key], member: $0) }
            + outer.filter { ![nested, "timeout"].contains($0.key) || Self.isDirectEntry($0.value) }
                .map { (path: [serversKey, $0.key], member: $0) }
    }

    /// The object a new server goes into: the format the file already uses. A
    /// file with neither gets the flat map, which every OpenCode version reads.
    func newServerMapPath(under serversKey: String, schema: ServerSchema) throws -> [String] {
        let map = try serverMap(under: serversKey)
        guard let nested = schema.nestedServersKey else { return [serversKey] }
        let timeout = map?["timeout"]
        let isNested = try nestedServerMap(under: serversKey, schema: schema) != nil
            || timeout.map { !Self.isDirectEntry($0) } ?? false
        return isNested ? [serversKey, nested] : [serversKey]
    }

    /// Where a server sits in this file, ending in the key it goes by, or nil
    /// if it is not there.
    ///
    /// The matrix merges rows by identity, so a server called `GitHub` in one
    /// client and `github` in another is one row — and every edit to the second
    /// has to use the spelling that file actually contains, or it silently
    /// changes nothing (or adds a twin). Two keys answering to the same identity
    /// is refused rather than resolved: clients read the last, and guessing is
    /// not a splice (§6.3).
    func serverPath(for identity: String, under serversKey: String, schema: ServerSchema) throws -> [String]? {
        let matches = try serverEntries(under: serversKey, schema: schema)
            .map(\.path).filter { Server.identity(for: $0[$0.count - 1]) == identity }
        guard matches.count <= 1 else { throw JSONEditError.duplicateKey(matches[0]) }
        return matches.first
    }
}

extension TOMLDocument {
    /// The name a server goes by in this file — see `JSONDocument.serverPath`.
    /// Two tables answering to one identity are refused, as in JSON.
    func serverName(for identity: String, under serversKey: String) throws -> String? {
        let matches = serverNames(under: serversKey).filter { Server.identity(for: $0) == identity }
        guard matches.count <= 1 else { throw TOMLEditError.ambiguousValue([serversKey, matches[0]]) }
        return matches.first
    }
}
