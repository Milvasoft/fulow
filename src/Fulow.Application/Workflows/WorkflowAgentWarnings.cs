using Fulow.Application.Features.Ai.Agents;
using Fulow.Application.Features.Workflows.CreateWorkflow;
using Milvasoft.Fulow.Sdk.Domain.Enums;
using System.Text.RegularExpressions;

namespace Fulow.Application.Workflows;

/// <summary>
/// What a workflow with AI agents lets text from outside do. These do not stop a save: an agent whose input is written by
/// the team itself is fine as it is. They point out where text an agent read (a ticket, a web page, a tool result) could
/// steer a call that changes or sends something, with no person in between.
/// </summary>
public static class WorkflowAgentWarnings
{
    /// <summary>
    /// The warnings of a graph, one sentence each.
    /// </summary>
    public static List<string> Find(IReadOnlyList<CreateWorkflowStepDto> steps, IReadOnlyList<CreateWorkflowEdgeDto> edges)
    {
        var warnings = new List<string>();

        steps ??= [];
        edges ??= [];

        var byTempId = steps.Where(s => !string.IsNullOrEmpty(s.TempId)).GroupBy(s => s.TempId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var agent in steps.Where(s => s.NodeType == WorkflowNodeType.Agent && !s.Disabled))
        {
            var name = agent.StepName ?? agent.Key;
            var config = WorkflowAgents.TryReadConfig(agent.Config);

            foreach (var tool in config?.UnapprovedMcpTools() ?? [])
                warnings.Add($"Agent '{name}' runs the MCP tool '{tool}' without an approval. An outside server can put instructions into what the agent reads; let a person approve calls that change or send something.");

            if (string.IsNullOrWhiteSpace(agent.Key))
                continue;

            var reference = References(agent.Key);
            var reachable = Reachable(agent.TempId, edges, byTempId, throughApprovals: true);
            var unguarded = Reachable(agent.TempId, edges, byTempId, throughApprovals: false);

            foreach (var step in steps.Where(s => !ReferenceEquals(s, agent) && !s.Disabled && SendsOut(s.NodeType)))
            {
                if (!reference.IsMatch($"{step.Config?.ToJsonString()}\n{step.Input?.ToJsonString()}"))
                    continue;

                // Guarded only when the step comes after the agent and every way there passes an approval.
                if (step.TempId != null && reachable.Contains(step.TempId) && !unguarded.Contains(step.TempId))
                    continue;

                warnings.Add($"Step '{step.StepName ?? step.Key}' uses the answer of agent '{name}' without an approval in between. Text the agent read can steer that answer; if its input comes from outside, put an Approval step before '{step.StepName ?? step.Key}'.");
            }
        }

        return warnings;
    }

    /// <summary>Steps that run jobs or workflows, and so can send data out or change something; a box holds its steps in its configuration.</summary>
    private static bool SendsOut(WorkflowNodeType type) => type is WorkflowNodeType.Task or WorkflowNodeType.ForEach or WorkflowNodeType.SubWorkflow or WorkflowNodeType.TryCatch;

    private static Regex References(string key)
        => new($@"steps\s*(\.\s*{Regex.Escape(key)}\b|\[\s*['""]{Regex.Escape(key)}['""]\s*\])", RegexOptions.CultureInvariant);

    private static HashSet<string> Reachable(string start, IReadOnlyList<CreateWorkflowEdgeDto> edges, Dictionary<string, CreateWorkflowStepDto> steps, bool throughApprovals)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (string.IsNullOrEmpty(start))
            return seen;

        var next = new Queue<string>([start]);

        while (next.Count > 0)
        {
            var current = next.Dequeue();

            foreach (var edge in edges.Where(e => string.Equals(e.SourceTempId, current, StringComparison.Ordinal) && e.TargetTempId != null))
            {
                if (!seen.Add(edge.TargetTempId))
                    continue;

                // An approval is where text from outside meets a person; nothing past it counts as unguarded.
                if (!throughApprovals && steps.TryGetValue(edge.TargetTempId, out var target) && target.NodeType == WorkflowNodeType.Approval)
                    continue;

                next.Enqueue(edge.TargetTempId);
            }
        }

        return seen;
    }
}
