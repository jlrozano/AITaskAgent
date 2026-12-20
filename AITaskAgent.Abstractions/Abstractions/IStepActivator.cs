namespace AITaskAgent.Core.Abstractions;

/// <summary>Creates step instances for the step registry, so a host can decide how step constructors are satisfied.</summary>
public interface IStepActivator
{
    /// <summary>Creates an instance of <paramref name="stepType"/>.</summary>
    /// <param name="stepType">Concrete step type to instantiate.</param>
    /// <param name="serviceProvider">Provider to resolve constructor parameters from, or <c>null</c> when there is none.</param>
    /// <returns>The new step instance.</returns>
    object Create(Type stepType, IServiceProvider? serviceProvider);
}
