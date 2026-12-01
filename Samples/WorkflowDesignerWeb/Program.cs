using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Workspace;
using WorkflowDesignerWeb.Api;
using WorkflowDesignerWeb.Hosting;
using WorkflowDesignerWeb.Sse;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

WebSecurity.EnsureLoopbackUrls(builder.Configuration);

// The options object is filled from the built configuration (below), not from builder.Configuration: that way
// settings added after Program starts (WebApplicationFactory, tests) are honoured too. Nothing reads it before then.
var designerOptions = new WorkflowDesignerOptions();
builder.Services.AddWorkspaceHost(designerOptions);
// Created in the start-up code below, once the configuration is read; endpoints receive that instance.
WorkspaceSwitcher? switcher = null;
builder.Services.AddSingleton(_ => switcher ?? throw new InvalidOperationException("The workspace has not been opened yet."));
// Created in the start-up code below too: the user's NuGet settings screen (architecture §20.2).
NugetSettings? nugetSettings = null;
builder.Services.AddSingleton(_ => nugetSettings ?? throw new InvalidOperationException("The workspace has not been opened yet."));
builder.Services.AddSingleton(sp => new WebLimits(
    Math.Max(1, sp.GetRequiredService<IConfiguration>().GetValue("WorkflowDesigner:MaxBodyKilobytes", 2048)) * 1024,
    Math.Max(1, sp.GetRequiredService<IConfiguration>().GetValue("WorkflowDesigner:MaxPluginUploadBytes", 100L * 1024 * 1024))));
builder.WebHost.ConfigureKestrel((context, kestrel) =>
    kestrel.Limits.MaxRequestBodySize = Math.Max(1, context.Configuration.GetValue("WorkflowDesigner:MaxBodyKilobytes", 2048)) * 1024);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    options.SerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
});
builder.Services.Configure<RouteOptions>(options => options.ConstraintMap[NotApiRouteConstraint.Name] = typeof(NotApiRouteConstraint));
builder.Services.AddSingleton(sp => SseOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()));

var app = builder.Build();

var section = app.Configuration.GetSection("WorkflowDesigner");
// Workspace resolution (architecture §13.5): the explicit option > the user's last workspace > the default location outside the
// repository. A relative explicit path is resolved against the content root, not against the current directory.
var explicitWorkspace = section["Workspace"];
var explicitWorkspacePath = string.IsNullOrWhiteSpace(explicitWorkspace) ? null : Path.GetFullPath(explicitWorkspace, app.Environment.ContentRootPath);
var settingsFile = section["SettingsFile"];
var settingsStore = new UserSettingsStore(string.IsNullOrWhiteSpace(settingsFile) ? UserSettingsStore.DefaultPath() : settingsFile);
var defaultWorkspace = section["DefaultWorkspace"];
var defaultWorkspacePath = string.IsNullOrWhiteSpace(defaultWorkspace) ? WorkspaceLocations.DefaultWorkspace() : Path.GetFullPath(defaultWorkspace);
var startupSettings = settingsStore.Load();
// Assemblies the user declared as the host's (settings.json `sharedAssemblies`): once, before any package is resolved or loaded.
AITaskAgent.NugetLoader.SharedAssemblySet.Configure(startupSettings.SharedAssemblies);
var resolution = WorkspaceLocations.Resolve(explicitWorkspacePath, startupSettings, defaultWorkspacePath);
// Execution data (sessions, suspended runs, working copies, Storage of the packages): <Workspace>/data unless set; the setting
// belongs to the workspace of start-up, a workspace opened later keeps its own.
var dataDirectory = section["DataDirectory"];
var startupDataDirectory = string.IsNullOrWhiteSpace(dataDirectory) ? null : Path.GetFullPath(dataDirectory, app.Environment.ContentRootPath);
designerOptions.Workspace = resolution.Path;
designerOptions.DataDirectory = startupDataDirectory;
// Portable encryption (specification §5.4): an optional password for unattended services (it is better in the environment variable
// WORKFLOW_DESIGNER_KEY or typed in the lock dialog than in appsettings.json), and every new secret must be portable, so saving one
// with the password locked is a 423 `secrets_locked` (WorkflowDesigner:RequireMasterKeyForNewSecrets = false brings back the
// enc:v1 fallback of the user's own key, with a warning).
designerOptions.MasterKey = section["MasterKey"];
designerOptions.RequireMasterKeyForNewSecrets = section.GetValue("RequireMasterKeyForNewSecrets", true);
// NuGet sources (architecture §16.4): the ones in WorkflowDesigner:NuGetSources, WORKFLOW_DESIGNER_NUGET_SOURCES and the user's settings file;
// none = offline (only the private cache under <data>/nuget).
var explicitNugetSources = section.GetSection("NuGetSources").Get<string[]>() ?? [];
var explicitNugetCache = section["NuGetCacheDirectory"];
designerOptions.NuGetSources = WorkflowDesigner.Core.Nuget.NugetSourceConfig.Resolve(explicitNugetSources, settingsStore.Load());
designerOptions.NuGetCacheDirectory = WorkflowDesigner.Core.Nuget.NugetUserConfig.ResolveCache(explicitNugetCache, settingsStore.Load());
nugetSettings = new NugetSettings(() => app.Services.GetRequiredService<WorkspaceHost>().Options, settingsStore, explicitNugetSources, string.IsNullOrWhiteSpace(explicitNugetCache) ? null : explicitNugetCache);
// Folder plugins (architecture §25.9): WorkflowDesigner:PluginDirectories (relative to the content root) and WORKFLOW_DESIGNER_PLUGINS, besides
// <Workspace>/plugins, <Workspace>/extensions (legacy: extension.json is read as plugin.json) and <install dir>/plugins, which are always looked
// at unless WorkflowDesigner:AutoDiscoverPlugins is false. A folder found there is never loaded before the user approves it (POST /api/plugins).
designerOptions.PluginDirectories = WorkflowDesigner.Core.Plugins.PluginDirectoryConfig.Resolve(
    section.GetSection("PluginDirectories").Get<string[]>(), app.Environment.ContentRootPath);
