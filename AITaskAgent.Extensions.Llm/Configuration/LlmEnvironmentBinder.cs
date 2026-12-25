using System.Collections.Concurrent;
using AITaskAgent.Configuration;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Skills;
using Microsoft.Extensions.Logging;
using static AITaskAgent.Configuration.LlmServiceCollectionExtensions;

namespace AITaskAgent.LLM.Configuration;

// A legacy Roles entry is bound as a role (system prompt and skills included) and published as a profile and an agent.
#pragma warning disable AITASK001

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
    /// <param name="unreadableProfiles">
    /// Profiles present in the configuration (in the section in effect) that the validator could not read: they still
    /// exist for <c>DefaultProfile</c>.
    /// </param>
    /// <param name="resolveSkill">
    /// Looks up a skill named in a legacy <c>Roles:&lt;name&gt;:Skills</c>; null (the validator) leaves them unresolved and
    /// unchecked. A name it does not find is a warning, not an error: the agent works without that skill.
    /// </param>
    public static void Bind(
        LlmEnvironmentRaw raw,
        IReadOnlyList<ILlmService> availableServices,
        LlmEnvironment options,
        Action<LlmEnvironmentProblem> report,
        ILogger? logger,
        IEnumerable<string>? unreadableProviders = null,
        IEnumerable<string>? unreadableProfiles = null,
        Func<string, SkillDefinition?>? resolveSkill = null)
    {
        // Providers that exist but were not built (only possible when the sink does not throw): their users are not blamed.
        HashSet<string> failed = new(unreadableProviders ?? [], StringComparer.OrdinalIgnoreCase);

        // What the schema of each provider's service says about Inference (see LlmProviderSchemaBinder), by provider.
        var schemaOf = new Dictionary<LlmProvider, LlmProviderSchemaBinder.Resolved>();

        // Profiles, DefaultProfile and ProfileDefaults, or their former names (Roles, DefaultRole, RoleDefaults).
        Keys keys = ResolveKeys(raw, report, logger);

        // Defaults of every profile (ProfileDefaults): above the provider's Inference, below the profile's own.
        options.ProfileDefaults = keys.Defaults;
        var roleDefaults = keys.Defaults?.Inference;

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
                CircuitBreaker = r.CircuitBreaker,
                InferenceKeys = resolved.InferenceKeys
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
        // globalFallbacks used internally to seed the profiles below.
        options.FallbackProviders.AddRange(raw.FallbackProviders);

        // 2. Build the profiles (and, from a legacy Roles entry, its agent)
        foreach (var kvp in keys.Profiles)
        {
            var r = kvp.Value;
            var roleName = kvp.Key;
            var where = $"{keys.Section}:{roleName}";

            if (!keys.Legacy)
            {
                // A profile is a model and its settings: what it is asked to do is an agent's (a .md agent definition).
                foreach (var (field, present) in new[] { ("SystemPrompt", r.SystemPrompt != null), ("Skills", r.Skills is { Count: > 0 }) })
                {
                    if (present)
                    {
                        Warn(report, logger, $"{where}:{field}",
                            $"LLM profile '{roleName}' declares {field}, which a profile does not have (it belongs to an agent: " +
                            $"an agent definition .md, or the step); it is ignored.");
                    }
                }
            }

            // Same reasoning as above: a profile pointing at a provider that does not exist is a
            // configuration bug, not something to paper over with the first provider at hand.
            if (string.IsNullOrEmpty(r.Provider))
            {
                report(LlmEnvironmentProblem.Error(where, $"LLM profile '{roleName}' does not declare a Provider."));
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
                        $"LLM profile '{roleName}' references provider '{r.Provider}', which is not configured. " +
                        $"Available providers: {available}."));
                }

                continue;
            }

            var complete = true;
            if (string.IsNullOrWhiteSpace(r.Model))
            {
                report(LlmEnvironmentProblem.Error(where, $"LLM profile '{roleName}' does not declare a Model."));
                complete = false;
            }

            var schema = schemaOf[provider];
            var inference = LlmProviderSchemaBinder.WithProfileDefaults(roleDefaults, r.Inference, schema.InferenceKeys);
            LlmProviderSchemaBinder.RequireInference($"profile '{roleName}'", where, provider.Name, schema.PendingInference, inference, report);

            var roleFallbacks = r.Fallbacks != null && r.Fallbacks.Count > 0
                ? [.. r.Fallbacks
                    .Select((f, i) => BuildFallback(f, options.Providers, $"profile '{roleName}'", $"{where}:Fallbacks:{i}", schemaOf, roleDefaults, failed, report))
                    .OfType<LlmFallback>()]
                : globalFallbacks;
            if (!complete)
            {
                continue;
            }

            LlmProfile profile = new()
            {
                Name = roleName,
                Provider = provider,
                Model = r.Model!,
                Inference = inference,
                Fallbacks = [.. roleFallbacks]
            };
            options.Profiles[roleName] = profile;

            if (keys.Legacy)
            {
                // A legacy role is also an agent without a name on its profile, with the role's system prompt and skills.
                options.Agents[roleName] = new LlmAgent
                {
                    Profile = profile,
                    SystemPrompt = r.SystemPrompt,
                    Skills = [.. ResolveSkills(roleName, where, r.Skills, resolveSkill, report, logger) ?? []]
                };
            }
        }

        // This was never copied from `raw`, so a configured default other than "default"
        // was silently ignored - options.DefaultProfile stayed at its hardcoded initializer, and
        // every sample happened to name a profile "default" too, so nobody noticed.
        options.DefaultProfile = keys.DefaultProfile;

        // Steps that name no profile fall back to this one, so a missing default is a failure
        // waiting to happen at the first such step rather than at startup. The configured profiles are counted, not the
        // built ones: at startup they are the same (a profile that cannot be built has already thrown), and a validator
        // must not report the default profile as missing because the profile itself has a problem.
        var roleNames = keys.Profiles.Keys.Concat(unreadableProfiles ?? []).ToList();
        if (roleNames.Count > 0 && !roleNames.Contains(options.DefaultProfile, StringComparer.OrdinalIgnoreCase))
        {
            report(LlmEnvironmentProblem.Error(keys.DefaultPath,
                $"Default LLM profile '{options.DefaultProfile}' is not configured. " +
                $"Available profiles: {string.Join(", ", roleNames)}."));
        }
    }

    /// <summary>
    /// The keys in effect: <c>Profiles</c>, <c>DefaultProfile</c> and <c>ProfileDefaults</c>, or their former names
    /// (<c>Roles</c>, <c>DefaultRole</c>, <c>RoleDefaults</c>), read until 1.0 with a warning. When both names of a key are
    /// present the new one wins, and the former is ignored with a warning.
    /// </summary>
    internal static Keys ResolveKeys(LlmEnvironmentRaw raw, Action<LlmEnvironmentProblem> report, ILogger? logger)
    {
        bool legacy = raw.Profiles == null && raw.Roles != null;
        Alias(raw.Profiles != null, raw.Roles != null, LlmEnvironmentMigrator.ProfilesKey, LlmEnvironmentMigrator.RolesKey, report, logger);
        Alias(raw.DefaultProfile != null, raw.DefaultRole != null, LlmEnvironmentMigrator.DefaultProfileKey, LlmEnvironmentMigrator.DefaultRoleKey, report, logger);
        Alias(raw.ProfileDefaults != null, raw.RoleDefaults != null, LlmEnvironmentMigrator.ProfileDefaultsKey, LlmEnvironmentMigrator.RoleDefaultsKey, report, logger);

        Dictionary<string, LlmProfileRaw> profiles = new(raw.Profiles ?? raw.Roles ?? [], StringComparer.OrdinalIgnoreCase);
        bool defaultIsLegacy = raw.DefaultProfile == null && raw.DefaultRole != null;
        return new Keys(
            profiles,
            legacy,
            legacy ? LlmEnvironmentMigrator.RolesKey : LlmEnvironmentMigrator.ProfilesKey,
            raw.DefaultProfile ?? raw.DefaultRole ?? "default",
            defaultIsLegacy ? LlmEnvironmentMigrator.DefaultRoleKey : LlmEnvironmentMigrator.DefaultProfileKey,
            raw.ProfileDefaults ?? raw.RoleDefaults);
    }

    /// <summary>The keys in effect (see <see cref="ResolveKeys"/>).</summary>
    /// <param name="Profiles">The entries in effect, by name.</param>
    /// <param name="Legacy">Whether they come from <c>Roles</c> (system prompt and skills honoured as an agent).</param>
    /// <param name="Section">The key they come from, for the paths of the problems.</param>
    /// <param name="DefaultProfile">The default profile's name.</param>
    /// <param name="DefaultPath">The key it comes from.</param>
    /// <param name="Defaults">The profile defaults, or null.</param>
    internal sealed record Keys(
        Dictionary<string, LlmProfileRaw> Profiles,
        bool Legacy,
        string Section,
        string DefaultProfile,
        string DefaultPath,
        LlmProfileDefaults? Defaults);

    private static void Alias(bool current, bool former, string currentKey, string formerKey, Action<LlmEnvironmentProblem> report, ILogger? logger)
    {
        if (former && current)
        {
            Warn(report, logger, formerKey,
                $"The LLM configuration has both '{currentKey}' and '{formerKey}' (its former name): '{currentKey}' is used and " +
                $"'{formerKey}' is ignored. Remove '{formerKey}'.");
        }
        else if (former)
        {
            Warn(report, logger, formerKey,
                $"'{formerKey}' in the LLM configuration is the former name of '{currentKey}': it is read as such until 1.0. " +
                $"Rename it (LlmEnvironmentMigrator.Migrate does it, and so does saving through the configuration API).");
        }
    }

    // Warnings already logged in this process: a configuration bound again (IOptionsMonitor, IOptionsSnapshot) logs each once.
    private static readonly ConcurrentDictionary<string, byte> Logged = new(StringComparer.Ordinal);

    /// <summary>Reports a warning (always) and logs it (once per process and message).</summary>
    private static void Warn(Action<LlmEnvironmentProblem> report, ILogger? logger, string path, string message)
    {
        if (logger != null && Logged.TryAdd(message, 0))
        {
            logger.LogWarning("{Message}", message);
        }

        report(LlmEnvironmentProblem.Warning(path, message));
    }

    /// <summary>The skills a legacy role names, those that resolve; null when it names none or there is nothing to resolve them with.</summary>
    private static List<SkillDefinition>? ResolveSkills(
        string roleName,
        string where,
        List<string>? names,
        Func<string, SkillDefinition?>? resolveSkill,
        Action<LlmEnvironmentProblem> report,
        ILogger? logger)
    {
        if (names is not { Count: > 0 } || resolveSkill == null)
        {
            return null;
        }

        List<SkillDefinition> skills = [];
        foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()))
        {
            if (resolveSkill(name) is { } skill)
            {
                skills.Add(skill);
                continue;
            }

            var message = $"LLM role '{roleName}' (legacy Roles key) declares skill '{name}', which is not registered (register skills with " +
                          "services.AddSkills / AddSkillsFromDirectory); its agent works without it.";
            logger?.LogWarning("{Message}", message);
            report(LlmEnvironmentProblem.Warning($"{where}:Skills", message));
        }

        return skills.Count > 0 ? skills : null;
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
        var inference = LlmProviderSchemaBinder.WithProfileDefaults(roleDefaults, f.Inference, schema.InferenceKeys);
        LlmProviderSchemaBinder.RequireInference($"a fallback in {origin}", where, provider.Name, schema.PendingInference, inference, report);

        return complete ? new LlmFallback(f.Model, provider, inference) : null;
    }
}
