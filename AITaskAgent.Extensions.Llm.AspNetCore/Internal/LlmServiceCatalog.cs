using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;

namespace AITaskAgent.LLM.AspNetCore;

/// <summary>The service types of a host: the registered <see cref="ILlmService"/> instances, one per name (ignoring case).</summary>
internal sealed class LlmServiceCatalog
{
    private readonly List<ILlmService> _services = [];

    public LlmServiceCatalog(IEnumerable<ILlmService> services)
    {
        foreach (ILlmService service in services)
        {
            if (!_services.Any(s => s.Name.Equals(service.Name, StringComparison.OrdinalIgnoreCase)))
            {
                _services.Add(service);
            }
        }

        _services.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<ILlmService> Services => _services;

    public string Registered => _services.Count > 0 ? string.Join(", ", _services.Select(s => s.Name)) : "(none registered)";

    public static LlmProviderDescription DescribeOf(ILlmService service) => service.Describe() ?? LlmProviderDescription.Generic;

    /// <summary>
    /// Resolves a service type the way the framework does when it binds the configuration: exact name, else a partial name
    /// that matches exactly one service (a warning), else nothing (<paramref name="problem"/> says why).
    /// </summary>
    public ILlmService? Find(string serviceType, out string? problem, out bool partial)
    {
        problem = null;
        partial = false;
        ILlmService? exact = _services.FirstOrDefault(s => s.Name.Equals(serviceType, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            return exact;
        }

        List<ILlmService> matches = [.. _services.Where(s => s.Name.Contains(serviceType, StringComparison.OrdinalIgnoreCase))];
        if (matches.Count == 1)
        {
            partial = true;
            return matches[0];
        }

        problem = matches.Count > 1
            ? $"service type '{serviceType}' matches several registered services: {string.Join(", ", matches.Select(s => s.Name))}. Use the exact name"
            : $"service type '{serviceType}' has no registered ILlmService. Registered services: {Registered}";
        return null;
    }
}
