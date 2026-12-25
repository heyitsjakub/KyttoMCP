using System.Text.Json;
using Kytto.App.Ipc;
using Kytto.Core;
using Kytto.Core.Clients;
using Kytto.Core.Settings;
using Kytto.Core.Health;
using Kytto.Core.Portable;

namespace Kytto.App.Tests;

/// <summary>
/// What crosses the boundary, spelled exactly as the web layer already reads it.
/// </summary>
/// <remarks>
/// <para>
/// The macOS build encodes these with Swift's <c>JSONEncoder</c>, which writes
/// property names verbatim: <c>serverID</c>, <c>pathDisplay</c>, <c>isInSecretStore</c>.
/// This port reproduces that by naming its properties in PascalCase and letting a
/// camelCase policy lower the first letter — which works, and would stop working
/// silently the first time somebody renames a property or the policy changes.
/// </para>
/// <para>
/// A wrong key here does not throw. The UI simply reads <c>undefined</c> and
/// renders a blank cell, which is the failure mode worth a test.
/// </para>
/// </remarks>
public class WireFormatTests
{
    private static JsonElement Encode<T>(T value) =>
        JsonSerializer.SerializeToElement(value, Envelope.Json);

    private static IEnumerable<string> KeysOf(JsonElement element) =>
        element.EnumerateObject().Select(property => property.Name);

    [Fact]
    public void AnIdKeepsItsAcronymCase()
    {
        var encoded = Encode(new ToggleResultDto(
            ServerName: "github",
            ClientID: "cursor",
            Enabled: false,
            RequiresRestart: true,
            WasParked: true,
            BackupID: "mcp.json.bak",
            PathDisplay: @"%USERPROFILE%\.cursor\mcp.json",
            State: EmptyState));

        Assert.Equal(
            ["serverName", "clientID", "enabled", "requiresRestart", "wasParked",
             "backupID", "pathDisplay", "state"],
            KeysOf(encoded));
    }

    [Fact]
    public void AToolSwitchReplyKeepsItsAcronymCase()
    {
        var encoded = Encode(new ToolSwitchResultDto(
            ServerName: "github",
            ClientID: "codex",
            DisabledTools: ["delete_branch"],
            RequiresRestart: true,
            BackupID: "config.toml.bak",
            PathDisplay: @"%USERPROFILE%\.codex\config.toml",
            State: EmptyState));

        Assert.Equal(
            ["serverName", "clientID", "disabledTools", "requiresRestart",
             "backupID", "pathDisplay", "state"],
            KeysOf(encoded));
    }

    [Fact]
    public void ServerCarriesEveryFieldTheMatrixReads()
    {
        var encoded = Encode(new ServerDto(
            Id: "github",
            Name: "github",
            Transport: "stdio",
            CommandSummary: "npx -y server-github",
            Command: "npx",
            Args: ["-y"],
            Env: [new EnvEntryDto("TOKEN", HasValue: true)],
            Url: null,
            EnabledIn: new Dictionary<string, string> { ["cursor"] = "enabled" },
            OriginKind: "configFile",
            IsBundled: false,
            Source: new ServerSourceDto("config", "Configuration", null, ReadOnly: false),
            HasRelativePath: false,
            Health: null,
            TokenWeight: null));

        Assert.Equal(
            ["id", "name", "transport", "commandSummary", "command", "args", "env",
             "url", "enabledIn", "originKind", "isBundled", "source", "hasRelativePath",
             "health", "tokenWeight", "provenance", "toolsOff", "lockedTools", "packageSafety",
             "toolNameTokens"],
            KeysOf(encoded));
        Assert.Equal(
            ["kind", "displayName", "version", "readOnly"],
            KeysOf(encoded.GetProperty("source")));
    }

    /// <summary>
    /// A plugin is told apart from a plain config entry and from a Claude Desktop
    /// extension by exactly these spellings (docs/ipc.md), and nothing that locates or
    /// launches it — root, data directory, working directory, launch variables — is on
    /// the wire.
    /// </summary>
    [Theory]
    [InlineData("plugin", "plugin", true, "Demo tools", "2.0", true)]
    [InlineData("extension", "extension", true, "Claude Desktop extension", null, false)]
    [InlineData("configFile", "config", false, "Configuration", null, false)]
    [InlineData("configFile", "custom", false, "Custom source", null, true)]
    public void EverySourceKindKeepsItsExactSpelling(
        string originKind, string kind, bool isBundled, string displayName, string? version, bool readOnly)
    {
        Core.Model.Origin origin = kind switch
        {
            "plugin" => new Core.Model.Origin.Plugin(
                Core.Clients.ClientId.ClaudeCode, "demo@example", "Demo tools", "2.0"),
            "extension" => new Core.Model.Origin.ClaudeDesktopExtension("ant.dir.test"),
            "config" => new Core.Model.Origin.ConfigFile(Core.Clients.ClientId.Cursor),
            _ => new Core.Model.Origin.ConfigFile(
                Core.Clients.ClientKey.Custom(Guid.Parse("11111111-2222-3333-4444-555555555555"))),
        };
        var server = new Core.Model.Server
        {
            Id = "demo", Name = "demo", Transport = Core.Model.Transport.Stdio,
            Command = "node", Args = [], Env = [], Url = null, EnabledIn = [],
            Origin = origin, Fingerprint = "0", IsBundled = isBundled, DefinitionSource = "",
        };

        var encoded = Encode(server.ToDto());

        Assert.Equal(originKind, encoded.GetProperty("originKind").GetString());
        Assert.Equal(isBundled, encoded.GetProperty("isBundled").GetBoolean());
        var source = encoded.GetProperty("source");
        Assert.Equal(["kind", "displayName", "version", "readOnly"], KeysOf(source));
        Assert.Equal(kind, source.GetProperty("kind").GetString());
        Assert.Equal(displayName, source.GetProperty("displayName").GetString());
        Assert.Equal(version, source.GetProperty("version").GetString());
        Assert.Equal(readOnly, source.GetProperty("readOnly").GetBoolean());
    }

