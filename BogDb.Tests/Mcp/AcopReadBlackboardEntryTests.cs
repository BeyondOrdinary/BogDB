using System.Net;
using System.Text;
using System.Text.Json;
using BogDb.Acop.Mcp.Server;
using BogDb.Acop.Mcp.Server.Adapters;
using Xunit;

namespace BogDb.Tests.Mcp;

/// <summary>
/// An agent that posts a review_request must be able to read the reply without a restart
/// (BeyondOrdinary/ASE#189). These drive the real host over its stdio framing.
/// </summary>
public sealed class AcopReadBlackboardEntryTests
{
    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static async Task<JsonElement> SendAsync(StubHandler handler, string method, object? parameters = null)
    {
        using var backend = new HttpAcopBackend(new Uri("http://clair.test/"),
            AcopTokenProvider.Create("seat-token", null, null, null, null), new HttpClient(handler));
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }) + "\n";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(request));
        using var output = new MemoryStream();
        await new McpServerHost(backend).RunAsync(input, output, CancellationToken.None);
        return JsonDocument.Parse(output.ToArray()).RootElement.Clone();
    }

    private static Task<JsonElement> CallAsync(StubHandler handler, object arguments)
        => SendAsync(handler, "tools/call", new { name = "acop_read_blackboard_entry", arguments });

    [Fact]
    public async Task ToolsList_OffersTheReadToolAsReadOnly()
    {
        var response = await SendAsync(new StubHandler(HttpStatusCode.OK, "{}"), "tools/list");

        var tools = response.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(6, tools.Length);
        var tool = Assert.Single(tools, t => t.GetProperty("name").GetString() == "acop_read_blackboard_entry");
        Assert.True(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.Equal(["coordination_scope_id", "blackboard_entry_id"],
            tool.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(v => v.GetString()!));
    }

    [Fact]
    public async Task Read_SendsOneAuthorizedGetAndReturnsTheDecision()
    {
        var handler = new StubHandler(HttpStatusCode.OK,
            """{"entry":{"blackboardEntryId":"bb:a/b+1:X","status":"Superseded"},"supersededBy":{"entryKind":"Decision","summary":"grant"}}""");

        var response = await CallAsync(handler, new { coordination_scope_id = "scope:a&b", blackboard_entry_id = "bb:a/b+1:X" });

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Null(request.Content);
        Assert.Equal("http://clair.test/blackboard/entry?scopeId=scope%3Aa%26b&entryId=bb%3Aa%2Fb%2B1%3AX", request.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer seat-token", request.Headers.Authorization!.ToString());
        Assert.Equal("grant", response.GetProperty("result").GetProperty("structuredContent")
            .GetProperty("supersededBy").GetProperty("summary").GetString());
    }

    [Fact]
    public async Task Read_AcceptsTheNestedScopeForm()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{}");
        await CallAsync(handler, new { scope = new { scope_id = "s" }, blackboard_entry_id = "bb:1" });
        Assert.Equal("?scopeId=s&entryId=bb%3A1", Assert.Single(handler.Requests).RequestUri!.Query);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Read_ReportsABackendRefusalAsAnError(HttpStatusCode status)
    {
        var response = await CallAsync(new StubHandler(status, """{"error":{"errorCode":"backend_reason"}}"""),
            new { coordination_scope_id = "s", blackboard_entry_id = "bb:1" });

        Assert.False(response.TryGetProperty("result", out _));
        var message = response.GetProperty("error").GetProperty("message").GetString();
        Assert.Contains(((int)status).ToString(), message);
        Assert.Contains("backend_reason", message);
    }

    [Fact]
    public async Task Read_RequiresAnEntryIdBeforeCallingTheBackend()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{}");
        var response = await CallAsync(handler, new { coordination_scope_id = "s" });
        Assert.Contains("blackboard_entry_id", response.GetProperty("error").GetProperty("message").GetString());
        Assert.Empty(handler.Requests);
    }
}
