using FluentAssertions;
using Fulow.Application.Features.Settings.UpdateSettings;
using Fulow.Application.Interfaces;
using Fulow.Domain.JsonModels;
using Moq;

namespace Fulow.UnitTests.SettingsTests;

[Trait("Settings Unit Tests", "The choice of login page.")]
public class LoginPageSettingTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("clock", true)]
    [InlineData("classic", true)]
    [InlineData("neon", false)]
    [InlineData("", false)]
    public void Validator_ShouldAcceptOnlyKnownLoginPages(string page, bool valid)
        => new UpdateSettingsCommandValidator().Validate(new UpdateSettingsCommand { Branding = new BrandingSettings { LoginPage = page } }).IsValid.Should().Be(valid);

    [Theory]
    [InlineData(null, "classic")]
    [InlineData("clock", "clock")]
    public async Task Update_ShouldKeepTheLoginPageWhenItIsLeftOut(string requested, string expected)
    {
        AppSettingsDocument saved = null;
        var provider = new Mock<ISettingsProvider>();
        provider.Setup(p => p.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new AppSettingsDocument { Branding = new BrandingSettings { Title = "Ops", LoginPage = LoginPages.Classic } });
        provider.Setup(p => p.UpdateAsync(It.IsAny<AppSettingsDocument>(), It.IsAny<CancellationToken>())).Callback<AppSettingsDocument, CancellationToken>((d, _) => saved = d);

        await new UpdateSettingsCommandHandler(provider.Object).Handle(new UpdateSettingsCommand { Branding = new BrandingSettings { LoginPage = requested } }, default);

        saved.Branding.LoginPage.Should().Be(expected);
        saved.Branding.Title.Should().Be("Ops");
    }
}
