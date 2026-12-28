using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Fulow.Api.Services.Projects;
using Fulow.Api.Utils;
using Fulow.Application.Features.Projects;
using Fulow.Application.Interfaces;
using Fulow.Application.Utils.Models.Options;
using Fulow.Application.Utils.PermissionManager;
using Fulow.Application.Utils.Projects;
using Fulow.Domain;
using Fulow.Domain.Enums;
using Milvasoft.Core.EntityBases.Concrete;
using Milvasoft.Core.Exceptions;
using Milvasoft.Fulow.Sdk.Domain;
using Moq;
using System.Linq.Expressions;
using System.Security.Claims;

namespace Fulow.UnitTests.InfrastructureTests.Projects;

/// <summary>
/// What a caller may hand out, with the permissions the claims transformation gives them in the request's project.
/// </summary>
[Trait("Category", "Unit")]
public class PrivilegeGuardTests
{
    private const int _payments = 2;
    private const int _caller = 42;
    private const int _other = 43;

    private const string _rolesUpdate = PermissionCatalog.RoleManagement.Update;
    private const string _usersUpdate = PermissionCatalog.UserManagement.Update;
    private const string _secretsList = PermissionCatalog.SecretManagement.List;
    private const string _jobsList = PermissionCatalog.ScheduledJobManagement.List;

    private static readonly List<Permission> _permissions = [.. new[] { _rolesUpdate, _usersUpdate, _secretsList, _jobsList, PermissionCatalog.App.SuperAdmin }.Select((permission, index) => new Permission
    {
        Id = index + 1,
        PermissionGroup = permission.Split('.')[0],
        Name = permission.Split('.')[1]
    })];

    private readonly List<RolePermissionRelation> _rolePermissions = [];
    private readonly List<UserRoleRelation> _userRoles = [];
    private readonly List<ProjectMembership> _members = [];
    private readonly Dictionary<(int UserId, int ProjectId), string[]> _memberships = [];
    private readonly HttpContextAccessor _accessor = new() { HttpContext = new DefaultHttpContext() };

    [Fact]
    public async Task ApiKeyOfAnotherProject_CannotPutItsProjectPermissionsOnAnInstanceRole()
    {
        await SignInAsync(ApiKey(_payments, _rolesUpdate, _secretsList));

        await ShouldBeForbidden(guard => guard.EnsureCanChangeRolePermissionsAsync(10, [Id(_secretsList)]));
        await ShouldBeForbidden(guard => guard.EnsureCanGrantPermissionsAsync([Id(_secretsList)]));

        // Its instance permissions still count.
        await Guard().EnsureCanChangeRolePermissionsAsync(10, [Id(_rolesUpdate)]);
    }

    [Fact]
    public async Task ApiKeyOfAnotherProject_CannotChangeAUserWhoHoldsProjectPermissionsInDefault()
    {
        GiveRole(_other, 10, _secretsList);
        await SignInAsync(ApiKey(_payments, _usersUpdate, _secretsList));

        await ShouldBeForbidden(guard => guard.EnsureCanManageUserAsync(_other));
        await ShouldBeForbidden(guard => guard.EnsureCanChangeUserRolesAsync(_caller, [10]));
        await ShouldBeForbidden(guard => guard.EnsureCanGrantRolesAsync([10]));
    }

    [Fact]
    public async Task ApiKeyOfDefault_CountsAllItsPermissions()
    {
        GiveRole(_other, 10, _secretsList);
        await SignInAsync(ApiKey(ProjectDefaults.DefaultProjectId, _usersUpdate, _rolesUpdate, _secretsList));

        await Guard().EnsureCanChangeRolePermissionsAsync(11, [Id(_secretsList)]);
        await Guard().EnsureCanManageUserAsync(_other);
    }

    [Fact]
    public async Task ApiKeyOfAnotherProject_StillGivesItsProjectPermissionsToKeysOfThatProject()
    {
        await SignInAsync(ApiKey(_payments, _secretsList));

        await Guard().EnsureCanGrantApiKeyPermissionsAsync(null, [Id(_secretsList)]);
        await ShouldBeForbidden(guard => guard.EnsureCanGrantApiKeyPermissionsAsync(null, [Id(_jobsList)]));
    }

