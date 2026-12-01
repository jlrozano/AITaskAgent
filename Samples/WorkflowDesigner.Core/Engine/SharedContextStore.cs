using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using System.Collections.Concurrent;

namespace WorkflowDesigner.Core.Engine;

/// <summary>
/// Suspended contexts kept in the designer's memory when <c>Storage.Context</c> is <c>memory</c>: each run has its own
/// service provider, so the framework's <c>InMemoryPipelineContextStorage</c> would die with the run that suspended.
/// The contexts are kept as <see cref="PipelineContextSerializer"/> documents (the same contract as the file storage),
/// so a resumed run restores them onto a context of its own provider. Lost when the process ends.
/// </summary>
internal sealed class SharedContextStore
{
    private readonly ConcurrentDictionary<string, string> _documents = new(StringComparer.Ordinal);

    public void Save(string correlationId, string document) => _documents[correlationId] = document;

    public string? Load(string correlationId) => _documents.TryGetValue(correlationId, out string? document) ? document : null;

    public bool Contains(string correlationId) => _documents.ContainsKey(correlationId);

    public void Delete(string correlationId) => _documents.TryRemove(correlationId, out _);

    public void Clear() => _documents.Clear();
}

/// <summary>The <see cref="IPipelineContextStorage"/> of one run over the <see cref="SharedContextStore"/>.</summary>
/// <param name="store">The designer's store.</param>
/// <param name="newContext">Builds the run's fresh context a stored one is restored onto (its channel and services).</param>
internal sealed class SharedMemoryContextStorage(SharedContextStore store, Func<PipelineContext> newContext) : IPipelineContextStorage
{
    /// <exception cref="NotSupportedException">A value of the context cannot be stored (see <see cref="PipelineContextSerializer"/>).</exception>
    public Task SaveAsync(string correlationId, PipelineContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        PipelineContext keyed = context.CorrelationId == correlationId ? context : context with { CorrelationId = correlationId };
        store.Save(correlationId, PipelineContextSerializer.Serialize(keyed, indented: false));
        return Task.CompletedTask;
    }

    public Task<PipelineContext?> LoadAsync(string correlationId, CancellationToken cancellationToken)
        => Task.FromResult(store.Load(correlationId) is { } document
            ? PipelineContextSerializer.Deserialize(document, newContext())
            : null);

    public Task DeleteAsync(string correlationId, CancellationToken cancellationToken)
    {
        store.Delete(correlationId);
        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken cancellationToken)
    {
        store.Clear();
        return Task.CompletedTask;
    }
}

/// <summary>
/// Conversations kept in the designer's memory when <c>Storage.Conversation</c> is <c>memory</c> (shared by every run of
/// the process, like <see cref="SharedContextStore"/>). Unlike the framework's <c>InMemoryConversationStorage</c> it can
/// delete one (a session deleted with its conversation). Stores and returns clones. Lost when the process ends.
/// </summary>
internal sealed class SharedConversationStore : AITaskAgent.LLM.Conversation.Storage.IConversationStorage
{
    private readonly ConcurrentDictionary<string, AITaskAgent.LLM.Conversation.Context.ConversationContext> _store = new(StringComparer.Ordinal);

    public Task SaveConversationAsync(AITaskAgent.LLM.Conversation.Context.ConversationContext conversation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        _store[conversation.ConversationId] = conversation.Clone();
        return Task.CompletedTask;
    }

    public Task<AITaskAgent.LLM.Conversation.Context.ConversationContext?> GetConversationAsync(string conversationId, CancellationToken cancellationToken = default)
        => Task.FromResult(_store.TryGetValue(conversationId, out var conversation) ? conversation.Clone() : null);

    /// <summary>Forgets a conversation; false when there was none.</summary>
    public bool Delete(string conversationId) => _store.TryRemove(conversationId, out _);
}
