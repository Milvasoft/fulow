using FluentAssertions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using ScriptWorker.Jobs;
using ScriptWorker.Options;
using ScriptWorker.Services;

namespace Fulow.UnitTests.ScriptWorkerTests;

[Trait("Worker Unit Tests", "ScriptWorker Python packages: uv, requirements text and PEP 723 blocks.")]
public class PythonPackagesTests
{
    private static ScriptPlan Build(ScriptJobData data, ScriptWorkerOptions options = null, bool isContainer = true)
        => ScriptPlanBuilder.Build(data, options ?? new ScriptWorkerOptions(), "/work", posix: true, isContainer: isContainer);

    private const string _pep723Code = """
        # /// script
        # requires-python = ">=3.11"
        # dependencies = [
        #   "requests<3",   # HTTP
        #   'pandas[excel]>=2.2',
        #   "rich",
        # ]
        # [tool.uv]
        # dependencies = ["ignored"]
        # ///
        import requests
        print("hi")
        """;

    [Fact]
    public void ParseInlineMetadata_ShouldReadTheDependenciesOfTheScriptBlock()
    {
        PythonRequirements.ParseInlineMetadata(_pep723Code).Should().Equal("requests<3", "pandas[excel]>=2.2", "rich");
    }

    [Theory]
    [InlineData("print(1)")]
    [InlineData("# /// script\n# requires-python = \">=3.12\"\n# ///\nprint(1)")]
    [InlineData(null)]
    public void ParseInlineMetadata_ShouldReturnNothingWithoutDependencies(string code)
    {
        PythonRequirements.ParseInlineMetadata(code).Should().BeEmpty();
    }

    [Theory]
    [InlineData("# /// script\n# dependencies = [\"a\"]\nprint(1)", "*closing*")]
    [InlineData("# /// script\n# dependencies = [\"a\"]\n# ///\n# /// script\n# dependencies = [\"b\"]\n# ///\n", "*more than one*")]
    [InlineData("# /// script\n# dependencies = \"a\"\n# ///\n", "*array*")]
    [InlineData("# /// script\n# dependencies = [\"--index-url=http://evil\"]\n# ///\n", "*option*")]
    public void ParseInlineMetadata_ShouldRefuseBrokenOrUnsafeBlocks(string code, string message)
    {
        var act = () => PythonRequirements.ParseInlineMetadata(code);

        act.Should().Throw<PermanentJobException>().WithMessage(message);
    }

    [Fact]
    public void ParseRequirementsText_ShouldDropCommentsAndJoinContinuedLines()
    {
        var text = "# data tools\r\npandas==2.2.3  # pinned\n\nnumpy>=2 \\\n    --hash=sha256:abc\nrequests#egg\n";

        PythonRequirements.ParseRequirementsText(text).Should().Equal("pandas==2.2.3", "numpy>=2      --hash=sha256:abc", "requests#egg");
    }

    [Theory]
    [InlineData("--index-url https://evil.example.com/simple")]
    [InlineData("-e git+https://example.com/repo.git")]
    [InlineData("-r other.txt")]
    [InlineData("pandas --extra-index-url=https://evil.example.com")]
    public void ParseRequirementsText_ShouldRefuseOptions(string line)
    {
        var act = () => PythonRequirements.ParseRequirementsText(line);

        act.Should().Throw<PermanentJobException>().WithMessage("*option*");
    }

    [Fact]
    public void Build_Python_ShouldMergeListRequirementsAndInlineBlockIntoOneFile()
    {
        var plan = Build(new ScriptJobData
        {
            Language = ScriptLanguage.Python,
            Code = _pep723Code,
            Dependencies = ["rich"],
            Requirements = "polars==1.20\nrich\n",
        });

        plan.Files[ScriptPlanBuilder.RequirementsFile].Should().Be("rich\npolars==1.20\nrequests<3\npandas[excel]>=2.2\n");
        plan.HasDependencies.Should().BeTrue();
    }

    [Fact]
    public void Build_Python_ShouldInstallTheInlineBlockEvenWithoutOtherDependencies()
    {
        var plan = Build(new ScriptJobData { Language = ScriptLanguage.Python, Code = _pep723Code });

        plan.Steps.Should().Contain(s => s.Tool == "uv");
        plan.Environment["PYTHONPATH"].Should().Be("/work/.fulow/deps");
    }

    [Fact]
    public void Build_Python_ShouldRefuseInlineDependenciesWhenTheWorkerDoesNotAllowThem()
    {
        var act = () => Build(new ScriptJobData { Language = ScriptLanguage.Python, Code = _pep723Code }, new ScriptWorkerOptions { AllowDependencies = false });

        act.Should().Throw<PermanentJobException>().WithMessage("*AllowDependencies*");
    }

    [Fact]
    public void Build_Requirements_ShouldBeRefusedForOtherLanguages()
    {
        var act = () => Build(new ScriptJobData { Language = ScriptLanguage.Node, Code = "x", Requirements = "pandas" });

        act.Should().Throw<PermanentJobException>().WithMessage("*Python*");
    }

