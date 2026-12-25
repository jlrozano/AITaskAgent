# AITaskAgent.Docs.Tests

Checks the public documentation so that its examples cannot drift from the code:

- every C# block compiles with Roslyn against the published libraries (all the projects with `IsPackable`);
- every `json`, `jsonc`, `yaml` and `yml` block parses (`json` is strict; `jsonc` admits comments and trailing commas);
- every relative link and anchor resolves, and no `PACKAGE.md` (the package README on nuget.org) has a relative link.

The documents checked are the root `README.md`, `docs/getting-started`, `docs/guides`, `docs/extensibility`, `docs/api-reference`,
`docs/examples`, `docs/designer`, and the `PACKAGE.md` and `README.md` of every library folder (a top-level folder with a
`PACKAGE.md`). They are read from the checkout when the tests run, so a document can be fixed and checked again without a rebuild:

```shell
dotnet vstest <output>/AITaskAgent.Docs.Tests.dll --TestCaseFilter:"DisplayName~docs/guides/tools.md"
```

## How a block is compiled

A block made of statements and type declarations compiles as a program (its statements first, then its types, whatever their
order in the document). A block with loose members (a method, a field or a property outside a type) compiles as a script
submission, where such members are legal. The usings a new project brings are implicit: those of the SDK and the Web SDK
(`System.*`, `Microsoft.Extensions.Configuration`, `.DependencyInjection`, `.Hosting`, `.Logging`, `Microsoft.AspNetCore.Builder`,
`.Http`) and every namespace of the libraries. A using written in the block that names a namespace that does not exist still fails.

Errors fail the block, and so does the use of an obsolete member (CS0612, CS0618, AITASK001): the documentation must not teach it.
Warnings of other kinds do not fail.

## Directives

Documentation shows fragments. A block says what it assumes with a hidden HTML comment right before it (blank lines in between are
allowed, any other text is not). GitHub and nuget.org do not render HTML comments.

| Directive | Effect |
|-----------|--------|
| `<!-- snippet: context` ... `-->` | The lines up to `-->` are C# compiled before the block: the declarations it assumes (`ILlmService llm = null!;`, a class it extends). |
| `<!-- snippet-context: NAME` ... `-->` | A context with a name, written once anywhere in the document and reused by several blocks. |
| `<!-- snippet: with NAME [NAME...] -->` | Compiles the named contexts, or the blocks named with `name`, before this one. |
| `<!-- snippet: name NAME -->` | Names this block so that later blocks can build on it with `with`. |
| `<!-- snippet: in HEADER -->` | Wraps the block in a type: `<!-- snippet: in class MyTool : LlmTool -->` for a member shown alone. Several nest, outermost first: a second `<!-- snippet: in string Describe() -->` makes the block the body of a method, for statements shown alone (`return ...;`). |
| `<!-- snippet: signatures [TYPE] -->` | An API summary made of declarations without bodies: not compiled, checked by name against the real types instead (below). `TYPE` names the owner of members written outside a type declaration. |
| `<!-- snippet: skip REASON -->` | Not compiled, with the reason. The last resort, for a block that is not C# meant to compile (pseudo-code, a diff, a deliberately wrong example). Never to silence an example that names a type, member or signature that does not exist: fix the example. |

A context is compiled and checked like the block: a context that names something that does not exist fails too. Contexts declare;
they do not do the work the example claims to show.

An API summary passes when each type it declares is a public type of the libraries with that name, number of type parameters,
kind (class, record, interface, struct, enum, delegate) and base types, and each member it shows exists on that type, a base type or
an interface, public or protected, with the same name and, for methods, constructors, indexers, properties and fields, the same
number of parameters and the same type names (compared without namespaces and without the nullability of reference types). A
summary may leave members out; what it shows must exist as shown.

`skip` also applies to a `json` or `yaml` block that is a fragment on purpose. An unknown directive, a `skip` without a reason, a
`with` that names nothing and a directive not followed by a block fail `Directives_are_well_formed`.

`Inventory` prints how many blocks compile as written, with a declared context, how many are API summaries and how many are skipped
and why (`--logger "console;verbosity=detailed"`).
