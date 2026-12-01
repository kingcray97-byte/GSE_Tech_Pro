using System.Runtime.InteropServices;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Core.Models;

namespace GseTechPro.Scope;

/// <summary>
/// Hantek 6074BE 4-channel automotive USB oscilloscope wrapper (ADR-011 §1/§3).
/// P/Invokes the x64 <c>HTHardDll.dll</c> and <c>HTSoftDll.dll</c> per the published headers in
/// <c>Reference/HT6074BE_SDK/HeadFiles_UTF8/</c>. Converts raw 8-bit/WORD ADC samples into
/// probe-corrected volts using the device's calibration readback and each channel's
/// <see cref="ScopeChannelConfig.ProbeMultiplier"/>.
/// </summary>
public sealed class Hantek6074BeDevice : IScopeDevice
{
    public const string HardDllName = "HTHardDll.dll";
    public const string SoftDllName = "HTSoftDll.dll";
    public const int MaxChannelCount = 4;
    public const int MaxSupportedDevices = 32;

    // DefMacro.h constants
    private const ushort CouplingDc = 0;
    private const ushort CouplingAc = 1;
    private const ushort TriggerModeEdge = 0;
    private const ushort TriggerSlopeRise = 0;
    private const ushort TriggerSlopeFall = 1;
    private const ushort YtNormal = 0;
    private const ushort DefaultLeverPos = 128; // Mid-scale zero level (0..255)
    // DefMacro.h defines NEW_CAL_LEVEL_LEN = 400 (the nLen request argument passed to dsoHTReadCalibrationData),
    // but the CHS SDK PDF documents that the zero-level calibration buffer requires length 577, the SDK VB demo
    // (DeclareGlobalVal.bas:53) declares CalLevel(578) (579 elements), and the x64 HTHardDll.dll writes ~577
    // ushorts even when nLen = 400 is passed. Allocate 600 ushorts so the native write can never overrun the
    // managed heap while still passing the documented 400 request length.
    internal const ushort CalibrationLevelRequestLen = 400; // NEW_CAL_LEVEL_LEN in DefMacro.h
    internal const ushort CalibrationLevelLen = 600;        // >= 578 (SDK demo CalLevel(578) / 577 in CHS SDK doc)
    internal const ushort AmpCalibrationLen = 578;          // Start.bas pAmpLevel length

    // Table 3 of SDK_HTHardDLL-EN.pdf: V/div per voltage base index (0..11) at 1:1 probe
    private static readonly double[] VoltDivTable =
    [
        0.002, // 0: 2 mV/div  (16 mV full-scale across 8 vertical divisions)
        0.005, // 1: 5 mV/div  (40 mV)
        0.010, // 2: 10 mV/div (80 mV)
        0.020, // 3: 20 mV/div (160 mV)
        0.050, // 4: 50 mV/div (400 mV)
        0.100, // 5: 100 mV/div (800 mV)
        0.200, // 6: 200 mV/div (1.6 V)
        0.500, // 7: 500 mV/div (4.0 V)
        1.000, // 8: 1 V/div    (8.0 V)
        2.000, // 9: 2 V/div    (16.0 V)
        5.000, // 10: 5 V/div   (40.0 V)
        10.00, // 11: 10 V/div  (80.0 V)
    ];

    // Lever position (0..255) that puts the 0 V level on the zero code (127) per volts/div index, measured on
    // CH1 of one 6074BE with the CAL output (1 kHz, 0 to +2 V) on 2026-11-26. Ranges not listed use DefaultLeverPos.
    // 0.5 V/div (±2 V) = 124, 1 V/div (±4 V) = 126, 2 V/div (±5 V) = 125, 5 V/div (±10 V) = 127.
    private static readonly IReadOnlyDictionary<ushort, ushort> ZeroLeverByVoltDivIndex = new Dictionary<ushort, ushort>
    {
        [7] = 124,
        [8] = 126,
        [9] = 124,
        [10] = 127,
    };

    // Gain per volts/div index so the CAL output (50 % duty square, 0 V low) reads 2.038 V peak-to-peak. The reference
    // is a DMM DC reading of 1.0191 V (average = high / 2) taken on 2026-11-26 with the scope's 50.00 % duty. Measured
    // on CH1 of one 6074BE; applied on top of dsoHTSetAmpCalibrate, which left the range errors at −4 % to +8 %.
    private static readonly IReadOnlyDictionary<ushort, double> AmpGainByVoltDivIndex = new Dictionary<ushort, double>
    {
        [7] = 1.0393,
        [8] = 1.0478,
        [9] = 1.0149,
        [10] = 0.9281,
    };

