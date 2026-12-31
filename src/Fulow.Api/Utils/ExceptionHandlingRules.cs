using Fulow.Domain.JsonModels;
using Microsoft.AspNetCore.Http.Extensions;
using Milvasoft.Core.Exceptions;
using Milvasoft.Core.Helpers;
using Milvasoft.Interception.Interceptors.ActivityScope;
using Milvasoft.Middlewares.ExceptionHandling;
using Npgsql;

namespace Fulow.Api.Utils;

/// <summary>
/// What this application decides about an exception that escapes the pipeline: the status code and the message of the answer, and the log
/// entry. The exception handling of Milvasoft.Middlewares (see <c>AddExceptionHandling</c>) calls it.
/// </summary>
public static class ExceptionHandlingRules
{
    // An allow list on purpose: headers such as Authorization, X-ApiKey and Cookie carry credentials and these logs leave the process.
    private static readonly string[] _loggedHeaders = ["Accept", "Accept-Language", "Content-Type", "Origin", "Referer", "User-Agent"];

    private static readonly string _emptyExceptionMessage = new MilvaUserFriendlyException().Message;

    /// <summary>
    /// Resolves the status code and the message key <paramref name="exception"/> is answered with.
    /// </summary>
    /// <param name="context"></param>
    /// <param name="exception"></param>
    /// <returns></returns>
    public static ExceptionMapping Resolve(HttpContext context, Exception exception)
    {
        context.Items[nameof(Exception)] = exception;

        if (exception is MilvaUserFriendlyException userFriendlyException)
            return ResolveUserFriendly(context, userFriendlyException);

        if (FindPostgresException(exception) is { } postgresException)
            return new ExceptionMapping(StatusCodes.Status200OK, FindConstraintMessageKey(postgresException) ?? MessageKey.PostgreBasedException) { MessageType = MessageType.Warning };

        // Never null: the default rules would answer a BadHttpRequestException with its own status code.
        return new ExceptionMapping(StatusCodes.Status500InternalServerError, MessageKey.UnhandledException) { MessageType = MessageType.Error };
    }

    /// <summary>
    /// Logs the exceptions that are not the caller's fault with the request. User-friendly exceptions and constraint violations are not logged.
    /// </summary>
    /// <param name="log"></param>
    public static void WriteLog(ExceptionLogContext log)
    {
        if (log.Exception is MilvaUserFriendlyException || !log.Logger.IsEnabled(LogLevel.Error))
            return;

        var postgresException = FindPostgresException(log.Exception);

        if (postgresException != null && FindConstraintMessageKey(postgresException) != null)
            return;

        var exception = postgresException ?? log.Exception;
        var request = log.HttpContext.Request;

        // The path of a webhook is its credential.
        var path = request.Path.StartsWithSegments(Services.Webhooks.WebhookService.Path) ? new PathString(Services.Webhooks.WebhookService.Path) : request.Path;

        // The SignalR client sends its token in the query string.
        var queryString = new QueryBuilder(request.Query.Where(q => !q.Key.Equals("access_token", StringComparison.OrdinalIgnoreCase))).ToQueryString().ToUriComponent();

        var requestInfo = new RequestInfo
        {
            Method = ForLog(request.Method),
            Headers = _loggedHeaders.Where(request.Headers.ContainsKey).ToDictionary(header => header, header => ForLog(request.Headers[header].ToString())),
            ContentLength = request.ContentLength ?? 0,
            AbsoluteUri = ForLog(string.Concat(request.Scheme,
                                               GlobalConstant.UrlStartSegment,
                                               request.Host.ToUriComponent(),
                                               request.PathBase.ToUriComponent(),
                                               path.ToUriComponent(),
                                               queryString)),
            QueryString = ForLog(queryString)
        };

        log.Logger.LogError(LogTemplate.ExceptionWithRequest,
                            exception.Message,
                            ActivityHelper.Id,
                            LogLevel.Information.ToString(),
                            DateTimeOffset.UtcNow,
                            requestInfo.Method,
                            ForLog(path.ToString()),
                            requestInfo,
                            User.GetCurrentUser(log.HttpContext.RequestServices),
                            exception.ToJson());
    }

    private static ExceptionMapping ResolveUserFriendly(HttpContext context, MilvaUserFriendlyException exception)
    {
        var statusCode = context.Response.StatusCode;

        return statusCode switch
        {
            // ThrowWithUnauthorized / ThrowWithForbidden of Milvasoft.Middlewares throw without a message when no key is passed.
            StatusCodes.Status401Unauthorized => Warning(statusCode, MessageOr(exception, MessageKey.Unauthorized)),
            StatusCodes.Status403Forbidden => Warning(statusCode, MessageOr(exception, MessageKey.Forbidden)),
            StatusCodes.Status419AuthenticationTimeout => Warning(statusCode, MessageKey.SessionTimeout),
            _ => Warning(StatusCodes.Status200OK, exception.Message, exception.ExceptionObject)
        };
    }

    private static ExceptionMapping Warning(int statusCode, string messageKey, object[] arguments = null)
        => new(statusCode, messageKey) { MessageArguments = arguments, MessageType = MessageType.Warning };

    private static string MessageOr(MilvaUserFriendlyException exception, string messageKey) => exception.Message != _emptyExceptionMessage ? exception.Message : messageKey;

    /// <summary>
    /// The message key of a violation the request caused. Null for every other database error, which is logged.
    /// </summary>
    private static string FindConstraintMessageKey(PostgresException exception) => exception.SqlState switch
    {
        MessageConstant.DefaultDataCannotModifyPgCode when exception.Message.Contains(MessageConstant.DefaultDataCannotModifyPgMessage) => MessageKey.DefaultValueCannotModify,
        MessageConstant.DuplicateDataViolationPgCode => MessageKey.PostgreDuplicateDataException,
        MessageConstant.ForeignKeyViolationPgCode => MessageKey.PostgreBasedException,
        _ => null
    };

    // Not DbException: an unreachable database (NpgsqlException) is an unhandled exception. EF Core wraps the provider's exception once.
    private static PostgresException FindPostgresException(Exception exception) => exception as PostgresException ?? exception.InnerException as PostgresException;

    /// <summary>
    /// The request value without line breaks, so that it cannot start a forged entry in a plain-text log.
    /// </summary>
    private static string ForLog(string value) => value?.Replace("\r", string.Empty).Replace("\n", string.Empty);
}
