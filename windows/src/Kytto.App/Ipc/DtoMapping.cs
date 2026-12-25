using Kytto.Core.Clients;
using Kytto.Core;
using Kytto.Core.Doctor;
using Kytto.Core.Health;
using Kytto.Core.Gateway;
using Kytto.Core.Model;
using Kytto.Core.Profiles;
using Kytto.Core.Settings;
using Kytto.Core.Updates;

namespace Kytto.App.Ipc;

/// <summary>
/// Turns the core model into what crosses the boundary.
/// </summary>
/// <remarks>
/// The two rules <c>Dto.cs</c> states are enforced here rather than hoped for at
/// every call site: no secret value is copied across, and no path is sent that the
/// web layer would have to interpret.
/// </remarks>
internal static class DtoMapping
{
    internal static ClientDto ToDto(this DiscoveredClient client, ClientToolBudget toolBudget) => new(
        Id: client.Id.Raw(),
        DisplayName: client.DisplayName,
        ShortName: client.ShortName,
        IconAsset: client.IconAsset,
        State: (client.IsReadOnly, client.IsInstalled, client.ConfigExists) switch
        {
            (_, true, true) => "ready",
            (true, _, false) => "noConfig",
            (_, true, false) => "noConfig",
            // A config that outlived its client. Shown rather than hidden.
            (_, false, true) => "orphanedConfig",
            _ => "notInstalled",
        },
        ConfigPathDisplay: client.ConfigPathDisplay,
        ConfigFormatDisplay: client.ConfigFormatDisplay,
        OffSwitchSummary: client.OffSwitchSummary,
        ServerCount: client.ServerCount,
        SchemaQuirks: client.SchemaQuirks,
        IsReadOnly: client.IsReadOnly,
        ConfigurationScope: client.ConfigurationScope.Raw(),
        ScopeLabel: string.IsNullOrWhiteSpace(client.ScopeLabel) ? null : client.ScopeLabel,
        ToolBudget: toolBudget.ToDto(),
        ToolSwitchSummary: client.IsReadOnly || client.Id.BuiltIn is not { } builtIn
            ? null
            : ClientRegistry.Descriptor(builtIn).ToolSwitch?.Summary,
        CanRestart: CanRestart(client),
        RestartCaveat: CanRestart(client) && client.Id.BuiltIn is { } caveated
            ? ClientRegistry.Descriptor(caveated).RestartCaveat
            : null,
        IsRepositoryFile: client.IsRepositoryFile,
        ToolLoading: ToolLoadingOf(client),
        SupportsGateway: SupportsGateway(client));

    /// <summary>The same condition the Gateway migration refuses on (§3.3).</summary>
    internal static bool SupportsGateway(DiscoveredClient client) =>
        !client.IsReadOnly && client.Id.BuiltIn is { } builtIn
        && ClientRegistry.Descriptor(builtIn) is { EditableServerMap: not null } descriptor
        && descriptor.ServerSchema.Shape == ServerSchema.EntryShape.McpServers;

    /// <summary>Whether a client sends every tool definition up front (roadmap §16).</summary>
    /// <remarks>
    /// Built-ins only: a read-only source inherits nothing here, and an unknown answer
    /// is shown as unknown.
    /// </remarks>
    internal static ToolLoadingDto ToolLoadingOf(DiscoveredClient client)
    {
        var loading = client.IsReadOnly || client.Id.BuiltIn is not { } builtIn
            ? ToolLoading.Unknown
            : ClientRegistry.Descriptor(builtIn).ToolLoading;
        return new ToolLoadingDto(loading.Mode, loading.Note);
    }

    /// <summary>An installed desktop app that reads its configuration only at launch (issue #14).</summary>
    internal static bool CanRestart(DiscoveredClient client) =>
        client.IsInstalled && client.Id.BuiltIn is { } builtIn && ClientRegistry.Descriptor(builtIn).RestartsWithApp;

    internal static ClientToolBudgetDto ToDto(this ClientToolBudget budget) => new(
        ToolCount: budget.ToolCount,
        MaskedToolCount: budget.MaskedToolCount,
        UnmeasuredServerIDs: budget.UnmeasuredServerIDs,
        Limit: budget.Limit?.MaxTools,
        State: budget.State?.Raw(),
        PastLimitSummary: budget.Limit?.PastLimitSummary);

