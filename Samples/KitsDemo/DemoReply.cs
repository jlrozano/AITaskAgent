namespace KitsDemo;

/// <summary>
/// The fixed answer of <c>/demo</c>: every block the chat renders, with no model call. The mermaid diagrams (a small one with classDef, a big flow, a long sequence and a
/// state diagram, to try fit, zoom and pan) need react-super-mermaid + mermaid + svg-pan-zoom (or @streamdown/mermaid) and the
/// highlighting needs @streamdown/code (the client loads both through <c>@jlrozano/aitaskagent-chat/rich</c>).
/// </summary>
public static class DemoReply
{
    public const string Command = "/demo";

    public static bool Matches(string text) => text.StartsWith(Command, StringComparison.OrdinalIgnoreCase) && (text.Length == Command.Length || char.IsWhiteSpace(text[Command.Length]));

    /// <summary>
    /// <c>/demo</c> with «fichero» or "file" in it (<c>/demo fichero</c>, <c>/demo file</c>): the demo makes a real file to
    /// download instead of the fixed Markdown.
    /// </summary>
    public static bool WantsFile(string text) => text.Contains("fichero", StringComparison.OrdinalIgnoreCase) || text.Contains("file", StringComparison.OrdinalIgnoreCase);

    /// <summary>The name of the sample file of <c>/demo file</c>.</summary>
    public const string FileName = "demo.md";

    private const string FileContentEs = """
        # Fichero de ejemplo

        Este fichero lo ha creado `/demo fichero` con `create_download`, **sin modelo**.

        - Se descarga desde el enlace del chat o desde la lista de ficheros.
        - Caduca si nadie lo descarga durante un tiempo (24 h por defecto).
        """;

    private const string FileContentEn = """
        # Sample file

        This file was created by `/demo file` with `create_download`, **with no model**.

        - Download it from the link in the chat or from the list of files.
        - It expires if nobody downloads it for a while (24 h by default).
        """;

    /// <summary>The content of the sample file of <c>/demo file</c> in <paramref name="language"/>.</summary>
    public static string FileContent(UiLanguage language) => language.Pick(FileContentEn, FileContentEs);

    /// <summary>The answer of <c>/demo file</c>: a sentence with the Markdown link of the file, in <paramref name="language"/>.</summary>
    public static string FileReply(string name, string url, UiLanguage language) =>
        language.Pick($"I've created the sample file: [{name}]({url}).", $"He creado el fichero de ejemplo: [{name}]({url}).");

    public const string Reasoning = "The user asked for the demo: no model is called, so I answer with a fixed Markdown that uses every kind of block.";

