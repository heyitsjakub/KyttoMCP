using Kytto.Core.Clients;
using Kytto.Core.Json;
using Kytto.Core.Model;
using Kytto.Core.Secrets;
using Kytto.Core.Tests.Support;

namespace Kytto.Core.Tests;

/// <summary>
/// OpenCode v2 keeps servers under <c>mcp.servers</c> and still reads v1 entries directly
/// under <c>mcp</c>, in one file if need be. Every edit has to reach the entry where it is
/// and use the off switch that format reads.
/// </summary>
public class OpenCodeV2Tests
{
    private const string Config = """
        {
          // v2 keeps servers one level down.
          "mcp": {
            "timeout": { "startup": 45000 },
            "servers": {
              "github": {
                "type": "local",
                "command": ["npx", "-y", "@modelcontextprotocol/server-github"],
                "environment": { "GITHUB_PERSONAL_ACCESS_TOKEN": "ghp_examplevalue1234567890" },
                "codemode": false,
              },
              "paused": {
                "type": "remote",
                "url": "https://mcp.example.com/mcp",
                "disabled": true,
              },
            },
            "old": {
              "type": "local",
              "command": ["uvx", "old-mcp"],
            },
          },
          "tools": { "github_delete_*": false },
        }
        """;

    private static ToggleHarness MakeHarness(string config = Config)
    {
        var harness = new ToggleHarness();
        harness.Write(config, NewClientFixtures.OpenCodePath);
        harness.Write(NewClientFixtures.CursorConfig, NewClientFixtures.CursorPath);
        return harness;
    }

    private static string Text(ToggleHarness harness) => harness.Text(NewClientFixtures.OpenCodePath);

    private static JsonNode? Value(ToggleHarness harness, params string[] path) =>
        JsonDocument.Parse(Text(harness)).ValueAt(path);

    private static string[] InOpenCode(DiscoveryResult result) => result.Servers
        .Where(server => server.EnabledIn.GetValueOrDefault(ClientId.OpenCode, Enablement.Absent) != Enablement.Absent)
        .Select(server => server.Name)
        .Order(StringComparer.Ordinal)
        .ToArray();

    [Fact]
    public void ServersUnderTheNestedMapAreFoundBesideV1EntriesAndSettingsAreNotServers()
    {
        using var harness = MakeHarness();

        var result = harness.Discover();
        Assert.Equal(["github", "old", "paused"], InOpenCode(result));
        Assert.DoesNotContain(result.Diagnostics, entry => entry.ClientID == ClientId.OpenCode);
        Assert.Equal(Enablement.Enabled, harness.Server("github").EnabledIn[ClientId.OpenCode]);
        Assert.Equal("npx", harness.Server("github").Command);
        Assert.Equal(Enablement.Disabled, harness.Server("paused").EnabledIn[ClientId.OpenCode]);
        Assert.Equal(Enablement.Enabled, harness.Server("old").EnabledIn[ClientId.OpenCode]);
    }

    [Fact]
    public void EachEntryIsSwitchedWithTheFlagItsOwnFormatReads()
    {
        using var harness = MakeHarness();

        harness.Toggles.SetEnabled(false, harness.Server("github"), ClientId.OpenCode);
        Assert.True(Value(harness, "mcp", "servers", "github", "disabled")?.BoolValue);
        Assert.Null(Value(harness, "mcp", "servers", "github", "enabled"));
        Assert.Equal(Enablement.Disabled, harness.Server("github").EnabledIn[ClientId.OpenCode]);

        // Off and on again leaves the file as it was, byte for byte.
        harness.Toggles.SetEnabled(true, harness.Server("github"), ClientId.OpenCode);
        Assert.Equal(Config, Text(harness));

        harness.Toggles.SetEnabled(false, harness.Server("old"), ClientId.OpenCode);
        Assert.False(Value(harness, "mcp", "old", "enabled")?.BoolValue);
        Assert.Null(Value(harness, "mcp", "old", "disabled"));
        Assert.Null(Value(harness, "mcp", "servers", "enabled"));

        harness.Toggles.SetEnabled(true, harness.Server("paused"), ClientId.OpenCode);
        Assert.Null(Value(harness, "mcp", "servers", "paused", "disabled"));
        Assert.Equal(Enablement.Enabled, harness.Server("paused").EnabledIn[ClientId.OpenCode]);
    }