    /// <summary>
    /// Every client with its tool count against its cap. The route store is read
    /// once here rather than once per client.
    /// </summary>
    internal static ClientDto[] ClientDtos(
        this AppModel model,
        DiscoveryResult current,
        IReadOnlyList<GatewayRoute>? routes = null)
    {
        routes ??= model.GatewayRoutes();
        return current.Clients
            .Select(client => client.ToDto(AppModel.ToolBudgetFor(client, current, routes)))
            .ToArray();
    }

    internal static PackageSafetyDto ToDto(this PackageSafetyReport report) => new(
        PackageName: report.PackageName,
        Version: report.Version,
        AdvisoryIDs: report.Advisories.Select(advisory => advisory.Id).ToArray(),
        Malware: report.Advisories.Any(advisory => advisory.IsMalware),
        InstallScripts: report.InstallScripts.Keys.Order(StringComparer.Ordinal).ToArray(),
        Deprecated: report.Deprecation,
        CheckedAt: report.CheckedAt.ToUnixTimeMilliseconds() / 1000.0);

    internal static ServerDto ToDto(this Server server) => server.ToDto(null);

    internal static ServerDto ToDto(this Server server, PackageSafetyReport? packageSafety) => new(
        Id: server.Id,
        Name: server.Name,
        Transport: server.Transport.Raw(),
        CommandSummary: server.CommandSummary,
        Command: server.Command,
        Args: server.Args,
        // Keys and a flag. The value stays in C# until it is injected at spawn
        // time (§6) — this is the line it must never cross.
        Env: server.Env.Select(entry => new EnvEntryDto(entry.Key, entry.HasValue)).ToArray(),
        Url: server.Url,
        EnabledIn: server.EnabledIn.ToDictionary(
            pair => pair.Key.Raw(),
            pair => pair.Value.Raw()),
        OriginKind: server.Origin.Kind,
        IsBundled: server.IsBundled,
        // Display metadata only. The plugin root, data directory, working directory
        // and launch variables are native launch context and never cross (§4).
        Source: server.Origin.Source.ToDto(),
        HasRelativePath: server.HasRelativePath,
        Health: server.Health?.ToDto(),
        TokenWeight: server.TokenWeight?.ToDto(),
        Provenance: server.Provenance.ToDto(),
        ToolsOff: server.ToolFilters.ToDictionary(
            pair => pair.Key.Raw(),
            pair => pair.Value.OffTools(KnownToolNames(server))),
        LockedTools: server.ToolFilters.ToDictionary(
            pair => pair.Key.Raw(),
            pair => pair.Value.LockedTools(KnownToolNames(server))),
        PackageSafety: packageSafety?.ToDto(),
        ToolNameTokens: server.KnownTools.Count == 0
            ? null
            : TokenWeight.NameTokens(server.KnownTools.Select(tool => tool.Name)));

    /// <summary>The tools a server is known to offer, each name once.</summary>
    private static IReadOnlyList<string> KnownToolNames(Server server) =>
        server.KnownTools.Select(tool => tool.Name).Distinct(StringComparer.Ordinal).ToArray();

    internal static ServerSourceDto ToDto(this ServerSource source) => new(
        Kind: source.Kind,
        DisplayName: source.DisplayName,
        Version: source.Version,
        ReadOnly: source.ReadOnly);

    internal static ProvenanceDto ToDto(this ServerProvenance provenance) => new(
        SourceKind: provenance.SourceKind,
        PackageName: provenance.PackageName,
        SourceURL: provenance.SourceURL,
        InstalledVersion: provenance.InstalledVersion,
        LatestVersion: provenance.LatestVersion,
        LatestCheckedAt: provenance.LatestCheckedAt?.ToUnixTimeMilliseconds() / 1000.0,
        Confidence: provenance.Confidence,
        MaintenanceState: provenance.MaintenanceState);

