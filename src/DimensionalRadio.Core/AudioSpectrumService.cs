// 宿主统一的系统音频回环采集与实时频谱分析服务。
// 所有需要频谱的插件共用这一份 WASAPI 回环与 FFT 功率谱，避免重复开采集设备：
// 按需启动（首次有插件读数才开），空闲 3 秒无读者自动停采释放设备。
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DimensionalRadio.Core;

/// <summary>
/// 系统默认输出设备的回环频谱服务：NAudio 回环 → 环形缓冲 → Blackman 窗 FFT → 对数频段功率积分 → 相对 dB 电平。
/// 支持任意频段数（1–64），同帧多插件读取时直接复用最新功率谱，不重复跑 FFT。
/// </summary>
public sealed class AudioSpectrumService : IDisposable
{
    private const int MinimumFftSize = 1024;
    private const int MaximumFftSize = 8192;
    private const double TargetBinWidthHz = 40;
    private const double TiltReferenceHz = 1000;
    private const double TiltDecibelsPerOctave = 3;
    private const float FirstBandEdgeHz = 45f;
    private const float LastBandEdgeHz = 20000f;

    private const double ReferenceDecayDbPerSecond = 12;
    private const double MinimumReferenceMagnitude = 1e-7;
    private const double RelativeRangeDb = 40;

    private const int SilenceAfterMilliseconds = 300;
    private const int IdleStopMilliseconds = 3000;
    private const int ReusePowerWindowMs = 8;
    private const int MinimumRingSize = 4096;
    private const int MaximumBandCount = 64;

    private readonly object _gate = new();
    private readonly Dictionary<int, float[]> _bandEdgesCache = [];
    private readonly Dictionary<int, CachedBandFrame> _bandFrameCache = [];
    private readonly double[] _bandMagnitudes = new double[MaximumBandCount];
    private readonly Timer _idleWatcher;

    private sealed class CachedBandFrame(int bandCount)
    {
        public readonly float[] Levels = new float[bandCount];
        public bool Active;
        public long FftTick;
        public int FftWriteIndex = -1;
    }

    private sealed record MixFormatSignature(int SampleRate, int Channels, int BitsPerSample, WaveFormatEncoding Encoding)
    {
        public static MixFormatSignature From(WaveFormat format) =>
            new(format.SampleRate, format.Channels, format.BitsPerSample, format.Encoding);
    }

    private WasapiRecorder? _capture;
    private BufferedWaveProvider? _sampleBuffer;
    private ISampleProvider? _sampleProvider;
    private float[] _sampleScratch = [];
    private int _captureBlockAlign;
    private string? _activeDeviceId;
    private MixFormatSignature? _activeMixFormat;
    private bool _usingProcessLoopback;
    private bool _starting;
    private bool _disposed;
    private long _retryNotBeforeTick;
    private volatile int _channels = 2;

    private float[] _ring = [];
    private int _writeIndex;
    private int _sampleCount;
    private int _sampleRate;
    private long _lastPacketTick;
    private long _lastReadTick;
    private long _lastFftTick;
    private long _lastSpectrumTick;
    private int _lastFftWriteIndex = -1;
    private double _reference;
    private bool _powerValid;

    private double[] _fftReal = [];
    private double[] _fftImaginary = [];
    private double[] _window = [];
    private double[] _power = [];
    private int _fftSize = MinimumFftSize;
    private int _ringSize = MinimumRingSize;

    public AudioSpectrumService()
    {
        _idleWatcher = new Timer(_ => CheckIdleStop(), null, 2000, 2000);
    }

