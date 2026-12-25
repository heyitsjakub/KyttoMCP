using System.Text;
using System.Security.Cryptography;
using Kytto.Core.Clients;
using Kytto.Core.Gateway;
using Kytto.Core.Health;
using Kytto.Core.Json;
using Kytto.Core.Model;
using Kytto.Core.Settings;
using Kytto.Core.Toml;

namespace Kytto.Core;

public sealed record DiscoveredClient(
    ClientKey Id,
    string DisplayName,
    string IconAsset,
    /// <summary>The application (or CLI) is present on this machine.</summary>
    bool IsInstalled,
    /// <summary>
    /// At least one of the client's config sources exists on disk. A config with no
    /// client is a leftover — <c>~/.cursor</c> outlives uninstalling Cursor — and is
    /// shown rather than silently hidden.
    /// </summary>
    bool ConfigExists,
    string ConfigPathDisplay,
    string ConfigFormatDisplay,
    string OffSwitchSummary,
    int ServerCount,
    string SchemaQuirks,
    bool IsReadOnly,
    ConfigurationScope ConfigurationScope,
    string ScopeLabel,
    string? ShortName = null,
    /// <summary>The client's tool cap, carried from its descriptor. Null when it has none.</summary>
    ClientToolLimit? ToolLimit = null,
    /// <summary>A project file in a folder the user chose; see <see cref="ProjectFolder"/>.</summary>
    bool IsRepositoryFile = false);

public sealed record DiscoveryResult(
    IReadOnlyList<DiscoveredClient> Clients,
    IReadOnlyList<Server> Servers,
    IReadOnlyList<Diagnostic> Diagnostics);

/// <summary>
/// A server that was removed from a client only in order to switch it off.
/// </summary>
/// <remarks>
/// Not in any config file any more, so without it the row would vanish from the
/// matrix and the user would have no way to switch it back on. A parked server is
/// a disabled server, and it is shown as one.
/// </remarks>
public sealed record ParkedEntry(ClientId ClientID, string ServerName, string SourceText);

/// <summary>
/// Reads every client's configuration and normalizes it into one list of servers.
/// </summary>
/// <remarks>
/// Strictly read-only (§6.6): nothing here creates, touches or writes a file,
/// including Kytto's own.
/// </remarks>
public sealed class Discovery
{
    private readonly string _home;
    private DiscoveryReadCache _files = new();
    // Projects whose `.claude\settings*.json` decided which plugins show, filled while a pass runs (§4).
    private readonly HashSet<string> _pluginProjectPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly IAppLocator _locator;
    private readonly IReadOnlyList<ClientDescriptor> _descriptors;
    private readonly IReadOnlyList<CustomConfigSource> _customSources;
    private readonly IReadOnlyList<ParkedEntry> _parked;
    private readonly IReadOnlyDictionary<string, ServerMetadata> _metadata;
    private readonly ClientPathResolver _resolver;

    /// <summary>
    /// Records what every file looked like when it was read, so a later write can
    /// tell whether it still looks the way Kytto last saw it.
    /// </summary>
    private readonly Action<string, string?>? _recordDigest;

    public Discovery(
        string home,
        IAppLocator locator,
        IReadOnlyList<ClientDescriptor>? descriptors = null,
        Action<string, string?>? recordDigest = null,
        IReadOnlyList<ParkedEntry>? parked = null,
        IReadOnlyDictionary<string, ServerMetadata>? metadata = null,
        IReadOnlyDictionary<string, string>? pathOverrides = null,
        IReadOnlyList<CustomConfigSource>? customSources = null,
        IReadOnlyList<ProjectFolder>? projectFolders = null)
    {
        _home = home;
        _locator = locator;
        _descriptors = descriptors ?? ClientRegistry.All;
        _recordDigest = recordDigest;
        _parked = parked ?? [];
        _metadata = metadata ?? new Dictionary<string, ServerMetadata>();
        _resolver = new ClientPathResolver(home, pathOverrides);
        _projectFolders = projectFolders ?? [];
        // Each project file is one more read-only source, after the ones the user
        // attached by hand. Looked up now: a file committed since the last pass
        // gets its column on this one.
        _customSources = [.. customSources ?? [], .. _projectFolders.SelectMany(folder => ProjectFolders.Sources(folder))];
    }

    private readonly IReadOnlyList<ProjectFolder> _projectFolders;

    /// <summary>Every file or installed-package tree whose contents Kytto reads.</summary>
    /// <remarks>
    /// Config files stay exact targets even though their parent directories are
    /// watched underneath: Claude Code keeps one at the profile root, and watching
    /// that whole tree would turn every unrelated file write into a UI refresh.
    /// Package roots remain recursive because manifests can live below them.
    /// </remarks>
    public IReadOnlyList<ConfigWatchTarget> WatchTargets() => WatchTargets(new DiscoveryReadCache());

    private IReadOnlyList<ConfigWatchTarget> WatchTargets(DiscoveryReadCache files)
    {
        var result = new Dictionary<string, ConfigWatchTarget>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in _descriptors)
        {
            foreach (var source in descriptor.Sources)
            {
                switch (source)
                {
                    case ConfigSource.ServerMap map:
                        // The editable map may be redirected in Settings. Reading
                        // and writing already honour that override; watching only
                        // the registry candidates would miss an external edit to
                        // the file Kytto is actually using (§6.4).
                        AddFile(files.ResolveServerMap(_resolver, map.File, descriptor.Id));
                        // Every candidate, not just the one in use: a client
                        // reinstalled the other way starts writing somewhere Kytto
                        // was not watching.
                        foreach (var path in map.File.ResolveAll(_home)) AddFile(path);
                        if (map.Enablement is EnablementStrategy.DenyList deny)
                        {
                            foreach (var path in deny.File.ResolveAll(_home)) AddFile(path);
                        }
                        break;
                    case ConfigSource.ExtensionBundles bundles:
                        foreach (var path in bundles.Directory.ResolveAll(_home)) AddTree(path);
                        foreach (var path in bundles.SettingsDirectory.ResolveAll(_home)) AddTree(path);
                        break;
                    case ConfigSource.RegisteredPlugins { Registry: PluginRegistrySource.ClaudeCode claude }:
                        // Exact files, never the plugin cache: that tree is the
                        // client's to rewrite and watching it would turn every
                        // update it makes into a refresh. A new or changed
                        // installation is a change to the registration.
                        var installed = claude.Installed.Resolve(_home);
                        AddFile(installed);
                        AddFile(claude.Settings.Resolve(_home));
                        foreach (var path in ClaudePluginFiles(installed, files)) AddFile(path);
                        // A project known only from `.claude.json` has its plugin settings read
                        // too, so toggling a plugin there must refresh the matrix as well.
                        foreach (var project in _pluginProjectPaths)
                        {
                            AddFile(Path.Combine(project, ".claude", "settings.json"));
                            AddFile(Path.Combine(project, ".claude", "settings.local.json"));
                        }
                        break;
                    case ConfigSource.RegisteredPlugins { Registry: PluginRegistrySource.Codex codex }:
                        // The registration is the config already watched above; the
                        // cache is where a package arrives, so watch it as a tree.
                        AddFile(files.ResolveServerMap(_resolver, codex.Config, ClientId.Codex));
                        AddTree(_resolver.Resolve(codex.Cache));
                        break;
                }
            }
        }
        foreach (var source in _customSources)
        {
            AddFile(source.Path);
        }
        // Including the files a folder does not have yet, so committing one shows it.
        foreach (var path in _projectFolders.SelectMany(ProjectFolders.CandidatePaths))
        {
            AddFile(path);
        }
        // Recursive Windows watchers already cover changes to known files under their roots.
        var trees = result.Values.Where(target => target.IncludeSubdirectories)
            .Select(target => Path.TrimEndingDirectorySeparator(target.Path) + Path.DirectorySeparatorChar)
            .ToArray();
        foreach (var path in files.RequestedPaths)
        {
            if (!trees.Any(tree => path.StartsWith(tree, StringComparison.OrdinalIgnoreCase))) AddFile(path);
        }
        return result.Values.OrderBy(target => target.Path, StringComparer.Ordinal).ToArray();

