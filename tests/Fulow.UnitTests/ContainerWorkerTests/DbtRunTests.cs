using ContainerWorker.Jobs;
using ContainerWorker.Options;
using ContainerWorker.Services;
using FluentAssertions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using System.Text;
using System.Text.Json;

namespace Fulow.UnitTests.ContainerWorkerTests;

[Trait("Worker Unit Tests", "ContainerWorker dbt runs: planning the container and reading run_results.json.")]
public class DbtRunTests
{
    private static Dictionary<string, JsonElement> Json(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);

    private static DbtRunJobData GitJob(Action<DbtRunJobData> change = null)
    {
        var data = new DbtRunJobData
        {
            Adapter = DbtAdapter.Postgres,
            GitUrl = "https://github.com/acme/analytics.git",
            Profile = Json("""{ "host": "dwh", "port": 5432, "user": "dbt", "password": "p{{ass}}", "dbname": "dwh", "schema": "analytics" }"""),
        };

        change?.Invoke(data);

        return data;
    }

    #region Planning

    [Fact]
    public void Plan_ShouldRunTheOfficialImage_WithTheGeneratedProfile()
    {
        var plan = DbtRunPlanner.Plan(GitJob(), new DbtOptions(), new DockerOptions());

        plan.Container.Image.Should().Be("ghcr.io/dbt-labs/dbt-postgres:1.9.latest");
        plan.Command.Should().Be("build");
        plan.RunResultsPath.Should().Be("/tmp/fulow-dbt/target/run_results.json");
        plan.Container.Entrypoint.Take(2).Should().Equal("/bin/sh", "-c");
        plan.Container.Command.Should().Equal("build", "--profiles-dir", "/fulow/files/profiles", "--profile", "fulow", "--target", "fulow");
        plan.Container.SuccessExitCodes.Should().Equal(0, 1, 2);
        plan.Container.Environment.Should().Contain("FULOW_DBT_GIT_URL", "https://github.com/acme/analytics.git")
                                      .And.Contain("DBT_TARGET_PATH", "/tmp/fulow-dbt/target")
                                      .And.Contain("FULOW_DBT_PROFILE", "fulow");
    }

    [Fact]
    public void Profile_ShouldKeepStringsInEnvironmentVariables_NotInTheFile()
    {
        var plan = DbtRunPlanner.Plan(GitJob(), new DbtOptions(), new DockerOptions());
        var yaml = plan.Container.InputFiles["profiles/profiles.yml"];

        yaml.Should().Contain("type: postgres")
                .And.Contain("password: \"{{ env_var('FULOW_DBT_P_PASSWORD') }}\"")
                .And.Contain("port: 5432")
                .And.Contain("threads: 4")
                .And.NotContain("p{{ass}}");
        plan.Container.Environment["FULOW_DBT_P_PASSWORD"].Should().Be("p{{ass}}");
    }

    [Fact]
    public void Profile_ShouldNameTheOdbcDriver_ForTheMicrosoftAdapters()
    {
        var yaml = DbtRunPlanner.BuildProfilesYml(DbtAdapter.Fabric, "prod", Json("""{ "host": "x.datawarehouse.fabric.microsoft.com", "authentication": "ServicePrincipal" }"""), new Dictionary<string, string>());

        yaml.Should().Contain("type: fabric").And.Contain("driver: \"ODBC Driver 18 for SQL Server\"").And.Contain("    prod:");
    }

    [Fact]
    public void Plan_ShouldPassSelectionVarsAndFlags_AsArguments()
    {
        var plan = DbtRunPlanner.Plan(GitJob(d =>
        {
            d.Command = DbtCommand.Run;
            d.Select = ["tag:daily", "+orders"];
            d.Exclude = ["tag:slow"];
            d.Vars = Json("""{ "run_date": "2026-01-31" }""");
            d.FullRefresh = true;
            d.FailFast = true;
            d.Threads = 8;
            d.Target = "prod";
            d.ExtraArguments = ["--warn-error"];
        }), new DbtOptions(), new DockerOptions());

        plan.Container.Command.Should().Equal("run", "--profiles-dir", "/fulow/files/profiles", "--profile", "fulow", "--target", "prod",
                                              "--select", "tag:daily", "+orders", "--exclude", "tag:slow",
                                              "--vars", """{"run_date":"2026-01-31"}""", "--full-refresh", "--fail-fast", "--threads", "8", "--warn-error");
    }

