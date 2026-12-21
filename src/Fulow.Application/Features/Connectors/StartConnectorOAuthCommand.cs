using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Fulow.Application.Connectors;
using Fulow.Application.Features.Ai.Connections;
using Milvasoft.Components.CQRS.Command;
using Milvasoft.Components.Rest.MilvaResponse;
using Milvasoft.Core.Abstractions;

namespace Fulow.Application.Features.Connectors;

/// <summary>
/// Starts signing a connection in with OAuth 2. Returns the address of the provider's sign-in page. Needs
/// <see cref="AiConnectionSecretAccess.RequiredPermission"/> too, because the sign-in decides the secret the connection sends.
/// </summary>
public record StartConnectorOAuthCommand : ICommand<string>
{
    /// <summary>Id of the connection.</summary>
    public Guid ConnectionId { get; set; }

    /// <summary>Key of the OAuth 2 scheme. Empty uses the connector's first one.</summary>
    public string Auth { get; set; }

    /// <summary>Where the user goes after the sign-in: an http or https address. Empty goes to the API's own address.</summary>
    public string ReturnUrl { get; set; }
}

/// <summary>
/// Handles <see cref="StartConnectorOAuthCommand"/>.
/// </summary>
[UserActivityTrack(UserActivity.UpdateConnectorConnection, RecordRequest = false)]
public record StartConnectorOAuthCommandHandler(IFulowRepositoryBase<ConnectorConnection> ConnectionRepository,
                                                IFulowRepositoryBase<Connector> ConnectorRepository,
                                                IConnectorOAuthService OAuthService,
                                                IOptions<ConnectorOAuthOptions> Options,
                                                IHttpContextAccessor HttpContextAccessor) : IInterceptable, ICommandHandler<StartConnectorOAuthCommand, string>
{
    /// <inheritdoc/>
    public async Task<Response<string>> Handle(StartConnectorOAuthCommand request, CancellationToken cancellationToken)
    {
        if (!HttpContextAccessor.CanChooseSecretTarget())
            return Response<string>.Error(null, ConnectorConnectionFields.MissingPermissionMessage);

        var connection = await ConnectionRepository.GetByIdAsync(request.ConnectionId, cancellationToken: cancellationToken);

        if (connection is null)
            return Response<string>.Error(null, "Connection not found.");

        var (connector, _) = await ConnectorRepository.FindNewestAsync(connection.ConnectorKey, cancellationToken);

        var auth = connector?.Auth.Find(a => a.Type == ConnectorAuthType.OAuth2 && (string.IsNullOrWhiteSpace(request.Auth) || a.Key == request.Auth.Trim()));

        if (auth is null)
            return Response<string>.Error(null, "The connector has no sign-in of that name.");

        var httpRequest = HttpContextAccessor.HttpContext?.Request;
        var requestBase = httpRequest == null ? null : $"{httpRequest.Scheme}://{httpRequest.Host}{httpRequest.PathBase}";
        var callbackBase = string.IsNullOrWhiteSpace(Options.Value.CallbackBaseUrl) ? requestBase : Options.Value.CallbackBaseUrl.Trim().TrimEnd('/');

        string returnUrl = null;

        if (!string.IsNullOrWhiteSpace(request.ReturnUrl))
        {
            returnUrl = ReturnUrlOf(request.ReturnUrl.Trim(), requestBase, callbackBase, Options.Value.ReturnOrigins);

            if (returnUrl == null)
                return Response<string>.Error(null, "The return address must be a page of Fulow: a path, or an address on Fulow's own origin or one listed under FulowConfig:Connectors:OAuth:ReturnOrigins.");
        }

        // A random value the starting browser keeps; the callback finishes the sign-in only when it comes back.
        var binding = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        HttpContextAccessor.HttpContext?.Response.Cookies.Append(IConnectorOAuthService.BindingCookie, binding, new Microsoft.AspNetCore.Http.CookieOptions
        {
            HttpOnly = true,
            Secure = httpRequest?.IsHttps == true,
            SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
            Path = $"{httpRequest?.PathBase}{IConnectorOAuthService.CallbackPath}",
            MaxAge = TimeSpan.FromMinutes(Math.Clamp(Options.Value.StateMinutes, 1, 60)),
            IsEssential = true,
        });

        if (callbackBase == null)
            return Response<string>.Error(null, "The public address of the API is not known. Set FulowConfig:Connectors:OAuth:CallbackBaseUrl.");

        try
        {
            return Response<string>.Success(await OAuthService.StartAsync(connection, auth, callbackBase, returnUrl, binding, cancellationToken));
        }
        catch (ConnectorException ex)
        {
            return Response<string>.Error(null, ex.Message);
        }
    }

    /// <summary>
    /// The address to send the user to after a sign-in, or null when it is not one of Fulow's pages: a path (made absolute
    /// on the request's origin), or an http(s) address on the request's origin, the callback's origin or one of
    /// <paramref name="allowedOrigins"/>. Anything else would make the callback an open redirect.
    /// </summary>
    public static string ReturnUrlOf(string returnUrl, string requestBase, string callbackBase, IEnumerable<string> allowedOrigins)
    {
        if (returnUrl.StartsWith('/') && !returnUrl.StartsWith("//", StringComparison.Ordinal) && !returnUrl.StartsWith("/\\", StringComparison.Ordinal))
            return requestBase == null || !Uri.TryCreate(new Uri(requestBase), returnUrl, out var relative) ? null : relative.ToString();

        if (!Uri.TryCreate(returnUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            return null;

        var origins = new[] { requestBase, callbackBase }.Concat(allowedOrigins ?? [])
                                                        .Where(o => Uri.TryCreate(o, UriKind.Absolute, out _))
                                                        .Select(o => new Uri(o).GetLeftPart(UriPartial.Authority));

        return origins.Contains(uri.GetLeftPart(UriPartial.Authority), StringComparer.OrdinalIgnoreCase) ? uri.ToString() : null;
    }
}
