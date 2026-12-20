using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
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
    private WindowsJobObject _recorderJobObject = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    public bool IsJobObjectProtectionActive => _recorderJobObject.IsActive;
    public bool LastRecordingUsedDegradedJobProtection { get; private set; }
    internal JobObjectFailurePolicy JobFailurePolicy { get; set; } = JobObjectFailurePolicy.FallbackWithWarning;
    internal void ReplaceRecorderJobObjectForTest(WindowsJobObject jobObject)
    {
        _recorderJobObject.Dispose();
        _recorderJobObject = jobObject;
    }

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
    private string? _ffprobePath;
    private bool _requestedAudio;
    private string? _tempVideoPath;
    private string? _tempAudioPath;
    private string? _tempFinalOutputPath;
    private string? _finalOutputPath;
    private bool _usedHardwareEncoder;
    private bool _usedCpuFallback;
    private bool _usingHardwareCapture;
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

    private readonly record struct PooledVideoFrame(byte[] Buffer, int Length, bool FromPool);

    private sealed class ClickHighlightPulse
    {
        public int RelX { get; init; }
        public int RelY { get; init; }
        public bool IsRightClick { get; init; }
        public long CreatedMs { get; init; }
    }

    public event EventHandler<ScreenRecordingTelemetry>? TelemetryUpdated;
    public RecordingState CurrentState { get; private set; } = RecordingState.Idle;
    public string? LastStartErrorResourceKey { get; private set; }

    /// <summary>
    /// Test-only hook for deterministic synthetic BGRA frame generation without capturing the host desktop.
    /// Production callers leave this null so native Windows screen capture is used.
    /// </summary>
    internal Func<CaptureRegion, byte[], CancellationToken, bool>? SyntheticFrameProvider { get; set; }

    /// <summary>
    /// Test-only hook to populate (or omit) the session's raw PCM file without opening host WASAPI hardware.
    /// </summary>
    internal Action<string>? SyntheticAudioPcmWriter { get; set; }

    /// <summary>
    /// Test-only hook to intercept audio mux execution (e.g. simulating a non-zero mux exit code).
    /// </summary>
    internal Func<string, IReadOnlyList<string>, Task<ProcessExecutionResult>>? AudioMuxRunnerOverride { get; set; }

    /// <summary>
    /// Test-only hook to inject an abnormal encoder exit code or corrupt the staged video after stop.
    /// </summary>
    internal int? SimulatedEncoderExitCodeOverride { get; set; }
    internal Action<string>? PostEncodeTempVideoMutator { get; set; }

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

    private async Task<(bool IsReady, string FfmpegPath, string? FfprobePath)> ResolveFfmpegPathsAsync(CancellationToken cancellationToken)
    {
        if (_dependencyManager is Dependencies.DependencyManager concreteDeps)
        {
            if (concreteDeps.TryResolveVerifiedFfmpegPair(out var ffmpegPath, out var ffprobePath, out _) &&
                !string.IsNullOrWhiteSpace(ffmpegPath) &&
                File.Exists(ffmpegPath))
            {
                var probe = !string.IsNullOrWhiteSpace(ffprobePath) && File.Exists(ffprobePath)
                    ? ffprobePath
                    : null;
                return (true, ffmpegPath, probe);
            }

            return (false, string.Empty, null);
        }

        var dep = await _dependencyManager.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (dep.IsFfmpegReady && !string.IsNullOrWhiteSpace(dep.FfmpegPath) && File.Exists(dep.FfmpegPath))
        {
            var probe = !string.IsNullOrWhiteSpace(dep.FfprobePath) && File.Exists(dep.FfprobePath)
                ? dep.FfprobePath
                : null;
            return (true, dep.FfmpegPath, probe);
        }

        return (false, string.Empty, null);
    }

    public async Task<bool> Is120FpsSupportedAsync(MonitorInfo? targetMonitor, CancellationToken cancellationToken = default)
    {
        try
        {
            var (isReady, ffmpegPath, _) = await ResolveFfmpegPathsAsync(cancellationToken).ConfigureAwait(false);
            if (!isReady)
                return false;

            var hw = await _hwDetector.DetectAsync(ffmpegPath, cancellationToken).ConfigureAwait(false);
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

            LastStartErrorResourceKey = null;

            var (isFfmpegReady, resolvedFfmpegPath, resolvedFfprobePath) = await ResolveFfmpegPathsAsync(cancellationToken).ConfigureAwait(false);
            if (!isFfmpegReady)
            {
                LastStartErrorResourceKey = "Error_MissingFfmpeg";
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

            // Resolve output destination and honor DuplicateFilePolicy.Skip BEFORE starting any encoder or writing files.
            var kind = request.Format == RecordingOutputFormat.Gif ? CaptureKind.ScreenGif : CaptureKind.ScreenRecording;
            var baseName = CaptureFilenameHelper.BuildCaptureBaseName(
                request.FileNameTemplate,
                kind,
                region.Width,
                region.Height);
            var ext = CaptureFilenameHelper.GetRecordingExtension(request.Format);
            var (finalPath, skipped) = FilenameSanitizer.ResolveUniqueFilePath(outDir, baseName, ext, request.DuplicatePolicy);
            if (skipped)
            {
                LastStartErrorResourceKey = "Error_DuplicateFile";
                _logger.Info("Capture.Recorder", $"Skipped screen recording because output file already exists: {Path.GetFileName(finalPath)}");
                return false;
            }

            // Check initial free disk space before starting
            var freeSpace = StorageMaintenanceService.GetDriveFreeSpace(outDir);
            if (freeSpace is not null && ScreenRecordingArgumentBuilder.ShouldStopForLowDiskSpace(freeSpace.AvailableBytes, request.MinFreeDiskBytes))
            {
                LastStartErrorResourceKey = "Error_InsufficientDiskSpace";
                _logger.Warn("Capture.Recorder", $"Insufficient free disk space ({freeSpace.AvailableBytes} bytes) to start recording.");
                return false;
            }

            var hwCaps = await _hwDetector.DetectAsync(resolvedFfmpegPath, cancellationToken).ConfigureAwait(false);
            var monitors = _screenCapture.GetMonitors();
            var targetMonitor = CaptureCoordinateHelper.FindMonitorAtPhysicalPoint(
                monitors,
                region.X + region.Width / 2,
                region.Y + region.Height / 2);

            var allow120 = ScreenRecordingArgumentBuilder.CanEnable120Fps(targetMonitor, hwCaps, request.Format);
            var effectiveFps = ScreenRecordingArgumentBuilder.NormalizeFps(request.Fps, allow120);

            var needsAudioMux = request.Format != RecordingOutputFormat.Gif &&
                                (request.SystemAudioEnabled || request.MicrophoneEnabled);
            var needsGifPass = request.Format == RecordingOutputFormat.Gif;

            // ALWAYS record and post-process into exclusive session temporary files so finalPath is never
            // truncated, written, or deleted before recording succeeds (even under Overwrite or cancellation).
            var sessionId = Guid.NewGuid().ToString("N")[..12];
            var tempVideoExt = request.Format == RecordingOutputFormat.WebM ? "webm" : "mp4";
            var videoTargetPath = Path.Combine(outDir, $".d2u_rec_{sessionId}_video.{tempVideoExt}");
            var audioPcmPath = needsAudioMux
                ? Path.Combine(outDir, $".d2u_rec_{sessionId}_audio.pcm")
                : null;
            var stagedFinalPath = (needsAudioMux || needsGifPass)
                ? Path.Combine(outDir, $".d2u_rec_{sessionId}_final.{ext}")
                : null;

            _activeRequest = request;
            _activeRegion = region;
            _activeFps = effectiveFps;
            _ffmpegPath = resolvedFfmpegPath;
            _ffprobePath = resolvedFfprobePath;
            _requestedAudio = needsAudioMux;
            _tempVideoPath = videoTargetPath;
            _tempAudioPath = audioPcmPath;
            _tempFinalOutputPath = stagedFinalPath;
            _finalOutputPath = finalPath;
            _usedHardwareEncoder = false;
            _usedCpuFallback = false;
            _usingHardwareCapture = false;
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
                resolvedFfmpegPath,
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
                    resolvedFfmpegPath,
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
                ResetSessionState();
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
                    resolvedFfmpegPath,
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
                    ResetSessionState();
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
                if (SyntheticAudioPcmWriter is not null)
                {
                    SyntheticAudioPcmWriter(audioPcmPath);
                }
                else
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
            }

            var frameChannel = Channel.CreateBounded<PooledVideoFrame>(new BoundedChannelOptions(4)
            {
                SingleWriter = true,
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait
            });

            CurrentState = RecordingState.Recording;
            EmitTelemetry();

            _pipeWriterTask = Task.Run(() => RunPipeWriterLoopAsync(_ffmpegProcess, frameChannel.Reader, token), CancellationToken.None);
            _captureLoopTask = Task.Run(() => RunFrameCaptureLoop(frameChannel.Writer, region, effectiveFps, request, monitors, token), CancellationToken.None);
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

            int? encoderExitCode = null;
            var encoderExitedAbnormally = false;

            if (_ffmpegProcess is not null)
            {
                try
                {
                    if (!cancelled)
                    {
                        try { _ffmpegProcess.StandardInput.Close(); } catch { }
                        await _ffmpegProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                        encoderExitCode = _ffmpegProcess.ExitCode;
                        if (encoderExitCode != 0)
                        {
                            encoderExitedAbnormally = true;
                            _logger.Warn("Capture.Recorder", $"FFmpeg video encoder exited abnormally (code={encoderExitCode}).");
                        }
                    }
                    else
                    {
                        KillFfmpegProcess();
                    }
                }
                catch (Exception ex)
                {
                    if (!cancelled)
                    {
                        encoderExitedAbnormally = true;
                        _logger.Warn("Capture.Recorder", $"FFmpeg video encoder did not finalize cleanly: {ex.Message}");
                    }
                    KillFfmpegProcess();
                }
                finally
                {
                    try { _ffmpegProcess.Dispose(); } catch { }
                    _ffmpegProcess = null;
                }
            }

            if (!cancelled && SimulatedEncoderExitCodeOverride is { } simCode)
            {
                encoderExitCode = simCode;
                encoderExitedAbnormally = simCode != 0;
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
            var tempFinal = _tempFinalOutputPath;
            var ffmpegPath = _ffmpegPath;
            var ffprobePath = _ffprobePath;
            var requestedAudio = _requestedAudio;

            if (cancelled || req is null || string.IsNullOrWhiteSpace(finalPath) || string.IsNullOrWhiteSpace(tempVideo))
            {
                CleanupTempFiles();
                ResetSessionState();
                return new ScreenRecordingResult(false, WasCancelled: true);
            }

            if (PostEncodeTempVideoMutator is not null && File.Exists(tempVideo))
            {
                PostEncodeTempVideoMutator(tempVideo);
            }

            if (!File.Exists(tempVideo) || new FileInfo(tempVideo).Length == 0)
            {
                var errDetails = _ffmpegStderr.ToString().Trim();
                CleanupTempFiles();
                ResetSessionState();
                return new ScreenRecordingResult(
                    false,
                    EncoderExitedAbnormally: encoderExitedAbnormally,
                    ErrorResourceKey: "Capture_ErrorRecordingFailed",
                    TechnicalDetails: errDetails);
            }

            // Finalize post-steps strictly into exclusive session temp files before touching finalPath
            var postOk = true;
            var missingRequestedAudio = false;
            string? postErrKey = null;
            string? postErr = null;
            string? stagedOutputToPromote = null;
            var diagnosticNotes = new List<string>();

            if (encoderExitedAbnormally)
            {
                var stderrSnippet = _ffmpegStderr.ToString().Trim();
                diagnosticNotes.Add(encoderExitCode.HasValue
                    ? $"Encoder exited with code {encoderExitCode.Value}."
                    : "Encoder terminated abnormally before clean finalization.");
                if (!string.IsNullOrWhiteSpace(stderrSnippet))
                    diagnosticNotes.Add(stderrSnippet);
            }

            if (req.Format == RecordingOutputFormat.Gif && !string.IsNullOrWhiteSpace(ffmpegPath))
            {
                var stagedGifPath = !string.IsNullOrWhiteSpace(tempFinal)
                    ? tempFinal
                    : Path.Combine(Path.GetDirectoryName(finalPath)!, $".d2u_rec_{Guid.NewGuid():N}_final.gif");
                _tempFinalOutputPath = stagedGifPath;

                var gifArgs = ScreenRecordingArgumentBuilder.BuildGifPaletteConvertArguments(
                    tempVideo,
                    stagedGifPath,
                    _activeFps,
                    req.QualityPreset,
                    req.MaxWidth);
                var res = await _runner.RunBufferedAsync(ffmpegPath, gifArgs, timeout: TimeSpan.FromMinutes(3)).ConfigureAwait(false);
                if (res.ExitCode != 0 || !File.Exists(stagedGifPath) || new FileInfo(stagedGifPath).Length == 0)
                {
                    postOk = false;
                    postErr = res.StandardError;
                }
                else
                {
                    stagedOutputToPromote = stagedGifPath;
                }
            }
            else if (requestedAudio)
            {
                var hasRecordedPcm = !string.IsNullOrWhiteSpace(tempAudio) &&
                                     File.Exists(tempAudio) &&
                                     new FileInfo(tempAudio).Length > 0;

                if (!hasRecordedPcm || string.IsNullOrWhiteSpace(ffmpegPath))
                {
                    missingRequestedAudio = true;
                    diagnosticNotes.Add("Requested audio track was empty or unavailable; preserving video-only recording.");
                    _logger.Warn("Capture.Recorder", "Requested audio capture produced no PCM data; preserving video track as partial recovery.");
                    stagedOutputToPromote = tempVideo;
                }
                else
                {
                    var stagedMuxPath = !string.IsNullOrWhiteSpace(tempFinal)
                        ? tempFinal
                        : Path.Combine(Path.GetDirectoryName(finalPath)!, $".d2u_rec_{Guid.NewGuid():N}_final{Path.GetExtension(finalPath)}");
                    _tempFinalOutputPath = stagedMuxPath;

                    var muxArgs = ScreenRecordingArgumentBuilder.BuildAudioMuxArguments(
                        tempVideo,
                        tempAudio!,
                        req.Format,
                        stagedMuxPath);
                    var res = AudioMuxRunnerOverride is not null
                        ? await AudioMuxRunnerOverride(ffmpegPath, muxArgs).ConfigureAwait(false)
                        : await _runner.RunBufferedAsync(ffmpegPath, muxArgs, timeout: TimeSpan.FromMinutes(3)).ConfigureAwait(false);

                    if (res.ExitCode == 0 && File.Exists(stagedMuxPath) && new FileInfo(stagedMuxPath).Length > 0)
                    {
                        stagedOutputToPromote = stagedMuxPath;
                    }
                    else
                    {
                        missingRequestedAudio = true;
                        diagnosticNotes.Add($"Audio mux failed (exit={res.ExitCode}): {res.StandardError}".Trim());
                        _logger.Warn("Capture.Recorder", $"Audio mux failed (exit={res.ExitCode}); preserving video track as partial recovery: {res.StandardError}");
                        stagedOutputToPromote = tempVideo;
                    }
                }
            }
            else
            {
                stagedOutputToPromote = tempVideo;
            }

            // Probe staged output with verified FFprobe (when available) to confirm readability, streams, and duration BEFORE promotion.
            var isGif = req.Format == RecordingOutputFormat.Gif;
            var probedDuration = durationSec;
            if (postOk &&
                !string.IsNullOrWhiteSpace(stagedOutputToPromote) &&
                File.Exists(stagedOutputToPromote) &&
                new FileInfo(stagedOutputToPromote).Length > 0 &&
                !string.IsNullOrWhiteSpace(ffprobePath) &&
                File.Exists(ffprobePath))
            {
                var probe = await ProbeRecordingOutputAsync(ffprobePath, stagedOutputToPromote, isGif).ConfigureAwait(false);
                if (!probe.IsReadable)
                {
                    postOk = false;
                    postErrKey = "Capture_ErrorRecordingFailed";
                    postErr = string.IsNullOrWhiteSpace(probe.DiagnosticReason)
                        ? "Recorded output failed media readability verification."
                        : probe.DiagnosticReason;
                    _logger.Error("Capture.Recorder", $"Discarding unreadable recorded output: {postErr}");
                }
                else
                {
                    if (probe.DurationSeconds > 0)
                        probedDuration = probe.DurationSeconds;

                    if (requestedAudio && !probe.HasAudioStream)
                    {
                        missingRequestedAudio = true;
                        diagnosticNotes.Add("Probed output does not contain the requested audio stream.");
                        _logger.Warn("Capture.Recorder", "Probed recording is missing the requested audio stream; marking as partial recovery.");
                    }
                }
            }

            string? promotedOutputPath = null;
            if (postOk &&
                !string.IsNullOrWhiteSpace(stagedOutputToPromote) &&
                File.Exists(stagedOutputToPromote) &&
                new FileInfo(stagedOutputToPromote).Length > 0)
            {
                var (promoted, promoteErrKey, promoteErrDetails) = PromoteRecordingOutput(
                    stagedOutputToPromote,
                    finalPath,
                    req.DuplicatePolicy);
                if (!string.IsNullOrWhiteSpace(promoted))
                {
                    promotedOutputPath = promoted;
                }
                else
                {
                    postOk = false;
                    postErrKey = promoteErrKey;
                    postErr = promoteErrDetails;
                }
            }

            CleanupTempFiles();

            var isPartialRecovery = postOk &&
                                    !string.IsNullOrWhiteSpace(promotedOutputPath) &&
                                    File.Exists(promotedOutputPath) &&
                                    (encoderExitedAbnormally || missingRequestedAudio);

            var warningKey = isPartialRecovery
                ? (missingRequestedAudio
                    ? "Capture_RecPartialMissingAudioNotice"
                    : "Capture_RecPartialEncoderInterruptedNotice")
                : null;

            var combinedTechDetails = diagnosticNotes.Count > 0
                ? string.Join(Environment.NewLine, diagnosticNotes)
                : postErr;

            var result = postOk && !string.IsNullOrWhiteSpace(promotedOutputPath) && File.Exists(promotedOutputPath)
                ? new ScreenRecordingResult(
                    Success: !isPartialRecovery,
                    OutputFilePath: promotedOutputPath,
                    FileSizeBytes: new FileInfo(promotedOutputPath).Length,
                    DurationSeconds: probedDuration,
                    Width: _activeRegion.Width,
                    Height: _activeRegion.Height,
                    Fps: _activeFps,
                    CapturedFrames: _capturedFrames,
                    DroppedFrames: _droppedFrames,
                    UsedHardwareEncoder: _usedHardwareEncoder,
                    UsedCpuFallback: _usedCpuFallback,
                    StoppedByLowDiskSpace: _stoppedByLowDisk,
                    ErrorResourceKey: warningKey,
                    TechnicalDetails: combinedTechDetails,
                    IsPartialRecovery: isPartialRecovery,
                    MissingRequestedAudio: missingRequestedAudio,
                    EncoderExitedAbnormally: encoderExitedAbnormally,
                    WarningResourceKey: warningKey)
                : new ScreenRecordingResult(
                    Success: false,
                    EncoderExitedAbnormally: encoderExitedAbnormally,
                    MissingRequestedAudio: missingRequestedAudio,
                    ErrorResourceKey: postErrKey ?? "Capture_ErrorRecordingFailed",
                    TechnicalDetails: combinedTechDetails);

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

            var assignment = _recorderJobObject.AssignProcess(proc);
            if (!assignment.Succeeded && !string.Equals(assignment.Stage, "ProcessAlreadyExited", StringComparison.Ordinal))
            {
                LastRecordingUsedDegradedJobProtection = true;
                _logger.Warn(
                    "Capture.Recorder",
                    $"Job Object protection degraded for recorder encoder at {assignment.Stage} (Win32Error={assignment.Win32ErrorCode}); policy={JobFailurePolicy}.");
                if (JobFailurePolicy == JobObjectFailurePolicy.RejectUnsupervised)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    proc.Dispose();
                    return null;
                }
            }
            else
            {
                LastRecordingUsedDegradedJobProtection = false;
            }
            return proc;
        }
        catch (Exception ex)
        {
            _logger.Warn("Capture.Recorder", $"Failed launching FFmpeg recorder pipe: {ex.Message}");
            return null;
        }
    }

    private void RunFrameCaptureLoop(
        ChannelWriter<PooledVideoFrame> writer,
        CaptureRegion region,
        int fps,
        ScreenRecordingRequest request,
        IReadOnlyList<MonitorInfo> monitors,
        CancellationToken token)
    {
        var syntheticProvider = SyntheticFrameProvider;
        IntPtr screenDc = IntPtr.Zero;
        NativeCaptureInterop.SafeBgraDibSurface? surface = null;
        WindowsGraphicsCaptureService.ContinuousWgcCaptureSession? wgcSession = null;
        var wgcCropX = 0;
        var wgcCropY = 0;
        var wgcWindowMode = false;

        if (syntheticProvider is null)
        {
            // Prefer hardware-accelerated WGC when following a window or capturing inside a single monitor
            if (request.WindowHandle != 0)
            {
                var hwnd = new IntPtr(request.WindowHandle);
                if (NativeCaptureInterop.IsWindow(hwnd) && !NativeCaptureInterop.IsIconic(hwnd))
                {
                    wgcSession = WindowsGraphicsCaptureService.ContinuousWgcCaptureSession.TryCreate(
                        hwnd,
                        isMonitor: false,
                        request.IncludeCursor,
                        _logger);
                    if (wgcSession is not null)
                    {
                        wgcWindowMode = true;
                        _usingHardwareCapture = true;
                    }
                }
            }
            else
            {
                var containingMonitor = monitors.FirstOrDefault(m =>
                    m.Handle != 0 &&
                    region.X >= m.PhysicalBounds.X &&
                    region.Y >= m.PhysicalBounds.Y &&
                    region.Right <= m.PhysicalBounds.Right &&
                    region.Bottom <= m.PhysicalBounds.Bottom);

                if (containingMonitor is not null)
                {
                    wgcSession = WindowsGraphicsCaptureService.ContinuousWgcCaptureSession.TryCreate(
                        new IntPtr(containingMonitor.Handle),
                        isMonitor: true,
                        request.IncludeCursor,
                        _logger);
                    if (wgcSession is not null)
                    {
                        wgcCropX = region.X - containingMonitor.PhysicalBounds.X;
                        wgcCropY = region.Y - containingMonitor.PhysicalBounds.Y;
                        _usingHardwareCapture = true;
                    }
                }
            }

            if (wgcSession is null)
            {
                _usingHardwareCapture = false;
                screenDc = NativeCaptureInterop.GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero)
                {
                    writer.TryComplete();
                    return;
                }
            }
        }

        try
        {
            if (syntheticProvider is null && wgcSession is null)
            {
                surface = new NativeCaptureInterop.SafeBgraDibSurface(screenDc, region.Width, region.Height);
                NativeCaptureInterop.ReleaseDC(IntPtr.Zero, screenDc);
                screenDc = IntPtr.Zero;
            }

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

                var fromPool = syntheticProvider is null;
                var frameBuffer = fromPool
                    ? ArrayPool<byte>.Shared.Rent(frameBytes)
                    : new byte[frameBytes];

                bool captured;
                if (syntheticProvider is not null)
                {
                    captured = syntheticProvider(region, frameBuffer, token);
                }
                else if (wgcSession is not null)
                {
                    captured = wgcSession.TryCopyLatestFrame(
                        frameBuffer,
                        region.Width,
                        region.Height,
                        wgcCropX,
                        wgcCropY,
                        centerIfSizeDiffers: wgcWindowMode);
                }
                else
                {
                    captured = WindowsGraphicsCaptureService.CaptureRegionIntoSurface(surface!, region, request.IncludeCursor, frameBuffer);
                }

                if (!captured)
                {
                    if (fromPool)
                        ArrayPool<byte>.Shared.Return(frameBuffer);
                    Interlocked.Increment(ref _droppedFrames);
                    continue;
                }

                if (request.HighlightClicks && syntheticProvider is null)
                {
                    var clickOrigin = wgcWindowMode && request.WindowHandle != 0
                        ? WindowsGraphicsCaptureService.GetAccurateWindowBounds(new IntPtr(request.WindowHandle))
                        : region;
                    if (clickOrigin.IsEmpty)
                        clickOrigin = region;
                    ApplyClickHighlights(frameBuffer, new CaptureRegion(clickOrigin.X, clickOrigin.Y, region.Width, region.Height), (long)nowMs);
                }

                if (writer.TryWrite(new PooledVideoFrame(frameBuffer, frameBytes, fromPool)))
                {
                    Interlocked.Increment(ref _capturedFrames);
                }
                else
                {
                    if (fromPool)
                        ArrayPool<byte>.Shared.Return(frameBuffer);
                    Interlocked.Increment(ref _droppedFrames);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Normal stop/cancel
        }
        catch (Exception ex)
        {
            _logger.Warn("Capture.Recorder", $"Frame capture loop ended: {ex.Message}");
        }
        finally
        {
            wgcSession?.Dispose();
            surface?.Dispose();
            if (screenDc != IntPtr.Zero)
                NativeCaptureInterop.ReleaseDC(IntPtr.Zero, screenDc);
            writer.TryComplete();
        }
    }

    private async Task RunPipeWriterLoopAsync(Process ffmpeg, ChannelReader<PooledVideoFrame> reader, CancellationToken token)
    {
        try
        {
            var stdin = ffmpeg.StandardInput.BaseStream;
            await foreach (var frame in reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                try
                {
                    if (_isCancelled || ffmpeg.HasExited)
                        continue;
                    await stdin.WriteAsync(frame.Buffer.AsMemory(0, frame.Length), CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    if (frame.FromPool)
                        ArrayPool<byte>.Shared.Return(frame.Buffer);
                }
            }
            await stdin.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Drain any remaining pooled buffers on unexpected pipe close
            while (reader.TryRead(out var leftover))
            {
                if (leftover.FromPool)
                    ArrayPool<byte>.Shared.Return(leftover.Buffer);
            }
        }
    }

    private async Task RunTelemetryAndDiskGuardLoopAsync(string outputDir, long minFreeDiskBytes, CancellationToken token)
    {
        try
        {
            var tick = 0;
            long lastAvailBytes = long.MaxValue;
            bool lastLowWarn = false;

            while (!token.IsCancellationRequested)
            {
                await Task.Delay(150, token).ConfigureAwait(false);
                tick++;

                if (tick == 1 || tick % 4 == 0)
                {
                    var freeInfo = StorageMaintenanceService.GetDriveFreeSpace(outputDir);
                    lastAvailBytes = freeInfo?.AvailableBytes ?? long.MaxValue;
                    lastLowWarn = freeInfo is not null && lastAvailBytes <= Math.Max(minFreeDiskBytes * 2, 500L * 1024 * 1024);

                    if (freeInfo is not null && ScreenRecordingArgumentBuilder.ShouldStopForLowDiskSpace(lastAvailBytes, minFreeDiskBytes))
                    {
                        EmitTelemetry(lastAvailBytes, lastLowWarn);
                        _stoppedByLowDisk = true;
                        _logger.Warn("Capture.Recorder", $"Low disk space guard triggered ({lastAvailBytes} bytes remaining); stopping recording safely.");
                        _ = Task.Run(() => StopAsync(), CancellationToken.None);
                        break;
                    }
                }

                EmitTelemetry(lastAvailBytes, lastLowWarn);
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
            OutputFilePath: _finalOutputPath,
            SystemAudioLevel: _audioSession?.CurrentSystemAudioLevel ?? 0.0,
            MicrophoneLevel: _audioSession?.CurrentMicrophoneLevel ?? 0.0,
            UsingHardwareCapture: _usingHardwareCapture));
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

    private static (string? PromotedPath, string? ErrorResourceKey, string? ErrorDetails) PromoteRecordingOutput(
        string stagedOutputPath,
        string plannedFinalPath,
        DuplicateFilePolicy duplicatePolicy)
    {
        try
        {
            if (duplicatePolicy == DuplicateFilePolicy.Skip)
            {
                if (File.Exists(plannedFinalPath))
                {
                    return (null, "Error_DuplicateFile", $"Skipped because output file already exists: {Path.GetFileName(plannedFinalPath)}");
                }

                try
                {
                    File.Move(stagedOutputPath, plannedFinalPath, overwrite: false);
                    return (plannedFinalPath, null, null);
                }
                catch (IOException) when (File.Exists(plannedFinalPath))
                {
                    return (null, "Error_DuplicateFile", $"Skipped because output file already exists: {Path.GetFileName(plannedFinalPath)}");
                }
            }

            if (duplicatePolicy == DuplicateFilePolicy.Overwrite)
            {
                File.Move(stagedOutputPath, plannedFinalPath, overwrite: true);
                return (plannedFinalPath, null, null);
            }

            // AutoRename: never overwrite an existing file even if another file appeared during recording
            try
            {
                File.Move(stagedOutputPath, plannedFinalPath, overwrite: false);
                return (plannedFinalPath, null, null);
            }
            catch (IOException) when (File.Exists(plannedFinalPath))
            {
                var dir = Path.GetDirectoryName(plannedFinalPath)!;
                var stem = Path.GetFileNameWithoutExtension(plannedFinalPath);
                var ext = Path.GetExtension(plannedFinalPath).TrimStart('.');
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    var (freshPath, _) = FilenameSanitizer.ResolveUniqueFilePath(
                        dir,
                        stem,
                        ext,
                        DuplicateFilePolicy.AutoRename);
                    try
                    {
                        File.Move(stagedOutputPath, freshPath, overwrite: false);
                        return (freshPath, null, null);
                    }
                    catch (IOException) when (File.Exists(freshPath) && attempt < 4)
                    {
                        // Retry with next unique suffix
                    }
                }

                throw;
            }
        }
        catch (Exception ex)
        {
            return (null, "Capture_ErrorRecordingFailed", ex.Message);
        }
    }

    private void CleanupTempFiles()
    {
        static void TryDeleteOwnedTemp(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            // Safety invariant: NEVER delete anything except this session's exclusive .d2u_rec_* temp files.
            var fileName = Path.GetFileName(path);
            if (!fileName.StartsWith(".d2u_rec_", StringComparison.OrdinalIgnoreCase))
                return;

            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                    return;
                }
                catch
                {
                    if (attempt < 4)
                        Thread.Sleep(50);
                }
            }
        }

        TryDeleteOwnedTemp(_tempVideoPath);
        TryDeleteOwnedTemp(_tempAudioPath);
        TryDeleteOwnedTemp(_tempFinalOutputPath);
    }

    private sealed record RecordingProbeSummary(
        bool IsReadable,
        bool HasVideoStream,
        bool HasAudioStream,
        double DurationSeconds,
        string? DiagnosticReason = null);

    private async Task<RecordingProbeSummary> ProbeRecordingOutputAsync(
        string ffprobePath,
        string filePath,
        bool isGif)
    {
        try
        {
            var probeRes = await _runner.RunBufferedAsync(
                ffprobePath,
                [
                    "-v", "error",
                    "-print_format", "json",
                    "-show_format",
                    "-show_streams",
                    filePath
                ],
                timeout: TimeSpan.FromSeconds(15)).ConfigureAwait(false);

            if (probeRes.ExitCode != 0 || string.IsNullOrWhiteSpace(probeRes.StandardOutput))
            {
                return new RecordingProbeSummary(
                    IsReadable: false,
                    HasVideoStream: false,
                    HasAudioStream: false,
                    DurationSeconds: 0,
                    DiagnosticReason: string.IsNullOrWhiteSpace(probeRes.StandardError)
                        ? $"ffprobe exited with code {probeRes.ExitCode}."
                        : probeRes.StandardError.Trim());
            }

            using var doc = JsonDocument.Parse(probeRes.StandardOutput);
            var hasVideo = false;
            var hasAudio = false;
            double streamDuration = 0;

            if (doc.RootElement.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    var codecType = stream.TryGetProperty("codec_type", out var ctEl) ? ctEl.GetString() : null;
                    if (string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase))
                    {
                        var width = stream.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var w) ? w : 0;
                        var height = stream.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var h) ? h : 0;
                        if (width > 0 && height > 0)
                            hasVideo = true;
                    }
                    else if (string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase))
                    {
                        hasAudio = true;
                    }

                    if (stream.TryGetProperty("duration", out var sdEl) &&
                        double.TryParse(sdEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sd) &&
                        sd > streamDuration)
                    {
                        streamDuration = sd;
                    }
                }
            }

            double formatDuration = 0;
            if (doc.RootElement.TryGetProperty("format", out var formatEl) &&
                formatEl.TryGetProperty("duration", out var fdEl))
            {
                double.TryParse(fdEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out formatDuration);
            }

            var duration = formatDuration > 0 ? formatDuration : streamDuration;
            var isReadable = hasVideo && (isGif || duration > 0);
            return new RecordingProbeSummary(
                IsReadable: isReadable,
                HasVideoStream: hasVideo,
                HasAudioStream: hasAudio,
                DurationSeconds: duration,
                DiagnosticReason: isReadable
                    ? null
                    : $"Recording probe invalid (hasVideo={hasVideo}, duration={duration.ToString("0.###", CultureInfo.InvariantCulture)}s).");
        }
        catch (Exception ex)
        {
            return new RecordingProbeSummary(
                IsReadable: false,
                HasVideoStream: false,
                HasAudioStream: false,
                DurationSeconds: 0,
                DiagnosticReason: $"Recording probe error: {ex.Message}");
        }
    }

    private void ResetSessionState()
    {
        try { _sessionCts?.Dispose(); } catch { }
        _sessionCts = null;
        _activeRequest = null;
        _ffprobePath = null;
        _requestedAudio = false;
        _tempVideoPath = null;
        _tempAudioPath = null;
        _tempFinalOutputPath = null;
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
