using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;

namespace UniversalVideoDownloader.App.Views.Capture;

public partial class QuickVideoTrimWindow : Window
{
    private readonly string _sourceFilePath;
    private readonly IDependencyManager _dependencyManager;
    private readonly ProcessRunner _runner;
    private readonly DispatcherTimer _playbackTimer;
    private double _durationSeconds = 10.0;
    private bool _isPlaying;
    private bool _isBusy;
    private bool _updatingSliders;

    public string? OutputFilePath { get; private set; }
    public bool ExportedAsGif { get; private set; }

    public QuickVideoTrimWindow(
        string sourceFilePath,
        IDependencyManager dependencyManager,
        ProcessRunner runner,
        bool focusGifExport = false)
    {
        InitializeComponent();
        _sourceFilePath = sourceFilePath;
        _dependencyManager = dependencyManager;
        _runner = runner;

        FileInfoText.Text = Path.GetFileName(sourceFilePath);

        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _playbackTimer.Tick += (_, _) =>
        {
            if (!_isPlaying)
                return;
            var pos = PreviewPlayer.Position.TotalSeconds;
            CurrentTimeText.Text = FormatSec(pos);
            if (pos >= EndSlider.Value)
            {
                PreviewPlayer.Position = TimeSpan.FromSeconds(StartSlider.Value);
            }
        };

        Loaded += (_, _) =>
        {
            if (File.Exists(_sourceFilePath))
            {
                PreviewPlayer.Source = new Uri(_sourceFilePath);
                PreviewPlayer.Play();
                PreviewPlayer.Pause();
            }

            if (focusGifExport)
            {
                ExportGifBtn.Style = (Style)FindResource("PrimaryButton");
                SaveTrimBtn.Style = (Style)FindResource("SecondaryButton");
            }
        };

        Closed += (_, _) =>
        {
            _playbackTimer.Stop();
            try { PreviewPlayer.Stop(); PreviewPlayer.Close(); } catch { }
        };
    }

    private void PreviewPlayer_OnMediaOpened(object sender, RoutedEventArgs e)
    {
        if (PreviewPlayer.NaturalDuration.HasTimeSpan)
        {
            _durationSeconds = Math.Max(0.2, PreviewPlayer.NaturalDuration.TimeSpan.TotalSeconds);
            _updatingSliders = true;
            StartSlider.Minimum = 0;
            StartSlider.Maximum = _durationSeconds;
            StartSlider.Value = 0;
            EndSlider.Minimum = 0;
            EndSlider.Maximum = _durationSeconds;
            EndSlider.Value = _durationSeconds;
            _updatingSliders = false;
            UpdateRangeLabels();
        }
    }

    private void PreviewPlayer_OnMediaEnded(object sender, RoutedEventArgs e)
    {
        PreviewPlayer.Position = TimeSpan.FromSeconds(StartSlider.Value);
        if (_isPlaying)
            PreviewPlayer.Play();
    }

    private void PlayPause_OnClick(object sender, RoutedEventArgs e)
    {
        if (_isPlaying)
        {
            PreviewPlayer.Pause();
            _playbackTimer.Stop();
            _isPlaying = false;
            PlayPauseGlyph.Text = "\uE768";
        }
        else
        {
            if (PreviewPlayer.Position.TotalSeconds < StartSlider.Value || PreviewPlayer.Position.TotalSeconds >= EndSlider.Value)
                PreviewPlayer.Position = TimeSpan.FromSeconds(StartSlider.Value);
            PreviewPlayer.Play();
            _playbackTimer.Start();
            _isPlaying = true;
            PlayPauseGlyph.Text = "\uE769";
        }
    }

