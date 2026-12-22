using FluentAssertions;
using Fulow.Api.Services.Apps;
using Fulow.Application.Features.Apps;
using Fulow.Application.Utils.Constants;
using Fulow.Infrastructure.Persistence.Context;
using Fulow.Infrastructure.Services.Secrets;
using Fulow.IntegrationTests.TestBase;
using Microsoft.Extensions.DependencyInjection;
using Milvasoft.Components.Rest.MilvaResponse;
using Milvasoft.Fulow.Sdk.Domain;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit.Abstractions;

namespace Fulow.IntegrationTests.ControllersTests;

/// <summary>
/// End to end: a visitor without an account runs a job from a published app. The visitor changes only the fields the
/// author opened, so the secrets of the job stay with the address the author saved.
/// </summary>
[Collection(nameof(FulowTestCollection))]
[Trait("Controller Integration Tests", "Job fields visitors of an app may fill in.")]
public class AppJobFieldsTests(CustomWebApplicationFactory factory, ITestOutputHelper output) : IntegrationTestBase(factory, output)
{
    private const string _savedUrl = "https://api.example/v1";

    [Theory]
    [InlineData("form", null)]
    [InlineData("code", null)]
    [InlineData("code", "send")]
    public async Task Visitor_ShouldNotSendTheJobAndItsSecretToAnotherAddress(string componentId, string action)
    {
        await SeedRootUserAndSuperAdminRoleAsync();

        var secretName = $"it-{Guid.NewGuid():N}";
        var secretValue = $"value-{Guid.NewGuid():N}";
        var variable = EnvironmentSecretProvider.ToVariableName("FULOW_SECRET_", secretName);

        Environment.SetEnvironmentVariable(variable, secretValue);

        try
        {
            var job = await SeedJobAsync(secretName);

            await using var rabbit = await RabbitQueue.BindAsync(_factory, job);

            var visitor = await OpenAppAsync(job.Id);

            // The page offers only the opened field.
            var page = await (await visitor.PostAsJsonAsync($"{AppRuntimeService.PublicPath}/describe", new { })).Content.ReadFromJsonAsync<JsonObject>();
            page["schemas"]["form"]["properties"].AsObject().Select(p => p.Key).Should().Equal("note");

            // The attack: another address for a job that carries a secret in a header.
            var attack = await visitor.PostAsJsonAsync($"{AppRuntimeService.PublicPath}/run", new { componentId, action, input = new { url = "https://evil.example" } });

            attack.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await rabbit.GetAsync()).Should().BeNull("nothing may be sent to a worker");

            // The opened field works, and the secret goes to the saved address.
            var run = await visitor.PostAsJsonAsync($"{AppRuntimeService.PublicPath}/run", new { componentId, action, input = new { note = "hello" } });

            run.StatusCode.Should().Be(HttpStatusCode.OK, await run.Content.ReadAsStringAsync());

            var message = await rabbit.GetAsync();
            message.Should().NotBeNull();

            using var body = JsonDocument.Parse(message);
            using var data = JsonDocument.Parse(body.RootElement.GetProperty("jobData").GetString());

            data.RootElement.GetProperty("url").GetString().Should().Be(_savedUrl);
            data.RootElement.GetProperty("note").GetString().Should().Be("hello");
            data.RootElement.GetProperty("headers").GetProperty("Authorization").GetString().Should().Be($"Bearer {secretValue}");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    /// <summary>Publishes an app over the job as its author, and returns a client without an account that opens it.</summary>
    private async Task<HttpClient> OpenAppAsync(Guid jobId)
    {
        var author = await _factory.CreateClient().LoginAsync();

        var response = await author.PostAsJsonAsync($"{GlobalConstant.RoutePrefix}/v1.0/apps/app", new
        {
            name = $"app-{Guid.NewGuid():N}",
            isPublished = true,
            definition = new
            {
                components = new object[]
                {
                    new { id = "form", type = "form", jobId, fields = new[] { "note" } },
                    new { id = "code", type = "code", code = "<p>x</p>", jobId, fields = new[] { "note" }, actions = new[] { new { name = "send", jobId, waitForResult = false, fields = new[] { "note" } } } }
                }
            }
        });

        var created = await response.Content.ReadFromJsonAsync<Response<AppTokenDto>>();
        created.IsSuccess.Should().BeTrue(created.Messages?.FirstOrDefault()?.Message);

        var visitor = _factory.CreateClient();
        visitor.DefaultRequestHeaders.Add(AppRuntimeService.TokenHeader, created.Data.Path.Split('/')[^1]);

        return visitor;
    }

    private async Task<ScheduledJob> SeedJobAsync(string secretName)
    {
        var dbContext = _serviceProvider.GetRequiredService<FulowDbContext>();
        var workerId = $"appit{Guid.NewGuid():N}";

        var job = new ScheduledJob
        {
            Id = Guid.CreateVersion7(),
            DisplayName = "App job",
            JobNameInWorker = "HttpRequestSenderJob",
            JobData = $$$"""{"url":"{{{_savedUrl}}}","note":"saved","headers":{"Authorization":"Bearer {{secret:{{{secretName}}}}}"}}""",
            ExecuteAt = DateTime.UtcNow.AddHours(1),
            IsActive = true,
            WorkerId = workerId,
            RoutingPattern = $"{workerId}.*",
            CreationDate = DateTime.UtcNow,
            CreatorUserName = GlobalConstant.SystemUsername
        };

        await dbContext.ScheduledJobs.AddAsync(job);
        await dbContext.SaveChangesAsync();

        return job;
    }
}
