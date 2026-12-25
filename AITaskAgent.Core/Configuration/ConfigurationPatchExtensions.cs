using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AITaskAgent.Configuration
{
    /// <summary>Extension methods that read configuration sections as typed objects and bind them onto existing instances.</summary>
    public static partial class ConfigurationPatchExtensions
    {
        /// <summary>
        /// Reads a configuration section as <typeparamref name="T"/>, deserializing it through Newtonsoft.Json.
        /// Returns null when the section does not exist.
        /// </summary>
        /// <typeparam name="T">Type to deserialize to.</typeparam>
        /// <param name="configuration">Configuration to read from.</param>
        /// <param name="key">Section path. Null or empty reads the root.</param>
        /// <param name="sp">Service provider used to create objects through <see cref="DiContractResolver"/>, or null.</param>
        /// <returns>The deserialized value, or null when the section does not exist.</returns>
        /// <exception cref="InvalidCastException"><typeparamref name="T"/> is a <c>JToken</c> subtype other than the one the section reads as.</exception>
        public static T? GetEx<T>(this IConfiguration configuration, string? key = null, IServiceProvider? sp = null) where T : class
        {
            IConfiguration section = string.IsNullOrEmpty(key) ? configuration : configuration.GetSection(key);

            if (section == null || ((section is IConfigurationSection sec) && !sec.Exists()))
            {
                return null;
            }

            JToken jToken = ReconstructSectionJson(section);

            // No deserialization when the caller asks for the token itself
            if (typeof(T) == typeof(JToken))
            {
                // Return the token as is
                return (T)(object)jToken;
            }

            if (typeof(JToken).IsAssignableFrom(typeof(T)))
            {
                // Here T is JObject, JArray, JValue...
                // check that the token really is of that exact type
                return jToken.GetType() == typeof(T)
                ? (T)(object)jToken
                : throw new InvalidCastException(
                $"The JToken is of type {jToken.GetType().Name} and cannot be converted to {typeof(T).Name}.");
            }

            JsonSerializerSettings settings = new()
            {
                NullValueHandling = NullValueHandling.Ignore,
                ContractResolver = sp != null ? new DiContractResolver(sp) : null
            };

            return jToken.ToObject<T>(JsonSerializer.Create(settings));
        }
        /// <summary>
        /// Binds a configuration section onto an existing instance through Newtonsoft.Json (<c>Populate</c>): only the
        /// properties present in the section are written. A section with no value and no children leaves the instance untouched.
        /// </summary>
        /// <typeparam name="T">Type of the instance.</typeparam>
        /// <param name="section">Section to read.</param>
        /// <param name="instance">Instance to populate.</param>
        /// <param name="sp">Service provider used to create objects through <see cref="DiContractResolver"/>, or null.</param>
        /// <exception cref="ArgumentNullException"><paramref name="instance"/> is null.</exception>
        public static void BindEx<T>(this IConfigurationSection section, T instance, IServiceProvider? sp = null) where T : class
        {
            ArgumentNullException.ThrowIfNull(instance, nameof(instance));

            JToken jToken = ReconstructSectionJson(section);

            if (jToken.Type != JTokenType.Null)
            {

                JsonSerializer serializer = JsonSerializer.Create(new JsonSerializerSettings
                {
                    NullValueHandling = NullValueHandling.Ignore,
                    ContractResolver = sp != null ? new DiContractResolver(sp) : null
                });

                using JsonReader reader = jToken.CreateReader();
                serializer.Populate(reader, instance);

            }
        }

        /// <summary>
        /// The section as the JSON that <see cref="GetEx{T}"/> deserializes, without deserializing it. With
        /// <paramref name="expandEnvironmentVariables"/> false the <c>${NAME}</c> references stay literal (a validator
        /// that must not read the process environment).
        /// </summary>
        internal static JToken ToJsonToken(this IConfiguration configuration, bool expandEnvironmentVariables = true)
            => ReconstructSectionJson(configuration, expandEnvironmentVariables);

        private static JToken ReconstructSectionJson(IConfiguration configuration, bool expand = true)
        {
            if (configuration is IConfigurationSection section && !string.IsNullOrEmpty(section.Value))
            {
                return ParsePrimitiveOrString(section.Value, expand);
            }

            List<IConfigurationSection> children = configuration.GetChildren().ToList();

            if (children.Count == 0)
            {
                return JValue.CreateNull();
            }


            List<(IConfigurationSection Child, int? Index)> parsedKeys = new(children.Count);
            bool allNumeric = true;

            foreach (IConfigurationSection? child in children)
            {
                int? index = int.TryParse(child.Key, out int idx) ? idx : null;
                parsedKeys.Add((child, index));
                if (index == null)
                {
                    allNumeric = false;
                }
            }

            if (allNumeric)
            {
                JArray array = [];
                // Sort by the pre-parsed indices
                parsedKeys.Sort((a, b) => a.Index!.Value.CompareTo(b.Index!.Value));

                foreach ((IConfigurationSection Child, int? Index) item in parsedKeys)
                {
                    array.Add(ReconstructSectionJson(item.Child, expand));
                }
                return array;
            }
            else
            {
                JObject obj = [];
                foreach ((IConfigurationSection Child, int? Index) item in parsedKeys)
                {
                    obj[item.Child.Key] = ReconstructSectionJson(item.Child, expand);
                }
                return obj;
            }
        }

        private static JValue ParsePrimitiveOrString(string? value, bool expand = true)
        {
            if (value == null)
            {
                return JValue.CreateNull();
            }
            string s = value.Trim();
            if (s.Length == 0)
            {
                return new JValue(string.Empty);
            }

            if (bool.TryParse(s, out bool b))
            {
                return new JValue(b);
            }
            // A text becomes a number only if the number writes back to the same text: "007", "+5" or "1,2,3"
            // stay strings. Before, "007" reached a string property as "7" and "1,2,3" as "123" (thousands
            // separators were accepted). A numeric property still gets the value: Newtonsoft converts the
            // string when binding it.
            // Integers (no decimal point)
            if (long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long l)
                && l.ToString(CultureInfo.InvariantCulture) == s)
            {
                return l is <= int.MaxValue and >= int.MinValue ? new JValue((int)l) : new JValue(l);
            }
            // Exact decimals (with a decimal point)
            if (decimal.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal m)
                && m.ToString(CultureInfo.InvariantCulture) == s)
            {
                return new JValue(m);
            }
            // Real numbers (scientific notation, etc.)
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                && d.ToString("R", CultureInfo.InvariantCulture) == s)
            {
                return new JValue(d);
            }

            // Dates and TimeSpans stay strings: Newtonsoft converts them when binding a DateTime, DateTimeOffset
            // or TimeSpan property, and a string property (an ApiVersion "2024-10-21") gets the value intact
            // instead of the date reformatted with the machine's culture and time zone.
            // Everything else is a string (with ${NAME} environment variables expanded)
            return new JValue(expand ? ExpandEnvVars(value) : value);
        }

        private static string ExpandEnvVars(string value)
        {
            return string.IsNullOrEmpty(value)
                ? value
                : MyRegex().Replace(value, m =>
                Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? m.Value);
        }

        [GeneratedRegex(@"\${(\w+)}")]
        private static partial Regex MyRegex();
    }

    /// <summary>
    /// Extension methods that register <c>IOptions&lt;T&gt;</c> bound with <see cref="ConfigurationPatchExtensions.BindEx{T}"/>.
    /// </summary>
    public static class ServiceCollectionConfigurationExtensions
    {
        /// <summary>
        /// Registers <typeparamref name="T"/> options bound from the named configuration section, reloaded when the section changes.
        /// </summary>
        /// <typeparam name="T">Options type to bind.</typeparam>
        /// <param name="services">Service collection to register into.</param>
        /// <param name="sectionName">Path of the configuration section to bind.</param>
        /// <returns>The same service collection, for chaining.</returns>
        public static IServiceCollection ConfigureEx<T>(
            this IServiceCollection services, string sectionName) where T : class, new()
        {
            services.AddOptions();

            // Instead of registering IOptions<T> explicitly (which would override the default OptionsManager
            // behaviour and prevent validation/PostConfigure), AddOptions() resolves it and calls the
            // IConfigureOptions below. AddSingleton rather than TryAddEnumerable, so calling this twice
            // registers (and runs) the binding twice.
            services.AddSingleton<IConfigureOptions<T>>(sp =>
            {
                IConfiguration configuration = sp.GetRequiredService<IConfiguration>();
                return new ConfigureNamedOptions<T>(Options.DefaultName, options =>
                {
                    configuration.GetSection(sectionName).BindEx(options, sp);
                });
            });

            // AddSingleton, not TryAddEnumerable (as above).
            services.AddSingleton<IOptionsChangeTokenSource<T>>(sp =>
            {
                IConfiguration configuration = sp.GetRequiredService<IConfiguration>();
                return new ConfigurationChangeTokenSource<T>(Options.DefaultName, configuration.GetSection(sectionName));
            });

            return services;
        }

        /// <summary>
        /// Registers <typeparamref name="T"/> options bound from the given configuration section, reloaded when the section changes.
        /// </summary>
        /// <typeparam name="T">Options type to bind.</typeparam>
        /// <param name="services">Service collection to register into.</param>
        /// <param name="section">Configuration section to bind.</param>
        /// <returns>The same service collection, for chaining.</returns>
        public static IServiceCollection ConfigureEx<T>(
            this IServiceCollection services, IConfigurationSection section) where T : class, new()
        {
            services.AddOptions();

            // AddSingleton, as in the overload above.
            services.AddSingleton<IConfigureOptions<T>>(sp =>
                new ConfigureNamedOptions<T>(Options.DefaultName, options =>
                {
                    section.BindEx(options, sp);
                }));

            // AddSingleton, as in the overload above.
            services.AddSingleton<IOptionsChangeTokenSource<T>>(
                new ConfigurationChangeTokenSource<T>(Options.DefaultName, section));

            return services;
        }
    }


}