    internal static HealthDto ToDto(this HealthResult health) => new(
        Status: health.StatusRaw,
        CheckedAt: health.CheckedAt.ToUnixTimeMilliseconds() / 1000.0,
        ToolCount: health.ToolCount,
        Tools: health.Tools.Select(tool => new ToolSummaryDto(
            tool.Name,
            tool.Description,
            tool.InputSchemaJSON ?? "{}",
            new ToolAnnotationsDto(
                tool.Annotations?.ReadOnlyHint,
                tool.Annotations?.DestructiveHint,
                tool.Annotations?.IdempotentHint,
                tool.Annotations?.OpenWorldHint),
            tool.TokenCount)).ToArray(),
        Message: health.CurrentMessage,
        Stderr: health.Stderr,
        DurationSeconds: health.DurationSeconds,
        ServerName: health.ServerName,
        ServerVersion: health.ServerVersion,
        ProtocolVersion: health.ProtocolVersion,
        CapabilityNames: health.CapabilityNames ?? [],
        PromptCount: health.PromptCount,
        ResourceCount: health.ResourceCount,
        InspectionNotes: health.InspectionNotes ?? [],
        ResolvedCommand: health.ResolvedCommand,
        EnvironmentSource: health.EnvironmentSource,
        AuthorizationURL: health.AuthorizationURL);

    internal static TokenWeightDto ToDto(this TokenWeight weight) => new(
        Estimate: weight.Estimate,
        Method: weight.Method,
        IsMeasured: weight.IsMeasured,
        MeasuredAt: weight.MeasuredAt.ToUnixTimeMilliseconds() / 1000.0,
        PercentOfContext: weight.PercentOfContext,
        ReferenceContextWindow: TokenWeight.ReferenceContextWindow);

    internal static DiagnosticDto ToDto(this Diagnostic diagnostic) => new(
        Severity: diagnostic.SeverityRaw,
        ClientID: diagnostic.ClientID?.Raw(),
        PathDisplay: diagnostic.PathDisplay,
        Message: diagnostic.Message);

    internal static GatewayRouteDto ToDto(this GatewayRoute route) => new(
        Id: route.Id,
        ServerID: route.ServerID,
        ServerName: route.ServerName,
        ClientID: route.ClientID.Raw(),
        CreatedAt: route.CreatedAt.ToUnixTimeMilliseconds() / 1000.0,
        ExposedTools: route.ExposedTools);

    internal static GatewayMigrationPreviewDto ToDto(this GatewayMigrationPreview preview) => new(
        RouteID: preview.RouteID,
        ServerID: preview.ServerID,
        ServerName: preview.ServerName,
        ClientID: preview.ClientID.Raw(),
        PathDisplay: preview.PathDisplay,
        FormatDisplay: preview.FormatDisplay,
        DirectDefinitionPreview: preview.DirectDefinitionPreview,
        GatewayDefinitionPreview: preview.GatewayDefinitionPreview,
        EnvironmentKeys: preview.EnvironmentKeys);

    internal static DoctorServerReportDto ToDto(this DoctorServerReport report) => new(
        report.ServerID,
        report.ServerName,
        report.Findings.Select(finding => new DoctorFindingDto(
            finding.Code,
            Raw(finding.Severity),
            finding.Title,
            finding.Detail,
            finding.Remediation,
            finding.Action is { } action ? Raw(action) : null,
            finding.RouteID)).ToArray());

    internal static ContractAlertDto ToDto(this ContractAlert alert) => new(
        alert.ServerID,
        alert.ServerName,
        alert.ChangedAt.ToUnixTimeMilliseconds() / 1000.0,
        alert.Changes.Select(change => new ContractChangeDto(
            Raw(change.Kind),
            Raw(change.Severity),
            change.ToolName,
            change.Summary,
            change.Details?.Select(field => new ContractFieldChangeDto(
                field.Path,
                field.Before,
                field.After,
                field.Explanation)).ToArray(),
            change.Compatibility is { } compatibility ? Raw(compatibility) : null,
            change.CompatibilityReason,
            change.Security is { } security ? Raw(security) : null,
            change.SecurityReason)).ToArray(),
        alert.ReviewToken);

