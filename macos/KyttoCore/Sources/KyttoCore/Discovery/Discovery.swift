import Foundation

public struct DiscoveredClient: Sendable, Equatable {
    public let id: ClientID
    public let displayName: String
    /// The application (or CLI) is present on this machine.
    public let isInstalled: Bool
    /// At least one of the client's config sources exists on disk. A config with
    /// no client is a leftover — `~/.cursor` outlives uninstalling Cursor — and
    /// is shown rather than silently hidden.
    public let configExists: Bool
    public let configPathDisplay: String
    /// "JSON" or "TOML" — how this client's config is spelled, for display (§7.8).
    public let configFormatDisplay: String
    /// What switching a server off does to this client's file, in one sentence.
    /// The client screen exists to say this; it differs per client and the UI is
    /// not where it is decided.
    public let offSwitchSummary: String
    public let serverCount: Int
    public let schemaQuirks: String
    public let iconAsset: String
    public let isReadOnly: Bool
    public let configurationScope: ConfigurationScope
    public let scopeLabel: String
    /// A shorter name for surfaces that carry the client's identity some other
    /// way — the sidebar's project scopes, whose rows all share an icon and a
    /// heading. Nil when the display name is already short.
    public let shortName: String?
    /// The client's tool cap, carried from its descriptor. Nil when it has none.
    public var toolLimit: ClientToolLimit? = nil
    /// A project file in a folder the user chose; see ``ProjectFolder``.
    public var isRepositoryFile: Bool = false
}

public struct DiscoveryResult: Sendable, Equatable {
    public let clients: [DiscoveredClient]
    public let servers: [Server]
    public let diagnostics: [Diagnostic]
}

/// Reads every client's configuration and normalizes it into one list of servers.
///
/// Strictly read-only, and it stays that way through M1 (§6.6): nothing here
/// creates, touches or writes a file, including Kytto's own.
public struct Discovery: Sendable {
    private let home: URL
    private let locator: any AppLocating
    private let descriptors: [ClientDescriptor]
    /// Every file read here is recorded, so M2 can tell whether it still looks
    /// the way Kytto last saw it before writing to it.
    private let ledger: DigestLedger?
    /// Servers removed from a client only in order to switch them off.
    ///
    /// These are not in any config file any more, so without them the row would
    /// vanish from the matrix and the user would have no way to switch it back
    /// on. A parked server is a disabled server, and it is shown as one.
    private let parked: [ParkStore.Entry]
    /// What Kytto has measured about these servers, keyed by server id.
    private let metadata: [String: ServerMetadata]
    private let resolver: ClientPathResolver
    /// Every file is read and parsed at most once per `run()`.
    let files: DiscoveryReadCache

    /// - Parameter additionalDescriptors: appended to the built-in clients
    ///   (custom sources), which keeps the built-ins reading `~/.claude.json`
    ///   through the same per-pass cache as discovery itself.
    public init(
        home: URL,
        locator: any AppLocating,
        descriptors: [ClientDescriptor]? = nil,
        ledger: DigestLedger? = nil,
        parked: [ParkStore.Entry] = [],
        metadata: [String: ServerMetadata] = [:],
        pathOverrides: [String: String] = [:],
        additionalDescriptors: [ClientDescriptor] = []
    ) {
        let files = DiscoveryReadCache()
        self.files = files
        resolver = ClientPathResolver(home: home, overrides: pathOverrides)
        self.home = home
        self.locator = locator
        self.descriptors = (descriptors ?? ClientRegistry.allIncludingClaudeCodeProjects(home: home, pathOverride: pathOverrides[ClientID.claudeCode.rawValue], readData: files.data(at:))) + additionalDescriptors
        self.ledger = ledger
        self.parked = parked
        self.metadata = metadata
    }

    /// Every directory holding something Kytto reads.
    ///
    /// Directories rather than files, because a config is replaced by a rename
    /// and a watch on the old file would be left pointing at nothing.
    public func watchedDirectories() -> [URL] {
        var result: Set<URL> = []
        for descriptor in descriptors {
            for source in descriptor.sources {
                switch source {
                case .serverMap(let file, _, _, let enablement):
                    result.insert(resolver.resolveServerMap(file, for: descriptor.id).deletingLastPathComponent())
                    if case .denyList(let denyFile, _, _) = enablement {
                        result.insert(denyFile.resolve(home: home).deletingLastPathComponent())
                    }
                case .extensionBundles(let directory, let settings, _):
                    result.insert(directory.resolve(home: home))
                    result.insert(settings.resolve(home: home))
                case .bundledPackages(let root, _, _):
                    // The client owns this tree and rewrites it on its own
                    // schedule; watching the root is enough to notice a plugin
                    // arriving or leaving.
                    result.insert(root.resolve(home: home))
                case .registeredPlugins(let registry):
                    result.insert(registry.registrationFile.resolve(home: home).deletingLastPathComponent())
                    switch registry {
                    case .claudeCode(_, let settings, let project):
                        result.insert(settings.resolve(home: home).deletingLastPathComponent())
                        if let project { result.insert(URL(filePath: project).appending(path: ".claude")) }
                    case .codex(_, let cache):
                        result.insert(cache.resolve(home: home))
                    }
                case .readOnlyAutoServerMap(let file):
                    result.insert(resolver.resolve(file).deletingLastPathComponent())
                case .scopedJSONServerMap(let file, _, _):
                    result.insert(resolver.resolve(file).deletingLastPathComponent())
                }
            }
        }
        return result.sorted { $0.path < $1.path }
    }

