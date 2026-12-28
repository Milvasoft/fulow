using FluentAssertions;
using System.Text.RegularExpressions;

namespace Fulow.UnitTests.InfrastructureTests;

[Trait("Infrastructure Unit Tests", "Compose file unit tests.")]
public class ComposeFileTests
{
    private static string Read(string name) => ReadFromRoot("deploy", "compose", name);

    private static string ReadFromRoot(params string[] path)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Fulow.slnx")))
            directory = directory.Parent;

        directory.Should().NotBeNull("the tests run inside the repository");

        return File.ReadAllText(Path.Combine([directory.FullName, .. path])).ReplaceLineEndings("\n");
    }

    /// <summary>The lines of a service, up to the next one.</summary>
    private static string Service(string text, string name)
    {
        var service = Regex.Match(text, $@"^  {name}:\n(?:(?:    .*)?\n)+", RegexOptions.Multiline);

        service.Success.Should().BeTrue($"the file has a service '{name}'");

        return service.Value;
    }

    [Theory]
    [InlineData("api", "deploy", "compose", "standalone.yml")]
    [InlineData("api", "deploy", "compose", "all-in-one.yml")]
    [InlineData("fulow-api", "docker-compose.yml")]
    public void Api_ShouldRunWithAReadOnlyFileSystem_AndAWritableTemp(string service, params string[] path)
    {
        var text = ReadFromRoot(path);

        Service(text, service).Should().Contain("\n    read_only: true\n").And.Contain("\n      - api_tmp:/tmp\n");
        text.Should().MatchRegex(@"\nvolumes:\n(?:  .*\n)*  api_tmp:");
    }

    [Fact]
    public void DevelopmentStack_ShouldKeepTheFilesOfTheLocalStoreInAVolume()
    {
        var text = ReadFromRoot("docker-compose.yml");

        Service(text, "fulow-api").Should().Contain("\n      - api_data:/app/data\n");
        text.Should().MatchRegex(@"\nvolumes:\n(?:  .*\n)*  api_data:");
    }

    [Fact]
    public void ApiImage_ShouldLetTheApiWriteToItsDataFolderOnly()
    {
        var text = ReadFromRoot("src", "Fulow.Api", "Dockerfile");

        var owned = Regex.Matches(text, @"chown\s+(?:-\w+\s+)*fulow:fulow\s+(\S+)");

        owned.Select(m => m.Groups[1].Value).Should().Equal("/app/data");
        text.Should().NotContain("--chown=fulow");
    }

    [Theory]
    [InlineData("standalone.yml")]
    [InlineData("all-in-one.yml")]
    public void ComposeFile_ShouldCarryNoSecretValues(string name)
    {
        // A password, secret or key may only come from the generator ("$$(...)") or from a generated file.
        var assignments = Regex.Matches(Read(name), """(?:PASS|Password|PASSWORD|Secret|SymmetricPublicKey|EncryptionKey)(?:_FILE)?['"]?\s*[:=]\s*(.+)""");

        assignments.Should().NotBeEmpty();

        foreach (Match assignment in assignments)
            Regex.IsMatch(assignment.Groups[1].Value, """\$\$\(|^/run/fulow/""").Should().BeTrue($"'{assignment.Value}' must not be a literal");
    }

    [Theory]
    [InlineData("standalone.yml")]
    [InlineData("all-in-one.yml")]
    public void ComposeFile_ShouldPublishTheApiOnly_OnLoopback(string name)
    {
        var text = Read(name);

        Regex.Matches(text, @"^\s+ports:", RegexOptions.Multiline).Should().ContainSingle();
        text.Should().Contain("\"${FULOW_BIND:-127.0.0.1}:${FULOW_PORT:-5000}:5000\"");
    }

    [Fact]
    public void Standalone_ShouldNeedPostgresOnly()
    {
        var text = Read("standalone.yml");

        text.Should().Contain("FulowConfig__Coordination__Type: Postgres").And.Contain("FulowConfig__Transport__Type: Postgres");
        text.Should().NotContainAny("image: redis", "image: rabbitmq");
    }
}
