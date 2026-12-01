using AITaskAgent.Core.Hooks;
using AITaskAgent.LLM.Steps;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace WorkflowDesigner.Core.Engine;

/// <summary>
/// The single description of what a hook, a validator and a result validator receive (decided 2026-10-23), in C# and in JavaScript:
/// <list type="bullet">
/// <item>the comment that opens every stub the designer writes: only the structure of the parameter, one line per member with its type and
/// whether it is read-only or writable (<see cref="CSharpHeader"/>, <see cref="JsHeader"/>), nothing else;</item>
/// <item>the members the editor completes after <c>args.</c>, with a short meaning in the popup (<see cref="JsMembers"/>,
/// <see cref="CSharpMeaning"/>).</item>
/// </list>
/// The C# structure comes from reflection over the arguments record; the JavaScript one from the framework's data view
/// (<see cref="HookData"/>, the same list the worker builds its facades from) plus <c>args.vars</c>. The detailed explanation of each slot is
/// the Markdown help (<see cref="HelpTopics"/>). Texts in Spanish: shown to the user.
/// </summary>
internal static class HookDocs
{
    /// <summary>A public member of an arguments record (C#).</summary>
    /// <param name="Name">Property name, or a method as <c>As&lt;T&gt;()</c>.</param>
    /// <param name="Type">Its C# type (the method's return type).</param>
    /// <param name="Access"><c>solo lectura</c>, <c>lectura/escritura</c> or <c>método</c>.</param>
    /// <param name="Key">The member's name (the method without generic arity or parentheses).</param>
    internal sealed record MemberDoc(string Name, string Type, string Access, string Key);

    /// <summary>Access text of a property without a public setter or with <c>init</c>.</summary>
    public const string ReadOnly = "solo lectura";

    /// <summary>Access text of a property with a public setter.</summary>
    public const string ReadWrite = "lectura/escritura";

    /// <summary>Access text of a method.</summary>
    public const string Method = "método";

    /// <summary>The return type of a validator and a result validator.</summary>
    public const string ValidatorReturnType = "Task<(bool IsValid, string? Error)>";

    /// <summary>The name of the parameter in every stub.</summary>
    public const string Parameter = "args";

    // ── Short meanings (completion popup). The detail is in Help/*.md. ───────

    private const string StepMeaning = "el step que se ejecuta (Name = su id en el YAML).";
    private const string ContextMeaning = "estado del run: Metadata son las variables (lectura y escritura).";
    private const string TokenMeaning = "se cancela con el run o al vencer el timeout del step.";
    private const string InputMeaning = "resultado del step anterior (la entrada de este).";
    private const string AsMeaning = "el valor de Result convertido a T (ToObject si es JSON).";