    /// Reads a file and records what it looked like. Returns nil if absent.
    private func readTracked(_ url: URL) -> String? {
        let file = files.file(at: url)
        ledger?.record(file?.digest, for: url)
        return file?.text
    }

    /// Parsed once per pass, however many sources share the file.
    private func parseJSON(_ text: String, at url: URL) throws -> JSONDocument {
        try files.jsonDocument(at: url, text: text)
    }

    private func parseTOML(_ text: String, at url: URL) throws -> TOMLDocument {
        try files.tomlDocument(at: url, text: text)
    }

    public func run() -> DiscoveryResult {
        defer { files.removeAll() }
        return readServers()
    }

    /// The matrix and Gateway Doctor see the same version of each client file.
    public func run(diagnosingWith gateway: GatewayMigrationService) -> (
        result: DiscoveryResult, diagnoses: [GatewayRouteDiagnosis], watchedFiles: [URL]
    ) {
        defer { files.removeAll() }
        let result = readServers()
        let diagnoses = gateway.diagnose(using: files)
        return (result, diagnoses, files.requestedFiles)
    }

    private func readServers() -> DiscoveryResult {
        var clients: [DiscoveredClient] = []
        var diagnostics: [Diagnostic] = []
        // Keyed by `Server.identity`, so the same name in three clients is one row.
        var merged: [String: Server] = [:]
        var order: [String] = []

        for descriptor in descriptors {
            var configExists = false
            var countForClient = 0

            for source in descriptor.sources {
                let outcome = read(source: source, descriptor: descriptor)
                diagnostics.append(contentsOf: outcome.diagnostics)
                configExists = configExists || outcome.sourceExists

                for found in outcome.servers {
                    let key = Server.identity(for: found.name)
                    // A second source for a name this client already has is one
                    // server shown once, not two.
                    if merged[key]?.definitionsByClient[descriptor.id] == nil { countForClient += 1 }

                    var definition = ClientDefinition(from: found.server)
                    switch source {
                    case .serverMap(let file, _, _, _):
                        definition.location = DefinitionLocation(file: resolver.resolveServerMap(file, for: descriptor.id), name: found.name, claudeLocalWorkspace: nil)
                    case .scopedJSONServerMap(let file, let workspace, _):
                        definition.location = DefinitionLocation(file: resolver.resolve(file), name: found.name, claudeLocalWorkspace: workspace)
                    case .readOnlyAutoServerMap(let file):
                        definition.location = DefinitionLocation(file: resolver.resolve(file), name: found.name, claudeLocalWorkspace: nil)
                    default: break
                    }
                    if var existing = merged[key] {
                        // One cell cannot faithfully describe two competing
                        // sources. Keep the first (explicit config precedes
                        // packages) rather than replacing runnable evidence.
                        if existing.definitionsByClient[descriptor.id] != nil {
                            diagnostics.append(Diagnostic(severity: .warning, clientID: descriptor.id, pathDisplay: descriptor.displayName, message: "Multiple sources define \"\(found.name)\" in this client. Kytto kept the first definition and did not change either source."))
                            continue
                        }
                        // The disagreement itself is not reported here any more.
                        // Every client's copy is kept, so `ServerDrift` can say
                        // which clients differ and in what — a diagnostic in the
                        // footer could only say that something, somewhere, did.
                        existing.enabledIn[descriptor.id] = found.enablement
                        existing.definitionsByClient[descriptor.id] = definition
                        existing.toolFilters[descriptor.id] = found.server.toolFilters[descriptor.id]
                        merged[key] = existing
                    } else {
                        var server = found.server
                        server.enabledIn[descriptor.id] = found.enablement
                        server.definitionsByClient[descriptor.id] = definition
                        merged[key] = server
                        order.append(key)
                    }
                }
            }

            // The map the user can actually author into is what the client screen
            // describes: its format and its off switch are the two things that
            // make one client behave unlike the next.
            let editable = descriptor.editableServerMap
            clients.append(
                DiscoveredClient(
                    id: descriptor.id,
                    displayName: descriptor.displayName,
                    isInstalled: isInstalled(descriptor),
                    configExists: configExists,
                    configPathDisplay: editable.map {
                        resolver.displayServerMap($0.file, for: descriptor.id)
                    } ?? descriptor.sources.first.map { source in
                        let path = source.file.displayString()
                        return descriptor.configurationScope == .global
                            ? path
                            : "\(path) · \(descriptor.scopeLabel)"
                    } ?? "",
                    configFormatDisplay: descriptor.isReadOnly
                        ? "Auto-detected · read-only"
                        : editable?.format.displayName ?? "",
                    offSwitchSummary: descriptor.offSwitchSummary,
                    serverCount: countForClient,
                    schemaQuirks: descriptor.schemaQuirks,
                    iconAsset: descriptor.iconAsset,
                    isReadOnly: descriptor.isReadOnly,
                    configurationScope: descriptor.configurationScope,
                    scopeLabel: descriptor.scopeLabel,
                    shortName: descriptor.shortName,
                    toolLimit: descriptor.toolLimit,
                    isRepositoryFile: descriptor.isRepositoryFile
                )
            )
        }

        // Bring back anything Kytto parked. It is not in a config file any more,
        // but from the user's point of view it is a server they switched off.
        for entry in parked {
            guard descriptors.contains(where: { $0.id == entry.clientID }) else { continue }
            let key = Server.identity(for: entry.serverName)

            // Parked text is in whatever the client it came from is spelled in.
            let parkedServer = parkedFields(entry).map {
                $0.makeServer(
                    name: entry.serverName,
                    origin: .configFile(entry.clientID),
                    isBundled: false,
                    sourceText: entry.sourceText
                )
            }

            if var existing = merged[key] {
                // The file is authoritative (§5). A definition this client's
                // config still holds — put back by hand, or never removed because
                // the write that parked it failed — outranks Kytto's held copy,
                // which is stale. Drawing it as off would be a lie about the file,
                // and the held bytes are not this client's definition any more.
                if let inFile = existing.definitionsByClient[entry.clientID], !inFile.isBundled,
                   existing.enabledIn[entry.clientID] != nil {
                    continue
                }
                existing.enabledIn[entry.clientID] = .disabled
                // A parked definition is still this client's definition — it is
                // what switching the server back on will put back, byte for byte.
                // Leaving it out of the comparison would call a client identical
                // to the others on the strength of holding nothing.
                if let parkedServer, existing.definitionsByClient[entry.clientID] == nil {
                    existing.definitionsByClient[entry.clientID] =
                        ClientDefinition(from: parkedServer)
                }
                merged[key] = existing
                continue
            }

            guard var server = parkedServer else { continue }
            server.enabledIn[entry.clientID] = .disabled
            server.definitionsByClient[entry.clientID] = ClientDefinition(from: server)
            merged[key] = server
            order.append(key)
        }

        // Fill in `absent` so the web layer can render a full grid without
        // knowing which clients exist.
        let allClientIDs = descriptors.map(\.id)
        let servers = order.compactMap { key -> Server? in
            guard var server = merged[key] else { return nil }
            for id in allClientIDs where server.enabledIn[id] == nil {
                server.enabledIn[id] = .absent
            }
            // Measurements are looked up rather than taken: nothing here spawns
            // anything (§6).
            server.health = metadata[server.id]?.health
            server.lastPassingTools = metadata[server.id]?.knownTools
            server.lastPassingCheckedAt = metadata[server.id]?.lastPassingCheckedAt
            server.tokenWeight = metadata[server.id]?.tokenWeight
            return server
        }

        return DiscoveryResult(
            clients: clients,
            servers: servers.sorted { $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending },
            diagnostics: diagnostics
        )
    }

