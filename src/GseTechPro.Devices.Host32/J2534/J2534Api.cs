using System.Runtime.InteropServices;

namespace GseTechPro.Devices.Host32.J2534;

/// <summary>Published SAE J2534-1 pass-thru protocol identifiers.</summary>
public static class J2534Protocol
{
    // SAE J2534-1 protocol IDs: J1850VPW = 1, J1850PWM = 2.
    public const uint J1850Vpw = 0x01;
    public const uint J1850Pwm = 0x02;
    public const uint Iso9141 = 0x03;
    public const uint Iso14230 = 0x04;
    public const uint Can = 0x05;
    public const uint Iso15765 = 0x06;
    /// <summary>J1708/J1587 (SCI-A engine).</summary>
    public const uint SciAEngine = 0x07;
    public const uint SciATrans = 0x08;
    public const uint SciBEngine = 0x09;
    public const uint SciBTrans = 0x0A;
}

/// <summary>Published SAE J2534-1 transmit flags (PASSTHRU_MSG.TxFlags), Table 11.</summary>
public static class J2534TxFlags
{
    /// <summary>Pad ISO 15765 frames to full length (flow-control/framing indicator).</summary>
    public const uint Iso15765FramePad = 0x00000040;
    public const uint Iso15765AddrType = 0x00000080;
    /// <summary>29-bit CAN identifier (J1939): bit #8 in Table 11.</summary>
    public const uint Can29BitId = 0x00000100;
    /// <summary>PassThruConnect flag: allow both 11-bit and 29-bit CAN identifiers (Table 9).</summary>
    public const uint CanIdBoth = 0x00000800;
}

/// <summary>Published SAE J2534-1 receive-status flags (PASSTHRU_MSG.RxStatus), Table 10.</summary>
public static class J2534RxStatus
{
    /// <summary>0x00010000 set = received message; clear = transmitted.</summary>
    public const uint RxMsg = 0x00010000;
    /// <summary>TX_MSG_TYPE: set on a loopback echo of a message this tool transmitted.</summary>
    public const uint TxMsgType = 0x00000001;
    /// <summary>TX_DONE / TX_INDICATION: a transmit confirmation, not bus data.</summary>
    public const uint TxDone = 0x00000008;
    public const uint Iso15765FirstFrame = 0x02000000;
    public const uint Iso15765ConsecutiveFrame = 0x04000000;
    public const uint StartOfMessage = 0x00800000;
    /// <summary>29-bit CAN identifier (J1939): bit #8 in Table 10.</summary>
    public const uint Can29BitId = 0x00000100;
}

/// <summary>Published SAE J2534-1 PassThruIoctl ids.</summary>
public static class J2534Ioctl
{
    public const uint GetConfig = 0x01;
    public const uint SetConfig = 0x02;
    /// <summary>Battery voltage on DLC pin 16, in millivolts (device id, not channel id).</summary>
    public const uint ReadVbatt = 0x03;
    /// <summary>ISO 9141 / ISO 14230 5-baud wake-up at an address; returns the two key bytes.</summary>
    public const uint FiveBaudInit = 0x04;
    /// <summary>ISO 14230 fast init (25 ms wake-up pattern) plus a StartCommunication exchange.</summary>
    public const uint FastInit = 0x05;
    public const uint ClearRxBuffer = 0x08;
    public const uint AddToFunctMsgLookupTable = 0x0C;
}

/// <summary>Published SAE J2534-1 configuration parameter ids (SCONFIG.Parameter).</summary>
public static class J2534ConfigParam
{
    public const uint DataRate = 0x01;
    public const uint Loopback = 0x03;
    /// <summary>The tool's own node address on J1850 PWM (it acknowledges frames sent to it).</summary>
    public const uint NodeAddress = 0x04;
}

/// <summary>Published SAE J2534-1 message filter types.</summary>
public static class J2534FilterType
{
    public const uint PassFilter = 0x00000001;
    public const uint BlockFilter = 0x00000002;
    public const uint FlowControlFilter = 0x00000003;
}

