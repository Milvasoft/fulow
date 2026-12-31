using FluentAssertions;
using Fulow.Api.AppStartup;
using Fulow.Api.Services.Webhooks;
using Fulow.Api.Utils;
using Fulow.Application.Utils.Constants;
using Fulow.Domain.JsonModels;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Milvasoft.Components.Rest.Enums;
using Milvasoft.Core.Abstractions.Localization;
using Milvasoft.Core.Exceptions;
using Milvasoft.Core.Helpers;
using Milvasoft.Core.Utils.Converters;
using Milvasoft.Middlewares.ExceptionHandling;
using Milvasoft.Middlewares.Http;
using Milvasoft.Types.Classes;
using Moq;
using Npgsql;
using System.Text;
using System.Text.Json;

namespace Fulow.UnitTests.InfrastructureTests;

/// <summary>
/// The exception handling with the registrations of the application (<see cref="ExceptionHandlingRules"/>): every exception escaping
/// the pipeline becomes a JSON envelope with the right status code, and nothing sensitive reaches the log.
/// </summary>
[Trait("Infrastructure Unit Tests", "Exception handling.")]
public class ExceptionHandlingTests
{
    static ExceptionHandlingTests() => new ServiceCollection().ConfigureCurrentMilvaJsonSerializerOptions();

    [Fact]
    public async Task Invoke_ShouldPassThrough_WhenNextDoesNotThrow()
    {
        var context = CreateContext();

        await Create(c => { c.Response.StatusCode = StatusCodes.Status204NoContent; return Task.CompletedTask; }).InvokeAsync(context);

        context.Response.StatusCode.Should().Be(204);
        ReadBody(context).Should().BeEmpty();
    }

    [Fact]
    public async Task Invoke_ShouldAnswer200WithTheMessage_ForUserFriendlyExceptions()
    {
        var context = CreateContext();

        await Middleware(new MilvaUserFriendlyException("SomeBusinessRule")).InvokeAsync(context);

        await AssertBodyAsync(context, 200, "SomeBusinessRule", MessageType.Warning);
    }

    [Fact]
    public async Task Invoke_ShouldFormatTheMessageWithTheArguments_ForUserFriendlyExceptions()
    {
        var context = CreateContext();

        await Middleware(new MilvaUserFriendlyException(MilvaException.WrongPaginationParams, 5)).InvokeAsync(context);

        context.Response.StatusCode.Should().Be(200);
        FirstMessage(context).Should().Be("text of WrongPaginationParamsException (5)");
    }

