using AITaskAgent.Core.Hooks;
using AITaskAgent.CSharp;
using AITaskAgent.LLM.Steps;
using System.Reflection;
using System.Runtime.CompilerServices;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Engine;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// The comment that opens every hook, validator and result validator the designer writes (<see cref="HookDocs"/>, decided 2026-10-23): only
/// the structure of <c>args</c> (one line per member with type and access), matching the framework's types by reflection in C# and the data
/// view (<see cref="HookData"/>) in JavaScript; and the short meanings of the completion popup cover every member.
/// </summary>
public sealed class HookDocsTests
{
    private static readonly StepCatalog Catalog = StepCatalog.Create(new WorkflowDesignerOptions { Workspace = Path.GetTempPath() });

    private static readonly HashSet<string> RecordMethods = new(StringComparer.Ordinal) { "ToString", "Equals", "GetHashCode", "Deconstruct", "PrintMembers", "GetType" };

    /// <summary>Every slot of every built-in step type with hooks, once per hooks type.</summary>
    public static IEnumerable<object[]> Slots()
    {
        HashSet<(Type, string)> seen = [];
        foreach (StepTypeDto step in Catalog.Catalog.Steps.Where(s => s.HookSlots is { Count: > 0 }))
        {
            Type hooksType = HookSlots.HooksTypeFor(Catalog.Find(step.Tag)!.Type);
            foreach (HookSlotDto slot in step.HookSlots!)
            {
                if (seen.Add((hooksType, slot.Name)))
                {
                    yield return [step.Tag, slot.Name];
                }
            }
        }
    }

    private static (HookSlotDto Dto, HookSlot Slot) Find(string step, string name)
        => (Assert.Single(Assert.Single(Catalog.Catalog.Steps, s => s.Tag == step).HookSlots!, h => h.Name == name),
            HookSlots.For(Catalog.Find(step)!.Type).Single(s => s.Name == name));