    /// <summary>What each member of each C# arguments record holds, in one line, by (type, member).</summary>
    internal static readonly IReadOnlyDictionary<(Type Type, string Member), string> Meanings = new Dictionary<(Type, string), string>
    {
        [(typeof(PostProcessArgs), "Step")] = StepMeaning,
        [(typeof(PostProcessArgs), "Input")] = InputMeaning,
        [(typeof(PostProcessArgs), "Result")] = "resultado del intento; asígnale otro para cambiar el que sigue a la validación.",
        [(typeof(PostProcessArgs), "Context")] = ContextMeaning,
        [(typeof(PostProcessArgs), "Attempt")] = "número de intento (1 en el primero).",
        [(typeof(PostProcessArgs), "CancellationToken")] = TokenMeaning,
        [(typeof(PostProcessArgs), "IsSuspended")] = "true si Result trae datos de suspensión.",

        [(typeof(FinalizeArgs), "Step")] = StepMeaning,
        [(typeof(FinalizeArgs), "Result")] = "resultado final del step (éxito o error: mira HasError).",
        [(typeof(FinalizeArgs), "Context")] = ContextMeaning,
        [(typeof(FinalizeArgs), "CancellationToken")] = TokenMeaning,

        [(typeof(EnrichActivityArgs), "Step")] = StepMeaning,
        [(typeof(EnrichActivityArgs), "Activity")] = "span OpenTelemetry del step (SetTag); null si nadie escucha.",
        [(typeof(EnrichActivityArgs), "Input")] = "entrada del step; solo en enrichActivityBefore.",
        [(typeof(EnrichActivityArgs), "Result")] = "resultado del step; solo en enrichActivityAfter.",
        [(typeof(EnrichActivityArgs), "Context")] = ContextMeaning,

        [(typeof(EnrichStartedArgs), "Step")] = StepMeaning,
        [(typeof(EnrichStartedArgs), "BaseEvent")] = "el evento de inicio que se publicaría.",
        [(typeof(EnrichStartedArgs), "Input")] = InputMeaning,
        [(typeof(EnrichStartedArgs), "Context")] = ContextMeaning,

        [(typeof(EnrichCompletedArgs), "Step")] = StepMeaning,
        [(typeof(EnrichCompletedArgs), "BaseEvent")] = "el evento de fin que se publicaría.",
        [(typeof(EnrichCompletedArgs), "Result")] = "resultado final del step.",
        [(typeof(EnrichCompletedArgs), "Context")] = ContextMeaning,

        [(typeof(ValidateArgs), "Step")] = StepMeaning,
        [(typeof(ValidateArgs), "Result")] = "resultado del intento a validar (sin error).",
        [(typeof(ValidateArgs), "Context")] = ContextMeaning,
        [(typeof(ValidateArgs), "CancellationToken")] = TokenMeaning,
        [(typeof(ValidateArgs), "As")] = AsMeaning,

        [(typeof(ResultValidateArgs), "Result")] = "resultado del intento a validar (sin error).",
        [(typeof(ResultValidateArgs), "Context")] = ContextMeaning,
        [(typeof(ResultValidateArgs), "CancellationToken")] = TokenMeaning,
        [(typeof(ResultValidateArgs), "Value")] = "atajo de Result.Value (JToken si es JSON).",
        [(typeof(ResultValidateArgs), "As")] = AsMeaning,

        [(typeof(BuildMessageArgs), "Step")] = StepMeaning,
        [(typeof(BuildMessageArgs), "Input")] = InputMeaning,
        [(typeof(BuildMessageArgs), "Context")] = ContextMeaning,
        [(typeof(BuildMessageArgs), "Message")] = "el mensaje que se envía: trae el del step; cámbialo (null o vacío = ninguno).",

        [(typeof(ConfigureRequestArgs), "Step")] = StepMeaning,
        [(typeof(ConfigureRequestArgs), "Request")] = "la petición ya construida, antes del formato JSON de respuesta.",
        [(typeof(ConfigureRequestArgs), "Context")] = ContextMeaning,

        [(typeof(ParseResponseArgs), "Step")] = StepMeaning,
        [(typeof(ParseResponseArgs), "Response")] = "la respuesta del modelo tal como llega del proveedor.",
        [(typeof(ParseResponseArgs), "Context")] = ContextMeaning,
        [(typeof(ParseResponseArgs), "Result")] = "lo que dio el parseo integrado (null si falló); cámbialo o déjalo.",
        [(typeof(ParseResponseArgs), "Error")] = "motivo de rechazo: con texto el intento falla y el step reintenta.",

        [(typeof(ConversationCreatedArgs), "Step")] = StepMeaning,
        [(typeof(ConversationCreatedArgs), "Context")] = ContextMeaning,
        [(typeof(ConversationCreatedArgs), "Conversation")] = "la conversación (historial) que va a usar el step.",
        [(typeof(ConversationCreatedArgs), "Attempt")] = "intento en que se avisa.",

        [(typeof(SelectConversationArgs), "Step")] = StepMeaning,
        [(typeof(SelectConversationArgs), "Input")] = InputMeaning,
        [(typeof(SelectConversationArgs), "Context")] = ContextMeaning,
        [(typeof(SelectConversationArgs), "History")] = "los mensajes de la conversación del contexto (solo lectura).",
        [(typeof(SelectConversationArgs), "Attempt")] = "siempre 1: primer intento de la ronda.",
        [(typeof(SelectConversationArgs), "CancellationToken")] = TokenMeaning,
        [(typeof(SelectConversationArgs), "UseHistory")] = "true = la conversación del contexto; false = una nueva y vacía. Trae la elección del step.",

        [(typeof(ToolLimitArgs), "Step")] = StepMeaning,
        [(typeof(ToolLimitArgs), "Context")] = ContextMeaning,
        [(typeof(ToolLimitArgs), "Reason")] = "IterationLimit (se alcanzó MaxToolIterations) o LoopCut (se cortó el bucle).",
        [(typeof(ToolLimitArgs), "Message")] = "el texto del límite o del corte.",
        [(typeof(ToolLimitArgs), "MaxToolIterations")] = "límite de iteraciones de herramientas del step.",
    };

