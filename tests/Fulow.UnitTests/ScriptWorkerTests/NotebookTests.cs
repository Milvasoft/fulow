using FluentAssertions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using ScriptWorker.Jobs;
using ScriptWorker.Options;
using ScriptWorker.Runners;
using ScriptWorker.Services;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fulow.UnitTests.ScriptWorkerTests;

[Trait("Worker Unit Tests", "ScriptWorker notebooks: papermill parameters, plans and executed notebook summaries.")]
public class NotebookTests
{
    private const string _notebook = """
        {
          "nbformat": 4,
          "nbformat_minor": 5,
          "metadata": { "kernelspec": { "name": "python3", "language": "python" } },
          "cells": [
            { "id": "a1", "cell_type": "markdown", "metadata": {}, "source": "# Sales report" },
            { "id": "a2", "cell_type": "code", "metadata": { "tags": ["parameters"] }, "execution_count": null, "outputs": [], "source": ["run_date = '2026-01-01'\n", "limit = 10"] },
            { "id": "a3", "cell_type": "code", "metadata": {}, "execution_count": null, "outputs": [], "source": "print(run_date, limit)" }
          ]
        }
        """;

    private static Dictionary<string, JsonElement> Parameters(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);

    [Fact]
    public void InjectParameters_ShouldPutATaggedCellRightAfterTheParametersCell()
    {
        var notebook = NotebookDocument.Parse(_notebook);

        var found = NotebookDocument.InjectParameters(notebook, Parameters("""{ "run_date": "2026-12-21", "limit": 100, "dry_run": true }"""));

        found.Should().BeTrue();
        var cells = notebook["cells"]!.AsArray();
        cells.Should().HaveCount(4);
        var injected = cells[2]!;
        injected["metadata"]!["tags"]!.AsArray().Select(t => t!.GetValue<string>()).Should().Equal("injected-parameters");
        injected["source"]!.GetValue<string>().Should().Be("# Parameters\nrun_date = \"2026-12-21\"\nlimit = 100\ndry_run = True\n");
        injected["id"]!.GetValue<string>().Should().StartWith("injected-parameters-", "nbformat 4.5 needs cell ids");
        cells[3]!["id"]!.GetValue<string>().Should().Be("a3");
    }

    [Fact]
    public void InjectParameters_WithoutAParametersCell_ShouldPutThemFirst()
    {
        var notebook = NotebookDocument.Parse("""{ "nbformat": 4, "nbformat_minor": 4, "metadata": {}, "cells": [ { "cell_type": "code", "metadata": {}, "outputs": [], "source": "x = 1" } ] }""");

        var found = NotebookDocument.InjectParameters(notebook, Parameters("""{ "x": 2 }"""));

        found.Should().BeFalse();
        var cells = notebook["cells"]!.AsArray();
        cells[0]!["source"]!.GetValue<string>().Should().Be("# Parameters\nx = 2\n");
        cells[0]!.AsObject().ContainsKey("id").Should().BeFalse("nbformat 4.4 has no cell ids");
    }

    [Fact]
    public void InjectParameters_ShouldReplaceACellInjectedByAnEarlierRun()
    {
        var notebook = NotebookDocument.Parse(_notebook);
        NotebookDocument.InjectParameters(notebook, Parameters("""{ "limit": 1 }"""));

        NotebookDocument.InjectParameters(notebook, Parameters("""{ "limit": 2 }"""));

        var cells = notebook["cells"]!.AsArray();
        cells.Should().HaveCount(4);
        cells[2]!["source"]!.GetValue<string>().Should().Be("# Parameters\nlimit = 2\n");
    }

    [Theory]
    [InlineData("1x")]
    [InlineData("class")]
    [InlineData("a-b")]
    public void InjectParameters_ShouldRefuseNamesThatAreNotPythonVariables(string name)
    {
        var notebook = NotebookDocument.Parse(_notebook);

        var act = () => NotebookDocument.InjectParameters(notebook, new Dictionary<string, JsonElement> { [name] = JsonSerializer.SerializeToElement(1) });

        act.Should().Throw<PermanentJobException>().WithMessage("*Python variable*");
    }

    [Theory]
    [InlineData("\"it's \\\"quoted\\\"\\n\\\\ \"", "\"it's \\\"quoted\\\"\\n\\\\ \"")]
    [InlineData("\"\\u0001 ğ 😀\"", "\"\\u0001 ğ 😀\"")]
    [InlineData("12.5e3", "12.5e3")]
    [InlineData("false", "False")]
    [InlineData("null", "None")]
    [InlineData("[1, \"a\", [true]]", "[1, \"a\", [True]]")]
    [InlineData("{\"k\": {\"n\": null}}", "{\"k\": {\"n\": None}}")]
    public void ToPythonLiteral_ShouldWriteValidPython(string json, string expected)
    {
        NotebookDocument.ToPythonLiteral(JsonDocument.Parse(json).RootElement).Should().Be(expected);
    }