/// <summary>Published SAE J2534-1 pass-thru return codes.</summary>
public static class J2534Status
{
    public const int StatusNoerror = 0x00;
    public const int ErrNotSupported = 0x01;
    public const int ErrInvalidChannelId = 0x02;
    public const int ErrInvalidProtocolId = 0x03;
    public const int ErrNullParameter = 0x04;
    public const int ErrInvalidIoctlValue = 0x05;
    public const int ErrInvalidFlags = 0x06;
    public const int ErrFailed = 0x07;
    public const int ErrDeviceNotConnected = 0x08;
    public const int ErrTimeout = 0x09;
    public const int ErrInvalidMsg = 0x0A;
    public const int ErrInvalidTimeInterval = 0x0B;
    public const int ErrExceededLimit = 0x0C;
    public const int ErrInvalidMsgId = 0x0D;
    public const int ErrDeviceInUse = 0x0E;
    public const int ErrInvalidIoctlId = 0x0F;
    public const int ErrBufferEmpty = 0x10;
    public const int ErrBufferFull = 0x11;
    public const int ErrBufferOverflow = 0x12;
    public const int ErrPinInvalid = 0x13;
    public const int ErrChannelInUse = 0x14;
    public const int ErrMsgProtocolId = 0x15;
    public const int ErrInvalidFilterId = 0x16;
    public const int ErrNoFlowControl = 0x17;
    public const int ErrNotUnique = 0x18;
    public const int ErrInvalidBaudrate = 0x19;
    public const int ErrInvalidDeviceId = 0x1A;

    /// <summary>The J2534-1 name for a status code, e.g. 0x07 → ERR_FAILED.</summary>
    public static string Name(int status) => status switch
    {
        StatusNoerror => "STATUS_NOERROR",
        ErrNotSupported => "ERR_NOT_SUPPORTED",
        ErrInvalidChannelId => "ERR_INVALID_CHANNEL_ID",
        ErrInvalidProtocolId => "ERR_INVALID_PROTOCOL_ID",
        ErrNullParameter => "ERR_NULL_PARAMETER",
        ErrInvalidIoctlValue => "ERR_INVALID_IOCTL_VALUE",
        ErrInvalidFlags => "ERR_INVALID_FLAGS",
        ErrFailed => "ERR_FAILED",
        ErrDeviceNotConnected => "ERR_DEVICE_NOT_CONNECTED",
        ErrTimeout => "ERR_TIMEOUT",
        ErrInvalidMsg => "ERR_INVALID_MSG",
        ErrInvalidTimeInterval => "ERR_INVALID_TIME_INTERVAL",
        ErrExceededLimit => "ERR_EXCEEDED_LIMIT",
        ErrInvalidMsgId => "ERR_INVALID_MSG_ID",
        ErrDeviceInUse => "ERR_DEVICE_IN_USE",
        ErrInvalidIoctlId => "ERR_INVALID_IOCTL_ID",
        ErrBufferEmpty => "ERR_BUFFER_EMPTY",
        ErrBufferFull => "ERR_BUFFER_FULL",
        ErrBufferOverflow => "ERR_BUFFER_OVERFLOW",
        ErrPinInvalid => "ERR_PIN_INVALID",
        ErrChannelInUse => "ERR_CHANNEL_IN_USE",
        ErrMsgProtocolId => "ERR_MSG_PROTOCOL_ID",
        ErrInvalidFilterId => "ERR_INVALID_FILTER_ID",
        ErrNoFlowControl => "ERR_NO_FLOW_CONTROL",
        ErrNotUnique => "ERR_NOT_UNIQUE",
        ErrInvalidBaudrate => "ERR_INVALID_BAUDRATE",
        ErrInvalidDeviceId => "ERR_INVALID_DEVICE_ID",
        _ => "vendor-specific status",
    };
}

/// <summary>
/// The published SAE J2534-1 <c>PASSTHRU_MSG</c> structure. <c>Data</c> is the fixed 4128-byte buffer
/// from the spec; the number of valid bytes is <c>DataSize</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct PassThruMsg
{
    public uint ProtocolID;
    public uint RxStatus;
    public uint TxFlags;
    public uint Timestamp;
    public uint DataSize;
    public uint ExtraDataIndex;

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4128)]
    public byte[] Data;

    /// <summary>Creates a message with its 4128-byte buffer initialized.</summary>
    public static PassThruMsg Create() => new() { Data = new byte[4128] };
}

/// <summary>Published SAE J2534-1 <c>SCONFIG</c> structure (parameter/value pair).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct SConfig
{
    public uint Parameter;
    public uint Value;
}

/// <summary>Published SAE J2534-1 <c>SCONFIG_LIST</c> structure.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct SConfigList
{
    public uint NumOfParams;
    public IntPtr ConfigPtr;
}

