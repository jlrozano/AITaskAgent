using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Nuget;

/// <summary>
/// One NuGet source of the user's settings (<c>nuget.sources</c> of <c>settings.json</c>, architecture §20.2): a name to recognize it, a
/// local folder or an <c>https://</c> feed, and whether it is used. No credentials: authenticated feeds are not supported.
/// </summary>
public sealed class NuGetSourceEntry
{
    /// <summary>Name shown in the settings screen (unique, case-insensitive).</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Absolute folder or <c>https://…/index.json</c>.</summary>
    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    /// <summary>False = kept in the list but not used.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;
}

/// <summary>The NuGet part of <see cref="UserSettings"/>: the sources the user manages and the cache folder.</summary>
public sealed class NuGetUserSettings
{
    /// <summary>Sources, in order of preference.</summary>
    [JsonPropertyName("sources")]
    public List<NuGetSourceEntry> Sources { get; set; } = [];

    /// <summary>Private cache folder (absolute), or null = <c>&lt;data&gt;/nuget</c>.</summary>
    [JsonPropertyName("cacheDirectory")]
    public string? CacheDirectory { get; set; }
}

/// <summary>A source as the settings screen shows it, with where it comes from.</summary>
/// <param name="Name">Its name (the source itself when it has none).</param>
/// <param name="Source">Folder or URL.</param>
/// <param name="Enabled">Whether it is used.</param>
/// <param name="Origin"><c>settings</c> (editable), <c>appsettings</c> (<c>WorkflowDesigner:NuGetSources</c> or <c>--nuget-source</c>) or <c>env</c>.</param>
public sealed record NuGetSourceView(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("origin")] string Origin)
{
    /// <summary>Only the sources of the settings file can be edited from the application.</summary>
    [JsonPropertyName("editable")]
    public bool Editable => Origin == NugetUserConfig.OriginSettings;
}

/// <summary>What the cache folder holds.</summary>
/// <param name="Directory">The folder.</param>
/// <param name="Exists">False when it has not been created yet (nothing restored).</param>
/// <param name="Files">Number of files.</param>
/// <param name="Packages">Number of <c>.nupkg</c> files.</param>
/// <param name="Bytes">Total size.</param>
public sealed record NugetCacheInfo(
    [property: JsonPropertyName("directory")] string Directory,
    [property: JsonPropertyName("exists")] bool Exists,
    [property: JsonPropertyName("files")] int Files,
    [property: JsonPropertyName("packages")] int Packages,
    [property: JsonPropertyName("bytes")] long Bytes);

/// <summary>The outcome of probing one source.</summary>
/// <param name="Ok">The source answers.</param>
/// <param name="Kind"><c>folder</c> or <c>url</c>.</param>
/// <param name="Message">One line in Spanish for the screen.</param>
/// <param name="Packages">For a folder: number of <c>.nupkg</c> files in it.</param>
public sealed record NuGetSourceProbe(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("packages")] int? Packages);

/// <summary>
/// The NuGet settings the user manages from the application and the CLI reads (architecture §20.2): validation of the list, how the
/// sources are described with their origin, the cache folder precedence, and the two checks of the screen (cache size, probe of a source).
/// </summary>
public static class NugetUserConfig
{
    /// <summary>Origin of the entries of <c>settings.json</c>.</summary>
    public const string OriginSettings = "settings";

    /// <summary>Origin of the entries given by <c>WorkflowDesigner:NuGetSources</c> or <c>--nuget-source</c>.</summary>
    public const string OriginAppSettings = "appsettings";

    /// <summary>Origin of the entries of <c>WORKFLOW_DESIGNER_NUGET_SOURCES</c>.</summary>
    public const string OriginEnvironment = "env";

    /// <summary>Seconds a probe of a URL waits.</summary>
    public const int ProbeTimeoutSeconds = 5;

