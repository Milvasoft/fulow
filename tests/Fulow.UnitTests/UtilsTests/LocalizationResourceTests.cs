using FluentAssertions;
using Fulow.Api.AppStartup;
using Fulow.Application.Utils.Constants;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Fulow.UnitTests.UtilsTests;

/// <summary>
/// Every supported language has a resx with exactly the keys of en-US and the same format placeholders.
/// </summary>
[Trait("Utils Unit Tests", "Localization resources are complete for every supported language.")]
public partial class LocalizationResourceTests
{
    private static string ApiFolder()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Fulow.slnx")))
            directory = directory.Parent;

        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("Repository root (Fulow.slnx) not found."),
                            "src", "Fulow.Api");
    }

    private static string ResourcesFolder() => Path.Combine(ApiFolder(), "LocalizationResources", "Resources");

    private static Dictionary<string, string> Read(string culture)
        => XDocument.Load(Path.Combine(ResourcesFolder(), $"SharedResource.{culture}.resx"))
                    .Descendants("data")
                    .ToDictionary(e => e.Attribute("name").Value, e => e.Element("value").Value);

    public static TheoryData<string> OtherCultures() => [.. SupportedLanguages.Codes.Where(c => c != "en-US")];

    [Fact]
    public void EverySupportedLanguage_ShouldHaveAResxFile()
    {
        var files = Directory.GetFiles(ResourcesFolder(), "SharedResource.*.resx").Select(f => Path.GetFileName(f).Split('.')[1]);

        files.Should().BeEquivalentTo(SupportedLanguages.Codes);
    }

    [Theory]
    [MemberData(nameof(OtherCultures))]
    public void Resx_ShouldHaveExactlyTheKeysOfEnglish(string culture)
    {
        var english = Read("en-US");
        var other = Read(culture);

        english.Keys.Except(other.Keys).Should().BeEmpty($"{culture} must translate every key");
        other.Keys.Except(english.Keys).Should().BeEmpty($"{culture} must not have keys English lacks");
    }

    [Theory]
    [MemberData(nameof(OtherCultures))]
    public void Resx_ShouldKeepThePlaceholdersOfEnglish(string culture)
    {
        var english = Read("en-US");
        var other = Read(culture);

        var mismatches = english.Where(e => other.TryGetValue(e.Key, out var value) && Placeholders(e.Value) != Placeholders(value))
                                .Select(e => e.Key)
                                .ToList();

        mismatches.Should().BeEmpty();
        other.Where(o => string.IsNullOrWhiteSpace(o.Value)).Should().BeEmpty();
    }

    [Fact]
    public void Default_ShouldBeEnglishAndSupported()
    {
        SupportedLanguages.DefaultCode.Should().Be("en-US");
        SupportedLanguages.ResolveDefault(null).Should().Be("en-US");
        SupportedLanguages.ResolveDefault("tr-tr").Should().Be("tr-TR");
        SupportedLanguages.ResolveDefault("de-DE").Should().Be("en-US");
    }

    [Fact]
    public void Seed_ShouldKeepTheLibraryOrderAndMarkTheSupportedLanguages()
    {
        var seed = SupportedLanguages.Seed().ToList();

        seed.Select(l => l.Code).Should().Contain(SupportedLanguages.Codes).And.NotContain(SupportedLanguages.LegacyChineseCode);
        seed.Where(l => l.Supported).Select(l => l.Code).Should().BeEquivalentTo(SupportedLanguages.Codes);
        seed.Single(l => l.IsDefault).Code.Should().Be("en-US");
        seed.Take(2).Select(l => l.Code).Should().Equal("tr-TR", "en-US");
    }

    [Fact]
    public void ImportMessages_ShouldBeTheEnglishTextsOfTheirKeys()
    {
        var english = Read("en-US");

        foreach (var (key, text) in Fulow.Application.Importing.ImportMessages.English)
            english.Should().ContainKey(key).WhoseValue.Should().Be(text, $"{key} is translated from the resx, and its English text is used outside the API");
    }

    [Fact]
    public void EveryUserActivity_ShouldHaveItsActivityLogLabel()
    {
        var english = Read("en-US");

        var missing = Enum.GetNames<Fulow.Domain.Enums.UserActivity>()
                          .Select(ResxKeyCheck.UserActivityResxKey)
                          .Where(key => !english.ContainsKey(key))
                          .ToList();

        missing.Should().BeEmpty("the activity log shows the raw activity name when its label key is missing");
    }

    [Fact]
    public async Task FindMissingKeys_ShouldCheckEveryKeySourceInEveryCulture()
    {
        // An empty resx per culture: every key the application uses is reported once for each of them.
        var apiFolder = Directory.CreateTempSubdirectory("fulow-resx-").FullName;

        try
        {
            var resourcesFolder = Directory.CreateDirectory(Path.Combine(apiFolder, "LocalizationResources", "Resources")).FullName;

            await File.WriteAllTextAsync(Path.Combine(resourcesFolder, "SharedResource.en-US.resx"), "<root />");
            await File.WriteAllTextAsync(Path.Combine(resourcesFolder, "SharedResource.tr-TR.resx"), "<root />");

            var missing = await ResxKeyCheck.FindMissingKeysAsync(apiFolder, apiFolder);

            foreach (var culture in (string[])["en-US", "tr-TR"])
                missing.Where(m => m.Culture == culture).Select(m => m.Key)
                       .Should().Contain([MessageKey.CannotBeEmpty, "Global.User", "PG.UserManagement", nameof(Fulow.Domain.Enums.AuditOutcome), $"{nameof(Fulow.Domain.Enums.AuditOutcome)}.{Enum.GetNames<Fulow.Domain.Enums.AuditOutcome>()[0]}"])
                       .And.NotContain(nameof(Fulow.Domain.Enums.UserActivity));
        }
        finally
        {
            Directory.Delete(apiFolder, recursive: true);
        }
    }

    private static string Placeholders(string text) => string.Join(",", PlaceholderRegex().Matches(text).Select(m => m.Value).Order());

    [GeneratedRegex(@"\{\w+(:[^}]*)?\}")]
    private static partial Regex PlaceholderRegex();
}
