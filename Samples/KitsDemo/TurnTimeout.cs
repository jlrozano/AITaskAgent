namespace KitsDemo;

/// <summary>
/// The time limit of a chat turn: configuration <c>KitsDemo:Chat:TurnTimeoutMinutes</c>, 60 by default, within 1..<see cref="Max"/>.
/// </summary>
internal static class TurnTimeout
{
    public const int Default = 60;
    public const int Max = 1440;

    public static int Clamp(double minutes) => (int)Math.Clamp(minutes, 1, Max);

    public static int Configured(IConfiguration configuration) => Clamp(configuration.GetValue<int?>("KitsDemo:Chat:TurnTimeoutMinutes") ?? Default);
}
