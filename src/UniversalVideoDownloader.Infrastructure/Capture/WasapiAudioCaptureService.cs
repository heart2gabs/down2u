using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Infrastructure.Capture;

/// <summary>
/// 100% native Windows Core Audio (WASAPI) device enumerator and loopback + microphone recorder
/// with zero third-party audio NuGet dependencies, monotonic-clock A/V sync mixing, and
/// deterministic COM resource cleanup. Never captures audio outside an active recording session.
/// </summary>
public sealed class WasapiAudioCaptureService : IWasapiAudioCaptureService
{
    public const int TargetSampleRate = 48000;
    public const int TargetChannels = 2;
    public const int TargetBitsPerSample = 16;
    public const int TargetBlockAlign = TargetChannels * (TargetBitsPerSample / 8); // 4 bytes/frame
    public const int TargetBytesPerSecond = TargetSampleRate * TargetBlockAlign;    // 192,000 bytes/sec

    private readonly IDiagnosticsLogger _logger;
    private bool _disposed;

    public WasapiAudioCaptureService(IDiagnosticsLogger logger)
    {
        _logger = logger;
    }

    public IReadOnlyList<AudioDeviceInfo> EnumerateOutputDevices() =>
        EnumerateEndpoints(EDataFlow.Render);

    public IReadOnlyList<AudioDeviceInfo> EnumerateInputDevices() =>
        EnumerateEndpoints(EDataFlow.Capture);

    public WasapiAudioRecordingSession StartSession(
        string outputPcmPath,
        bool captureSystemAudio,
        string? systemAudioDeviceId,
        double systemAudioVolume,
        bool captureMicrophone,
        string? microphoneDeviceId,
        double microphoneVolume,
        Func<double> getActiveElapsedSeconds,
        Func<bool> isPaused)
    {
        return new WasapiAudioRecordingSession(
            outputPcmPath,
            captureSystemAudio,
            systemAudioDeviceId,
            systemAudioVolume,
            captureMicrophone,
            microphoneDeviceId,
            microphoneVolume,
            getActiveElapsedSeconds,
            isPaused,
            _logger);
    }

