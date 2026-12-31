using Milvasoft.Components.Rest.MilvaResponse;
using Milvasoft.Core.Abstractions.Localization;

namespace Fulow.Api.Utils;

/// <summary>
/// Writes the JSON envelope of a failure that is not an exception and never reaches a controller (a project that cannot be used, ambiguous credentials).
/// </summary>
public static class ErrorResponseWriter
{
    /// <summary>
    /// Writes the envelope with the localized message of <paramref name="messageKey"/>. Does nothing when the response has already started.
    /// </summary>
    /// <param name="context"></param>
    /// <param name="messageKey"></param>
    /// <param name="statusCode"></param>
    /// <param name="messageType"></param>
    /// <returns></returns>
    public static async Task WriteAsync(HttpContext context, string messageKey, int statusCode, MessageType messageType = MessageType.Error)
    {
        if (context.Response.HasStarted)
            return;

        var localizer = context.RequestServices.GetService<IMilvaLocalizer>();

        var response = Response.Error(localizer[messageKey], messageType);

        response.StatusCode = statusCode;
        context.Response.StatusCode = statusCode;

        await context.Response.WriteAsJsonAsync(response);
    }
}
