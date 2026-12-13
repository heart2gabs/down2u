using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;

namespace UniversalVideoDownloader.Infrastructure.Capture;

/// <summary>
/// Native screen recorder piping live BGRA frames directly into local <c>FFmpeg</c> under
/// <see cref="WindowsJobObject"/> (zero orphan processes), supporting <c>MP4</c>, <c>WebM</c>, and
/// palette-optimized <c>GIF</c>, hardware acceleration (NVENC/AMF/QSV) with automatic CPU fallback,
/// synchronized WASAPI system+mic audio, pause/resume, click highlights, dropped-frame tracking,
/// and continuous free-disk-space protection.
/// </summary>
public sealed class ScreenRecorderService : IScreenRecorderService
{
    private readonly IDependencyManager _dependencyManager;
    private readonly IHardwareAccelerationDetector _hwDetector;
    private readonly IScreenCaptureService _screenCapture;
    private readonly WasapiAudioCaptureService _wasapiAudio;
    private readonly ProcessRunner _runner;
    private readonly IDiagnosticsLogger _logger;
    private readonly WindowsJobObject _recorderJobObject = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private CancellationTokenSource? _sessionCts;
    private Process? _ffmpegProcess;
    private WasapiAudioCaptureService.WasapiAudioRecordingSession? _audioSession;
    private Task? _captureLoopTask;
    private Task? _pipeWriterTask;
    private Task? _stderrReaderTask;
    private Task? _telemetryLoopTask;

    private ScreenRecordingRequest? _activeRequest;
    private CaptureRegion _activeRegion = new(0, 0, 0, 0);
    private int _activeFps;
    private string? _ffmpegPath;
    private string? _tempVideoPath;
    private string? _tempAudioPath;
    private string? _finalOutputPath;
    private bool _usedHardwareEncoder;
    private bool _usedCpuFallback;
    private volatile bool _stoppedByLowDisk;
    private volatile bool _isPaused;
    private volatile bool _isCancelled;
    private long _capturedFrames;
    private long _droppedFrames;
    private readonly Stopwatch _activeClock = new();
    private readonly StringBuilder _ffmpegStderr = new();
    private bool _disposed;

    private readonly List<ClickHighlightPulse> _clickPulses = [];
    private bool _prevLeftDown;
    private bool _prevRightDown;

    private sealed class ClickHighlightPulse
    {
        public int RelX { get; init; }
        public int RelY { get; init; }
        public bool IsRightClick { get; init; }
        public long CreatedMs { get; init; }
    }

    public event EventHandler<ScreenRecordingTelemetry>? TelemetryUpdated;
    public RecordingState CurrentState { get; private set; } = RecordingState.Idle;

    public ScreenRecorderService(
        IDependencyManager dependencyManager,
        IHardwareAccelerationDetector hwDetector,
        IScreenCaptureService screenCapture,
        WasapiAudioCaptureService wasapiAudio,
        ProcessRunner runner,
        IDiagnosticsLogger logger)
    {
        _dependencyManager = dependencyManager;
        _hwDetector = hwDetector;
        _screenCapture = screenCapture;
        _wasapiAudio = wasapiAudio;
        _runner = runner;
        _logger = logger;
    }