/// <summary>
/// Dynamic P/Invoke wrapper for a vendor J2534 pass-thru DLL. The DLL path is discovered from the
/// registry at runtime, so the function pointers are resolved with <c>NativeLibrary</c> rather than a
/// compile-time <c>[DllImport]</c>. Built ONLY against the published SAE J2534-1 API
/// (<c>PassThruOpen</c>/<c>PassThruConnect</c>/<c>PassThruReadMsgs</c>/…); loaded ONLY in the x86 host.
///
/// NOTE: the J2534 header declares these functions returning a C <c>long</c>, which is 32-bit on
/// Windows, so the delegates return C# <c>int</c>; the unsigned parameters are C# <c>uint</c>.
/// Real-hardware verification of the exact calling convention/struct packing is deferred.
/// </summary>
public sealed class J2534PassThru : IDisposable
{
    private readonly nint _handle;

    private readonly PassThruOpenDelegate _open;
    private readonly PassThruCloseDelegate _close;
    private readonly PassThruConnectDelegate _connect;
    private readonly PassThruDisconnectDelegate _disconnect;
    private readonly PassThruReadMsgsDelegate _readMsgs;
    private readonly PassThruWriteMsgsDelegate _writeMsgs;
    private readonly PassThruStartMsgFilterDelegate _startFilter;
    private readonly PassThruStopMsgFilterDelegate _stopFilter;
    private readonly PassThruReadVersionDelegate _readVersion;
    private readonly PassThruGetLastErrorDelegate _getLastError;
    private readonly PassThruIoctlDelegate _ioctl;

    private J2534PassThru(nint handle,
        PassThruOpenDelegate open, PassThruCloseDelegate close, PassThruConnectDelegate connect,
        PassThruDisconnectDelegate disconnect, PassThruReadMsgsDelegate readMsgs,
        PassThruWriteMsgsDelegate writeMsgs, PassThruStartMsgFilterDelegate startFilter,
        PassThruStopMsgFilterDelegate stopFilter, PassThruReadVersionDelegate readVersion,
        PassThruGetLastErrorDelegate getLastError, PassThruIoctlDelegate ioctl)
    {
        _handle = handle;
        _open = open;
        _close = close;
        _connect = connect;
        _disconnect = disconnect;
        _readMsgs = readMsgs;
        _writeMsgs = writeMsgs;
        _startFilter = startFilter;
        _stopFilter = stopFilter;
        _readVersion = readVersion;
        _getLastError = getLastError;
        _ioctl = ioctl;
    }

    /// <summary>Loads a vendor J2534 DLL and resolves the published pass-thru entry points.</summary>
    public static J2534PassThru Open(string dllPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(dllPath);

        var handle = NativeLibrary.Load(dllPath);
        try
        {
            return new J2534PassThru(
                handle,
                Resolve<PassThruOpenDelegate>(handle, "PassThruOpen"),
                Resolve<PassThruCloseDelegate>(handle, "PassThruClose"),
                Resolve<PassThruConnectDelegate>(handle, "PassThruConnect"),
                Resolve<PassThruDisconnectDelegate>(handle, "PassThruDisconnect"),
                Resolve<PassThruReadMsgsDelegate>(handle, "PassThruReadMsgs"),
                Resolve<PassThruWriteMsgsDelegate>(handle, "PassThruWriteMsgs"),
                Resolve<PassThruStartMsgFilterDelegate>(handle, "PassThruStartMsgFilter"),
                Resolve<PassThruStopMsgFilterDelegate>(handle, "PassThruStopMsgFilter"),
                Resolve<PassThruReadVersionDelegate>(handle, "PassThruReadVersion"),
                Resolve<PassThruGetLastErrorDelegate>(handle, "PassThruGetLastError"),
                Resolve<PassThruIoctlDelegate>(handle, "PassThruIoctl"));
        }
        catch
        {
            NativeLibrary.Free(handle);
            throw;
        }
    }

    /// <summary>PassThruOpen. Returns a device id for the opened pass-thru device.</summary>
    public uint OpenDevice(string? name = null)
    {
        // pName is optional; IntPtr to an ANSI name, or null for the default device.
        var namePtr = name is null ? IntPtr.Zero : Marshal.StringToHGlobalAnsi(name);
        try
        {
            var status = _open(namePtr, out var deviceId);
            ThrowOnError(status, "PassThruOpen");
            return deviceId;
        }
        finally
        {
            if (namePtr != IntPtr.Zero)
                Marshal.FreeHGlobal(namePtr);
        }
    }

    /// <summary>PassThruClose.</summary>
    public void CloseDevice(uint deviceId)
    {
        var status = _close(deviceId);
        ThrowOnError(status, "PassThruClose");
    }