    private const string JsStep = "{ name }: el id del step en el YAML.";
    private const string JsVars = "variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.";

    /// <summary>What each member of the JavaScript view holds, in one line, by (arguments type, member path from <c>args.</c>).</summary>
    internal static readonly IReadOnlyDictionary<(Type Type, string Path), string> JsMeanings = new Dictionary<(Type, string), string>
    {
        [(typeof(PostProcessArgs), "step")] = JsStep,
        [(typeof(PostProcessArgs), "step.name")] = "el id del step.",
        [(typeof(PostProcessArgs), "attempt")] = "número de intento (1 en el primero).",
        [(typeof(PostProcessArgs), "input")] = "el valor de la entrada del step (resultado del anterior).",
        [(typeof(PostProcessArgs), "result")] = "el valor del resultado del intento; cámbialo por dentro o asigna otro.",
        [(typeof(PostProcessArgs), "isSuspended")] = "true si el resultado trae datos de suspensión.",

        [(typeof(FinalizeArgs), "step")] = JsStep,
        [(typeof(FinalizeArgs), "step.name")] = "el id del step.",
        [(typeof(FinalizeArgs), "result")] = "el valor del resultado final (null si acabó en error).",
        [(typeof(FinalizeArgs), "hasError")] = "true si el step acabó en error.",
        [(typeof(FinalizeArgs), "error")] = "el mensaje del error, o null.",

        [(typeof(ValidateArgs), "result")] = "el valor del resultado que se valida.",
        [(typeof(ValidateArgs), "step")] = JsStep,
        [(typeof(ValidateArgs), "step.name")] = "el id del step.",

        [(typeof(ResultValidateArgs), "result")] = "el valor del resultado que se valida.",

        [(typeof(BuildMessageArgs), "step")] = JsStep,
        [(typeof(BuildMessageArgs), "step.name")] = "el id del step.",
        [(typeof(BuildMessageArgs), "input")] = "el valor de la entrada del step.",
        [(typeof(BuildMessageArgs), "message")] = "el mensaje que se envía: trae el del step; asígnale otro texto (null = ninguno).",

        [(typeof(ParseResponseArgs), "step")] = JsStep,
        [(typeof(ParseResponseArgs), "step.name")] = "el id del step.",
        [(typeof(ParseResponseArgs), "response")] = "la respuesta del modelo: content, finishReason, model, tokensUsed.",
        [(typeof(ParseResponseArgs), "response.content")] = "el texto que devolvió el modelo.",
        [(typeof(ParseResponseArgs), "response.finishReason")] = "por qué terminó (Stop, Length, ToolCalls...).",
        [(typeof(ParseResponseArgs), "response.model")] = "el modelo que respondió.",
        [(typeof(ParseResponseArgs), "response.tokensUsed")] = "tokens usados, si el proveedor los da.",
        [(typeof(ParseResponseArgs), "result")] = "el valor que dio el parseo integrado (null si falló); cámbialo o asigna null.",
        [(typeof(ParseResponseArgs), "error")] = "motivo de rechazo: con texto el intento falla y el step reintenta.",

        [(typeof(EnrichActivityArgs), "step")] = JsStep,
        [(typeof(EnrichActivityArgs), "step.name")] = "el id del step.",
        [(typeof(EnrichActivityArgs), "activity")] = "el span del step (solo sus identificadores); null si nadie escucha las trazas.",
        [(typeof(EnrichActivityArgs), "activity.traceId")] = "id de la traza.",
        [(typeof(EnrichActivityArgs), "activity.spanId")] = "id del span del step.",
        [(typeof(EnrichActivityArgs), "activity.parentSpanId")] = "id del span padre, o null.",
        [(typeof(EnrichActivityArgs), "activity.operationName")] = "nombre de operación del span.",
        [(typeof(EnrichActivityArgs), "displayName")] = "nombre visible del span; asígnale otro (null = el de operación).",
        [(typeof(EnrichActivityArgs), "tags")] = "etiquetas del span { nombre: valor }; añade, cambia o borra: se aplican con SetTag.",
        [(typeof(EnrichActivityArgs), "input")] = "el valor de la entrada; null en enrichActivityAfter.",
        [(typeof(EnrichActivityArgs), "result")] = "el valor del resultado final; null antes de ejecutar o si acabó en error.",

        [(typeof(EnrichStartedArgs), "step")] = JsStep,
        [(typeof(EnrichStartedArgs), "step.name")] = "el id del step.",
        [(typeof(EnrichStartedArgs), "event")] = "el evento de inicio que se publicaría (solo lectura).",
        [(typeof(EnrichStartedArgs), "event.eventType")] = "tipo del evento.",
        [(typeof(EnrichStartedArgs), "event.stepName")] = "nombre del step en el evento.",
        [(typeof(EnrichStartedArgs), "event.stepPath")] = "ruta del step en el árbol, o null.",
        [(typeof(EnrichStartedArgs), "event.correlationId")] = "id de la ejecución, o null.",
        [(typeof(EnrichStartedArgs), "event.timestamp")] = "fecha y hora del evento (ISO 8601).",
        [(typeof(EnrichStartedArgs), "event.attemptNumber")] = "número de intento (1 en el primero).",
        [(typeof(EnrichStartedArgs), "additionalData")] = "datos adicionales del evento (objeto o null); cámbialos: el evento se rehace con ellos.",
        [(typeof(EnrichStartedArgs), "suppressFromUser")] = "true oculta el evento al usuario final.",
        [(typeof(EnrichStartedArgs), "input")] = "el valor de la entrada del step.",

        [(typeof(EnrichCompletedArgs), "step")] = JsStep,
        [(typeof(EnrichCompletedArgs), "step.name")] = "el id del step.",
        [(typeof(EnrichCompletedArgs), "event")] = "el evento de fin que se publicaría (solo lectura).",
        [(typeof(EnrichCompletedArgs), "event.eventType")] = "tipo del evento.",
        [(typeof(EnrichCompletedArgs), "event.stepName")] = "nombre del step en el evento.",
        [(typeof(EnrichCompletedArgs), "event.stepPath")] = "ruta del step en el árbol, o null.",
        [(typeof(EnrichCompletedArgs), "event.correlationId")] = "id de la ejecución, o null.",
        [(typeof(EnrichCompletedArgs), "event.timestamp")] = "fecha y hora del evento (ISO 8601).",
        [(typeof(EnrichCompletedArgs), "event.success")] = "true si el step terminó bien; null en un evento que no es del motor.",
        [(typeof(EnrichCompletedArgs), "event.durationMs")] = "duración del step en milisegundos.",
        [(typeof(EnrichCompletedArgs), "event.errorMessage")] = "mensaje de error, o null.",
        [(typeof(EnrichCompletedArgs), "additionalData")] = "datos adicionales del evento (tokens, coste...); cámbialos: el evento se rehace con ellos.",
        [(typeof(EnrichCompletedArgs), "suppressFromUser")] = "true oculta el evento al usuario final.",
        [(typeof(EnrichCompletedArgs), "result")] = "el valor del resultado final (null si acabó en error).",
        [(typeof(EnrichCompletedArgs), "hasError")] = "true si el step acabó en error.",

        [(typeof(ConfigureRequestArgs), "step")] = JsStep,
        [(typeof(ConfigureRequestArgs), "step.name")] = "el id del step.",
        [(typeof(ConfigureRequestArgs), "messages")] = "mensajes de la petición: role, content (y name, toolCallId, toolCalls si los hay).",
        [(typeof(ConfigureRequestArgs), "tools")] = "nombres de las herramientas que se ofrecen al modelo.",
        [(typeof(ConfigureRequestArgs), "options")] = "todas las opciones del proveedor; lo que dejes las sustituye.",
        [(typeof(ConfigureRequestArgs), "model")] = "el modelo; no puede quedar vacío.",
        [(typeof(ConfigureRequestArgs), "systemPrompt")] = "el mensaje de sistema (null = ninguno).",
        [(typeof(ConfigureRequestArgs), "temperature")] = "temperatura (número o null); gana sobre options.",
        [(typeof(ConfigureRequestArgs), "topP")] = "top-p (número o null); gana sobre options.",
        [(typeof(ConfigureRequestArgs), "maxTokens")] = "máximo de tokens de respuesta (número o null); gana sobre options.",

        [(typeof(SelectConversationArgs), "step")] = JsStep,
        [(typeof(SelectConversationArgs), "step.name")] = "el id del step.",
        [(typeof(SelectConversationArgs), "attempt")] = "siempre 1: primer intento de la ronda.",
        [(typeof(SelectConversationArgs), "input")] = "el valor de la entrada del step.",
        [(typeof(SelectConversationArgs), "history")] = "mensajes de la conversación compartida: role, content (y name, toolCallId, toolCalls).",
        [(typeof(SelectConversationArgs), "useHistory")] = "true = conversación compartida; false = una nueva y vacía. Trae la elección del step.",

        [(typeof(ToolLimitArgs), "step")] = JsStep,
        [(typeof(ToolLimitArgs), "step.name")] = "el id del step.",
        [(typeof(ToolLimitArgs), "reason")] = "'IterationLimit' o 'LoopCut'.",
        [(typeof(ToolLimitArgs), "message")] = "el texto del límite o del corte.",
        [(typeof(ToolLimitArgs), "maxToolIterations")] = "límite de iteraciones de herramientas.",
        [(typeof(ToolLimitArgs), "finalAnswerPrompt")] = "escribe un texto para pedir una respuesta final sin herramientas; null = fallar como siempre.",
    };