    internal static DoctorFixPreviewDto ToDto(this DoctorFixPreview preview) => new(
        preview.ServerID,
        preview.ServerName,
        preview.CurrentCommand,
        preview.ReplacementCommand,
        preview.ClientIDs.Select(client => client.Raw()).ToArray(),
        Raw(preview.Action),
        preview.PackageName,
        preview.Version,
        preview.ArgumentChanges
            .Select(change => new DoctorArgumentChangeDto(
                change.ClientID.Raw(),
                change.Current,
                change.Replacement))
            .ToArray());

    internal static UnifyPreviewDto ToDto(this UnifyPreview preview) => new(
        ServerID: preview.ServerID,
        ServerName: preview.ServerName,
        SourceClientID: preview.SourceClientID.Raw(),
        TargetClientIDs: preview.TargetClientIDs.Select(client => client.Raw()).ToArray(),
        SkippedClientIDs: preview.SkippedClientIDs.Select(client => client.Raw()).ToArray(),
        CommandSummary: preview.CommandSummary,
        Url: preview.Url,
        Transport: preview.Transport.Raw(),
        EnvironmentKeys: preview.EnvironmentKeys);

    internal static GatewayActivityDto ToDto(this GatewayActivitySummary summary) => new(
        summary.Events.Select(item => new GatewayEventDto(
            item.EventID,
            item.SessionID,
            item.Timestamp.ToUnixTimeMilliseconds() / 1000.0,
            Raw(item.Kind),
            item.ServerID,
            item.ClientID,
            item.ToolName,
            item.DurationMilliseconds,
            item.Succeeded,
            item.ErrorCode,
            item.ExitCode,
            item.Unexpected,
            item.Reason)).ToArray(),
        summary.TotalSessions,
        summary.CompletedCalls,
        summary.FailedCalls,
        summary.AverageDurationMilliseconds,
        summary.RefusedCalls,
        summary.ServerFailures);

    internal static ProfileDto ToDto(this Profile profile, IReadOnlyList<Server> servers)
    {
        var analysis = ContextOptimizer.Analyze(profile, servers);
        return new ProfileDto(
            profile.Id,
            profile.Name,
            profile.ServerIDs,
            profile.TokenBudget,
            new ContextProfileAnalysisDto(
                analysis.EstimatedTokens,
                analysis.MeasuredServerCount,
                analysis.TotalServerCount,
                analysis.Recommendations.Select(item => new ContextRecommendationDto(
                    Raw(item.Kind),
                    Raw(item.Severity),
                    item.Summary,
                    item.ServerIDs)).ToArray()));
    }

    internal static SettingsDto ToDto(this KyttoSettings settings) => new(
        Theme: settings.ThemeRaw,
        TokenWarningThreshold: settings.TokenWarningThreshold,
        HasCompletedOnboarding: settings.HasCompletedOnboarding,
        BackupRetention: settings.BackupRetention,
        HasConfirmedMatrixWrites: settings.HasConfirmedMatrixWrites,
        ShowsCustomSources: settings.ShowsCustomSources,
        SidebarWidth: settings.SidebarWidth);

    internal static UpdateCheckDto ToDto(this UpdateCheckResult result) => new(
        Status: result.Status switch
        {
            UpdateStatus.UpdateAvailable => "updateAvailable",
            UpdateStatus.UpToDate => "upToDate",
            _ => "skipped",
        },
        CurrentVersion: result.CurrentVersion,
        LatestVersion: result.Release?.Version,
        CheckedAt: result.Release?.CheckedAt.ToUnixTimeMilliseconds() / 1000.0,
        ReleaseNotesURL: result.Release?.ReleaseNotesURL,
        Sha256: result.Release?.Sha256);