    private void StartSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSliders || !IsLoaded)
            return;

        _updatingSliders = true;
        if (StartSlider.Value > EndSlider.Value - 0.1)
            StartSlider.Value = Math.Max(0, EndSlider.Value - 0.1);
        _updatingSliders = false;

        PreviewPlayer.Position = TimeSpan.FromSeconds(StartSlider.Value);
        CurrentTimeText.Text = FormatSec(StartSlider.Value);
        UpdateRangeLabels();
    }

    private void EndSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSliders || !IsLoaded)
            return;

        _updatingSliders = true;
        if (EndSlider.Value < StartSlider.Value + 0.1)
            EndSlider.Value = Math.Min(_durationSeconds, StartSlider.Value + 0.1);
        _updatingSliders = false;

        PreviewPlayer.Position = TimeSpan.FromSeconds(EndSlider.Value);
        CurrentTimeText.Text = FormatSec(EndSlider.Value);
        UpdateRangeLabels();
    }

    private void UpdateRangeLabels()
    {
        StartTimeText.Text = FormatSec(StartSlider.Value);
        EndTimeText.Text = FormatSec(EndSlider.Value);
        var span = Math.Max(0.1, EndSlider.Value - StartSlider.Value);
        SelectedDurationText.Text = LocalizationService.Instance.Format("Capture_QuickTrimSelectedDuration", FormatSec(span));
    }

    private async void SaveTrim_OnClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        var start = StartSlider.Value;
        var end = EndSlider.Value;
        var lossless = LosslessCheck.IsChecked == true;
        var dir = Path.GetDirectoryName(_sourceFilePath) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        var stem = Path.GetFileNameWithoutExtension(_sourceFilePath) + "_trim";
        var ext = Path.GetExtension(_sourceFilePath).TrimStart('.');
        if (string.IsNullOrWhiteSpace(ext)) ext = "mp4";
        var (outPath, _) = FilenameSanitizer.ResolveUniqueFilePath(dir, stem, ext, DuplicateFilePolicy.AutoRename);

        await RunExportAsync(async ffmpegPath =>
        {
            var args = ScreenRecordingArgumentBuilder.BuildQuickTrimArguments(_sourceFilePath, outPath, start, end, lossless);
            var res = await _runner.RunBufferedAsync(ffmpegPath, args, timeout: TimeSpan.FromMinutes(3));
            if (res.ExitCode == 0 && File.Exists(outPath) && new FileInfo(outPath).Length > 0)
            {
                OutputFilePath = outPath;
                ExportedAsGif = false;
                return true;
            }
            return false;
        });
    }

    private async void ExportGif_OnClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        var start = StartSlider.Value;
        var end = EndSlider.Value;
        var fps = 15;
        if (GifFpsCombo.SelectedItem is ComboBoxItem item && int.TryParse(item.Content?.ToString(), out var parsedFps))
            fps = parsedFps;

        var dir = Path.GetDirectoryName(_sourceFilePath) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        var stem = Path.GetFileNameWithoutExtension(_sourceFilePath) + "_clip";
        var (outPath, _) = FilenameSanitizer.ResolveUniqueFilePath(dir, stem, "gif", DuplicateFilePolicy.AutoRename);

        await RunExportAsync(async ffmpegPath =>
        {
            var needsTrim = start > 0.05 || end < _durationSeconds - 0.05;
            var sourceForGif = _sourceFilePath;
            string? tempTrim = null;

            try
            {
                if (needsTrim)
                {
                    tempTrim = Path.Combine(Path.GetTempPath(), $"d2u_giftrim_{Guid.NewGuid():N}.mp4");
                    var trimArgs = ScreenRecordingArgumentBuilder.BuildQuickTrimArguments(_sourceFilePath, tempTrim, start, end, losslessCopy: false);
                    var trimRes = await _runner.RunBufferedAsync(ffmpegPath, trimArgs, timeout: TimeSpan.FromMinutes(3));
                    if (trimRes.ExitCode != 0 || !File.Exists(tempTrim))
                        return false;
                    sourceForGif = tempTrim;
                }

                var gifArgs = ScreenRecordingArgumentBuilder.BuildGifPaletteConvertArguments(
                    sourceForGif,
                    outPath,
                    fps,
                    RecordingQualityPreset.Balanced,
                    maxWidth: 960);
                var gifRes = await _runner.RunBufferedAsync(ffmpegPath, gifArgs, timeout: TimeSpan.FromMinutes(3));
                if (gifRes.ExitCode == 0 && File.Exists(outPath) && new FileInfo(outPath).Length > 0)
                {
                    OutputFilePath = outPath;
                    ExportedAsGif = true;
                    return true;
                }
                return false;
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(tempTrim) && File.Exists(tempTrim))
                {
                    try { File.Delete(tempTrim); } catch { }
                }
            }
        });
    }

    private async Task RunExportAsync(Func<string, Task<bool>> work)
    {
        var dep = await _dependencyManager.GetStatusAsync();
        if (!dep.IsFfmpegReady || string.IsNullOrWhiteSpace(dep.FfmpegPath) || !File.Exists(dep.FfmpegPath))
        {
            StatusText.Text = LocalizationService.Instance["Error_MissingFfmpeg"];
            StatusText.Visibility = Visibility.Visible;
            return;
        }

        _isBusy = true;
        SaveTrimBtn.IsEnabled = false;
        ExportGifBtn.IsEnabled = false;
        CancelBtn.IsEnabled = false;
        StatusText.Text = LocalizationService.Instance["Capture_QuickTrimProcessing"];
        StatusText.Visibility = Visibility.Visible;

        try
        {
            if (_isPlaying)
            {
                PreviewPlayer.Pause();
                _playbackTimer.Stop();
                _isPlaying = false;
            }

            var ok = await work(dep.FfmpegPath);
            if (ok)
            {
                DialogResult = true;
                Close();
            }
            else
            {
                StatusText.Text = LocalizationService.Instance["Capture_ErrorRecordingFailed"];
            }
        }
        finally
        {
            _isBusy = false;
            SaveTrimBtn.IsEnabled = true;
            ExportGifBtn.IsEnabled = true;
            CancelBtn.IsEnabled = true;
        }
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static string FormatSec(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}";
    }
}