    /// Reads a parked definition back, in the format of the client it was taken
    /// from. Codex never parks — its servers stay in the file when switched off —
    /// but the store is per-client and nothing else guarantees that stays true.
    private func parkedFields(_ entry: ParkStore.Entry) -> ServerFields? {
        let descriptor = descriptors.first { $0.id == entry.clientID }
        let format = descriptor?.editableServerMap?.format ?? .json

        switch format {
        case .json:
            guard let document = try? JSONDocument.parse(entry.sourceText) else { return nil }
            return (descriptor?.serverSchema ?? .standard).fields(of: document.root)
        case .toml:
            guard let document = try? TOMLDocument.parse(entry.sourceText),
                  let table = document.tables.first(where: { $0.headerSpan != nil })
            else { return nil }
            let envPath = table.path + ["env"]
            return ServerFields(table: table, envTable: document.table(at: envPath))
        }
    }

    // MARK: - Detection

    private func isInstalled(_ descriptor: ClientDescriptor) -> Bool {
        if descriptor.isReadOnly { return true }
        if descriptor.bundleIdentifiers.contains(where: locator.applicationExists(bundleIdentifier:)) {
            return true
        }
        return descriptor.executableNames.contains { locator.executableExists(named: $0, home: home) }
    }

    // MARK: - Reading sources

    private struct FoundServer {
        let name: String
        let server: Server
        let enablement: Enablement
        var fingerprint: String { server.fingerprint }
    }

    private struct SourceOutcome {
        var servers: [FoundServer] = []
        var diagnostics: [Diagnostic] = []
        var sourceExists = false
    }

