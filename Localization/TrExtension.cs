using System;
using Avalonia.Markup.Xaml;

namespace DiskAnalyzer.Localization;

/// <summary>
/// XAML markup extension for localized static text: <c>Text="{loc:Tr '空间分析'}"</c>.
/// The positional argument is the source-language text (also the translation key);
/// missing translations fall back to it, so partial translations degrade gracefully.
/// Optional <c>Context='plural'</c> selects a context-specific entry (key "source|context").
/// </summary>
public sealed class TrExtension : MarkupExtension
{
    public string Key { get; set; } = "";
    public string? Context { get; set; }

    public TrExtension() { }

    public TrExtension(string key)
    {
        Key = key;
    }

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.T(Key, Context);
}
