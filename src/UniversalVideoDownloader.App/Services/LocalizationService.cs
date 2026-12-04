using System.ComponentModel;
using System.Windows;

namespace UniversalVideoDownloader.App.Services;

public sealed class LocalizationService : INotifyPropertyChanged
{
    public static LocalizationService Instance { get; } = new();

    private ResourceDictionary? _currentLangDict;
    public string CurrentLanguage { get; private set; } = "pt-BR";

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<string>? LanguageChanged;

    public string this[string key] => GetString(key);

    public void SetLanguage(string languageCode)
    {
        var normalized = languageCode switch
        {
            "en-US" => "en-US",
            "es-ES" => "es-ES",
            _ => "pt-BR"
        };

        var uri = new Uri($"Resources/Localization/Strings.{normalized}.xaml", UriKind.Relative);
        var dict = new ResourceDictionary { Source = uri };

        var merged = Application.Current.Resources.MergedDictionaries;
        if (_currentLangDict is not null)
        {
            merged.Remove(_currentLangDict);
        }
        else
        {
            var existingLang = merged.FirstOrDefault(d =>
                d.Source is not null &&
                d.Source.OriginalString.Contains("Resources/Localization/Strings.", StringComparison.OrdinalIgnoreCase));
            if (existingLang is not null)
                merged.Remove(existingLang);
        }

        merged.Add(dict);
        _currentLangDict = dict;
        CurrentLanguage = normalized;

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        LanguageChanged?.Invoke(this, normalized);
    }

    public string GetString(string key)
    {
        if (_currentLangDict is not null && _currentLangDict.Contains(key) && _currentLangDict[key] is string s)
            return s;

        if (Application.Current?.TryFindResource(key) is string found)
            return found;

        return key;
    }

    public string Format(string key, params object[] args)
    {
        var template = GetString(key);
        try
        {
            return string.Format(template, args);
        }
        catch
        {
            return template;
        }
    }
}
