import Foundation
import KyttoCore

/// What crosses the IPC boundary.
///
/// Deliberately not the core model. Two rules are enforced here rather than
/// hoped for at every call site:
///
/// 1. Secret values never leave the native side. `env` becomes keys plus a
///    `hasValue` flag — the value itself stays in Swift until M5 injects it at
///    spawn time (§6).
/// 2. The web layer receives display strings and opaque ids, never a path it has
///    to interpret. Separators, `~` and `%APPDATA%` are native concerns (§3.2).

struct AppInfoDTO: Encodable {
    let version: String
    let build: String
    /// The web branches on capabilities, never on the name of the OS (§3.2).
    let capabilities: [String]
    /// Present so the UI can say "Kytto for macOS" — not for branching.
    let platformDisplayName: String
    /// What this platform calls the credential store Kytto keeps its copy in.
    ///
    /// The secrets screen has to name it — "Keep a copy in …" is meaningless
    /// otherwise — and the web layer is shared, so the name is reported rather
    /// than written into the page (§3.2). Display only, like
    /// `platformDisplayName`; nothing branches on it.
    let secretStoreDisplayName: String
}

struct UpdateCheckDTO: Encodable {
    enum Status: String, Encodable {
        case updateAvailable
        case upToDate
        case skipped
    }

    let status: Status
    let currentVersion: String
    let latestVersion: String?
    let checkedAt: Double?
    let releaseNotesURL: String?
    let sha256: String?
}

struct UpdateProgressDTO: Encodable {
    let phase: String
    let completedBytes: Int64
    let totalBytes: Int64?
    let fraction: Double?
    let message: String

    init(_ progress: UpdateProgress) {
        phase = progress.phase.rawValue
        completedBytes = progress.completedBytes
        totalBytes = progress.totalBytes
        fraction = progress.fraction
        message = progress.message
    }
}

struct UpdateStageDTO: Encodable {
    let token: String
    let version: String
    let byteCount: Int64
    let sha256: String
    let status: String

    init(_ stage: StagedUpdate) {
        token = stage.token
        version = stage.version
        byteCount = stage.byteCount
        sha256 = stage.sha256
        status = "verified"
    }
}

struct UpdateInstallDTO: Encodable {
    let version: String
    let relaunched: Bool
    let status: String

    init(_ result: InstalledUpdate) {
        version = result.version
        relaunched = result.relaunched
        status = result.relaunched ? "installedAndRelaunching" : "installed"
    }
}

struct ClientDTO: Encodable {
    enum State: String, Encodable {
        /// Installed, and its config exists.
        case ready
        /// Installed, but it has never configured MCP.
        case noConfig
        /// Config left behind by an uninstalled client.
        case orphanedConfig
        case notInstalled
    }

    let id: String
    let displayName: String
    /// A shorter name for surfaces that carry the client's identity some other
    /// way — the sidebar row under its icon and section heading. Null when the
    /// display name is already the short one.
    let shortName: String?
    let iconAsset: String
    let state: State
    let configPathDisplay: String
    let configFormatDisplay: String
    let offSwitchSummary: String
    let serverCount: Int
    let schemaQuirks: String
    let isReadOnly: Bool
    /// A project file in a folder the user chose (roadmap §12).
    let isRepositoryFile: Bool
    /// `{ mode: "deferred" | "all" | "unknown", note }` — whether this client
    /// sends every tool definition up front (roadmap §16).
    let toolLoading: ToolLoadingDTO
    let configurationScope: String
    let scopeLabel: String
    /// How many tools this client hands its model, against its cap if it has one.
    let toolBudget: ClientToolBudgetDTO
    /// What switching a single tool off writes in this client, or null when
    /// only Gateway mode can hide its tools (§7.11).
    let toolSwitchSummary: String?
    /// Whether Gateway mode can write this client's entries. False for a client
    /// whose entry shape the migration does not model (OpenCode), so the page
    /// does not offer an action that can only fail.
    let supportsGateway: Bool
    /// Whether Kytto can quit and reopen this client's app to apply pending
    /// changes (Restart now, §7.1). False for terminal clients and read-only
    /// sources; those keep "I restarted".
    let canRestart: Bool
    /// What Restart now does not reach — sessions of the client's command line
    /// launcher — for the confirmation. Null when there is nothing to add.
    let restartCaveat: String?

    init(_ client: DiscoveredClient, toolBudget: ClientToolBudget) {
        id = client.id.rawValue
        displayName = client.displayName
        shortName = client.shortName
        iconAsset = client.iconAsset
        state = switch (client.isInstalled, client.configExists) {
        case (true, true): .ready
        case (true, false): .noConfig
        case (false, true): .orphanedConfig
        case (false, false): .notInstalled
        }
        configPathDisplay = client.configPathDisplay
        configFormatDisplay = client.configFormatDisplay
        offSwitchSummary = client.offSwitchSummary
        serverCount = client.serverCount
        schemaQuirks = client.schemaQuirks
        isReadOnly = client.isReadOnly
        isRepositoryFile = client.isRepositoryFile
        // Built-ins only: a read-only scope of a client inherits nothing here,
        // and an unknown answer is shown as unknown.
        let loading = client.isReadOnly ? ToolLoading.unknown : (ClientRegistry.descriptorIfKnown(for: client.id)?.toolLoading ?? .unknown)
        toolLoading = ToolLoadingDTO(mode: loading.mode, note: loading.note)
        configurationScope = client.configurationScope.rawValue
        scopeLabel = client.scopeLabel
        self.toolBudget = ClientToolBudgetDTO(toolBudget)
        let descriptor = client.isReadOnly ? nil : ClientRegistry.descriptorIfKnown(for: client.id)
        toolSwitchSummary = descriptor?.toolSwitch?.summary
        supportsGateway = descriptor.map { $0.editableServerMap != nil && $0.serverSchema.shape == .mcpServers } ?? false
        // Discovery has already asked LaunchServices whether the app is there.
        canRestart = client.isInstalled && descriptor?.restartsWithApp == true
        restartCaveat = canRestart ? descriptor?.restartCaveat : nil
    }
}