    /// <summary>PassThruConnect. Returns a channel id for the negotiated protocol.</summary>
    public uint Connect(uint deviceId, uint protocolId, uint flags, uint baudrate)
    {
        var status = _connect(deviceId, protocolId, flags, baudrate, out var channelId);
        ThrowOnError(status, "PassThruConnect");
        return channelId;
    }

    /// <summary>PassThruDisconnect.</summary>
    public void Disconnect(uint channelId)
    {
        var status = _disconnect(channelId);
        ThrowOnError(status, "PassThruDisconnect");
    }

    /// <summary>PassThruReadMsgs. Blocks up to <paramref name="timeoutMs"/>; returns the messages read.</summary>
    public IReadOnlyList<PassThruMsg> ReadMessages(uint channelId, uint maxCount, uint timeoutMs)
    {
        var messages = new PassThruMsg[maxCount];
        for (var i = 0; i < maxCount; i++)
            messages[i] = PassThruMsg.Create();

        var numMsgs = maxCount;
        var status = _readMsgs(channelId, messages, ref numMsgs, timeoutMs);
        // "Nothing arrived yet" is a normal result, not a failure: drivers report it as
        // ERR_BUFFER_EMPTY, or ERR_TIMEOUT with fewer messages than asked for (J2534-1 §7.3.5).
        if (status is J2534Status.ErrBufferEmpty or J2534Status.ErrTimeout)
            status = J2534Status.StatusNoerror;
        ThrowOnError(status, "PassThruReadMsgs");
        numMsgs = Math.Min(numMsgs, maxCount);

        var result = new PassThruMsg[numMsgs];
        for (var i = 0; i < numMsgs; i++)
            result[i] = messages[i];
        return result;
    }

    /// <summary>PassThruWriteMsgs.</summary>
    public void WriteMessages(uint channelId, IReadOnlyList<PassThruMsg> messages, uint timeoutMs)
    {
        var array = messages.ToArray();
        var numMsgs = (uint)array.Length;
        var status = _writeMsgs(channelId, array, ref numMsgs, timeoutMs);
        ThrowOnError(status, "PassThruWriteMsgs");
    }

