namespace WeldPointChecker.Core.Workflow;

/// <summary>
/// The live, finite-state workflow for one check run:
/// Idle → (Running: receive → locate_main → discover → parse_main → trace_calls →
/// switch_cases → weld_program → spot_count → scope → compose → save) → Completed | Failed.
/// A failed state records the step that was active so the front end can mark it red.
/// </summary>
public sealed class WorkflowStateMachine
{
    private readonly HashSet<string> _done = new(StringComparer.Ordinal);
    private readonly List<string> _history = [];
    private readonly Dictionary<string, string> _details = new(StringComparer.Ordinal);

    public WorkflowPhase Phase { get; private set; } = WorkflowPhase.Idle;
    public string? CurrentId { get; private set; }
    public string? FailedId { get; private set; }
    public string Detail { get; private set; } = "等待导入工程";
    public IReadOnlyList<string> History => _history;

    public void ResetToIdle(string detail = "等待导入工程")
    {
        Phase = WorkflowPhase.Idle;
        CurrentId = null;
        FailedId = null;
        Detail = detail;
        _done.Clear();
        _history.Clear();
        _details.Clear();
    }

    public void Begin(string displayName)
    {
        _done.Clear();
        _history.Clear();
        _details.Clear();
        CurrentId = null;
        FailedId = null;
        Phase = WorkflowPhase.Running;
        Detail = $"已接收「{displayName}」，正在准备输入";
        Enter(WorkflowStepIds.Receive, Detail);
    }

    /// <summary>Activate a built-in state. Previous active states become Done.</summary>
    public void Enter(string id, string? detail = null)
    {
        if (!WorkflowStepIds.All.Contains(id, StringComparer.Ordinal)) return;
        if (Phase != WorkflowPhase.Running) return;
        string resolvedDetail = string.IsNullOrWhiteSpace(detail) ? WorkflowDefaults.RuntimeDetailOf(id) : detail;
        if (_done.Contains(id) && !string.Equals(CurrentId, id, StringComparison.Ordinal))
        {
            // Late progress/evidence for an already completed step updates its result line
            // without moving the state machine backwards.
            _details[id] = resolvedDetail;
            return;
        }
        if (!string.Equals(CurrentId, id, StringComparison.Ordinal))
        {
            if (CurrentId is not null) _done.Add(CurrentId);
            CurrentId = id;
            _details[id] = resolvedDetail;
            AppendHistory(id);
        }
        else
        {
            _details[id] = resolvedDetail;
        }
        Detail = resolvedDetail;
        if (id == WorkflowStepIds.Done)
        {
            _done.Add(WorkflowStepIds.Done);
            Phase = WorkflowPhase.Completed;
        }
    }

    public void Complete(string? detail = null)
    {
        if (CurrentId is not null) _done.Add(CurrentId);
        _done.Add(WorkflowStepIds.Done);
        CurrentId = WorkflowStepIds.Done;
        Phase = WorkflowPhase.Completed;
        FailedId = null;
        Detail = string.IsNullOrWhiteSpace(detail)
            ? WorkflowDefaults.RuntimeDetailOf(WorkflowStepIds.Done)
            : detail;
        _details[WorkflowStepIds.Done] = Detail;
        AppendHistory(WorkflowStepIds.Done);
    }

    public void Fail(string message)
    {
        Phase = WorkflowPhase.Failed;
        FailedId = CurrentId;
        Detail = string.IsNullOrWhiteSpace(message) ? "核对失败" : message.Trim();
        if (_history.Count == 0 || !string.Equals(_history[^1], "error", StringComparison.Ordinal))
            _history.Add("error");
    }

    public WorkflowSnapshot Snapshot(WorkflowDefinition definition)
    {
        var steps = new List<WorkflowStepView>(definition.Steps.Count);
        int ordinal = 0;
        foreach (WorkflowStepDefinition step in definition.Steps)
        {
            ordinal++;
            WorkflowStepState state = ResolveState(step.Id);
            steps.Add(new WorkflowStepView
            {
                Id = step.Id,
                Label = step.Label,
                Description = step.Description,
                Detail = _details.TryGetValue(step.Id, out string? detail) ? detail : step.Description,
                Visible = step.Visible,
                Ordinal = ordinal,
                State = state
            });
        }
        return new WorkflowSnapshot
        {
            Phase = Phase,
            Steps = steps,
            CurrentId = CurrentId ?? "",
            Detail = Detail,
            History = _history.ToArray(),
            StepDetails = new Dictionary<string, string>(_details, StringComparer.Ordinal)
        };
    }

    private WorkflowStepState ResolveState(string id)
    {
        if (Phase == WorkflowPhase.Failed && string.Equals(id, FailedId, StringComparison.Ordinal))
            return WorkflowStepState.Failed;
        if (Phase == WorkflowPhase.Completed) return WorkflowStepState.Done;
        if (_done.Contains(id)) return WorkflowStepState.Done;
        if (Phase == WorkflowPhase.Running && string.Equals(id, CurrentId, StringComparison.Ordinal))
            return WorkflowStepState.Active;
        return WorkflowStepState.Pending;
    }

    private void AppendHistory(string id)
    {
        if (_history.Count > 0 && string.Equals(_history[^1], id, StringComparison.Ordinal)) return;
        _history.Add(id);
    }
}