    /// <summary>
    /// Everything the matrix needs in one payload, so a write can update the whole
    /// screen from a single reply instead of firing four follow-up commands.
    /// </summary>
    internal static StateDto ToStateDto(this AppModel model)
    {
        var current = model.Current();
        // Read once: the route store is a file, and the clients' tool budgets and the
        // routes the page shows have to agree about what was in it.
        var routes = model.GatewayRoutes();
        return new StateDto(
            Clients: model.ClientDtos(current, routes),
            Servers: current.Servers
                .Select(server => server.ToDto(model.PackageSafetyFor(server)))
                .ToArray(),
            Diagnostics: current.Diagnostics.Select(ToDto).ToArray(),
            PendingRestarts: model.PendingRestarts.ToDictionary(
                pair => pair.Key.Raw(),
                pair => pair.Value),
            GatewayRoutes: routes.Select(ToDto).ToArray(),
            DoctorReports: model.DoctorReports().Select(ToDto).ToArray(),
            ContractAlerts: model.ContractAlerts().Select(ToDto).ToArray(),
            Drift: ServerDrift.Detect(current.Servers).Select(ToDto).ToArray(),
            DismissedRestarts: model.DismissedRestarts
                .Select(client => client.Raw())
                .Order(StringComparer.Ordinal)
                .ToArray(),
            PendingContractImports: model.ToPendingContractImportsDto(),
            Definitions: model.DefinitionInventories().ToDictionary(
                pair => pair.Key,
                pair => pair.Value.ToDto(),
                StringComparer.Ordinal),
            LaunchReviews: model.LaunchReviews.Alerts.Select(ToDto).ToArray(),
            LaunchReviewStorageError: model.LaunchReviews.StorageError);
    }

    internal static DefinitionInventoryDto ToDto(this DefinitionInventory inventory) => new(
        Copies: inventory.Copies
            .Select(copy => new DefinitionCopyDto(
                copy.ClientID, copy.Name, copy.File, copy.Scope, copy.Repository, copy.Transport))
            .ToArray(),
        Priorities: inventory.Priorities
            .Select(priority => new DefinitionPriorityDto(priority.Workspace, priority.Winner, priority.Candidates))
            .ToArray(),
        OverlapsScopes: inventory.OverlapsScopes);

    internal static LaunchReviewDto ToDto(this LaunchReviews.Alert alert) => new(
        Token: alert.Token,
        ServerID: alert.ServerID,
        ClientID: alert.ClientID,
        File: alert.File,
        Scope: alert.Scope,
        ObservedAt: alert.ObservedAt,
        Fields: alert.Fields.Select(field => new LaunchReviewFieldDto(field.Name, field.Before, field.After)).ToArray());

    internal static ProjectCopyPreviewDto ToDto(this ProjectCopyPreview preview) => new(
        Token: preview.Token,
        SourceFile: preview.SourceFile,
        TargetFile: preview.TargetFile,
        Transport: preview.Transport,
        EnvironmentKeys: preview.EnvironmentKeys,
        UnresolvedVariables: preview.UnresolvedVariables,
        Warnings: preview.Warnings,
        Blockers: preview.Blockers);

    internal static ServerDriftDto ToDto(this ServerDrift drift) => new(
        ServerID: drift.ServerID,
        ServerName: drift.ServerName,
        Fields: drift.Fields.Select(field => field.Raw()).ToArray(),
        Variants: drift.Variants.Select(variant =>
        {
            var definition = variant.Definition;
            var command = string.Join(
                ' ',
                (definition.Command is null ? [] : new[] { definition.Command }).Concat(definition.Args));
            return new DriftVariantDto(
                ClientIDs: variant.ClientIDs.Select(id => id.Raw()).ToArray(),
                CommandSummary: definition.Url ?? command,
                Transport: definition.Transport.Raw(),
                Url: definition.Url,
                EnvironmentKeys: definition.EnvironmentKeys,
                IsBundled: definition.IsBundled,
                CanBeSource: variant.CanBeSource);
        }).ToArray(),
        UnwritableClientIDs: drift.UnwritableClientIDs.Select(id => id.Raw()).ToArray());

    private static string Raw(Enum value) => value.ToString() switch
    {
        { Length: 0 } => "",
        var text => char.ToLowerInvariant(text[0]) + text[1..],
    };

    private static string Raw(GatewayEventKind value) => value switch
    {
        GatewayEventKind.SessionStarted => "session.started",
        GatewayEventKind.ToolCallStarted => "tool.call.started",
        GatewayEventKind.ToolCallCompleted => "tool.call.completed",
        GatewayEventKind.ToolCallRefused => "tool.call.refused",
        GatewayEventKind.SessionFailed => "session.failed",
        _ => "session.ended",
    };
}