    /// <summary>Problems of the list the user typed (empty = valid): blanks, repeated names or sources, <c>http://</c>, credentials in a URL, relative folders.</summary>
    public static List<string> Validate(IEnumerable<NuGetSourceEntry> entries, string? cacheDirectory)
    {
        List<string> problems = [];
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> sources = new(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (NuGetSourceEntry entry in entries)
        {
            index++;
            string label = string.IsNullOrWhiteSpace(entry.Name) ? $"Origen {index}" : $"Origen «{entry.Name.Trim()}»";
            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                problems.Add($"{label}: falta el nombre.");
            }
            else if (!names.Add(entry.Name.Trim()))
            {
                problems.Add($"{label}: el nombre está repetido.");
            }

            string source = entry.Source?.Trim() ?? string.Empty;
            if (source.Length == 0)
            {
                problems.Add($"{label}: falta la carpeta o la URL.");
                continue;
            }

            if (!sources.Add(source))
            {
                problems.Add($"{label}: el origen está repetido.");
            }

            if (Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                if (uri.Scheme == Uri.UriSchemeHttp)
                {
                    problems.Add($"{label}: solo se admiten URL https:// (o una carpeta).");
                }
                else if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query))
                {
                    problems.Add($"{label}: la URL no puede llevar usuario, contraseña ni parámetros: los orígenes con autenticación no están soportados.");
                }
            }
            else if (source.Contains("://", StringComparison.Ordinal))
            {
                problems.Add($"{label}: solo se admiten URL https:// (o una carpeta).");
            }
            else if (AITaskAgent.NugetLoader.PluginFolder.IsNetworkPath(source))
            {
                // \\server\share, \\?\..., \\.\...: a feed on a network share or a device path is not a local folder (architecture §25.8).
                problems.Add($"{label}: no se admiten rutas de red (\\\\servidor\\recurso) ni de dispositivo (\\\\?\\): usa una carpeta local.");
            }
            else if (!Path.IsPathFullyQualified(source))
            {
                problems.Add($"{label}: la carpeta debe ser una ruta absoluta.");
            }
        }

        if (!string.IsNullOrWhiteSpace(cacheDirectory) && AITaskAgent.NugetLoader.PluginFolder.IsNetworkPath(cacheDirectory.Trim()))
        {
            problems.Add("La carpeta de caché no puede ser una ruta de red ni de dispositivo: usa una carpeta local.");
        }
        else if (!string.IsNullOrWhiteSpace(cacheDirectory) && !Path.IsPathFullyQualified(cacheDirectory.Trim()))
        {
            problems.Add("La carpeta de caché debe ser una ruta absoluta.");
        }

        return problems;
    }

    /// <summary>The sources with their origin, in the order they are used (host, environment, settings).</summary>
    public static List<NuGetSourceView> Describe(IEnumerable<string>? explicitSources, UserSettings? settings, string? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable(NugetSourceConfig.EnvironmentVariable);
        List<NuGetSourceView> views = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        void Add(string name, string source, bool enabled, string origin)
        {
            source = source.Trim();
            if (source.Length > 0 && seen.Add(source))
            {
                views.Add(new NuGetSourceView(string.IsNullOrWhiteSpace(name) ? source : name.Trim(), source, enabled, origin));
            }
        }

        foreach (string source in explicitSources ?? [])
        {
            Add(source, source, true, OriginAppSettings);
        }

        foreach (string source in (environment ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            Add(source, source, true, OriginEnvironment);
        }

        foreach (NuGetSourceEntry entry in settings?.AllNuGetSources() ?? [])
        {
            Add(entry.Name, entry.Source, entry.Enabled, OriginSettings);
        }

        return views;
    }

    /// <summary>
    /// The cache folder: the one the host was given (<c>WorkflowDesigner:NuGetCacheDirectory</c>, <c>--nuget-cache</c>), then the settings file's,
    /// then null (the caller uses <c>&lt;data&gt;/nuget</c>).
    /// </summary>
    public static string? ResolveCache(string? explicitCache, UserSettings? settings)
    {
        if (!string.IsNullOrWhiteSpace(explicitCache))
        {
            return Path.GetFullPath(explicitCache.Trim());
        }

        return settings?.NuGet?.CacheDirectory is { Length: > 0 } own && Path.IsPathFullyQualified(own.Trim()) ? Path.GetFullPath(own.Trim()) : null;
    }

    /// <summary>Counts what the cache folder holds (a missing folder is empty, not an error).</summary>
    public static NugetCacheInfo InspectCache(string directory)
    {
        string full = Path.GetFullPath(directory);
        if (!Directory.Exists(full))
        {
            return new NugetCacheInfo(full, false, 0, 0, 0);
        }

        int files = 0;
        int packages = 0;
        long bytes = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(full, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                files++;
                if (file.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
                {
                    packages++;
                }

                try
                {
                    bytes += new FileInfo(file).Length;
                }
                catch (IOException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return new NugetCacheInfo(full, true, files, packages, bytes);
    }

    /// <summary>
    /// Probes one source: a folder must exist (it reports how many <c>.nupkg</c> it holds); an <c>https://</c> feed gets one GET with a
    /// short timeout. Nothing is written and no credentials are sent.
    /// </summary>
    public static async Task<NuGetSourceProbe> ProbeAsync(string source, HttpMessageHandler? handler = null, CancellationToken cancellationToken = default)
    {
        source = source?.Trim() ?? string.Empty;
        if (source.Length == 0)
        {
            return new NuGetSourceProbe(false, "folder", "Falta la carpeta o la URL.", null);
        }

        if (Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query))
            {
                return new NuGetSourceProbe(false, "url", "Solo se admiten URL https:// sin usuario ni parámetros.", null);
            }

            using HttpClient client = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            client.Timeout = TimeSpan.FromSeconds(ProbeTimeoutSeconds);
            try
            {
                using HttpResponseMessage response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                return response.IsSuccessStatusCode
                    ? new NuGetSourceProbe(true, "url", $"Responde ({(int)response.StatusCode}).", null)
                    : new NuGetSourceProbe(false, "url", $"Responde con error {(int)response.StatusCode}.", null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                return new NuGetSourceProbe(false, "url", cancellationToken.IsCancellationRequested ? "Cancelado." : "No responde (sin red o URL incorrecta).", null);
            }
        }

        if (!Path.IsPathFullyQualified(source))
        {
            return new NuGetSourceProbe(false, "folder", "La carpeta debe ser una ruta absoluta.", null);
        }

        if (!Directory.Exists(source))
        {
            return new NuGetSourceProbe(false, "folder", "La carpeta no existe.", null);
        }

        int count = Directory.EnumerateFiles(source, "*.nupkg", SearchOption.AllDirectories).Take(100_000).Count();
        return new NuGetSourceProbe(true, "folder", count == 0 ? "La carpeta existe pero no tiene ningún .nupkg." : $"La carpeta existe y tiene {count} paquete(s) .nupkg.", count);
    }
}