    [Theory]
    [InlineData("not json", "*valid JSON*")]
    [InlineData("""{ "nbformat": 3, "cells": [] }""", "*nbformat 4*")]
    [InlineData("""{ "nbformat": 4 }""", "*cells*")]
    [InlineData("""{ "nbformat": 4, "metadata": { "kernelspec": { "language": "R" } }, "cells": [] }""", "*only Python*")]
    public void Parse_ShouldRefuseWhatIsNotAPythonNotebook(string json, string message)
    {
        var act = () => NotebookDocument.Parse(json);

        act.Should().Throw<PermanentJobException>().WithMessage(message);
    }

    [Fact]
    public void Summarize_ShouldCountCellsAndReadTheLastOutput()
    {
        var executed = """
            {
              "nbformat": 4, "nbformat_minor": 5, "metadata": {},
              "cells": [
                { "cell_type": "code", "metadata": { "tags": ["parameters"], "papermill": { "status": "completed" } }, "execution_count": 1, "outputs": [], "source": "x = 1" },
                { "cell_type": "code", "metadata": { "tags": ["injected-parameters"], "papermill": { "status": "completed" } }, "execution_count": 2, "outputs": [], "source": "x = 2" },
                { "cell_type": "code", "metadata": { "papermill": { "status": "completed" } }, "execution_count": 3,
                  "outputs": [ { "output_type": "stream", "name": "stdout", "text": ["rows: 42\n", "::fulow-output::{\"rows\": 42}\n"] } ], "source": "..." },
                { "cell_type": "code", "metadata": { "papermill": { "status": "completed" } }, "execution_count": 4,
                  "outputs": [
                    { "output_type": "stream", "name": "stdout", "text": "done\n" },
                    { "output_type": "execute_result", "execution_count": 4, "data": { "text/plain": ["   total\n", "0     42"] }, "metadata": {} }
                  ], "source": "df" }
              ]
            }
            """;

        var summary = NotebookDocument.Summarize(executed);

        summary.CodeCells.Should().Be(4);
        summary.CellsRun.Should().Be(4);
        summary.FailedCellIndex.Should().BeNull();
        summary.Error.Should().BeNull();
        summary.LastOutput.Should().Be("done\n   total\n0     42");
        summary.StdoutLines.Should().Equal("rows: 42", "::fulow-output::{\"rows\": 42}", "done");
    }

    [Fact]
    public void Summarize_ShouldFindTheFailedCellByItsIndexInTheNotebookAsGiven()
    {
        // papermill adds an error note at the top and an anchor before the failed cell; the injected cell is not the author's.
        var executed = """
            {
              "nbformat": 4, "nbformat_minor": 5, "metadata": {},
              "cells": [
                { "cell_type": "markdown", "metadata": { "tags": ["papermill-error-cell-tag"] }, "source": "An Exception was encountered" },
                { "cell_type": "markdown", "metadata": {}, "source": "# Report" },
                { "cell_type": "code", "metadata": { "tags": ["parameters"], "papermill": { "status": "completed" } }, "execution_count": 1, "outputs": [], "source": "x = 1" },
                { "cell_type": "code", "metadata": { "tags": ["injected-parameters"], "papermill": { "status": "completed" } }, "execution_count": 2, "outputs": [], "source": "x = 0" },
                { "cell_type": "markdown", "metadata": { "tags": ["papermill-error-cell-tag"] }, "source": "Execution using papermill encountered an exception here" },
                { "cell_type": "code", "metadata": { "papermill": { "status": "failed" } }, "execution_count": 3,
                  "outputs": [
                    { "output_type": "stream", "name": "stdout", "text": "dividing\n" },
                    { "output_type": "error", "ename": "ZeroDivisionError", "evalue": "division by zero",
                      "traceback": ["\u001b[0;31m---------------------------------------------------------------------------\u001b[0m", "\u001b[0;31mZeroDivisionError\u001b[0m: division by zero"] }
                  ], "source": "1 / x" },
                { "cell_type": "code", "metadata": { "papermill": { "status": "pending" } }, "execution_count": null, "outputs": [], "source": "print('never')" }
              ]
            }
            """;

        var summary = NotebookDocument.Summarize(executed);

        summary.CodeCells.Should().Be(4);
        summary.CellsRun.Should().Be(3);
        summary.FailedCellIndex.Should().Be(2, "the author's notebook is [markdown, parameters, failing cell, pending cell]");
        summary.FailedExecutionCount.Should().Be(3);
        summary.Error!.Name.Should().Be("ZeroDivisionError");
        summary.Error.Value.Should().Be("division by zero");
        summary.Error.Traceback.Should().NotContain("\u001b").And.EndWith("ZeroDivisionError: division by zero");
        summary.LastOutput.Should().Be("dividing");

        var run = new ScriptExecution { Outcome = new RunOutcome(1, null, 10), StdoutTail = string.Empty, StderrTail = string.Empty };
        NotebookRun.FailureMessage(summary, run, "fulow://p/occurrence/1/report-executed.ipynb")
                   .Should().StartWith("Cell #3 of the notebook (index 2, In [3]) failed with ZeroDivisionError: division by zero.")
                   .And.EndWith("Executed notebook: fulow://p/occurrence/1/report-executed.ipynb");
    }