    /// <summary>
    /// 读取实时频谱电平（0–1），按对数频率等比划分为 destination.Length 个频段。
    /// 返回 true 表示有有效音频输出；静音、刚启动或采集不可用时清空并返回 false。
    /// </summary>
    public bool ReadLevels(Span<float> destination)
    {
        destination.Clear();
        var bandCount = Math.Min(destination.Length, MaximumBandCount);
        if (bandCount <= 0 || _disposed) return false;

        _lastReadTick = Environment.TickCount64;
        EnsureStarted();

        lock (_gate)
        {
            if (_sampleRate <= 0 || _fftSize <= 0) return false;

            var now = Environment.TickCount64;
            if (now - _lastPacketTick > SilenceAfterMilliseconds)
            {
                _powerValid = false;
                AdvanceReference(0, now);
                return false;
            }

            if (_sampleCount < _fftSize) return false;

            // 同帧多插件读数（如桌面频谱 + 媒体卡片同时 60fps 读）直接复用最新功率谱，省一次 FFT。
            var needFft = !_powerValid ||
                          now - _lastFftTick >= ReusePowerWindowMs ||
                          _writeIndex != _lastFftWriteIndex;
            if (needFft)
            {
                var start = (_writeIndex - _fftSize + _ringSize) % _ringSize;
                for (var index = 0; index < _fftSize; index++)
                {
                    _fftReal[index] = _ring[(start + index) % _ringSize] * _window[index];
                    _fftImaginary[index] = 0;
                }

                TransformFft();
                var nyquistBin = _fftSize / 2 - 1;
                for (var bin = 0; bin <= nyquistBin; bin++)
                    _power[bin] = _fftReal[bin] * _fftReal[bin] + _fftImaginary[bin] * _fftImaginary[bin];

                _lastFftTick = now;
                _lastFftWriteIndex = _writeIndex;
                _powerValid = true;
            }

            if (!needFft && _bandFrameCache.TryGetValue(bandCount, out var cached)
                && cached.FftTick == _lastFftTick && cached.FftWriteIndex == _lastFftWriteIndex)
            {
                cached.Levels.AsSpan(0, bandCount).CopyTo(destination);
                return cached.Active;
            }

            var binWidth = _sampleRate / (double)_fftSize;
            var normalization = 4.0 / ((double)_fftSize * _fftSize);
            var edges = ResolveBandEdges(bandCount);
            var peakMagnitude = 0d;

            for (var band = 0; band < bandCount; band++)
            {
                var low = edges[band];
                var high = edges[band + 1];
                var power = IntegrateBandPower(_power, binWidth, low, high);
                var center = Math.Sqrt((double)low * high);
                var magnitude = Math.Sqrt(power * normalization * ResolveTiltPowerGain(center));
                _bandMagnitudes[band] = magnitude;
                peakMagnitude = Math.Max(peakMagnitude, magnitude);
            }

            if (needFft || _reference <= 0)
                AdvanceReference(peakMagnitude, now);

            if (!_bandFrameCache.TryGetValue(bandCount, out cached))
            {
                cached = new CachedBandFrame(bandCount);
                _bandFrameCache[bandCount] = cached;
            }

            var active = false;
            for (var band = 0; band < bandCount; band++)
            {
                var level = ToNormalizedLevel(_bandMagnitudes[band], _reference);
                destination[band] = level;
                cached.Levels[band] = level;
                if (level > 0.001f) active = true;
            }

            cached.Active = active;
            cached.FftTick = _lastFftTick;
            cached.FftWriteIndex = _lastFftWriteIndex;
            return active;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idleWatcher.Dispose();
        Stop();
    }

    private void EnsureStarted()
    {
        lock (_gate)
        {
            if (_disposed || _starting || _capture is not null) return;
            if (Environment.TickCount64 < _retryNotBeforeTick) return;
            _starting = true;
        }

        Task.Run(async () =>
        {
            try
            {
                WasapiRecorder capture;
                string? deviceId = null;
                MixFormatSignature? mixFormatBaseline = null;
                var usingProcessLoopback = false;

                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
                {
                    try
                    {
                        // Win10 20348+ / Win11 优先走进程回环（排除自身进程树），绕开 Oopz/KOOK 等语音软件与声卡驱动的设备级回环冲突。
                        capture = await new WasapiRecorderBuilder()
                            .WithProcessLoopback((uint)Environment.ProcessId, ProcessLoopbackMode.ExcludeTargetProcessTree)
                            .BuildAsync()
                            .ConfigureAwait(false);
                        usingProcessLoopback = true;
                    }
                    catch (Exception processException)
                    {
                        RadioLog.Warn("进程回环采集不可用，回退到默认输出设备回环采集", processException);
                        (capture, deviceId, mixFormatBaseline) = CreateDeviceLoopback();
                    }
                }
                else
                {
                    (capture, deviceId, mixFormatBaseline) = CreateDeviceLoopback();
                }

                capture.DataAvailable += OnDataAvailable;
                capture.RecordingStopped += OnRecordingStopped;

                lock (_gate)
                {
                    if (_disposed || _capture is not null)
                    {
                        capture.DataAvailable -= OnDataAvailable;
                        capture.RecordingStopped -= OnRecordingStopped;
                        capture.Dispose();
                        return;
                    }

                    var format = capture.WaveFormat;
                    if (format.Channels is < 1 or > 32 || format.SampleRate <= 0 || format.BlockAlign <= 0)
                        throw new NotSupportedException($"不支持的回环音频格式：{format}");

                    _capture = capture;
                    _activeDeviceId = deviceId;
                    _usingProcessLoopback = usingProcessLoopback;
                    // 只有基线 MixFormat 核心字段与采集格式一致时才启用看门狗，避免包装差异导致每秒重建循环。
                    _activeMixFormat = mixFormatBaseline is not null &&
                                       mixFormatBaseline == MixFormatSignature.From(format)
                        ? mixFormatBaseline
                        : null;
                    _channels = format.Channels;
                    _captureBlockAlign = format.BlockAlign;
                    _sampleBuffer = new BufferedWaveProvider(
                        format.AsStandardWaveFormat(),
                        TimeSpan.FromSeconds(Math.Max(0.25, 2048d / format.SampleRate)))
                    {
                        ReadFully = false
                    };
                    _sampleProvider = _sampleBuffer.ToSampleProvider();
                    _sampleScratch = new float[1024 * _channels];
                    ConfigureFft(format.SampleRate);
                    ClearSamples();
                    capture.StartRecording();
                }
            }
            catch (Exception exception)
            {
                lock (_gate) _retryNotBeforeTick = Environment.TickCount64 + 1000;
                RadioLog.Warn("共享音频频谱采集启动失败", exception);
            }
            finally
            {
                lock (_gate) _starting = false;
            }
        });
    }

    private void CheckIdleStop()
    {
        if (_disposed) return;

        var shouldStop = false;
        string? activeDeviceId;
        MixFormatSignature? activeMixFormat;
        bool usingProcessLoopback;
        lock (_gate)
        {
            if (_capture is null) return;
            if (Environment.TickCount64 - _lastReadTick > IdleStopMilliseconds)
                shouldStop = true;
            activeDeviceId = _activeDeviceId;
            activeMixFormat = _activeMixFormat;
            usingProcessLoopback = _usingProcessLoopback;
        }

        // 设备回环活跃期间同时监测默认输出设备切换与 MixFormat 变化（如蓝牙切免提 / 虚拟声卡改采样率），变化即重建。
        if (!shouldStop && !usingProcessLoopback && !string.IsNullOrEmpty(activeDeviceId))
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var current = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (!string.Equals(current.ID, activeDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    shouldStop = true;
                }
                else if (activeMixFormat is not null)
                {
                    using var audioClient = current.CreateAudioClient();
                    var currentMix = MixFormatSignature.From(audioClient.MixFormat);
                    if (currentMix != activeMixFormat)
                    {
                        RadioLog.Info($"默认输出设备混音格式已变化（{activeMixFormat} -> {currentMix}），重建频谱采集");
                        shouldStop = true;
                    }
                }
            }
            catch
            {
                // 暂时读不到默认端点或混音格式时保持当前采集，不主动抖动重建。
            }
        }

        if (shouldStop) Stop();
    }

