using System.Text;
using Kytto.Core.Clients;
using Kytto.Core.Json;
using Kytto.Core.Toml;

namespace Kytto.Core;

/// <summary>One refresh's view of each config, including files that could not be read.</summary>
internal sealed class DiscoveryReadCache
{
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);
    private readonly Dictionary<string, Snapshot> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(ClientId Client, PlatformPath File), string> _serverMaps = [];

    internal IEnumerable<string> RequestedPaths => _files.Keys;

    internal string ResolveServerMap(ClientPathResolver resolver, PlatformPath file, ClientId client)
    {
        if (!_serverMaps.TryGetValue((client, file), out var path))
        {
            path = resolver.ResolveServerMap(file, client);
            _serverMaps.Add((client, file), path);
        }
        return path;
    }

    internal string? Read(string path, Action<string, string?>? recordDigest = null)
    {
        var file = FileAt(path);
        recordDigest?.Invoke(path, file.Digest);
        return file.Text;
    }

    internal JsonDocument Json(string path) => FileAt(path).Json.Value;

    internal TomlDocument Toml(string path) => FileAt(path).Toml.Value;

    private Snapshot FileAt(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!_files.TryGetValue(fullPath, out var file))
        {
            file = ReadFile(fullPath);
            _files.Add(fullPath, file);
        }
        return file;
    }

    private static Snapshot ReadFile(string path)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new Snapshot(null, null);
        }

        var digest = Digest.Of(bytes);
        try
        {
            return new Snapshot(Utf8.GetString(bytes), digest);
        }
        catch (DecoderFallbackException)
        {
            return new Snapshot(null, digest);
        }
    }

    private sealed class Snapshot(string? text, string? digest)
    {
        internal string? Text { get; } = text;
        internal string? Digest { get; } = digest;
        internal Lazy<JsonDocument> Json { get; } = new(() => JsonDocument.Parse(Readable(text)));
        internal Lazy<TomlDocument> Toml { get; } = new(() => TomlDocument.Parse(Readable(text)));

        private static string Readable(string? text) =>
            text ?? throw new InvalidOperationException("The config could not be read.");
    }
}
