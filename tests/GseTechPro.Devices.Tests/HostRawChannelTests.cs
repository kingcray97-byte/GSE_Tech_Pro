using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices;
using GseTechPro.Devices.Ipc;
using GseTechPro.Devices.Protocols.J1939;
using GseTechPro.Devices.Protocols.Uds;
using GseTechPro.Devices.RawChannels;
using GseTechPro.Devices.Simulator;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// Host IPC round-trip tests for the raw-channel commands (open-channel, send-request, close-channel),
/// including backward-compatible minor-version negotiation with a minor-0 client.
/// </summary>
public class HostRawChannelTests : IAsyncLifetime
{
    private readonly string _pipeName;
    private readonly string _token;
    private readonly HostServer _server;
    private readonly CancellationTokenSource _cts = new();
    private Task? _serverTask;

    public HostRawChannelTests()
    {
        (_pipeName, _token) = HostProcess.GenerateSessionIdentity();
        _server = new HostServer(_pipeName, _token);
    }

    public Task InitializeAsync()
    {
        _serverTask = _server.RunAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _cts.Cancel();
        if (_serverTask is not null)
        {
            try { await _serverTask.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { }
        }
        _cts.Dispose();
    }

    private Task<HostConnection> ConnectAsync(string? token = null) =>
        HostConnection.ConnectAsync(_pipeName, token ?? _token);

    [Fact]
    public async Task Hello_NegotiatesMinorVersion()
    {
        await using var connection = await ConnectAsync();
        Assert.Equal(HostProtocol.MinorVersion, connection.NegotiatedMinorVersion);
    }

    [Fact]
    public async Task Minor0Client_ReceivesMinor0_AndRawCommandsUnknown()
    {
        await using var connection = await ConnectMinor0Async();
        Assert.Equal(0, connection.NegotiatedMinorVersion);

        var adapter = new HostDiagnosticAdapter(connection, SimulatorDeviceProvider.SimulatorDevice, ProtocolType.J1939);
        await adapter.ConnectAsync();

        var ex = await Assert.ThrowsAsync<HostIpcException>(async () =>
        {
            var raw = (IRawDiagnosticChannel)adapter;
            await raw.OpenChannelAsync(new DiagnosticChannelAddressing
            {
                Protocol = ProtocolType.UDS,
                RequestId = 0x7E0,
                ResponseId = 0x7E8,
            });
        });
        Assert.Equal(HostErrorCodes.UnknownCommand, ex.Code);
    }

    [Fact]
    public async Task RawChannel_Uds_ReadDtcInformation_RoundTrip()
    {
        await using var connection = await ConnectAsync();
        await using var adapter = new HostDiagnosticAdapter(connection, SimulatorDeviceProvider.SimulatorDevice, ProtocolType.J1939);
        await adapter.ConnectAsync();

        var raw = (IRawDiagnosticChannel)adapter;
        var handle = await raw.OpenChannelAsync(new DiagnosticChannelAddressing
        {
            Protocol = ProtocolType.UDS,
            RequestId = 0x7E0,
            ResponseId = 0x7E8,
        });

        Assert.True(handle.IsSimulated);

        var response = await raw.SendRequestAsync(handle, UdsDecoder.EncodeReadDtcInformation(), 3000);
        Assert.False(response.IsNegative);
        Assert.True(response.IsSimulated);
        Assert.Equal(0x59, response.Data[0]);

        await raw.CloseAsync(handle);
    }

    [Fact]
    public async Task RawChannel_Uds_StateChangingClear_RefusedByHostDefault()
    {
        await using var connection = await ConnectAsync();
        await using var adapter = new HostDiagnosticAdapter(connection, SimulatorDeviceProvider.SimulatorDevice, ProtocolType.J1939);
        await adapter.ConnectAsync();

        var raw = (IRawDiagnosticChannel)adapter;
        var handle = await raw.OpenChannelAsync(new DiagnosticChannelAddressing
        {
            Protocol = ProtocolType.UDS,
            RequestId = 0x7E0,
            ResponseId = 0x7E8,
        });

        var response = await raw.SendRequestAsync(handle, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);
        Assert.True(response.IsNegative);
        Assert.Equal("policyRefused", response.Negative!.Name);

        await raw.CloseAsync(handle);
    }

    public static TheoryData<byte> RefusedServices => new() { 0x14, 0x2E, 0x2F, 0x31, 0x11, 0x27, 0x34, 0x3D };

    public static TheoryData<byte> ReadOnlyServices => new() { 0x10, 0x3E, 0x19, 0x22 };

    [Theory]
    [MemberData(nameof(RefusedServices))]
    public async Task RawChannel_AdapterCast_RefusesNonReadOnlyServices(byte service)
    {
        await using var connection = await ConnectAsync();
        await using var adapter = new HostDiagnosticAdapter(connection, SimulatorDeviceProvider.SimulatorDevice, ProtocolType.J1939);
        await adapter.ConnectAsync();
        var raw = (IRawDiagnosticChannel)adapter;
        var handle = await raw.OpenChannelAsync(new DiagnosticChannelAddressing { Protocol = ProtocolType.UDS, RequestId = 0x7E0, ResponseId = 0x7E8 });

        var response = await raw.SendRequestAsync(handle, new byte[] { service, 0x01, 0x00, 0x00 }, 3000);

        Assert.True(response.IsNegative);
        Assert.True(response.IsSimulated);
        Assert.Equal(service, response.Negative!.ServiceId);
        Assert.Equal(UdsNrc.ServiceNotSupported, response.Negative.Nrc);
        Assert.Equal("policyRefused", response.Negative.Name);
    }

    [Theory]
    [MemberData(nameof(ReadOnlyServices))]
    public async Task RawChannel_AdapterCast_ReadOnlyServicesStillReachHost(byte service)
    {
        await using var connection = await ConnectAsync();
        await using var adapter = new HostDiagnosticAdapter(connection, SimulatorDeviceProvider.SimulatorDevice, ProtocolType.J1939);
        await adapter.ConnectAsync();
        var raw = (IRawDiagnosticChannel)adapter;
        var handle = await raw.OpenChannelAsync(new DiagnosticChannelAddressing { Protocol = ProtocolType.UDS, RequestId = 0x7E0, ResponseId = 0x7E8 });

        var response = await raw.SendRequestAsync(handle, new byte[] { service, 0x01, 0x00, 0x00 }, 3000);

        Assert.NotEqual("policyRefused", response.Negative?.Name);
    }

    /// <summary>Talks to the host IPC directly (bypassing the client-side adapter guard).</summary>
    private static async Task<string> OpenUdsChannelDirectAsync(HostConnection connection)
    {
        await connection.SendTypedAsync<ConnectResult>(HostCommands.Connect,
            new ConnectParams { DeviceId = SimulatorDeviceProvider.SimulatorDeviceId, Protocol = ProtocolType.J1939 });
        var open = await connection.SendTypedAsync<OpenChannelResult>(HostCommands.OpenChannel,
            new OpenChannelParams { Protocol = ProtocolType.UDS, RequestId = 0x7E0, ResponseId = 0x7E8 });
        return open.ChannelId;
    }

    private static Task<SendRequestResult> SendDirectAsync(HostConnection connection, string channelId, byte[] payload) =>
        connection.SendTypedAsync<SendRequestResult>(HostCommands.SendRequest,
            new SendRequestParams { ChannelId = channelId, PayloadBase64 = Convert.ToBase64String(payload), TimeoutMs = 3000 });

    [Theory]
    [MemberData(nameof(RefusedServices))]
    public async Task HostIpc_SendRequest_RefusesNonReadOnlyServices(byte service)
    {
        await using var connection = await ConnectAsync();
        var channelId = await OpenUdsChannelDirectAsync(connection);

        var result = await SendDirectAsync(connection, channelId, new byte[] { service, 0x01, 0x00, 0x00 });

        Assert.False(result.IsPositive);
        Assert.True(result.IsSimulated);
        Assert.Equal(service, result.Negative!.ServiceId);
        Assert.Equal(UdsNrc.ServiceNotSupported, result.Negative.Nrc);
        Assert.Equal("policyRefused", result.Negative.Name);
    }

    [Theory]
    [MemberData(nameof(ReadOnlyServices))]
    public async Task HostIpc_SendRequest_ReadOnlyServicesAreForwarded(byte service)
    {
        await using var connection = await ConnectAsync();
        var channelId = await OpenUdsChannelDirectAsync(connection);

        var result = await SendDirectAsync(connection, channelId, new byte[] { service, 0x01, 0x00, 0x00 });

        Assert.NotEqual("policyRefused", result.Negative?.Name);
    }

    [Fact]
    public async Task HostIpc_RefusedClear_DoesNotChangeEcuDtcs()
    {
        await using var connection = await ConnectAsync();
        var channelId = await OpenUdsChannelDirectAsync(connection);
        var before = await SendDirectAsync(connection, channelId, UdsDecoder.EncodeReadDtcInformation());

        var clear = await SendDirectAsync(connection, channelId, UdsDecoder.EncodeClearDiagnosticInformation());
        var after = await SendDirectAsync(connection, channelId, UdsDecoder.EncodeReadDtcInformation());

        Assert.Equal("policyRefused", clear.Negative!.Name);
        Assert.Equal(before.DataBase64, after.DataBase64);
    }

    [Fact]
    public async Task Minor0Client_RawSendRequest_StillUnknownCommand_ForEveryService()
    {
        await using var connection = await ConnectMinor0Async();

        foreach (var service in new byte[] { 0x14, 0x19, 0x34 })
        {
            var response = await connection.SendAsync(HostCommands.SendRequest,
                new SendRequestParams { ChannelId = "none", PayloadBase64 = Convert.ToBase64String(new[] { service }), TimeoutMs = 1000 });
            Assert.False(response.Ok);
            Assert.Equal(HostErrorCodes.UnknownCommand, response.Error!.Code);
        }
    }

    [Fact]
    public async Task RawChannel_J1939_Dm1_RoundTrip()
    {
        await using var connection = await ConnectAsync();
        await using var adapter = new HostDiagnosticAdapter(connection, SimulatorDeviceProvider.SimulatorDevice, ProtocolType.J1939);
        await adapter.ConnectAsync();

        var raw = (IRawDiagnosticChannel)adapter;
        var handle = await raw.OpenChannelAsync(new DiagnosticChannelAddressing
        {
            Protocol = ProtocolType.J1939,
            TargetAddress = 0x03,
            SourceAddress = 0xF9,
            IsExtended = true,
        });

        var response = await raw.SendRequestAsync(handle, J1939PgnRequest.Encode(J1939Pgn.Dm1), 3000);
        Assert.False(response.IsNegative);
        Assert.True(response.IsSimulated);
        Assert.True(response.Data.Length >= 2);

        await raw.CloseAsync(handle);
    }

    /// <summary>Connects as a pre-amendment client advertising minor version 0.</summary>
    private async Task<HostConnection> ConnectMinor0Async()
    {
        var pipe = new System.IO.Pipes.NamedPipeClientStream(".", _pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.WriteThrough);
        await pipe.ConnectAsync(5000);
        var connection = new HostConnectionAccessor(pipe);

        var hello = new HostHello { Token = _token, Client = "GseTechPro.App", ClientVersion = "0.2.0", MinorVersion = 0 };
        await connection.WriteJsonAsync(System.Text.Json.JsonSerializer.Serialize(hello, HostJson.Options));

        var ackJson = await connection.ReadJsonAsync();
        var ack = System.Text.Json.JsonSerializer.Deserialize<HostHelloAck>(ackJson, HostJson.Options);
        Assert.NotNull(ack);
        Assert.True(ack.Accepted);
        Assert.Equal(0, ack.MinorVersion);

        connection.StartReader();
        return connection;
    }
}

/// <summary>
/// Test-only subclass of <see cref="HostConnection"/> that lets us send a custom hello minor version.
/// </summary>
internal sealed class HostConnectionAccessor : HostConnection
{
    public HostConnectionAccessor(System.IO.Pipes.NamedPipeClientStream pipe) : base(pipe) { }
}
