namespace AITaskAgent.Core.Commands;

/// <summary>A command whose behaviour is a delegate: the quickest way to add one (<c>/clear</c>, <c>/status</c>...).</summary>
public sealed class DelegateCommand : ICommand
{
    private readonly Func<CommandContext, CancellationToken, Task<CommandResult>> _execute;

    /// <summary>A command that runs <paramref name="execute"/>.</summary>
    /// <param name="name">Name without the slash.</param>
    /// <param name="description">One line for the <c>/</c> menu.</param>
    /// <param name="execute">What the command does.</param>
    /// <param name="usage">How to call it, or null.</param>
    public DelegateCommand(
        string name,
        string description,
        Func<CommandContext, CancellationToken, Task<CommandResult>> execute,
        string? usage = null)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Description = description ?? throw new ArgumentNullException(nameof(description));
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        Usage = usage;
    }

    /// <summary>A command that runs the synchronous <paramref name="execute"/>.</summary>
    public DelegateCommand(string name, string description, Func<CommandContext, CommandResult> execute, string? usage = null)
        : this(name, description, (context, _) => Task.FromResult(execute(context)), usage)
    {
        ArgumentNullException.ThrowIfNull(execute);
    }

    /// <summary>
    /// A command that runs the asynchronous <paramref name="execute"/>, which takes no cancellation token. A factory
    /// rather than a constructor: next to the synchronous constructor, a lambda that only throws would fit both.
    /// </summary>
    public static DelegateCommand FromAsync(string name, string description, Func<CommandContext, Task<CommandResult>> execute, string? usage = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return new DelegateCommand(name, description, (context, _) => execute(context), usage);
    }

    /// <inheritdoc/>
    public string Name { get; }

    /// <inheritdoc/>
    public string Description { get; }

    /// <inheritdoc/>
    public string? Usage { get; }

    /// <inheritdoc/>
    public bool UserInvocable { get; init; } = true;

    /// <inheritdoc/>
    public Task<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken = default) =>
        _execute(context, cancellationToken);
}
