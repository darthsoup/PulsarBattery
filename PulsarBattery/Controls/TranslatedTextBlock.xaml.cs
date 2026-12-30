using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PulsarBattery.Tools;
using System.Collections.Generic;

namespace PulsarBattery.Controls;

/// <summary>
/// A text whose English original is translated when it is set. Title and section styles make it a heading for screen readers.
/// </summary>
public sealed partial class TranslatedTextBlock : UserControl
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(TranslatedTextBlock), new PropertyMetadata(string.Empty, OnTextChanged));

    public static readonly DependencyProperty TextStyleProperty =
        DependencyProperty.Register(nameof(TextStyle), typeof(Style), typeof(TranslatedTextBlock), new PropertyMetadata(null));

    public static readonly DependencyProperty TextWrappingProperty =
        DependencyProperty.Register(nameof(TextWrapping), typeof(TextWrapping), typeof(TranslatedTextBlock), new PropertyMetadata(TextWrapping.NoWrap));

    public static readonly DependencyProperty TextAlignmentProperty =
        DependencyProperty.Register(nameof(TextAlignment), typeof(TextAlignment), typeof(TranslatedTextBlock), new PropertyMetadata(TextAlignment.Left));

    public Style? TextStyle
    {
        get => (Style?)GetValue(TextStyleProperty);
        set => SetValue(TextStyleProperty, value);
    }

    public TextWrapping TextWrapping
    {
        get => (TextWrapping)GetValue(TextWrappingProperty);
        set => SetValue(TextWrappingProperty, value);
    }

    public TextAlignment TextAlignment
    {
        get => (TextAlignment)GetValue(TextAlignmentProperty);
        set => SetValue(TextAlignmentProperty, value);
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public TranslatedTextBlock()
    {
        this.InitializeComponent();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new TranslatedTextBlockAutomationPeer(this);

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((TranslatedTextBlock)d).ApplyText((string?)e.NewValue ?? string.Empty);

    private void ApplyText(string text)
    {
        string translated = Loc.T(text);
        _textBlock.Text = translated;
        AutomationProperties.SetName(this, translated);
    }
}

/// <summary>Reads like a plain text; the default peer is a group that repeats its name in the text inside.</summary>
internal sealed partial class TranslatedTextBlockAutomationPeer(TranslatedTextBlock owner) : FrameworkElementAutomationPeer(owner)
{
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

    protected override string GetClassNameCore() => nameof(TextBlock);

    protected override IList<AutomationPeer> GetChildrenCore() => [];

    protected override AutomationHeadingLevel GetHeadingLevelCore()
    {
        var explicitLevel = AutomationProperties.GetHeadingLevel(owner);
        return explicitLevel != AutomationHeadingLevel.None ? explicitLevel
            : owner.TextStyle is not { } style ? AutomationHeadingLevel.None
            : IsResource(style, "TitleTextBlockStyle") ? AutomationHeadingLevel.Level1
            : IsResource(style, "SubtitleTextBlockStyle") || IsResource(style, "BodyStrongTextBlockStyle") ? AutomationHeadingLevel.Level2
            : AutomationHeadingLevel.None;
    }

    private static bool IsResource(Style style, string key) =>
        Application.Current.Resources.TryGetValue(key, out var resource) && ReferenceEquals(resource, style);
}
