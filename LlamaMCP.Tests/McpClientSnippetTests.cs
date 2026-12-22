using System.Text.Json.Nodes;

namespace LlamaMCP.Tests;

/// <summary>
/// Offline unit tests for the <c>--gen_mcp</c> client registration snippet
/// generator (<see cref="McpClientSnippet"/>): per-client shape, case-insensitive
/// client resolution, unknown-client error, and stdout purity (the snippet is the
/// only thing the generator ever produces — no banner, no progress lines).
/// </summary>
public sealed class McpClientSnippetTests
{
    /// <summary>Parses a generated snippet and returns the <c>mcpServers</c> entry for the fixed server key.</summary>
    private static JsonObject GenerateServer(string client) =>
        JsonNode.Parse(McpClientSnippet.Generate(client))!.AsObject()["mcpServers"]!.AsObject()[McpClientSnippet.ServerKey]!.AsObject();

    [Theory]
    [InlineData("zoo")]
    [InlineData("ZOO")]
    [InlineData("Zoo")]
    [InlineData("  zoo  ")]
    public void Generate_Zoo_SnippetHasBaseShapePlusZooExtras(string client)
    {
        var server = GenerateServer(client);

        Assert.Equal(Environment.ProcessPath, server["command"]!.GetValue<string>());
        Assert.Empty(server["args"]!.AsArray());
        Assert.Empty(server["env"]!.AsObject());
        Assert.False(server["disabled"]!.GetValue<bool>());
        Assert.Equal(McpClientSnippet.ToolNames, server["alwaysAllow"]!.AsArray().Select(static n => n!.GetValue<string>()).ToArray());
    }

    [Theory]
    [InlineData("cline")]
    [InlineData("CLINE")]
    [InlineData("Cline")]
    public void Generate_Cline_SnippetHasBaseShapePlusAutoApprove(string client)
    {
        var server = GenerateServer(client);

        Assert.Equal(Environment.ProcessPath, server["command"]!.GetValue<string>());
        Assert.Empty(server["args"]!.AsArray());
        Assert.Empty(server["env"]!.AsObject());
        Assert.False(server["disabled"]!.GetValue<bool>());
        Assert.Equal(McpClientSnippet.ToolNames, server["autoApprove"]!.AsArray().Select(static n => n!.GetValue<string>()).ToArray());
        Assert.Null(server["alwaysAllow"]); // Cline's schema uses autoApprove, not Zoo's alwaysAllow
    }

    [Theory]
    [InlineData("roo")]
    [InlineData("ROO")]
    [InlineData("Roo")]
    public void Generate_Roo_SnippetHasBaseShapeOnly(string client)
    {
        var server = GenerateServer(client);

        Assert.Equal(Environment.ProcessPath, server["command"]!.GetValue<string>());
        Assert.Empty(server["args"]!.AsArray());
        Assert.Empty(server["env"]!.AsObject());
        // Roo's schema is unverified on this machine — the base shape only, no extras.
        Assert.Null(server["disabled"]);
        Assert.Null(server["alwaysAllow"]);
        Assert.Null(server["autoApprove"]);
    }

    [Fact]
    public void Generate_UnknownClient_ThrowsListingSupportedNames()
    {
        var ex = Assert.Throws<McpClientSnippetException>(() => McpClientSnippet.Generate("cursor"));

        Assert.Contains("cursor", ex.Message);
        foreach (var name in McpClientSnippet.SupportedClients)
        {
            Assert.Contains(name, ex.Message);
        }
    }

    [Fact]
    public void Generate_PrettyPrintsMultilineJson()
    {
        var snippet = McpClientSnippet.Generate("zoo");

        // Pretty-printed: multiple lines, indented — the paste surface is readable JSON.
        Assert.True(snippet.Contains('\n'));
        Assert.Contains("\n  ", snippet);
    }

    [Fact]
    public void Generate_StdoutPurity_SnippetIsTheOnlyOutput()
    {
        // The generator is pure string shaping: no writer is involved, so nothing
        // (banner, progress, trace) can ever land alongside the snippet on stdout.
        var snippet = McpClientSnippet.Generate("zoo");

        Assert.DoesNotContain("LlamaMCP:", snippet);
        Assert.DoesNotContain("listening", snippet);
        Assert.DoesNotContain("generated:", snippet);
    }

    [Fact]
    public void SupportedClients_MatchesSpecNames()
    {
        Assert.Equal(["zoo", "cline", "roo"], McpClientSnippet.SupportedClients);
    }

    [Fact]
    public void ServerKey_IsStableAcrossClients()
    {
        // Every client's snippet uses the same mcpServers key — the key is chosen
        // once, not per client.
        foreach (var client in McpClientSnippet.SupportedClients)
        {
            var root = JsonNode.Parse(McpClientSnippet.Generate(client))!.AsObject();
            var servers = root["mcpServers"]!.AsObject();
            Assert.Single(servers);
            Assert.NotNull(servers[McpClientSnippet.ServerKey]);
        }
    }
}