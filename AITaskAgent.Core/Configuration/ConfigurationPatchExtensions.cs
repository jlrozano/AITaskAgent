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
        public static T? GetEx<T>(this IConfiguration configuration, string? key = null, IServiceProvider? sp = null) where T : class
        {
            IConfiguration section = string.IsNullOrEmpty(key) ? configuration : configuration.GetSection(key);

            if (section == null || ((section is IConfigurationSection sec) && !sec.Exists()))
            {
                return null;
            }

            JToken jToken = ReconstructSectionJson(section);

            // Evitar serialización si el tipo ya es correcto
            if (typeof(T) == typeof(JToken))
            {
                // Devuelves el token tal cual
                return (T)(object)jToken;
            }

            if (typeof(JToken).IsAssignableFrom(typeof(T)))
            {
                // Aquí T es JObject, JArray, JValue...
                // comprobar que el token realmente es de ese tipo
                return jToken.GetType() == typeof(T)
                ? (T)(object)jToken
                : throw new InvalidCastException(
                $"El JToken es de tipo {jToken.GetType().Name}, no puede convertirse a {typeof(T).Name}");
            }

            JsonSerializerSettings settings = new()
            {
                NullValueHandling = NullValueHandling.Ignore,
                ContractResolver = sp != null ? new DiContractResolver(sp) : null
            };

            return jToken.ToObject<T>(JsonSerializer.Create(settings));
        }
        /// <summary>
        /// Vincula la configuración a un objeto existente
        /// </summary>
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
                // Ordenar usando índices pre-parseados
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
            // Un texto solo pasa a número si el número vuelve a escribirse igual: "007", "+5" o "1,2,3"
            // se quedan como string. Antes "007" llegaba a una propiedad string como "7" y "1,2,3" como
            // "123" (los separadores de miles se aceptaban). Una propiedad numérica recibe igual el valor:
            // Newtonsoft convierte el string al enlazarla.
            // Enteros (sin punto decimal)
            if (long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long l)
                && l.ToString(CultureInfo.InvariantCulture) == s)
            {
                return l is <= int.MaxValue and >= int.MinValue ? new JValue((int)l) : new JValue(l);
            }
            // Decimales exactos (tiene punto decimal)
            if (decimal.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal m)
                && m.ToString(CultureInfo.InvariantCulture) == s)
            {
                return new JValue(m);
            }
            // Números reales (notación científica, etc.)
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                && d.ToString("R", CultureInfo.InvariantCulture) == s)
            {
                return new JValue(d);
            }

            // Fechas y TimeSpan se quedan como string: Newtonsoft los convierte al enlazar una propiedad DateTime,
            // DateTimeOffset o TimeSpan, y una propiedad string (un ApiVersion "2024-10-21") recibe el valor intacto
            // en vez de la fecha reformateada con la cultura y la zona de la máquina.
            // Todo lo demás es string (con expansión de variables de entorno)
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
    /// Extensiones para facilitar el registro en el DI con IOptions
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

            // En lugar de registrar IOptions<T> explícitamente (lo que sobrescribe el comportamiento por defecto 
            // de IOptionsManager e impide Validaciones/PostConfigure), dejamos que la inyección por 
            // defecto de .AddOptions() la resuelva, la cual automáticamente llamará a IConfigureOptions más abajo.
            // CAMBIO AQUÍ: Usamos AddSingleton en lugar de TryAddEnumerable
            services.AddSingleton<IConfigureOptions<T>>(sp =>
            {
                IConfiguration configuration = sp.GetRequiredService<IConfiguration>();
                return new ConfigureNamedOptions<T>(Options.DefaultName, options =>
                {
                    configuration.GetSection(sectionName).BindEx(options, sp);
                });
            });

            // CAMBIO AQUÍ: Usamos AddSingleton en lugar de TryAddEnumerable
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

            // CAMBIO AQUÍ: Usamos AddSingleton para mantener consistencia
            services.AddSingleton<IConfigureOptions<T>>(sp =>
                new ConfigureNamedOptions<T>(Options.DefaultName, options =>
                {
                    section.BindEx(options, sp);
                }));

            // CAMBIO AQUÍ: Usamos AddSingleton para mantener consistencia
            services.AddSingleton<IOptionsChangeTokenSource<T>>(
                new ConfigurationChangeTokenSource<T>(Options.DefaultName, section));

            return services;
        }
    }


}
