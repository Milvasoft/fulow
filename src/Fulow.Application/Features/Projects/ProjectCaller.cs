using Microsoft.AspNetCore.Http;
using Fulow.Application.Utils.Projects;
using System.Globalization;
using System.Security.Claims;

namespace Fulow.Application.Features.Projects;

/// <summary>
/// The caller of a projects request: who it is, whether it is a super admin, and what it may do with the members of a
/// project. The permissions in the principal are the ones of the request's project (see the claims transformation).
/// </summary>
public sealed class ProjectCaller(IHttpContextAccessor httpContextAccessor, IProjectContext projectContext, IProjectDirectory directory)
{
    private ClaimsPrincipal User => httpContextAccessor.HttpContext?.User;

    /// <summary>
    /// True for a super admin.
    /// </summary>
    public bool IsSuperAdmin => User?.IsInRole(PermissionCatalog.App.SuperAdmin) == true;

    /// <summary>
    /// The project the request runs in, or null when it has none.
    /// </summary>
    public int? RequestProjectId => projectContext.Kind == ProjectScopeKind.Resolved ? projectContext.ProjectId : null;

    /// <summary>
    /// True when the caller holds <paramref name="permission"/> in the request's project.
    /// </summary>
    public bool Has(string permission) => IsSuperAdmin || User?.IsInRole(permission) == true;

    /// <summary>
    /// The caller's permissions in the request's project.
    /// </summary>
    public IReadOnlyCollection<string> Permissions => [.. (User?.FindAll(ClaimTypes.Role) ?? []).Select(c => c.Value).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The caller's user id, or null for an api key.
    /// </summary>
    public async Task<int?> GetUserIdAsync(CancellationToken cancellationToken)
    {
        if (int.TryParse(User?.FindFirstValue(FulowClaimTypes.UserId), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            return id;

        var name = User?.Identity?.Name;

        return string.IsNullOrWhiteSpace(name) ? null : await directory.FindUserIdAsync(name, cancellationToken);
    }

    /// <summary>
    /// True when the caller may see the members of <paramref name="projectId"/>: with the instance permission for every
    /// project, or with the member permission of that project while working in it.
    /// </summary>
    public bool CanListMembers(int projectId)
        => Has(PermissionCatalog.ProjectManagement.List) || (RequestProjectId == projectId && Has(PermissionCatalog.ProjectMemberManagement.List));

    /// <summary>
    /// True when the caller may change the members of <paramref name="projectId"/>.
    /// </summary>
    public bool CanManageMembers(int projectId)
        => Has(PermissionCatalog.ProjectManagement.Update) || (RequestProjectId == projectId && Has(PermissionCatalog.ProjectMemberManagement.Update));

    /// <summary>
    /// The caller's permissions in <paramref name="projectId"/>, which decide the roles they may give or take away there:
    /// the principal's when the request runs in that project, otherwise the ones of the caller's membership of it (none
    /// when not a member, and none for an api key). The permissions of the request's project never count for another
    /// project, so an owner of one project cannot make themselves owner of another.
    /// </summary>
    public async Task<IReadOnlyCollection<string>> GetPermissionsInAsync(int projectId, CancellationToken cancellationToken)
    {
        if (RequestProjectId == projectId)
            return Permissions;

        var userId = await GetUserIdAsync(cancellationToken);

        if (userId is null)
            return [];

        return await directory.GetMembershipPermissionsAsync(userId.Value, projectId, cancellationToken) ?? [];
    }
}