struct ToolLoadingDTO: Encodable {
    let mode: String
    let note: String?
}

/// A count and a verdict. Server ids name what was not counted; no tool list
/// crosses here — the server's own `health.tools` already carries those.
struct ClientToolBudgetDTO: Encodable {
    let toolCount: Int
    let maskedToolCount: Int
    let unmeasuredServerIDs: [String]
    let limit: Int?
    /// `ok` | `near` | `over`, or null when the client has no known cap.
    let state: String?
    let pastLimitSummary: String?

    init(_ budget: ClientToolBudget) {
        toolCount = budget.toolCount
        maskedToolCount = budget.maskedToolCount
        unmeasuredServerIDs = budget.unmeasuredServerIDs
        limit = budget.limit?.maxTools
        state = budget.state?.rawValue
        pastLimitSummary = budget.limit?.pastLimitSummary
    }
}

struct EnvEntryDTO: Encodable {
    let key: String
    /// Whether a value is set. The value itself is never sent.
    let hasValue: Bool

    nonisolated init(key: String, hasValue: Bool) {
        self.key = key
        self.hasValue = hasValue
    }
}

struct ToolSummaryDTO: Encodable {
    struct AnnotationsDTO: Encodable {
        let readOnlyHint: Bool?
        let destructiveHint: Bool?
        let idempotentHint: Bool?
        let openWorldHint: Bool?

        nonisolated init(_ annotations: ToolAnnotations) {
            readOnlyHint = annotations.readOnlyHint
            destructiveHint = annotations.destructiveHint
            idempotentHint = annotations.idempotentHint
            openWorldHint = annotations.openWorldHint
        }
    }

    let name: String
    let description: String?
    let inputSchemaJSON: String?
    let annotations: AnnotationsDTO?
    /// What this tool alone costs in context (§7.4). Null when the server was
    /// checked by a build that did not measure per tool.
    let tokenCount: Int?

    nonisolated init(_ tool: ToolSummary) {
        name = tool.name
        description = tool.description
        inputSchemaJSON = tool.inputSchemaJSON
        annotations = tool.annotations.map(AnnotationsDTO.init)
        tokenCount = tool.tokenCount
    }
}

struct HealthDTO: Encodable {
    let status: String
    let checkedAt: Double
    let toolCount: Int?
    let tools: [ToolSummaryDTO]
    let message: String?
    /// Where the server asked the user to sign in, for display beside the
    /// `needsAuthorization` status. Opening it goes through
    /// `health.openAuthorization`, which validates and opens the *recorded*
    /// URL — the web layer never sends one back.
    let authorizationURL: String?
    /// The server's own output, exactly as it wrote it (§6).
    let stderr: String?
    let durationSeconds: Double
    let serverName: String?
    let serverVersion: String?
    let protocolVersion: String?
    let capabilityNames: [String]
    let promptCount: Int?
    let resourceCount: Int?
    let inspectionNotes: [String]
    let resolvedCommand: String?
    let environmentSource: String?

    nonisolated init(_ health: HealthResult) {
        status = health.status.rawValue
        checkedAt = health.checkedAt.timeIntervalSince1970
        toolCount = health.toolCount
        tools = health.tools.map(ToolSummaryDTO.init)
        // Rendered from the structured failure at this boundary, so improved
        // wording reaches results that are already on disk. The stored string
        // only answers for records older than `failure`.
        message = health.currentMessage
        authorizationURL = health.authorizationURL
        stderr = health.stderr
        durationSeconds = health.durationSeconds
        serverName = health.serverName
        serverVersion = health.serverVersion
        protocolVersion = health.protocolVersion
        capabilityNames = health.capabilityNames ?? []
        promptCount = health.promptCount
        resourceCount = health.resourceCount
        inspectionNotes = health.inspectionNotes ?? []
        resolvedCommand = health.resolvedCommand
        environmentSource = health.environmentSource
    }
}

struct TokenWeightDTO: Encodable {
    let estimate: Int
    /// The vocabulary or heuristic behind the number, so the UI labels it
    /// honestly rather than always calling it an estimate (§7.4).
    let method: String
    /// False only when the rank table was unavailable and the old character
    /// heuristic answered instead.
    let isMeasured: Bool
    let measuredAt: Double
    let percentOfContext: Double
    let referenceContextWindow: Int

    nonisolated init(_ weight: TokenWeight) {
        estimate = weight.estimate
        method = weight.method
        isMeasured = weight.isMeasured
        measuredAt = weight.measuredAt.timeIntervalSince1970
        percentOfContext = weight.percentOfContext
        referenceContextWindow = TokenWeight.referenceContextWindow
    }
}

