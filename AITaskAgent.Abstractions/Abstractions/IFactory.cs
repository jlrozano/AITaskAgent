namespace AITaskAgent.Core.Abstractions
{

    /// <summary>Resolves instances of <typeparamref name="T"/> by name.</summary>
    /// <typeparam name="T">The service type the factory hands out.</typeparam>
    public interface IFactory<T> where T : class
    {
        /// <summary>Returns the instance registered under <paramref name="key"/>.</summary>
        /// <param name="key">Name of the instance.</param>
        /// <returns>The instance for that name.</returns>
        T GetService(string key);
    }
}