    [Fact]
    public void Plan_ShouldSendTheGitTokenAsAHeader_NeverInTheUrlOrArguments()
    {
        var plan = DbtRunPlanner.Plan(GitJob(d => { d.GitToken = "ghp_secret"; d.GitRef = "release/2026.01"; }), new DbtOptions(), new DockerOptions());

        var header = plan.Container.Environment["FULOW_DBT_GIT_AUTH"];
        header.Should().Be("Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:ghp_secret")));
        plan.Container.Environment["FULOW_DBT_GIT_REF"].Should().Be("release/2026.01");
        plan.Container.Environment["FULOW_DBT_GIT_URL"].Should().NotContain("ghp_secret");
        plan.Container.Command.Should().NotContain(a => a.Contains("ghp_secret"));
    }

    [Theory]
    [InlineData("http://github.com/acme/a.git")]
    [InlineData("https://user:pw@github.com/acme/a.git")]
    [InlineData("git@github.com:acme/a.git")]
    public void Plan_ShouldRefuseGitUrlsThatAreNotPlainHttps(string url)
        => FluentActions.Invoking(() => DbtRunPlanner.Plan(GitJob(d => d.GitUrl = url), new DbtOptions(), new DockerOptions()))
                        .Should().Throw<PermanentJobException>().WithMessage("*https*");

    [Fact]
    public void Plan_ShouldMountAProjectFolderReadOnly_OnlyWhereTheWorkerAllowsMounts()
    {
        var plan = DbtRunPlanner.Plan(GitJob(d => { d.GitUrl = null; d.ProjectPath = "/srv/dbt/analytics"; d.ProjectSubdirectory = "transform"; }), new DbtOptions(), new DockerOptions());

        plan.Container.Volumes.Should().Equal("/srv/dbt/analytics:/fulow/source:ro");
        plan.Container.Environment["FULOW_DBT_SUBDIR"].Should().Be("transform");

        FluentActions.Invoking(() => ContainerRunPlanner.Plan(plan.Container, new DockerOptions())).Should().Throw<PermanentJobException>().WithMessage("*AllowHostMounts*");

        var spec = ContainerRunPlanner.Plan(plan.Container, new DockerOptions { AllowHostMounts = true, AllowedHostPaths = ["/srv/dbt"] });
        spec.Mounts.Should().ContainSingle(m => m.ReadOnly && m.ContainerPath == "/fulow/source");
    }

    [Fact]
    public void Plan_ShouldNeedExactlyOneProjectSource()
    {
        FluentActions.Invoking(() => DbtRunPlanner.Plan(GitJob(d => d.GitUrl = null), new DbtOptions(), new DockerOptions())).Should().Throw<PermanentJobException>().WithMessage("*GitUrl*ProjectPath*");
        FluentActions.Invoking(() => DbtRunPlanner.Plan(GitJob(d => d.ProjectPath = "/srv/x"), new DbtOptions(), new DockerOptions())).Should().Throw<PermanentJobException>();
    }

    [Fact]
    public void Plan_ShouldAskForAnImage_ForAdaptersWithoutAnOfficialOne()
    {
        FluentActions.Invoking(() => DbtRunPlanner.Plan(GitJob(d => d.Adapter = DbtAdapter.Synapse), new DbtOptions(), new DockerOptions()))
                     .Should().Throw<PermanentJobException>().WithMessage("*build/dbt/Dockerfile*Dbt:Images:synapse*");

        var options = new DbtOptions { Images = new(StringComparer.OrdinalIgnoreCase) { ["synapse"] = "registry.example.com/dbt-synapse:1.9" } };

        DbtRunPlanner.Plan(GitJob(d => d.Adapter = DbtAdapter.Synapse), options, new DockerOptions()).Container.Image.Should().Be("registry.example.com/dbt-synapse:1.9");
    }

    [Fact]
    public void Plan_ShouldRefuseACustomImage_WhenTheWorkerDoesNot()
        => FluentActions.Invoking(() => DbtRunPlanner.Plan(GitJob(d => d.Image = "evil/dbt"), new DbtOptions { AllowCustomImage = false }, new DockerOptions()))
                        .Should().Throw<PermanentJobException>().WithMessage("*AllowCustomImage*");

    [Fact]
    public void Plan_ShouldRefuseFullRefresh_ForTests()
        => FluentActions.Invoking(() => DbtRunPlanner.Plan(GitJob(d => { d.Command = DbtCommand.Test; d.FullRefresh = true; }), new DbtOptions(), new DockerOptions()))
                        .Should().Throw<PermanentJobException>().WithMessage("*FullRefresh*");

    [Fact]
    public void Plan_ShouldUseTheProjectsOwnProfiles_WhenNoneIsGiven()
    {
        var plan = DbtRunPlanner.Plan(GitJob(d => d.Profile = null), new DbtOptions(), new DockerOptions());

        plan.Container.Command.Should().Equal("build", "--profiles-dir", ".");
        plan.Container.InputFiles.Should().NotContainKey("profiles/profiles.yml");
    }

    [Fact]
    public void Plan_ShouldRefuseReservedEnvironmentAndArguments()
    {
        FluentActions.Invoking(() => DbtRunPlanner.Plan(GitJob(d => d.Environment = new() { ["FULOW_DBT_GIT_URL"] = "x" }), new DbtOptions(), new DockerOptions())).Should().Throw<PermanentJobException>();
        FluentActions.Invoking(() => DbtRunPlanner.Plan(GitJob(d => d.ExtraArguments = ["--profiles-dir"]), new DbtOptions(), new DockerOptions())).Should().Throw<PermanentJobException>();
        FluentActions.Invoking(() => DbtRunPlanner.Plan(GitJob(d => d.ProjectSubdirectory = "../etc"), new DbtOptions(), new DockerOptions())).Should().Throw<PermanentJobException>();
    }

    [Fact]
    public void Plan_ShouldBeAValidContainerRun()
    {
        var spec = ContainerRunPlanner.Plan(DbtRunPlanner.Plan(GitJob(d => d.Files = new() { ["keyfile.json"] = "{}" }), new DbtOptions(), new DockerOptions()).Container, new DockerOptions());

        spec.InputFiles.Should().ContainKeys("profiles/profiles.yml", "keyfile.json");
        spec.Environment.Should().Contain(e => e.StartsWith("FULOW_DBT_P_HOST="));
    }

    #endregion

    #region Results

    private const string RunResults = """
        {
          "metadata": { "dbt_version": "1.9.4", "invocation_id": "inv-1" },
          "elapsed_time": 12.5,
          "results": [
            { "unique_id": "model.shop.stg_orders", "status": "success", "execution_time": 1.2346, "message": "SELECT 120", "failures": null,
              "adapter_response": { "rows_affected": 120 }, "relation_name": "\"dwh\".\"analytics\".\"stg_orders\"",
              "timing": [ { "name": "compile", "started_at": "2026-01-31T01:00:00.000000Z", "completed_at": "2026-01-31T01:00:01Z" },
                          { "name": "execute", "started_at": "2026-01-31T01:00:01Z", "completed_at": "2026-01-31T01:00:02Z" } ] },
            { "unique_id": "test.shop.not_null_orders_id.abc123", "status": "fail", "execution_time": 0.5, "message": "Got 3 results, configured to fail if != 0", "failures": 3, "adapter_response": {} },
            { "unique_id": "test.shop.unique_orders_id.def456", "status": "warn", "execution_time": 0.4, "message": "Got 1 result", "failures": 1 },
            { "unique_id": "model.shop.orders", "status": "skipped", "execution_time": 0 }
          ]
        }
        """;

    [Fact]
    public void Parse_ShouldReadEveryNode_FailuresFirst()
    {
        var result = DbtRunResults.Parse(RunResults, "build", 0);

        result.Success.Should().BeFalse();
        result.Total.Should().Be(4);
        result.DbtVersion.Should().Be("1.9.4");
        result.InvocationId.Should().Be("inv-1");
        result.ElapsedSeconds.Should().Be(12.5);
        result.Summary.Should().Be("PASS=1 WARN=1 ERROR=1 SKIP=1 TOTAL=4");
        result.Results.Select(r => r.Status).Should().Equal("fail", "warn", "success", "skipped");

        var model = result.Results.Single(r => r.ResourceType == "model" && r.Status == "success");
        model.Name.Should().Be("stg_orders");
        model.RowsAffected.Should().Be(120);
        model.ExecutionTimeSeconds.Should().Be(1.235);
        model.StartedAt.Should().Be(new DateTimeOffset(2026, 1, 31, 1, 0, 0, TimeSpan.Zero));
        model.CompletedAt.Should().Be(new DateTimeOffset(2026, 1, 31, 1, 0, 2, TimeSpan.Zero));

        result.Results[0].Failures.Should().Be(3);
        result.Results[0].Name.Should().Be("not_null_orders_id.abc123");
    }

    [Fact]
    public void DescribeFailure_ShouldNameEachFailedNode()
    {
        var message = DbtRunResults.DescribeFailure(DbtRunResults.Parse(RunResults, "build", 0));

        message.Should().StartWith("dbt build failed: 1 node(s) failed (PASS=1 WARN=1 ERROR=1 SKIP=1 TOTAL=4).")
               .And.Contain("- test not_null_orders_id.abc123: fail: Got 3 results");
    }

    [Fact]
    public void Parse_ShouldCountWarningsAsSuccess()
        => DbtRunResults.Parse("""{"results":[{"unique_id":"test.p.t","status":"warn"},{"unique_id":"model.p.m","status":"success"}]}""", "test", 0).Success.Should().BeTrue();

    [Fact]
    public void Parse_ShouldListOnlyTheLimit_ButCountEveryNode()
    {
        var result = DbtRunResults.Parse(RunResults, "build", 2);

        result.Results.Should().HaveCount(2);
        result.ResultsTruncated.Should().BeTrue();
        result.StatusCounts.Values.Sum().Should().Be(4);
    }

    [Fact]
    public void Parse_ShouldRefuseOtherJson()
        => FluentActions.Invoking(() => DbtRunResults.Parse("""{"nodes":{}}""", "build", 0)).Should().Throw<JsonException>();

    #endregion
}