    public async Task<bool> Is120FpsSupportedAsync(MonitorInfo? targetMonitor, CancellationToken cancellationToken = default)
    {
        try
        {
            var dep = await _dependencyManager.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            if (!dep.IsFfmpegReady || string.IsNullOrWhiteSpace(dep.FfmpegPath))
                return false;

            var hw = await _hwDetector.DetectAsync(dep.FfmpegPath, cancellationToken).ConfigureAwait(false);
            var monitor = targetMonitor ?? _screenCapture.GetMonitors().FirstOrDefault(m => m.IsPrimary);
            return ScreenRecordingArgumentBuilder.CanEnable120Fps(monitor, hw, RecordingOutputFormat.Mp4);
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> StartAsync(ScreenRecordingRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (CurrentState != RecordingState.Idle)
                return false;

            var dep = await _dependencyManager.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            if (!dep.IsFfmpegReady || string.IsNullOrWhiteSpace(dep.FfmpegPath) || !File.Exists(dep.FfmpegPath))
            {
                _logger.Warn("Capture.Recorder", "FFmpeg is not ready for screen recording.");
                return false;
            }

            var virtualBounds = _screenCapture.GetVirtualDesktopBounds();
            var region = request.Region.Normalize().Intersect(virtualBounds).EnsureEvenDimensions();
            if (region.Width < 16 || region.Height < 16)
                return false;

            var outDir = string.IsNullOrWhiteSpace(request.OutputDirectory)
                ? AppSettings.GetDefaultCapturesFolder()
                : Path.GetFullPath(request.OutputDirectory);
            Directory.CreateDirectory(outDir);

            // Check initial free disk space before starting
            var freeSpace = StorageMaintenanceService.GetDriveFreeSpace(outDir);
            if (freeSpace is not null && ScreenRecordingArgumentBuilder.ShouldStopForLowDiskSpace(freeSpace.AvailableBytes, request.MinFreeDiskBytes))
            {
                _logger.Warn("Capture.Recorder", $"Insufficient free disk space ({freeSpace.AvailableBytes} bytes) to start recording.");
                return false;
            }

            var hwCaps = await _hwDetector.DetectAsync(dep.FfmpegPath, cancellationToken).ConfigureAwait(false);
            var monitors = _screenCapture.GetMonitors();
            var targetMonitor = CaptureCoordinateHelper.FindMonitorAtPhysicalPoint(
                monitors,
                region.X + region.Width / 2,
                region.Y + region.Height / 2);

            var allow120 = ScreenRecordingArgumentBuilder.CanEnable120Fps(targetMonitor, hwCaps, request.Format);
            var effectiveFps = ScreenRecordingArgumentBuilder.NormalizeFps(request.Fps, allow120);

            var kind = request.Format == RecordingOutputFormat.Gif ? CaptureKind.ScreenGif : CaptureKind.ScreenRecording;
            var baseName = CaptureFilenameHelper.BuildCaptureBaseName(
                request.FileNameTemplate,
                kind,
                region.Width,
                region.Height);
            var ext = CaptureFilenameHelper.GetRecordingExtension(request.Format);
            var (finalPath, _) = FilenameSanitizer.ResolveUniqueFilePath(outDir, baseName, ext, request.DuplicatePolicy);

            var needsAudioMux = request.Format != RecordingOutputFormat.Gif &&
                                (request.SystemAudioEnabled || request.MicrophoneEnabled);
            var needsGifPass = request.Format == RecordingOutputFormat.Gif;

            var sessionId = Guid.NewGuid().ToString("N")[..10];
            var videoTargetPath = (needsAudioMux || needsGifPass)
                ? Path.Combine(outDir, $".d2u_rec_{sessionId}.{(request.Format == RecordingOutputFormat.WebM ? "webm" : "mp4")}")
                : finalPath;
            var audioPcmPath = needsAudioMux
                ? Path.Combine(outDir, $".d2u_rec_{sessionId}.pcm")
                : null;

            _activeRequest = request;
            _activeRegion = region;
            _activeFps = effectiveFps;
            _ffmpegPath = dep.FfmpegPath;
            _tempVideoPath = videoTargetPath;
            _tempAudioPath = audioPcmPath;
            _finalOutputPath = finalPath;
            _usedHardwareEncoder = false;
            _usedCpuFallback = false;
            _stoppedByLowDisk = false;
            _isPaused = false;
            _isCancelled = false;
            _capturedFrames = 0;
            _droppedFrames = 0;
            _clickPulses.Clear();
            _ffmpegStderr.Clear();
            _activeClock.Reset();

            var (_, isHw) = ScreenRecordingArgumentBuilder.ResolveVideoEncoder(
                request.Format,
                request.VideoCodec,
                request.HardwareAcceleration,
                hwCaps,
                forceCpuFallback: false);

            var startedProcess = StartFfmpegPipeProcess(
                dep.FfmpegPath,
                region.Width,
                region.Height,
                effectiveFps,
                request,
                hwCaps,
                videoTargetPath,
                forceCpuFallback: false);

            if (startedProcess is not null)
            {
                _usedHardwareEncoder = isHw;
            }
            else if (isHw)
            {
                // Transparent GPU -> CPU fallback
                _logger.Warn("Capture.Recorder", "Hardware video encoder failed to start; falling back to CPU libx264.");
                startedProcess = StartFfmpegPipeProcess(
                    dep.FfmpegPath,
                    region.Width,
                    region.Height,
                    effectiveFps,
                    request,
                    hwCaps,
                    videoTargetPath,
                    forceCpuFallback: true);
                _usedHardwareEncoder = false;
                _usedCpuFallback = startedProcess is not null;
            }

            if (startedProcess is null)
            {
                CleanupTempFiles();
                return false;
            }

            _ffmpegProcess = startedProcess;
            _sessionCts = new CancellationTokenSource();
            var token = _sessionCts.Token;

            _stderrReaderTask = Task.Run(async () =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        var line = await startedProcess.StandardError.ReadLineAsync(token).ConfigureAwait(false);
                        if (line is null)
                            break;
                        lock (_ffmpegStderr)
                        {
                            if (_ffmpegStderr.Length < 16384)
                                _ffmpegStderr.AppendLine(line);
                        }
                    }
                }
                catch
                {
                    // Expected on shutdown
                }
            }, CancellationToken.None);