    private func read(source: ConfigSource, descriptor: ClientDescriptor) -> SourceOutcome {
        switch source {
        case .serverMap(let file, let format, let serversKey, let enablement):
            switch format {
            case .json:
                return readJSONServerMap(
                    file: file, serversKey: serversKey, enablement: enablement, descriptor: descriptor
                )
            case .toml:
                return readTOMLServerMap(
                    file: file, serversKey: serversKey, enablement: enablement, descriptor: descriptor
                )
            }
        case .extensionBundles(let directory, let settingsDirectory, let flagKey):
            return readExtensionBundles(
                directory: directory,
                settingsDirectory: settingsDirectory,
                flagKey: flagKey,
                descriptor: descriptor
            )
        case .bundledPackages(let root, let manifestName, let serversKey):
            return readBundledPackages(
                root: root, manifestName: manifestName, serversKey: serversKey, descriptor: descriptor
            )
        case .registeredPlugins(let registry):
            return readRegisteredPlugins(registry, descriptor: descriptor)
        case .readOnlyAutoServerMap(let file):
            return readAutoServerMap(file: file, descriptor: descriptor)
        case .scopedJSONServerMap(let file, let scopePath, let serversKey):
            return readScopedJSONServerMap(
                file: file,
                scopePath: scopePath,
                serversKey: serversKey,
                descriptor: descriptor
            )
        }
    }

    private func readRegisteredPlugins(_ registry: PluginRegistrySource, descriptor: ClientDescriptor) -> SourceOutcome {
        var outcome = SourceOutcome()
        let registrationURL: URL
        if case .codex(let config, _) = registry {
            registrationURL = resolver.resolveServerMap(config, for: .codex)
        } else {
            registrationURL = registry.registrationFile.resolve(home: home)
        }
        outcome.sourceExists = FileManager.default.fileExists(atPath: registrationURL.path)
        let installations = PluginInstallations.read(registry, home: home, codexConfig: registrationURL, text: readTracked, json: { try? parseJSON($1, at: $0) }, toml: { try? parseTOML($1, at: $0) })
        func warn(_ message: String) {
            outcome.diagnostics.append(Diagnostic(severity: .warning, clientID: descriptor.id, pathDisplay: registry.registrationFile.displayString(), message: message))
        }
        installations.warnings.forEach(warn)

        for installation in installations.packages {
            var definitions: [String: (fields: ServerFields, source: String)] = [:]
            func readMap(_ node: JSONNode, document: JSONDocument) {
                for member in node.members ?? [] where member.value.members != nil {
                    definitions[member.key] = (ServerFields(node: member.value), document.slice(member.value.span))
                }
            }
            func readFile(_ url: URL) {
                guard let source = readTracked(url) else { return }
                guard let document = try? parseJSON(source, at: url) else {
                    warn("An active plugin's declared MCP configuration could not be parsed and was skipped.")
                    return
                }
                readMap(document.root["mcpServers"] ?? document.root, document: document)
            }
            // Root .mcp.json plus explicitly declared paths/maps only. Nested
            // fixtures, payloads and other versions are never inspected.
            if let file = PluginInstallations.containedFile("./.mcp.json", root: installation.root) { readFile(file) }
            if let manifest = installation.manifest, let components = manifest.root["mcpServers"] {
                let shapes = components.elements ?? [components]
                for shape in shapes {
                    if let path = shape.stringValue {
                        guard let url = PluginInstallations.containedFile(path, root: installation.root) else {
                            warn("A plugin declares an unsupported or external MCP component. Kytto reads only JSON files contained in the registered plugin directory.")
                            continue
                        }
                        readFile(url)
                    } else if shape.members != nil {
                        readMap(shape["mcpServers"] ?? shape, document: manifest)
                    }
                }
            }

            for key in definitions.keys.sorted() {
                guard let definition = definitions[key] else { continue }
                let name = installation.clientID == .claudeCode ? "plugin:\(installation.name):\(key)" : key
                var server = definition.fields.makeServer(name: name, origin: .plugin(clientID: installation.clientID, pluginID: installation.pluginID, displayName: installation.displayName, version: installation.version), isBundled: true, sourceText: definition.source)
                let root = installation.root.path(percentEncoded: false)
                let rootVariable = installation.clientID == .claudeCode ? "CLAUDE_PLUGIN_ROOT" : "CODEX_PLUGIN_ROOT"
                server.placeholders[rootVariable] = root
                server.launchEnvironment[rootVariable] = root
                if installation.clientID == .claudeCode {
                    let dataID = installation.pluginID.map { character in
                        character.isASCII && (character.isLetter || character.isNumber || character == "_" || character == "-") ? character : "-"
                    }
                    let dataPath = home.appending(path: ".claude/plugins/data").appending(path: String(dataID)).path
                    server.placeholders["CLAUDE_PLUGIN_DATA"] = dataPath
                    server.launchEnvironment["CLAUDE_PLUGIN_DATA"] = dataPath
                    if let project = installation.projectPath { server.placeholders["CLAUDE_PROJECT_DIR"] = project }
                }
                // A registered plugin root supplies the missing relative launch
                // context. A cwd inside that root is kept native and never copied.
                let cwd = server.expandingKnownPlaceholders(definition.fields.workingDirectory ?? ".")
                if cwd.hasPrefix("/") {
                    server.workingDirectory = URL(filePath: cwd).standardizedFileURL.path
                } else if !cwd.contains("${"), !cwd.contains("\\") {
                    let resolved = installation.root.appending(path: cwd).standardizedFileURL
                    if resolved.resolvingSymlinksInPath().path == installation.root.resolvingSymlinksInPath().path || resolved.resolvingSymlinksInPath().path.hasPrefix(installation.root.resolvingSymlinksInPath().path + "/") {
                        server.workingDirectory = resolved.path
                    } else {
                        warn("A plugin's relative working directory escapes its installation. Kytto skipped that server.")
                        continue
                    }
                } else {
                    warn("A plugin's working directory needs a substitution Kytto cannot establish. Kytto skipped that server.")
                    continue
                }
                outcome.servers.append(FoundServer(name: name, server: server, enablement: .enabled))
            }
        }
        return outcome
    }