struct MCPProvenanceDTO: Encodable {
    let sourceKind: String
    let packageName: String?
    let sourceURL: String?
    let installedVersion: String?
    let latestVersion: String?
    let latestCheckedAt: Double?
    let confidence: String
    let maintenanceState: String

    nonisolated init(_ server: Server, provenance: MCPProvenance? = nil) {
        let resolvedProvenance = provenance ?? MCPProvenanceResolver.identify(server: server)
        // Shown: the package's own version when known, else what the server
        // reports. Compared with the registry: the package's own version only.
        let reportedVersion = resolvedProvenance.installedVersion ?? server.health?.serverVersion
        sourceKind = resolvedProvenance.kind.rawValue
        packageName = resolvedProvenance.packageName
        sourceURL = resolvedProvenance.sourceURL
        installedVersion = reportedVersion
        latestVersion = resolvedProvenance.latestVersion
        latestCheckedAt = resolvedProvenance.latestCheckedAt?.timeIntervalSince1970
        confidence = resolvedProvenance.confidence
        maintenanceState = MCPProvenanceResolver.maintenanceState(
            health: server.health,
            provenance: resolvedProvenance
        ).rawValue
    }
}

struct ServerDTO: Encodable {
    let id: String
    let name: String
    let transport: String
    let commandSummary: String
    let command: String?
    let args: [String]
    let env: [EnvEntryDTO]
    let url: String?
    /// Client id → "enabled" | "disabled" | "absent".
    let enabledIn: [String: String]
    let originKind: String
    let isBundled: Bool
    /// The fact, not the path: the UI needs to know that copying this definition
    /// somewhere else may not start, and does not need to see what it is made of.
    let hasRelativePath: Bool
    let health: HealthDTO?
    let tokenWeight: TokenWeightDTO?
    /// cl100k tokens for the names of the tools last seen — what a client that
    /// defers definitions still sends up front. Null before a passing check.
    let toolNameTokens: Int?
    let provenance: MCPProvenanceDTO
    let source: ServerSourceDTO
    /// Client id → the known tools that client's own files switch off (§7.11).
    let toolsOff: [String: [String]]
    /// Client id → tool → the broader rule keeping it off, which a switch for
    /// that one tool cannot undo.
    let lockedTools: [String: [String: String]]
    /// The last package safety check the user asked for, while it still
    /// describes what this server launches; null otherwise (§7.10).
    let packageSafety: PackageSafetyDTO?

    nonisolated init(_ server: Server, provenance: MCPProvenance? = nil, packageSafety report: PackageSafetyReport? = nil) {
        packageSafety = PackageSafety.launch(of: server).flatMap { launch in
            report.flatMap { $0.describes(launch) ? PackageSafetyDTO($0) : nil }
        }
        health = server.health.map(HealthDTO.init)
        tokenWeight = server.tokenWeight.map(TokenWeightDTO.init)
        toolNameTokens = server.knownTools.isEmpty ? nil : TokenWeight.nameTokens(server.knownTools.map(\.name))
        self.provenance = MCPProvenanceDTO(server, provenance: provenance)
        source = ServerSourceDTO(server.origin.provenance)
        id = server.id
        name = server.name
        transport = server.transport.rawValue
        commandSummary = server.commandSummary
        command = server.command
        args = server.args
        env = server.env.map { EnvEntryDTO(key: $0.key, hasValue: $0.hasValue) }
        url = server.url
        enabledIn = Dictionary(
            uniqueKeysWithValues: server.enabledIn.map { ($0.key.rawValue, $0.value.rawValue) }
        )
        originKind = switch server.origin {
        case .configFile: "configFile"
        case .claudeDesktopExtension: "extension"
        case .plugin: "plugin"
        }
        isBundled = server.isBundled
        hasRelativePath = server.hasRelativePath
        // A server can list one tool name twice; the DTO speaks of names.
        var seen = Set<String>()
        let known = server.knownTools.map(\.name).filter { seen.insert($0).inserted }
        toolsOff = Dictionary(uniqueKeysWithValues: server.toolFilters.map { client, filter in
            (client.rawValue, filter.offTools(among: known))
        })
        lockedTools = Dictionary(uniqueKeysWithValues: server.toolFilters.map { client, filter in
            (client.rawValue, filter.lockedTools(among: known))
        })
    }
}

struct ServerSourceDTO: Encodable {
    let kind: String
    let displayName: String
    let version: String?
    let readOnly: Bool

    nonisolated init(_ source: ServerProvenance) {
        kind = source.kind
        displayName = source.displayName
        version = source.version
        readOnly = source.readOnly
    }
}

/// Everything the matrix needs in one payload, so a toggle can update the whole
/// screen from a single reply instead of firing four follow-up commands.
struct StateDTO: Encodable {
    let clients: [ClientDTO]
    let servers: [ServerDTO]
    let diagnostics: [DiagnosticDTO]
    /// Client id → number of changes waiting for that client to restart.
    let pendingRestarts: [String: Int]
    /// Clients for which the pending-restart notice was hidden. The underlying
    /// pending count remains intact until the client is marked restarted.
    let dismissedRestarts: [String]
    let gatewayRoutes: [GatewayRouteDTO]
    let doctorReports: [DoctorServerReportDTO]
    let contractAlerts: [ContractAlertDTO]
    let pendingContractImports: PendingContractImportsDTO
    /// Servers whose clients do not agree on what they run. One entry per server,
    /// only when there is a disagreement.
    let definitions: [String: DefinitionInventory]
    let launchReviews: [LaunchReviews.Alert]
    let launchReviewStorageError: String?
    let drift: [ServerDriftDTO]

