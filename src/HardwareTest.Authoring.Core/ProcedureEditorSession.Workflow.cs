using System.Xml.Linq;
using HardwareTest.OpenTap.Plugins.Basic;

namespace HardwareTest.Authoring;

public sealed partial class ProcedureEditorSession
{
    public bool HasStepChildren(ProcedureEditorItem item) => item.IsStep && PlanCompiler.ImportedSteps(FindStep(item.Id).Element("ChildTestSteps")).Any();

    public IEnumerable<string> AncestorIds(ProcedureEditorItem item) => FindStep(item.Id).Ancestors("TestStep").Select(StepId);

    public IReadOnlyList<ProcedureStepEditor> AddableChildren(ProcedureEditorItem item)
    {
        if (!item.IsStep || !_steps.TryGetValue(PlanCompiler.SerializedStepType(FindStep(item.Id)), out var schema)) return [];
        return schema.ChildTypes.Select(type => _steps.GetValueOrDefault(type)).OfType<ProcedureStepEditor>()
            .Where(item => item is { AllowAdd: true, IsFinalizer: false }).ToArray();
    }

    public string AddChild(ProcedureEditorItem parent, ProcedureStepEditor schema)
    {
        EnsureEditable();
        if (!AddableChildren(parent).Contains(schema)) throw new AuthoringWorkspaceException("This step cannot contain that type.");
        var node = FindStep(parent.Id);
        if (node.Element("ChildTestSteps") is not { } children)
        {
            children = new XElement("ChildTestSteps");
            node.Add(children);
        }
        var id = Guid.NewGuid().ToString("D");
        var prototype = _xml.Descendants("TestStep").FirstOrDefault(step => PlanCompiler.SerializedStepType(step) == schema.Type
            && step.Element("CaseId") is not null);
        var child = prototype is null ? new XElement("TestStep", new XAttribute("type", schema.Type),
            new XElement("Name", new XAttribute("Metadata", "Step Name"), schema.Label), new XElement("ChildTestSteps")) : new XElement(prototype);
        child.SetAttributeValue("Id", id);
        child.Element("Name")!.Value = schema.Label;
        child.Element("ChildTestSteps")?.RemoveNodes();
        if (child.Element("CaseId") is { } caseElement) caseElement.Value = string.Empty;
        InsertBeforeFinalizer(children, child);
        _changedPlan = true;
        return id;
    }

    public bool CanRemoveStep(ProcedureEditorItem item)
    {
        if (!item.IsStep || !CanEdit) return false;
        var step = FindStep(item.Id);
        return step.Parent?.Name == "ChildTestSteps" && step.DescendantsAndSelf("TestStep")
            .All(child => _steps.GetValueOrDefault(PlanCompiler.SerializedStepType(child)) is { AllowAdd: true, IsFinalizer: false });
    }

