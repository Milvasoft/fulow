using FluentAssertions;
using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using Moq;
using SqlWorker.Jobs;
using SqlWorker.Options;
using SqlWorker.Services;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Fulow.UnitTests.WorkerTests;

[Trait("SQL Worker", "Databricks SQL warehouses through the Statement Execution API, against a fake workspace.")]
public class DatabricksSqlRunnerTests
{
    private static readonly DatabricksConnectionInfo _connection = DatabricksConnectionInfo.Parse("Host=https://adb-1.azuredatabricks.net;WarehouseId=wh1;Token=dapi-token;Catalog=main;Schema=sales");

    /// <summary>
    /// Answers requests in order and records them.
    /// </summary>
    private sealed class FakeWorkspace(params (HttpStatusCode Status, string Body)[] responses) : HttpMessageHandler
    {
        private int _next;

        public List<(HttpMethod Method, string Path, string Body, string Authorization)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery, body, request.Headers.Authorization?.ToString()));

            var (status, text) = responses[Math.Min(_next++, responses.Length - 1)];

            return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }

    private static IJobContext Context(CancellationToken cancellationToken = default)
    {
        var context = new Mock<IJobContext>();
        context.SetupGet(c => c.CancellationToken).Returns(cancellationToken);
        return context.Object;
    }

    private static DatabricksSqlRunner Runner(FakeWorkspace workspace) => new(new HttpClient(workspace), (c, _) => Task.FromResult(c.Token)) { PollInterval = TimeSpan.Zero };

    private const string Columns = """{"schema":{"columns":[{"name":"id","type_name":"INT"},{"name":"name","type_name":"STRING"},{"name":"amount","type_name":"DECIMAL"}]}}""";

    [Fact]
    public async Task Reader_ShouldSubmitPollAndReadEveryChunk()
    {
        var workspace = new FakeWorkspace(
            (HttpStatusCode.OK, """{"statement_id":"s1","status":{"state":"PENDING"}}"""),
            (HttpStatusCode.OK, $$$"""{"statement_id":"s1","status":{"state":"SUCCEEDED"},"manifest":{{{Columns}}},"result":{"data_array":[["1","a","1.50"]],"next_chunk_internal_link":"/api/2.0/sql/statements/s1/result/chunks/1"}}"""),
            (HttpStatusCode.OK, """{"data_array":[["2",null,"2"]]}"""));

        var json = await Runner(workspace).RunAsync(_connection,
                                                    SqlParameterRewriter.Rewrite("SELECT * FROM orders WHERE id > @min", SqlProviderType.Databricks, new Dictionary<string, object> { ["min"] = 0 }),
                                                    SqlQueryType.Reader, 0, 0, 30, Context());

        json.Should().Be("""{"queryType":"Reader","rowCount":2,"data":[{"id":1,"name":"a","amount":1.50},{"id":2,"name":null,"amount":2}],"success":true}""");

        var submit = JsonNode.Parse(workspace.Requests[0].Body)!;
        workspace.Requests[0].Path.Should().Be("/api/2.0/sql/statements/");
        workspace.Requests[0].Authorization.Should().Be("Bearer dapi-token");
        submit["warehouse_id"]!.GetValue<string>().Should().Be("wh1");
        submit["statement"]!.GetValue<string>().Should().Be("SELECT * FROM orders WHERE id > :min");
        submit["catalog"]!.GetValue<string>().Should().Be("main");
        submit["parameters"]![0]!.ToJsonString().Should().Be("""{"name":"min","type":"INT","value":"0"}""");
        workspace.Requests[1].Path.Should().Be("/api/2.0/sql/statements/s1");
        workspace.Requests[2].Path.Should().Be("/api/2.0/sql/statements/s1/result/chunks/1");
    }

    [Fact]
    public async Task Reader_ShouldAskOneRowMoreThanKept_AndMarkTheResultTruncated()
    {
        var workspace = new FakeWorkspace((HttpStatusCode.OK, $$$"""{"statement_id":"s1","status":{"state":"SUCCEEDED"},"manifest":{{{Columns}}},"result":{"data_array":[["1","a","1"],["2","b","2"],["3","c","3"]]}}"""));

        var json = await Runner(workspace).RunAsync(_connection, new SqlRewrittenQuery("SELECT * FROM t", []), SqlQueryType.Reader, 2, 0, 30, Context());

        JsonNode.Parse(workspace.Requests[0].Body)!["row_limit"]!.GetValue<int>().Should().Be(3);
        json.Should().Contain("\"rowCount\":2").And.Contain("\"truncated\":true");
    }

    [Fact]
    public async Task NonQuery_ShouldReturnTheAffectedRows()
    {
        var workspace = new FakeWorkspace((HttpStatusCode.OK, """{"statement_id":"s1","status":{"state":"SUCCEEDED"},"manifest":{"schema":{"columns":[{"name":"num_affected_rows","type_name":"LONG"},{"name":"num_inserted_rows","type_name":"LONG"}]}},"result":{"data_array":[["12","12"]]}}"""));

        var json = await Runner(workspace).RunAsync(_connection, new SqlRewrittenQuery("INSERT INTO t SELECT * FROM s", []), SqlQueryType.NonQuery, 0, 0, 30, Context());

        json.Should().Be("""{"queryType":"NonQuery","affectedRows":12,"success":true}""");
    }

    [Fact]
    public async Task FailedStatement_ShouldFailPermanently_WithDatabricksMessage()
    {
        var workspace = new FakeWorkspace((HttpStatusCode.OK, """{"statement_id":"s1","status":{"state":"FAILED","error":{"error_code":"BAD_REQUEST","message":"[TABLE_OR_VIEW_NOT_FOUND] The table `nope` cannot be found."}}}"""));

        await FluentActions.Awaiting(() => Runner(workspace).RunAsync(_connection, new SqlRewrittenQuery("SELECT * FROM nope", []), SqlQueryType.Reader, 0, 0, 30, Context()))
                           .Should().ThrowAsync<PermanentJobException>().WithMessage("*TABLE_OR_VIEW_NOT_FOUND*");
    }

    [Fact]
    public async Task WrongToken_ShouldFailPermanently()
    {
        var workspace = new FakeWorkspace((HttpStatusCode.Forbidden, """{"error_code":"PERMISSION_DENIED","message":"Invalid access token."}"""));

        await FluentActions.Awaiting(() => Runner(workspace).RunAsync(_connection, new SqlRewrittenQuery("SELECT 1", []), SqlQueryType.Scalar, 0, 0, 30, Context()))
                           .Should().ThrowAsync<PermanentJobException>().WithMessage("*403*Invalid access token*");
    }

    [Fact]
    public async Task Timeout_ShouldCancelTheStatement()
    {
        var workspace = new FakeWorkspace((HttpStatusCode.OK, """{"statement_id":"s9","status":{"state":"RUNNING"}}"""));
        var runner = new DatabricksSqlRunner(new HttpClient(workspace), (c, _) => Task.FromResult(c.Token)) { PollInterval = TimeSpan.FromMilliseconds(200) };

        await FluentActions.Awaiting(() => runner.RunAsync(_connection, new SqlRewrittenQuery("SELECT slow()", []), SqlQueryType.Reader, 0, 0, 1, Context()))
                           .Should().ThrowAsync<TimeoutException>();

        workspace.Requests.Should().Contain(r => r.Method == HttpMethod.Post && r.Path == "/api/2.0/sql/statements/s9/cancel");
    }

    [Fact]
    public void ConvertValue_ShouldReadTheColumnType()
    {
        DatabricksSqlRunner.ConvertValue(JsonValue.Create("42"), "LONG").Should().Be(42L);
        DatabricksSqlRunner.ConvertValue(JsonValue.Create("true"), "BOOLEAN").Should().Be(true);
        DatabricksSqlRunner.ConvertValue(JsonValue.Create("2.5"), "DOUBLE").Should().Be(2.5);
        DatabricksSqlRunner.ConvertValue(JsonValue.Create("2026-01-31"), "DATE").Should().Be("2026-01-31");
        DatabricksSqlRunner.ConvertValue(null, "INT").Should().BeNull();
    }
}