    @MainActor
    init(_ model: AppModel) {
        let result = model.current()
        let routes = model.routes()
        clients = result.clients.map { client in
            ClientDTO(client, toolBudget: model.toolBudget(for: client, in: result, routes: routes))
        }
        servers = result.servers.map { server in
            ServerDTO(server, provenance: model.provenance(for: server), packageSafety: model.packageSafetyReport(for: server.id))
        }
        diagnostics = result.diagnostics.map(DiagnosticDTO.init)
        pendingRestarts = Dictionary(
            uniqueKeysWithValues: model.pendingRestarts.map { ($0.key.rawValue, $0.value) }
        )
        dismissedRestarts = model.dismissedRestartClients.map(\.rawValue).sorted()
        gatewayRoutes = routes.map(GatewayRouteDTO.init)
        doctorReports = model.doctorReports().map(DoctorServerReportDTO.init)
        contractAlerts = model.contractAlerts().map(ContractAlertDTO.init)
        pendingContractImports = PendingContractImportsDTO(model)
        definitions = DefinitionInventory.inventories(in: result, folders: model.settings.projectFolders)
        launchReviews = model.launchReviews.alerts
        launchReviewStorageError = model.launchReviews.storageError
        drift = ServerDrift.detect(in: result.servers).map(ServerDriftDTO.init)
    }
}

struct PendingContractImportsDTO: Encodable {
    let entries: [PortablePendingContractSummary]
    let error: String?

    @MainActor init(_ model: AppModel) {
        let pending = model.pendingContractImports()
        entries = pending.entries
        error = pending.error
    }
}

/// One server's copies, as the UI is allowed to see them.
///
/// Commands and argument lists cross because they are already on screen in the
/// matrix. Environment **values** do not, in either direction: a key that two
/// clients set differently is reported by naming the key and saying they differ
/// (§6).
struct ServerDriftDTO: Encodable {
    struct Variant: Encodable {
        let clientIDs: [String]
        let commandSummary: String
        let transport: String
        let url: String?
        let environmentKeys: [String]
        let isBundled: Bool
        let canBeSource: Bool
    }

    let serverID: String
    let serverName: String
    /// `command` | `arguments` | `url` | `transport` | `environmentKeys` |
    /// `environmentValues`. The UI turns these into prose; it does not decide
    /// what counts as a difference.
    let fields: [String]
    let variants: [Variant]
    let unwritableClientIDs: [String]

    init(_ drift: ServerDrift) {
        serverID = drift.serverID
        serverName = drift.serverName
        fields = drift.fields.map(\.rawValue)
        unwritableClientIDs = drift.unwritableClientIDs.map(\.rawValue)
        variants = drift.variants.map { variant in
            let definition = variant.definition
            let command = ([definition.command].compactMap { $0 } + definition.args)
                .joined(separator: " ")
            return Variant(
                clientIDs: variant.clientIDs.map(\.rawValue),
                commandSummary: definition.url ?? command,
                transport: definition.transport.rawValue,
                url: definition.url,
                environmentKeys: definition.environmentKeys,
                isBundled: definition.isBundled,
                canBeSource: variant.canBeSource
            )
        }
    }
}

struct GatewayRouteDTO: Encodable {
    let id: String
    let serverID: String
    let serverName: String
    let clientID: String
    let createdAt: Double
    /// The tools this route lets through, or null when it lets everything
    /// through and keeps forwarding bytes untouched (§7.11).
    let exposedTools: [String]?

    init(_ route: GatewayRoute) {
        id = route.id
        serverID = route.serverID
        serverName = route.serverName
        clientID = route.clientID.rawValue
        createdAt = route.createdAt.timeIntervalSince1970
        exposedTools = route.exposedTools
    }
}

struct GatewayMigrationPreviewDTO: Encodable {
    let routeID: String
    let serverID: String
    let serverName: String
    let clientID: String
    let pathDisplay: String
    let formatDisplay: String
    let directDefinitionPreview: String
    let gatewayDefinitionPreview: String
    let environmentKeys: [String]

    init(_ preview: GatewayMigrationPreview) {
        routeID = preview.routeID
        serverID = preview.serverID
        serverName = preview.serverName
        clientID = preview.clientID.rawValue
        pathDisplay = preview.pathDisplay
        formatDisplay = preview.formatDisplay
        directDefinitionPreview = preview.directDefinitionPreview
        gatewayDefinitionPreview = preview.gatewayDefinitionPreview
        environmentKeys = preview.environmentKeys
    }
}

struct GatewayMigrationResultDTO: Encodable {
    let route: GatewayRouteDTO
    let backupID: String?
    let pathDisplay: String
    /// Environment variables a rebuilt Direct definition is missing.
    let missingEnvironmentKeys: [String]
    let state: StateDTO

    @MainActor
    init(_ result: GatewayMigrationResult, model: AppModel) {
        missingEnvironmentKeys = result.missingEnvironmentKeys
        route = GatewayRouteDTO(result.route)
        backupID = result.backupID
        pathDisplay = result.pathDisplay
        state = StateDTO(model)
    }
}