    /// Recognizes the small set of configuration adapters Kytto has actually
    /// tested. An unknown or ambiguous document is reported and remains
    /// untouched instead of being guessed from its filename.
    private func readAutoServerMap(file: PlatformPath, descriptor: ClientDescriptor) -> SourceOutcome {
        var outcome = SourceOutcome()
        let url = resolver.resolve(file)
        guard let source = readTracked(url) else { return outcome }
        outcome.sourceExists = true

        if let document = try? parseJSON(source, at: url) {
            let keys = ["mcpServers", "servers"].filter { document.root[$0]?.members != nil }
            guard keys.count == 1, let key = keys.first else {
                outcome.diagnostics.append(unknownAdapterDiagnostic(file: file, descriptor: descriptor, ambiguous: keys.count > 1))
                return outcome
            }
            return readJSONServerMap(
                file: file,
                serversKey: key,
                enablement: .presence,
                descriptor: descriptor
            )
        }

        if let document = try? parseTOML(source, at: url) {
            let keys = ["mcp_servers", "mcpServers", "servers"].filter { key in
                document.table(at: [key]) != nil || !document.serverNames(under: key).isEmpty
            }
            guard keys.count == 1, let key = keys.first else {
                outcome.diagnostics.append(unknownAdapterDiagnostic(file: file, descriptor: descriptor, ambiguous: keys.count > 1))
                return outcome
            }
            return readTOMLServerMap(
                file: file,
                serversKey: key,
                enablement: .presence,
                descriptor: descriptor
            )
        }

        outcome.diagnostics.append(
            Diagnostic(
                severity: .error,
                clientID: descriptor.id,
                pathDisplay: file.displayString(),
                message: "Could not recognize this custom source as JSON, JSONC or TOML. Kytto did not change it."
            )
        )
        return outcome
    }

    /// Reads one project map from Claude Code's shared `projects` object. Scope
    /// descriptors are read-only and have their own dynamic client id, so a
    /// global entry and a project entry never silently overwrite one another in
    /// the normalized matrix.
    private func readScopedJSONServerMap(
        file: PlatformPath,
        scopePath: String,
        serversKey: String,
        descriptor: ClientDescriptor
    ) -> SourceOutcome {
        var outcome = SourceOutcome()
        let url = resolver.resolve(file)
        guard let source = readTracked(url) else { return outcome }
        outcome.sourceExists = true

        let document: JSONDocument
        do {
            document = try parseJSON(source, at: url)
        } catch {
            outcome.diagnostics.append(unreadable(error, file: file, descriptor: descriptor))
            return outcome
        }

        guard let project = document.root["projects"]?.members?.first(where: { $0.key == scopePath })?.value,
              let map = project[serversKey],
              let members = map.members
        else { return outcome }

        for member in members {
            guard member.value.members != nil else {
                outcome.diagnostics.append(
                    Diagnostic(
                        severity: .warning,
                        clientID: descriptor.id,
                        pathDisplay: file.displayString(),
                        message: "Skipped \"\(member.key)\" in \(scopePath): expected an object."
                    )
                )
                continue
            }
            let server = ServerFields(node: member.value).makeServer(
                name: member.key,
                origin: .configFile(descriptor.id),
                isBundled: false,
                sourceText: document.slice(member.value.span)
            )
            outcome.servers.append(
                FoundServer(name: member.key, server: server, enablement: .enabled)
            )
        }
        return outcome
    }

    private func unknownAdapterDiagnostic(
        file: PlatformPath,
        descriptor: ClientDescriptor,
        ambiguous: Bool
    ) -> Diagnostic {
        Diagnostic(
            severity: .warning,
            clientID: descriptor.id,
            pathDisplay: file.displayString(),
            message: ambiguous
                ? "This custom source contains more than one known MCP server map. Choose a less ambiguous document; Kytto did not change it."
                : "No supported top-level MCP server map was found. Expected mcpServers, servers or mcp_servers; Kytto did not change it."
        )
    }

    /// A file Kytto could not parse is one it will not write to, and saying so is
    /// more use than an empty column.
    private func unreadable(
        _ error: any Error,
        file: PlatformPath,
        descriptor: ClientDescriptor
    ) -> Diagnostic {
        Diagnostic(
            severity: .error,
            clientID: descriptor.id,
            pathDisplay: resolver.displayServerMap(file, for: descriptor.id),
            message: descriptor.isReadOnly
                ? "Could not read this custom source: \(error). Kytto did not change it."
                : "Could not read this config: \(error). Kytto will not write to it."
        )
    }

