using System.Globalization;

namespace OpenQCY_Desktop.Services;

public static class AppLanguage
{
    public const string Auto = "auto";
    public const string Portuguese = "pt-BR";
    public const string English = "en";

    public static string NormalizePreference(string? preference) => preference?.Trim().ToLowerInvariant() switch
    {
        "pt" or "pt-br" => Portuguese,
        "en" or "en-us" or "en-gb" => English,
        _ => Auto,
    };

    public static bool IsPortuguese(string? preference, CultureInfo? culture = null)
    {
        var normalized = NormalizePreference(preference);
        if (normalized == Portuguese)
        {
            return true;
        }

        if (normalized == English)
        {
            return false;
        }

        var effectiveCulture = culture ?? CultureInfo.CurrentUICulture;
        return effectiveCulture.TwoLetterISOLanguageName.Equals("pt", StringComparison.OrdinalIgnoreCase);
    }
}
