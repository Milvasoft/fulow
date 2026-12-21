using FluentAssertions;
using Fulow.Application.Features.Account.Login;

namespace Fulow.UnitTests.ApplicationTests;

public class LoginFailureThrottleTests
{
    [Fact]
    public void Throttle_ShouldBlockAfterTheLimit_UntilTheWindowPasses()
    {
        var user = "throttle-" + Guid.NewGuid().ToString("N");
        var now = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

        for (var i = 0; i < LoginFailureThrottle.MaxFailures; i++)
        {
            LoginFailureThrottle.IsBlocked(user, now).Should().BeFalse();
            LoginFailureThrottle.Fail(user, now);
        }

        LoginFailureThrottle.IsBlocked(user, now.AddMinutes(1)).Should().BeTrue();
        LoginFailureThrottle.IsBlocked(user, now + LoginFailureThrottle.Window).Should().BeFalse();

        LoginFailureThrottle.Succeed(user);
        LoginFailureThrottle.IsBlocked(user, now.AddMinutes(1)).Should().BeFalse();
    }
}
