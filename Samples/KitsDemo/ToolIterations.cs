namespace KitsDemo;

/// <summary>
/// The tool-iteration limit of the demo's steps (the chat turn, the principal and the agents): configuration
/// <c>KitsDemo:Chat:MaxToolIterations</c>, 100 by default, within 1..<see cref="Max"/>.
/// </summary>
internal static class ToolIterations
{
    public const int Default = 100;
    public const int Max = 1000;

    public static int Clamp(double value) => (int)Math.Clamp(value, 1, Max);

    public static int Configured(IConfiguration configuration) => Clamp(configuration.GetValue<int?>("KitsDemo:Chat:MaxToolIterations") ?? Default);
}