    [Fact]
    public void AServerCopiedOrAddedJoinsTheNestedMap()
    {
        using var harness = MakeHarness();

        harness.Toggles.SetEnabled(true, harness.Server("fetch"), ClientId.OpenCode);
        harness.Authoring().Create(
            new ServerDraft { Name = "time", Command = "uvx" }, [ClientId.OpenCode], harness.Discover().Servers);

        Assert.Equal("local", Value(harness, "mcp", "servers", "fetch", "type")?.StringValue);
        Assert.Equal("local", Value(harness, "mcp", "servers", "time", "type")?.StringValue);
        Assert.Equal(["timeout", "servers", "old"], Value(harness, "mcp")!.Keys);
        // Indented like the entries it sits beside.
        Assert.Contains("\n      \"time\": {\n        \"type\"", Text(harness).ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(NewClientFixtures.OpenCodeConfig, false)]
    [InlineData("{}", false)]
    [InlineData("""{"mcp":{"servers":{"type":"local","command":["a"]}}}""", false)]
    [InlineData("""{"mcp":{"timeout":{"type":"remote","url":"https://t.example.com/mcp"}}}""", false)]
    [InlineData("""{"mcp":{"timeout":{"startup":1}}}""", true)]
    [InlineData("""{"mcp":{"servers":{}}}""", true)]
    public void ANewServerGoesIntoTheFormatTheFileAlreadyUses(string config, bool nested)
    {
        using var harness = MakeHarness(config);
        harness.Authoring().Create(
            new ServerDraft { Name = "time", Command = "uvx" }, [ClientId.OpenCode], harness.Discover().Servers);

        Assert.Equal(nested, Value(harness, "mcp", "servers", "time") is not null);
        Assert.Equal(!nested, Value(harness, "mcp", "time") is not null);
    }

    [Fact]
    public void EditingRenamingRepairingToolSwitchesRotationAndRemovalReachTheNestedEntry()
    {
        using var harness = MakeHarness();

        var github = harness.Server("github");
        harness.Authoring().Update(
            ServerDraft.Editing(github) with { Name = "gh" }, "github", github, harness.Discover().Servers);
        // A rename is the key, and the tool rules that name the server.
        Assert.Equal(
            Config.Replace("\"github\": {", "\"gh\": {", StringComparison.Ordinal)
                .Replace("github_delete_*", "gh_delete_*", StringComparison.Ordinal),
            Text(harness));

        harness.Authoring().ReplaceArgument(harness.Server("gh"), new Dictionary<ClientId, ArgumentEdit>
        {
            [ClientId.OpenCode] = new(
                1, "@modelcontextprotocol/server-github", "@modelcontextprotocol/server-github@1.2.3"),
        });
        Assert.Equal(["-y", "@modelcontextprotocol/server-github@1.2.3"], harness.Server("gh").Args);

        var server = harness.Server("gh");
        new ToolSwitchService(harness.Home, new ConfigWriter(harness.Backups), harness.Ledger).SetDisabledTools(
            new HashSet<string> { "get_issue" }, ["get_issue", "list_repos"], server, ClientId.OpenCode);
        Assert.False(Value(harness, "tools", "gh_get_issue")?.BoolValue);

        var servers = harness.Discover().Servers;
        var secrets = new SecretsService(
            harness.Home, new ConfigWriter(harness.Backups), harness.Ledger, new InMemorySecretStore());
        var record = secrets.Scan(servers).First(candidate => candidate.Key == "GITHUB_PERSONAL_ACCESS_TOKEN");
        secrets.Rotate(record.Id, "ghp_rotatedvalue0987654321", servers, alsoStore: false);
        Assert.Equal("ghp_rotatedvalue0987654321", harness.Server("gh").Env[0].Value);

        harness.Authoring().RemoveFrom(harness.Server("gh"), ClientId.OpenCode);
        Assert.Equal(["paused"], Value(harness, "mcp", "servers")!.Keys);
        Assert.NotNull(Value(harness, "mcp", "old"));
        Assert.Contains("// v2 keeps servers one level down.", Text(harness), StringComparison.Ordinal);
    }

    [Fact]
    public void ARenameCannotTakeANameTheOtherMapHolds()
    {
        using var harness = MakeHarness();
        var github = harness.Server("github");

        Assert.ThrowsAny<Exception>(() => harness.Authoring().Update(
            ServerDraft.Editing(github) with { Name = "old" }, "github", github, [github]));
        Assert.Equal(Config, Text(harness));
    }

    [Fact]
    public void AV1ServerNamedLikeASettingIsStillAServer()
    {
        using var harness = MakeHarness(
            """{"mcp":{"servers":{"type":"local","command":["a"]},"timeout":{"type":"remote","url":"https://t.example.com/mcp"}}}""");

        Assert.Equal("a", harness.Server("servers").Command);
        harness.Toggles.SetEnabled(false, harness.Server("timeout"), ClientId.OpenCode);
        Assert.False(Value(harness, "mcp", "timeout", "enabled")?.BoolValue);
        harness.Toggles.SetEnabled(false, harness.Server("servers"), ClientId.OpenCode);
        Assert.False(Value(harness, "mcp", "servers", "enabled")?.BoolValue);
    }

    [Fact]
    public void ANameInBothFormatsShowsTheOneOpenCodeUsesAndIsNotEdited()
    {
        const string config =
            """{"mcp":{"x":{"type":"local","command":["v1"]},"servers":{"x":{"type":"local","command":["v2"]}}}}""";
        using var harness = MakeHarness(config);

        var result = harness.Discover();
        Assert.Equal("v2", result.Servers.Single(server => server.Name == "x").Command);
        Assert.Contains(result.Diagnostics, entry => entry.Message.Contains("defined twice", StringComparison.Ordinal));

        Assert.ThrowsAny<Exception>(() =>
            harness.Toggles.SetEnabled(false, harness.Server("x"), ClientId.OpenCode));
        Assert.ThrowsAny<Exception>(() =>
            harness.Authoring().RemoveFrom(harness.Server("x"), ClientId.OpenCode));
        Assert.Equal(config, Text(harness));
    }

    [Fact]
    public void TheFlagOlderVersionsWroteIntoTheMapIsExplainedNotListed()
    {
        const string config = """{"mcp":{"servers":{"a":{"type":"local","command":["a"]}, "enabled": false}}}""";
        using var harness = MakeHarness(config);

        var result = harness.Discover();
        Assert.Equal(["a"], InOpenCode(result));
        var diagnostic = Assert.Single(result.Diagnostics, entry => entry.ClientID == ClientId.OpenCode);
        Assert.Contains("ignores every server", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("\"enabled\"", diagnostic.Message, StringComparison.Ordinal);
        // Kytto names the line; it does not remove it.
        Assert.Equal(config, Text(harness));
    }

    [Fact]
    public void TwoNestedMapsAreRefusedRatherThanGuessedBetween()
    {
        const string config =
            """{"mcp":{"servers":{"a":{"type":"local","command":["a"]}},"servers":{"b":{"type":"local","command":["b"]}}}}""";
        using var harness = MakeHarness(config);

        var result = harness.Discover();
        Assert.Empty(InOpenCode(result));
        Assert.Contains(result.Diagnostics, entry => entry.ClientID == ClientId.OpenCode);
        Assert.ThrowsAny<Exception>(() =>
            harness.Toggles.SetEnabled(true, harness.Server("fetch"), ClientId.OpenCode));
        Assert.Equal(config, Text(harness));
    }

    [Fact]
    public void ABackupNamesTheServersInBothMaps()
    {
        using var harness = MakeHarness();
        harness.Toggles.SetEnabled(false, harness.Server("github"), ClientId.OpenCode);

        var backup = harness.Backups.List(ClientId.OpenCode)[0];
        Assert.Equal(
            ["github", "old", "paused"],
            harness.Backups.ServerNames(backup, harness.Resolver())!.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AServerImportedSwitchedOffJoinsAV2FileAsDisabled()
    {
        using var source = new ToggleHarness();
        using var destination = new ToggleHarness();
        source.Write(
            """{"mcpServers":{"memory":{"command":"npx","args":["-y","@modelcontextprotocol/server-memory"],"env":{"KEY":"original-secret"}}}}""",
            NewClientFixtures.CursorPath);
        destination.Write(
            """{"mcp":{"servers":{"kept":{"type":"local","command":["a"]}}}}""", NewClientFixtures.OpenCodePath);
        var summary = source.ExportTo();
        var service = destination.Portable();
        var preview = service.Preview(
            source.PortableFile(), [ClientId.OpenCode], PortableTestSupport.Inputs(summary));
        service.Apply(preview.Id);

        var servers = Value(destination, "mcp", "servers")!;
        Assert.Equal(["kept", "memory"], servers.Keys);
        Assert.True(servers["memory"]?["disabled"]?.BoolValue);
        Assert.Null(servers["memory"]?["enabled"]);
        Assert.Equal(Enablement.Disabled, destination.Server("memory").EnabledIn[ClientId.OpenCode]);
    }
}