    /// <summary>
    /// The launch context is native (§4): nothing a plugin's root, data directory,
    /// working directory or launch variables contain may appear anywhere in the
    /// encoded server.
    /// </summary>
    [Fact]
    public void ALaunchContextNeverReachesTheWire()
    {
        const string Root = @"C:\Users\example\.claude\plugins\cache\example\demo\2";
        var server = new Core.Model.Server
        {
            Id = "plugin:demo:inspector", Name = "plugin:demo:inspector",
            Transport = Core.Model.Transport.Stdio,
            Command = "${CLAUDE_PLUGIN_ROOT}/bin/inspect", Args = ["${CLAUDE_PLUGIN_ROOT}/config.json"],
            Env = [new Core.Model.EnvEntry("ROOT", "${CLAUDE_PLUGIN_ROOT}")], Url = null, EnabledIn = [],
            Origin = new Core.Model.Origin.Plugin(
                Core.Clients.ClientId.ClaudeCode, "demo@example", "Demo tools", "2"),
            Fingerprint = "0", IsBundled = true, DefinitionSource = "{}",
            Placeholders = { ["CLAUDE_PLUGIN_ROOT"] = Root },
            LaunchEnvironment = { ["CLAUDE_PLUGIN_ROOT"] = Root, ["CLAUDE_PLUGIN_DATA"] = Root + "-data" },
            WorkingDirectory = Root,
        };

        var text = Encode(server.ToDto()).GetRawText();

        Assert.DoesNotContain("example\\\\.claude", text, StringComparison.Ordinal);
        Assert.DoesNotContain("-data", text, StringComparison.Ordinal);
        Assert.DoesNotContain("workingDirectory", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("launchEnvironment", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("placeholders", text, StringComparison.OrdinalIgnoreCase);
        // What the plugin wrote is shown as written, unexpanded.
        Assert.Contains("${CLAUDE_PLUGIN_ROOT}/bin/inspect", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// The one rule that matters more than spelling: a value never crosses, only
    /// the fact that there is one (§6).
    /// </summary>
    [Fact]
    public void AnEnvEntryCarriesAFlagAndNeverAValue()
    {
        var encoded = Encode(new EnvEntryDto("GITHUB_TOKEN", HasValue: true));
        Assert.Equal(["key", "hasValue"], KeysOf(encoded));
        Assert.DoesNotContain("value", KeysOf(encoded), StringComparer.Ordinal);
    }

    /// <summary>
    /// Client ids are the opaque handles the web layer sends back, so they must
    /// survive being dictionary keys untouched.
    /// </summary>
    [Fact]
    public void DictionaryKeysAreNotRewrittenByThePolicy()
    {
        var encoded = Encode(new StateDto(
            Clients: [],
            Servers: [],
            Diagnostics: [],
            PendingRestarts: new Dictionary<string, int> { ["claudeDesktop"] = 2 },
            GatewayRoutes: [],
            DoctorReports: [],
            ContractAlerts: [],
            Drift: []));

        Assert.Equal(2, encoded.GetProperty("pendingRestarts").GetProperty("claudeDesktop").GetInt32());
    }

    /// <summary>
    /// Definition sources and launch reviews, under the keys the shared
    /// <c>definitionSources.js</c> reads. The server id is a dictionary key and keeps
    /// its spelling.
    /// </summary>
    [Fact]
    public void DefinitionSourcesAndLaunchReviewsUseTheSharedKeys()
    {
        var encoded = Encode(new StateDto(
            Clients: [],
            Servers: [],
            Diagnostics: [],
            PendingRestarts: new Dictionary<string, int>(),
            GatewayRoutes: [],
            DoctorReports: [],
            ContractAlerts: [],
            Drift: [],
            Definitions: new Dictionary<string, DefinitionInventoryDto>
            {
                ["My-Server"] = new(
                    [new DefinitionCopyDto("claudeCode", "My-Server", @"C:\Users\example\.claude.json", "User", false, "stdio")],
                    [new DefinitionPriorityDto(@"C:\work", "custom.1", ["custom.1", "claudeCode"])],
                    true),
            },
            LaunchReviews:
            [
                new LaunchReviewDto("T", "my-server", "cursor", @"C:\Users\example\.cursor\mcp.json", "Global",
                    "2026-11-19T10:00:00Z", [new LaunchReviewFieldDto("Command", "Set (masked)", "Absent")]),
            ],
            LaunchReviewStorageError: null));

        var inventory = encoded.GetProperty("definitions").GetProperty("My-Server");
        Assert.Equal(["copies", "priorities", "overlapsScopes"], KeysOf(inventory));
        Assert.Equal(
            ["clientID", "name", "file", "scope", "repository", "transport"],
            KeysOf(inventory.GetProperty("copies")[0]));
        Assert.Equal(["workspace", "winner", "candidates"], KeysOf(inventory.GetProperty("priorities")[0]));
        var review = encoded.GetProperty("launchReviews")[0];
        Assert.Equal(
            ["token", "serverID", "clientID", "file", "scope", "observedAt", "fields"],
            KeysOf(review));
        Assert.Equal(["name", "before", "after"], KeysOf(review.GetProperty("fields")[0]));
        Assert.Equal(JsonValueKind.Null, encoded.GetProperty("launchReviewStorageError").ValueKind);
    }

    [Fact]
    public void AProjectCopyPreviewCarriesNamesAndAnOptionalToken()
    {
        var encoded = Encode(new ProjectCopyPreviewDto(
            null, "a", "b", "stdio", ["TOKEN"], ["SOURCE_TOKEN"], [], ["Unsupported settings: headers."]));

        Assert.Equal(
            ["token", "sourceFile", "targetFile", "transport", "environmentKeys", "unresolvedVariables", "warnings", "blockers"],
            KeysOf(encoded));
        Assert.Equal(JsonValueKind.Null, encoded.GetProperty("token").ValueKind);
    }

    [Fact]
    public void ProjectCopyAndReviewPayloadsDecodeFromWhatTheWebLayerSends()
    {
        var copy = JsonSerializer.Deserialize<ProjectCopyPayload>(
            """{ "serverID": "demo", "sourceClientID": "custom.1", "targetClientID": "cursor" }""", Envelope.Json);
        Assert.Equal(new ProjectCopyPayload("demo", "custom.1", "cursor"), copy);
        var token = JsonSerializer.Deserialize<ReviewTokenPayload>("""{ "token": "T" }""", Envelope.Json);
        Assert.Equal("T", token?.Token);
    }

    /// <summary>
    /// Drift reports which environment keys differ and never what they are set to —
    /// the one field that describes something it deliberately does not carry (§6).
    /// </summary>
    [Fact]
    public void DriftNamesEnvironmentKeysAndNeverTheirValues()
    {
        var encoded = Encode(new ServerDriftDto(
            ServerID: "github",
            ServerName: "github",
            Fields: ["arguments", "environmentValues"],
            Variants:
            [
                new DriftVariantDto(
                    ClientIDs: ["claudeCode", "cursor"],
                    CommandSummary: "npx -y @modelcontextprotocol/server-github",
                    Transport: "stdio",
                    Url: null,
                    EnvironmentKeys: ["GITHUB_PERSONAL_ACCESS_TOKEN"],
                    IsBundled: false,
                    CanBeSource: true),
            ],
            UnwritableClientIDs: []));

        Assert.Equal(
            ["serverID", "serverName", "fields", "variants", "unwritableClientIDs"],
            KeysOf(encoded));
        Assert.Equal(
            ["clientIDs", "commandSummary", "transport", "url", "environmentKeys",
             "isBundled", "canBeSource"],
            KeysOf(encoded.GetProperty("variants")[0]));
    }

    [Fact]
    public void BackupTimestampsAreSecondsSinceTheEpoch()
    {
        var encoded = Encode(new BackupDto(
            Id: "mcp.json.bak",
            ClientID: "cursor",
            PathDisplay: @"%USERPROFILE%\.cursor\mcp.json",
            TakenAt: 1785534295.1,
            ByteCount: 1830));

        Assert.Equal(["id", "clientID", "pathDisplay", "takenAt", "byteCount"], KeysOf(encoded));
        // A number, not an ISO string: docs/ipc.md says the UI formats it itself.
        Assert.Equal(JsonValueKind.Number, encoded.GetProperty("takenAt").ValueKind);
    }

    [Fact]
    public void HealthKeepsStderrVerbatimAndUnabbreviated()
    {
        const string Stderr = "dyld[36368]: Library not loaded: @rpath/libnode.dylib\n  Reason: no such file";
        var encoded = Encode(new HealthDto(
            Status: "failed",
            CheckedAt: 1785534295.1,
            ToolCount: null,
            Tools: [],
            Message: "The server exited before answering.",
            Stderr: Stderr,
            DurationSeconds: 1.2,
            ServerName: null,
            ServerVersion: null,
            ProtocolVersion: null,
            CapabilityNames: [],
            PromptCount: null,
            ResourceCount: null,
            InspectionNotes: [],
            ResolvedCommand: null,
            EnvironmentSource: null,
            AuthorizationURL: "https://auth.example.com/oauth/authorize"));

        Assert.Equal(
            ["status", "checkedAt", "toolCount", "tools", "message", "stderr",
             "durationSeconds", "serverName", "serverVersion", "protocolVersion",
             "capabilityNames", "promptCount", "resourceCount", "inspectionNotes",
             "resolvedCommand", "environmentSource", "authorizationURL"],
            KeysOf(encoded));
        Assert.Equal(Stderr, encoded.GetProperty("stderr").GetString());
    }

    [Fact]
    public void ProfilesKeepBothIdAcronymsOnTheWire()
    {
        var encoded = Encode(new ProfileDto(
            "p1",
            "Coding",
            ["github"],
            15_000,
            new ContextProfileAnalysisDto(12_000, 1, 1, [])));
        Assert.Equal(["id", "name", "serverIDs", "tokenBudget", "analysis"], KeysOf(encoded));

        var payload = JsonSerializer.Deserialize<ApplyProfilePayload>(
            """{ "profileID": "p1", "clientID": "cursor" }""", Envelope.Json);
        Assert.NotNull(payload);
        Assert.Equal("p1", payload.ProfileID);
        Assert.Equal("cursor", payload.ClientID);
    }

    [Fact]
    public void GatewayPreviewKeepsOpaqueIdsAndRedactedDefinitions()
    {
        var encoded = Encode(new GatewayMigrationPreviewDto(
            "route", "github", "GitHub", "cursor", @"%USERPROFILE%\.cursor\mcp.json",
            "JSON", "{ redacted }", "{ gateway }", ["GITHUB_TOKEN"]));

        Assert.Equal(
            ["routeID", "serverID", "serverName", "clientID", "pathDisplay", "formatDisplay",
             "directDefinitionPreview", "gatewayDefinitionPreview", "environmentKeys"],
            KeysOf(encoded));
    }

    [Fact]
    public void ActivityCarriesMetadataAndNeverRequestPayloadIdentity()
    {
        var encoded = Encode(new GatewayEventDto(
            "event", "session", 1785534295.1, "tool.call.completed", "github", "cursor",
            "create_issue", 120, false, -32001, null, null, null));

        Assert.Equal(
            ["eventID", "sessionID", "timestamp", "kind", "serverID", "clientID",
             "toolName", "durationMilliseconds", "succeeded", "errorCode", "exitCode",
             "unexpected", "reason"],
            KeysOf(encoded));
        Assert.DoesNotContain("requestID", KeysOf(encoded), StringComparer.Ordinal);
    }

    /// <summary>
    /// What a client shows only as "server failed": refused calls and server failures
    /// are counted, and a failed start says why in a fixed vocabulary (docs/ipc.md).
    /// </summary>
    [Fact]
    public void ActivityCountsRefusalsAndServerFailures()
    {
        var events = new[]
        {
            new Kytto.Core.Gateway.GatewayEvent("1", "s1", DateTimeOffset.UnixEpoch,
                Kytto.Core.Gateway.GatewayEventKind.ToolCallRefused, "github", "cursor", "write_file", "7", Succeeded: false),
            new Kytto.Core.Gateway.GatewayEvent("2", "s2", DateTimeOffset.UnixEpoch,
                Kytto.Core.Gateway.GatewayEventKind.SessionFailed, "github", "cursor",
                Reason: Kytto.Core.Gateway.GatewayFailureReason.SecretUnavailable),
            new Kytto.Core.Gateway.GatewayEvent("3", "s3", DateTimeOffset.UnixEpoch,
                Kytto.Core.Gateway.GatewayEventKind.SessionEnded, "github", "cursor", ExitCode: 1, Unexpected: true),
            new Kytto.Core.Gateway.GatewayEvent("4", "s4", DateTimeOffset.UnixEpoch,
                Kytto.Core.Gateway.GatewayEventKind.SessionEnded, "github", "cursor", ExitCode: 0, Unexpected: false),
        };
        var dto = Kytto.Core.Gateway.GatewayActivitySummary.From(events).ToDto();

        Assert.Equal(1, dto.RefusedCalls);
        Assert.Equal(2, dto.ServerFailures);
        Assert.Equal(
            ["tool.call.refused", "session.failed", "session.ended", "session.ended"],
            dto.Events.Select(item => item.Kind));
        Assert.Equal("secret-unavailable", dto.Events[1].Reason);
        Assert.Equal(
            ["events", "totalSessions", "completedCalls", "failedCalls", "averageDurationMilliseconds",
             "refusedCalls", "serverFailures"],
            KeysOf(Encode(dto)));
    }

    [Fact]
    public void RecoveryRepliesKeepTheirMacShape()
    {
        Assert.Equal(
            ["code", "severity", "title", "detail", "remediation", "action", "routeID"],
            KeysOf(Encode(new DoctorFindingDto("gateway-helper-missing", "error", "t", "d", "r", "repairGatewayRoute", "route"))));
        Assert.Equal(
            ["clientID", "serverIDs"],
            KeysOf(Encode(new RestartVerificationDto("claudeDesktop", ["github"]))));
        Assert.Equal(
            ["serverID", "enabled"],
            KeysOf(Encode(new ProfileAppliedChangeDto("github", true))));
        Assert.Equal(
            ["serverName", "clientID", "keys"],
            KeysOf(Encode(new GatewayMissingEnvironmentDto("github", "codex", ["TOKEN"]))));
        Assert.Equal(
            ["serverName", "clientID", "message"],
            KeysOf(Encode(new GatewayRestoreAllFailureDto("github", "cursor", "m"))));
    }

    [Fact]
    public void NullsAreWrittenRatherThanOmitted()
    {
        // The UI reads `server.url ?? ''`, which works either way — but a key that
        // sometimes exists is a shape the web layer would have to defend against.
        var encoded = Encode(new SettingsDto("system", 20_000, true, 20, false, true, 196));
        Assert.Equal(
            ["theme", "tokenWarningThreshold", "hasCompletedOnboarding", "backupRetention",
             "hasConfirmedMatrixWrites", "showsCustomSources", "sidebarWidth"],
            KeysOf(encoded));
    }

    [Fact]
    public void HealthDtoRendersStructuredFailureInsteadOfItsStaleSnapshot()
    {
        var health = new HealthResult(
            HealthStatus.Failed,
            DateTimeOffset.UnixEpoch,
            null,
            [],
            "stale words",
            null,
            0.1,
            null,
            null)
        {
            Failure = HealthFailureReason.TimedOut(1.2),
        };

        var encoded = Encode(health.ToDto());
        Assert.Equal(
            "The server did not answer within 2 seconds.",
            encoded.GetProperty("message").GetString());
    }

    [Fact]
    public void ProjectClientShortNameIsNullableAndExplicitOnTheWire()
    {
        var encoded = Encode(new ClientDto(
            "custom.00000000-0000-0000-0000-000000000001",
            "Claude Code · …\\shop",
            "…\\shop",
            "client-claude-code",
            "ready",
            @"C:\Users\you\.claude.json",
            "JSON",
            "Read only.",
            1,
            "Workspace source.",
            true,
            "workspace",
            @"C:\Users\you\Projects\shop",
            NoToolBudget));

        Assert.Equal("…\\shop", encoded.GetProperty("shortName").GetString());
        Assert.Equal("Claude Code · …\\shop", encoded.GetProperty("displayName").GetString());
    }

    /// <summary>
    /// The matrix header and the client screen read these keys straight off the
    /// client, and <c>unmeasuredServerIDs</c> is the one that decides whether the
    /// figure gets its <c>≥</c>.
    /// </summary>
    [Fact]
    public void AClientCarriesItsToolBudgetUnderTheSharedKeys()
    {
        var encoded = Encode(new ClientDto(
            "vsCode", "VS Code", null, "client-vscode", "ready",
            @"%APPDATA%\Code\User\mcp.json", "JSON", "Presence.", 3, "JSONC.", false,
            "global", null,
            new ClientToolBudgetDto(
                ToolCount: 137,
                MaskedToolCount: 0,
                UnmeasuredServerIDs: ["github-remote"],
                Limit: 128,
                State: "over",
                PastLimitSummary: "VS Code allows at most 128 tools in one chat request.")));

        Assert.Equal(
            ["id", "displayName", "shortName", "iconAsset", "state", "configPathDisplay",
             "configFormatDisplay", "offSwitchSummary", "serverCount", "schemaQuirks",
             "isReadOnly", "configurationScope", "scopeLabel", "toolBudget", "toolSwitchSummary",
             "canRestart", "restartCaveat", "isRepositoryFile", "toolLoading", "supportsGateway"],
            KeysOf(encoded));
        var budget = encoded.GetProperty("toolBudget");
        Assert.Equal(
            ["toolCount", "maskedToolCount", "unmeasuredServerIDs", "limit", "state",
             "pastLimitSummary"],
            KeysOf(budget));
        Assert.Equal("over", budget.GetProperty("state").GetString());

        // No cap is a count with nulls beside it, not a missing object.
        var uncapped = Encode(NoToolBudget);
        Assert.Equal(JsonValueKind.Null, uncapped.GetProperty("limit").ValueKind);
        Assert.Equal(JsonValueKind.Null, uncapped.GetProperty("state").ValueKind);
    }

    /// <summary>
    /// Roadmap §16 and §12: the client screen's second tile reads <c>toolLoading.mode</c>,
    /// and the Health note reads <c>isRepositoryFile</c>. Only a built-in client can be
    /// documented to defer; a repository file inherits nothing.
    /// </summary>
    [Fact]
    public void AClientSaysHowItLoadsToolsAndWhetherItIsARepositoryFile()
    {
        static DiscoveredClient Client(ClientKey id, bool readOnly, bool repository) => new(
            id, "Client", "client-custom", true, true, "path", "JSON", "Off.", 1, "Quirks.", readOnly,
            ConfigurationScope.Workspace, "shop", IsRepositoryFile: repository);
        static ClientToolBudget Budget(ClientKey id) => new(id, 0, 0, [], null, null);

        var claudeCode = Encode(Client(ClientId.ClaudeCode, false, false).ToDto(Budget(ClientId.ClaudeCode)));
        Assert.Equal(["mode", "note"], KeysOf(claudeCode.GetProperty("toolLoading")));
        Assert.Equal("deferred", claudeCode.GetProperty("toolLoading").GetProperty("mode").GetString());
        Assert.Contains("tool search", claudeCode.GetProperty("toolLoading").GetProperty("note").GetString(), StringComparison.Ordinal);
        Assert.False(claudeCode.GetProperty("isRepositoryFile").GetBoolean());

        var cursor = Encode(Client(ClientId.Cursor, false, false).ToDto(Budget(ClientId.Cursor)));
        Assert.Equal("unknown", cursor.GetProperty("toolLoading").GetProperty("mode").GetString());
        Assert.Equal(JsonValueKind.Null, cursor.GetProperty("toolLoading").GetProperty("note").ValueKind);

        var repositoryId = ClientKey.Custom(Guid.NewGuid());
        var repository = Encode(Client(repositoryId, true, true).ToDto(Budget(repositoryId)));
        Assert.True(repository.GetProperty("isRepositoryFile").GetBoolean());
        Assert.Equal("unknown", repository.GetProperty("toolLoading").GetProperty("mode").GetString());
        Assert.False(repository.GetProperty("supportsGateway").GetBoolean());
    }

    /// <summary>The page hides “Use Gateway…” on <c>false</c>, so only OpenCode may say it.</summary>
    [Fact]
    public void OnlyAClientWhoseEntriesGatewayCannotWriteSaysSo()
    {
        foreach (var id in ClientIds.All)
        {
            var client = new DiscoveredClient(
                id, "Client", "client-custom", true, true, "path", "JSON", "Off.", 1, "Quirks.", false,
                ConfigurationScope.Global, "");
            var encoded = Encode(client.ToDto(new ClientToolBudget(id, 0, 0, [], null, null)));
            Assert.Equal(id != ClientId.OpenCode, encoded.GetProperty("supportsGateway").GetBoolean());
        }
    }

    [Fact]
    public void TheEnvelopeWrapsDataUnderItsDeclaredType()
    {
        var json = Envelope.Success(
            new AppInfoDto("1.0", "1", ["config.read"], "Windows", "Credential Manager"));
        using var document = JsonDocument.Parse(json);

        Assert.True(document.RootElement.GetProperty("ok").GetBoolean());
        var data = document.RootElement.GetProperty("data");
        Assert.Equal(
            ["version", "build", "capabilities", "platformDisplayName", "secretStoreDisplayName"],
            KeysOf(data));
    }

    [Fact]
    public void UpdateCheckKeepsTheSharedWireShape()
    {
        var encoded = Encode(new UpdateCheckDto(
            Status: "updateAvailable",
            CurrentVersion: "1.0.4",
            LatestVersion: "1.0.5",
            CheckedAt: 1800000000,
            ReleaseNotesURL: "https://kytto.jakubhecht.sk/changelog.php",
            Sha256: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"));

        Assert.Equal(
            ["status", "currentVersion", "latestVersion", "checkedAt", "releaseNotesURL", "sha256"],
            KeysOf(encoded));
    }

    /// <summary>
    /// The web layer names the credential store from what native reports, so the
    /// shared secrets screen never has a macOS product name written into it (§3.2).
    /// </summary>
    [Fact]
    public void TheCredentialStoreIsNamedByNativeAndNeverSpelledKeychain()
    {
        var json = Envelope.Success(
            new AppInfoDto("1.0", "1", [], "Windows", "Credential Manager"));

        Assert.Contains("\"secretStoreDisplayName\":\"Credential Manager\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("eychain", json, StringComparison.Ordinal);
    }

    /// <summary>
    /// The field says what Kytto holds, not which OS product holds it — the same
    /// key is read by a page that also runs on a Mac.
    /// </summary>
    [Fact]
    public void ASecretSaysWhetherItIsStoredWithoutNamingThePlatformsStore()
    {
        var encoded = Encode(new SecretRecordDto(
            Id: "github_token-9f3c",
            Key: "GITHUB_TOKEN",
            MaskedValue: "ghp_••••••1234",
            Usages: [],
            IsInSecretStore: true,
            IsShared: false,
            Exposure: []));

        Assert.Equal(
            ["id", "key", "maskedValue", "usages", "isInSecretStore", "isShared", "exposure"],
            KeysOf(encoded));
    }

    [Fact]
    public void AFailureIsDataWithACodeTheUiCanBranchOn()
    {
        var json = Envelope.Failure(new BadArgumentException("Unknown client wat."));
        using var document = JsonDocument.Parse(json);

        Assert.False(document.RootElement.GetProperty("ok").GetBoolean());
        var error = document.RootElement.GetProperty("error");
        // Nothing in the UI branches on this, but anonymous diagnostics report the
        // code and nothing else, so a bad payload has to be distinguishable from a
        // genuine internal fault.
        Assert.Equal("badArgument", error.GetProperty("code").GetString());
        Assert.Equal("Unknown client wat.", error.GetProperty("message").GetString());
    }

    /// <summary>
    /// A package safety check reaches the page with the same keys the macOS
    /// <c>PackageSafetyDTO</c> writes, the npm deprecation message included.
    /// </summary>
    [Fact]
    public void APackageSafetyCheckCarriesItsDeprecation()
    {
        var report = new Kytto.Core.Doctor.PackageSafetyReport(
            Kytto.Core.Model.PackageEcosystem.Npm, "@modelcontextprotocol/server-slack", null,
            [new("MAL-2026-1", null)], new Dictionary<string, string> { ["postinstall"] = "node x.js" },
            DateTimeOffset.FromUnixTimeSeconds(1_000), "Package no longer supported.");
        var encoded = Encode(report.ToDto());

        Assert.Equal(
            ["packageName", "version", "advisoryIDs", "malware", "installScripts", "deprecated", "checkedAt"],
            KeysOf(encoded));
        Assert.Equal("Package no longer supported.", encoded.GetProperty("deprecated").GetString());

        var clean = Encode((report with { Deprecation = null }).ToDto());
        Assert.Equal(JsonValueKind.Null, clean.GetProperty("deprecated").ValueKind);
    }

    /// <summary>
    /// The package pin rides on the executable pin's preview. The web layer reads
    /// <c>action</c> to choose the sheet and echoes <c>version</c> back to apply, so
    /// a misspelled key here would pin nothing, or the wrong thing, without an error.
    /// </summary>
    [Fact]
    public void ADoctorFixPreviewCarriesThePackagePin()
    {
        var encoded = Encode(new DoctorFixPreviewDto(
            ServerID: "github",
            ServerName: "GitHub",
            CurrentCommand: "npx",
            ReplacementCommand: "npx",
            ClientIDs: ["codex", "cursor"],
            Action: "pinPackageVersion",
            PackageName: "@modelcontextprotocol/server-github",
            Version: "2025.4.8",
            ArgumentChanges: [new DoctorArgumentChangeDto(
                "cursor",
                "@modelcontextprotocol/server-github",
                "@modelcontextprotocol/server-github@2025.4.8")]));

        Assert.Equal(
            ["serverID", "serverName", "currentCommand", "replacementCommand", "clientIDs",
             "action", "packageName", "version", "argumentChanges"],
            KeysOf(encoded));
        Assert.Equal(
            ["clientID", "current", "replacement"],
            KeysOf(encoded.GetProperty("argumentChanges")[0]));

        var payload = JsonSerializer.Deserialize<DoctorFixPayload>(
            """{ "serverID": "github", "action": "pinPackageVersion", "version": "2025.4.8" }""",
            Envelope.Json);
        Assert.NotNull(payload);
        Assert.Equal(Kytto.Core.Doctor.DoctorAction.PinPackageVersion, payload.RequestedAction());
        Assert.Equal("2025.4.8", payload.Version);

        // The executable pin predates `action`, and the page may still send only the id.
        var legacy = JsonSerializer.Deserialize<DoctorFixPayload>("""{ "serverID": "github" }""", Envelope.Json);
        Assert.NotNull(legacy);
        Assert.Equal(Kytto.Core.Doctor.DoctorAction.PinResolvedCommand, legacy.RequestedAction());
        Assert.Throws<BadArgumentException>(() => (legacy with { Action = "runHealthCheck" }).RequestedAction());

        // A pin that cannot be honoured yet is state, not a bad request.
        using var failure = JsonDocument.Parse(Envelope.Failure(new PackagePinStateException("Check first.")));
        Assert.Equal("appState", failure.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    /// <summary>
    /// The payloads travel the other way, so the same spelling has to decode.
    /// </summary>
    [Fact]
    public void PayloadsDecodeFromWhatTheWebLayerSends()
    {
        const string Sent = """
            { "draft": { "name": "memory", "transport": "stdio", "command": "npx",
                         "args": ["-y", "server-memory"],
                         "env": [{ "key": "TOKEN", "value": null }], "url": "" },
              "clientIDs": ["cursor", "claudeCode"] }
            """;

        var payload = JsonSerializer.Deserialize<CreateServerPayload>(Sent, Envelope.Json);
        Assert.NotNull(payload);
        Assert.Equal(["cursor", "claudeCode"], payload.ClientIDs);

        var draft = payload.Draft.MakeDraft();
        Assert.Equal("memory", draft.Name);
        Assert.Equal("npx", draft.Command);
        Assert.Equal(["-y", "server-memory"], draft.Args);
        // Null means "keep whatever is already in the config" — an empty string
        // would overwrite a real token (§6).
        Assert.Null(draft.Env[0].Value);
    }

    /// <summary>
    /// Field-level before/after (§7.10). The web reads <c>details[].path</c>,
    /// <c>before</c>, <c>after</c> and <c>explanation</c> straight off the wire; a key
    /// that moves renders a blank block rather than failing.
    /// </summary>
    [Fact]
    public void ContractChangesCarryOptionalFieldDetailsUnderTheSharedKeys()
    {
        var changes = ContractGuard.Changes(
            [new ToolSummary("write", "before", """{"properties":{"dry_run":{"default":true}}}"""),
             new ToolSummary("gone", null)],
            [new ToolSummary("write", "after", """{"properties":{"dry_run":{"default":false}}}"""),
             new ToolSummary("new", null)]);
        var alert = new ContractAlert("write", "write", DateTimeOffset.UnixEpoch, changes);

        var encoded = Encode(alert.ToDto());
        Assert.Equal(["serverID", "serverName", "changedAt", "changes", "reviewToken"], KeysOf(encoded));
        Assert.Equal(ContractGuard.ReviewToken(changes), encoded.GetProperty("reviewToken").GetString());
        var wire = encoded.GetProperty("changes");
        Assert.Equal(
            ["kind", "severity", "toolName", "summary", "details",
             "compatibility", "compatibilityReason", "security", "securityReason"],
            KeysOf(wire[0]));
        // The two labels of roadmap §18, in the spellings serverDetail.js reads.
        var labelled = wire.EnumerateArray().First(change => change.GetProperty("kind").GetString() == "toolAdded");
        Assert.Equal("compatible", labelled.GetProperty("compatibility").GetString());
        Assert.Equal("review", labelled.GetProperty("security").GetString());
        Assert.Equal("warning", labelled.GetProperty("severity").GetString());
        var gone = wire.EnumerateArray().First(change => change.GetProperty("kind").GetString() == "toolRemoved");
        Assert.Equal("breaking", gone.GetProperty("compatibility").GetString());
        Assert.Equal("none", gone.GetProperty("security").GetString());
        Assert.Equal(JsonValueKind.Null, gone.GetProperty("securityReason").ValueKind);

        // A removed or added tool has no field details, written as null and not omitted.
        var removed = wire.EnumerateArray().First(change => change.GetProperty("kind").GetString() == "toolRemoved");
        Assert.Equal(JsonValueKind.Null, removed.GetProperty("details").ValueKind);

        var description = wire.EnumerateArray().First(change => change.GetProperty("kind").GetString() == "descriptionChanged");
        var field = description.GetProperty("details")[0];
        Assert.Equal(["path", "before", "after", "explanation"], KeysOf(field));
        Assert.Equal("description", field.GetProperty("path").GetString());
        Assert.Equal("before", field.GetProperty("before").GetString());
        Assert.Equal("after", field.GetProperty("after").GetString());
        Assert.Equal(JsonValueKind.Null, field.GetProperty("explanation").ValueKind);

        var schema = wire.EnumerateArray().First(change => change.GetProperty("kind").GetString() == "inputSchemaChanged");
        var guard = schema.GetProperty("details")[0];
        Assert.Equal("inputSchema/properties/dry_run/default", guard.GetProperty("path").GetString());
        Assert.Equal("true", guard.GetProperty("before").GetString());
        Assert.Contains("actual enforcement", guard.GetProperty("explanation").GetString(), StringComparison.Ordinal);

        // A change recorded before 1.0.8 has no details; it still encodes, as null.
        // One from before 1.0.9.5 has no labels either, and the UI shows its severity.
        var legacy = Encode(new ContractChangeDto("inputSchemaChanged", "breaking", "write", "Input schema changed"));
        Assert.Equal(JsonValueKind.Null, legacy.GetProperty("details").ValueKind);
        Assert.Equal(JsonValueKind.Null, legacy.GetProperty("compatibility").ValueKind);
        Assert.Equal(JsonValueKind.Null, legacy.GetProperty("security").ValueKind);
    }

    /// <summary>
    /// Remote sign-in sends only an opaque server id, and nothing but state comes
    /// back: no URL, code, token or client ID has a field to travel in.
    /// </summary>
    [Fact]
    public void RemoteSignInCommandsTakeOnlyAServerIdAndHealthCarriesNoCredentialFields()
    {
        var payload = JsonSerializer.Deserialize<HealthCheckPayload>("""{ "serverID": "remote" }""", Envelope.Json);
        Assert.Equal("remote", payload!.ServerID);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<HealthCheckPayload>("{}", Envelope.Json));

        var health = new HealthResult(
            HealthStatus.NeedsAuthorization, DateTimeOffset.UnixEpoch, null, [], null, null, 0, null, null)
        {
            Failure = HealthFailureReason.RemoteHttp(RemoteHttpFailure.AuthorizationRequired),
            EnvironmentSource = "Streamable HTTP",
        };
        var encoded = Encode(health.ToDto());

        Assert.Equal("needsAuthorization", encoded.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, encoded.GetProperty("authorizationURL").ValueKind);
        Assert.Equal("Streamable HTTP", encoded.GetProperty("environmentSource").GetString());
        Assert.Contains("requires authorization", encoded.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(
            KeysOf(encoded),
            key => key.Contains("token", StringComparison.OrdinalIgnoreCase) ||
                   key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
                   key.Contains("client", StringComparison.OrdinalIgnoreCase) ||
                   key.Contains("code", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A stored health result renders its wording when it is sent, so a remote failure
    /// recorded by an earlier run still reads in the current words (§7.3).
    /// </summary>
    [Fact]
    public void ARemoteFailureRendersFromItsStructuredReasonAndKeepsNothingTheServerSaid()
    {
        var health = new HealthResult(
            HealthStatus.Failed, DateTimeOffset.UnixEpoch, null, [], "stale words", null, 0, null, null)
        {
            Failure = HealthFailureReason.RemoteHttp(RemoteHttpFailure.HttpStatus, 403),
        };

        Assert.Equal(
            "The remote server returned HTTP 403.",
            Encode(health.ToDto()).GetProperty("message").GetString());

        Assert.DoesNotContain("stale words", health.CurrentMessage, StringComparison.Ordinal);
    }

    /// <summary>
    /// Portable setup crosses as names, counts and an opaque id (§7.13). A wrong key
    /// here renders a blank preview sheet, so every shape the page reads is pinned.
    /// </summary>
    [Fact]
    public void PortableSetupRepliesCarryExactlyTheKeysThePageReads()
    {
        Assert.Equal(
            ["cancelled", "serverCount", "profileCount", "warnings"],
            KeysOf(Encode(new PortableExportDto(false, 3, 1, ["Plugins were not copied."]))));
        Assert.Equal(
            ["cancelled", "serverCount", "profileCount", "warnings"],
            KeysOf(Encode(PortableExportDto.CancelledExport)));
        Assert.True(Encode(PortableExportDto.CancelledExport).GetProperty("cancelled").GetBoolean());

        var preview = Encode(new PortableImportPreviewDto(
            "opaque-preview", ["memory"], ["Coding"], ["cursor"], [@"%USERPROFILE%\.cursor\mcp.json"], 1,
            ["All imported servers start switched off."], Enabled: false));
        Assert.Equal(
            ["id", "serverNames", "profileNames", "targetClients", "pathDisplays",
             "pendingContractCount", "warnings", "enabled"],
            KeysOf(preview));
        Assert.False(preview.GetProperty("enabled").GetBoolean());

        // Absent preview (cancelled) is a null, not an object with empty fields.
        Assert.Equal("null", JsonSerializer.Serialize<PortableImportPreviewDto?>(null, Envelope.Json));

        var payload = JsonSerializer.Deserialize<PortableApplyPayload>(
            """{ "previewID": "opaque-preview" }""", Envelope.Json);
        Assert.Equal("opaque-preview", payload?.PreviewID);
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<PortableApplyPayload>("{}", Envelope.Json));
    }

    [Fact]
    public void PendingContractImportsAreEvidenceWithAnUnknownMatchUntilACheckSaysOtherwise()
    {
        var encoded = Encode(new PendingContractImportsDto(
            [
                new PendingContractImportDto("memory", 2, null),
                new PendingContractImportDto("github", 5, true),
                new PendingContractImportDto("filesystem", 1, false),
            ],
            null));

        Assert.Equal(["entries", "error"], KeysOf(encoded));
        var entries = encoded.GetProperty("entries");
        Assert.Equal(["serverID", "toolCount", "matching"], KeysOf(entries[0]));
        // Three states, spelled three ways: unknown is null, never false.
        Assert.Equal(JsonValueKind.Null, entries[0].GetProperty("matching").ValueKind);
        Assert.Equal(JsonValueKind.True, entries[1].GetProperty("matching").ValueKind);
        Assert.Equal(JsonValueKind.False, entries[2].GetProperty("matching").ValueKind);
        Assert.Equal(JsonValueKind.Null, encoded.GetProperty("error").ValueKind);

        var failed = Encode(new PendingContractImportsDto([], "Imported contract fingerprints could not be read."));
        Assert.Equal("Imported contract fingerprints could not be read.", failed.GetProperty("error").GetString());
    }

    [Fact]
    public void TheStateEndsWithPendingContractImportsAndTheDefinitionSources()
    {
        var encoded = Encode(EmptyState with
        {
            PendingContractImports = new PendingContractImportsDto([], null),
        });

        Assert.Equal(
            ["pendingContractImports", "definitions", "launchReviews", "launchReviewStorageError"],
            KeysOf(encoded).TakeLast(4));
        Assert.Equal(
            ["entries", "error"],
            KeysOf(encoded.GetProperty("pendingContractImports")));
    }

    [Fact]
    public void APortableSetupFailureIsDataWithItsOwnCodeAndAMessageThatNamesNoValue()
    {
        using var failure = JsonDocument.Parse(Envelope.Failure(PortableSetupException.Conflict("memory in cursor")));
        Assert.Equal("portableSetup", failure.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(
            "memory in cursor already exists. The import left it untouched.",
            failure.RootElement.GetProperty("error").GetProperty("message").GetString());
    }

    private static StateDto EmptyState => new(
        [], [], [], new Dictionary<string, int>(), [], [], [], []);

    private static ClientToolBudgetDto NoToolBudget => new(0, 0, [], null, null, null);
}
