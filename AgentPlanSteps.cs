namespace DiskMaster;

static class AgentPlanSteps
{
    public static Dictionary<string, AgentMoveState> States(AgentPlan plan)
    {
        var states = (plan.ProposedMoves ?? []).ToDictionary(item => "move:" + item.FileId, item => item.State);
        foreach (var item in plan.Items) states["move:" + item.FileId] = item.State;
        for (int i = 0; i < (plan.Evidence?.Actions.Length ?? 0); i++) states["action:" + i] = plan.Evidence!.Actions[i].State;
        return states;
    }

    public static AgentPlan Select(AgentPlan plan, string[] steps, bool activate = false)
    {
        var states = States(plan);
        if (steps.Distinct().Count() != steps.Length || steps.Any(key => !states.ContainsKey(key)))
            throw new IOException("The selected steps no longer match this plan.");
        if (activate && !steps.Any(key => states[key] == AgentMoveState.Ready))
            throw new IOException("Select at least one ready step to activate the plan.");
        return plan with { IncludedSteps = steps, Started = plan.Started || activate };
    }

    public static void RequireSelected(AgentPlan plan, string key)
    {
        if (!plan.Started || plan.IncludedSteps is { } steps && !steps.Contains(key))
            throw new IOException("Activate the plan and include this step before execution.");
    }

    public static AgentPlan CompleteManual(AgentPlan plan, int index)
    {
        RequireSelected(plan, "action:" + index);
        var actions = plan.Evidence?.Actions.ToArray() ?? [];
        if (index < 0 || index >= actions.Length || actions[index] is not { Type: "review", State: AgentMoveState.Ready })
            throw new IOException("This manual step is not ready.");
        actions[index] = actions[index] with { State = AgentMoveState.Completed, Result = "Marked complete by the user." };
        return plan with { Evidence = plan.Evidence! with { Actions = actions } };
    }
}
