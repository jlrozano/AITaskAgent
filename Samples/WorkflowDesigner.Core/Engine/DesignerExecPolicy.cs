using AITaskAgent.Core.Steps;

namespace WorkflowDesigner.Core.Engine;

/// <summary>
/// The designer's <see cref="IExecStepPolicy"/>, registered in every run's engine collection (defense in depth: the web host
/// also answers 403 before the run starts).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>It denies every command unless the run was started with <c>RunRequest.ExecTrusted</c> (the host checked that the
/// package is trusted; the CLI sets it because whoever launches decides).</item>
/// <item>It confines the working directory to the folders of the package's <c>FileTools</c> section: <c>RootDirectory</c> (empty =
/// the process's working directory) plus <c>AdditionalAllowedDirectories</c>. With <c>FileTools.Enabled = false</c> the package declares
/// no folders and only the process's working directory remains. A step with no working directory runs in the root; a relative one
/// is taken against it; one outside every folder is denied. Links and junctions are not resolved: this is containment of the
/// declared path, not a sandbox (the command itself can reach anything its user can).</item>
/// </list>
/// </remarks>
internal sealed class DesignerExecPolicy : IExecStepPolicy
{
    private readonly bool _trusted;
    private readonly string _root;
    private readonly IReadOnlyList<string> _allowed;

    public DesignerExecPolicy(bool trusted, FileToolsSettings fileTools)
    {
        _trusted = trusted;
        string cwd = Directory.GetCurrentDirectory();
        _root = Path.GetFullPath(fileTools.Enabled ? fileTools.Root : cwd);
        _allowed = [_root, .. (fileTools.Enabled ? fileTools.Additional : []).Select(Path.GetFullPath)];
    }

    public Task<ExecStepPolicyDecision> EvaluateAsync(ExecRequest request, CancellationToken cancellationToken)
    {
        if (!_trusted)
        {
            return Task.FromResult(ExecStepPolicyDecision.Deny("the package is not trusted for execution in this run."));
        }

        if (string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            return Task.FromResult(ExecStepPolicyDecision.AllowIn(_root));
        }

        string full;
        try
        {
            full = Path.GetFullPath(request.WorkingDirectory, _root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Task.FromResult(ExecStepPolicyDecision.Deny($"the working directory '{request.WorkingDirectory}' is not a valid path."));
        }

        return Task.FromResult(_allowed.Any(root => IsInside(full, root))
            ? ExecStepPolicyDecision.AllowIn(full)
            : ExecStepPolicyDecision.Deny(
                $"the working directory '{full}' is outside the folders the package allows (FileTools.RootDirectory and AdditionalAllowedDirectories)."));
    }

    private static bool IsInside(string path, string root)
    {
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string trimmedRoot = Path.TrimEndingDirectorySeparator(root);
        string trimmedPath = Path.TrimEndingDirectorySeparator(path);
        return string.Equals(trimmedPath, trimmedRoot, comparison)
            || trimmedPath.StartsWith(trimmedRoot + Path.DirectorySeparatorChar, comparison)
            || trimmedPath.StartsWith(trimmedRoot + Path.AltDirectorySeparatorChar, comparison);
    }
}