    private func readJSONServerMap(
        file: PlatformPath,
        serversKey: String,
        enablement: EnablementStrategy,
        descriptor: ClientDescriptor
    ) -> SourceOutcome {
        var outcome = SourceOutcome()
        let url = resolver.resolveServerMap(file, for: descriptor.id)
        // Read (and so track) the deny file whether or not the config exists:
        // the first server switched on in a client that has never been run
        // creates the config and edits the deny file in one transaction, and
        // that edit is refused unless Kytto has read the file it changes.
        let denied = deniedNames(for: enablement)
        guard let source = readTracked(url) else { return outcome }
        outcome.sourceExists = true

        let document: JSONDocument
        do {
            document = try parseJSON(source, at: url)
        } catch {
            outcome.diagnostics.append(unreadable(error, file: file, descriptor: descriptor))
            return outcome
        }

        // Only the top-level servers key. For Claude Code that deliberately skips
        // `projects.<path>.mcpServers`, which is project scope and out of v1 (§4).
        guard (document.root.members ?? []).filter({ $0.key == serversKey }).count <= 1 else {
            outcome.diagnostics.append(
                Diagnostic(
                    severity: .error,
                    clientID: descriptor.id,
                    pathDisplay: file.displayString(),
                    message: "Skipped servers: the top-level \"\(serversKey)\" key appears more than once, so the effective configuration is ambiguous."
                )
            )
            return outcome
        }
        guard document.root[serversKey]?.members != nil else { return outcome }
        let schema = descriptor.serverSchema
        let nested: JSONNode?
        let entries: [(path: [String], member: JSONMember)]
        do {
            nested = try document.nestedServerMap(under: serversKey, schema: schema)
            entries = try document.serverEntries(under: serversKey, schema: schema)
        } catch {
            outcome.diagnostics.append(
                Diagnostic(
                    severity: .error,
                    clientID: descriptor.id,
                    pathDisplay: file.displayString(),
                    message: "Skipped servers: \(error.localizedDescription)"
                )
            )
            return outcome
        }
        if let nested, nested["type"] == nil, nested["enabled"]?.boolValue != nil {
            // Written by Kytto 1.0.9.7 and earlier, which took the map for a server.
            outcome.diagnostics.append(
                Diagnostic(
                    severity: .warning,
                    clientID: descriptor.id,
                    pathDisplay: file.displayString(),
                    message: "\(descriptor.displayName) ignores every server in \(serversKey).servers because the map itself contains \"enabled\". Remove that line to load them again."
                )
            )
        }
        let permissionDeny = permissionDenyRules(for: descriptor.toolSwitch)
        let nestedNames = Set(nested?.keys ?? [])

        for (path, member) in entries {
            if nested != nil, path.count == 2, nestedNames.contains(member.key) {
                outcome.diagnostics.append(
                    Diagnostic(
                        severity: .warning,
                        clientID: descriptor.id,
                        pathDisplay: file.displayString(),
                        message: "\"\(member.key)\" is defined twice. \(descriptor.displayName) uses the one in \(serversKey).servers; Kytto will not edit either until one is removed."
                    )
                )
                continue
            }
            // Already explained above, and not an entry.
            if path.count > 2, member.key == "enabled", member.value.boolValue != nil { continue }
            guard member.value.members != nil else {
                outcome.diagnostics.append(
                    Diagnostic(
                        severity: .warning,
                        clientID: descriptor.id,
                        pathDisplay: file.displayString(),
                        message: "Skipped \"\(member.key)\": expected an object."
                    )
                )
                continue
            }
            var server = descriptor.serverSchema.fields(of: member.value).makeServer(
                name: member.key,
                origin: .configFile(descriptor.id),
                isBundled: false,
                sourceText: document.slice(member.value.span)
            )
            let toolFilter: ToolFilter? = switch descriptor.toolSwitch {
            case .entryLists(let deny, let allow)?:
                ToolSwitch.entryFilter(deny: deny, allow: allow, in: member.value)
            case .prefixedToolMap(let key)?:
                ToolSwitch.mapFilter(document.root[key], serverKey: member.key)
            case .permissionRules?:
                ToolSwitch.permissionFilter(permissionDeny, serverKey: member.key)
            case nil:
                nil
            }
            if let toolFilter, !toolFilter.isEmpty { server.toolFilters[descriptor.id] = toolFilter }
            // A flag on the entry itself (Antigravity's `disabled`, OpenCode's
            // `enabled`); absent means on, as it does for Codex.
            let flagSaysOff = enablement.inlineFlag.map { schema.inlineFlag(at: path, default: $0) }.map { flag in
                member.value[flag.key]?.boolValue.map { $0 != flag.onValue } ?? false
            } ?? false
            outcome.servers.append(
                FoundServer(
                    name: member.key,
                    server: server,
                    enablement: flagSaysOff || denied.contains(Server.identity(for: member.key)) ? .disabled : .enabled
                )
            )
        }
        return outcome
    }

