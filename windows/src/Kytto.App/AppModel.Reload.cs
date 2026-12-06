using System.Text.Json;
using Kytto.App.Ipc;
using Kytto.Core;
using Kytto.Core.Clients;
using Kytto.Core.Doctor;
using Kytto.Core.Gateway;
using Kytto.Core.Settings;

namespace Kytto.App;

/// <summary>
/// Re-reading the configs without holding the window still.
/// </summary>
/// <remarks>
/// <para>
/// A watcher event, a click on Refresh: both used to run a whole discovery pass on the UI
/// thread. Claude Code rewrites <c>~/.claude.json</c> after nearly every message, so on a
/// long-used machine that was a pass over megabytes of history every few seconds, and the
/// window stalled for each one.
/// </para>
/// <para>
/// The pass now runs on a worker thread and is <em>applied</em> on the caller's context. Two
/// things keep that safe, because writes stay synchronous and stay the source of truth:
/// the digests a pass sees are collected in a ledger of its own and adopted only when the
/// pass is applied — a pass that read a file before a write must not tell the next write
/// that the file is still as it was — and a pass that overlapped a write is discarded and
/// run again, since what it saw may predate the write.
/// </para>
/// </remarks>
internal sealed partial class AppModel
{
    private const int BackgroundAttempts = 3;

    private readonly Lock _reloadGate = new();
    private readonly SemaphoreSlim _backgroundReloads = new(1);
    private int _reloadGeneration;
    private bool _disposed;
    private bool _hasDiscoveryResult;
    private Task? _initialDiscovery;

    internal bool HasDiscoveryResult => _hasDiscoveryResult;

    // The window, tray and IPC callers all await the same first snapshot.
    internal Task EnsureDiscoveredAsync()
    {
        lock (_reloadGate)
        {
            if (_hasDiscoveryResult || _disposed) return Task.CompletedTask;
            if (_initialDiscovery is null || _initialDiscovery.IsCompleted)
            {
                _initialDiscovery = ReloadInBackgroundAsync();
            }
            return _initialDiscovery;
        }
    }

    /// <summary>
    /// Re-reads every config off the UI thread and applies the result.
    /// </summary>
    /// <returns>
    /// Whether anything the page shows is different afterwards. A watcher event that found
    /// the same servers, clients, diagnostics and restart state returns false, so the page
    /// is not redrawn for it.
    /// </returns>
    internal async Task<bool> ReloadInBackgroundAsync()
    {
        await _backgroundReloads.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_disposed) return false;
            var before = _hasDiscoveryResult ? StateFingerprint() : null;
            for (var attempt = 0; attempt < BackgroundAttempts; attempt++)
            {
                var generation = Volatile.Read(ref _reloadGeneration);
                var settings = Settings;
                var pass = await Task.Run(() => ReadDiscovery(settings)).ConfigureAwait(true);

                lock (_reloadGate)
                {
                    if (_disposed) return false;
                    // A synchronous reload completed during the read. Its configs and
                    // digests are newer than this pass may have seen.
                    if (generation != _reloadGeneration) continue;
                    ApplyDiscovery(pass);
                    return before is null || StateFingerprint() != before;
                }
            }

            // Writes kept landing. The synchronous pass cannot be overtaken.
            lock (_reloadGate)
            {
                if (_disposed) return false;
                Reload();
                return before is null || StateFingerprint() != before;
            }
        }
        finally
        {
            _backgroundReloads.Release();
        }
    }

    private DiscoveryPass ReadDiscovery(KyttoSettings settings)
    {
        // Collect the digests first so launch reviews can compare against the previous pass (§22).
        var digests = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var discovery = new Discovery(
            home: _home,
            locator: _locator,
            recordDigest: (path, digest) => digests[path] = digest,
            parked: _parkStore.All()
                .Select(entry => new ParkedEntry(entry.ClientID, entry.ServerName, entry.SourceText))
                .ToArray(),
            metadata: _metadata.All(),
            pathOverrides: settings.ClientPathOverrides,
            customSources: settings.CustomConfigSources,
            projectFolders: settings.ProjectFolders);
        var routes = _gatewayRoutes.All();
        var (result, diagnoses, watchTargets) = discovery.RunWithGateway(GatewayMigration(settings), routes, _watchConfigs);
        return new DiscoveryPass(result, digests, watchTargets, routes, GatewayFindings(diagnoses, routes));
    }

    private void ApplyDiscovery(DiscoveryPass pass)
    {
        _launchReviews.Observe(pass.Result, _ledger.DigestFor, pass.Digests);
        foreach (var (path, digest) in pass.Digests) _ledger.Record(path, digest);
        _current = pass.Result;
        _gatewayFindings = pass.Findings ?? _gatewayFindings;
        if (!_hasDiscoveryResult)
        {
            foreach (var client in ClientIds.All)
            {
                var snapshot = RestartSnapshot(client, pass.Routes);
                _restartBaselines[client] = snapshot;
                _restartObserved[client] = snapshot;
            }
            _hasDiscoveryResult = true;
        }
        else
        {
            RefreshRestartState(pass.Routes);
        }

        if (_watchConfigs)
        {
            // Keep the old watches armed during the read, and carry over any queued event.
            var old = _watcher;
            _watcher = new ConfigWatcher(pass.WatchTargets, () => ConfigsChanged?.Invoke(),
                startPending: old?.HasPendingChange ?? false);
            old?.Dispose();
        }
    }

    private sealed record DiscoveryPass(
        DiscoveryResult Result,
        IReadOnlyDictionary<string, string?> Digests,
        IReadOnlyList<ConfigWatchTarget> WatchTargets,
        IReadOnlyList<GatewayRoute> Routes,
        IReadOnlyDictionary<string, IReadOnlyList<DoctorFinding>>? Findings);

    /// <summary>Everything the page would be told, in the form it would be told it.</summary>
    private string StateFingerprint() => JsonSerializer.Serialize(this.ToStateDto(), Envelope.Json);
}
