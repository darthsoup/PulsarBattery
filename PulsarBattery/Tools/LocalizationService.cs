using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace PulsarBattery.Tools;

internal static class LocalizationService
{
    private const string DefaultLocale = "en-US";

    private static Dictionary<string, string> _strings = [];

    /// <summary>Culture for decimals, weekday and month names, which must match the interface language.</summary>
    public static CultureInfo TextCulture { get; private set; } = CultureInfo.CurrentCulture;

    /// <summary>The language the interface really uses, also when it follows Windows.</summary>
    public static string Locale { get; private set; } = DefaultLocale;

    private static readonly string[] SupportedLocales = ["de-DE", DefaultLocale];

    public static void Initialize(string? languageOverride = null)
    {
        string locale = LocaleFor(languageOverride);
        _strings = LoadEmbedded(locale);
        Locale = locale;
        var textCulture = CultureInfo.GetCultureInfo(locale);
        TextCulture = CultureInfo.CurrentCulture.TwoLetterISOLanguageName == textCulture.TwoLetterISOLanguageName
            ? CultureInfo.CurrentCulture
            : textCulture;
    }

    /// <summary>The locale a language setting leads to after the next start; null follows Windows.</summary>
    public static string LocaleFor(string? language) =>
        NormalizeLocale(language) ?? ResolveLocale(CultureInfo.CurrentUICulture);

    /// <summary>Maps a language value to its canonical supported locale, or null if unsupported.</summary>
    internal static string? NormalizeLocale(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return null;

        foreach (string locale in SupportedLocales)
        {
            if (string.Equals(locale, language.Trim(), StringComparison.OrdinalIgnoreCase))
                return locale;
        }

        return null;
    }

    public static string GetString(string key)
    {
        if (_strings.TryGetValue(key, out string? value) && !string.IsNullOrEmpty(value))
            return value;

        return key;
    }

    private static string ResolveLocale(CultureInfo culture)
    {
        if (Array.Exists(SupportedLocales, l => string.Equals(l, culture.Name, StringComparison.OrdinalIgnoreCase)))
            return culture.Name;

        // Parent match (e.g. "de" → "de-DE")
        foreach (string locale in SupportedLocales)
        {
            if (locale.StartsWith(culture.TwoLetterISOLanguageName + "-", StringComparison.OrdinalIgnoreCase))
                return locale;
        }

        return DefaultLocale;
    }

    private static Dictionary<string, string> LoadEmbedded(string locale)
    {
        string resourceName = $"PulsarBattery.Strings.{locale}.json";

        try
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                Debug.WriteLine($"[Localization] Embedded resource not found: {resourceName}");
                return [];
            }

            var result = JsonSerializer.Deserialize(stream, CompactJsonContext.Default.DictionaryStringString);
            return result ?? [];
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Localization] Failed to load {resourceName}: {ex.Message}");
            return [];
        }
    }
}