    public string RemoveStep(ProcedureEditorItem item)
    {
        EnsureEditable();
        if (!CanRemoveStep(item)) throw new AuthoringWorkspaceException("This plugin step must be preserved.");
        var step = FindStep(item.Id);
        var removed = step.DescendantsAndSelf("TestStep").Select(StepId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dependent = _xml.Descendants("TestStep").FirstOrDefault(candidate => !removed.Contains(StepId(candidate))
            && StepPrerequisites(candidate).Any(removed.Contains));
        if (dependent is not null) throw new AuthoringWorkspaceException($"'{dependent.Element("Name")?.Value}' depends on this step. Update its prerequisites before removing the step.");
        var parent = step.Parent!.Parent!;
        step.Remove();
        _changedPlan = true;
        return StepId(parent);
    }

    public bool CanMove(ProcedureEditorItem item, int offset)
    {
        if (!item.IsStep || !CanEdit) return false;
        var step = FindStep(item.Id);
        if (step.Parent?.Name != "ChildTestSteps" || !_steps.TryGetValue(PlanCompiler.SerializedStepType(step), out var profile)
            || Adjacent(step, offset) is not { } sibling)
        {
            return false;
        }

        var adjacentProfile = _steps.GetValueOrDefault(PlanCompiler.SerializedStepType(sibling));
        return profile.AllowAdd && adjacentProfile is not { AllowAdd: false } && !ContainsFinalizer(step) && !ContainsFinalizer(sibling)
            && (offset < 0 ? adjacentProfile?.IsHandoff != true : !profile.IsHandoff);
    }

    public void Move(ProcedureEditorItem item, int offset)
    {
        EnsureEditable();
        if (!CanMove(item, offset)) throw new AuthoringWorkspaceException("That move would cross a protected step or the end of this group.");
        var step = FindStep(item.Id);
        var sibling = Adjacent(step, offset)!;
        step.Remove();
        if (offset < 0) sibling.AddBeforeSelf(step);
        else sibling.AddAfterSelf(step);
        _changedPlan = true;
    }

    public IReadOnlyList<ProcedureEditorItem> StepDestinations(ProcedureEditorItem item)
        => !item.IsStep || !CanEdit ? [] : Steps().Where(parent => CanReparent(item, parent)).ToArray();

    public void Reparent(ProcedureEditorItem item, ProcedureEditorItem parent)
    {
        EnsureEditable();
        if (!CanReparent(item, parent))
            throw new AuthoringWorkspaceException($"'{parent.Name}' cannot accept '{item.Name}'. Choose a compatible group.");
        var step = FindStep(item.Id);
        var destination = FindStep(parent.Id);
        if (destination.Element("ChildTestSteps") is not { } children)
        {
            children = new XElement("ChildTestSteps");
            destination.Add(children);
        }
        step.Remove();
        InsertBeforeFinalizer(children, step);
        _changedPlan = true;
    }

    private bool CanReparent(ProcedureEditorItem item, ProcedureEditorItem parent)
    {
        if (!item.IsStep || !parent.IsStep) return false;
        var step = FindStep(item.Id);
        var destination = FindStep(parent.Id);
        return step.Parent?.Name == "ChildTestSteps" && destination != step.Parent.Parent
            && !destination.AncestorsAndSelf().Contains(step)
            && step.DescendantsAndSelf("TestStep").All(child =>
                _steps.GetValueOrDefault(PlanCompiler.SerializedStepType(child)) is { AllowAdd: true, IsHandoff: false, IsFinalizer: false })
            && AddableChildren(parent).Any(schema => schema.Type == PlanCompiler.SerializedStepType(step));
    }

    private bool ContainsFinalizer(XElement step) => step.DescendantsAndSelf("TestStep")
        .Any(node => _steps.GetValueOrDefault(PlanCompiler.SerializedStepType(node))?.IsFinalizer == true);

    private void InsertBeforeFinalizer(XElement children, XElement step)
    {
        if (children.Elements("TestStep").FirstOrDefault(ContainsFinalizer) is { } finalizer) finalizer.AddBeforeSelf(step);
        else children.Add(step);
    }

    private static XElement? Adjacent(XElement step, int offset) => offset switch
    {
        -1 => step.ElementsBeforeSelf("TestStep").LastOrDefault(),
        1 => step.ElementsAfterSelf("TestStep").FirstOrDefault(),
        _ => null
    };

    public bool CanPreview(ProcedureEditorItem item) => item.IsStep && _steps.GetValueOrDefault(PlanCompiler.SerializedStepType(FindStep(item.Id)))?.HasOperatorPreview == true;

    public OperatorInteractionRequest? OperatorPrompt(ProcedureEditorItem item, IReadOnlySet<string> complete)
    {
        if (!item.IsStep || !CanEdit) return null;
        // The same plugin constructs the runtime and preview requests.
        var draft = Complete(validate: false);
        return PlanCompiler.WithProcedureSnapshot(draft.ImportedPlanXml!, _directory, draft.ImportedData, (_, plan) =>
            plan.ChildTestSteps.OfType<IProcedureAuthoring>().Select(plugin => plugin.PreviewInteraction(Guid.Parse(item.Id), complete))
                .FirstOrDefault(prompt => prompt is not null));
    }
}