    [Fact]
    public async Task UserInAnotherProject_CountsTheirRolesAndDefaultMembershipOnly()
    {
        _memberships[(_caller, _payments)] = [_secretsList];
        _memberships[(_caller, ProjectDefaults.DefaultProjectId)] = [_jobsList];
        await SignInAsync(User(_rolesUpdate), "payments");

        await Guard().EnsureCanGrantPermissionsAsync([Id(_rolesUpdate), Id(_jobsList)]);
        await ShouldBeForbidden(guard => guard.EnsureCanGrantPermissionsAsync([Id(_secretsList)]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("payments")]
    public async Task RoleUsedInAProject_TakesOnlyWhatTheCallerHoldsThere(string project)
    {
        _members.Add(new ProjectMembership { ProjectId = _payments, UserId = _other, RoleId = 20 });
        _memberships[(_caller, _payments)] = [_jobsList];
        await SignInAsync(User(_rolesUpdate, _jobsList, _secretsList), project);

        await Guard().EnsureCanChangeRolePermissionsAsync(20, [Id(_jobsList)]);
        await ShouldBeForbidden(guard => guard.EnsureCanChangeRolePermissionsAsync(20, [Id(_jobsList), Id(_secretsList)]));

        // The same change on a role no member has.
        await Guard().EnsureCanChangeRolePermissionsAsync(21, [Id(_jobsList), Id(_secretsList)]);
    }

    [Fact]
    public async Task RoleUsedInSeveralProjects_IsCheckedInEachOfThem()
    {
        const int billing = 3;

        _members.Add(new ProjectMembership { ProjectId = _payments, UserId = _other, RoleId = 20 });
        _members.Add(new ProjectMembership { ProjectId = billing, UserId = _other, RoleId = 20 });
        _memberships[(_caller, _payments)] = [_secretsList];
        await SignInAsync(User(_rolesUpdate, _secretsList));

        await ShouldBeForbidden(guard => guard.EnsureCanChangeRolePermissionsAsync(20, [Id(_secretsList)]));

        _memberships[(_caller, billing)] = [_secretsList];

        await Guard().EnsureCanChangeRolePermissionsAsync(20, [Id(_secretsList)]);
    }

    [Fact]
    public async Task RoleUsedInAProject_KeepsAndLosesPermissionsTheCallerLacksThere()
    {
        SetRole(20, _secretsList, _jobsList);
        _members.Add(new ProjectMembership { ProjectId = _payments, UserId = _other, RoleId = 20 });
        await SignInAsync(User(_rolesUpdate));

        await Guard().EnsureCanChangeRolePermissionsAsync(20, [Id(_secretsList), Id(_jobsList)]);
        await Guard().EnsureCanChangeRolePermissionsAsync(20, [Id(_jobsList)]);
    }

    [Fact]
    public async Task RoleUsedInTheDefaultProject_CountsTheCallersRoles()
    {
        _members.Add(new ProjectMembership { ProjectId = ProjectDefaults.DefaultProjectId, UserId = _other, RoleId = 20 });
        await SignInAsync(User(_rolesUpdate, _secretsList));

        await Guard().EnsureCanChangeRolePermissionsAsync(20, [Id(_secretsList)]);
    }

    [Fact]
    public async Task SuperAdmin_ChangesRolesOfEveryProject()
    {
        _members.Add(new ProjectMembership { ProjectId = _payments, UserId = _other, RoleId = 20 });
        await SignInAsync(User(PermissionCatalog.App.SuperAdmin));

        await Guard().EnsureCanChangeRolePermissionsAsync(20, [Id(_secretsList)]);
        await Guard().EnsureCanGrantRolesAsync([20], []);
    }

    [Fact]
    public async Task CallerWithoutPermissionsInAProject_GivesNoRoleThere_NotEvenAnEmptyOne()
    {
        await SignInAsync(User(PermissionCatalog.ProjectManagement.Update));

        await ShouldBeForbidden(guard => guard.EnsureCanGrantRolesAsync([20], []));
        await ShouldBeForbidden(guard => guard.EnsureCanGrantRolesAsync([20], null));
        await ShouldBeForbidden(guard => guard.EnsureCanGrantRolesAsync([20], [PermissionCatalog.ProjectManagement.Update]));

        await Guard().EnsureCanGrantRolesAsync([20], [PermissionCatalog.ProjectMemberManagement.Update]);
    }

    [Fact]
    public async Task MemberOfAProject_IsChangedByThoseWhoHoldTheirPermissionsThere()
    {
        SetRole(20, _secretsList);
        AddMember(_payments, _other, 20);
        await SignInAsync(User(_usersUpdate, _secretsList));

        await ShouldBeForbidden(guard => guard.EnsureCanManageUserAsync(_other));

        _memberships[(_caller, _payments)] = [_secretsList];

        await Guard().EnsureCanManageUserAsync(_other);
    }

    [Fact]
    public async Task MemberOfTheDefaultProject_IsComparedWithTheCallersRoles()
    {
        SetRole(20, _secretsList);
        AddMember(ProjectDefaults.DefaultProjectId, _other, 20);

        await SignInAsync(User(_usersUpdate));
        await ShouldBeForbidden(guard => guard.EnsureCanManageUserAsync(_other));

        await SignInAsync(User(_usersUpdate, _secretsList));
        await Guard().EnsureCanManageUserAsync(_other);
    }

    [Fact]
    public async Task MembershipsThatGrantNothing_DoNotMatter()
    {
        SetRole(20, _secretsList);
        AddMember(_payments, _other, 20, r => r.IsDeleted = true);
        AddMember(_payments, _other, 21);
        await SignInAsync(User(_usersUpdate));

        await Guard().EnsureCanManageUserAsync(_other);
    }

    #region Helpers

    private void AddMember(int projectId, int userId, int roleId, Action<Role> configure = null)
    {
        var role = new Role { Id = roleId, Scope = RoleScope.Project };

        configure?.Invoke(role);
        _members.Add(new ProjectMembership { ProjectId = projectId, UserId = userId, RoleId = roleId, Role = role });
    }

    private static int Id(string permission) => _permissions.Single(p => p.FormatPermissionAndGroup() == permission).Id;

    private static ClaimsPrincipal User(params string[] permissions)
        => new(new ClaimsIdentity([new(ClaimTypes.Name, "mallory"), new(FulowClaimTypes.UserId, _caller.ToString()), .. permissions.Select(p => new Claim(ClaimTypes.Role, p))], "Bearer"));

    private static ClaimsPrincipal ApiKey(int projectId, params string[] permissions)
        => new(new ClaimsIdentity([new(ClaimTypes.Name, "apikey:ci"),
                                   new(ApiKeyAuthenticationDefaults.ApiKeyIdClaimName, "7"),
                                   new(ApiKeyAuthenticationDefaults.ApiKeyProjectIdClaimName, projectId.ToString()),
                                   .. permissions.Select(p => new Claim(ClaimTypes.Role, p))], ApiKeyAuthenticationDefaults.AuthenticationScheme));

    private void GiveRole(int userId, int roleId, params string[] permissions)
    {
        _userRoles.Add(new UserRoleRelation { UserId = userId, RoleId = roleId });
        SetRole(roleId, permissions);
    }

    private void SetRole(int roleId, params string[] permissions)
        => _rolePermissions.AddRange(permissions.Select(p => new RolePermissionRelation { RoleId = roleId, PermissionId = Id(p) }));

    private IProjectDirectory Directory()
    {
        var directory = new Mock<IProjectDirectory>();

        foreach (var project in new[] { new ProjectInfo(ProjectDefaults.DefaultProjectId, ProjectDefaults.DefaultProjectSlug, false), new ProjectInfo(_payments, "payments", false) })
        {
            directory.Setup(d => d.FindBySlugAsync(project.Slug, It.IsAny<CancellationToken>())).ReturnsAsync(project);
            directory.Setup(d => d.FindByIdAsync(project.Id, It.IsAny<CancellationToken>())).ReturnsAsync(project);
        }

        directory.Setup(d => d.GetMembershipPermissionsAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync((int userId, int projectId, CancellationToken _) => _memberships.GetValueOrDefault((userId, projectId)));

        return directory.Object;
    }

    private async Task SignInAsync(ClaimsPrincipal principal, string project = null)
    {
        var http = _accessor.HttpContext;

        if (project is not null)
            http.Request.Headers[ProjectResolution.HeaderName] = project;

        var options = Mock.Of<IOptionsMonitor<ProjectsOptions>>(o => o.CurrentValue == new ProjectsOptions { Enabled = true });

        http.User = await new ProjectClaimsTransformation(_accessor, new ProjectRequestResolver(Directory(), options)).TransformAsync(principal);
    }

    private PrivilegeGuard Guard()
    {
        var resolution = (ProjectResolution)_accessor.HttpContext.Items[ProjectResolution.ItemKey];

        return new(_accessor, Rows(_permissions), Rows(_rolePermissions), Rows(_userRoles), Rows<FulowApiKeyPermissionRelation>([]), Rows(_members),
                   new ProjectCaller(_accessor, FakeProjectContext.Resolved(resolution.ProjectId), Directory()));
    }

    private async Task ShouldBeForbidden(Func<PrivilegeGuard, Task> check)
    {
        await FluentActions.Awaiting(() => check(Guard())).Should().ThrowAsync<MilvaUserFriendlyException>();

        _accessor.HttpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        _accessor.HttpContext.Response.StatusCode = StatusCodes.Status200OK;
    }

    private static IFulowRepositoryBase<T> Rows<T>(List<T> rows) where T : EntityBase
    {
        var repository = new Mock<IFulowRepositoryBase<T>>();

        repository.Setup(r => r.GetAllAsync(It.IsAny<Expression<Func<T, bool>>>(), It.IsAny<Expression<Func<T, T>>>(), It.IsAny<Expression<Func<T, bool>>>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync((Expression<Func<T, bool>> condition, Expression<Func<T, T>> projection, Expression<Func<T, bool>> _, bool _, bool _, CancellationToken _) =>
                      rows.Where(condition?.Compile() ?? (_ => true)).Select(projection?.Compile() ?? (e => e)).ToList());

        return repository.Object;
    }

    #endregion
}
