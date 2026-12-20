namespace AITaskAgent.Core.Commands;

/// <summary>
/// Thread-safe <see cref="ICommandRegistry"/>. Registered as a singleton by <c>AddCommands</c>; it can also be built
/// by hand for a host without a container.
/// </summary>
public sealed class CommandRegistry : ICommandRegistry
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ICommand> _commands = new(StringComparer.Ordinal);

    /// <summary>An empty registry.</summary>
    public CommandRegistry()
    {
    }

    /// <summary>A registry with <paramref name="commands"/> (a later one replaces an earlier one with the same name).</summary>
    public CommandRegistry(IEnumerable<ICommand> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        foreach (ICommand command in commands)
        {
            Register(command);
        }
    }

    /// <inheritdoc/>
    public void Register(ICommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!SlashInput.IsValidName(command.Name))
        {
            throw new ArgumentException(
                $"'{command.Name}' is not a valid command name: use lowercase letters, digits and single hyphens, " +
                $"at most {SlashInput.MaxNameLength} characters, not starting or ending with a hyphen.", nameof(command));
        }

        if (string.IsNullOrWhiteSpace(command.Description))
        {
            throw new ArgumentException($"Command '/{command.Name}' has no description; the / menu shows it.", nameof(command));
        }

        lock (_lock)
        {
            _commands[command.Name] = command;
        }
    }

    /// <inheritdoc/>
    public bool Remove(string name)
    {
        lock (_lock)
        {
            return _commands.Remove(name);
        }
    }

    /// <inheritdoc/>
    public ICommand? GetCommand(string name)
    {
        lock (_lock)
        {
            return _commands.GetValueOrDefault(name);
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<ICommand> GetAllCommands()
    {
        lock (_lock)
        {
            return [.. _commands.Values.OrderBy(c => c.Name, StringComparer.Ordinal)];
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<SlashEntry> GetSlashEntries() =>
        [.. GetAllCommands().Select(c => new SlashEntry(SlashEntryKind.Command, c.Name, c.Description, c.Usage) { UserInvocable = c.UserInvocable })];

    /// <inheritdoc/>
    public async Task<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        ICommand? command = GetCommand(context.Input.Name);
        if (command == null)
        {
            return CommandResult.NotFound(context.Input.Name);
        }

        try
        {
            return await command.ExecuteAsync(context, cancellationToken) ?? CommandResult.Success();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return CommandResult.Failure($"Command '/{command.Name}' failed: {ex.Message}", ex);
        }
    }
}
