using Microsoft.AspNetCore.Http;
using Fulow.Application.Features.Projects;
using Milvasoft.Middlewares.Http;
using System.Security.Claims;

namespace Fulow.Application.Utils.PermissionManager;

/// <inheritdoc cref="IPrivilegeGuard"/>
public class PrivilegeGuard(IHttpContextAccessor httpContextAccessor,
                            IFulowRepositoryBase<Permission> permissionRepository,
                            IFulowRepositoryBase<RolePermissionRelation> rolePermissionRepository,
                            IFulowRepositoryBase<UserRoleRelation> userRoleRepository,
                            IFulowRepositoryBase<FulowApiKeyPermissionRelation> apiKeyPermissionRepository,
                            IFulowRepositoryBase<ProjectMembership> membershipRepository,
                            ProjectCaller projectCaller) : IPrivilegeGuard
{
    private readonly IHttpContextAccessor _httpContextAccessor = httpContextAccessor;
    private readonly IFulowRepositoryBase<Permission> _permissionRepository = permissionRepository;
    private readonly IFulowRepositoryBase<RolePermissionRelation> _rolePermissionRepository = rolePermissionRepository;
    private readonly IFulowRepositoryBase<UserRoleRelation> _userRoleRepository = userRoleRepository;
    private readonly IFulowRepositoryBase<FulowApiKeyPermissionRelation> _apiKeyPermissionRepository = apiKeyPermissionRepository;
    private readonly IFulowRepositoryBase<ProjectMembership> _membershipRepository = membershipRepository;
    private readonly ProjectCaller _projectCaller = projectCaller;

    private HttpContext Request => _httpContextAccessor.HttpContext;

    private bool IsExempt => Request is null || CallerPermissions.Contains(PermissionCatalog.App.SuperAdmin);

    private HashSet<string> CallerPermissions => [.. Request.User.FindAll(ClaimTypes.Role).Select(claim => claim.Value)];

    /// <summary>
    /// The caller's permissions for instance-level changes (roles, users): the ones they hold in the Default project,
    /// where the permissions of an instance role apply. While the request runs in another project the principal holds
    /// that project's membership instead, which must not count here, or a project owner could copy the permissions
    /// of their own project into an instance role.
    /// </summary>
    private HashSet<string> CallerInstancePermissions
        => Request.Items[Utils.Projects.ProjectResolution.InstancePermissionsItemKey] is IEnumerable<string> permissions
            ? [.. permissions]
            : CallerPermissions;

    /// <inheritdoc/>
    public async Task<bool> AllPermissionsExistAsync(IEnumerable<int> permissionIds, CancellationToken cancellationToken = default)
    {
        var requested = (permissionIds ?? []).Distinct().ToList();

        return (await GetPermissionsAsync(requested, cancellationToken)).Count == requested.Count;
    }

    /// <inheritdoc/>
    public async Task EnsureCanGrantPermissionsAsync(IEnumerable<int> permissionIds, CancellationToken cancellationToken = default)
    {
        if (IsExempt)
            return;

        await EnsureCallerHoldsAsync(permissionIds, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task EnsureCanChangeRolePermissionsAsync(int roleId, IEnumerable<int> permissionIds, CancellationToken cancellationToken = default)
    {
        if (IsExempt)
            return;

        var current = await GetRolePermissionIdsAsync([roleId], cancellationToken);

        var added = (permissionIds ?? []).Except(current).ToList();

        if (added.Count == 0)
            return;

        await EnsureCallerHoldsAsync(added, cancellationToken);

        // The members who have this role get the added permissions in their projects, so the caller holds them there too.
        var memberships = await _membershipRepository.GetAllAsync(condition: membership => membership.RoleId == roleId,
                                                                  projection: membership => new ProjectMembership { ProjectId = membership.ProjectId },
                                                                  cancellationToken: cancellationToken);

        foreach (var projectId in memberships.Select(membership => membership.ProjectId).Distinct())
            await EnsureHoldsAsync(added, await GetCallerPermissionsInAsync(projectId, cancellationToken), cancellationToken);
    }

    /// <inheritdoc/>
    public async Task EnsureCanManageRoleAsync(int roleId, CancellationToken cancellationToken = default)
    {
        if (IsExempt)
            return;

        if (await ContainsSuperAdminAsync(await GetRolePermissionIdsAsync([roleId], cancellationToken), cancellationToken))
            Forbid();
    }

    /// <inheritdoc/>
    public async Task EnsureCanGrantRolesAsync(IEnumerable<int> roleIds, CancellationToken cancellationToken = default)
    {
        if (IsExempt)
            return;

        await EnsureCallerHoldsAsync(await GetRolePermissionIdsAsync([.. roleIds ?? []], cancellationToken), cancellationToken);
    }

    /// <inheritdoc/>
    public async Task EnsureCanGrantRolesAsync(IEnumerable<int> roleIds, IReadOnlyCollection<string> callerPermissions, CancellationToken cancellationToken = default)
    {
        if (IsExempt)
            return;

        // Giving or taking away a role in a project needs a project permission there, whatever the role holds.
        if (callerPermissions?.Any(PermissionScopes.IsProjectPermission) != true)
            Forbid();

        await EnsureHoldsAsync(await GetRolePermissionIdsAsync([.. roleIds ?? []], cancellationToken), [.. callerPermissions], cancellationToken);
    }

    /// <inheritdoc/>
    public async Task EnsureCanChangeUserRolesAsync(int userId, IEnumerable<int> roleIds, CancellationToken cancellationToken = default)
    {
        if (IsExempt)
            return;

        var current = await GetUserRoleIdsAsync(userId, cancellationToken);

        await EnsureCanGrantRolesAsync((roleIds ?? []).Except(current), cancellationToken);
    }

    /// <inheritdoc/>
    public async Task EnsureCanManageUserAsync(int userId, CancellationToken cancellationToken = default)
    {
        if (IsExempt)
            return;

        var roleIds = await GetUserRoleIdsAsync(userId, cancellationToken);
        var permissionIds = await GetRolePermissionIdsAsync(roleIds, cancellationToken);

        if (await ContainsSuperAdminAsync(permissionIds, cancellationToken))
            Forbid();

        // Changing a user (a password reset above all) hands over what that user may do, so the target may not hold an
        // instance permission the caller lacks.
        await EnsureCallerHoldsAsync(permissionIds, cancellationToken);

        // The same goes for what the user may do in each project they are a member of.
        var memberships = await _membershipRepository.GetAllAsync(condition: membership => membership.UserId == userId && membership.Role.Scope == RoleScope.Project && !membership.Role.IsDeleted,
                                                                  projection: membership => new ProjectMembership { ProjectId = membership.ProjectId, RoleId = membership.RoleId },
                                                                  cancellationToken: cancellationToken);

        foreach (var membership in memberships)
            await EnsureHoldsAsync(await GetRolePermissionIdsAsync([membership.RoleId], cancellationToken),
                                   await GetCallerPermissionsInAsync(membership.ProjectId, cancellationToken),
                                   cancellationToken);
    }

    /// <inheritdoc/>
    public async Task EnsureCanGrantApiKeyPermissionsAsync(int? apiKeyId, IEnumerable<int> permissionIds, CancellationToken cancellationToken = default)
    {
        if (Request is null)
            return;

        var requested = (permissionIds ?? []).Distinct().ToList();

        if (await ContainsSuperAdminAsync(requested, cancellationToken))
            Forbid(MessageKey.ApiKeySuperAdminNotAllowed);

        if (IsExempt)
            return;

        // An api key belongs to the request's project, so the permissions the caller holds there are the ones that count.
        var current = apiKeyId is null
            ? []
            : (await _apiKeyPermissionRepository.GetAllAsync(condition: rl => rl.FulowApiKeyId == apiKeyId.Value,
                                                             projection: rl => new FulowApiKeyPermissionRelation { PermissionId = rl.PermissionId },
                                                             cancellationToken: cancellationToken)).Select(rl => rl.PermissionId).ToList();

        await EnsureHoldsAsync(requested.Except(current), CallerPermissions, cancellationToken);
    }

    private Task EnsureCallerHoldsAsync(IEnumerable<int> permissionIds, CancellationToken cancellationToken)
        => EnsureHoldsAsync(permissionIds, CallerInstancePermissions, cancellationToken);

    /// <summary>
    /// The caller's permissions in a project, whichever project the request runs in.
    /// </summary>
    private async Task<HashSet<string>> GetCallerPermissionsInAsync(int projectId, CancellationToken cancellationToken)
        => projectId == ProjectDefaults.DefaultProjectId
            ? CallerInstancePermissions
            : [.. await _projectCaller.GetPermissionsInAsync(projectId, cancellationToken)];

    private async Task EnsureHoldsAsync(IEnumerable<int> permissionIds, HashSet<string> callerPermissions, CancellationToken cancellationToken)
    {
        var permissions = await GetPermissionsAsync(permissionIds, cancellationToken);

        if (!permissions.TrueForAll(permission => callerPermissions.Contains(permission.FormatPermissionAndGroup())))
            Forbid();
    }

    private async Task<bool> ContainsSuperAdminAsync(IEnumerable<int> permissionIds, CancellationToken cancellationToken)
    {
        var permissions = await GetPermissionsAsync(permissionIds, cancellationToken);

        return permissions.Exists(permission => permission.FormatPermissionAndGroup() == PermissionCatalog.App.SuperAdmin);
    }

    private async Task<List<Permission>> GetPermissionsAsync(IEnumerable<int> permissionIds, CancellationToken cancellationToken)
    {
        var ids = permissionIds?.Distinct().ToList() ?? [];

        if (ids.Count == 0)
            return [];

        return [.. await _permissionRepository.GetAllAsync(condition: permission => ids.Contains(permission.Id),
                                                           projection: permission => new Permission { Id = permission.Id, Name = permission.Name, PermissionGroup = permission.PermissionGroup },
                                                           cancellationToken: cancellationToken)];
    }

    private async Task<List<int>> GetRolePermissionIdsAsync(List<int> roleIds, CancellationToken cancellationToken)
    {
        if (roleIds.Count == 0)
            return [];

        var relations = await _rolePermissionRepository.GetAllAsync(condition: relation => roleIds.Contains(relation.RoleId),
                                                                    projection: relation => new RolePermissionRelation { PermissionId = relation.PermissionId },
                                                                    cancellationToken: cancellationToken);

        return [.. relations.Select(relation => relation.PermissionId).Distinct()];
    }

    private async Task<List<int>> GetUserRoleIdsAsync(int userId, CancellationToken cancellationToken)
    {
        var relations = await _userRoleRepository.GetAllAsync(condition: relation => relation.UserId == userId,
                                                              projection: relation => new UserRoleRelation { RoleId = relation.RoleId },
                                                              cancellationToken: cancellationToken);

        return [.. relations.Select(relation => relation.RoleId)];
    }

    private void Forbid(string messageKey = null) => Request.Response.ThrowWithForbidden(messageKey);
}