    /// Codex. One table per server, its environment in a sub-table, and an
    /// `enabled` boolean on the server's own table rather than in a file
    /// somewhere else — the only client of the five whose off switch is local.
    private func readTOMLServerMap(
        file: PlatformPath,
        serversKey: String,
        enablement: EnablementStrategy,
        descriptor: ClientDescriptor
    ) -> SourceOutcome {
        var outcome = SourceOutcome()
        let url = resolver.resolveServerMap(file, for: descriptor.id)
        guard let source = readTracked(url) else { return outcome }
        outcome.sourceExists = true

        let document: TOMLDocument
        do {
            document = try parseTOML(source, at: url)
        } catch {
            outcome.diagnostics.append(unreadable(error, file: file, descriptor: descriptor))
            return outcome
        }

        let flagKey: String? = if case .inlineFlag(let key) = enablement { key } else { nil }
        let inlinePairs = document.table(at: [serversKey])?.pairs ?? []

        for name in document.serverNames(under: serversKey) {
            guard let table = document.table(at: [serversKey, name]) else {
                let matches = inlinePairs.filter { $0.name == name && $0.value.inlinePairs != nil }
                guard matches.count == 1, let pair = matches.first else {
                    outcome.diagnostics.append(
                        Diagnostic(
                            severity: .error,
                            clientID: descriptor.id,
                            pathDisplay: file.displayString(),
                            message: "Skipped \"\(name)\": its inline definition is duplicated or ambiguous."
                        )
                    )
                    continue
                }
                let fields = ServerFields(inlineValue: pair.value)
                let server = fields.makeServer(
                    name: name,
                    origin: .configFile(descriptor.id),
                    isBundled: false,
                    sourceText: document.slice(pair.span)
                )
                let isEnabled = flagKey.flatMap { key in
                    pair.value.inlinePairs?.first { $0.name == key }?.value.boolValue
                } ?? true
                outcome.servers.append(
                    FoundServer(name: name, server: server, enablement: isEnabled ? .enabled : .disabled)
                )
                outcome.diagnostics.append(
                    Diagnostic(
                        severity: .warning,
                        clientID: descriptor.id,
                        pathDisplay: file.displayString(),
                        message: """
                        "\(name)" is written as an inline table. Kytto can rotate an existing \
                        environment secret in place, but other edits remain disabled.
                        """
                    )
                )
                continue
            }

            let envTable = document.table(at: [serversKey, name, "env"])
            let fields = ServerFields(table: table, envTable: envTable)
            var server = fields.makeServer(
                name: name,
                origin: .configFile(descriptor.id),
                isBundled: false,
                sourceText: document.serverDefinitionText(name, under: serversKey) ?? ""
            )

            if case .entryLists(let deny, let allow)? = descriptor.toolSwitch {
                let filter = ToolSwitch.entryFilter(deny: deny, allow: allow, in: table)
                if !filter.isEmpty { server.toolFilters[descriptor.id] = filter }
            }

            // Absent means on. That is Codex's rule, not a guess: `codex mcp list`
            // reports a server with no `enabled` key as enabled.
            let isEnabled = flagKey.flatMap { table.value($0)?.boolValue } ?? true
            outcome.servers.append(
                FoundServer(name: name, server: server, enablement: isEnabled ? .enabled : .disabled)
            )
        }
        return outcome
    }

    /// Servers that arrive inside an installed package rather than being
    /// configured by anyone — Codex plugins.
    ///
    /// Read-only on purpose. The tree is a cache the client repopulates, so a
    /// write here would be undone without warning, and the row is marked bundled
    /// so the matrix refuses to copy it into another client for the same reason
    /// Claude Desktop extensions are refused.
    private func readBundledPackages(
        root: PlatformPath,
        manifestName: String,
        serversKey: String,
        descriptor: ClientDescriptor
    ) -> SourceOutcome {
        var outcome = SourceOutcome()
        let directory = root.resolve(home: home)
        guard FileManager.default.fileExists(atPath: directory.path) else { return outcome }
        outcome.sourceExists = true

        for manifestURL in Self.bundledManifestURLs(root: directory, manifestName: manifestName) {
            guard let text = files.file(at: manifestURL)?.text,
                  let document = try? JSONDocument.parse(text),
                  let members = document.root[serversKey]?.members
            else { continue }

            for member in members where member.value.members != nil {
                let server = ServerFields(node: member.value).makeServer(
                    name: member.key,
                    origin: .configFile(descriptor.id),
                    isBundled: true,
                    sourceText: document.slice(member.value.span)
                )
                outcome.servers.append(
                    FoundServer(name: member.key, server: server, enablement: .enabled)
                )
            }
        }
        return outcome
    }