    // Table 1 of SDK_HTHardDLL-EN.pdf: timebase (s/div) per index (0..35)
    private static readonly double[] TimeDivTable =
    [
        2e-9, 5e-9, 10e-9, 20e-9, 50e-9, 100e-9, 200e-9, 500e-9,
        1e-6, 2e-6, 5e-6, 10e-6, 20e-6, 50e-6, 100e-6, 200e-6, 500e-6,
        1e-3, 2e-3, 5e-3, 10e-3, 20e-3, 50e-3, 100e-3, 200e-3, 500e-3,
        1.0, 2.0, 5.0, 10.0, 20.0, 50.0, 100.0, 200.0, 500.0, 1000.0,
    ];

    private readonly object _sync = new();
    private readonly ushort _deviceIndex;
    private readonly Dictionary<int, ScopeChannelConfig> _channelConfigs = new();
    private readonly ushort[] _calibrationLevels = new ushort[CalibrationLevelLen];
    private readonly ushort[] _ampCalibration = new ushort[AmpCalibrationLen];

    private volatile bool _isConnected;
    private volatile bool _stopRequested;
    private ScopeCapture? _lastCapture;
    private bool _lastCaptureTriggered = true;
    private bool _lastCaptureOutOfRange;

    public Hantek6074BeDevice(ushort deviceIndex = 0, string? displayName = null)
    {
        if (deviceIndex >= MaxSupportedDevices)
            throw new ArgumentOutOfRangeException(nameof(deviceIndex), deviceIndex, "Hantek device index must be 0..31.");

        _deviceIndex = deviceIndex;
        Name = string.IsNullOrWhiteSpace(displayName)
            ? $"Hantek 6074BE (#{deviceIndex})"
            : displayName;

        for (int i = 0; i < AmpCalibrationLen; i++)
            _ampCalibration[i] = 1024; // 1024 = 1.0x unity gain per Hantek SDK

        for (int ch = 1; ch <= MaxChannelCount; ch++)
        {
            _channelConfigs[ch] = new ScopeChannelConfig
            {
                Channel = ch,
                VoltageRangeVolts = 8.0,
                Coupling = ScopeCoupling.Dc,
                ProbeMultiplier = 1.0,
                CurrentScaleAmpsPerVolt = 0.0,
            };
        }
    }

    /// <summary>Zero-based Hantek SDK device slot (0..31).</summary>
    public ushort DeviceIndex => _deviceIndex;

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public ScopeDeviceKind Kind => ScopeDeviceKind.Hantek;

    /// <inheritdoc />
    public bool IsSimulated => false;

    /// <inheritdoc />
    public bool IsConnected => _isConnected;

    /// <inheritdoc />
    public int ChannelCount => MaxChannelCount;

    /// <summary>
    /// Discovers attached Hantek 6074BE oscilloscopes. <c>dsoHTSearchDevice</c> gives the count (0 = none);
    /// each of the 32 slots is then checked with <c>dsoHTDeviceConnect</c>, as the SDK demos do
    /// (<c>Code Demo/VCDSO/Hard.cpp</c>, <c>Code Demo/QTDSO/Hard.cpp</c>). Returns an empty list if
    /// <c>HTHardDll.dll</c> is not installed or no hardware is plugged in.
    /// </summary>
    public static IReadOnlyList<ScopeDeviceInfo> DiscoverDevices()
    {
        if (!IsSdkPresent())
            return Array.Empty<ScopeDeviceInfo>();

        try
        {
            // The x64 DLL writes one entry per slot: 1 = device present, 0 = empty (measured 2026-11-30 with
            // one 6074BE attached). It is only used for the count; slot presence comes from dsoHTDeviceConnect.
            short[] devInfo = new short[MaxSupportedDevices];
            ushort count = NativeMethods.dsoHTSearchDevice(devInfo);
            return PresentSlots(count, static idx => NativeMethods.dsoHTDeviceConnect(idx) != 0)
                .Select(static idx => new ScopeDeviceInfo
                {
                    Id = $"hantek-{idx}",
                    Name = $"Hantek 6074BE (#{idx})",
                    Kind = ScopeDeviceKind.Hantek,
                    ChannelCount = MaxChannelCount,
                    Serial = $"HT6074BE-{idx:D2}",
                    IsSimulated = false,
                })
                .ToList();
        }
        catch (Exception ex) when (
            ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or SEHException)
        {
            return Array.Empty<ScopeDeviceInfo>();
        }
    }