    // Methods every record has: not part of what the hook reads.
    private static readonly HashSet<string> RecordMethods = new(StringComparer.Ordinal) { "ToString", "Equals", "GetHashCode", "Deconstruct", "PrintMembers", "GetType" };

    // ── C# ────────────────────────────────────────────────────────────────────

    /// <summary>The public members of an arguments record: properties (with their access) and its own methods.</summary>
    internal static IReadOnlyList<MemberDoc> Members(Type type)
    {
        List<MemberDoc> members = [];
        NullabilityInfoContext nullability = new();
        foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            members.Add(new MemberDoc(property.Name, TypeText(nullability.Create(property)), IsReadOnly(property) ? ReadOnly : ReadWrite, property.Name));
        }

        foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                     .Where(m => !m.IsSpecialName && !RecordMethods.Contains(m.Name) && !m.Name.Contains('<', StringComparison.Ordinal)))
        {
            string generic = method.IsGenericMethodDefinition ? "<" + string.Join(", ", method.GetGenericArguments().Select(a => a.Name)) + ">" : "";
            string parameters = string.Join(", ", method.GetParameters().Select(p => $"{TypeText(nullability.Create(p))} {p.Name}"));
            members.Add(new MemberDoc($"{method.Name}{generic}({parameters})", TypeText(nullability.Create(method.ReturnParameter)), Method, method.Name));
        }

        return members;
    }

    /// <summary>
    /// The comment that opens a C# hook or validator: the parameter and its type, then one line per member with its type and access.
    /// Lines joined with <c>\n</c>, no trailing newline.
    /// </summary>
    public static string CSharpHeader(Type argsType)
    {
        List<string> lines = [$"// {Parameter}: {argsType.Name}"];
        foreach (MemberDoc member in Members(argsType))
        {
            lines.Add($"//   {member.Name}: {member.Type} — {member.Access}");
        }

        return string.Join('\n', lines);
    }

    /// <summary>The short meaning of a C# member of an arguments type (the completion popup), or null.</summary>
    public static string? CSharpMeaning(Type type, string member) => Meanings.GetValueOrDefault((type, member));

    /// <summary>No public setter, or <c>init</c> only.</summary>
    internal static bool IsReadOnly(PropertyInfo property)
        => property.SetMethod is not { IsPublic: true } setter
           || setter.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit));

    // ── JavaScript ────────────────────────────────────────────────────────────

    /// <summary>
    /// What a JavaScript function receives for <paramref name="argsType"/>: the members of its data view (and the properties of the object
    /// ones), then <c>args.vars</c>. Empty when the type has no data view (a C#-only slot).
    /// </summary>
    public static IReadOnlyList<JsMemberDto> JsMembers(Type argsType, bool resultValidator = true)
    {
        if (HookData.MembersOf(argsType) is not { } members)
        {
            return [];
        }

        List<JsMemberDto> list = [];
        foreach (HookDataMember member in members)
        {
            string type = member.Properties.Count > 0 ? ObjectType(member) : member.Type;
            list.Add(new JsMemberDto($"{Parameter}.{member.Name}", type, member.Writable ? ReadWrite : ReadOnly, JsMeaning(argsType, member.Name), resultValidator));
            foreach (HookDataProperty property in member.Properties)
            {
                list.Add(new JsMemberDto($"{Parameter}.{member.Name}.{property.Name}", property.Type, member.Writable ? ReadWrite : ReadOnly,
                    JsMeaning(argsType, $"{member.Name}.{property.Name}"), resultValidator));
            }
        }

        list.Add(new JsMemberDto($"{Parameter}.vars", "objeto", ReadWrite, JsVars, resultValidator));
        return list;
    }

    /// <summary>The comment that opens a JavaScript hook or validator: <c>args</c> and one line per member (object members inline). No trailing newline.</summary>
    public static string JsHeader(Type argsType)
    {
        List<string> lines = [$"// {Parameter}"];
        foreach (HookDataMember member in HookData.MembersOf(argsType) ?? [])
        {
            lines.Add($"//   {member.Name}: {(member.Properties.Count > 0 ? ObjectType(member) : member.Type)} — {(member.Writable ? ReadWrite : ReadOnly)}");
        }

        lines.Add($"//   vars: objeto — {ReadWrite}");
        return string.Join('\n', lines);
    }

    private static string ObjectType(HookDataMember member)
        => "{ " + string.Join(", ", member.Properties.Select(p => $"{p.Name}: {p.Type}")) + " }"
           + (member.Type.EndsWith("| null", StringComparison.Ordinal) ? " | null" : "");

    private static string JsMeaning(Type type, string path) => JsMeanings.GetValueOrDefault((type, path)) ?? "";

    // ── Types as text ─────────────────────────────────────────────────────────

    /// <summary>C# text of a type with its nullability: keywords, generic arguments, <c>?</c> on nullable references and <c>Nullable&lt;T&gt;</c>.</summary>
    private static string TypeText(NullabilityInfo info)
    {
        Type type = info.Type;
        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return (Keyword(underlying) ?? underlying.Name) + "?";
        }

        string text = Keyword(type)
            ?? (type.IsGenericType
                ? type.Name[..type.Name.IndexOf('`', StringComparison.Ordinal)] + "<" + string.Join(", ", info.GenericTypeArguments.Select(TypeText)) + ">"
                : type.Name);
        return info.ReadState == NullabilityState.Nullable && !type.IsValueType ? text + "?" : text;
    }

    private static string? Keyword(Type type)
        => type == typeof(bool) ? "bool"
            : type == typeof(string) ? "string"
            : type == typeof(int) ? "int"
            : type == typeof(long) ? "long"
            : type == typeof(double) ? "double"
            : type == typeof(object) ? "object"
            : type == typeof(void) ? "void"
            : null;
}