    private IReadOnlyList<AudioDeviceInfo> EnumerateEndpoints(EDataFlow flow)
    {
        var list = new List<AudioDeviceInfo>();
        if (_disposed)
            return list;

        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        IMMDevice? defaultDevice = null;

        try
        {
            enumerator = CreateDeviceEnumerator();
            if (enumerator is null)
                return list;

            string? defaultId = null;
            if (enumerator.GetDefaultAudioEndpoint(flow, ERole.Multimedia, out defaultDevice) == 0 && defaultDevice is not null)
            {
                if (defaultDevice.GetId(out var idPtr) == 0 && idPtr != IntPtr.Zero)
                {
                    defaultId = Marshal.PtrToStringUni(idPtr);
                    Marshal.FreeCoTaskMem(idPtr);
                }
            }

            if (enumerator.EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, out collection) != 0 || collection is null)
                return list;

            if (collection.GetCount(out var count) != 0)
                return list;

            for (uint i = 0; i < count; i++)
            {
                IMMDevice? dev = null;
                IPropertyStore? props = null;
                try
                {
                    if (collection.Item(i, out dev) != 0 || dev is null)
                        continue;

                    string? id = null;
                    if (dev.GetId(out var idPtr) == 0 && idPtr != IntPtr.Zero)
                    {
                        id = Marshal.PtrToStringUni(idPtr);
                        Marshal.FreeCoTaskMem(idPtr);
                    }

                    if (string.IsNullOrWhiteSpace(id))
                        continue;

                    var friendlyName = flow == EDataFlow.Render ? "System Output" : "Microphone";
                    if (dev.OpenPropertyStore(STGM_READ, out props) == 0 && props is not null)
                    {
                        var pkey = PKEY_Device_FriendlyName;
                        if (props.GetValue(ref pkey, out var pv) == 0)
                        {
                            try
                            {
                                if (pv.vt == VT_LPWSTR && pv.ptrValue != IntPtr.Zero)
                                {
                                    var name = Marshal.PtrToStringUni(pv.ptrValue);
                                    if (!string.IsNullOrWhiteSpace(name))
                                        friendlyName = name.Trim();
                                }
                            }
                            finally
                            {
                                PropVariantClear(ref pv);
                            }
                        }
                    }

                    list.Add(new AudioDeviceInfo(
                        Id: id,
                        Name: friendlyName,
                        IsCapture: flow == EDataFlow.Capture,
                        IsDefault: string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase)));
                }
                finally
                {
                    if (props is not null) Marshal.ReleaseComObject(props);
                    if (dev is not null) Marshal.ReleaseComObject(dev);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Capture.WASAPI", $"Audio device enumeration ({flow}) failed: {ex.Message}");
        }
        finally
        {
            if (defaultDevice is not null) Marshal.ReleaseComObject(defaultDevice);
            if (collection is not null) Marshal.ReleaseComObject(collection);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }

        return list
            .OrderByDescending(d => d.IsDefault)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void Dispose()
    {
        _disposed = true;
    }

    // ==================== ACTIVE RECORDING SESSION ====================

    public sealed class WasapiAudioRecordingSession : IDisposable
    {
        private readonly string _outputPcmPath;
        private readonly Func<double> _getActiveElapsedSeconds;
        private readonly Func<bool> _isPaused;
        private readonly IDiagnosticsLogger _logger;
        private readonly CancellationTokenSource _cts = new();

        private readonly ConcurrentQueue<short[]> _sysQueue = new();
        private readonly ConcurrentQueue<short[]> _micQueue = new();
        private readonly List<Thread> _threads = [];
        private FileStream? _pcmStream;
        private volatile bool _sysMuted;
        private volatile bool _micMuted;
        private double _sysVolume;
        private double _micVolume;
        private double _currentSystemLevel;
        private double _currentMicLevel;
        private bool _disposed;

        public bool HasAnyActiveStream { get; }
        public double CurrentSystemAudioLevel => Volatile.Read(ref _currentSystemLevel);
        public double CurrentMicrophoneLevel => Volatile.Read(ref _currentMicLevel);

        public WasapiAudioRecordingSession(
            string outputPcmPath,
            bool captureSystemAudio,
            string? systemAudioDeviceId,
            double systemAudioVolume,
            bool captureMicrophone,
            string? microphoneDeviceId,
            double microphoneVolume,
            Func<double> getActiveElapsedSeconds,
            Func<bool> isPaused,
            IDiagnosticsLogger logger)
        {
            _outputPcmPath = outputPcmPath;
            _sysVolume = Math.Clamp(systemAudioVolume, 0.0, 2.0);
            _micVolume = Math.Clamp(microphoneVolume, 0.0, 2.0);
            _getActiveElapsedSeconds = getActiveElapsedSeconds;
            _isPaused = isPaused;
            _logger = logger;

            if (!captureSystemAudio && !captureMicrophone)
                return;

            Directory.CreateDirectory(Path.GetDirectoryName(outputPcmPath)!);
            _pcmStream = new FileStream(outputPcmPath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536);
            HasAnyActiveStream = true;

            if (captureSystemAudio)
            {
                var t = new Thread(() => RunEndpointCaptureLoop(EDataFlow.Render, systemAudioDeviceId, isLoopback: true, _sysQueue))
                {
                    IsBackground = true,
                    Name = "down2u-wasapi-loopback"
                };
                t.SetApartmentState(ApartmentState.MTA);
                _threads.Add(t);
                t.Start();
            }

            if (captureMicrophone)
            {
                var t = new Thread(() => RunEndpointCaptureLoop(EDataFlow.Capture, microphoneDeviceId, isLoopback: false, _micQueue))
                {
                    IsBackground = true,
                    Name = "down2u-wasapi-mic"
                };
                t.SetApartmentState(ApartmentState.MTA);
                _threads.Add(t);
                t.Start();
            }

            var mixerThread = new Thread(RunClockSyncedMixerLoop)
            {
                IsBackground = true,
                Name = "down2u-wasapi-mixer"
            };
            _threads.Add(mixerThread);
            mixerThread.Start();
        }

        public void SetSystemAudioMuted(bool muted) => _sysMuted = muted;
        public void SetMicrophoneMuted(bool muted) => _micMuted = muted;
        public void SetSystemAudioVolume(double vol) => _sysVolume = Math.Clamp(vol, 0.0, 2.0);
        public void SetMicrophoneVolume(double vol) => _micVolume = Math.Clamp(vol, 0.0, 2.0);

        public void StopAndFlush()
        {
            if (_disposed)
                return;

            try { _cts.Cancel(); } catch { }
            Volatile.Write(ref _currentSystemLevel, 0.0);
            Volatile.Write(ref _currentMicLevel, 0.0);
            foreach (var t in _threads)
            {
                try { t.Join(1200); } catch { }
            }
            _threads.Clear();

            try
            {
                _pcmStream?.Flush();
                _pcmStream?.Dispose();
                _pcmStream = null;
            }
            catch
            {
                // Ignore stream close race
            }
        }

        private void RunEndpointCaptureLoop(
            EDataFlow flow,
            string? deviceId,
            bool isLoopback,
            ConcurrentQueue<short[]> targetQueue)
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? audioClient = null;
            IAudioCaptureClient? captureClient = null;
            IntPtr nativeMixFormatPtr = IntPtr.Zero;

            try
            {
                enumerator = CreateDeviceEnumerator();
                if (enumerator is null)
                    return;

                if (!string.IsNullOrWhiteSpace(deviceId))
                {
                    enumerator.GetDevice(deviceId, out device);
                }

                if (device is null)
                {
                    enumerator.GetDefaultAudioEndpoint(flow, ERole.Multimedia, out device);
                }

                if (device is null)
                    return;

                var iidAudioClient = typeof(IAudioClient).GUID;
                if (device.Activate(ref iidAudioClient, CLSCTX_ALL, IntPtr.Zero, out var clientObj) != 0 ||
                    clientObj is not IAudioClient client)
                {
                    return;
                }
                audioClient = client;

                var desiredFormat = new WAVEFORMATEX
                {
                    wFormatTag = WAVE_FORMAT_PCM,
                    nChannels = TargetChannels,
                    nSamplesPerSec = TargetSampleRate,
                    wBitsPerSample = TargetBitsPerSample,
                    nBlockAlign = TargetBlockAlign,
                    nAvgBytesPerSec = TargetBytesPerSecond,
                    cbSize = 0
                };

                var streamFlags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                if (isLoopback)
                    streamFlags |= AUDCLNT_STREAMFLAGS_LOOPBACK;

                var useDesiredDirect = false;
                var formatPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WAVEFORMATEX>());
                try
                {
                    Marshal.StructureToPtr(desiredFormat, formatPtr, false);
                    var hrInit = audioClient.Initialize(
                        AUDCLNT_SHAREMODE_SHARED,
                        streamFlags,
                        bufferDurationHns: 1_000_000, // 100 ms
                        periodicityHns: 0,
                        formatPtr,
                        Guid.Empty);

                    if (hrInit == 0)
                    {
                        useDesiredDirect = true;
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(formatPtr);
                }

                int srcSampleRate = TargetSampleRate;
                int srcChannels = TargetChannels;
                int srcBits = TargetBitsPerSample;
                bool srcIsFloat = false;

                if (!useDesiredDirect)
                {
                    // Fallback: open with the device's native mix format and convert in managed code
                    if (audioClient.GetMixFormat(out nativeMixFormatPtr) != 0 || nativeMixFormatPtr == IntPtr.Zero)
                        return;

                    var wf = Marshal.PtrToStructure<WAVEFORMATEX>(nativeMixFormatPtr);
                    srcSampleRate = (int)wf.nSamplesPerSec;
                    srcChannels = wf.nChannels;
                    srcBits = wf.wBitsPerSample;
                    srcIsFloat = wf.wFormatTag == WAVE_FORMAT_IEEE_FLOAT ||
                                 (wf.wFormatTag == WAVE_FORMAT_EXTENSIBLE && srcBits == 32);

                    var fallbackFlags = isLoopback ? AUDCLNT_STREAMFLAGS_LOOPBACK : 0u;
                    if (audioClient.Initialize(
                            AUDCLNT_SHAREMODE_SHARED,
                            fallbackFlags,
                            bufferDurationHns: 1_000_000,
                            periodicityHns: 0,
                            nativeMixFormatPtr,
                            Guid.Empty) != 0)
                    {
                        return;
                    }
                }

                var iidCapture = typeof(IAudioCaptureClient).GUID;
                if (audioClient.GetService(ref iidCapture, out var capObj) != 0 ||
                    capObj is not IAudioCaptureClient capClient)
                {
                    return;
                }
                captureClient = capClient;

                if (audioClient.Start() != 0)
                    return;

                var token = _cts.Token;
                while (!token.IsCancellationRequested)
                {
                    Thread.Sleep(10);
                    if (token.IsCancellationRequested)
                        break;

                    while (!token.IsCancellationRequested &&
                           captureClient.GetNextPacketSize(out var packetFrames) == 0 &&
                           packetFrames > 0)
                    {
                        if (captureClient.GetBuffer(out var dataPtr, out var numFrames, out var flags, out _, out _) != 0)
                            break;

                        try
                        {
                            if (numFrames > 0 && !_isPaused())
                            {
                                var isSilent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
                                short[] samples;
                                if (useDesiredDirect)
                                {
                                    var sampleCount = (int)numFrames * TargetChannels;
                                    samples = new short[sampleCount];
                                    if (!isSilent && dataPtr != IntPtr.Zero)
                                        Marshal.Copy(dataPtr, samples, 0, sampleCount);
                                }
                                else
                                {
                                    samples = ConvertNativePacketTo48kStereoPcm16(
                                        dataPtr,
                                        (int)numFrames,
                                        srcSampleRate,
                                        srcChannels,
                                        srcBits,
                                        srcIsFloat,
                                        isSilent);
                                }

                                // Keep queue bounded (~2s max backlog) to avoid unbounded memory
                                while (targetQueue.Count > 120 && targetQueue.TryDequeue(out _)) { }
                                targetQueue.Enqueue(samples);
                            }
                        }
                        finally
                        {
                            captureClient.ReleaseBuffer(numFrames);
                        }
                    }
                }

                audioClient.Stop();
            }
            catch (Exception ex)
            {
                _logger.Warn("Capture.WASAPI", $"Audio capture loop ({flow}) stopped: {ex.Message}");
            }
            finally
            {
                if (nativeMixFormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(nativeMixFormatPtr);
                if (captureClient is not null) Marshal.ReleaseComObject(captureClient);
                if (audioClient is not null) Marshal.ReleaseComObject(audioClient);
                if (device is not null) Marshal.ReleaseComObject(device);
                if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
            }
        }

        /// <summary>
        /// Continuously emits exact 48 kHz 16-bit stereo PCM chunks locked to the monotonic active recording clock.
        /// Guarantees rock-solid A/V sync across silences and unlimited pause/resume cycles.
        /// </summary>
        private void RunClockSyncedMixerLoop()
        {
            long emittedFrames = 0;
            var sysPending = new Queue<short>();
            var micPending = new Queue<short>();
            var token = _cts.Token;

            while (!token.IsCancellationRequested)
            {
                Thread.Sleep(15);
                if (_pcmStream is null)
                    break;

                if (_isPaused())
                {
                    // Drain any transient samples captured right as pause engaged
                    while (_sysQueue.TryDequeue(out _)) { }
                    while (_micQueue.TryDequeue(out _)) { }
                    Volatile.Write(ref _currentSystemLevel, 0.0);
                    Volatile.Write(ref _currentMicLevel, 0.0);
                    continue;
                }

                DrainQueueIntoBuffer(_sysQueue, sysPending, TargetSampleRate * TargetChannels);
                DrainQueueIntoBuffer(_micQueue, micPending, TargetSampleRate * TargetChannels);

                var activeSec = _getActiveElapsedSeconds();
                var targetFrames = (long)Math.Floor(activeSec * TargetSampleRate);
                var framesToWrite = (int)Math.Clamp(targetFrames - emittedFrames, 0, TargetSampleRate / 2);
                if (framesToWrite <= 0)
                    continue;

                var totalSamples = framesToWrite * TargetChannels;
                var byteChunk = new byte[totalSamples * 2];
                var sysGain = _sysMuted ? 0.0 : _sysVolume;
                var micGain = _micMuted ? 0.0 : _micVolume;
                double sysPeak = 0.0;
                double micPeak = 0.0;

                for (var i = 0; i < totalSamples; i++)
                {
                    var sSys = sysPending.Count > 0 ? sysPending.Dequeue() : (short)0;
                    var sMic = micPending.Count > 0 ? micPending.Dequeue() : (short)0;

                    var scaledSys = sSys * sysGain;
                    var scaledMic = sMic * micGain;
                    var absSys = Math.Abs(scaledSys);
                    var absMic = Math.Abs(scaledMic);
                    if (absSys > sysPeak) sysPeak = absSys;
                    if (absMic > micPeak) micPeak = absMic;

                    var mixed = (int)Math.Round(scaledSys + scaledMic);
                    var clamped = (short)Math.Clamp(mixed, short.MinValue, short.MaxValue);
                    byteChunk[i * 2] = (byte)(clamped & 0xFF);
                    byteChunk[i * 2 + 1] = (byte)((clamped >> 8) & 0xFF);
                }

                // Perceptual meter level [0..1] with fast attack and smooth exponential decay
                var normSys = sysPeak > 1.0 ? Math.Clamp(Math.Pow(sysPeak / 32768.0, 0.55), 0.0, 1.0) : 0.0;
                var normMic = micPeak > 1.0 ? Math.Clamp(Math.Pow(micPeak / 32768.0, 0.55), 0.0, 1.0) : 0.0;
                var prevSys = Volatile.Read(ref _currentSystemLevel);
                var prevMic = Volatile.Read(ref _currentMicLevel);
                Volatile.Write(ref _currentSystemLevel, normSys >= prevSys ? normSys : prevSys * 0.65);
                Volatile.Write(ref _currentMicLevel, normMic >= prevMic ? normMic : prevMic * 0.65);

                try
                {
                    _pcmStream.Write(byteChunk, 0, byteChunk.Length);
                    emittedFrames += framesToWrite;
                }
                catch
                {
                    break;
                }
            }
        }

        private static void DrainQueueIntoBuffer(ConcurrentQueue<short[]> queue, Queue<short> pending, int maxSamples)
        {
            while (queue.TryDequeue(out var chunk))
            {
                foreach (var s in chunk)
                    pending.Enqueue(s);
            }

            while (pending.Count > maxSamples)
                pending.Dequeue();
        }

        private static short[] ConvertNativePacketTo48kStereoPcm16(
            IntPtr dataPtr,
            int numFrames,
            int srcRate,
            int srcChannels,
            int srcBits,
            bool srcIsFloat,
            bool isSilent)
        {
            if (srcRate <= 0) srcRate = TargetSampleRate;
            if (srcChannels <= 0) srcChannels = 2;

            var outFrames = Math.Max(1, (int)Math.Round(numFrames * (double)TargetSampleRate / srcRate));
            var result = new short[outFrames * TargetChannels];
            if (isSilent || dataPtr == IntPtr.Zero)
                return result;

            var srcSampleCount = numFrames * srcChannels;
            var left = new float[numFrames];
            var right = new float[numFrames];

            if (srcIsFloat && srcBits == 32)
            {
                var raw = new float[srcSampleCount];
                Marshal.Copy(dataPtr, raw, 0, srcSampleCount);
                for (var f = 0; f < numFrames; f++)
                {
                    left[f] = raw[f * srcChannels];
                    right[f] = srcChannels > 1 ? raw[f * srcChannels + 1] : left[f];
                }
            }
            else if (srcBits == 16)
            {
                var raw = new short[srcSampleCount];
                Marshal.Copy(dataPtr, raw, 0, srcSampleCount);
                for (var f = 0; f < numFrames; f++)
                {
                    left[f] = raw[f * srcChannels] / 32768f;
                    right[f] = srcChannels > 1 ? raw[f * srcChannels + 1] / 32768f : left[f];
                }
            }
            else
            {
                return result;
            }

            for (var of = 0; of < outFrames; of++)
            {
                var srcPos = of * (double)(numFrames - 1) / Math.Max(1, outFrames - 1);
                var idx = Math.Clamp((int)srcPos, 0, numFrames - 1);
                result[of * 2] = (short)Math.Clamp((int)(left[idx] * 32767f), short.MinValue, short.MaxValue);
                result[of * 2 + 1] = (short)Math.Clamp((int)(right[idx] * 32767f), short.MinValue, short.MaxValue);
            }

            return result;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            StopAndFlush();
            _disposed = true;
            _cts.Dispose();
        }
    }

    // ==================== CORE AUDIO WASAPI COM INTEROP ====================

    private enum EDataFlow { Render = 0, Capture = 1, All = 2 }
    private enum ERole { Console = 0, Multimedia = 1, Communications = 2 }

    private const uint DEVICE_STATE_ACTIVE = 0x00000001;
    private const uint STGM_READ = 0x00000000;
    private const uint CLSCTX_ALL = 23;
    private const ushort VT_LPWSTR = 31;

    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

    private const ushort WAVE_FORMAT_PCM = 1;
    private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    private static IMMDeviceEnumerator? CreateDeviceEnumerator()
    {
        var comType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
        return comType is not null ? Activator.CreateInstance(comType) as IMMDeviceEnumerator : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
        public PROPERTYKEY(Guid id, uint p) { fmtid = id; pid = p; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr ptrValue;
        public IntPtr ptrValue2;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId(out IntPtr ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT propvar);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDurationHns, long periodicityHns, IntPtr pFormat, [MarshalAs(UnmanagedType.LPStruct)] Guid audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }
}