    [Theory]
    [InlineData(401, null, MessageKey.Unauthorized)]
    [InlineData(401, MessageKey.SessionTimeout, MessageKey.SessionTimeout)]
    [InlineData(403, null, MessageKey.Forbidden)]
    [InlineData(403, MessageKey.ApiKeySuperAdminNotAllowed, MessageKey.ApiKeySuperAdminNotAllowed)]
    [InlineData(419, null, MessageKey.SessionTimeout)]
    public async Task Invoke_ShouldWriteTheStatusAndTheKeyOfTheThrowHelpers(int statusCode, string messageKey, string expectedKey)
    {
        // A key passed to the helper overrides the default key of the status code.
        var context = CreateContext();

        var middleware = Create(c =>
        {
            switch (statusCode)
            {
                case 401:
                    c.Response.ThrowWithUnauthorized(messageKey);
                    break;
                case 403:
                    c.Response.ThrowWithForbidden(messageKey);
                    break;
                default:
                    c.Response.ThrowWithSessionTimeout(messageKey);
                    break;
            }

            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        await AssertBodyAsync(context, statusCode, expectedKey, MessageType.Warning);
    }

    [Theory]
    [InlineData(401, MessageKey.Unauthorized)]
    [InlineData(419, MessageKey.SessionTimeout)]
    public async Task Invoke_ShouldKeepThePresetStatus_WhenAuthenticationThrowsWithoutAMessage(int statusCode, string expectedKey)
    {
        // OnAuthenticationFailed sets the status code and throws an empty exception.
        var context = CreateContext();

        context.Response.StatusCode = statusCode;

        await Middleware(new MilvaUserFriendlyException()).InvokeAsync(context);

        await AssertBodyAsync(context, statusCode, expectedKey, MessageType.Warning);
    }

    [Theory]
    [InlineData(MessageConstant.DuplicateDataViolationPgCode, "duplicate", MessageKey.PostgreDuplicateDataException, false)]
    [InlineData(MessageConstant.ForeignKeyViolationPgCode, "foreign key", MessageKey.PostgreBasedException, false)]
    [InlineData(MessageConstant.DefaultDataCannotModifyPgCode, MessageConstant.DefaultDataCannotModifyPgMessage + " modified", MessageKey.DefaultValueCannotModify, false)]
    [InlineData(MessageConstant.DefaultDataCannotModifyPgCode, "another raise", MessageKey.PostgreBasedException, true)]
    [InlineData("42P01", "relation does not exist", MessageKey.PostgreBasedException, true)]
    public async Task Invoke_ShouldAnswer200_AndLogOnlyTheUnexpectedOnes_ForPostgresExceptions(string sqlState, string message, string expectedKey, bool logged)
    {
        var exception = Postgres(sqlState, message);

        // Thrown directly, and wrapped the way EF Core does.
        foreach (var thrown in new Exception[] { exception, new InvalidOperationException("outer", exception) })
        {
            var provider = new CapturingLoggerProvider();
            using var loggerFactory = new LoggerFactory([provider]);
            var context = CreateContext();

            await Middleware(thrown, loggerFactory).InvokeAsync(context);

            await AssertBodyAsync(context, 200, expectedKey, MessageType.Warning);

            provider.Levels.Should().Equal(logged ? [LogLevel.Error] : []);

            // The provider's exception is logged, not the one that wraps it.
            if (logged)
                provider.Fields.Single()["message"].Should().Be(exception.Message);
        }
    }

    [Fact]
    public async Task Invoke_ShouldAnswer500WithoutDetails_ForUnhandledExceptions()
    {
        var exceptions = new Exception[]
        {
            new InvalidOperationException("boom"),

            // A connection failure is not an answer of PostgreSQL.
            new NpgsqlException("connection refused"),
            new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge),
        };

        foreach (var exception in exceptions)
        {
            var provider = new CapturingLoggerProvider();
            using var loggerFactory = new LoggerFactory([provider]);
            var context = CreateContext();

            await Middleware(exception, loggerFactory).InvokeAsync(context);

            await AssertBodyAsync(context, 500, MessageKey.UnhandledException, MessageType.Error);

            ReadBody(context).Should().NotContain(exception.Message);
            context.Response.Headers.CacheControl.Should().BeEmpty();
            context.Items[nameof(Exception)].Should().BeSameAs(exception);
            provider.Levels.Should().Equal(LogLevel.Error);
        }
    }

    [Fact]
    public async Task Invoke_ShouldAnswer500AndLog_WhenTheClientAbortedTheRequest()
    {
        var provider = new CapturingLoggerProvider();
        using var loggerFactory = new LoggerFactory([provider]);
        var context = CreateContext();

        context.RequestAborted = new CancellationToken(canceled: true);

        await Middleware(new OperationCanceledException(), loggerFactory).InvokeAsync(context);

        context.Response.StatusCode.Should().Be(500);
        provider.Levels.Should().Equal(LogLevel.Error);
    }

    [Fact]
    public async Task Invoke_ShouldNotLog_ForUserFriendlyExceptions()
    {
        var provider = new CapturingLoggerProvider();
        using var loggerFactory = new LoggerFactory([provider]);

        await Middleware(new MilvaUserFriendlyException("SomeBusinessRule"), loggerFactory).InvokeAsync(CreateContext());

        provider.Levels.Should().BeEmpty();
    }

    [Fact]
    public async Task Invoke_ShouldLogTheRequestAndTheException()
    {
        var exception = new InvalidOperationException("boom");

        var provider = await LogAsync(exception, request =>
        {
            request.PathBase = "/base";
            request.QueryString = new QueryString("?page=1");
            request.ContentLength = 12;
        });

        var fields = provider.Fields.Should().ContainSingle().Subject;

        fields["{OriginalFormat}"].Should().Be(LogTemplate.ExceptionWithRequest);
        fields["message"].Should().Be("boom");
        fields["Severity"].Should().Be("Information");
        fields["Timestamp"].Should().BeOfType<DateTimeOffset>();
        fields["Method"].Should().Be("POST");
        fields["Path"].Should().Be("/api/v1.0/users");
        fields["UserName"].Should().Be("Anonymous");
        fields["@Exception"].Should().Be(exception.ToJson());

        provider.LoggedRequest.Method.Should().Be("POST");
        provider.LoggedRequest.AbsoluteUri.Should().Be("https://api.test/base/api/v1.0/users?page=1");
        provider.LoggedRequest.QueryString.Should().Be("?page=1");
        provider.LoggedRequest.ContentLength.Should().Be(12);
        provider.LoggedRequest.Body.Should().BeNull();
    }

    [Fact]
    public async Task Invoke_ShouldLogOnlyTheAllowedHeaders()
    {
        var provider = await LogAsync(new InvalidOperationException("boom"), request =>
        {
            request.Headers.Accept = new Microsoft.Extensions.Primitives.StringValues(["a", "b"]);
            request.Headers.UserAgent = "unit-test";
            request.Headers.Authorization = "Bearer credential";
            request.Headers.Cookie = "credential";
            request.Headers["X-ApiKey"] = "credential";
            request.Headers["X-Custom"] = "credential";
        });

        provider.LoggedRequest.Headers.Should().BeOfType<Dictionary<string, string>>()
                .Which.Should().Equal(new Dictionary<string, string> { ["Accept"] = "a,b", ["User-Agent"] = "unit-test" });
        provider.Text.Should().NotContain("credential");
    }

    [Fact]
    public async Task Invoke_ShouldNotLogTheCredentialsOfTheAddress()
    {
        // The path of a webhook is its credential, and the SignalR client sends its token in the query string.
        var provider = await LogAsync(new InvalidOperationException("boom"), request =>
        {
            request.Path = WebhookService.Path + "/credential";
            request.QueryString = new QueryString("?Access_Token=credential&id=1");
        });

        provider.Fields.Single()["Path"].Should().Be(WebhookService.Path);
        provider.LoggedRequest.AbsoluteUri.Should().Be($"https://api.test{WebhookService.Path}?id=1");
        provider.LoggedRequest.QueryString.Should().Be("?id=1");
        provider.Text.Should().NotContain("credential");
    }

    [Fact]
    public async Task Invoke_ShouldNotLogLineBreaksOfTheRequest()
    {
        var provider = await LogAsync(new InvalidOperationException("boom"), request =>
        {
            request.Method = "PO\r\nST";
            request.Path = "/api\r\n/users";
            request.Headers.UserAgent = "unit\r\n-test";
        });

        // The path escapes them itself.
        provider.Fields.Single()["Path"].Should().Be("/api%0D%0A/users");
        provider.LoggedRequest.Method.Should().Be("POST");
        provider.LoggedRequest.Headers.Should().BeOfType<Dictionary<string, string>>().Which["User-Agent"].Should().Be("unit-test");
    }

    [Fact]
    public async Task Invoke_ShouldNotRewriteTheResponse_WhenItHasAlreadyStarted()
    {
        // The request ends without an exception.
        var context = CreateContext();
        var body = StartResponse(context);

        await Middleware(new InvalidOperationException("boom")).InvokeAsync(context);

        context.Response.StatusCode.Should().Be(200);
        body.Length.Should().Be(0);
    }

    [Fact]
    public async Task ErrorResponseWriter_ShouldDoNothing_WhenTheResponseHasStarted()
    {
        var context = CreateContext();
        var body = StartResponse(context);

        await ErrorResponseWriter.WriteAsync(context, MessageKey.Forbidden, 403);

        context.Response.StatusCode.Should().Be(200);
        body.Length.Should().Be(0);
    }

    /// <summary>Creates the middleware with the options the application registers.</summary>
    private static MilvaExceptionHandlingMiddleware Create(RequestDelegate next, ILoggerFactory loggerFactory = null)
    {
        using var serviceProvider = new ServiceCollection().AddExceptionHandling().BuildServiceProvider();

        return new(next,
                   serviceProvider.GetRequiredService<IOptions<ExceptionHandlingOptions>>(),
                   (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<MilvaExceptionHandlingMiddleware>());
    }

    private static MilvaExceptionHandlingMiddleware Middleware(Exception toThrow, ILoggerFactory loggerFactory = null) => Create(_ => throw toThrow, loggerFactory);

    private static PostgresException Postgres(string sqlState, string message) => new(message, "ERROR", "ERROR", sqlState);

    private static async Task<CapturingLoggerProvider> LogAsync(Exception exception, Action<HttpRequest> configure)
    {
        var provider = new CapturingLoggerProvider();
        using var loggerFactory = new LoggerFactory([provider]);
        var context = CreateContext();

        configure(context.Request);

        await Middleware(exception, loggerFactory).InvokeAsync(context);

        return provider;
    }

    private static DefaultHttpContext CreateContext()
    {
        var localizer = new Mock<IMilvaLocalizer>();

        localizer.Setup(l => l[It.IsAny<string>()]).Returns((string key) => new LocalizedValue(key, $"text of {key}", true));
        localizer.Setup(l => l[It.IsAny<string>(), It.IsAny<object[]>()])
                 .Returns((string key, object[] arguments) => new LocalizedValue(key, $"text of {key} ({string.Join(", ", arguments)})", true));

        var services = new ServiceCollection();

        services.AddSingleton(localizer.Object);
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor());

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };

        context.Request.Method = "POST";
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("api.test");
        context.Request.Path = "/api/v1.0/users";
        context.Response.Body = new MemoryStream();

        return context;
    }

