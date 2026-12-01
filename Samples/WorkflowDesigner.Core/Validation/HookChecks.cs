using AITaskAgent.Core.Steps;
using AITaskAgent.Script.Steps;
using AITaskAgent.YAML.Schemas;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;

namespace WorkflowDesigner.Core.Validation;

/// <summary>
/// The designer's own checks of <c>hooks:</c>, <c>validators:</c> and <c>resultValidators:</c> (architecture §14): every
/// problem of the document at once, located, where the factory reports only its first. The factory still checks the
/// signature of each delegate when the pipeline is built.
/// </summary>
internal static class HookChecks
{
    /// <summary>Prefix of the built-in result validator that checks the result against a workspace schema.</summary>
    public const string SchemaPrefix = "schema:";

    /// <summary>True when some step uses any of the three keys (only then are the registered hooks listed).</summary>
    public static bool Uses(WorkflowDocument document)
        => document.AllSteps().Any(s => s.Hooks is { Count: > 0 } || s.Validators is { Count: > 0 } || s.ResultValidators is { Count: > 0 });

    /// <summary>Unknown names, names of another kind, unknown slots and schemas missing from the workspace.</summary>
    public static List<WorkflowError> Check(
        WorkflowDocument document, YamlLineMap map, StepCatalog catalog, IReadOnlyCollection<string> schemaNames, IReadOnlyList<HookInfoDto> hooks)
    {
        List<WorkflowError> errors = [];
        HashSet<string> schemas = new(schemaNames.Select(SchemaRegistry.Normalize), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HookInfoDto> byName = hooks.ToDictionary(h => h.Name, StringComparer.Ordinal);

        foreach (StepNode step in document.AllSteps())
        {
            string id = step.Id ?? string.Empty;
            StepTypeDto? type = catalog.Catalog.Steps.FirstOrDefault(t => t.Tag == (step.Type ?? StepCatalog.ImplicitGroupTag));

            if (step.Hooks is { Count: > 0 })
            {
                if (type?.HookSlots is not { Count: > 0 } slots)
                {
                    errors.Add(new WorkflowError(
                        $"Step '{id}': a step of type '{step.Type}' does not accept 'hooks'.", map.LineOf(step, "hooks"), StepId: id));
                }
                else
                {
                    foreach ((string slot, string name) in step.Hooks)
                    {
                        if (slots.All(s => s.Name != slot))
                        {
                            errors.Add(new WorkflowError(
                                $"Step '{id}': '{slot}' is not a hook slot of '{step.Type}'. Valid slots: {string.Join(", ", slots.Select(s => s.Name))}.",
                                map.LineOf(step, "hooks"), StepId: id));
                        }
                        else if (name.StartsWith(AITaskAgent.Script.Validators.JsValidatorName.Prefix, StringComparison.Ordinal))
                        {
                            // js:<library>.<function>: checked against the run's JavaScript catalog by PackageScripts.CheckAsync (architecture §18.8).
                            continue;
                        }
                        else if (NameProblem(name, HookKinds.Hook, "hook", byName) is { } problem)
                        {
                            errors.Add(new WorkflowError($"Step '{id}': hooks.{slot}: {problem}", map.LineOf(step, "hooks"), StepId: id));
                        }
                    }
                }
            }

            foreach ((string key, List<string>? names, string kind, string label) in new[]
            {
                ("validators", step.Validators, HookKinds.StepValidator, "step validator"),
                ("resultValidators", step.ResultValidators, HookKinds.ResultValidator, "result validator")
            })
            {
                if (names is not { Count: > 0 })
                {
                    continue;
                }

                if (type == null || !type.Structural.Contains(key))
                {
                    errors.Add(new WorkflowError(
                        $"Step '{id}': a step of type '{step.Type}' does not accept '{key}'.", map.LineOf(step, key), StepId: id));
                    continue;
                }

                foreach (string name in names)
                {
                    // js:<library>.<function>: checked against the run's JavaScript catalog by PackageScripts.CheckAsync (architecture §18.7).
                    if (name.StartsWith(AITaskAgent.Script.Validators.JsValidatorName.Prefix, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string? problem = key == "resultValidators" && name.StartsWith(SchemaPrefix, StringComparison.Ordinal)
                        ? SchemaProblem(name[SchemaPrefix.Length..], schemas)
                        : NameProblem(name, kind, label, byName);
                    if (problem != null)
                    {
                        errors.Add(new WorkflowError($"Step '{id}': {key}: {problem}", map.LineOf(step, key), StepId: id));
                    }
                }
            }
        }

        return errors;
    }

    /// <summary>
    /// A validator on a step that is deterministic and expensive to repeat (<c>ExecStep</c> launches its process again,
    /// <c>ScriptStep</c> runs its code again) retries the whole step when it fails, as many times as <c>maxRetries</c> says; both
    /// steps default to one attempt, so the remark is for an explicit <c>maxRetries</c> above 1.
    /// </summary>
    public static List<WorkflowWarning> Warnings(WorkflowDocument document, StepCatalog catalog)
    {
        List<WorkflowWarning> warnings = [];
        foreach (StepNode step in document.AllSteps())
        {
            if (step.Validators is not { Count: > 0 } && step.ResultValidators is not { Count: > 0 })
            {
                continue;
            }

            Type? stepType = catalog.Find(step.Type)?.Type;
            if (stepType != typeof(ExecStep) && stepType != typeof(ScriptStep))
            {
                continue;
            }

            // Whatever the number's CLR type is (the YAML reader gives a long, a client may send an int): read its text.
            if (step.Properties["maxRetries"] is JsonValue retries
                && double.TryParse(retries.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed)
                && parsed > 1
                && (int)parsed is var count)
            {
                warnings.Add(new WorkflowWarning(
                    $"Un validador en un step {step.Type} repite el step entero en cada intento (maxRetries: {count}): " +
                    "con ExecStep vuelve a lanzar el proceso y con ScriptStep ejecuta el código otra vez. Se recomienda maxRetries: 1.",
                    step.Id));
            }
        }

        return warnings;
    }

    private static string? SchemaProblem(string name, HashSet<string> schemas)
    {
        if (name.Length > 0 && schemas.Contains(SchemaRegistry.Normalize(name)))
        {
            return null;
        }

        string available = schemas.Count > 0 ? string.Join(", ", schemas.Order(StringComparer.OrdinalIgnoreCase)) : "(none)";
        return $"'{SchemaPrefix}{name}' names a schema that does not exist in the package. Available schemas: {available}.";
    }

    private static string? NameProblem(string name, string kind, string label, Dictionary<string, HookInfoDto> byName)
    {
        if (!byName.TryGetValue(name, out HookInfoDto? found))
        {
            string available = string.Join(", ", byName.Values.Where(h => h.Kind == kind).Select(h => h.Name));
            return $"'{name}' is not a registered {label}. Available: {(available.Length > 0 ? available : "(none)")}.";
        }

        return found.Kind == kind ? null : $"'{name}' is a {Describe(found.Kind)}, not a {label}.";
    }

    private static string Describe(string kind) => kind switch
    {
        HookKinds.StepValidator => "step validator",
        HookKinds.ResultValidator => "result validator",
        _ => "hook"
    };
}