struct GatewayRestoreAllDTO: Encodable {
    struct Failure: Encodable {
        let serverName: String
        let clientID: String
        let message: String
    }

    struct MissingEnvironment: Encodable {
        let serverName: String
        let clientID: String
        let keys: [String]
    }

    let restoredCount: Int
    let failures: [Failure]
    let missingEnvironment: [MissingEnvironment]
    let state: StateDTO

    @MainActor
    init(_ report: GatewayRestoreAllReport, model: AppModel) {
        restoredCount = report.restored.count
        failures = report.failures.map {
            Failure(serverName: $0.route.serverName, clientID: $0.route.clientID.rawValue, message: $0.message)
        }
        missingEnvironment = report.missingEnvironment.map {
            MissingEnvironment(serverName: $0.route.serverName, clientID: $0.route.clientID.rawValue, keys: $0.keys)
        }
        state = StateDTO(model)
    }
}

struct PackageSafetyDTO: Encodable {
    let packageName: String
    let version: String?
    let advisoryIDs: [String]
    let malware: Bool
    let installScripts: [String]
    let deprecated: String?
    let checkedAt: Double

    nonisolated init(_ report: PackageSafetyReport) {
        packageName = report.packageName
        version = report.version
        advisoryIDs = report.advisories.map(\.id)
        malware = report.advisories.contains(where: \.isMalware)
        installScripts = report.installScripts.keys.sorted()
        deprecated = report.deprecation
        checkedAt = report.checkedAt.timeIntervalSince1970
    }
}

struct ToolSwitchResultDTO: Encodable {
    let serverName: String
    let clientID: String
    let disabledTools: [String]
    let requiresRestart: Bool
    let backupID: String?
    let pathDisplay: String
    let state: StateDTO

    @MainActor
    init(_ result: ToolSwitchResult, model: AppModel) {
        serverName = result.serverName
        clientID = result.clientID.rawValue
        disabledTools = result.disabledTools
        requiresRestart = result.requiresRestart
        backupID = result.backupID
        pathDisplay = result.pathDisplay
        state = StateDTO(model)
    }
}

/// What Restart now did (§7.1). Every id named in the request lands in exactly
/// one of the three lists.
struct RestartResultDTO: Encodable {
    struct Failure: Encodable {
        let clientID: String
        let message: String
    }

    struct Verification: Encodable {
        let clientID: String
        let serverIDs: [String]
    }

    let restarted: [String]
    let notRunning: [String]
    let failures: [Failure]
    /// Per restarted client, the servers that changed and are switched on. The
    /// page health-checks them so a restart is not reported as a success while
    /// the definition it loaded does not start.
    let verify: [Verification]
    let state: StateDTO

    @MainActor
    init(_ report: AppModel.ClientRestartReport, model: AppModel) {
        verify = report.changedServers.map {
            Verification(clientID: $0.clientID.rawValue, serverIDs: $0.serverIDs)
        }
        restarted = report.restarted.map(\.rawValue)
        notRunning = report.notRunning.map(\.rawValue)
        failures = report.failures.map { Failure(clientID: $0.clientID.rawValue, message: $0.message) }
        state = StateDTO(model)
    }
}

struct ToggleResultDTO: Encodable {
    let serverName: String
    let clientID: String
    let enabled: Bool
    let requiresRestart: Bool
    /// True when switching off had to remove the definition because the client
    /// has no disabled state. The UI says so, because silently deleting a user's
    /// configuration is exactly the surprise §6 exists to prevent.
    let wasParked: Bool
    let backupID: String?
    let pathDisplay: String
    let state: StateDTO

    @MainActor
    init(_ result: ToggleResult, model: AppModel) {
        serverName = result.serverName
        clientID = result.clientID.rawValue
        enabled = result.enabled
        requiresRestart = result.requiresRestart
        wasParked = result.wasParked
        backupID = result.backupID
        pathDisplay = result.pathDisplay
        state = StateDTO(model)
    }
}

struct CatalogEntryDTO: Encodable {
    struct PlaceholderDTO: Encodable {
        let token: String
        let label: String
        let example: String
    }

    struct EnvRequirementDTO: Encodable {
        let key: String
        let required: Bool
        let hint: String
    }

    let id: String
    let name: String
    let displayName: String
    let description: String
    let transport: String
    let command: String
    let args: [String]
    let url: String?
    let placeholders: [PlaceholderDTO]
    let env: [EnvRequirementDTO]
    let requires: String
    let homepage: String

    init(_ entry: CatalogEntry) {
        id = entry.id
        name = entry.name
        displayName = entry.displayName
        description = entry.description
        transport = entry.transport.rawValue
        command = entry.command
        args = entry.args
        url = entry.url
        placeholders = entry.placeholders.map {
            PlaceholderDTO(token: $0.token, label: $0.label, example: $0.example)
        }
        env = entry.env.map {
            EnvRequirementDTO(key: $0.key, required: $0.required, hint: $0.hint)
        }
        requires = entry.requires
        homepage = entry.homepage
    }
}

struct AuthoringResultDTO: Encodable {
    let serverName: String
    let changed: [String]
    let requiresRestart: Bool
    let state: StateDTO

    @MainActor
    init(_ result: AuthoringResult, model: AppModel) {
        serverName = result.serverName
        changed = result.changed.map(\.rawValue)
        requiresRestart = result.requiresRestart
        state = StateDTO(model)
    }
}

