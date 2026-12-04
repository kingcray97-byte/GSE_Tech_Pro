using GseTechPro.Devices.Protocols.J1939;

namespace GseTechPro.Devices.Can.Ecom;

/// <summary>The few ECOM calls the J1939 adapter needs, so tests can stand in for the hardware.</summary>
public interface IEcomCanPort : IDisposable
{
    /// <summary>Opens the adapter. With <paramref name="listenOnly"/> the controller never drives the bus.</summary>
    void Open(int bitrate, bool listenOnly);

    /// <summary>Closes the adapter if it is open.</summary>
    void Close();

    /// <summary>Sends one 29-bit frame. Throws when the adapter refuses it.</summary>
    void Send(uint id, ReadOnlySpan<byte> data);

    /// <summary>The 29-bit frames received since the last call (possibly none).</summary>
    IReadOnlyList<J1939CanFrame> Read();
}

/// <summary><see cref="IEcomCanPort"/> over the vendor library (<see cref="EcomNative"/>).</summary>
public sealed class EcomCanPort : IEcomCanPort
{
    private const int MaxFramesPerRead = 64;

    private readonly uint _serialNumber;
    private nint _handle;

    /// <param name="serialNumber">Adapter serial number, or 0 for the first free ECOM.</param>
    public EcomCanPort(uint serialNumber) => _serialNumber = serialNumber;

    public void Open(int bitrate, bool listenOnly)
    {
        Close();
        var baud = listenOnly
            ? EcomCanBusMonitor.ListenOnlyBaudCode(bitrate)
            : (byte)(EcomCanBusMonitor.ListenOnlyBaudCode(bitrate) & ~EcomNative.CanListenOnly);

        byte error = 0;
        nint handle;
        try
        {
            handle = EcomNative.CANOpen(_serialNumber, baud, ref error);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new InvalidOperationException(EcomDriver.UnavailableReason(ex), ex);
        }

        if (handle == 0 || error != EcomNative.EciNoError)
        {
            if (handle != 0)
                EcomNative.CloseDevice(handle);
            throw new InvalidOperationException($"Could not open the ECOM adapter: {EcomNative.FriendlyError(error)}");
        }
        _handle = handle;

        if (!listenOnly)
        {
            var rc = EcomNative.CANSetupDevice(handle, EcomNative.CanCmdTransmit, EcomNative.CanPropertyAsync);
            if (rc != EcomNative.EciNoError)
            {
                Close();
                throw new InvalidOperationException($"Could not set up ECOM transmit: {EcomNative.FriendlyError(rc)}");
            }
        }
    }

    public void Close()
    {
        var handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0)
        {
            try { EcomNative.CloseDevice(handle); }
            catch (Exception) { /* closing must not throw */ }
        }
    }

    public void Send(uint id, ReadOnlySpan<byte> data)
    {
        if (_handle == 0)
            throw new InvalidOperationException("The ECOM adapter is not open.");
        if (data.Length > 8)
            throw new ArgumentOutOfRangeException(nameof(data), "A classic CAN frame carries at most 8 bytes.");

        Span<byte> d = stackalloc byte[8];
        data.CopyTo(d);
        var message = new EcomNative.EffMessage
        {
            Id = id & 0x1FFF_FFFF,
            Data1 = d[0], Data2 = d[1], Data3 = d[2], Data4 = d[3],
            Data5 = d[4], Data6 = d[5], Data7 = d[6], Data8 = d[7],
            Options = 0, // no remote frame, no self reception
            DataLength = (byte)data.Length,
        };
        var rc = EcomNative.CANTransmitMessageEx(_handle, ref message);
        if (rc == EcomNative.EciNoError)
            return;
        throw new InvalidOperationException(rc == EcomNative.ErrCanTxNoAck
            ? "No ECU acknowledged the ECOM's message. Check the CAN wiring and that the key is ON."
            : $"ECOM transmit failed: {EcomNative.FriendlyError(rc)}");
    }

    public IReadOnlyList<J1939CanFrame> Read()
    {
        var handle = _handle;
        if (handle == 0)
            return Array.Empty<J1939CanFrame>();

        var frames = new List<J1939CanFrame>();
        while (frames.Count < MaxFramesPerRead)
        {
            var eff = new EcomNative.EffMessage();
            if (EcomNative.CANReceiveMessageEx(handle, ref eff) != EcomNative.EciNoError)
                break;
            if ((eff.Options & EcomNative.OptionRemoteFrame) != 0)
                continue;
            var frame = EcomCanBusMonitor.FromExtended(eff, 0);
            frames.Add(new J1939CanFrame(frame.Id, frame.Data));
        }
        return frames;
    }

    public void Dispose() => Close();
}