    /// <summary>The public members a hook can read on <paramref name="type"/>: instance properties and the methods that are not a record's own.</summary>
    private static List<string> PublicMembers(Type type) =>
    [
        .. type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name),
        .. type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && !RecordMethods.Contains(m.Name) && !m.Name.Contains('<', StringComparison.Ordinal))
            .Select(m => m.Name),
    ];

    private static bool ReadOnlyByReflection(PropertyInfo property)
        => property.SetMethod is null || !property.SetMethod.IsPublic || property.SetMethod.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit));

    /// <summary>The C# header: the parameter line, then exactly one line per public member, in reflection order, with the access of its setter.</summary>
    private static void AssertCSharpHeader(Type type, string header)
    {
        string[] lines = header.Split('\n');
        Assert.Equal($"// args: {type.Name}", lines[0]);
        List<string> members = PublicMembers(type);
        Assert.Equal(members.Count, lines.Length - 1);
        for (int i = 0; i < members.Count; i++)
        {
            string line = lines[i + 1];
            Assert.StartsWith($"//   {members[i]}", line, StringComparison.Ordinal);
            string access = type.GetProperty(members[i], BindingFlags.Public | BindingFlags.Instance) is { } property
                ? (ReadOnlyByReflection(property) ? HookDocs.ReadOnly : HookDocs.ReadWrite)
                : HookDocs.Method;
            Assert.EndsWith($" — {access}", line, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Slots))]
    public void Every_slot_header_is_only_the_structure_of_its_arguments_and_every_member_has_a_short_meaning(string step, string name)
    {
        (HookSlotDto dto, HookSlot slot) = Find(step, name);
        Type args = slot.ArgsType!;

        AssertCSharpHeader(args, dto.Header!);
        Assert.DoesNotContain("next", dto.Header!, StringComparison.Ordinal);
        Assert.All(PublicMembers(args), m => Assert.False(string.IsNullOrWhiteSpace(HookDocs.CSharpMeaning(args, m)), $"{args.Name}.{m} has no meaning"));
        Assert.Equal(HelpTopics.ForSlot(name), dto.Help);
        Assert.NotNull(HelpTopics.Read(dto.Help));
    }

    [Theory]
    [MemberData(nameof(Slots))]
    public void A_javascript_slot_header_lists_the_data_view_and_vars_and_a_csharp_only_slot_has_none(string step, string name)
    {
        (HookSlotDto dto, HookSlot slot) = Find(step, name);
        IReadOnlyList<HookDataMember>? members = HookData.MembersOf(slot.ArgsType!);

        if (dto.JsUnsupported != null)
        {
            Assert.Equal(["csharp"], dto.Languages);
            Assert.Null(dto.JsHeader);
            Assert.Null(dto.JsMembers);
            return;
        }

        Assert.Equal(["csharp", "javascript"], dto.Languages);
        string[] lines = dto.JsHeader!.Split('\n');
        Assert.Equal("// args", lines[0]);
        Assert.Equal([.. members!.Select(m => m.Name), "vars"], lines.Skip(1).Select(l => l[5..l.IndexOf(':', StringComparison.Ordinal)]));
        foreach (HookDataMember member in members!)
        {
            Assert.EndsWith(member.Writable ? HookDocs.ReadWrite : HookDocs.ReadOnly, lines.Single(l => l.StartsWith($"//   {member.Name}:", StringComparison.Ordinal)), StringComparison.Ordinal);
        }

        Assert.All(dto.JsMembers!, m => Assert.False(string.IsNullOrWhiteSpace(m.Meaning), $"{name}: {m.Path} has no meaning"));
        Assert.Equal("args.vars", dto.JsMembers!.Last().Path);
    }

    [Fact]
    public void Only_onConversationCreated_is_csharp_only_and_says_why()
    {
        Dictionary<string, HookSlotDto> slots = Assert.Single(Catalog.Catalog.Steps, s => s.Tag == "LlmStep").HookSlots!.ToDictionary(s => s.Name);

        Assert.Equal(["onConversationCreated"], slots.Values.Where(s => s.JsUnsupported != null).Select(s => s.Name));
        Assert.Contains("C#-only", slots["onConversationCreated"].JsUnsupported, StringComparison.Ordinal);
        Assert.Contains("objects with behaviour", slots["onConversationCreated"].JsUnsupported, StringComparison.Ordinal);
        foreach (string synchronous in new[] { "enrichActivityBefore", "enrichActivityAfter", "enrichStarted", "enrichCompleted", "configureRequest" })
        {
            Assert.Equal(["csharp", "javascript"], slots[synchronous].Languages);
            Assert.NotNull(slots[synchronous].JsHeader);
        }
    }

    [Fact]
    public void The_selectConversation_slot_is_listed_with_its_signature_languages_header_members_and_help()
    {
        HookSlotDto slot = Assert.Single(Assert.Single(Catalog.Catalog.Steps, s => s.Tag == "LlmStep").HookSlots!, s => s.Name == "selectConversation");

        Assert.Equal("Func<SelectConversationArgs, Task>", slot.Signature);
        Assert.Equal(["Func<SelectConversationArgs, Task>"], slot.Signatures);
        Assert.Equal("Task", slot.ReturnType);
        Assert.Equal("global::AITaskAgent.LLM.Steps.SelectConversationArgs", Assert.Single(slot.Parameters!).Type);
        Assert.True(slot.UnitCompatible);
        Assert.Equal(["csharp", "javascript"], slot.Languages);
        Assert.Contains("//   UseHistory: bool — lectura/escritura", slot.Header, StringComparison.Ordinal);
        Assert.Contains("//   History: IReadOnlyList<Message> — solo lectura", slot.Header, StringComparison.Ordinal);
        Assert.Contains("//   useHistory: boolean — lectura/escritura", slot.JsHeader, StringComparison.Ordinal);
        Assert.Contains("//   history: JSON — solo lectura", slot.JsHeader, StringComparison.Ordinal);
        Assert.Contains(slot.JsMembers!, m => m.Path == "args.useHistory" && m.Access == HookDocs.ReadWrite);
        Assert.Contains(slot.JsMembers!, m => m.Path == "args.history" && m.Access == HookDocs.ReadOnly);
        Assert.Equal("hook.selectConversation", slot.Help);
        string help = HelpTopics.Read(slot.Help)!;
        Assert.Contains("followUp", help, StringComparison.Ordinal);
        Assert.Contains("idempotente", help, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Both_validator_kinds_have_a_structure_header_and_their_help(bool result)
    {
        CodeSnippetDto snippet = Assert.Single(CodeCompletion.Snippets(), s => s.Language == "csharp" && s.Kind == (result ? HookKinds.ResultValidator : HookKinds.StepValidator));
        Type args = result ? typeof(ResultValidateArgs) : typeof(ValidateArgs);

        AssertCSharpHeader(args, snippet.Header);
        Assert.Contains("As<T>(): T? — método", snippet.Header, StringComparison.Ordinal);
        Assert.All(PublicMembers(args), m => Assert.False(string.IsNullOrWhiteSpace(HookDocs.CSharpMeaning(args, m))));
        Assert.NotNull(HelpTopics.Read(snippet.Help));
    }

    [Fact]
    public void The_tables_name_only_members_that_exist()
    {
        foreach (((Type type, string member), string meaning) in HookDocs.Meanings)
        {
            Assert.Contains(member, PublicMembers(type));
            Assert.False(string.IsNullOrWhiteSpace(meaning));
        }

        foreach (((Type type, string path), string meaning) in HookDocs.JsMeanings)
        {
            Assert.Contains($"args.{path}", HookDocs.JsMembers(type).Select(m => m.Path));
            Assert.False(string.IsNullOrWhiteSpace(meaning));
        }
    }

    [Fact]
    public void The_post_process_header_is_short_and_marks_Result_writable()
    {
        (HookSlotDto dto, _) = Find("GroupStep", "postProcess");

        Assert.Contains("//   Result: IStepResult — lectura/escritura", dto.Header!, StringComparison.Ordinal);
        Assert.Contains("//   Attempt: int — solo lectura", dto.Header!, StringComparison.Ordinal);
        Assert.Contains("//   result: JSON — lectura/escritura", dto.JsHeader!, StringComparison.Ordinal);
        Assert.Contains("//   step: { name: string } — solo lectura", dto.JsHeader!, StringComparison.Ordinal);
        Assert.True(dto.Header!.Split('\n').Length <= 10);
    }

    [Fact]
    public void Read_only_and_read_write_come_from_the_setter()
    {
        Assert.Equal(
            [("Settable", HookDocs.ReadWrite), ("Init", HookDocs.ReadOnly), ("Getter", HookDocs.ReadOnly), ("PrivateSet", HookDocs.ReadOnly)],
            HookDocs.Members(typeof(Mixed)).Select(m => (m.Name, m.Access)));
    }

    private sealed class Mixed
    {
        public int Settable { get; set; }

        public int Init { get; init; }

        public int Getter => 1;

        public int PrivateSet { get; private set; }
    }

    [Fact]
    public void Every_help_topic_is_reachable_and_nothing_else_is()
    {
        Assert.Contains(HelpTopics.Hooks, HelpTopics.All());
        Assert.Contains(HelpTopics.Validator, HelpTopics.All());
        Assert.Contains(HelpTopics.ResultValidator, HelpTopics.All());
        Assert.All(HelpTopics.All(), t => Assert.StartsWith("# ", HelpTopics.Read(t), StringComparison.Ordinal));
        Assert.Null(HelpTopics.Read("../WorkflowDesigner.Core.csproj"));
        Assert.Null(HelpTopics.Read("hook.postProcess.md"));
        Assert.Null(HelpTopics.Read("nope"));
        Assert.Null(HelpTopics.Read(null));
    }

    [Fact]
    public void The_help_of_a_javascript_slot_has_an_example_in_both_languages_and_a_csharp_only_one_says_so()
    {
        foreach (HookSlotDto slot in Assert.Single(Catalog.Catalog.Steps, s => s.Tag == "LlmStep").HookSlots!)
        {
            string help = HelpTopics.Read(slot.Help)!;
            Assert.Contains("```csharp", help, StringComparison.Ordinal);
            if (slot.JsUnsupported == null)
            {
                Assert.Contains("```javascript", help, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("**solo C#**", help, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task The_snippets_start_with_the_header_and_compile_as_shared_declarations()
    {
        // The C# ones (the JavaScript snippets are checked in JsValidatorDesignerTests).
        IReadOnlyList<CodeSnippetDto> snippets = [.. CodeCompletion.Snippets().Where(s => s.Language == "csharp")];

        Assert.Equal(["validator", "resultValidator"], snippets.Select(s => s.Name));
        Assert.Equal([HookKinds.StepValidator, HookKinds.ResultValidator], snippets.Select(s => s.Kind));
        Assert.Equal(HookDocs.CSharpHeader(typeof(ValidateArgs)), snippets[0].Header);
        Assert.Equal(HookDocs.CSharpHeader(typeof(ResultValidateArgs)), snippets[1].Header);
        Assert.All(snippets, s =>
        {
            Assert.StartsWith(s.Header + "\n[", s.Code, StringComparison.Ordinal);
            Assert.Contains($" {CodeCompletion.PlaceholderName}(", s.Code, StringComparison.Ordinal);
        });

        string shared = string.Concat(snippets.Select((s, i) => $"public static class Snippet{i}\n{{\n{s.Code}\n}}\n"));
        UnitCompilation compilation = await new CSharpUnitCompiler().CompileAsync(CSharpUnitSources.Of([], shared));

        Assert.True(compilation.Success, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Line}: {d.Message}")) + "\n" + shared);
        Assert.Contains(compilation.Unit!.Hooks, h => h.Name == "Snippet0.Nombre" && h.Kind == HookKind.StepValidator);
        Assert.Contains(compilation.Unit!.Hooks, h => h.Name == "Snippet1.Nombre" && h.Kind == HookKind.ResultValidator);
        compilation.Unit.Dispose();
    }

    [Fact]
    public async Task The_csharp_completion_after_args_dot_shows_the_spanish_meaning_of_each_member()
    {
        const string shared = """
            public static class Hooks
            {
                [Hook]
                public static Task Probe(PostProcessArgs args)
                {
                    var a = args.;
                    return Task.CompletedTask;
                }
            }
            """;
        int caret = shared.IndexOf("args.;", StringComparison.Ordinal) + "args.".Length;

        CSharpCompletionList list = await new CodeCompletion(new WorkflowDesignerOptions { Workspace = Path.GetTempPath() })
            .CompleteCSharpAsync(null, new CSharpCompletionRequest(shared, caret));

        Assert.Equal(HookDocs.CSharpMeaning(typeof(PostProcessArgs), "Result"), Assert.Single(list.Items, i => i.Label == "Result").Documentation);
        Assert.All(list.Items.Where(i => i.Container == typeof(PostProcessArgs).FullName && i.Kind == "property"), i => Assert.False(string.IsNullOrWhiteSpace(i.Documentation), i.Label));
    }

    [Fact]
    public void The_js_members_of_an_llm_slot_include_the_nested_response()
    {
        (HookSlotDto dto, _) = Find("LlmStep", "parseResponse");

        Assert.Contains(dto.JsMembers!, m => m.Path == "args.response.content" && m.Type == "string");
        Assert.Equal(HookDocs.ReadWrite, dto.JsMembers!.Single(m => m.Path == "args.error").Access);
        Assert.Equal(typeof(ParseResponseArgs), Find("LlmStep", "parseResponse").Slot.ArgsType);
    }
}