struct LibraryCandidateDTO: Encodable {
    let id: String
    let name: String
    /// Relative to the directory the user selected; native absolute paths stay
    /// on the native side unless they are already an intentional display field.
    let location: String
    let commandSummary: String
    let transport: String
    let environmentKeys: [String]
    let detectedClientIDs: [String]
    let missingClientIDs: [String]
    let warnings: [String]

    nonisolated init(_ candidate: MCPLibraryCandidate) {
        id = candidate.id.uuidString
        name = candidate.name
        location = candidate.location
        commandSummary = candidate.commandSummary
        transport = candidate.transport.rawValue
        environmentKeys = candidate.envKeys
        detectedClientIDs = candidate.detectedClientIDs.map(\.rawValue)
        missingClientIDs = candidate.missingClientIDs.map(\.rawValue)
        warnings = candidate.warnings
    }
}

struct LibraryScanDTO: Encodable {
    let rootPathDisplay: String
    let candidates: [LibraryCandidateDTO]
    let warnings: [String]

    nonisolated init(_ result: MCPLibraryScanResult) {
        rootPathDisplay = result.rootPath
        candidates = result.candidates.map(LibraryCandidateDTO.init)
        warnings = result.warnings
    }
}

struct ImportServerPreviewDTO: Encodable {
    let name: String
    let transport: String
    let commandSummary: String
    let environmentKeys: [String]
    let conflictingClientIDs: [String]
    let warnings: [String]

    nonisolated init(_ server: ImportServerPreview) {
        name = server.name
        transport = server.transport.rawValue
        commandSummary = server.commandSummary
        environmentKeys = server.environmentKeys
        conflictingClientIDs = server.conflictingClientIDs.map(\.rawValue)
        warnings = server.warnings
    }
}

struct ImportPreviewDTO: Encodable {
    let source: String
    let targetClientIDs: [String]
    let servers: [ImportServerPreviewDTO]
    let warnings: [String]
    let canImport: Bool

    nonisolated init(_ preview: ImportPreview) {
        source = preview.source
        targetClientIDs = preview.targetClientIDs.map(\.rawValue)
        servers = preview.servers.map(ImportServerPreviewDTO.init)
        warnings = preview.warnings
        canImport = preview.canImport
    }
}

struct ImportPromptDTO: Encodable {
    let prompt: String
}

struct BatchImportResultDTO: Encodable {
    let serverNames: [String]
    let changed: [String]
    let requiresRestart: Bool
    let state: StateDTO

    @MainActor
    init(_ results: [AuthoringResult], model: AppModel) {
        serverNames = results.map(\.serverName)
        changed = Array(Set(results.flatMap(\.changed).map(\.rawValue))).sorted()
        requiresRestart = results.contains { $0.requiresRestart }
        state = StateDTO(model)
    }
}

struct SkillInventoryEntryDTO: Encodable {
    let id: String
    let name: String
    let description: String?
    let agent: String
    let scope: String
    let scopeLabel: String
    let pathDisplay: String
    let metadataStatus: String
    let isDuplicate: Bool
    let hasConflict: Bool
    let duplicateGroup: String
    let warnings: [String]

    nonisolated init(_ entry: SkillInventoryEntry) {
        id = entry.id
        name = entry.name
        description = entry.description
        agent = entry.agent
        scope = entry.scope.rawValue
        scopeLabel = entry.scopeLabel
        pathDisplay = entry.pathDisplay
        metadataStatus = entry.metadataStatus.rawValue
        isDuplicate = entry.isDuplicate
        hasConflict = entry.hasConflict
        duplicateGroup = entry.duplicateGroup
        warnings = entry.warnings
    }
}

struct SkillsInventoryDTO: Encodable {
    let entries: [SkillInventoryEntryDTO]
    let warnings: [String]
    let roots: [String]

    nonisolated init(_ result: SkillsInventoryResult) {
        entries = result.entries.map(SkillInventoryEntryDTO.init)
        warnings = result.warnings
        roots = result.roots
    }
}

/// The settings the web layer actually needs. The rest — login item, menu bar,
/// path overrides — are native concerns and stay native (§3.2).
struct SettingsDTO: Encodable {
    let theme: String
    let tokenWarningThreshold: Int
    let hasCompletedOnboarding: Bool
    let hasConfirmedMatrixWrites: Bool
    let showsCustomSources: Bool
    let backupRetention: Int
    /// CSS pixels; the page applies it as `--sidebar-width` the same way the
    /// shell applies its window metrics.
    let sidebarWidth: Int

    init(_ settings: KyttoSettings) {
        theme = settings.theme.rawValue
        tokenWarningThreshold = settings.tokenWarningThreshold
        hasCompletedOnboarding = settings.hasCompletedOnboarding
        hasConfirmedMatrixWrites = settings.hasConfirmedMatrixWrites
        showsCustomSources = settings.showsCustomSources
        backupRetention = settings.backupRetention
        sidebarWidth = settings.sidebarWidth
    }
}

struct SecretRecordDTO: Encodable {
    struct UsageDTO: Encodable {
        let serverID: String
        let serverName: String
        let clientID: String
        let pathDisplay: String
    }

    struct ExposureDTO: Encodable {
        let kind: String
        let pathDisplay: String
        let detail: String
    }

