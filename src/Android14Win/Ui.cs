using System.Text.RegularExpressions;
using System.Windows;

namespace Android14Win;

internal static class Ui
{
    public static string Language { get; private set; } = "zh-TW";
    public static string Text(string zh, string en) => Language == "en" ? en : zh;

    private static ResourceDictionary? _strings;

    public static void SetLanguage(string language)
    {
        var next = new ResourceDictionary
        {
            Source = new Uri($"/Android14Win;component/Strings/{language}.xaml", UriKind.Relative)
        };
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        dictionaries.Add(next);
        if (_strings != null) dictionaries.Remove(_strings);
        _strings = next;
        Language = language;
    }

    // External guest output and Windows exception messages may be localized.
    // Keep the detail reversible without emitting Chinese text in the log.
    public static string LogText(string text) => Regex.Replace(text,
        @"[\u2e80-\u2fff\u3000-\u303f\u3400-\u9fff\uf900-\ufaff]|[\ud840-\ud88f][\udc00-\udfff]",
        m => string.Concat(m.Value.Select(c => $"\\u{(int)c:X4}")));
}