    /// <summary>
    /// The SDK slots (0..31) that answer <paramref name="isConnected"/>, stopping once <paramref name="searchCount"/>
    /// devices are found. A search count of 0 means no device, so no slot is checked.
    /// </summary>
    internal static IReadOnlyList<ushort> PresentSlots(int searchCount, Func<ushort, bool> isConnected)
    {
        var slots = new List<ushort>();
        if (searchCount <= 0)
            return slots;
        for (ushort idx = 0; idx < MaxSupportedDevices && slots.Count < searchCount; idx++)
        {
            if (isConnected(idx))
                slots.Add(idx);
        }
        return slots;
    }

    /// <summary>Checks whether <c>HTHardDll.dll</c> can be resolved on this system.</summary>
    public static bool IsSdkPresent()
    {
        try
        {
            string localPath = Path.Combine(AppContext.BaseDirectory, HardDllName);
            if (File.Exists(localPath) && NativeLibrary.TryLoad(localPath, out nint handle))
            {
                NativeLibrary.Free(handle);
                return true;
            }

            if (NativeLibrary.TryLoad(HardDllName, typeof(Hantek6074BeDevice).Assembly, null, out nint sysHandle))
            {
                NativeLibrary.Free(sysHandle);
                return true;
            }
        }
        catch
        {
            // Never throw from a probe check
        }

        return false;
    }

