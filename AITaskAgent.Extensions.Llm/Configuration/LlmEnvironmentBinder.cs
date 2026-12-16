using AITaskAgent.Configuration;
using AITaskAgent.LLM.Abstractions;
using Microsoft.Extensions.Logging;
using static AITaskAgent.Configuration.LlmServiceCollectionExtensions;

namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// The rules of an LLM environment, in one place: builds <see cref="LlmEnvironment"/> from its raw configuration and hands
/// every problem to a sink. The startup's sink throws on the first error (<see cref="ThrowOnError"/>), so it stops where it
/// always stopped and with the same message; <see cref="LlmEnvironmentValidator"/>'s sink collects them and the walk goes on.
/// </summary>
internal static class LlmEnvironmentBinder
{
    /// <summary>The startup's sink: an error is thrown as it always was; a warning is only logged by the walk itself.</summary>
    public static readonly Action<LlmEnvironmentProblem> ThrowOnError = problem =>
    {
        if (problem.IsError)
        {
            throw new InvalidOperationException(problem.Message);
        }
    };

    /// <summary>Builds <paramref name="options"/> from <paramref name="raw"/>.</summary>
    /// <param name="raw">The configuration as bound.</param>
    /// <param name="availableServices">The registered services.</param>
    /// <param name="options">The environment to fill.</param>
    /// <param name="report">Where the problems go.</param>
    /// <param name="logger">The startup's logger, for the warning it has always logged; null when validating.</param>
    /// <param name="unreadableProviders">
    /// Providers present in the configuration that the validator could not read: who uses them is not reported again.
    /// </param>
    /// <param name="unreadableRoles">Roles present in the configuration that the validator could not read (they still exist for DefaultRole).</param>
    public static void Bind(
        LlmEnvironmentRaw raw,
        IReadOnlyList<ILlmService> availableServices,
        LlmEnvironment options,
        Action<LlmEnvironmentProblem> report,
        ILogger? logger,
        IEnumerable<string>? unreadableProviders = null,
        IEnumerable<string>? unreadableRoles = null)
    {
        // Providers that exist but were not built (only possible when the sink does not throw): their users are not blamed.
        HashSet<string> failed = new(unreadableProviders ?? [], StringComparer.OrdinalIgnoreCase);

        // What the schema of each provider's service says about Inference (see LlmProviderSchemaBinder), by provider.
        var schemaOf = new Dictionary<LlmProvider, LlmProviderSchemaBinder.Resolved>();

        // Defaults of every role (RoleDefaults): above the provider's Inference, below the role's own.
        options.RoleDefaults = raw.RoleDefaults;
        var roleDefaults = raw.RoleDefaults?.Inference;

        // 1. Build Providers
        foreach (var kvp in raw.Providers)
        {
            var r = kvp.Value;
            var providerName = kvp.Key;
            var serviceType = r.ServiceType ?? providerName;
            var where = $"Providers:{providerName}";

            var service = availableServices.FirstOrDefault(s => s.Name.Equals(serviceType, StringComparison.OrdinalIgnoreCase));
            if (service == null)
            {
                // A partial name is accepted only when it names one service: taking the first of several
                // ('openai' with azure-openai and openai-responses registered) picked a vendor by registration order.
                var partial = availableServices
                    .Where(s => s.Name.Contains(serviceType, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (partial.Count > 1)
                {
                    report(LlmEnvironmentProblem.Error($"{where}:ServiceType",
                        $"LLM provider '{providerName}' requests service type '{serviceType}', which matches several " +
                        $"registered services: {string.Join(", ", partial.Select(s => s.Name))}. Use the exact name in 'ServiceType'."));
                    failed.Add(providerName);
                    continue;
                }

                service = partial.SingleOrDefault();
                if (service != null)
                {
                    logger?.LogWarning(
                        "LLM provider '{Provider}' requests service type '{ServiceType}', resolved by partial name to '{Service}'. Use the exact name.",
                        providerName, serviceType, service.Name);
                    report(LlmEnvironmentProblem.Warning($"{where}:ServiceType",
                        $"LLM provider '{providerName}' requests service type '{serviceType}', resolved by partial name to '{service.Name}'. Use the exact name."));
                }
            }

            // Never fall back to "whatever service is registered": silently sending a prompt
            // to a different vendor than the one configured is far worse than refusing to start.
            if (service == null)
            {
                var registered = availableServices.Count > 0
                    ? string.Join(", ", availableServices.Select(s => s.Name))
                    : "(none registered)";
                report(LlmEnvironmentProblem.Error(r.ServiceType != null ? $"{where}:ServiceType" : where,
                    $"LLM provider '{providerName}' requests service type '{serviceType}', but no matching " +
                    $"ILlmService is registered. Registered services: {registered}. " +
                    "Register the provider's service, or correct the 'ServiceType' value."));
                failed.Add(providerName);
                continue;
            }

            // What a provider must declare is its service's to say (ILlmService.Describe): a service that says
            // nothing is held to the generic schema, whose only required property is BaseUrl, as every provider
            // was before; one that runs a program (claude-code) needs no URL and supplies its own default.
            var resolved = LlmProviderSchemaBinder.Resolve(providerName, service, r.BaseUrl, r.ApiKey, r.ApiVersion, r.Inference, report);

            LlmProvider provider = new()
            {
                Name = providerName,
                BaseUrl = resolved.BaseUrl,
                ApiKey = resolved.ApiKey,
                ApiVersion = resolved.ApiVersion,
                Inference = r.Inference,
                Models = r.Models,
                Service = service,
                CircuitBreaker = r.CircuitBreaker
            };

            options.Providers[providerName] = provider;
            schemaOf[provider] = resolved;
        }

        // A fallback that quietly vanishes because of a typo is the worst possible outcome:
        // it only shows up as an outage when the primary provider is already failing.
        var globalFallbacks = raw.FallbackProviders
            .Select((f, i) => BuildFallback(f, options.Providers, "FallbackProviders", $"FallbackProviders:{i}", schemaOf, roleDefaults, failed, report))
            .OfType<LlmFallback>()
            .ToList();

        // FallbackProviders is documented as functional on IOptions<LlmEnvironment>.Value, so
        // the raw, unresolved settings must actually land on options, not just the resolved
        // globalFallbacks used internally to seed roles below.
        options.FallbackProviders.AddRange(raw.FallbackProviders);

        // 2. Build Roles
        foreach (var kvp in raw.Roles)
        {
            var r = kvp.Value;
            var roleName = kvp.Key;
            var where = $"Roles:{roleName}";

            // Same reasoning as above: a role pointing at a provider that does not exist is a
            // configuration bug, not something to paper over with the first provider at hand.
            if (string.IsNullOrEmpty(r.Provider))
            {
                report(LlmEnvironmentProblem.Error(where, $"LLM role '{roleName}' does not declare a Provider."));
                continue;
            }

            if (!options.Providers.TryGetValue(r.Provider, out var provider))
            {
                if (!failed.Contains(r.Provider))
                {
                    var available = options.Providers.Count > 0
                        ? string.Join(", ", options.Providers.Keys)
                        : "(none configured)";
                    report(LlmEnvironmentProblem.Error($"{where}:Provider",
                        $"LLM role '{roleName}' references provider '{r.Provider}', which is not configured. " +
                        $"Available providers: {available}."));
                }

                continue;
            }

            var complete = true;
            if (string.IsNullOrWhiteSpace(r.Model))
            {
                report(LlmEnvironmentProblem.Error(where, $"LLM role '{roleName}' does not declare a Model."));
                complete = false;
            }

            var schema = schemaOf[provider];
            var inference = LlmProviderSchemaBinder.WithRoleDefaults(roleDefaults, r.Inference, schema.InferenceKeys);
            LlmProviderSchemaBinder.RequireInference($"role '{roleName}'", where, provider.Name, schema.PendingInference, inference, report);

            var roleFallbacks = r.Fallbacks != null && r.Fallbacks.Count > 0
                ? [.. r.Fallbacks
                    .Select((f, i) => BuildFallback(f, options.Providers, $"role '{roleName}'", $"{where}:Fallbacks:{i}", schemaOf, roleDefaults, failed, report))
                    .OfType<LlmFallback>()]
                : globalFallbacks;
            if (!complete)
            {
                continue;
            }

            LlmRole role = new()
            {
                Provider = provider,
                Model = r.Model!,
                SystemPrompt = r.SystemPrompt,
                Inference = inference,
                Fallbacks = roleFallbacks
            };

            options.Roles[roleName] = role;
        }

        // This was never copied from `raw`, so a configured DefaultRole other than "default"
        // was silently ignored - options.DefaultRole stayed at its hardcoded initializer, and
        // every sample happened to name a role "default" too, so nobody noticed.
        options.DefaultRole = raw.DefaultRole;

        // Steps that name no role fall back to this one, so a missing default is a failure
        // waiting to happen at the first such step rather than at startup. The configured roles are counted, not the
        // built ones: at startup they are the same (a role that cannot be built has already thrown), and a validator
        // must not report the default role as missing because the role itself has a problem.
        var roleNames = raw.Roles.Keys.Concat(unreadableRoles ?? []).ToList();
        if (roleNames.Count > 0 && !roleNames.Contains(options.DefaultRole, StringComparer.OrdinalIgnoreCase))
        {
            report(LlmEnvironmentProblem.Error("DefaultRole",
                $"Default LLM role '{options.DefaultRole}' is not configured. " +
                $"Available roles: {string.Join(", ", roleNames)}."));
        }
    }

    /// <summary>
    /// Builds a fallback entry, reporting a provider that does not exist or a missing model; null when it cannot be built
    /// (only when the sink does not throw).
    /// </summary>
    private static LlmFallback? BuildFallback(
        FallbackProviderSettings f,
        Dictionary<string, LlmProvider> providers,
        string origin,
        string where,
        Dictionary<LlmProvider, LlmProviderSchemaBinder.Resolved> schemaOf,
        LlmInferenceSettings? roleDefaults,
        HashSet<string> failed,
        Action<LlmEnvironmentProblem> report)
    {
        if (!providers.TryGetValue(f.Provider, out var provider))
        {
            if (!failed.Contains(f.Provider))
            {
                var available = providers.Count > 0
                    ? string.Join(", ", providers.Keys)
                    : "(none configured)";
                report(LlmEnvironmentProblem.Error($"{where}:Provider",
                    $"Fallback in {origin} references provider '{f.Provider}', which is not configured. " +
                    $"Available providers: {available}."));
            }

            return null;
        }

        var complete = true;
        if (string.IsNullOrWhiteSpace(f.Model))
        {
            report(LlmEnvironmentProblem.Error(where, $"Fallback in {origin} for provider '{f.Provider}' does not declare a Model."));
            complete = false;
        }

        var schema = schemaOf[provider];
        var inference = LlmProviderSchemaBinder.WithRoleDefaults(roleDefaults, f.Inference, schema.InferenceKeys);
        LlmProviderSchemaBinder.RequireInference($"a fallback in {origin}", where, provider.Name, schema.PendingInference, inference, report);

        return complete ? new LlmFallback(f.Model, provider, inference) : null;
    }
}