    private static (WasapiRecorder Capture, string DeviceId, MixFormatSignature? MixFormat) CreateDeviceLoopback()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var deviceId = device.ID;
        MixFormatSignature? mixFormat = null;
        try
        {
            using var audioClient = device.CreateAudioClient();
            mixFormat = MixFormatSignature.From(audioClient.MixFormat);
        }
        catch { }
        var capture = new WasapiRecorderBuilder().WithDevice(device).WithLoopbackCapture().Build();
        return (capture, deviceId, mixFormat);
    }

    private void Stop()
    {
        WasapiRecorder? capture;
        lock (_gate)
        {
            capture = _capture;
            _capture = null;
            _activeDeviceId = null;
            _activeMixFormat = null;
            _usingProcessLoopback = false;
            _sampleBuffer = null;
            _sampleProvider = null;
            _sampleScratch = [];
            ClearSamples();
        }

        if (capture is null) return;

        try
        {
            capture.DataAvailable -= OnDataAvailable;
            capture.RecordingStopped -= OnRecordingStopped;
            capture.StopRecording();
            capture.Dispose();
        }
        catch (Exception exception)
        {
            RadioLog.Warn("共享音频频谱采集停止失败", exception);
        }
    }

    private void OnDataAvailable(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags,
        long devicePosition, long qpcPosition)
    {
        lock (_gate)
        {
            if (_ring.Length == 0 || _sampleBuffer is null || _sampleProvider is null || _captureBlockAlign <= 0)
                return;

            var channels = _channels;
            var blockAlign = _captureBlockAlign;
            if (channels <= 0 || buffer.Length < blockAlign) return;

            if ((flags & AudioClientBufferFlags.Silent) != 0)
            {
                var silentFrames = buffer.Length / blockAlign;
                for (var frame = 0; frame < silentFrames; frame++)
                {
                    _ring[_writeIndex] = 0f;
                    _writeIndex = (_writeIndex + 1) % _ringSize;
                    _sampleCount = Math.Min(_sampleCount + 1, _ringSize);
                }
                _lastPacketTick = Environment.TickCount64;
                return;
            }

            var usableLength = buffer.Length - buffer.Length % blockAlign;
            var packet = buffer[..usableLength];
            var chunkLimit = 1024 * blockAlign;
            // 分块喂给 BufferedWaveProvider + ToSampleProvider，兼容 16/24/32-bit PCM 与 Float/Extensible 格式。
            while (!packet.IsEmpty)
            {
                var length = Math.Min(packet.Length, chunkLimit);
                _sampleBuffer.AddSamples(packet[..length]);
                packet = packet[length..];

                int read;
                while ((read = _sampleProvider.Read(_sampleScratch.AsSpan())) > 0)
                {
                    for (var offset = 0; offset + channels <= read; offset += channels)
                    {
                        var sum = 0f;
                        for (var channel = 0; channel < channels; channel++)
                            sum += _sampleScratch[offset + channel];
                        var mono = sum / channels;
                        _ring[_writeIndex] = float.IsFinite(mono) ? Math.Clamp(mono, -1f, 1f) : 0f;
                        _writeIndex = (_writeIndex + 1) % _ringSize;
                        _sampleCount = Math.Min(_sampleCount + 1, _ringSize);
                    }
                }
            }

            _lastPacketTick = Environment.TickCount64;
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs args)
    {
        if (args.Exception is not null)
            RadioLog.Warn("共享音频频谱采集异常停止，将在下次读取时重连", args.Exception);

        WasapiRecorder? stopped = null;
        lock (_gate)
        {
            if (sender is WasapiRecorder capture && ReferenceEquals(_capture, capture))
            {
                _capture = null;
                ClearSamples();
                stopped = capture;
                if (args.Exception is not null)
                    _retryNotBeforeTick = Environment.TickCount64 + 1000;
            }
        }

        if (stopped is null) return;

        // 避免在采集回调线程内同步 Dispose 引发死锁
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                stopped.DataAvailable -= OnDataAvailable;
                stopped.RecordingStopped -= OnRecordingStopped;
                stopped.Dispose();
            }
            catch
            {
                // 忽略已停止设备的清理异常
            }
        });
    }

    private void AdvanceReference(double peakMagnitude, long now)
    {
        var elapsed = _lastSpectrumTick == 0
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(Math.Max(0, now - _lastSpectrumTick));
        _lastSpectrumTick = now;

        var decayed = elapsed > TimeSpan.Zero && _reference > 0
            ? _reference * Math.Pow(10, -ReferenceDecayDbPerSecond * elapsed.TotalSeconds / 20)
            : _reference;

        var updated = Math.Max(peakMagnitude, decayed);
        _reference = updated < MinimumReferenceMagnitude ? 0 : updated;
    }

    private float[] ResolveBandEdges(int bandCount)
    {
        if (_bandEdgesCache.TryGetValue(bandCount, out var cached)) return cached;

        var edges = new float[bandCount + 1];
        var ratio = Math.Pow(LastBandEdgeHz / (double)FirstBandEdgeHz, 1d / bandCount);
        for (var index = 0; index <= bandCount; index++)
            edges[index] = (float)(FirstBandEdgeHz * Math.Pow(ratio, index));

        edges[0] = FirstBandEdgeHz;
        edges[bandCount] = LastBandEdgeHz;
        _bandEdgesCache[bandCount] = edges;
        return edges;
    }

    private void ConfigureFft(int sampleRate)
    {
        var fftSize = ResolveFftSize(sampleRate);
        if (fftSize == _fftSize && _ring.Length != 0 && sampleRate == _sampleRate) return;

        _fftSize = fftSize;
        _sampleRate = sampleRate;
        _ringSize = Math.Max(MinimumRingSize, fftSize * 2);
        _ring = new float[_ringSize];
        _fftReal = new double[_fftSize];
        _fftImaginary = new double[_fftSize];
        _window = CreateWindow(_fftSize);
        _power = new double[_fftSize / 2 + 1];
        _writeIndex = 0;
        _sampleCount = 0;
        _powerValid = false;
    }

    private void ClearSamples()
    {
        _writeIndex = 0;
        _sampleCount = 0;
        _lastPacketTick = 0;
        _lastFftTick = 0;
        _lastSpectrumTick = 0;
        _lastFftWriteIndex = -1;
        _reference = 0;
        _powerValid = false;
    }

    private static int ResolveFftSize(int sampleRate)
    {
        if (sampleRate <= 0) return MinimumFftSize;

        var desired = (int)Math.Ceiling(sampleRate / TargetBinWidthHz);
        var size = MinimumFftSize;
        while (size < desired && size < MaximumFftSize) size <<= 1;
        return Math.Min(size, MaximumFftSize);
    }

    private static double[] CreateWindow(int fftSize)
    {
        var window = new double[fftSize];
        for (var index = 0; index < fftSize; index++)
        {
            var phase = 2 * Math.PI * index / (fftSize - 1);
            window[index] = 0.42 - 0.5 * Math.Cos(phase) + 0.08 * Math.Cos(2 * phase);
        }
        return window;
    }

    private static double ResolveTiltPowerGain(double frequencyHz) =>
        !double.IsFinite(frequencyHz) || frequencyHz <= 0
            ? 1
            : Math.Pow(10, TiltDecibelsPerOctave * Math.Log2(frequencyHz / TiltReferenceHz) / 10);

    private static double IntegrateBandPower(ReadOnlySpan<double> powerSpectrum, double binWidthHz,
        double lowHz, double highHz)
    {
        if (powerSpectrum.Length == 0 || !(binWidthHz > 0)) return 0;

        var firstCenter = binWidthHz * 0.5;
        var lastCenter = (powerSpectrum.Length - 0.5) * binWidthHz;
        var low = Math.Clamp(lowHz, firstCenter, lastCenter);
        var high = Math.Clamp(highHz, firstCenter, lastCenter);
        if (high <= low) return InterpolatePower(powerSpectrum, binWidthHz, low);

        var samples = Math.Max(2, (int)Math.Ceiling((high - low) / (binWidthHz * 0.5)) + 1);
        var sum = 0d;
        for (var index = 0; index < samples; index++)
        {
            var frequency = low + (high - low) * index / (samples - 1);
            sum += InterpolatePower(powerSpectrum, binWidthHz, frequency);
        }

        return sum / samples;
    }

    private static double InterpolatePower(ReadOnlySpan<double> powerSpectrum, double binWidthHz, double frequency)
    {
        var position = frequency / binWidthHz - 0.5;
        var lower = (int)Math.Floor(position);
        if (lower < 0) return powerSpectrum[0];
        if (lower >= powerSpectrum.Length - 1) return powerSpectrum[^1];

        var fraction = position - lower;
        return powerSpectrum[lower] + (powerSpectrum[lower + 1] - powerSpectrum[lower]) * fraction;
    }

    private static float ToNormalizedLevel(double magnitude, double reference)
    {
        if (!(magnitude > 0) || !(reference > 0)) return 0f;

        var relativeDb = 20 * Math.Log10(magnitude / reference);
        return (float)Math.Clamp((relativeDb + RelativeRangeDb) / RelativeRangeDb, 0, 1);
    }

    private void TransformFft()
    {
        var target = 0;
        for (var source = 1; source < _fftSize; source++)
        {
            var bit = _fftSize >> 1;
            while ((target & bit) != 0)
            {
                target ^= bit;
                bit >>= 1;
            }

            target ^= bit;
            if (source < target)
            {
                (_fftReal[source], _fftReal[target]) = (_fftReal[target], _fftReal[source]);
                (_fftImaginary[source], _fftImaginary[target]) = (_fftImaginary[target], _fftImaginary[source]);
            }
        }

        for (var length = 2; length <= _fftSize; length <<= 1)
        {
            var angle = -2 * Math.PI / length;
            var stepReal = Math.Cos(angle);
            var stepImaginary = Math.Sin(angle);
            for (var offset = 0; offset < _fftSize; offset += length)
            {
                var rotationReal = 1d;
                var rotationImaginary = 0d;
                var halfLength = length >> 1;
                for (var index = 0; index < halfLength; index++)
                {
                    var evenIndex = offset + index;
                    var oddIndex = evenIndex + halfLength;
                    var oddReal = _fftReal[oddIndex] * rotationReal - _fftImaginary[oddIndex] * rotationImaginary;
                    var oddImaginary = _fftReal[oddIndex] * rotationImaginary + _fftImaginary[oddIndex] * rotationReal;
                    var evenReal = _fftReal[evenIndex];
                    var evenImaginary = _fftImaginary[evenIndex];
                    _fftReal[evenIndex] = evenReal + oddReal;
                    _fftImaginary[evenIndex] = evenImaginary + oddImaginary;
                    _fftReal[oddIndex] = evenReal - oddReal;
                    _fftImaginary[oddIndex] = evenImaginary - oddImaginary;

                    var nextRotationReal = rotationReal * stepReal - rotationImaginary * stepImaginary;
                    rotationImaginary = rotationReal * stepImaginary + rotationImaginary * stepReal;
                    rotationReal = nextRotationReal;
                }
            }
        }
    }
}