    /// <inheritdoc />
    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_isConnected)
            return Task.CompletedTask;

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsSdkPresent())
            {
                throw new InvalidOperationException(
                    $"Hantek 6074BE device not found: '{HardDllName}' (x64) is not installed.");
            }

            try
            {
                short[] devInfo = new short[MaxSupportedDevices];
                for (int i = 0; i < devInfo.Length; i++)
                    devInfo[i] = -1;

                _ = NativeMethods.dsoHTSearchDevice(devInfo);
                if (NativeMethods.dsoHTDeviceConnect(_deviceIndex) == 0)
                {
                    throw new InvalidOperationException(
                        $"Hantek 6074BE device not found at index {_deviceIndex}. Check USB connection and driver.");
                }

                if (NativeMethods.dsoInitHard(_deviceIndex) == 0)
                {
                    throw new InvalidOperationException(
                        $"Hantek 6074BE at index {_deviceIndex} failed hardware initialization (dsoInitHard).");
                }

                _ = NativeMethods.dsoHTADCCHModGain(_deviceIndex, MaxChannelCount);

                lock (_sync)
                {
                    // Pass the documented request length (400 <= _calibrationLevels.Length = 600) into the
                    // oversized buffer so HTHardDll.dll's ~577-ushort calibration write cannot overflow.
                    _ = NativeMethods.dsoHTReadCalibrationData(
                        _deviceIndex,
                        _calibrationLevels,
                        Math.Min(CalibrationLevelRequestLen, (ushort)_calibrationLevels.Length));
                    _ = NativeMethods.dsoHTRDAmpCali(_deviceIndex, _ampCalibration, AmpCalibrationLen);
                    _isConnected = true;
                }
            }
            catch (Exception ex) when (
                ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or SEHException)
            {
                throw new InvalidOperationException(
                    $"Hantek 6074BE device not found or SDK failed to load: {ex.Message}", ex);
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task DisconnectAsync()
    {
        lock (_sync)
        {
            _stopRequested = true;
            _isConnected = false;
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ConfigureChannelAsync(
        int channel,
        ScopeChannelConfig config,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(config);
        ValidateChannelIndex(channel);

        lock (_sync)
        {
            _channelConfigs[channel] = config with { Channel = channel };
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StartCaptureAsync(
        ScopeCaptureRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);

        if (!_isConnected)
            throw new InvalidOperationException("Hantek 6074BE is not connected. Call ConnectAsync first.");
        if (request.Channels is null || request.Channels.Count == 0)
            throw new ArgumentException("At least one channel must be enabled in ScopeCaptureRequest.", nameof(request));
        if (request.SampleRateHz < 1)
            throw new ArgumentOutOfRangeException(nameof(request), "SampleRateHz must be >= 1.");
        if (!double.IsFinite(request.TimebaseSecondsPerDivision) || request.TimebaseSecondsPerDivision <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(request), "TimebaseSecondsPerDivision must be a finite positive value.");

        foreach (var ch in request.Channels)
            ValidateChannelIndex(ch.Channel);

        return Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            _stopRequested = false;

            if (NativeMethods.dsoHTDeviceConnect(_deviceIndex) == 0)
            {
                _isConnected = false;
                throw new InvalidOperationException("Hantek 6074BE device not found (unplugged before capture).");
            }

            ushort timeDivIndex = SelectTimeDivIndex(request.TimebaseSecondsPerDivision);
            ushort trigChannelZeroBased = (ushort)Math.Clamp(request.TriggerChannel - 1, 0, MaxChannelCount - 1);
            ushort trigSlope = request.TriggerMode == ScopeTriggerMode.Falling ? TriggerSlopeFall : TriggerSlopeRise;

            var relay = new HantekRelayControl
            {
                bCHEnable = new uint[MaxChannelCount],
                nCHVoltDIV = new ushort[MaxChannelCount],
                nCHCoupling = new ushort[MaxChannelCount],
                bCHBWLimit = new uint[MaxChannelCount],
                nTrigSource = trigChannelZeroBased,
                bTrigFilt = 0,
                nALT = 0,
            };

            ushort chMask = 0;
            double[] channelVoltDivs = new double[MaxChannelCount];
            double[] channelProbeScales = new double[MaxChannelCount];

            lock (_sync)
            {
                foreach (var chCfg in request.Channels)
                {
                    _channelConfigs[chCfg.Channel] = chCfg;
                }

                for (int i = 0; i < MaxChannelCount; i++)
                {
                    int chNum = i + 1;
                    bool enabled = request.Channels.Any(c => c.Channel == chNum);
                    var cfg = _channelConfigs[chNum];

                    double probeScale = double.IsFinite(cfg.ProbeMultiplier) && cfg.ProbeMultiplier > 0.0
                        ? cfg.ProbeMultiplier
                        : 1.0;
                    double bncRange = Math.Max(0.008, cfg.VoltageRangeVolts / probeScale);
                    ushort voltDivIdx = SelectVoltDivIndex(bncRange);

                    relay.bCHEnable[i] = enabled ? 1u : 0u;
                    relay.nCHVoltDIV[i] = voltDivIdx;
                    relay.nCHCoupling[i] = cfg.Coupling == ScopeCoupling.Ac ? CouplingAc : CouplingDc;
                    relay.bCHBWLimit[i] = 0u;

                    channelVoltDivs[i] = VoltDivTable[voltDivIdx];
                    channelProbeScales[i] = probeScale;

                    if (enabled)
                        chMask |= (ushort)(1 << i);
                }
            }

            // Same zero level the samples are converted with (255 - DefaultLeverPos = 127), so the trigger
            // threshold lands where the displayed voltage says it does.
            ushort trigPos = ComputeTriggerLevelCounts(
                request.TriggerLevelVolts,
                channelVoltDivs[trigChannelZeroBased],
                channelProbeScales[trigChannelZeroBased],
                zeroCode: 127);

            // Seed with the requested sample rate before dsoHTSetSampleRate; re-derive from the actual
            // hardware rate once dsoHTSetSampleRate reports the timebase-locked ADC rate.
            var (initialSampleCount, initialAlignedBufferLen) = ResolveCaptureSampleCounts(
                request.SampleCount,
                request.TimebaseSecondsPerDivision,
                request.SampleRateHz,
                request.Channels.Count);

            var control = new HantekControlData
            {
                nCHSet = chMask == 0 ? (ushort)0x0F : chMask,
                nTimeDIV = timeDivIndex,
                nTriggerSource = trigChannelZeroBased,
                nHTriggerPos = 50,
                nVTriggerPos = trigPos,
                nTriggerSlope = trigSlope,
                nBufferLen = initialAlignedBufferLen,
                nReadDataLen = initialAlignedBufferLen,
                nAlreadyReadLen = 0,
                nALT = 0,
                nETSOpen = 0,
                nDriverCode = 0,
                nLastAddress = 0,
                nFPGAVersion = NativeMethods.dsoGetFPGAVersion(_deviceIndex),
            };

            _ = NativeMethods.dsoHTSetSampleRate(_deviceIndex, YtNormal, ref relay, ref control);
            // The hardware rate follows the time/div step, not the requested rate (SDK_HTHardDLL-EN, Table 1).
            // Stamp the capture with what the device reports so frequency/timing measurements are right, and
            // derive the 10-division sample count from the actual rate when request.SampleCount is null.
            int actualSampleRateHz = ResolveSampleRateHz(TryGetDeviceSampleRate(_deviceIndex), request.SampleRateHz);
            var (requestedSampleCount, alignedBufferLen) = ResolveCaptureSampleCounts(
                request.SampleCount,
                request.TimebaseSecondsPerDivision,
                actualSampleRateHz,
                request.Channels.Count);
            control.nBufferLen = alignedBufferLen;
            control.nReadDataLen = alignedBufferLen;

            _ = NativeMethods.dsoHTSetCHAndTrigger(_deviceIndex, ref relay, timeDivIndex);
            _ = NativeMethods.dsoHTSetRamAndTrigerControl(_deviceIndex, timeDivIndex, control.nCHSet, trigChannelZeroBased, 0);
            _ = NativeMethods.dsoHTSetHTriggerLength(_deviceIndex, ref control, MaxChannelCount);

            ushort[] chPosArray = new ushort[MaxChannelCount];
            for (ushort ch = 0; ch < MaxChannelCount; ch++)
            {
                ushort leverPos = ZeroLeverByVoltDivIndex.TryGetValue(relay.nCHVoltDIV[ch], out var zeroLever) ? zeroLever : DefaultLeverPos;
                chPosArray[ch] = leverPos;
                _ = NativeMethods.dsoHTSetCHPos(_deviceIndex, relay.nCHVoltDIV[ch], leverPos, ch, MaxChannelCount);
            }

            _ = NativeMethods.dsoHTSetAmpCalibrate(_deviceIndex, control.nCHSet, timeDivIndex, relay.nCHVoltDIV, chPosArray);

            _ = NativeMethods.dsoHTSetVTriggerLevel(_deviceIndex, trigPos, 4);
            _ = NativeMethods.dsoHTSetTrigerMode(_deviceIndex, TriggerModeEdge, trigSlope, CouplingDc);

            // Bit 0: Auto trigger (when TriggerMode == None), Bit 2: stop after this collect (4)
            ushort startControl = request.TriggerMode == ScopeTriggerMode.None
                ? (ushort)(0x01 | 0x04)
                : (ushort)0x04;

            if (NativeMethods.dsoHTStartCollectData(_deviceIndex, startControl) == 0)
                throw new InvalidOperationException("Hantek 6074BE failed to start data collection (dsoHTStartCollectData).");

            _ = NativeMethods.dsoHTStartTrigger(_deviceIndex);

            // Poll dsoHTGetState until bit 1 (0x02 = collection finished) is set or timeout
            bool triggered = false;
            bool finished = false;
            var deadline = DateTime.UtcNow + CaptureTimeout(request.TimebaseSecondsPerDivision);

            while (DateTime.UtcNow < deadline && !_stopRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (NativeMethods.dsoHTDeviceConnect(_deviceIndex) == 0)
                {
                    _isConnected = false;
                    throw new InvalidOperationException("Hantek 6074BE unplugged during capture.");
                }

                ushort state = NativeMethods.dsoHTGetState(_deviceIndex);
                if ((state & 0x01) != 0)
                    triggered = true;
                if ((state & 0x02) != 0)
                {
                    finished = true;
                    break;
                }

                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
            }

            if (!finished && !_stopRequested)
            {
                // Force trigger so block read completes and gets marked NoTrigger if needed
                _ = NativeMethods.dsoHTForceTrigger(_deviceIndex);
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }

            ushort[] ch1Raw = new ushort[alignedBufferLen];
            ushort[] ch2Raw = new ushort[alignedBufferLen];
            ushort[] ch3Raw = new ushort[alignedBufferLen];
            ushort[] ch4Raw = new ushort[alignedBufferLen];

            if (NativeMethods.dsoHTGetData(_deviceIndex, ch1Raw, ch2Raw, ch3Raw, ch4Raw, ref control) == 0)
            {
                _isConnected = false;
                throw new InvalidOperationException("Failed to read capture buffer from Hantek 6074BE (dsoHTGetData).");
            }

            ushort[][] rawArrays = [ch1Raw, ch2Raw, ch3Raw, ch4Raw];
            var resultChannels = new Dictionary<int, double[]>(request.Channels.Count);
            bool anyOutOfRange = false;

            foreach (var chCfg in request.Channels)
            {
                int chIdx = chCfg.Channel - 1;
                // dsoHTSetCHPos maps the lever position (see ZeroLeverByVoltDivIndex) to the DAC; the 0 V level then sits on code 127.
                ushort zeroCode = 127;

                // Hardware amplitude calibration is applied by dsoHTSetAmpCalibrate during capture setup
                // (SDK_HTHardDLL-EN.pdf §26, Table 4); AmpGainByVoltDivIndex corrects the residual error on top of it.
                var (volts, clipped) = ConvertRawCountsToVolts(
                    rawArrays[chIdx],
                    requestedSampleCount,
                    zeroCode: zeroCode,
                    channelVoltDivs[chIdx],
                    channelProbeScales[chIdx],
                    amplitudeCalibrationFactor: AmpGainByVoltDivIndex.TryGetValue(relay.nCHVoltDIV[chIdx], out var ampGain) ? ampGain : 1.0);

                resultChannels[chCfg.Channel] = volts;
                if (clipped)
                    anyOutOfRange = true;
            }

            var capture = new ScopeCapture
            {
                SampleCount = requestedSampleCount,
                SampleRateHz = actualSampleRateHz,
                TimebaseSecondsPerDivision = request.TimebaseSecondsPerDivision,
                CapturedAt = Clock.UtcNow,
                IsSimulated = false,
                Channels = resultChannels,
            };

            lock (_sync)
            {
                _lastCapture = capture;
                _lastCaptureTriggered = request.TriggerMode == ScopeTriggerMode.None || triggered;
                _lastCaptureOutOfRange = anyOutOfRange;
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task StopCaptureAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _stopRequested = true;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<ScopeCapture> ReadCaptureAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (_lastCapture is null)
                throw new InvalidOperationException("No capture is available. Call StartCaptureAsync first.");
            return Task.FromResult(_lastCapture);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ScopeMeasurement>> ComputeMeasurementsAsync(
        int channel,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateChannelIndex(channel);

        ScopeCapture capture;
        ScopeChannelConfig config;
        bool triggered;
        bool outOfRange;

        lock (_sync)
        {
            if (_lastCapture is null)
                throw new InvalidOperationException("No capture is available. Call StartCaptureAsync first.");
            capture = _lastCapture;
            triggered = _lastCaptureTriggered;
            outOfRange = _lastCaptureOutOfRange;
            config = _channelConfigs.TryGetValue(channel, out var c)
                ? c
                : new ScopeChannelConfig { Channel = channel, VoltageRangeVolts = 8.0 };
        }

        if (!capture.Channels.TryGetValue(channel, out var samples))
            throw new InvalidOperationException($"Channel {channel} was not part of the last capture.");

        return Task.Run<IReadOnlyList<ScopeMeasurement>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return WaveformMath.ComputeMeasurements(
                samples,
                capture.SampleRateHz,
                config,
                channel,
                isSimulated: false,
                noTrigger: !triggered,
                outOfRange: outOfRange);
        }, cancellationToken);
    }

    /// <summary>
    /// Converts raw Hantek 8-bit/WORD ADC counts (0..255) to probe-corrected volts using the
    /// calibrated 0 V ADC midpoint <paramref name="zeroCode"/>:
    /// <c>(raw - zeroCode) * 8 * VoltDiv / 255 * ampCalibration * ProbeMultiplier</c>.
    /// </summary>
    public static (double[] Volts, bool Clipped) ConvertRawCountsToVolts(
        ReadOnlySpan<ushort> rawCounts,
        int sampleCount,
        ushort zeroCode,
        double voltDivVolts,
        double probeMultiplier,
        double amplitudeCalibrationFactor = 1.0)
    {
        int count = Math.Min(sampleCount, rawCounts.Length);
        double[] volts = new double[count];
        double zeroCodeVal = zeroCode;
        double scalePerCount = (8.0 * voltDivVolts / 255.0)
            * (double.IsFinite(amplitudeCalibrationFactor) && amplitudeCalibrationFactor > 0.0 ? amplitudeCalibrationFactor : 1.0)
            * (double.IsFinite(probeMultiplier) && probeMultiplier > 0.0 ? probeMultiplier : 1.0);

        bool clipped = false;
        for (int i = 0; i < count; i++)
        {
            ushort raw = (ushort)(rawCounts[i] & 0xFF);
            if (raw == 0 || raw == 255)
                clipped = true;

            volts[i] = (raw - zeroCodeVal) * scalePerCount;
        }

        return (volts, clipped);
    }

    // Superseded by GetCalibratedZeroCode (retained for reference).
    private ushort GetCalibratedLeverPos(ushort chZeroBased, ushort voltDivIndex)
    {
        lock (_sync)
        {
            int idx = chZeroBased * 12 + voltDivIndex;
            if (idx >= 0 && idx < _calibrationLevels.Length)
            {
                ushort cal = _calibrationLevels[idx];
                if (cal is > 32 and < 224)
                    return cal;
            }
        }
        return DefaultLeverPos;
    }

    private double GetAmplitudeCalibrationFactor(int chZeroBased, ushort voltDivIndex)
    {
        lock (_sync)
        {
            int idx = chZeroBased * 12 + voltDivIndex;
            if (idx >= 0 && idx < _ampCalibration.Length)
            {
                ushort amp = _ampCalibration[idx];
                if (amp is > 512 and < 2048)
                    return amp / 1024.0;
            }
        }
        return 1.0;
    }

    /// <summary>
    /// Sample rate to stamp on a capture: the rate the device reports after <c>dsoHTSetSampleRate</c>, or the
    /// requested rate when the SDK gives nothing usable (old DLL without the export, zero, NaN).
    /// </summary>
    internal static int ResolveSampleRateHz(double? deviceReportedHz, int requestedHz)
    {
        if (deviceReportedHz is double hz && double.IsFinite(hz) && hz >= 1.0 && hz <= int.MaxValue)
            return (int)Math.Round(hz, MidpointRounding.AwayFromZero);
        return requestedHz;
    }

    /// <summary>
    /// How long to wait for a block capture: one 10-division sweep, twice over, plus 1 s of USB/trigger margin,
    /// never less than the old 2 s and capped at 60 s. A fixed 2 s cut off slow timebases (1 s/div = 10 s sweep).
    /// </summary>
    internal static TimeSpan CaptureTimeout(double timebaseSecondsPerDivision)
    {
        double sweep = double.IsFinite(timebaseSecondsPerDivision) && timebaseSecondsPerDivision > 0
            ? timebaseSecondsPerDivision * 10.0
            : 0.0;
        return TimeSpan.FromSeconds(Math.Clamp(sweep * 2.0 + 1.0, 2.0, 60.0));
    }

    private static double? TryGetDeviceSampleRate(ushort deviceIndex)
    {
        try
        {
            return NativeMethods.dsoGetSampleRate(deviceIndex);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or SEHException)
        {
            return null;
        }
    }

    /// <summary>
    /// Derives the per-channel sample count and 512-sample-aligned SDK buffer length (<c>nBufferLen</c>).
    /// When <paramref name="explicitSampleCount"/> is null, derives a 10-division sweep from
    /// <paramref name="timebaseSecondsPerDivision"/> and <paramref name="actualSampleRateHz"/> (the hardware-reported
    /// sample rate after <c>dsoHTSetSampleRate</c>). Clamped to <c>[512, WaveformFile.MaxTotalSamples / enabledChannelCount]</c>.
    /// </summary>
    internal static (int RequestedSampleCount, uint AlignedBufferLen) ResolveCaptureSampleCounts(
        int? explicitSampleCount,
        double timebaseSecondsPerDivision,
        int actualSampleRateHz,
        int enabledChannelCount)
    {
        long rawSamples = explicitSampleCount ?? (long)Math.Round(
            timebaseSecondsPerDivision * 10.0 * actualSampleRateHz,
            MidpointRounding.AwayFromZero);

        int maxPerChannel = WaveformFile.MaxTotalSamples / Math.Max(1, enabledChannelCount);
        int requestedSampleCount = (int)Math.Clamp(rawSamples, 512, maxPerChannel);
        // HTHardDll.h line 25: nBufferLen must be an integer multiple of 512
        uint alignedBufferLen = (uint)(((requestedSampleCount + 511) / 512) * 512);
        return (requestedSampleCount, alignedBufferLen);
    }

    /// <summary>
    /// Selects the Hantek V/div index (0..11 in <see cref="VoltDivTable"/>) for a BNC-referred bipolar
    /// range (<c>±bncBipolarRangeVolts</c>, i.e. <c>2 × bncBipolarRangeVolts</c> peak-to-peak across 8 vertical
    /// divisions = <c>4</c> divisions per polarity). Therefore <c>targetVoltDiv = bncBipolarRangeVolts / 4.0</c>,
    /// so e.g. ±5 V selects 2 V/div (±8 V full span) rather than 1 V/div (±4 V, which would clip between 4–5 V).
    /// </summary>
    internal static ushort SelectVoltDivIndex(double bncBipolarRangeVolts)
    {
        // Bipolar ±Range across 8 vertical divisions (±4 divisions from mid-scale zero) => 2 * Range / 8 = Range / 4
        double targetVoltDiv = Math.Max(0.002, bncBipolarRangeVolts / 4.0);
        for (ushort i = 0; i < VoltDivTable.Length; i++)
        {
            if (VoltDivTable[i] >= targetVoltDiv - 1e-12)
                return i;
        }
        return (ushort)(VoltDivTable.Length - 1);
    }

    private static ushort SelectTimeDivIndex(double timebaseSecondsPerDivision)
    {
        ushort bestIndex = 17; // default 1 ms/div
        double bestDiff = double.MaxValue;
        for (ushort i = 0; i < TimeDivTable.Length; i++)
        {
            double diff = Math.Abs(TimeDivTable[i] - timebaseSecondsPerDivision);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIndex = i;
            }
        }
        return bestIndex;
    }

    private static ushort ComputeTriggerLevelCounts(
        double triggerLevelVolts,
        double voltDiv,
        double probeMultiplier,
        ushort zeroCode)
    {
        double bncTriggerVolts = triggerLevelVolts / (probeMultiplier > 0.0 ? probeMultiplier : 1.0);
        double offsetCounts = (bncTriggerVolts * 255.0) / (8.0 * Math.Max(0.002, voltDiv));
        int pos = (int)Math.Round(zeroCode + offsetCounts, MidpointRounding.AwayFromZero);
        return (ushort)Math.Clamp(pos, 0, 255);
    }

    private static void ValidateChannelIndex(int channel)
    {
        if (channel < 1 || channel > MaxChannelCount)
            throw new ArgumentOutOfRangeException(nameof(channel), channel, $"Channel must be between 1 and {MaxChannelCount}.");
    }

    // ---- Native structures and P/Invoke declarations from HTHardDll.h / HTSoftDll.h / DefMacro.h ----

    [StructLayout(LayoutKind.Sequential)]
    internal struct HantekRelayControl
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxChannelCount)]
        public uint[] bCHEnable;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxChannelCount)]
        public ushort[] nCHVoltDIV;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxChannelCount)]
        public ushort[] nCHCoupling;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxChannelCount)]
        public uint[] bCHBWLimit;

        public ushort nTrigSource;
        public uint bTrigFilt;
        public ushort nALT;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HantekControlData
    {
        public ushort nCHSet;
        public ushort nTimeDIV;
        public ushort nTriggerSource;
        public ushort nHTriggerPos;
        public ushort nVTriggerPos;
        public ushort nTriggerSlope;
        public uint nBufferLen;
        public uint nReadDataLen;
        public uint nAlreadyReadLen;
        public ushort nALT;
        public ushort nETSOpen;
        public ushort nDriverCode;
        public uint nLastAddress;
        public ushort nFPGAVersion;
    }

    internal static class NativeMethods
    {
        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTSearchDevice([Out] short[] pDevInfo);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTDeviceConnect(ushort nDeviceIndex);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoInitHard(ushort nDeviceIndex);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoGetFPGAVersion(ushort nDeviceIndex);

        // HTHardDll.h: DLL_API FLOAT WINAPI dsoGetSampleRate(WORD DeviceIndex);
        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern float dsoGetSampleRate(ushort deviceIndex);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTADCCHModGain(ushort nDeviceIndex, ushort nCHMod);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTReadCalibrationData(ushort nDeviceIndex, [Out] ushort[] pLevel, ushort nLen);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTRDAmpCali(ushort nDeviceIndex, [Out] ushort[] pLevel, ushort nLen);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTSetSampleRate(
            ushort nDeviceIndex,
            ushort nYTFormat,
            ref HantekRelayControl pRelayControl,
            ref HantekControlData pControl);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTSetCHAndTrigger(
            ushort nDeviceIndex,
            ref HantekRelayControl pRelayControl,
            ushort nTimeDIV);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTSetRamAndTrigerControl(
            ushort nDeviceIndex,
            ushort nTimeDiv,
            ushort nCHset,
            ushort nTrigerSource,
            ushort nPeak);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTSetCHPos(
            ushort nDeviceIndex,
            ushort nVoltDIV,
            ushort nPos,
            ushort nCH,
            ushort nCHMode);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTSetAmpCalibrate(
            ushort nDeviceIndex,
            ushort nCHSet,
            ushort nTimeDIV,
            ushort[] nVoltDiv,
            ushort[] pCHPos);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTSetVTriggerLevel(
            ushort nDeviceIndex,
            ushort nPos,
            ushort nSensitivity);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTSetHTriggerLength(
            ushort nDeviceIndex,
            ref HantekControlData pControl,
            ushort nCHMod);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTSetTrigerMode(
            ushort nDeviceIndex,
            ushort nTriggerMode,
            ushort nTriggerSlope,
            ushort nTriggerCouple);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTStartCollectData(ushort nDeviceIndex, ushort nStartControl);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTStartTrigger(ushort nDeviceIndex);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTForceTrigger(ushort nDeviceIndex);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTGetState(ushort nDeviceIndex);

        [DllImport(HardDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern ushort dsoHTGetData(
            ushort nDeviceIndex,
            [Out] ushort[] pCH1Data,
            [Out] ushort[] pCH2Data,
            [Out] ushort[] pCH3Data,
            [Out] ushort[] pCH4Data,
            ref HantekControlData pControl);

        [DllImport(SoftDllName, CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
        public static extern uint dsoSFGetSampleRate(ushort nTimeDIV, ushort nALT, ushort nCHState, ushort nCH);
    }
}
