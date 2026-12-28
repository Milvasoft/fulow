using FluentAssertions;
using Fulow.Application.GitSync;
using System.Diagnostics;

namespace Fulow.UnitTests.ApplicationTests.GitSync;

/// <summary>
/// The sync folder holds regular files and folders only; nothing outside the working directory is read or changed.
/// </summary>
public sealed class GitOpsWorkspaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fulow-workspace-tests", Guid.NewGuid().ToString("N"));
    private readonly string _repository;
    private readonly string _outside;
    private readonly string _outsideFile;

    public GitOpsWorkspaceTests()
    {
        _repository = Path.Combine(_root, "repo");
        _outside = Path.Combine(_root, "outside");
        _outsideFile = Path.Combine(_outside, "settings.json");

        Directory.CreateDirectory(_repository);
        Directory.CreateDirectory(_outside);
        File.WriteAllText(_outsideFile, "original");
    }

    [Theory]
    [InlineData("", "jobs", "jobs/a.json")]
    [InlineData("", "workflows", "workflows/a.json")]
    [InlineData("", "triggers", "triggers/a.json")]
    [InlineData("ops", "ops", "fulow.json")]
    [InlineData("ops/fulow", "ops", "jobs/a.json")]
    [InlineData("ops/fulow", "ops/fulow", "jobs/a.json")]
    public void WriteFiles_ShouldRefuseALinkedFolder(string folder, string link, string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_repository, link))!);
        LinkDirectory(Path.Combine(_repository, link), _outside);

        FluentActions.Invoking(() => GitOpsWorkspace.WriteFiles(_repository, folder, [new GitOpsFile(file, "changed")])).Should().Throw<GitOperationException>().WithMessage("*link*");

        OutsideShouldBeUntouched();
    }

    [Theory]
    [InlineData("", "jobs")]
    [InlineData("ops", "ops")]
    [InlineData("ops", "ops/jobs")]
    public void ReadFiles_ShouldRefuseALinkedFolder(string folder, string link)
    {
        Directory.CreateDirectory(Path.Combine(_outside, "jobs"));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_repository, link))!);
        LinkDirectory(Path.Combine(_repository, link), _outside);

        FluentActions.Invoking(() => GitOpsWorkspace.ReadFiles(_repository, folder)).Should().Throw<GitOperationException>().WithMessage($"*{link}*");
    }

    [Fact]
    public void LinkedFiles_ShouldBeRefused_WhenReadingAndWriting()
    {
        Directory.CreateDirectory(Path.Combine(_repository, "jobs"));

        if (!TryLinkFile(Path.Combine(_repository, "jobs", "a.json"), _outsideFile))
            return;

        FluentActions.Invoking(() => GitOpsWorkspace.ReadFiles(_repository, "")).Should().Throw<GitOperationException>();
        FluentActions.Invoking(() => GitOpsWorkspace.WriteFiles(_repository, "", [new GitOpsFile("jobs/a.json", "changed")])).Should().Throw<GitOperationException>();

        OutsideShouldBeUntouched();
    }

    [Fact]
    public void LinkedManifest_ShouldBeRefused_AlsoWhenItsTargetIsMissing()
    {
        var target = Path.Combine(_outside, "new.json");

        if (!TryLinkFile(Path.Combine(_repository, GitOpsFormat.ManifestFile), target))
            return;

        FluentActions.Invoking(() => GitOpsWorkspace.WriteFiles(_repository, "", [new GitOpsFile(GitOpsFormat.ManifestFile, "changed")])).Should().Throw<GitOperationException>();

        File.Exists(target).Should().BeFalse();
    }

    [Theory]
    [InlineData("../outside/settings.json")]
    [InlineData("../ops-other/a.json")]
    public void WriteFiles_ShouldRefuseAPathOutsideTheSyncFolder(string path)
    {
        FluentActions.Invoking(() => GitOpsWorkspace.WriteFiles(_repository, "ops", [new GitOpsFile(path, "changed")])).Should().Throw<InvalidOperationException>();

        Directory.Exists(Path.Combine(_repository, "ops-other")).Should().BeFalse();
        OutsideShouldBeUntouched();
    }

    [Fact]
    public void LinksOutsideTheSyncFolder_ShouldNotMatter()
    {
        LinkDirectory(Path.Combine(_repository, "docs"), _outside);

        GitOpsWorkspace.WriteFiles(_repository, "ops", [new GitOpsFile("jobs/a.json", "{}")]);

        GitOpsWorkspace.ReadFiles(_repository, "ops").Should().ContainSingle().Which.Should().Be(new GitOpsFile("jobs/a.json", "{}"));
        OutsideShouldBeUntouched();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Links a directory. On Windows a junction, which needs no special right and is followed like a symbolic link.
    /// </summary>
    internal static void LinkDirectory(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        var start = new ProcessStartInfo("cmd.exe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };

        foreach (var argument in new[] { "/c", "mklink", "/J", Path.GetFullPath(link), Path.GetFullPath(target) })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;

        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, "the junction is needed for the test");
    }

    /// <summary>
    /// Links a file; false on Windows without the right to create symbolic links.
    /// </summary>
    private static bool TryLinkFile(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);

            return true;
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void OutsideShouldBeUntouched()
    {
        Directory.EnumerateFileSystemEntries(_outside).Should().Equal(_outsideFile);
        File.ReadAllText(_outsideFile).Should().Be("original");
    }
}
