using System.Diagnostics.CodeAnalysis;

namespace AITaskAgent.Core.Commands;

/// <summary>
/// A line of the form <c>/name arguments</c>, the way a user calls a command or a skill. The name and the arguments are
/// all a host needs to look the entry up in the <c>/</c> space (<see cref="ISlashCatalog"/>) and run it.
/// </summary>
/// <remarks>
/// A name is made of lowercase letters, digits and hyphens, does not start or end with a hyphen, has no two hyphens
/// in a row and is at most <see cref="MaxNameLength"/> characters long: the rule of the Agent Skills format, shared by
/// commands so both live in the same space. The name must be followed by whitespace or the end of the text, so a path
/// (<c>/usr/bin</c>) or a capitalised word (<c>/Help</c>) is not a slash input but plain text. The arguments are
/// everything after the name, trimmed, line breaks included; the command decides how to read them.
/// </remarks>
/// <param name="Name">The entry's name, without the slash.</param>
/// <param name="Arguments">Free text after the name; empty when there is none.</param>
public sealed record SlashInput(string Name, string Arguments)
{
    /// <summary>Longest name accepted.</summary>
    public const int MaxNameLength = 64;

    /// <summary>Whether <paramref name="name"/> is a valid command or skill name (see the remarks of <see cref="SlashInput"/>).</summary>
    public static bool IsValidName([NotNullWhen(true)] string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength || name[0] == '-' || name[^1] == '-')
        {
            return false;
        }

        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            bool valid = c is >= 'a' and <= 'z' or >= '0' and <= '9' || (c == '-' && name[i - 1] != '-');
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Reads <paramref name="text"/> as a slash input. Leading whitespace is ignored. Returns false for anything that is
    /// not <c>/name</c> or <c>/name arguments</c> with a valid name: the host then treats the text as a plain message.
    /// </summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out SlashInput? input)
    {
        input = null;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        ReadOnlySpan<char> span = text.AsSpan().TrimStart();
        if (span.Length < 2 || span[0] != '/')
        {
            return false;
        }

        int end = 1;
        while (end < span.Length && !char.IsWhiteSpace(span[end]))
        {
            end++;
        }

        string name = span[1..end].ToString();
        if (!IsValidName(name))
        {
            return false;
        }

        input = new SlashInput(name, span[end..].Trim().ToString());
        return true;
    }

    /// <summary>Like <see cref="TryParse"/>, throwing when the text is not a slash input.</summary>
    /// <exception cref="FormatException">The text is not <c>/name</c> or <c>/name arguments</c> with a valid name.</exception>
    public static SlashInput Parse(string text) =>
        TryParse(text, out SlashInput? input)
            ? input
            : throw new FormatException($"'{text}' is not a slash input: expected '/name arguments' with a name of lowercase letters, digits and hyphens.");

    /// <summary>The input as the user would type it.</summary>
    public override string ToString() => Arguments.Length == 0 ? "/" + Name : $"/{Name} {Arguments}";
}