    [Fact]
    public void Build_Uv_ShouldUseTheCacheAndTheWorkersIndexes()
    {
        var options = new ScriptWorkerOptions
        {
            Python = new PythonOptions { IndexUrl = "https://nexus.example.com/pypi/simple", ExtraIndexUrls = ["https://extra.example.com/simple"] },
        };

        var plan = Build(new ScriptJobData { Language = ScriptLanguage.Python, Code = "x", Dependencies = ["pandas"] }, options);
        var install = plan.Steps.Single(s => s.Tool == "uv");

        install.Arguments.Should().Equal("pip", "install", "--target", "/work/.fulow/deps",
                                         "--index-url", "https://nexus.example.com/pypi/simple",
                                         "--extra-index-url", "https://extra.example.com/simple",
                                         "--requirement", "/work/.fulow/requirements.txt");
        plan.Environment["UV_CACHE_DIR"].Should().Be(ScriptPlanBuilder.UvCacheDir);
        plan.Environment["UV_LINK_MODE"].Should().Be("copy");
        plan.Environment["UV_PYTHON_DOWNLOADS"].Should().Be("never");
    }

    [Fact]
    public void Build_Uv_InAContainer_ShouldInstallUvWhenTheImageHasNone()
    {
        var plan = Build(new ScriptJobData { Language = ScriptLanguage.Python, Code = "x", Dependencies = ["pandas"] });

        var ensure = plan.Steps[0].ShellLine;
        ensure.Should().Contain("command -v uv").And.Contain("pip install").And.Contain(ScriptPlanBuilder.FailedStepMarker + ScriptPlanBuilder.InstallUvLabel);
        ensure.Should().Contain("UV_CACHE_DIR=\"$HOME/.cache/uv\"", "a cache the image's user cannot write falls back to the run's own");
    }

    [Fact]
    public void Build_Uv_OnTheWorkersMachine_ShouldRunUvDirectlyWithItsOwnCache()
    {
        var plan = Build(new ScriptJobData { Language = ScriptLanguage.Python, Code = "x", Dependencies = ["pandas"] }, isContainer: false);

        plan.Steps.Should().HaveCount(2);
        plan.Steps[0].Tool.Should().Be("uv");
        plan.Environment.Should().NotContainKey("UV_CACHE_DIR");
    }

    [Fact]
    public void Build_Pip_ShouldInstallTheRequirementsFileWithPip()
    {
        var options = new ScriptWorkerOptions { Python = new PythonOptions { Installer = PythonInstaller.Pip } };

        var plan = Build(new ScriptJobData { Language = ScriptLanguage.Python, Code = "x", Requirements = "pandas" }, options);

        plan.UsesUv.Should().BeFalse();
        plan.Steps.Should().HaveCount(2);
        plan.Steps[0].Tool.Should().Be("python");
        plan.Steps[0].Arguments.Should().ContainInOrder("-m", "pip", "install").And.EndWith(["--requirement", "/work/.fulow/requirements.txt"]);
        plan.Environment.Should().NotContainKey("UV_CACHE_DIR");
    }

    [Fact]
    public void RenderShellScript_ShouldLogLabelledStepsAndNameThemWhenTheyFail()
    {
        var plan = Build(new ScriptJobData { Language = ScriptLanguage.Python, Code = "x", Dependencies = ["pandas"] });

        var script = ScriptPlanBuilder.RenderShellScript(plan);

        script.Should().Contain("echo 'Installing Python packages'\n'uv' 'pip' 'install' '--target' '/work/.fulow/deps' '--requirement' '/work/.fulow/requirements.txt' 2>&1 || { code=$?; echo '::fulow-failed-step::Installing Python packages'; exit $code; }\n");
        script.Should().EndWith("'python' 'main.py'\n");
    }

    [Fact]
    public void ResolveDocker_WithUv_ShouldMountTheCacheVolume()
    {
        var data = new ScriptJobData { Language = ScriptLanguage.Python, Code = "x", Dependencies = ["pandas"] };
        var options = new ScriptWorkerOptions();

        var settings = ScriptRunSettings.ResolveDocker(data, options, Build(data, options));

        settings.CacheVolumes.Should().Equal(new Dictionary<string, string> { ["fulow-uv-cache"] = "/fulow-cache/uv" });
        settings.OfflineInstall.Should().BeFalse();
    }

    [Fact]
    public void ResolveDocker_WithUvAndNoNetwork_ShouldInstallFromTheCacheOffline()
    {
        var data = new ScriptJobData { Language = ScriptLanguage.Python, Code = "x", Dependencies = ["pandas"], NetworkEnabled = false };
        var options = new ScriptWorkerOptions();

        var settings = ScriptRunSettings.ResolveDocker(data, options, Build(data, options));

        settings.NetworkMode.Should().Be("none");
        settings.OfflineInstall.Should().BeTrue();
    }

    [Fact]
    public void ResolveDocker_WithoutCacheVolume_ShouldStillNeedTheNetworkToInstall()
    {
        var data = new ScriptJobData { Language = ScriptLanguage.Python, Code = "x", Dependencies = ["pandas"], NetworkEnabled = false };
        var options = new ScriptWorkerOptions { Docker = new DockerRunnerOptions { UvCacheVolume = "" } };

        var act = () => ScriptRunSettings.ResolveDocker(data, options, Build(data, options));

        act.Should().Throw<PermanentJobException>().WithMessage("*network*");
    }

    [Fact]
    public void Validate_ShouldRefuseABadCacheVolumeOrIndex()
    {
        var options = new ScriptWorkerOptions
        {
            Docker = new DockerRunnerOptions { UvCacheVolume = "../etc" },
            Python = new PythonOptions { IndexUrl = "ftp://mirror" },
        };

        ScriptRunSettings.Validate(options).Should().Contain(e => e.Contains("UvCacheVolume")).And.Contain(e => e.Contains("IndexUrl"));
        ScriptRunSettings.Validate(new ScriptWorkerOptions()).Should().BeEmpty();
    }
}
