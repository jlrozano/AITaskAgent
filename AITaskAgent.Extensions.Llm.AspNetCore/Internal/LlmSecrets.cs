using System.Text.Json.Nodes;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using NJsonSchema;

namespace AITaskAgent.LLM.AspNetCore;

/// <summary>Masks and restores the properties whose schema says <c>x-secret</c>.</summary>
internal static class LlmSecrets
{
    public const string Mask = "********";

    internal enum OwnerKind { Provider, User, Defaults }

    /// <summary>What owns a slot: a provider, a profile or fallback (it names a provider), or the shared ProfileDefaults.</summary>
    internal sealed record Owner(OwnerKind Kind, string[] Location, JsonObject Node);

    /// <summary>A place where a secret may be: <c>Location</c> from the root of the environment, with the object that holds it.</summary>
    internal sealed record Slot(string[] Location, JsonObject Parent, string Key, Owner Owner)
    {
        public JsonNode? Value => Parent[Key];
    }

    /// <summary>Every existing secret slot of <paramref name="env"/>, by what the schema of each provider's service marks as secret.</summary>
    public static List<Slot> Slots(JsonObject env, LlmServiceCatalog catalog)
    {
        List<Slot> slots = [];
        JsonObject? providers = JsonUtil.GetObject(env, "Providers");
        Dictionary<string, List<string>> secretsOf = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> everyInferenceSecret = new(StringComparer.OrdinalIgnoreCase);

        foreach (ILlmService service in catalog.Services)
        {
            foreach (string path in SecretPathsOf(service).Where(LlmProviderSchema.IsInferencePath))
            {
                everyInferenceSecret.Add(LlmProviderSchema.KeyOf(path));
            }
        }

        foreach ((string name, JsonNode? node) in providers ?? [])
        {
            if (node is not JsonObject provider)
            {
                continue;
            }

            string type = JsonUtil.GetString(provider, "ServiceType") is { Length: > 0 } t ? t : name;
            ILlmService? service = catalog.Find(type, out _, out _);
            List<string> paths = SecretPathsOf(service);
            secretsOf[name] = paths;

            string[] loc = ["Providers", name];
            Owner owner = new(OwnerKind.Provider, loc, provider);
            foreach (string path in paths)
            {
                if (LlmProviderSchema.IsInferencePath(path))
                {
                    AddInference(slots, provider, loc, LlmProviderSchema.KeyOf(path), owner);
                }
                else
                {
                    AddKey(slots, provider, loc, path, owner);
                }
            }
        }

        void ForUser(JsonObject user, string[] loc)
        {
            if (JsonUtil.GetString(user, "Provider") is { } providerName && secretsOf.TryGetValue(providerName, out List<string>? paths))
            {
                Owner owner = new(OwnerKind.User, loc, user);
                foreach (string path in paths.Where(LlmProviderSchema.IsInferencePath))
                {
                    AddInference(slots, user, loc, LlmProviderSchema.KeyOf(path), owner);
                }
            }
        }

        void ForFallbacks(JsonNode? list, string[] loc)
        {
            if (list is not JsonArray array)
            {
                return;
            }

            for (int i = 0; i < array.Count; i++)
            {
                if (array[i] is JsonObject f)
                {
                    ForUser(f, [.. loc, i.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                }
            }
        }

        // Profiles, and the former name Roles (a file not migrated yet): a secret is masked wherever it is written.
        foreach (string section in new[] { LlmEnvironmentMigrator.ProfilesKey, LlmEnvironmentMigrator.RolesKey })
        {
            foreach ((string profileName, JsonNode? node) in JsonUtil.GetObject(env, section) ?? [])
            {
                if (node is JsonObject profile)
                {
                    ForUser(profile, [section, profileName]);
                    ForFallbacks(JsonUtil.Get(profile, "Fallbacks"), [section, profileName, "Fallbacks"]);
                }
            }
        }

        ForFallbacks(JsonUtil.Get(env, "FallbackProviders"), ["FallbackProviders"]);

        foreach (string section in new[] { LlmEnvironmentMigrator.ProfileDefaultsKey, LlmEnvironmentMigrator.RoleDefaultsKey })
        {
            if (JsonUtil.GetObject(JsonUtil.GetObject(env, section), "Inference") != null)
            {
                JsonObject defaults = JsonUtil.GetObject(env, section)!;
                Owner owner = new(OwnerKind.Defaults, [section], defaults);
                foreach (string key in everyInferenceSecret)
                {
                    AddInference(slots, defaults, [section], key, owner);
                }
            }
        }

        return slots;
    }

    /// <summary>Replaces the value of every secret slot (when it is set and not a <c>${VARIABLE}</c> reference) by <see cref="Mask"/>. Works on <paramref name="env"/> itself.</summary>
    public static void MaskAll(JsonObject env, LlmServiceCatalog catalog)
    {
        foreach (Slot slot in Slots(env, catalog))
        {
            if (JsonUtil.HasValue(slot.Value) && !JsonUtil.IsVariable(slot.Value))
            {
                slot.Parent[slot.Key] = Mask;
            }
        }
    }

    /// <summary>
    /// Puts back the stored value in every slot of <paramref name="incoming"/> that holds <see cref="Mask"/> ("keep what is stored").
    /// A mask with nothing stored under the same location (a renamed provider or profile) is an error. The stored side is
    /// read migrated (<see cref="LlmEnvironmentMigrator"/>): a file still written with <c>Roles</c> restores the secrets of a
    /// body that says <c>Profiles</c>, which is what the client sends.
    /// </summary>
    public static void Restore(JsonObject incoming, JsonObject? stored, LlmServiceCatalog catalog, List<string> errors)
    {
        if (LlmEnvironmentMigrator.IsLegacy(stored))
        {
            stored = (JsonObject)stored!.DeepClone();
            LlmEnvironmentMigrator.Migrate(stored);
        }

        foreach (Slot slot in Slots(incoming, catalog))
        {
            if (slot.Value is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.String || v.GetValue<string>() != Mask)
            {
                continue;
            }

            JsonNode? current = Navigate(stored, slot.Location);
            string? moved = MovedOwner(slot.Owner, Navigate(stored, slot.Owner.Location) as JsonObject, catalog);
            if (moved != null)
            {
                errors.Add($"{string.Join('.', slot.Location)}.{slot.Key} is masked ({Mask}, \"keep the stored value\"), but nothing is stored for it: {moved}. Enter the value again (or use a ${{VARIABLE}} reference).");
                continue;
            }

            JsonNode? value = current is JsonObject holder ? (holder.ContainsKey(slot.Key) ? holder[slot.Key] : JsonUtil.Get(holder, slot.Key)) : null;
            if (JsonUtil.HasValue(value) && !(value is JsonValue sv && sv.GetValueKind() == System.Text.Json.JsonValueKind.String && sv.GetValue<string>() == Mask))
            {
                slot.Parent[slot.Key] = value!.DeepClone();
            }
            else
            {
                errors.Add($"{string.Join('.', slot.Location)}.{slot.Key} is masked ({Mask}, \"keep the stored value\"), but nothing is stored at that place. If the provider or profile was renamed, enter the value again (or use a ${{VARIABLE}} reference).");
            }
        }
    }

    private static JsonNode? Navigate(JsonNode? root, string[] location)
    {
        JsonNode? current = root;
        foreach (string segment in location)
        {
            current = current switch
            {
                JsonObject obj => JsonUtil.Get(obj, segment),
                JsonArray arr when int.TryParse(segment, out int i) && i >= 0 && i < arr.Count => arr[i],
                _ => null
            };
        }

        return current;
    }

    /// <summary>
    /// Why the stored owner is not the incoming one: a provider whose service changed, or a profile / fallback now bound to
    /// another provider. A secret never moves to a different provider or service. Null when it is the same owner.
    /// </summary>
    private static string? MovedOwner(Owner owner, JsonObject? storedOwner, LlmServiceCatalog catalog)
    {
        if (storedOwner == null)
        {
            return null; // nothing stored at all: the caller reports the missing value
        }

        switch (owner.Kind)
        {
            case OwnerKind.Provider:
                string name = owner.Location[^1];
                string? now = ServiceNameOf(owner.Node, name, catalog);
                string? before = ServiceNameOf(storedOwner, name, catalog);
                return string.Equals(now, before, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : $"the service type of provider '{name}' changed";
            case OwnerKind.User:
                return string.Equals(JsonUtil.GetString(owner.Node, "Provider"), JsonUtil.GetString(storedOwner, "Provider"), StringComparison.Ordinal)
                    ? null
                    : "its provider changed";
            default:
                return null;
        }
    }

    private static string? ServiceNameOf(JsonObject provider, string name, LlmServiceCatalog catalog)
        => catalog.Find(JsonUtil.GetString(provider, "ServiceType") is { Length: > 0 } t ? t : name, out _, out _)?.Name;

    private static void AddInference(List<Slot> slots, JsonObject ownerNode, string[] ownerLocation, string key, Owner owner)
    {
        if (JsonUtil.GetObject(ownerNode, "Inference") is not { } inference)
        {
            return;
        }

        string[] loc = [.. ownerLocation, "Inference"];
        AddKey(slots, inference, loc, key, owner);
        if (JsonUtil.GetObject(inference, "Options") is { } options)
        {
            AddKey(slots, options, [.. loc, "Options"], key, owner);
        }
    }

    /// <summary>One slot for every key that matches ignoring case: "ApiKey" and "apiKey" side by side are both secrets.</summary>
    private static void AddKey(List<Slot> slots, JsonObject parent, string[] location, string key, Owner owner)
    {
        foreach (string actual in JsonUtil.FindKeys(parent, key))
        {
            slots.Add(new Slot(location, parent, actual, owner));
        }
    }

    /// <summary>The paths of the properties marked secret in the schema of a service (the generic schema when null).</summary>
    private static List<string> SecretPathsOf(ILlmService? service)
    {
        JsonSchema schema = service != null ? LlmServiceCatalog.DescribeOf(service).Schema : LlmProviderSchema.Generic();
        return [.. schema.Properties.Values.Where(LlmProviderSchema.IsSecret).Select(LlmProviderSchema.PathOf).OfType<string>()];
    }
}
