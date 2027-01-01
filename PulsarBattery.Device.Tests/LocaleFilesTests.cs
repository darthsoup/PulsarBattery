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

    // The tray menu runs an entry by the first letter of its text.
    [Fact]
    public void EntriesOfTheTrayMenuBeginWithDifferentLetters()
    {
        string[] entries = ["Open Pulsar Battery", "Refresh battery status", "Settings", "Exit"];

        Assert.All([English, German], texts =>
            Assert.Equal(entries.Length, texts.Where(text => entries.Contains(text.Key)).Select(text => text.Value[0]).Distinct().Count()));
    }

    // "Updating..." takes the place of the age in the tray flyout, and the button around it must not grow.
    [Fact]
    public void UpdatingIsShorterThanTheShortestAge()
    {
        Assert.All([English, German], texts =>
        {
            var byKey = texts.ToDictionary(text => text.Key, text => text.Value);
            Assert.InRange(byKey["Updating..."].Length, 1, byKey["Updated {0}"].Replace("{0}", byKey["just now"]).Length - 1);
        });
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