    [Fact]
    public void Summarize_ShouldReportAFailingInjectedCellAsTheParameters()
    {
        var executed = """
            { "nbformat": 4, "cells": [
              { "cell_type": "code", "metadata": { "tags": ["injected-parameters"] }, "execution_count": 1,
                "outputs": [ { "output_type": "error", "ename": "NameError", "evalue": "x", "traceback": [] } ], "source": "y = x" } ] }
            """;

        var summary = NotebookDocument.Summarize(executed);

        summary.FailedCellIndex.Should().Be(-1);
        NotebookRun.FailureMessage(summary, new ScriptExecution { Outcome = new RunOutcome(1, null, 1), StdoutTail = "", StderrTail = "" }, null)
                   .Should().StartWith("The injected parameters cell failed with NameError: x.");
    }

    [Fact]
    public void Summarize_ShouldRefuseSomethingThatIsNotANotebook()
    {
        var act = () => NotebookDocument.Summarize("[1, 2]");

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Plan_ShouldInstallPapermillWithTheJobsPackagesAndRunTheNotebook()
    {
        var data = new NotebookJobData { Notebook = _notebook, Dependencies = ["pandas==2.2.3"], CellTimeoutSeconds = 120 };
        var options = new ScriptWorkerOptions();

        var plan = ScriptPlanBuilder.Build(NotebookRun.ToScriptData(data), options, "/work", posix: true, isContainer: true, NotebookRun.BuildExtras(data, options, "{}"));

        plan.Files[NotebookRun.InputNotebook].Should().Be("{}");
        plan.Files.Should().NotContainKey("main.py");
        plan.Files[ScriptPlanBuilder.RequirementsFile].Should().Be("papermill\nipykernel\npandas==2.2.3\n");
        plan.Steps.Select(s => s.Tool).Should().Equal(null, "uv", "python");
        plan.Steps[^1].Arguments.Should().Equal("-m", "papermill", ".fulow/notebook.ipynb", ".fulow/executed.ipynb", "--kernel", "python3", "--log-output", "--no-progress-bar", "--execution-timeout", "120");
        plan.Steps[^1].MergeErrorOutput.Should().BeTrue();
        plan.ResultFiles.Should().Equal(".fulow/executed.ipynb");
        plan.ResultFileMaxBytes.Should().Be(options.Notebook.MaxNotebookBytes);
        plan.Environment["FULOW_OUTPUTS_FILE"].Should().Be("/work/outputs.json", "cells return outputs the same way scripts do");
        ScriptPlanBuilder.RenderShellScript(plan).Should().EndWith("'python' '-m' 'papermill' '.fulow/notebook.ipynb' '.fulow/executed.ipynb' '--kernel' 'python3' '--log-output' '--no-progress-bar' '--execution-timeout' '120' 2>&1\n");
    }

    [Fact]
    public void Plan_ShouldInstallTheNotebookToolsEvenWhenJobsMayNotInstallPackages()
    {
        var data = new NotebookJobData { Notebook = _notebook };
        var options = new ScriptWorkerOptions { AllowDependencies = false };

        var plan = ScriptPlanBuilder.Build(NotebookRun.ToScriptData(data), options, "/work", posix: true, isContainer: true, NotebookRun.BuildExtras(data, options, "{}"));
        plan.Files[ScriptPlanBuilder.RequirementsFile].Should().Be("papermill\nipykernel\n");

        var refused = () => ScriptPlanBuilder.Build(NotebookRun.ToScriptData(new NotebookJobData { Dependencies = ["pandas"] }), options, "/work", true, true, NotebookRun.BuildExtras(data, options, "{}"));
        refused.Should().Throw<PermanentJobException>().WithMessage("*AllowDependencies*");
    }

    [Fact]
    public void Plan_WithoutInstallingTools_ShouldRunPapermillFromTheImage()
    {
        var data = new NotebookJobData { Notebook = _notebook };
        var options = new ScriptWorkerOptions { Notebook = new NotebookOptions { InstallPackages = false } };

        var plan = ScriptPlanBuilder.Build(NotebookRun.ToScriptData(data), options, "/work", posix: true, isContainer: true, NotebookRun.BuildExtras(data, options, "{}"));

        plan.HasDependencies.Should().BeFalse();
        plan.Steps.Should().ContainSingle().Which.Tool.Should().Be("python");
    }

    [Fact]
    public void ToElements_ShouldKeepJsonValuesAndConvertOthers()
    {
        var elements = NotebookRun.ToElements(new Dictionary<string, object> { ["a"] = JsonDocument.Parse("[1]").RootElement, ["b"] = "x", ["c"] = 3 });

        elements["a"].GetRawText().Should().Be("[1]");
        elements["b"].GetString().Should().Be("x");
        elements["c"].GetInt32().Should().Be(3);
    }

    [Fact]
    public void InjectedNotebook_ShouldStayValidJson()
    {
        var notebook = NotebookDocument.Parse(_notebook);
        NotebookDocument.InjectParameters(notebook, Parameters("""{ "s": "line\nnext" }"""));

        JsonNode.Parse(notebook.ToJsonString())!["cells"]!.AsArray().Should().HaveCount(4);
    }
}