            // Brief startup probe: verify hardware encoder didn't immediately crash on init
            await Task.Delay(120, cancellationToken).ConfigureAwait(false);
            if (startedProcess.HasExited && _usedHardwareEncoder)
            {
                _logger.Warn("Capture.Recorder", $"Hardware encoder exited immediately (code={startedProcess.ExitCode}); retrying on CPU.");
                try { startedProcess.Dispose(); } catch { }
                _ffmpegStderr.Clear();
                var cpuProc = StartFfmpegPipeProcess(
                    dep.FfmpegPath,
                    region.Width,
                    region.Height,
                    effectiveFps,
                    request,
                    hwCaps,
                    videoTargetPath,
                    forceCpuFallback: true);
                if (cpuProc is null)
                {
                    CleanupTempFiles();
                    return false;
                }

                _ffmpegProcess = cpuProc;
                _usedHardwareEncoder = false;
                _usedCpuFallback = true;
                _stderrReaderTask = Task.Run(async () =>
                {
                    try
                    {
                        while (!token.IsCancellationRequested)
                        {
                            var line = await cpuProc.StandardError.ReadLineAsync(token).ConfigureAwait(false);
                            if (line is null) break;
                            lock (_ffmpegStderr)
                            {
                                if (_ffmpegStderr.Length < 16384) _ffmpegStderr.AppendLine(line);
                            }
                        }
                    }
                    catch { }
                }, CancellationToken.None);
            }

            _activeClock.Start();

            if (needsAudioMux && !string.IsNullOrWhiteSpace(audioPcmPath))
            {
                _audioSession = _wasapiAudio.StartSession(
                    audioPcmPath,
                    request.SystemAudioEnabled,
                    request.SystemAudioDeviceId,
                    request.SystemAudioVolume,
                    request.MicrophoneEnabled,
                    request.MicrophoneDeviceId,
                    request.MicrophoneVolume,
                    getActiveElapsedSeconds: () => _activeClock.Elapsed.TotalSeconds,
                    isPaused: () => _isPaused);
            }