    public const string Markdown = """
        # Chat kit demo

        This answer is **fixed text** (no model was called). It shows what the chat draws: *Markdown*, ~~strikethrough~~, `inline code`, [links](https://example.com), lists, tables, diagrams and highlighted code.

        ## Lists and tasks

        1. Ordered item
        2. Another one
           - nested bullet
           - and another

        - [x] a done task
        - [ ] a pending task

        > A quote: the assistant text comes from a model, so raw HTML is shown as text and never run.

        ## Table

        | Kit | Package | Role |
        |---|---|---|
        | Chat | `@jlrozano/aitaskagent-chat` | the conversation (chat-protocol/1) |
        | LLM config | `@jlrozano/aitaskagent-llm-config` | providers, models and profiles |

        ## Mermaid

        A small flow with `classDef` styles:

        ```mermaid
        flowchart LR
          U[User] --> C[ChatView]
          C -->|SSE| S[ASP.NET endpoint]
          S --> L[LLM step + tools]
          L --> S
          classDef client fill:#e0f2fe,stroke:#0369a1,color:#0c4a6e
          classDef server fill:#fef3c7,stroke:#b45309,color:#78350f
          class U,C client
          class S,L server
        ```

        A big flow (30 nodes) to try fit, zoom and pan:

        ```mermaid
        flowchart TD
          start([Turn starts]) --> recv[Receive user message]
          recv --> attach{Attachments?}
          attach -->|yes| upload[Read uploaded files]
          attach -->|no| ctx[Build context]
          upload --> ctx
          ctx --> hist[Load history]
          hist --> sys[System prompt]
          sys --> tools{Tools enabled?}
          tools -->|yes| schema[Tool schemas]
          tools -->|no| model
          schema --> model[Call the model]
          model --> stream[Stream text deltas]
          stream --> tcall{Tool call?}
          tcall -->|no| done
          tcall -->|yes| policy{Allowed?}
          policy -->|no| deny[Report denied tool]
          policy -->|yes| run[Run the tool]
          deny --> model
          run --> ok{Succeeded?}
          ok -->|yes| result[Tool result]
          ok -->|no| retry{Retry left?}
          retry -->|yes| run
          retry -->|no| fail[Tool error]
          fail --> model
          result --> limit{Step limit?}
          limit -->|no| model
          limit -->|yes| stop[Stop with notice]
          stop --> done
          done[Final answer] --> usage[Emit usage]
          usage --> save[(Save session)]
          save --> proposal{Proposal?}
          proposal -->|yes| review[Show proposal card]
          proposal -->|no| finish([Turn ends])
          review --> apply{User applies?}
          apply -->|yes| patch[Apply the patch]
          apply -->|no| discard[Discard]
          patch --> finish
          discard --> finish
          subgraph Tools
            schema
            policy
            run
            ok
            retry
            result
            fail
            deny
          end
          classDef decision fill:#f3e8ff,stroke:#7e22ce,color:#3b0764
          classDef terminal fill:#dcfce7,stroke:#15803d,color:#14532d
          classDef danger fill:#fee2e2,stroke:#b91c1c,color:#7f1d1d
          class attach,tools,tcall,policy,ok,retry,limit,proposal,apply decision
          class start,finish terminal
          class deny,fail,stop danger
        ```

        A long sequence:

        ```mermaid
        sequenceDiagram
          autonumber
          actor U as User
          participant V as ChatView
          participant C as ChatClient
          participant E as Endpoint
          participant P as Pipeline
          participant M as Model
          participant T as Tool
          U->>V: types /demo and sends
          V->>C: send(text, options)
          C->>E: POST /turns (SSE)
          E->>P: start the turn
          P->>M: prompt + history + tools
          M-->>P: reasoning delta
          P-->>E: thinking.delta
          E-->>C: event: thinking.delta
          C-->>V: show reasoning
          M-->>P: tool call get_current_time
          P-->>E: tool.started
          E-->>C: event: tool.started
          P->>T: run(args)
          T-->>P: result
          P-->>E: tool.completed
          E-->>C: event: tool.completed
          P->>M: tool result
          loop text deltas
            M-->>P: text delta
            P-->>E: text.delta
            E-->>C: event: text.delta
            C-->>V: append markdown
          end
          Note over V: Mermaid blocks render when they close
          M-->>P: done (usage)
          P-->>E: turn.completed
          E-->>C: event: turn.completed
          C-->>V: status idle
          V-->>U: final answer
        ```

        A state diagram:

        ```mermaid
        stateDiagram-v2
          [*] --> Idle
          Idle --> Streaming : send
          Streaming --> Waiting : question
          Waiting --> Streaming : answer
          Streaming --> Idle : completed
          Streaming --> Error : failed
          Error --> Streaming : retry
          Error --> Idle : dismiss
        ```

        ## JSON

        ```json
        { "name": "get_current_time", "args": {}, "ok": true, "tags": ["local", "readonly"], "count": 3 }
        ```

        ## YAML

        ```yaml
        AITaskAgent:
          LlmProviders:
            Profiles:
              default: { Provider: claude, Model: haiku }
            DefaultProfile: default
        ```

        ## SQL

        ```sql
        SELECT c.Name, COUNT(*) AS Orders
        FROM Customers c JOIN Orders o ON o.CustomerId = c.Id
        WHERE o.CreatedAt >= '2026-01-01'
        GROUP BY c.Name ORDER BY Orders DESC;
        ```

        ## C#

        ```csharp
        public sealed class GetCurrentTimeTool : LlmTool
        {
            public override string Name => "get_current_time";
            protected override Task<string> InternalExecuteAsync(string args, PipelineContext ctx, ILogger log, CancellationToken ct)
                => Task.FromResult(DateTimeOffset.Now.ToString("O"));
        }
        ```

        ## TypeScript

        ```typescript
        const chat = useChat({ client, sessionId, options: { tools: ["web_fetch"] } });
        await chat.send("hello");
        ```

        ## Python

        ```python
        def fib(n: int) -> int:
            return n if n < 2 else fib(n - 1) + fib(n - 2)
        ```

        ## Bash and PowerShell

        ```bash
        cd Samples/KitsDemo/ClientApp && npm run build && dotnet run --project ..
        ```

        ```powershell
        Get-ChildItem -Recurse *.cs | Measure-Object -Line
        ```

        ## XML, HTML and CSS

        ```xml
        <Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><RootNamespace>KitsDemo</RootNamespace></PropertyGroup></Project>
        ```

        ```html
        <button class="atc-primary" onclick="send()">Send</button>
        ```

        ```css
        .atc-chat { display: flex; flex-direction: column; gap: .5rem; }
        ```

        ## Long blocks (scroll and format)

        A JSON that arrives in one line (shown indented; copy copies what you see):

        ```json
        {"version":"1.4.2","generated":"2026-12-16T12:00:00Z","tools":[{"id":1,"name":"Tool 1","enabled":false,"tags":["chat","local"],"limits":{"timeoutMs":1000,"retries":0},"owner":null},{"id":2,"name":"Tool 2","enabled":true,"tags":["chat","web"],"limits":{"timeoutMs":2000,"retries":1},"owner":null},{"id":3,"name":"Tool 3","enabled":true,"tags":["chat","local"],"limits":{"timeoutMs":3000,"retries":2},"owner":null},{"id":4,"name":"Tool 4","enabled":false,"tags":["chat","web"],"limits":{"timeoutMs":4000,"retries":3},"owner":null},{"id":5,"name":"Tool 5","enabled":true,"tags":["chat","local"],"limits":{"timeoutMs":5000,"retries":0},"owner":null},{"id":6,"name":"Tool 6","enabled":true,"tags":["chat","web"],"limits":{"timeoutMs":6000,"retries":1},"owner":null},{"id":7,"name":"Tool 7","enabled":false,"tags":["chat","local"],"limits":{"timeoutMs":7000,"retries":2},"owner":null},{"id":8,"name":"Tool 8","enabled":true,"tags":["chat","web"],"limits":{"timeoutMs":8000,"retries":3},"owner":null},{"id":9,"name":"Tool 9","enabled":true,"tags":["chat","local"],"limits":{"timeoutMs":9000,"retries":0},"owner":null},{"id":10,"name":"Tool 10","enabled":false,"tags":["chat","web"],"limits":{"timeoutMs":10000,"retries":1},"owner":null},{"id":11,"name":"Tool 11","enabled":true,"tags":["chat","local"],"limits":{"timeoutMs":11000,"retries":2},"owner":null},{"id":12,"name":"Tool 12","enabled":true,"tags":["chat","web"],"limits":{"timeoutMs":12000,"retries":3},"owner":null},{"id":13,"name":"Tool 13","enabled":false,"tags":["chat","local"],"limits":{"timeoutMs":13000,"retries":0},"owner":null},{"id":14,"name":"Tool 14","enabled":true,"tags":["chat","web"],"limits":{"timeoutMs":14000,"retries":1},"owner":null},{"id":15,"name":"Tool 15","enabled":true,"tags":["chat","local"],"limits":{"timeoutMs":15000,"retries":2},"owner":null},{"id":16,"name":"Tool 16","enabled":false,"tags":["chat","web"],"limits":{"timeoutMs":16000,"retries":3},"owner":null},{"id":17,"name":"Tool 17","enabled":true,"tags":["chat","local"],"limits":{"timeoutMs":17000,"retries":0},"owner":null},{"id":18,"name":"Tool 18","enabled":true,"tags":["chat","web"],"limits":{"timeoutMs":18000,"retries":1},"owner":null}]}
        ```

        An XML in one line (well formed: indented once the block closes):

        ```xml
        <?xml version="1.0" encoding="UTF-8"?><catalog xmlns="urn:kitsdemo:catalog"><book id="b1" lang="en"><title>Book 1</title><author>Author 1</author><price currency="EUR">10</price><tags><tag>chat</tag><tag>kit</tag></tags></book><book id="b2" lang="es"><title>Book 2</title><author>Author 2</author><price currency="EUR">11</price><tags><tag>chat</tag><tag>kit</tag></tags></book><book id="b3" lang="en"><title>Book 3</title><author>Author 3</author><price currency="EUR">12</price><tags><tag>chat</tag><tag>kit</tag></tags></book><book id="b4" lang="es"><title>Book 4</title><author>Author 4</author><price currency="EUR">13</price><tags><tag>chat</tag><tag>kit</tag></tags></book><book id="b5" lang="en"><title>Book 5</title><author>Author 5</author><price currency="EUR">14</price><tags><tag>chat</tag><tag>kit</tag></tags></book><book id="b6" lang="es"><title>Book 6</title><author>Author 1</author><price currency="EUR">15</price><tags><tag>chat</tag><tag>kit</tag></tags></book><book id="b7" lang="en"><title>Book 7</title><author>Author 2</author><price currency="EUR">16</price><tags><tag>chat</tag><tag>kit</tag></tags></book><book id="b8" lang="es"><title>Book 8</title><author>Author 3</author><price currency="EUR">17</price><tags><tag>chat</tag><tag>kit</tag></tags></book><book id="b9" lang="en"><title>Book 9</title><author>Author 4</author><price currency="EUR">18</price><tags><tag>chat</tag><tag>kit</tag></tags></book><book id="b10" lang="es"><title>Book 10</title><author>Author 5</author><price currency="EUR">19</price><tags><tag>chat</tag><tag>kit</tag></tags></book><book id="b11" lang="en"><title>Book 11</title><author>Author 1</author><price currency="EUR">20</price><tags><tag>chat</tag><tag>kit</tag></tags></book><book id="b12" lang="es"><title>Book 12</title><author>Author 2</author><price currency="EUR">21</price><tags><tag>chat</tag><tag>kit</tag></tags></book><book id="b13" lang="en"><title>Book 13</title><author>Author 3</author><price currency="EUR">22</price><tags><tag>chat</tag><tag>kit</tag></tags></book><book id="b14" lang="es"><title>Book 14</title><author>Author 4</author><price currency="EUR">23</price><tags><tag>chat</tag><tag>kit</tag></tags></book><!-- end --></catalog>
        ```

        A long CSS (70 lines: the block scrolls vertically with its header fixed):

        ```css
        .atc-demo-1 {
          display: flex;
          gap: 2px;
          color: var(--atc-fg);
        }
        .atc-demo-2 {
          display: flex;
          gap: 4px;
          color: var(--atc-fg);
        }
        .atc-demo-3 {
          display: flex;
          gap: 6px;
          color: var(--atc-fg);
        }
        .atc-demo-4 {
          display: flex;
          gap: 8px;
          color: var(--atc-fg);
        }
        .atc-demo-5 {
          display: flex;
          gap: 10px;
          color: var(--atc-fg);
        }
        .atc-demo-6 {
          display: flex;
          gap: 12px;
          color: var(--atc-fg);
        }
        .atc-demo-7 {
          display: flex;
          gap: 14px;
          color: var(--atc-fg);
        }
        .atc-demo-8 {
          display: flex;
          gap: 16px;
          color: var(--atc-fg);
        }
        .atc-demo-9 {
          display: flex;
          gap: 18px;
          color: var(--atc-fg);
        }
        .atc-demo-10 {
          display: flex;
          gap: 20px;
          color: var(--atc-fg);
        }
        .atc-demo-11 {
          display: flex;
          gap: 22px;
          color: var(--atc-fg);
        }
        .atc-demo-12 {
          display: flex;
          gap: 24px;
          color: var(--atc-fg);
        }
        .atc-demo-13 {
          display: flex;
          gap: 26px;
          color: var(--atc-fg);
        }
        .atc-demo-14 {
          display: flex;
          gap: 28px;
          color: var(--atc-fg);
        }
        ```

        ## Diff

        ```diff
        - const showToolCalls = false;
        + const showToolCalls = true;
        ```
        """;
}
