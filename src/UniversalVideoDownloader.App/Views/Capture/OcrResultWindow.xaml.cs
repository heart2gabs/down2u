using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;

namespace UniversalVideoDownloader.App.Views.Capture;

public partial class OcrResultWindow : Window
{
    private readonly ShellService _shell;
    private readonly string? _qrPayload;

    public OcrResultWindow(OcrResult result, ShellService shell)
    {
        InitializeComponent();
        _shell = shell;
        _qrPayload = result.DetectedQrPayload;

        OcrTextBox.Text = result.ExtractedText ?? string.Empty;
        EngineBadgeText.Text = string.IsNullOrWhiteSpace(result.EngineUsed) ? "OCR" : result.EngineUsed;
        UpdateMeta();

        if (!string.IsNullOrWhiteSpace(_qrPayload))
        {
            QrBanner.Visibility = Visibility.Visible;
            QrPayloadText.Text = _qrPayload;
            if (Uri.TryCreate(_qrPayload, UriKind.Absolute, out var uri) &&
                (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                 uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                OpenQrLinkBtn.Visibility = Visibility.Visible;
            }
        }

        if (result.DetectedUrls is { Count: > 0 })
        {
            UrlsWrapPanel.Visibility = Visibility.Visible;
            foreach (var url in result.DetectedUrls.Take(4))
            {
                var chip = new Button
                {
                    Style = (Style)FindResource("SecondaryButton"),
                    Padding = new Thickness(10, 4, 10, 4),
                    MinHeight = 26,
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 6, 4),
                    Content = url.Length > 48 ? url[..45] + "..." : url,
                    ToolTip = url
                };
                chip.Click += (_, _) => _shell.OpenUrl(url);
                UrlsWrapPanel.Children.Add(chip);
            }
        }

        OcrTextBox.TextChanged += (_, _) => UpdateMeta();
    }

    private void UpdateMeta()
    {
        var text = OcrTextBox.Text ?? string.Empty;
        var words = text.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Length;
        MetaText.Text = LocalizationService.Instance.Format("Capture_OcrMetaSummary", words, text.Length);
    }

    private void JoinLines_OnClick(object sender, RoutedEventArgs e)
    {
        OcrTextBox.Text = OcrTextHelper.JoinLinesIntoParagraphs(OcrTextBox.Text);
        CopyText(OcrTextBox.Text);
    }

    private void CopyAll_OnClick(object sender, RoutedEventArgs e)
    {
        CopyText(OcrTextBox.Text);
        Close();
    }

    private void CopyQr_OnClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_qrPayload))
            CopyText(_qrPayload);
    }

    private void OpenQrLink_OnClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_qrPayload))
            _shell.OpenUrl(_qrPayload);
    }

    private static void CopyText(string text)
    {
        try
        {
            if (!string.IsNullOrEmpty(text))
                Clipboard.SetText(text);
        }
        catch { }
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => Close();

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }
}