            var frameChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4)
            {
                SingleWriter = true,
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait
            });

            CurrentState = RecordingState.Recording;
            EmitTelemetry();

            _pipeWriterTask = Task.Run(() => RunPipeWriterLoopAsync(_ffmpegProcess, frameChannel.Reader, token), CancellationToken.None);
            _captureLoopTask = Task.Run(() => RunFrameCaptureLoop(frameChannel.Writer, region, effectiveFps, request, token), CancellationToken.None);
            _telemetryLoopTask = Task.Run(() => RunTelemetryAndDiskGuardLoopAsync(outDir, request.MinFreeDiskBytes, token), CancellationToken.None);

            _logger.Info("Capture.Recorder", $"Started recording {region.Width}x{region.Height}@{effectiveFps}fps ({request.Format}, hw={_usedHardwareEncoder}, audio={needsAudioMux}).");
            return true;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void Pause()
    {
        if (CurrentState != RecordingState.Recording)
            return;
        _isPaused = true;
        _activeClock.Stop();
        CurrentState = RecordingState.Paused;
        EmitTelemetry();
    }

    public void Resume()
    {
        if (CurrentState != RecordingState.Paused)
            return;
        _isPaused = false;
        _activeClock.Start();
        CurrentState = RecordingState.Recording;
        EmitTelemetry();
    }

    public void SetSystemAudioMuted(bool muted) => _audioSession?.SetSystemAudioMuted(muted);
    public void SetMicrophoneMuted(bool muted) => _audioSession?.SetMicrophoneMuted(muted);

    public Task<ScreenRecordingResult> StopAsync() => FinishSessionAsync(cancelled: false);
    public Task<ScreenRecordingResult> CancelAsync() => FinishSessionAsync(cancelled: true);

    private async Task<ScreenRecordingResult> FinishSessionAsync(bool cancelled)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (CurrentState == RecordingState.Idle)
                return new ScreenRecordingResult(false, WasCancelled: cancelled);

            _isCancelled = cancelled;
            CurrentState = RecordingState.Finalizing;
            EmitTelemetry();

            _activeClock.Stop();
            try { _sessionCts?.Cancel(); } catch { }

            if (cancelled)
            {
                KillFfmpegProcess();
            }

            if (_captureLoopTask is not null)
            {
                try { await _captureLoopTask.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false); } catch { }
            }

            if (_pipeWriterTask is not null)
            {
                try { await _pipeWriterTask.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false); } catch { }
            }

            if (_telemetryLoopTask is not null)
            {
                try { await _telemetryLoopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            }

            _audioSession?.StopAndFlush();
            _audioSession?.Dispose();
            _audioSession = null;

            if (_ffmpegProcess is not null)
            {
                try
                {
                    if (!cancelled)
                    {
                        try { _ffmpegProcess.StandardInput.Close(); } catch { }
                        await _ffmpegProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                    }
                    else
                    {
                        KillFfmpegProcess();
                    }
                }
                catch
                {
                    KillFfmpegProcess();
                }
                finally
                {
                    try { _ffmpegProcess.Dispose(); } catch { }
                    _ffmpegProcess = null;
                }
            }

            if (_stderrReaderTask is not null)
            {
                try { await _stderrReaderTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            }

            var req = _activeRequest;
            var durationSec = _activeClock.Elapsed.TotalSeconds;
            var finalPath = _finalOutputPath;
            var tempVideo = _tempVideoPath;
            var tempAudio = _tempAudioPath;
            var ffmpegPath = _ffmpegPath;

            if (cancelled || req is null || string.IsNullOrWhiteSpace(finalPath) || string.IsNullOrWhiteSpace(tempVideo))
            {
                CleanupTempFiles();
                ResetSessionState();
                return new ScreenRecordingResult(false, WasCancelled: true);
            }

            if (!File.Exists(tempVideo) || new FileInfo(tempVideo).Length == 0)
            {
                var errDetails = _ffmpegStderr.ToString().Trim();
                CleanupTempFiles();
                ResetSessionState();
                return new ScreenRecordingResult(
                    false,
                    ErrorResourceKey: "Capture_ErrorRecordingFailed",
                    TechnicalDetails: errDetails);
            }

            // Finalize post-steps: GIF palette conversion or lossless A/V mux
            var postOk = true;
            string? postErr = null;

            if (req.Format == RecordingOutputFormat.Gif && !string.IsNullOrWhiteSpace(ffmpegPath))
            {
                var gifArgs = ScreenRecordingArgumentBuilder.BuildGifPaletteConvertArguments(
                    tempVideo,
                    finalPath,
                    _activeFps,
                    req.QualityPreset,
                    req.MaxWidth);
                var res = await _runner.RunBufferedAsync(ffmpegPath, gifArgs, timeout: TimeSpan.FromMinutes(3)).ConfigureAwait(false);
                if (res.ExitCode != 0 || !File.Exists(finalPath))
                {
                    postOk = false;
                    postErr = res.StandardError;
                }
            }
            else if (!string.IsNullOrWhiteSpace(tempAudio) &&
                     File.Exists(tempAudio) &&
                     new FileInfo(tempAudio).Length > 0 &&
                     !string.IsNullOrWhiteSpace(ffmpegPath))
            {
                var muxArgs = ScreenRecordingArgumentBuilder.BuildAudioMuxArguments(
                    tempVideo,
                    tempAudio,
                    req.Format,
                    finalPath);
                var res = await _runner.RunBufferedAsync(ffmpegPath, muxArgs, timeout: TimeSpan.FromMinutes(3)).ConfigureAwait(false);
                if (res.ExitCode != 0 || !File.Exists(finalPath))
                {
                    // Fallback: keep valid video-only file so user never loses their recording!
                    _logger.Warn("Capture.Recorder", $"Audio mux failed (exit={res.ExitCode}); saving video track: {res.StandardError}");
                    File.Move(tempVideo, finalPath, overwrite: true);
                }
            }
            else if (!string.Equals(tempVideo, finalPath, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(tempVideo, finalPath, overwrite: true);
            }

            CleanupTempFiles(preserveFinalPath: finalPath);

            var result = postOk && File.Exists(finalPath)
                ? new ScreenRecordingResult(
                    Success: true,
                    OutputFilePath: finalPath,
                    FileSizeBytes: new FileInfo(finalPath).Length,
                    DurationSeconds: durationSec,
                    Width: _activeRegion.Width,
                    Height: _activeRegion.Height,
                    Fps: _activeFps,
                    CapturedFrames: _capturedFrames,
                    DroppedFrames: _droppedFrames,
                    UsedHardwareEncoder: _usedHardwareEncoder,
                    UsedCpuFallback: _usedCpuFallback,
                    StoppedByLowDiskSpace: _stoppedByLowDisk)
                : new ScreenRecordingResult(
                    Success: false,
                    ErrorResourceKey: "Capture_ErrorRecordingFailed",
                    TechnicalDetails: postErr);

            ResetSessionState();
            return result;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private Process? StartFfmpegPipeProcess(
        string ffmpegPath,
        int width,
        int height,
        int fps,
        ScreenRecordingRequest request,
        HardwareEncoderCapabilities hwCaps,
        string outputPath,
        bool forceCpuFallback)
    {
        try
        {
            var args = ScreenRecordingArgumentBuilder.BuildVideoPipeArguments(
                width,
                height,
                fps,
                request.Format,
                request.QualityPreset,
                request.VideoCodec,
                request.HardwareAcceleration,
                hwCaps,
                outputPath,
                request.MaxWidth,
                forceCpuFallback);

            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8
            };

            foreach (var a in args)
                psi.ArgumentList.Add(a);

            var proc = new Process { StartInfo = psi };
            if (!proc.Start())
            {
                proc.Dispose();
                return null;
            }

            _recorderJobObject.TryAssignProcess(proc);
            return proc;
        }
        catch (Exception ex)
        {
            _logger.Warn("Capture.Recorder", $"Failed launching FFmpeg recorder pipe: {ex.Message}");
            return null;
        }
    }

    private void RunFrameCaptureLoop(
        ChannelWriter<byte[]> writer,
        CaptureRegion region,
        int fps,
        ScreenRecordingRequest request,
        CancellationToken token)
    {
        var screenDc = NativeCaptureInterop.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            writer.TryComplete();
            return;
        }

        try
        {
            using var surface = new NativeCaptureInterop.SafeBgraDibSurface(screenDc, region.Width, region.Height);
            NativeCaptureInterop.ReleaseDC(IntPtr.Zero, screenDc);
            screenDc = IntPtr.Zero;

            var frameBytes = region.Width * region.Height * 4;
            var frameIntervalMs = 1000.0 / Math.Max(5, fps);
            var nextFrameMs = 0.0;

            while (!token.IsCancellationRequested)
            {
                if (_isPaused)
                {
                    Thread.Sleep(25);
                    continue;
                }

                var nowMs = _activeClock.Elapsed.TotalMilliseconds;
                if (nowMs < nextFrameMs)
                {
                    var waitMs = (int)Math.Floor(nextFrameMs - nowMs);
                    if (waitMs > 1)
                        Thread.Sleep(Math.Min(waitMs, 15));
                    else
                        Thread.SpinWait(200);
                    continue;
                }

                // If we fell behind by more than 1 frame, count dropped frames cleanly
                if (nowMs - nextFrameMs > frameIntervalMs * 1.8)
                {
                    var skipped = (long)Math.Floor((nowMs - nextFrameMs) / frameIntervalMs);
                    Interlocked.Add(ref _droppedFrames, skipped);
                    nextFrameMs = nowMs + frameIntervalMs;
                }
                else
                {
                    nextFrameMs += frameIntervalMs;
                }

                var frameBuffer = new byte[frameBytes];
                if (!WindowsGraphicsCaptureService.CaptureRegionIntoSurface(surface, region, request.IncludeCursor, frameBuffer))
                {
                    Interlocked.Increment(ref _droppedFrames);
                    continue;
                }

                if (request.HighlightClicks)
                {
                    ApplyClickHighlights(frameBuffer, region, (long)nowMs);
                }

                if (writer.TryWrite(frameBuffer))
                {
                    Interlocked.Increment(ref _capturedFrames);
                }
                else
                {
                    Interlocked.Increment(ref _droppedFrames);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Capture.Recorder", $"Frame capture loop ended: {ex.Message}");
        }
        finally
        {
            if (screenDc != IntPtr.Zero)
                NativeCaptureInterop.ReleaseDC(IntPtr.Zero, screenDc);
            writer.TryComplete();
        }
    }

    private async Task RunPipeWriterLoopAsync(Process ffmpeg, ChannelReader<byte[]> reader, CancellationToken token)
    {
        try
        {
            var stdin = ffmpeg.StandardInput.BaseStream;
            await foreach (var frame in reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                if (_isCancelled || ffmpeg.HasExited)
                    break;
                await stdin.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
            }
            await stdin.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Expected on stop/cancel
        }
    }

    private async Task RunTelemetryAndDiskGuardLoopAsync(string outputDir, long minFreeDiskBytes, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(500, token).ConfigureAwait(false);
                var freeInfo = StorageMaintenanceService.GetDriveFreeSpace(outputDir);
                var availBytes = freeInfo?.AvailableBytes ?? long.MaxValue;
                var lowWarn = freeInfo is not null && availBytes <= Math.Max(minFreeDiskBytes * 2, 500L * 1024 * 1024);

                EmitTelemetry(availBytes, lowWarn);

                if (freeInfo is not null && ScreenRecordingArgumentBuilder.ShouldStopForLowDiskSpace(availBytes, minFreeDiskBytes))
                {
                    _stoppedByLowDisk = true;
                    _logger.Warn("Capture.Recorder", $"Low disk space guard triggered ({availBytes} bytes remaining); stopping recording safely.");
                    _ = Task.Run(() => StopAsync(), CancellationToken.None);
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal exit
        }
    }

    private void ApplyClickHighlights(byte[] bgra, CaptureRegion region, long nowMs)
    {
        var leftDown = (NativeCaptureInterop.GetAsyncKeyState(NativeCaptureInterop.VK_LBUTTON) & 0x8000) != 0;
        var rightDown = (NativeCaptureInterop.GetAsyncKeyState(NativeCaptureInterop.VK_RBUTTON) & 0x8000) != 0;

        if (NativeCaptureInterop.GetCursorPos(out var pt))
        {
            var relX = pt.X - region.X;
            var relY = pt.Y - region.Y;

            if (relX >= 0 && relX < region.Width && relY >= 0 && relY < region.Height)
            {
                if (leftDown && !_prevLeftDown)
                    _clickPulses.Add(new ClickHighlightPulse { RelX = relX, RelY = relY, IsRightClick = false, CreatedMs = nowMs });
                if (rightDown && !_prevRightDown)
                    _clickPulses.Add(new ClickHighlightPulse { RelX = relX, RelY = relY, IsRightClick = true, CreatedMs = nowMs });

                // Subtle pointer halo while moving
                DrawRingBgra(bgra, region.Width, region.Height, relX, relY, radius: 14, thickness: 2, r: 167, g: 204, b: 247, alpha: 0.35);
            }
        }

        _prevLeftDown = leftDown;
        _prevRightDown = rightDown;

        const double pulseDurationMs = 380.0;
        for (var i = _clickPulses.Count - 1; i >= 0; i--)
        {
            var pulse = _clickPulses[i];
            var age = nowMs - pulse.CreatedMs;
            if (age < 0 || age > pulseDurationMs)
            {
                _clickPulses.RemoveAt(i);
                continue;
            }

            var progress = age / pulseDurationMs;
            var radius = (int)Math.Round(10 + progress * 24);
            var alpha = (1.0 - progress) * 0.85;
            if (pulse.IsRightClick)
                DrawRingBgra(bgra, region.Width, region.Height, pulse.RelX, pulse.RelY, radius, thickness: 3, r: 215, g: 200, b: 249, alpha);
            else
                DrawRingBgra(bgra, region.Width, region.Height, pulse.RelX, pulse.RelY, radius, thickness: 3, r: 252, g: 211, b: 77, alpha);
        }
    }

    private static void DrawRingBgra(
        byte[] bgra,
        int width,
        int height,
        int cx,
        int cy,
        int radius,
        int thickness,
        byte r,
        byte g,
        byte b,
        double alpha)
    {
        var rOut = radius;
        var rIn = Math.Max(0, radius - thickness);
        var rOutSq = rOut * rOut;
        var rInSq = rIn * rIn;

        var minX = Math.Max(0, cx - rOut);
        var maxX = Math.Min(width - 1, cx + rOut);
        var minY = Math.Max(0, cy - rOut);
        var maxY = Math.Min(height - 1, cy + rOut);

        var invA = 1.0 - alpha;
        var stride = width * 4;

        for (var y = minY; y <= maxY; y++)
        {
            var dy = y - cy;
            var dySq = dy * dy;
            var rowOff = y * stride;
            for (var x = minX; x <= maxX; x++)
            {
                var dx = x - cx;
                var dSq = dx * dx + dySq;
                if (dSq > rOutSq || dSq < rInSq)
                    continue;

                var off = rowOff + x * 4;
                bgra[off] = (byte)(bgra[off] * invA + b * alpha);
                bgra[off + 1] = (byte)(bgra[off + 1] * invA + g * alpha);
                bgra[off + 2] = (byte)(bgra[off + 2] * invA + r * alpha);
            }
        }
    }

    private void EmitTelemetry(long availableDiskBytes = 0, bool isLowDisk = false)
    {
        long fileSize = 0;
        try
        {
            if (!string.IsNullOrWhiteSpace(_tempVideoPath) && File.Exists(_tempVideoPath))
                fileSize += new FileInfo(_tempVideoPath).Length;
            if (!string.IsNullOrWhiteSpace(_tempAudioPath) && File.Exists(_tempAudioPath))
                fileSize += new FileInfo(_tempAudioPath).Length;
        }
        catch { }

        TelemetryUpdated?.Invoke(this, new ScreenRecordingTelemetry(
            State: CurrentState,
            ActiveDuration: _activeClock.Elapsed,
            CapturedFrames: Interlocked.Read(ref _capturedFrames),
            DroppedFrames: Interlocked.Read(ref _droppedFrames),
            EstimatedFileSizeBytes: fileSize,
            AvailableDiskBytes: availableDiskBytes,
            IsLowDiskWarning: isLowDisk,
            OutputFilePath: _finalOutputPath));
    }

    private void KillFfmpegProcess()
    {
        try
        {
            if (_ffmpegProcess is not null && !_ffmpegProcess.HasExited)
                _ffmpegProcess.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private void CleanupTempFiles(string? preserveFinalPath = null)
    {
        void TryDelete(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            if (!string.IsNullOrWhiteSpace(preserveFinalPath) &&
                string.Equals(path, preserveFinalPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        TryDelete(_tempVideoPath);
        TryDelete(_tempAudioPath);
        if (string.IsNullOrWhiteSpace(preserveFinalPath))
            TryDelete(_finalOutputPath);
    }

    private void ResetSessionState()
    {
        try { _sessionCts?.Dispose(); } catch { }
        _sessionCts = null;
        _activeRequest = null;
        _tempVideoPath = null;
        _tempAudioPath = null;
        _finalOutputPath = null;
        _captureLoopTask = null;
        _pipeWriterTask = null;
        _stderrReaderTask = null;
        _telemetryLoopTask = null;
        CurrentState = RecordingState.Idle;
        EmitTelemetry();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { CancelAsync().Wait(TimeSpan.FromSeconds(3)); } catch { }
        _recorderJobObject.Dispose();
        _lifecycleLock.Dispose();
    }
}
