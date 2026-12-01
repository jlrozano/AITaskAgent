using AITaskAgent.CSharp;

namespace WorkflowDesigner.Core.Engine;

/// <summary>
/// What the body of a <c>CSharpStep</c> receives as <c>call</c> (<see cref="StepCall"/>), in one line per member: the text the editor's
/// completion shows beside each proposal after <c>call.</c> (2026-11-17), as <see cref="HookDocs"/> does for the arguments of hooks and
/// validators. The members themselves come from Roslyn (the real type); the detailed explanation is the Markdown help
/// (<see cref="HelpTopics.CSharpStep"/>). Texts in Spanish: shown to the user.
/// </summary>
internal static class StepCodeDocs
{
    /// <summary>The full name of <see cref="StepCall"/> (what <c>CSharpCompletionItem.Container</c> carries for its members).</summary>
    public static readonly string StepCallType = typeof(StepCall).FullName!;

    /// <summary>What each public member of <see cref="StepCall"/> is, by member name.</summary>
    internal static readonly IReadOnlyDictionary<string, string> CSharpMeanings = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Step"] = "el step que se ejecuta (Name = su id en el YAML).",
        ["StepName"] = "el id del step.",
        ["Input"] = "resultado del step anterior (la entrada de este); su valor está en Input.Value.",
        ["Context"] = "estado del run: Metadata son las variables; SendEventAsync envía eventos.",
        ["Attempt"] = "número de intento (1 en el primero).",
        ["LastResult"] = "resultado del intento anterior de este step al reintentar; null en el primero.",
        ["Services"] = "los servicios del run (IServiceProvider).",
        ["CancellationToken"] = "se cancela con el run o al vencer el timeout del step: pásalo a lo que tarde.",
        ["InputAs"] = "el valor de la entrada convertido a T (ToObject si es JSON); default si es null.",
        ["Get"] = "una variable del pipeline convertida a T; default si no existe.",
        ["Set"] = "escribe una variable del pipeline (se guarda como JSON).",
        ["Ok"] = "resultado correcto con el valor como JSON; con nextSteps, pide ejecutar esos steps después.",
        ["Fail"] = "resultado de error con ese mensaje: el step termina en error.",
        ["CreateStep"] = "crea un step del registro (tag = type del YAML, con sus propiedades) para devolverlo en nextSteps.",
        ["Log"] = "escribe en el log del step; en el diseñador sale en el visor de la ejecución desde Information.",
        ["Progress"] = "informa del progreso (mensaje, actual, total): evento step.progress en el visor de la ejecución.",
        ["ProgressAsync"] = "como Progress, con await y un eventType propio.",
        ["LogCategory"] = "la categoría de logger de un step: «CSharpStep.» + su id.",
        ["LogCategoryPrefix"] = "prefijo de la categoría de logger de Log: «CSharpStep.».",
        ["ProgressEventType"] = "el eventType por defecto de un evento de progreso: «progress».",
    };

    /// <summary>The short meaning of a member of <see cref="StepCall"/> (the completion popup), or null.</summary>
    public static string? CSharpMeaning(string member) => CSharpMeanings.GetValueOrDefault(member);
}
