using System.Text.Json;
using System.Text.RegularExpressions;
using PulsarBattery.Tools;

namespace PulsarBattery.Device.Tests;

public sealed partial class LocaleFilesTests
{
    private static readonly IReadOnlyList<KeyValuePair<string, string>> English = Load("en-US");
    private static readonly IReadOnlyList<KeyValuePair<string, string>> German = Load("de-DE");

    [Fact]
    public void BothLanguagesHaveTheSameKeysOnce()
    {
        Assert.Empty(English.Select(text => text.Key).Except(German.Select(text => text.Key)));
        Assert.Empty(German.Select(text => text.Key).Except(English.Select(text => text.Key)));
        Assert.Empty(Duplicates(English));
        Assert.Empty(Duplicates(German));
    }

    [Fact]
    public void EnglishTextsAreTheirOwnKeys()
    {
        Assert.All(English, text => Assert.Equal(text.Key, text.Value));
    }

    [Fact]
    public void NoTextIsEmpty()
    {
        Assert.DoesNotContain(German, text => string.IsNullOrWhiteSpace(text.Value));
    }

    [Fact]
    public void TranslationsKeepEveryPlaceholder()
    {
        Assert.All(German, text => Assert.Equal(Placeholders(text.Key), Placeholders(text.Value)));
    }

    [Fact]
    public void GermanPercentSignsFollowANoBreakSpace()
    {
        Assert.All(German, text => Assert.DoesNotMatch(@"(?<!\u00A0)%", text.Value));
    }

    private static List<string> Placeholders(string text) =>
        PlaceholderPattern().Matches(text).Select(match => match.Value).Order(StringComparer.Ordinal).ToList();

    private static IEnumerable<string> Duplicates(IEnumerable<KeyValuePair<string, string>> texts) =>
        texts.GroupBy(text => text.Key).Where(group => group.Count() > 1).Select(group => group.Key);

    private static List<KeyValuePair<string, string>> Load(string locale)
    {
        using var stream = typeof(LocalizationService).Assembly.GetManifestResourceStream($"PulsarBattery.Strings.{locale}.json")!;
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.EnumerateObject()
            .Select(property => KeyValuePair.Create(property.Name, property.Value.GetString() ?? string.Empty))
            .ToList();
    }

    [GeneratedRegex(@"\{\d+[^}]*\}")]
    private static partial Regex PlaceholderPattern();
}