        void AddFile(string path)
        {
            var fullPath = Path.GetFullPath(path);
            result[$"file:{fullPath}"] = ConfigWatchTarget.File(fullPath);
        }

        void AddTree(string path)
        {
            var fullPath = Path.GetFullPath(path);
            result[$"tree:{fullPath}"] = ConfigWatchTarget.Tree(fullPath);
        }
    }

    /// <summary>Reads a file and records what it looked like. Null if absent.</summary>
    private string? ReadTracked(string path) => _files.Read(path, _recordDigest);

    public DiscoveryResult Run()
    {
        try { return ReadServers(); }
        finally { _files = new DiscoveryReadCache(); }
    }

    internal (DiscoveryResult Result, IReadOnlyList<GatewayRouteDiagnosis> Diagnoses, IReadOnlyList<ConfigWatchTarget> WatchTargets)
        RunWithGateway(GatewayMigrationService gateway, IReadOnlyList<GatewayRoute> routes, bool watchConfigs)
    {
        try
        {
            var result = ReadServers();
            var diagnoses = gateway.Diagnose(_files, routes);
            return (result, diagnoses, watchConfigs ? WatchTargets(_files) : []);
        }
        finally { _files = new DiscoveryReadCache(); }
    }

    private DiscoveryResult ReadServers()
    {
        _pluginProjectPaths.Clear();
        var clients = new List<DiscoveredClient>();
        var projectClientIDs = new List<ClientKey>();
        var diagnostics = new List<Diagnostic>();
        // Keyed by `Server.Identity`, so the same name in three clients is one row.
        var merged = new Dictionary<string, Server>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var descriptor in _descriptors)
        {
            var configExists = false;
            var countForClient = 0;
            // Project scopes, folded across every source that names one: the shared
            // config's `projects` entry and the plugin registrations can both describe
            // the same project, and it is one scope with one id (§4).
            var projectScopes = new Dictionary<ClientKey, (string Path, List<FoundServer> Servers)>();

            foreach (var source in descriptor.Sources)
            {
                var knownProjects = projectScopes
                    .Select(pair => new ProjectSource(pair.Key, pair.Value.Path, pair.Value.Servers))
                    .ToArray();
                var outcome = Read(source, descriptor, knownProjects);
                diagnostics.AddRange(outcome.Diagnostics);
                configExists = configExists || outcome.SourceExists;

                foreach (var found in outcome.Servers)
                {
                    var key = Server.Identity(found.Name);

                    if (merged.TryGetValue(key, out var existing))
                    {
                        // One cell cannot faithfully describe two competing sources.
                        // Keep the first (explicit config precedes packages) rather
                        // than replace runnable evidence with something else that
                        // happens to share a name.
                        if (existing.DefinitionsByClient.ContainsKey(descriptor.Id))
                        {
                            diagnostics.Add(new Diagnostic(
                                DiagnosticSeverity.Warning,
                                descriptor.Id,
                                descriptor.DisplayName,
                                $"Multiple sources define \"{found.Name}\" in this client. " +
                                "Kytto kept the first definition and did not change either source."));
                            continue;
                        }
                        countForClient++;
                        // The disagreement itself is not reported here any more.
                        // Every client's copy is kept, so `ServerDrift` can say which
                        // clients differ and in what — a diagnostic in the footer
                        // could only say that something, somewhere, did.
                        existing.EnabledIn[descriptor.Id] = found.Enablement;
                        existing.DefinitionsByClient[descriptor.Id] =
                            ClientDefinition.From(found.Server);
                        if (found.Location is { } location) existing.Locations[descriptor.Id] = location;
                        if (found.Server.ToolFilters.TryGetValue(descriptor.Id, out var toolFilter))
                        {
                            existing.ToolFilters[descriptor.Id] = toolFilter;
                        }
                    }
                    else
                    {
                        countForClient++;
                        var server = found.Server;
                        server.EnabledIn[descriptor.Id] = found.Enablement;
                        server.DefinitionsByClient[descriptor.Id] =
                            ClientDefinition.From(found.Server);
                        if (found.Location is { } location) server.Locations[descriptor.Id] = location;
                        merged[key] = server;
                        order.Add(key);
                    }
                }

                foreach (var project in outcome.Projects)
                {
                    if (!projectScopes.TryGetValue(project.ClientID, out var scope))
                    {
                        scope = (project.Path, []);
                        projectScopes[project.ClientID] = scope;
                    }
                    foreach (var found in project.Servers)
                    {
                        if (scope.Servers.Any(held =>
                                Server.Identity(held.Name) == Server.Identity(found.Name)))
                        {
                            diagnostics.Add(new Diagnostic(
                                DiagnosticSeverity.Warning,
                                project.ClientID,
                                _resolver.DisplayServerMap(
                                    descriptor.EditableServerMap?.File ?? descriptor.Sources[0].Path,
                                    descriptor.Id),
                                $"Multiple sources define \"{found.Name}\" in Claude Code project " +
                                $"\"{project.Path}\". Kytto kept the first definition and did not " +
                                "change either source."));
                            continue;
                        }
                        scope.Servers.Add(found);
                    }
                }
            }

            // Named only now that every source has had its say: a plugin registration
            // can add a scope the shared config never mentioned, and the smallest
            // distinguishing suffix has to be worked out over all of them (§4).
            var projectClients = new List<DiscoveredClient>();
            var compact = CompactProjectLeaves(projectScopes.Values.Select(scope => scope.Path).ToArray());
            foreach (var (projectID, scope) in projectScopes
                         .OrderBy(pair => pair.Value.Path, StringComparer.Ordinal))
            {
                projectClientIDs.Add(projectID);
                foreach (var found in scope.Servers)
                {
                    var key = Server.Identity(found.Name);
                    if (merged.TryGetValue(key, out var existing))
                    {
                        existing.EnabledIn[projectID] = found.Enablement;
                        existing.DefinitionsByClient[projectID] =
                            ClientDefinition.From(found.Server);
                        if (found.Location is { } location) existing.Locations[projectID] = location;
                    }
                    else
                    {
                        var server = found.Server;
                        server.EnabledIn[projectID] = found.Enablement;
                        server.DefinitionsByClient[projectID] =
                            ClientDefinition.From(found.Server);
                        if (found.Location is { } location) server.Locations[projectID] = location;
                        merged[key] = server;
                        order.Add(key);
                    }
                }

                var shortName = compact[scope.Path];
                projectClients.Add(new DiscoveredClient(
                    Id: projectID,
                    DisplayName: $"Claude Code · {shortName}",
                    IconAsset: descriptor.IconAsset,
                    IsInstalled: true,
                    ConfigExists: true,
                    ConfigPathDisplay: _resolver.DisplayServerMap(
                        descriptor.EditableServerMap?.File ?? descriptor.Sources[0].Path,
                        descriptor.Id),
                    ConfigFormatDisplay: "JSON",
                    OffSwitchSummary:
                        "This Claude Code project scope is read-only. Kytto never changes " +
                        "nested projects entries or project plugins.",
                    ServerCount: scope.Servers.Count,
                    SchemaQuirks:
                        "Read-only workspace scope: the project's entry in the existing " +
                        "Claude Code projects map plus the plugins registered for it. Kytto " +
                        "does not crawl or edit project files.",
                    IsReadOnly: true,
                    ConfigurationScope: ConfigurationScope.Workspace,
                    ScopeLabel: scope.Path,
                    ShortName: shortName));
            }

            // The map the user can actually author into is what the client screen
            // describes: its format and its off switch are the two things that make
            // one client behave unlike the next.
            var editable = descriptor.EditableServerMap;
            clients.Add(new DiscoveredClient(
                Id: descriptor.Id,
                DisplayName: descriptor.DisplayName,
                IconAsset: descriptor.IconAsset,
                IsInstalled: IsInstalled(descriptor),
                ConfigExists: configExists,
                ConfigPathDisplay: editable is not null
                    ? _resolver.DisplayServerMap(editable.File, descriptor.Id)
                    : descriptor.Sources.FirstOrDefault()?.Path.DisplayString() ?? "",
                ConfigFormatDisplay: editable?.Format.DisplayName() ?? "",
                OffSwitchSummary: descriptor.OffSwitchSummary,
                ServerCount: countForClient,
                SchemaQuirks: descriptor.SchemaQuirks,
                IsReadOnly: false,
                ConfigurationScope: ConfigurationScope.Global,
                ScopeLabel: "",
                ToolLimit: descriptor.ToolLimit));
            clients.AddRange(projectClients);
        }

        // Custom sources are discovery-only columns and deliberately come after
        // the closed built-in client registry. Nothing in this loop can resolve them
        // to a writable ClientId.
        foreach (var source in _customSources)
        {
            var outcome = CustomConfigDiscovery.Read(source, ReadTracked);
            diagnostics.AddRange(outcome.Diagnostics);
            foreach (var server in outcome.Servers)
            {
                var key = Server.Identity(server.Name);
                if (merged.TryGetValue(key, out var existing))
                {
                    existing.EnabledIn[source.ClientID] = Enablement.Enabled;
                    existing.DefinitionsByClient[source.ClientID] = ClientDefinition.From(server);
                    existing.Locations[source.ClientID] = new DefinitionLocation(source.Path, server.Name);
                }
                else
                {
                    server.EnabledIn[source.ClientID] = Enablement.Enabled;
                    server.DefinitionsByClient[source.ClientID] = ClientDefinition.From(server);
                    server.Locations[source.ClientID] = new DefinitionLocation(source.Path, server.Name);
                    merged[key] = server;
                    order.Add(key);
                }
            }

            clients.Add(new DiscoveredClient(
                Id: source.ClientID,
                DisplayName: source.DisplayName,
                IconAsset: "client-custom",
                IsInstalled: true,
                ConfigExists: outcome.SourceExists,
                ConfigPathDisplay: source.Path,
                ConfigFormatDisplay: source.IsRepositoryFile ? "JSON · read-only" : "Auto-detected · read-only",
                OffSwitchSummary: source.IsRepositoryFile
                    ? "This repository file is read-only. Kytto never changes it."
                    : "This custom source is read-only. Kytto never changes its file.",
                ServerCount: outcome.Servers.Count,
                SchemaQuirks: source.Quirks ?? "Custom source: JSON/JSONC or TOML is auto-detected from its contents. " +
                    "Kytto discovers supported top-level server maps and never changes this file.",
                IsReadOnly: true,
                ConfigurationScope: source.Scope,
                ScopeLabel: source.ScopeLabel ?? "",
                ShortName: source.ShortName,
                IsRepositoryFile: source.IsRepositoryFile));
        }

        // Bring back anything Kytto parked. It is not in a config file any more, but
        // from the user's point of view it is a server they switched off.
        foreach (var entry in _parked)
        {
            if (!_descriptors.Any(descriptor => descriptor.Id == entry.ClientID)) continue;
            var key = Server.Identity(entry.ServerName);

            // Parked text is in whatever the client it came from is spelled in.
            var parkedServer = ParkedFields(entry)?.MakeServer(
                name: entry.ServerName,
                origin: new Origin.ConfigFile(entry.ClientID),
                isBundled: false,
                sourceText: entry.SourceText);

            if (merged.TryGetValue(key, out var existing))
            {
                // The file is authoritative (§5). A definition this client's config
                // still holds — put back by hand, or never removed because the write
                // that parked it failed — outranks Kytto's held copy, which is stale.
                // Drawing it as off would be a lie about the file, and the held bytes
                // are not this client's definition any more.
                if (existing.DefinitionsByClient.TryGetValue(entry.ClientID, out var inFile) &&
                    !inFile.IsBundled &&
                    existing.EnabledIn.ContainsKey(entry.ClientID))
                {
                    continue;
                }
                existing.EnabledIn[entry.ClientID] = Enablement.Disabled;
                // A parked definition is still this client's definition — it is what
                // switching the server back on will put back, byte for byte. Leaving
                // it out of the comparison would call a client identical to the
                // others on the strength of holding nothing.
                if (parkedServer is not null
                    && !existing.DefinitionsByClient.ContainsKey(entry.ClientID))
                {
                    existing.DefinitionsByClient[entry.ClientID] =
                        ClientDefinition.From(parkedServer);
                }
                continue;
            }

            if (parkedServer is not { } server) continue;
            server.EnabledIn[entry.ClientID] = Enablement.Disabled;
            server.DefinitionsByClient[entry.ClientID] = ClientDefinition.From(server);
            merged[key] = server;
            order.Add(key);
        }

        // Fill in `absent` so the web layer can render a full grid without knowing
        // which clients exist.
        var servers = new List<Server>();
        foreach (var key in order)
        {
            if (!merged.TryGetValue(key, out var server)) continue;
            foreach (var id in _descriptors
                         .Select(descriptor => (ClientKey)descriptor.Id)
                         .Concat(projectClientIDs)
                         .Concat(_customSources.Select(source => source.ClientID))
                         .Distinct())
            {
                if (!server.EnabledIn.ContainsKey(id)) server.EnabledIn[id] = Enablement.Absent;
            }
            // Measurements are looked up rather than taken: nothing here spawns
            // anything (§6).
            if (_metadata.TryGetValue(server.Id, out var metadata))
            {
                server.Health = metadata.Health;
                server.LastPassingTools = metadata.KnownTools;
                server.LastPassingCheckedAt = metadata.LastPassingCheckedAt;
                server.TokenWeight = metadata.TokenWeight;
                if (metadata.Provenance is { } provenance &&
                    string.Equals(provenance.SourceKind, server.Provenance.SourceKind, StringComparison.Ordinal) &&
                    string.Equals(provenance.PackageName, server.Provenance.PackageName, StringComparison.Ordinal) &&
                    string.Equals(provenance.SourceURL, server.Provenance.SourceURL, StringComparison.Ordinal))
                {
                    server.Provenance = server.Provenance with
                    {
                        LatestVersion = provenance.LatestVersion,
                        LatestCheckedAt = provenance.LatestCheckedAt,
                        MaintenanceState = provenance.MaintenanceState,
                    };
                }
            }
            server.Provenance = server.Provenance.WithHealth(server.Health);
            servers.Add(server);
        }

        servers.Sort((left, right) =>
            string.Compare(left.Name, right.Name, StringComparison.CurrentCultureIgnoreCase));

        return new DiscoveryResult(clients, servers, diagnostics);
    }

    /// <summary>
    /// Reads a parked definition back, in the format of the client it was taken
    /// from.
    /// </summary>
    /// <remarks>
    /// Codex never parks — its servers stay in the file when switched off — but the
    /// store is per-client and nothing else guarantees that stays true.
    /// </remarks>
    private ServerFields? ParkedFields(ParkedEntry entry)
    {
        var owner = _descriptors.FirstOrDefault(descriptor => descriptor.Id == entry.ClientID);
        var format = owner?.EditableServerMap?.Format ?? ConfigFormat.Json;

        try
        {
            if (format == ConfigFormat.Json)
            {
                return (owner?.ServerSchema ?? ServerSchema.Standard)
                    .FieldsOf(JsonDocument.Parse(entry.SourceText).Root);
            }

            var document = TomlDocument.Parse(entry.SourceText);
            var table = document.Tables.FirstOrDefault(candidate => candidate.HeaderSpan is not null);
            if (table is null) return null;
            var envPath = table.Path.Append("env").ToArray();
            return ServerFields.FromToml(table, document.Table(envPath));
        }
        catch (Exception error) when (error is JsonParseException or TomlParseException)
        {
            return null;
        }
    }

    // MARK: - Detection

    private bool IsInstalled(ClientDescriptor descriptor) =>
        descriptor.InstallKeys.Any(key => _locator.ApplicationExists(key, _home))
        || descriptor.PackageFamilyNames.Any(_locator.PackageExists)
        || descriptor.ExecutableNames.Any(name => _locator.ExecutableExists(name, _home));

    // MARK: - Reading sources

    /// <param name="Location">The file and key it was read from; null for installed software.</param>
    private sealed record FoundServer(
        string Name,
        Server Server,
        Enablement Enablement,
        DefinitionLocation? Location = null);

    private sealed class SourceOutcome
    {
        public List<FoundServer> Servers { get; } = [];
        public List<ProjectSource> Projects { get; } = [];
        public List<Diagnostic> Diagnostics { get; } = [];
        public bool SourceExists { get; set; }
    }

    /// <summary>
    /// One Claude Code project scope: the servers a single source found for it. Two
    /// sources can describe the same project — its entry in the shared config and its
    /// plugin registrations — and are folded into one scope before it is named.
    /// </summary>
    private sealed record ProjectSource(
        ClientKey ClientID,
        string Path,
        IReadOnlyList<FoundServer> Servers);

    /// <summary>
    /// Stable opaque identity for a Claude Code project entry. The path is only
    /// used natively to derive the id; it is never a write target (§4).
    /// </summary>
    public static ClientKey ProjectClientID(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            throw new ArgumentException("A project path cannot be blank.", nameof(projectPath));
        }

        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(
            "kytto:claude-code-project\u0000" + projectPath));
        return ClientKey.Custom(new Guid(bytes));
    }

    private SourceOutcome Read(
        ConfigSource source,
        ClientDescriptor descriptor,
        IReadOnlyList<ProjectSource> knownProjects) => source switch
    {
        ConfigSource.ServerMap { Format: ConfigFormat.Json } map =>
            ReadJsonServerMap(map, descriptor),
        ConfigSource.ServerMap map =>
            ReadTomlServerMap(map, descriptor),
        ConfigSource.ExtensionBundles bundles =>
            ReadExtensionBundles(bundles, descriptor),
        ConfigSource.RegisteredPlugins { Registry: PluginRegistrySource.ClaudeCode claude } =>
            ReadClaudeCodePlugins(claude, descriptor, knownProjects),
        ConfigSource.RegisteredPlugins { Registry: PluginRegistrySource.Codex codex } =>
            ReadCodexPlugins(codex, descriptor),
        _ => new SourceOutcome(),
    };

    /// <summary>
    /// A file Kytto could not parse is one it will not write to, and saying so is
    /// more use than an empty column.
    /// </summary>
    private Diagnostic Unreadable(Exception error, PlatformPath file, ClientDescriptor descriptor) =>
        new(DiagnosticSeverity.Error,
            descriptor.Id,
            _resolver.DisplayServerMap(file, descriptor.Id),
            $"Could not read this config: {error.Message}. Kytto will not write to it.");

    private SourceOutcome ReadJsonServerMap(ConfigSource.ServerMap map, ClientDescriptor descriptor)
    {
        var outcome = new SourceOutcome();
        // Track a separate deny-list source even when the main server map has not
        // been created yet. A first arrival may need to edit both files, and both
        // digests must come from the same discovery snapshot (§6.4).
        var denied = DeniedNames(map.Enablement);
        var path = _files.ResolveServerMap(_resolver, map.File, descriptor.Id);
        if (ReadTracked(path) is null)
        {
            if (File.Exists(path))
            {
                outcome.SourceExists = true;
                outcome.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Error,
                    descriptor.Id,
                    _resolver.DisplayServerMap(map.File, descriptor.Id),
                    "Could not read this config: it is not valid UTF-8 or access was denied. " +
                    "Kytto will not write to it."));
            }
            return outcome;
        }
        outcome.SourceExists = true;

        JsonDocument document;
        try
        {
            document = _files.Json(path);
        }
        catch (JsonParseException error)
        {
            outcome.Diagnostics.Add(Unreadable(error, map.File, descriptor));
            return outcome;
        }

        // The global map is writable. Project maps are inspected separately below
        // and become opaque read-only workspace columns (§4).
        var serverMaps = document.Root.Members?
            .Where(member => member.Key == map.ServersKey)
            .ToArray() ?? [];
        if (serverMaps.Length > 1)
        {
            outcome.Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Error,
                descriptor.Id,
                _resolver.DisplayServerMap(map.File, descriptor.Id),
                $"Skipped servers: the top-level \"{map.ServersKey}\" key appears more than once, " +
                "so the effective configuration is ambiguous."));
            return outcome;
        }
        // Claude Code can have project-scoped servers even when its global map is
        // absent (a fresh CLI profile commonly starts that way). Project discovery
        // is independent and remains read-only; do it before the writable global
        // map's early return (§4).
        if (descriptor.Id == ClientId.ClaudeCode)
        {
            ReadClaudeCodeProjects(document, map, descriptor, outcome);
        }
        if (serverMaps.FirstOrDefault()?.Value.Members is null) return outcome;
        var schema = descriptor.ServerSchema;
        JsonNode? nested;
        try
        {
            nested = document.NestedServerMap(map.ServersKey, schema);
        }
        catch (JsonEditException error)
        {
            outcome.Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Error,
                descriptor.Id,
                _resolver.DisplayServerMap(map.File, descriptor.Id),
                $"Skipped servers: {error.Message}"));
            return outcome;
        }
        if (nested is { Members: null })
        {
            outcome.Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Warning,
                descriptor.Id,
                _resolver.DisplayServerMap(map.File, descriptor.Id),
                $"Skipped \"{map.ServersKey}.{schema.NestedServersKey}\": expected an object."));
        }
        if (nested is not null && nested["type"] is null && nested["enabled"]?.BoolValue is not null)
        {
            // Written by Kytto 1.0.9.7 and earlier, which took the map for a server.
            outcome.Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Warning,
                descriptor.Id,
                _resolver.DisplayServerMap(map.File, descriptor.Id),
                $"{descriptor.DisplayName} ignores every server in {map.ServersKey}.{schema.NestedServersKey} " +
                "because the map itself contains \"enabled\". Remove that line to load them again."));
        }
        var permissionDeny = PermissionDenyRules(descriptor.ToolSwitch);

        var nestedNames = (nested?.Keys ?? []).ToHashSet(StringComparer.Ordinal);
        var entries = new List<(string[] Path, JsonMember Member)>();
        foreach (var entry in document.ServerEntries(map.ServersKey, schema))
        {
            if (entry.Path.Length > 2)
            {
                // Already explained above, and not an entry.
                if (entry.Member.Key == "enabled" && entry.Member.Value.BoolValue is not null) continue;
            }
            else if (nestedNames.Contains(entry.Member.Key))
            {
                outcome.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Warning,
                    descriptor.Id,
                    _resolver.DisplayServerMap(map.File, descriptor.Id),
                    $"\"{entry.Member.Key}\" is defined twice. {descriptor.DisplayName} uses the one in " +
                    $"{map.ServersKey}.{schema.NestedServersKey}; Kytto will not edit either until one is removed."));
                continue;
            }
            entries.Add(entry);
        }

        var ambiguousNames = entries
            .Select(entry => entry.Member)
            .GroupBy(member => Server.Identity(member.Key), StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var identity in ambiguousNames)
        {
            var spellings = entries
                .Select(entry => entry.Member)
                .Where(member => Server.Identity(member.Key) == identity)
                .Select(member => $"\"{member.Key}\"");
            outcome.Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Error,
                descriptor.Id,
                _resolver.DisplayServerMap(map.File, descriptor.Id),
                $"Skipped ambiguous duplicate server names: {string.Join(", ", spellings)}."));
        }

        foreach (var (entryPath, member) in entries)
        {
            if (ambiguousNames.Contains(Server.Identity(member.Key))) continue;
            if (member.Value.Members is null)
            {
                outcome.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Warning,
                    descriptor.Id,
                    map.File.DisplayString(),
                    $"Skipped \"{member.Key}\": expected an object."));
                continue;
            }

            var server = descriptor.ServerSchema.FieldsOf(member.Value).MakeServer(
                name: member.Key,
                origin: new Origin.ConfigFile(descriptor.Id),
                isBundled: false,
                sourceText: document.Slice(member.Value.Span));

            var toolFilter = descriptor.ToolSwitch switch
            {
                ToolSwitch.EntryLists lists => ToolSwitches.EntryFilter(lists.Deny, lists.Allow, member.Value),
                ToolSwitch.PrefixedToolMap toolMap => ToolSwitches.MapFilter(document.Root[toolMap.Key], member.Key),
                ToolSwitch.PermissionRules => ToolSwitches.PermissionFilter(permissionDeny, member.Key),
                _ => null,
            };
            if (toolFilter is { IsEmpty: false }) server.ToolFilters[descriptor.Id] = toolFilter;

            // A flag on the entry itself (Antigravity's `disabled`, OpenCode's
            // `enabled`); absent means on, as it does for Codex.
            var flagSaysOff = map.Enablement.Flag is { } own
                && schema.FlagAt(entryPath, own) is var flag
                && member.Value[flag.Key]?.BoolValue is { } flagValue
                && flagValue != flag.OnValue;

            outcome.Servers.Add(new FoundServer(
                member.Key,
                server,
                flagSaysOff || denied.Contains(Server.Identity(member.Key)) ? Enablement.Disabled : Enablement.Enabled,
                new DefinitionLocation(path, member.Key)));
        }

        return outcome;
    }

    private void ReadClaudeCodeProjects(
        JsonDocument document,
        ConfigSource.ServerMap map,
        ClientDescriptor descriptor,
        SourceOutcome outcome)
    {
        var projects = document.Root.Members?
            .Where(member => member.Key == "projects")
            .ToArray() ?? [];
        if (projects.Length == 0) return;
        if (projects.Length > 1)
        {
            outcome.Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Error,
                descriptor.Id,
                _resolver.DisplayServerMap(map.File, descriptor.Id),
                "Skipped Claude Code projects: the top-level \"projects\" key appears more than once."));
            return;
        }
        if (projects[0].Value.Members is not { } projectMembers)
        {
            outcome.Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Warning,
                descriptor.Id,
                _resolver.DisplayServerMap(map.File, descriptor.Id),
                "Skipped Claude Code projects: expected an object keyed by project path."));
            return;
        }

        var file = _files.ResolveServerMap(_resolver, map.File, descriptor.Id);
        var seen = new HashSet<ClientKey>();
        foreach (var project in projectMembers.OrderBy(member => member.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(project.Key) || project.Value.Members is not { } projectObject)
            {
                outcome.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Warning,
                    descriptor.Id,
                    _resolver.DisplayServerMap(map.File, descriptor.Id),
                    $"Skipped Claude Code project \"{project.Key}\": expected an object."));
                continue;
            }

            var maps = projectObject.Where(member => member.Key == map.ServersKey).ToArray();
            if (maps.Length == 0) continue;
            var projectID = ProjectClientID(project.Key);
            if (maps.Length > 1 || maps[0].Value.Members is not { } projectServers)
            {
                outcome.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Warning,
                    projectID,
                    _resolver.DisplayServerMap(map.File, descriptor.Id),
                    $"Skipped Claude Code project \"{project.Key}\": its \"{map.ServersKey}\" map is ambiguous."));
                continue;
            }

            // An empty mcpServers object is Claude Code bookkeeping, not a
            // configuration source. Long-lived profiles can contain dozens of
            // these entries, and none earns a sidebar row or matrix column (§4).
            if (projectServers.Count == 0) continue;

            if (!seen.Add(projectID))
            {
                outcome.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Error,
                    descriptor.Id,
                    _resolver.DisplayServerMap(map.File, descriptor.Id),
                    $"Skipped duplicate Claude Code project identity for \"{project.Key}\"."));
                continue;
            }

            var ambiguousNames = projectServers
                .GroupBy(member => Server.Identity(member.Key), StringComparer.Ordinal)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .ToHashSet(StringComparer.Ordinal);
            var found = new List<FoundServer>();
            foreach (var member in projectServers)
            {
                if (ambiguousNames.Contains(Server.Identity(member.Key))) continue;
                if (member.Value.Members is null)
                {
                    outcome.Diagnostics.Add(new Diagnostic(
                        DiagnosticSeverity.Warning,
                        projectID,
                        _resolver.DisplayServerMap(map.File, descriptor.Id),
                        $"Skipped \"{member.Key}\" in Claude Code project \"{project.Key}\": expected an object."));
                    continue;
                }
                var server = ServerFields.FromJson(member.Value).MakeServer(
                    member.Key,
                    new Origin.ConfigFile(projectID),
                    isBundled: false,
                    sourceText: document.Slice(member.Value.Span),
                    isReadOnly: true);
                found.Add(new FoundServer(
                    member.Key, server, Enablement.Enabled,
                    new DefinitionLocation(file, member.Key, project.Key)));
            }

            outcome.Projects.Add(new ProjectSource(projectID, project.Key, found));
        }
        // Naming waits until every source has said which projects it knows: a project
        // that only a plugin registration names still has to be told apart from the
        // others by the same smallest-distinguishing-suffix rule (§4).
    }

    /// <summary>Smallest distinguishing suffix for each discovered project path.</summary>
    internal static IReadOnlyDictionary<string, string> CompactProjectLeaves(
        IReadOnlyList<string> projectPaths)
    {
        var paths = projectPaths.Select(path => new
        {
            Original = path,
            Components = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries),
            Separator = path.LastIndexOf('\\') >= path.LastIndexOf('/') ? '\\' : '/',
        }).ToArray();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var path in paths)
        {
            if (path.Components.Length == 0)
            {
                result[path.Original] = path.Original;
                continue;
            }

            var depth = 1;
            while (depth < path.Components.Length && paths.Any(other =>
                       !ReferenceEquals(other, path) &&
                       string.Equals(
                           Suffix(path.Components, depth, path.Separator),
                           Suffix(other.Components, depth, other.Separator),
                           StringComparison.Ordinal)))
            {
                depth++;
            }

            // Consuming the whole path keeps roots, drive spelling and trailing
            // separators byte-for-byte instead of rebuilding them (§4).
            result[path.Original] = depth >= path.Components.Length
                ? path.Original
                : $"…{path.Separator}{Suffix(path.Components, depth, path.Separator)}";
        }
        return result;

        static string Suffix(string[] components, int depth, char separator)
        {
            var kept = Math.Min(depth, components.Length);
            return string.Join(separator, components[^kept..]);
        }
    }

    /// <summary>
    /// Codex. One table per server, its environment in a sub-table, and an
    /// <c>enabled</c> boolean on the server's own table rather than in a file
    /// somewhere else — the only TOML client, and one of the clients whose off switch is local.
    /// </summary>
    private SourceOutcome ReadTomlServerMap(ConfigSource.ServerMap map, ClientDescriptor descriptor)
    {
        var outcome = new SourceOutcome();
        var path = _files.ResolveServerMap(_resolver, map.File, descriptor.Id);
        if (ReadTracked(path) is null)
        {
            if (File.Exists(path))
            {
                outcome.SourceExists = true;
                outcome.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Error,
                    descriptor.Id,
                    _resolver.DisplayServerMap(map.File, descriptor.Id),
                    "Could not read this config: it is not valid UTF-8 or access was denied. " +
                    "Kytto will not write to it."));
            }
            return outcome;
        }
        outcome.SourceExists = true;

        TomlDocument document;
        try
        {
            document = _files.Toml(path);
        }
        catch (TomlParseException error)
        {
            outcome.Diagnostics.Add(Unreadable(error, map.File, descriptor));
            return outcome;
        }

        var flagKey = (map.Enablement as EnablementStrategy.InlineFlag)?.Key;

        var names = document.ServerNames(map.ServersKey);
        var ambiguousNames = names
            .GroupBy(Server.Identity, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var identity in ambiguousNames)
        {
            var spellings = names
                .Where(name => Server.Identity(name) == identity)
                .Select(name => $"\"{name}\"");
            outcome.Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Error,
                descriptor.Id,
                _resolver.DisplayServerMap(map.File, descriptor.Id),
                $"Skipped ambiguous duplicate server names: {string.Join(", ", spellings)}."));
        }

        foreach (var name in names)
        {
            if (ambiguousNames.Contains(Server.Identity(name))) continue;
            var table = document.Table(map.ServersKey, name);
            if (table is null)
            {
                // An inline `name = { … }` under `[mcp_servers]`. Kytto reads it so
                // the row is not missing, but says plainly that it will not rewrite
                // a line it did not write.
                outcome.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Warning,
                    descriptor.Id,
                    map.File.DisplayString(),
                    $"\"{name}\" is written as an inline table. Kytto shows it but will not " +
                    "edit it — rewriting that line safely means regenerating it."));

                var pair = document.Table(map.ServersKey)?.Pair(name);
                if (pair?.Value.InlinePairs is not { } inline) continue;
                var inlineServer = ServerFields.FromTomlInline(inline).MakeServer(
                    name: name,
                    origin: new Origin.ConfigFile(descriptor.Id),
                    isBundled: false,
                    sourceText: document.Slice(pair.Span));
                var inlineEnabled = flagKey is null ||
                    inline.FirstOrDefault(candidate => candidate.Name == flagKey)?
                        .Value.BoolValue != false;
                outcome.Servers.Add(new FoundServer(
                    name,
                    inlineServer,
                    inlineEnabled ? Enablement.Enabled : Enablement.Disabled,
                    new DefinitionLocation(path, name)));
                continue;
            }

            var envTable = document.Table(map.ServersKey, name, "env");
            var server = ServerFields.FromToml(table, envTable).MakeServer(
                name: name,
                origin: new Origin.ConfigFile(descriptor.Id),
                isBundled: false,
                sourceText: document.ServerDefinitionText(name, map.ServersKey) ?? "");

            if (descriptor.ToolSwitch is ToolSwitch.EntryLists tomlLists)
            {
                var filter = ToolSwitches.EntryFilter(tomlLists.Deny, tomlLists.Allow, table);
                if (!filter.IsEmpty) server.ToolFilters[descriptor.Id] = filter;
            }

            // Absent means on. That is Codex's rule, not a guess: `codex mcp list`
            // reports a server with no `enabled` key as enabled.
            var isEnabled = flagKey is null || table.Value(flagKey)?.BoolValue != false;
            outcome.Servers.Add(new FoundServer(
                name, server, isEnabled ? Enablement.Enabled : Enablement.Disabled,
                new DefinitionLocation(path, name)));
        }

        return outcome;
    }

    // MARK: - Registered plugins (§4)

    /// <summary>
    /// Servers declared by plugins Codex has registered and enabled.
    /// </summary>
    /// <remarks>
    /// Read-only on purpose. The package is in a cache the client repopulates, so a
    /// write here would be undone without warning, and the row is marked bundled so the
    /// matrix refuses to copy it into another client for the same reason Claude Desktop
    /// extensions are refused. What is read is what the registration points at; the
    /// cache itself is never walked.
    /// </remarks>
    private SourceOutcome ReadCodexPlugins(
        PluginRegistrySource.Codex registry,
        ClientDescriptor descriptor)
    {
        var outcome = new SourceOutcome();
        // The config the user may have redirected in Settings: the same file the
        // server map reads, so a plugin cannot be enabled in one and found in another.
        var configPath = _files.ResolveServerMap(_resolver, registry.Config, ClientId.Codex);
        outcome.SourceExists = File.Exists(configPath);

        var text = PluginTextReader();
        var installations = PluginInstallations.ReadCodex(
            configPath, _resolver.Resolve(registry.Cache), text);
        var warn = PluginWarnings(registry, descriptor, outcome);
        foreach (var message in installations.Warnings) warn(message);

        var reader = new PluginServerReader(_home, text, warn);
        foreach (var installation in installations.Packages)
        {
            foreach (var server in reader.Read(installation))
            {
                outcome.Servers.Add(new FoundServer(server.Name, server, Enablement.Enabled));
            }
        }
        return outcome;
    }

    /// <summary>
    /// Servers declared by plugins Claude Code has registered and switched on, for the
    /// global scope and for every project scope a registration or the shared config
    /// names.
    /// </summary>
    /// <remarks>
    /// <para>
    /// User-scope registrations belong to the global scope and are also in effect in
    /// each project, where that project's settings may switch them off; project- and
    /// local-scope registrations belong only to their project. A project is never
    /// found by looking at the disk — it is there because <c>.claude.json</c> says it
    /// has servers or because a registration names it.
    /// </para>
    /// <para>
    /// Not inferred: session-only, synced and managed activation, because nothing on
    /// disk says what the client will load there (<c>docs/design.md</c>, registered
    /// plugins).
    /// </para>
    /// </remarks>
    private SourceOutcome ReadClaudeCodePlugins(
        PluginRegistrySource.ClaudeCode registry,
        ClientDescriptor descriptor,
        IReadOnlyList<ProjectSource> knownProjects)
    {
        var outcome = new SourceOutcome();
        var installedPath = registry.Installed.Resolve(_home);
        var settingsPath = registry.Settings.Resolve(_home);
        outcome.SourceExists = File.Exists(installedPath);

        var text = PluginTextReader();
        var warn = PluginWarnings(registry, descriptor, outcome);
        var warnings = new List<string>();
        var plugins = PluginInstallations.LoadClaudeRegistry(installedPath, text, warnings);
        foreach (var message in warnings) warn(message);
        if (plugins is null) return outcome;

        var reader = new PluginServerReader(_home, text, warn);
        IReadOnlyList<FoundServer> ServersFor(string? projectPath)
        {
            var result = PluginInstallations.ReadClaudeCode(plugins, settingsPath, projectPath, text);
            foreach (var message in result.Warnings) warn(message);
            return result.Packages
                .SelectMany(reader.Read)
                .Select(server => new FoundServer(server.Name, server, Enablement.Enabled))
                .ToArray();
        }

        outcome.Servers.AddRange(ServersFor(null));

        // Explicit registrations only. A project that `.claude.json` already scopes
        // keeps the id it has; one that only a plugin names gets the id its exact
        // path derives, like any other (§4).
        var byProject = new Dictionary<string, (ClientKey Id, string Path)>(StringComparer.Ordinal);
        foreach (var known in knownProjects.OrderBy(project => project.Path, StringComparer.Ordinal))
        {
            byProject.TryAdd(PluginInstallations.ProjectKey(known.Path), (known.ClientID, known.Path));
        }
        foreach (var registered in plugins.ProjectPaths)
        {
            byProject.TryAdd(
                PluginInstallations.ProjectKey(registered),
                (ProjectClientID(registered), registered));
        }
        foreach (var (id, path) in byProject.Values.OrderBy(project => project.Path, StringComparer.Ordinal))
        {
            // Settings are read from `<project>\.claude`, which only means something
            // for a path that names one place. `/work/demo` is a project key written
            // on another system; evaluating plugins against the current drive would
            // be a guess.
            if (!PluginInstallations.IsAbsoluteWindowsPath(path)) continue;
            _pluginProjectPaths.Add(path);
            var servers = ServersFor(path);
            if (servers.Count > 0) outcome.Projects.Add(new ProjectSource(id, path, servers));
        }
        return outcome;
    }

    /// <summary>
    /// Reads the files plugin discovery needs, once each per pass, and no more than a
    /// config can reasonably be.
    /// </summary>
    private Func<string, string?> PluginTextReader()
    {
        var cache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        return path =>
        {
            if (cache.TryGetValue(path, out var known)) return known;
            string? result = null;
            try
            {
                var info = new FileInfo(path);
                // Over the cap is not a plugin file: skipped, and not recorded, so a
                // settings file that happens to be large still has the digest the
                // deny-list read gave it.
                if (!info.Exists || info.Length <= PluginInstallations.MaxFileBytes)
                {
                    result = ReadTracked(path);
                }
            }
            catch (Exception error) when (
                error is IOException or UnauthorizedAccessException or ArgumentException
                    or NotSupportedException)
            {
                // Absent or unreadable: nothing is registered there.
            }
            cache[path] = result;
            return result;
        };
    }

    /// <summary>One diagnostic per distinct message, however many scopes raise it.</summary>
    private static Action<string> PluginWarnings(
        PluginRegistrySource registry,
        ClientDescriptor descriptor,
        SourceOutcome outcome)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return message =>
        {
            if (!seen.Add(message)) return;
            outcome.Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Warning,
                descriptor.Id,
                registry.RegistrationFile.DisplayString(),
                message));
        };
    }

    /// <summary>
    /// The exact files a registered Claude Code installation can change what is shown
    /// from, for the watcher.
    /// </summary>
    /// <remarks>
    /// Read without recording a digest: this is only a list of paths to watch, and the
    /// discovery pass itself is what the write guard compares against.
    /// </remarks>
    private static IEnumerable<string> ClaudePluginFiles(string installedPath, DiscoveryReadCache files)
    {
        var filesToWatch = new List<string>();
        try
        {
            var info = new FileInfo(installedPath);
            if (!info.Exists || info.Length > PluginInstallations.MaxFileBytes) return filesToWatch;
            if (files.Read(installedPath) is null) return filesToWatch;
            var registry = files.Json(installedPath);
            foreach (var plugin in registry.Root["plugins"]?.Members ?? [])
            {
                foreach (var entry in plugin.Value.Elements ?? [])
                {
                    if (entry["installPath"]?.StringValue is { } root
                        && PluginInstallations.IsAbsoluteWindowsPath(root))
                    {
                        filesToWatch.Add(Path.Combine(root, ".mcp.json"));
                        filesToWatch.Add(Path.Combine(root, ".claude-plugin", "plugin.json"));
                    }
                    if (entry["scope"]?.StringValue is "project" or "local"
                        && entry["projectPath"]?.StringValue is { } project
                        && PluginInstallations.IsAbsoluteWindowsPath(project))
                    {
                        filesToWatch.Add(Path.Combine(project, ".claude", "settings.json"));
                        filesToWatch.Add(Path.Combine(project, ".claude", "settings.local.json"));
                    }
                }
            }
        }
        catch (Exception error) when (
            error is IOException or UnauthorizedAccessException or JsonParseException
                or ArgumentException or NotSupportedException)
        {
            // Nothing readable, nothing extra to watch; the registration file itself is.
        }
        return filesToWatch;
    }

    /// <summary>
    /// Claude Code's permission deny rules, read (and so tracked) from the settings
    /// file a tool switch writes to.
    /// </summary>
    private IReadOnlyList<string> PermissionDenyRules(ToolSwitch? toolSwitch)
    {
        if (toolSwitch is not ToolSwitch.PermissionRules rules) return [];
        var path = _resolver.Resolve(rules.File);
        if (ReadTracked(path) is null) return [];
        try
        {
            return _files.Json(path).Root.ValueAt([.. rules.Path])?.Elements?
                .Select(element => element.StringValue)
                .OfType<string>()
                .ToArray() ?? [];
        }
        catch (JsonParseException)
        {
            return [];
        }
    }

    /// <summary>Names switched off in a separate settings file, normalized for comparison.</summary>
    private HashSet<string> DeniedNames(EnablementStrategy enablement)
    {
        var empty = new HashSet<string>(StringComparer.Ordinal);
        if (enablement is not EnablementStrategy.DenyList deny) return empty;

        var path = _resolver.Resolve(deny.File);
        if (ReadTracked(path) is null) return empty;

        try
        {
            var document = _files.Json(path);
            if (document.Root[deny.Key]?.Elements is not { } list) return empty;

            foreach (var entry in list)
            {
                // Tolerate both `[{serverName: "x"}]` and a plain `["x"]`.
                var name = entry[deny.NameField]?.StringValue ?? entry.StringValue;
                if (name is not null) empty.Add(Server.Identity(name));
            }
        }
        catch (JsonParseException)
        {
            // A settings file Kytto cannot read is not evidence anything is denied.
        }

        return empty;
    }

    private SourceOutcome ReadExtensionBundles(
        ConfigSource.ExtensionBundles bundles,
        ClientDescriptor descriptor)
    {
        var outcome = new SourceOutcome();
        var root = _resolver.Resolve(bundles.Directory);
        var settingsRoot = _resolver.Resolve(bundles.SettingsDirectory);

        string[] entries;
        try
        {
            entries = Directory
                .EnumerateDirectories(root)
                .Where(path => !Path.GetFileName(path).StartsWith('.'))
                .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return outcome;
        }
        outcome.SourceExists = true;

        foreach (var entry in entries)
        {
            var manifestPath = Path.Combine(entry, "manifest.json");
            if (ReadTracked(manifestPath) is null) continue;

            JsonDocument manifest;
            try
            {
                manifest = _files.Json(manifestPath);
            }
            catch (JsonParseException error)
            {
                outcome.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Warning,
                    descriptor.Id,
                    bundles.Directory.DisplayString() + Path.DirectorySeparatorChar + Path.GetFileName(entry),
                    $"Could not read this extension's manifest: {error.Message}"));
                continue;
            }

            var bundleId = Path.GetFileName(entry);
            var name = manifest.Root["display_name"]?.StringValue
                ?? manifest.Root["name"]?.StringValue
                ?? bundleId;

            // Extensions describe their process under `server.mcp_config`.
            if (manifest.Root.ValueAt("server", "mcp_config") is not { } config) continue;

            var server = ServerFields.FromJson(config).MakeServer(
                name: name,
                origin: new Origin.ClaudeDesktopExtension(bundleId),
                isBundled: true,
                sourceText: manifest.Slice(config.Span));

            // Absent settings file means the extension has never been toggled, which
            // Claude Desktop treats as on.
            var settingsPath = Path.Combine(settingsRoot, $"{bundleId}.json");
            JsonDocument? settings = null;
            if (ReadTracked(settingsPath) is not null)
            {
                try
                {
                    settings = _files.Json(settingsPath);
                }
                catch (JsonParseException)
                {
                    // Treated as never toggled, which is what an absent file means.
                }
            }
            var isEnabled = settings?.Root[bundles.FlagKey]?.BoolValue != false;

            // What Claude Desktop would substitute before running this. The trailing
            // separator goes: manifests write `${__dirname}/server/index.js`, and
            // keeping it would produce a doubled separator.
            server.Placeholders["__dirname"] =
                entry.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            foreach (var member in settings?.Root["userConfig"]?.Members ?? [])
            {
                var value = member.Value.StringValue
                    ?? (member.Value.Elements is { } elements
                        ? string.Join(' ', elements.Select(e => e.StringValue).OfType<string>())
                        : null);
                if (value is not null) server.Placeholders[$"user_config.{member.Key}"] = value;
            }

            outcome.Servers.Add(new FoundServer(
                name, server, isEnabled ? Enablement.Enabled : Enablement.Disabled));
        }

        return outcome;
    }
}