    let id: String
    let key: String
    /// The only form of the value that crosses this boundary by default (§6).
    let maskedValue: String
    let usages: [UsageDTO]
    let isInSecretStore: Bool
    let isShared: Bool
    let exposure: [ExposureDTO]

    init(_ record: SecretRecord) {
        id = record.id
        key = record.key
        maskedValue = record.maskedValue
        usages = record.usages.map {
            UsageDTO(
                serverID: $0.serverID,
                serverName: $0.serverName,
                clientID: $0.clientID.rawValue,
                pathDisplay: $0.pathDisplay
            )
        }
        isInSecretStore = record.isInSecretStore
        isShared = record.isShared
        exposure = record.exposure.map { item in
            switch item {
            case .readableByOthers(let path, let mode):
                ExposureDTO(
                    kind: "readableByOthers",
                    pathDisplay: path,
                    detail: "Mode \(mode) — other users on this Mac can read it."
                )
            case .insideGitRepository(let path, let repository):
                ExposureDTO(
                    kind: "insideGitRepository",
                    pathDisplay: path,
                    detail: "Inside the Git repository at \(repository), and not ignored."
                )
            }
        }
    }
}

struct RotationResultDTO: Encodable {
    let key: String
    let updatedCount: Int
    let clients: [String]
    let state: StateDTO

    @MainActor
    init(_ result: SecretsService.RotationResult, model: AppModel) {
        key = result.key
        updatedCount = result.updated.count
        clients = Array(Set(result.updated.map(\.clientID.rawValue))).sorted()
        state = StateDTO(model)
    }
}

struct BackupDTO: Encodable {
    let id: String
    let clientID: String
    let pathDisplay: String
    /// Seconds since the epoch; the UI formats it in the user's locale.
    let takenAt: Double
    let byteCount: Int

    init(_ backup: Backup) {
        id = backup.id
        clientID = backup.clientID.rawValue
        pathDisplay = backup.originalPathDisplay
        takenAt = backup.takenAt.timeIntervalSince1970
        byteCount = backup.byteCount
    }
}

struct DiagnosticDTO: Encodable {
    let severity: String
    let clientID: String?
    let pathDisplay: String
    let message: String

    init(_ diagnostic: Diagnostic) {
        severity = diagnostic.severity.rawValue
        clientID = diagnostic.clientID?.rawValue
        pathDisplay = diagnostic.pathDisplay
        message = diagnostic.message
    }
}

struct ProfileDTO: Encodable {
    let id: String
    let name: String
    let serverIDs: [String]
    let tokenBudget: Int?
    let analysis: ContextProfileAnalysis

    init(_ profile: ServerProfile, servers: [Server]) {
        id = profile.id
        name = profile.name
        serverIDs = profile.serverIDs
        tokenBudget = profile.tokenBudget
        analysis = ContextOptimizer.analyze(profile: profile, servers: servers)
    }
}

struct DoctorFindingDTO: Encodable {
    let code: String
    let severity: String
    let title: String
    let detail: String
    let remediation: String
    let action: String?
    /// The Gateway route a route-level action applies to, when there is one.
    let routeID: String?

    nonisolated init(_ finding: DoctorFinding) {
        routeID = finding.routeID
        code = finding.code
        severity = finding.severity.rawValue
        title = finding.title
        detail = finding.detail
        remediation = finding.remediation
        action = finding.action?.rawValue
    }
}

struct DoctorServerReportDTO: Encodable {
    let serverID: String
    let serverName: String
    let findings: [DoctorFindingDTO]

    nonisolated init(_ report: DoctorServerReport) {
        serverID = report.serverID
        serverName = report.serverName
        findings = report.findings.map(DoctorFindingDTO.init)
    }
}

struct ContractChangeDTO: Encodable {
    let kind: String
    let severity: String
    let toolName: String
    let summary: String
    let details: [ContractFieldChange]?
    let compatibility: String?
    let compatibilityReason: String?
    let security: String?
    let securityReason: String?

    nonisolated init(_ change: ContractChange) {
        kind = change.kind.rawValue
        severity = change.severity.rawValue
        toolName = change.toolName
        summary = change.summary
        details = change.details
        compatibility = change.compatibility?.rawValue
        compatibilityReason = change.compatibilityReason
        security = change.security?.rawValue
        securityReason = change.securityReason
    }
}

struct ContractAlertDTO: Encodable {
    let serverID: String
    let serverName: String
    let changedAt: Double
    let changes: [ContractChangeDTO]
    /// Opaque; sent back with `contract.acknowledge`.
    let reviewToken: String

    nonisolated init(_ alert: ContractAlert) {
        serverID = alert.serverID
        serverName = alert.serverName
        reviewToken = alert.reviewToken
        changedAt = alert.changedAt.timeIntervalSince1970
        changes = alert.changes.map(ContractChangeDTO.init)
    }
}

struct UnifyPreviewDTO: Encodable {
    let serverID: String
    let serverName: String
    let sourceClientID: String
    let targetClientIDs: [String]
    let skippedClientIDs: [String]
    let commandSummary: String
    let url: String?
    let transport: String
    /// Key names only — the whole point of composing the definition natively is
    /// that no value has to make this trip (§6).
    let environmentKeys: [String]