    private static Stream StartResponse(HttpContext context)
    {
        var body = context.Response.Body;

        context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());

        return body;
    }

    /// <summary>Compares the whole body and its content type with the envelope <see cref="ErrorResponseWriter"/> writes.</summary>
    private static async Task AssertBodyAsync(HttpContext context, int statusCode, string messageKey, MessageType messageType)
    {
        var expected = CreateContext();

        await ErrorResponseWriter.WriteAsync(expected, messageKey, statusCode, messageType);

        context.Response.StatusCode.Should().Be(statusCode);
        context.Response.ContentType.Should().Be(expected.Response.ContentType);
        ReadBody(context).Should().Be(ReadBody(expected)).And.Contain("\"key\":\"\"").And.Contain($"\"statusCode\":{statusCode}");
        FirstMessage(context).Should().Be($"text of {messageKey}");
    }

    private static string ReadBody(HttpContext context) => Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

    private static string FirstMessage(HttpContext context)
    {
        using var document = JsonDocument.Parse(ReadBody(context));

        return document.RootElement.GetProperty("messages")[0].GetProperty("message").GetString();
    }

    /// <summary>Captures every log entry written through the factory handed to the middleware.</summary>
    private sealed class CapturingLoggerProvider : ILoggerProvider, ILogger
    {
        public List<LogLevel> Levels { get; } = [];

        public List<Dictionary<string, object>> Fields { get; } = [];

        public RequestInfo LoggedRequest => (RequestInfo)Fields.Single()["@RequestInfoJson"];

        /// <summary>Everything that was logged, with the request the way a structured sink writes it.</summary>
        public string Text => string.Join(Environment.NewLine, Fields.Select(fields => string.Join(" ", fields.Values.Select(value => value is RequestInfo ? JsonSerializer.Serialize(value) : value?.ToString()))));

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            Levels.Add(logLevel);
            Fields.Add(new Dictionary<string, object>((IEnumerable<KeyValuePair<string, object>>)state));
        }

        public void Dispose()
        {
        }
    }

    private sealed class StartedResponseFeature : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }
}