designerOptions.AutoDiscoverPlugins = section.GetValue("AutoDiscoverPlugins", true);
// The .nupkg files of the local repository (<data>/nuget-repo): POST /api/plugins/files (the web layer has its own copy of the cap, for the early 413).
designerOptions.MaxPluginUploadBytes = Math.Max(1, section.GetValue("MaxPluginUploadBytes", 100L * 1024 * 1024));
designerOptions.MaxConcurrentRuns = section.GetValue("MaxConcurrentRuns", 1);
designerOptions.MaxRetainedRuns = section.GetValue("MaxRetainedRuns", 20);
designerOptions.MaxEventsPerRun = section.GetValue("MaxEventsPerRun", 20_000);
var runTimeoutSeconds = section.GetValue("RunTimeoutSeconds", 0);
designerOptions.RunTimeout = runTimeoutSeconds > 0 ? TimeSpan.FromSeconds(runTimeoutSeconds) : null;

// The switcher owns the open workspace: it creates and seeds it when missing, resolves the SessionManager (it follows the resumes
// and discards of session runs, which may come first: POST /runs/{id}/resume after a restart) and remembers it in the user settings.
switcher = new WorkspaceSwitcher(
    app.Services.GetRequiredService<WorkspaceHost>(), settingsStore, defaultWorkspacePath, resolution.Path, startupDataDirectory,
    app.Services.GetRequiredService<ILogger<WorkspaceSwitcher>>());
await switcher.OpenInitialAsync(resolution);

// Requests see the services of the workspace that is open at that moment.
app.UseWorkspaceServices();

// Order matters: cross-site rejection first, then body guards and error mapping, then the endpoints.
app.UseCrossSiteGuard();
app.UseApiPipeline();

var spaFiles = SpaSecurityHeaders.StaticFileOptions();
app.UseDefaultFiles();
app.UseStaticFiles(spaFiles);

app.MapCatalogEndpoints();
app.MapPackageEndpoints();
app.MapCodeEndpoints();
app.MapNugetSettingsEndpoints();
app.MapPluginEndpoints();
app.MapSecretsEndpoints();
app.MapLibraryEndpoints();
app.MapWorkflowEndpoints();
app.MapLegacyRoutes();
app.MapWorkspaceEndpoints();
app.MapRunEndpoints();
app.MapSessionEndpoints();

// Any route that is not /api serves the SPA (when wwwroot exists); an /api route never falls back to it.
app.MapFallbackToFile($"{{*path:{NotApiRouteConstraint.Name}:nonfile}}", SpaSecurityHeaders.IndexFileName, spaFiles);

app.Run();

/// <summary>Entry point marker for <c>WebApplicationFactory</c>.</summary>
public partial class Program;