    /// Finds package manifests without walking through the payload of a package
    /// after its manifest has been found. Codex plugin caches can contain entire
    /// runtimes and `node_modules` trees; inspecting all of those files made every
    /// otherwise-small discovery pass proportional to the cache's byte size.
    static func bundledManifestURLs(root: URL, manifestName: String) -> [URL] {
        var pending = [root]
        var manifests: [URL] = []

        while let directory = pending.popLast() {
            let manifest = directory.appending(path: manifestName)
            if let values = try? manifest.resourceValues(forKeys: [.isRegularFileKey]),
               values.isRegularFile == true {
                manifests.append(manifest)
                // A manifest marks the root of one installed package. Anything
                // below it is that package's implementation, not another package
                // Kytto should recursively inspect.
                continue
            }

            guard let entries = try? FileManager.default.contentsOfDirectory(
                at: directory,
                includingPropertiesForKeys: [.isDirectoryKey, .isSymbolicLinkKey]
            ) else { continue }

            for entry in entries {
                guard let values = try? entry.resourceValues(
                    forKeys: [.isDirectoryKey, .isSymbolicLinkKey]
                ), values.isDirectory == true, values.isSymbolicLink != true
                else { continue }
                pending.append(entry)
            }
        }

        return manifests.sorted { $0.path < $1.path }
    }

    /// Names switched off in a separate settings file, normalized for comparison.
    /// Claude Code's permission deny rules, read (and so tracked) from the
    /// settings file a tool switch writes to.
    private func permissionDenyRules(for toolSwitch: ToolSwitch?) -> [String] {
        guard case .permissionRules(let file, let path)? = toolSwitch else { return [] }
        let url = file.resolve(home: home)
        guard let source = readTracked(url),
              let document = try? parseJSON(source, at: url)
        else { return [] }
        return document.value(at: path)?.elements?.compactMap(\.stringValue) ?? []
    }

    private func deniedNames(for enablement: EnablementStrategy) -> Set<String> {
        guard case .denyList(let file, let key, let nameField) = enablement else { return [] }
        let url = file.resolve(home: home)
        guard let source = readTracked(url),
              let document = try? parseJSON(source, at: url),
              let list = document.root[key]?.elements
        else { return [] }

        return Set(
            list.compactMap { entry -> String? in
                // Tolerate both `[{serverName: "x"}]` and a plain `["x"]`.
                let name = entry[nameField]?.stringValue ?? entry.stringValue
                return name.map(Server.identity(for:))
            }
        )
    }

    private func readExtensionBundles(
        directory: PlatformPath,
        settingsDirectory: PlatformPath,
        flagKey: String,
        descriptor: ClientDescriptor
    ) -> SourceOutcome {
        var outcome = SourceOutcome()
        let root = directory.resolve(home: home)
        let settingsRoot = settingsDirectory.resolve(home: home)

        guard let entries = try? FileManager.default.contentsOfDirectory(
            at: root,
            includingPropertiesForKeys: [.isDirectoryKey],
            options: [.skipsHiddenFiles]
        ) else { return outcome }
        outcome.sourceExists = true

        for entry in entries.sorted(by: { $0.lastPathComponent < $1.lastPathComponent }) {
            let manifestURL = entry.appending(path: "manifest.json")
            guard FileManager.default.fileExists(atPath: manifestURL.path) else { continue }

            let manifest: JSONDocument
            do {
                guard let text = files.file(at: manifestURL)?.text else { throw CocoaError(.fileReadUnknown) }
                manifest = try parseJSON(text, at: manifestURL)
            } catch {
                outcome.diagnostics.append(
                    Diagnostic(
                        severity: .warning,
                        clientID: descriptor.id,
                        pathDisplay: directory.displayString() + "/" + entry.lastPathComponent,
                        message: "Could not read this extension's manifest: \(error)"
                    )
                )
                continue
            }

            let bundleID = entry.lastPathComponent
            let name = manifest.root["display_name"]?.stringValue
                ?? manifest.root["name"]?.stringValue
                ?? bundleID

            // Extensions describe their process under `server.mcp_config`.
            guard let config = manifest.root.value(at: ["server", "mcp_config"]) else { continue }
            var server = ServerFields(node: config).makeServer(
                name: name,
                origin: .claudeDesktopExtension(bundleID: bundleID),
                isBundled: true,
                sourceText: manifest.slice(config.span)
            )

            // Absent settings file means the extension has never been toggled,
            // which Claude Desktop treats as on.
            let settingsURL = settingsRoot.appending(path: "\(bundleID).json")
            let settings = readTracked(settingsURL).flatMap { try? JSONDocument.parse($0) }
            let isEnabled = settings?.root[flagKey]?.boolValue ?? true

            // What Claude Desktop would substitute before running this. The
            // trailing slash goes: manifests write `${__dirname}/server/index.js`,
            // and keeping it would produce a doubled separator.
            var placeholders = [
                "__dirname": entry.standardizedFileURL.path(percentEncoded: false)
                    .replacingOccurrences(of: "/+$", with: "", options: .regularExpression),
            ]
            for member in settings?.root["userConfig"]?.members ?? [] {
                let value = member.value.stringValue
                    ?? member.value.elements?.compactMap(\.stringValue).joined(separator: " ")
                if let value { placeholders["user_config.\(member.key)"] = value }
            }
            server.placeholders = placeholders

            outcome.servers.append(
                FoundServer(name: name, server: server, enablement: isEnabled ? .enabled : .disabled)
            )
        }
        return outcome
    }
}