    /// <summary>
    /// PassThruStartMsgFilter with a PASS_FILTER whose mask and pattern are all zero, so every CAN
    /// frame is received. A J2534 channel receives nothing until a filter is set (J2534-1 §7.3.7),
    /// and drivers reject null mask/pattern pointers, so both messages are always supplied.
    /// </summary>
    /// <param name="channelId">The connected channel.</param>
    /// <param name="protocolId">The channel's protocol (e.g. <see cref="J2534Protocol.Can"/>).</param>
    /// <param name="txFlags">The channel's id flags (<see cref="J2534TxFlags.Can29BitId"/> for J1939).</param>
    /// <param name="dataSize">Mask/pattern length: 4 (the CAN id) on CAN, 1–12 header bytes on J1850.</param>
    public uint StartPassAllFilter(uint channelId, uint protocolId, uint txFlags, uint dataSize = 4)
    {
        var mask = PassThruMsg.Create();
        mask.ProtocolID = protocolId;
        mask.TxFlags = txFlags;
        mask.DataSize = dataSize; // all-zero bytes: compare nothing
        var pattern = mask;
        pattern.Data = new byte[4128];

        var size = Marshal.SizeOf<PassThruMsg>();
        var maskPtr = Marshal.AllocHGlobal(size);
        var patternPtr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(mask, maskPtr, false);
            Marshal.StructureToPtr(pattern, patternPtr, false);
            var status = _startFilter(channelId, J2534FilterType.PassFilter, maskPtr, patternPtr, IntPtr.Zero, out var filterId);
            ThrowOnError(status, "PassThruStartMsgFilter");
            return filterId;
        }
        finally
        {
            Marshal.FreeHGlobal(maskPtr);
            Marshal.FreeHGlobal(patternPtr);
        }
    }

    /// <summary>PassThruIoctl SET_CONFIG with one or more parameter/value pairs.</summary>
    public void SetConfig(uint channelId, params (uint Parameter, uint Value)[] values)
    {
        var size = Marshal.SizeOf<SConfig>();
        var items = Marshal.AllocHGlobal(size * values.Length);
        var list = Marshal.AllocHGlobal(Marshal.SizeOf<SConfigList>());
        try
        {
            for (var i = 0; i < values.Length; i++)
                Marshal.StructureToPtr(new SConfig { Parameter = values[i].Parameter, Value = values[i].Value }, items + i * size, false);
            Marshal.StructureToPtr(new SConfigList { NumOfParams = (uint)values.Length, ConfigPtr = items }, list, false);
            ThrowOnError(_ioctl(channelId, J2534Ioctl.SetConfig, list, IntPtr.Zero), "PassThruIoctl(SET_CONFIG)");
        }
        finally
        {
            Marshal.FreeHGlobal(list);
            Marshal.FreeHGlobal(items);
        }
    }

    /// <summary>
    /// PassThruIoctl ADD_TO_FUNCT_MSG_LOOKUP_TABLE: on J1850 PWM the interface only receives (and
    /// acknowledges) frames sent to functional addresses in this table.
    /// </summary>
    public void AddToFunctionalLookupTable(uint channelId, params byte[] addresses)
    {
        var bytes = Marshal.AllocHGlobal(addresses.Length);
        var array = Marshal.AllocHGlobal(IntPtr.Size * 2);
        try
        {
            Marshal.Copy(addresses, 0, bytes, addresses.Length);
            // SBYTE_ARRAY { unsigned long NumOfBytes; unsigned char* BytePtr; }
            Marshal.WriteInt32(array, addresses.Length);
            Marshal.WriteIntPtr(array, IntPtr.Size, bytes);
            ThrowOnError(_ioctl(channelId, J2534Ioctl.AddToFunctMsgLookupTable, array, IntPtr.Zero), "PassThruIoctl(ADD_TO_FUNCT_MSG_LOOKUP_TABLE)");
        }
        finally
        {
            Marshal.FreeHGlobal(array);
            Marshal.FreeHGlobal(bytes);
        }
    }

    /// <summary>
    /// PassThruIoctl FIVE_BAUD_INIT: wakes the K-line ECUs at <paramref name="address"/> (0x33 for OBD)
    /// and returns the key bytes they answer with. The interface completes the ISO 9141-2 handshake
    /// (inverted key byte 2, inverted address) itself. Takes about 2–3 seconds.
    /// </summary>
    public byte[] FiveBaudInit(uint channelId, byte address)
    {
        var inBytes = Marshal.AllocHGlobal(1);
        var outBytes = Marshal.AllocHGlobal(2);
        var input = Marshal.AllocHGlobal(IntPtr.Size * 2);
        var output = Marshal.AllocHGlobal(IntPtr.Size * 2);
        try
        {
            Marshal.WriteByte(inBytes, address);
            Marshal.WriteInt16(outBytes, 0);
            // SBYTE_ARRAY { unsigned long NumOfBytes; unsigned char* BytePtr; }
            Marshal.WriteInt32(input, 1);
            Marshal.WriteIntPtr(input, IntPtr.Size, inBytes);
            Marshal.WriteInt32(output, 2);
            Marshal.WriteIntPtr(output, IntPtr.Size, outBytes);
            ThrowOnError(_ioctl(channelId, J2534Ioctl.FiveBaudInit, input, output), "PassThruIoctl(FIVE_BAUD_INIT)");

            var count = Math.Clamp(Marshal.ReadInt32(output), 0, 2);
            var keyBytes = new byte[count];
            Marshal.Copy(outBytes, keyBytes, 0, count);
            return keyBytes;
        }
        finally
        {
            Marshal.FreeHGlobal(output);
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(outBytes);
            Marshal.FreeHGlobal(inBytes);
        }
    }

    /// <summary>
    /// PassThruIoctl FAST_INIT: sends the ISO 14230 wake-up pattern followed by
    /// <paramref name="request"/> (a StartCommunication message) and returns the ECU's reply.
    /// </summary>
    public PassThruMsg FastInit(uint channelId, PassThruMsg request)
    {
        var size = Marshal.SizeOf<PassThruMsg>();
        var input = Marshal.AllocHGlobal(size);
        var output = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(request, input, false);
            Marshal.StructureToPtr(PassThruMsg.Create(), output, false);
            ThrowOnError(_ioctl(channelId, J2534Ioctl.FastInit, input, output), "PassThruIoctl(FAST_INIT)");
            return Marshal.PtrToStructure<PassThruMsg>(output);
        }
        finally
        {
            Marshal.FreeHGlobal(output);
            Marshal.FreeHGlobal(input);
        }
    }

    /// <summary>PassThruIoctl CLEAR_RX_BUFFER (best effort: some drivers do not support it).</summary>
    public void TryClearReceiveBuffer(uint channelId) =>
        _ = _ioctl(channelId, J2534Ioctl.ClearRxBuffer, IntPtr.Zero, IntPtr.Zero);

    /// <summary>
    /// PassThruIoctl READ_VBATT: the battery voltage the interface sees on DLC pin 16, in volts, or
    /// null when the driver cannot report it.
    /// </summary>
    public double? TryReadBatteryVolts(uint deviceId)
    {
        var output = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            Marshal.WriteInt32(output, 0);
            var status = _ioctl(deviceId, J2534Ioctl.ReadVbatt, IntPtr.Zero, output);
            return status == J2534Status.StatusNoerror ? (uint)Marshal.ReadInt32(output) / 1000.0 : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(output);
        }
    }

    /// <summary>PassThruStopMsgFilter.</summary>
    public void StopFilter(uint channelId, uint filterId)
    {
        var status = _stopFilter(channelId, filterId);
        ThrowOnError(status, "PassThruStopMsgFilter");
    }

    /// <summary>PassThruReadVersion. Returns (firmware, dll, api) version strings.</summary>
    public (string Firmware, string Dll, string Api) ReadVersion(uint deviceId)
    {
        var firmware = new byte[80];
        var dll = new byte[80];
        var api = new byte[80];
        var status = _readVersion(deviceId, firmware, dll, api);
        ThrowOnError(status, "PassThruReadVersion");
        return (AnsiString(firmware), AnsiString(dll), AnsiString(api));
    }

    /// <summary>PassThruGetLastError. Returns the human-readable description of the last error.</summary>
    public string GetLastError()
    {
        var buffer = new byte[80];
        var status = _getLastError(buffer);
        _ = status; // the description is authoritative, not the status code
        return AnsiString(buffer);
    }

    private static string AnsiString(byte[] buffer)
    {
        var length = Array.IndexOf(buffer, (byte)0);
        if (length < 0)
            length = buffer.Length;
        return System.Text.Encoding.ASCII.GetString(buffer, 0, length).TrimEnd('\0');
    }

    private void ThrowOnError(int status, string operation)
    {
        if (status == J2534Status.StatusNoerror)
            return;

        // The standard name comes first because it is always right for the code. The driver's own
        // text is added as extra detail, labelled as the driver's: some drivers (e.g. TOPDON RLink)
        // return stale text from an earlier call that does not match this status.
        string detail;
        try { detail = GetLastError().Trim(); } catch { detail = ""; }
        var driver = string.IsNullOrWhiteSpace(detail) ? "" : $" (driver says: {detail.TrimEnd('.')})";
        throw new J2534Exception(status, $"{operation} failed: {J2534Status.Name(status)} (0x{status:X2}){driver}.");
    }

    private static T Resolve<T>(nint handle, string name) where T : Delegate
    {
        if (!NativeLibrary.TryGetExport(handle, name, out var ptr))
            throw new EntryPointNotFoundException($"The J2534 DLL does not export '{name}'.");
        return Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }

    public void Dispose() => NativeLibrary.Free(_handle);

    #region Delegates (cdecl/stdcall: J2534 uses WINAPI = stdcall on x86)

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PassThruOpenDelegate(IntPtr pName, out uint deviceId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PassThruCloseDelegate(uint deviceId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PassThruConnectDelegate(uint deviceId, uint protocolId, uint flags, uint baudrate, out uint channelId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PassThruDisconnectDelegate(uint channelId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PassThruReadMsgsDelegate(uint channelId, [In, Out] PassThruMsg[] msgs, ref uint numMsgs, uint timeout);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PassThruWriteMsgsDelegate(uint channelId, [In] PassThruMsg[] msgs, ref uint numMsgs, uint timeout);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PassThruStartMsgFilterDelegate(uint channelId, uint filterType, IntPtr maskMsg, IntPtr patternMsg, IntPtr flowControlMsg, out uint filterId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PassThruStopMsgFilterDelegate(uint channelId, uint filterId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PassThruReadVersionDelegate(uint deviceId, [Out] byte[] firmwareVersion, [Out] byte[] dllVersion, [Out] byte[] apiVersion);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PassThruGetLastErrorDelegate([Out] byte[] errorDescription);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PassThruIoctlDelegate(uint channelId, uint ioctlId, IntPtr input, IntPtr output);

    #endregion
}

/// <summary>Raised when a J2534 pass-thru call returns a non-zero status.</summary>
public sealed class J2534Exception : Exception
{
    public J2534Exception(int status, string message) : base(message) => Status = status;

    public int Status { get; }
}
