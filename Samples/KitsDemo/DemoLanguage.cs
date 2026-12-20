namespace KitsDemo;

/// <summary>The languages the demo writes its own texts in.</summary>
public enum UiLanguage
{
    /// <summary>English: the default.</summary>
    En,

    /// <summary>Spanish.</summary>
    Es,
}

/// <summary>
/// The language of a request, from its <c>Accept-Language</c> header: the client sends <c>en</c> or <c>es</c>. Only the
/// first tag counts; one that starts with <c>es</c> is Spanish, anything else (or no header) is English.
/// </summary>
public static class DemoLanguage
{
    /// <summary>The language of <paramref name="request"/>.</summary>
    public static UiLanguage Of(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Parse(request.Headers.AcceptLanguage.ToString());
    }

    /// <summary>The language of an <c>Accept-Language</c> value: Spanish when its first tag starts with <c>es</c>, else English.</summary>
    public static UiLanguage Parse(string? acceptLanguage)
    {
        string first = (acceptLanguage ?? string.Empty).Split(',', 2)[0].Split(';', 2)[0].Trim();
        return first.StartsWith("es", StringComparison.OrdinalIgnoreCase) ? UiLanguage.Es : UiLanguage.En;
    }

    /// <summary>The text of <paramref name="language"/>: <paramref name="es"/> in Spanish, <paramref name="en"/> otherwise.</summary>
    public static string Pick(this UiLanguage language, string en, string es) => language == UiLanguage.Es ? es : en;
}