    init(_ preview: UnifyPreview) {
        serverID = preview.serverID
        serverName = preview.serverName
        sourceClientID = preview.sourceClientID.rawValue
        targetClientIDs = preview.targetClientIDs.map(\.rawValue)
        skippedClientIDs = preview.skippedClientIDs.map(\.rawValue)
        commandSummary = preview.commandSummary
        url = preview.url
        transport = preview.transport.rawValue
        environmentKeys = preview.environmentKeys
    }
}

/// Unifying can also update a copy that is not in any file — a server switched
/// off in a presence-only client, whose bytes Kytto is holding. That is a real
/// outcome and a different one from a config write, so it is reported separately
/// rather than folded into `changed`.
struct UnifyResultDTO: Encodable {
    let serverName: String
    let changed: [String]
    let parkedUpdated: [String]
    let parkedFailures: [String]
    let requiresRestart: Bool
    let state: StateDTO

    @MainActor
    init(_ result: AuthoringResult, model: AppModel) {
        serverName = result.serverName
        changed = result.changed.map(\.rawValue)
        parkedUpdated = result.parkedUpdated.map(\.rawValue)
        parkedFailures = result.parkedFailures.map(\.rawValue)
        requiresRestart = result.requiresRestart
        state = StateDTO(model)
    }
}

struct DoctorFixPreviewDTO: Encodable {
    let serverID: String
    let serverName: String
    let currentCommand: String
    let replacementCommand: String
    let clientIDs: [String]
    let action: String
    let packageName: String?
    let version: String?
    let argumentChanges: [DoctorArgumentChangeDTO]

    init(_ preview: DoctorFixPreview) {
        serverID = preview.serverID
        serverName = preview.serverName
        currentCommand = preview.currentCommand
        replacementCommand = preview.replacementCommand
        clientIDs = preview.clientIDs.map(\.rawValue)
        action = preview.action.rawValue
        packageName = preview.packageName
        version = preview.version
        argumentChanges = preview.argumentChanges.map(DoctorArgumentChangeDTO.init)
    }
}

struct DoctorArgumentChangeDTO: Encodable {
    let clientID: String
    let current: String
    let replacement: String

    nonisolated init(_ change: DoctorArgumentChange) {
        clientID = change.clientID.rawValue
        current = change.current
        replacement = change.replacement
    }
}

struct GatewayEventDTO: Encodable {
    let eventID: String
    let sessionID: String
    let timestamp: Double
    let kind: String
    let serverID: String
    let clientID: String
    let toolName: String?
    let durationMilliseconds: Int?
    let succeeded: Bool?
    let errorCode: Int?
    let exitCode: Int32?
    /// True on a `session.ended` whose server stopped while the client was
    /// still attached.
    let unexpected: Bool?
    /// On `session.failed`: `secret-unavailable` or `launch-failed`.
    let reason: String?

    nonisolated init(_ event: GatewayEvent) {
        unexpected = event.unexpected
        reason = event.reason
        eventID = event.eventID
        sessionID = event.sessionID
        timestamp = event.timestamp.timeIntervalSince1970
        kind = event.kind.rawValue
        serverID = event.serverID
        clientID = event.clientID
        toolName = event.toolName
        durationMilliseconds = event.durationMilliseconds
        succeeded = event.succeeded
        errorCode = event.errorCode
        exitCode = event.exitCode
    }
}

struct GatewayActivityDTO: Encodable {
    let events: [GatewayEventDTO]
    let totalSessions: Int
    let completedCalls: Int
    let failedCalls: Int
    let averageDurationMilliseconds: Int?
    let refusedCalls: Int
    let serverFailures: Int

    nonisolated init(_ summary: GatewayActivitySummary) {
        refusedCalls = summary.refusedCalls
        serverFailures = summary.serverFailures
        events = summary.events.map(GatewayEventDTO.init)
        totalSessions = summary.totalSessions
        completedCalls = summary.completedCalls
        failedCalls = summary.failedCalls
        averageDurationMilliseconds = summary.averageDurationMilliseconds
    }
}

struct ProfileApplyFailureDTO: Encodable {
    let serverName: String
    let message: String
}

struct ProfileAppliedChangeDTO: Codable {
    let serverID: String
    let enabled: Bool
}

struct ProfileRevertResultDTO: Encodable {
    let clientID: String
    let revertedCount: Int
    let failures: [ProfileApplyFailureDTO]
    let state: StateDTO

    @MainActor
    init(_ result: ProfileRevertResult, model: AppModel) {
        clientID = result.clientID.rawValue
        revertedCount = result.revertedCount
        failures = result.failures.map {
            ProfileApplyFailureDTO(serverName: $0.serverName, message: $0.message)
        }
        state = StateDTO(model)
    }
}

struct ProfileApplyResultDTO: Encodable {
    let profileName: String
    let clientID: String
    let enabledCount: Int
    let disabledCount: Int
    let failures: [ProfileApplyFailureDTO]
    /// The switches made, for `profiles.revertApply`.
    let applied: [ProfileAppliedChangeDTO]
    let state: StateDTO

    @MainActor
    init(_ result: ProfileApplyResult, model: AppModel) {
        applied = result.applied.map { ProfileAppliedChangeDTO(serverID: $0.serverID, enabled: $0.enabled) }
        profileName = result.profileName
        clientID = result.clientID.rawValue
        enabledCount = result.enabledCount
        disabledCount = result.disabledCount
        failures = result.failures.map {
            ProfileApplyFailureDTO(serverName: $0.serverName, message: $0.message)
        }
        state = StateDTO(model)
    }
}
