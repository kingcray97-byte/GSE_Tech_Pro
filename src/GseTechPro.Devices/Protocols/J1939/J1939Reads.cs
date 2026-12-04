namespace GseTechPro.Devices.Protocols.J1939;

/// <summary>One 29-bit CAN frame as received from an interface.</summary>
public readonly record struct J1939CanFrame(uint Id, byte[] Data);

/// <summary>
/// The J1939 listen/read sequences shared by the J2534 and RP1210 adapters. <c>read</c> returns whatever
/// frames the interface has buffered (possibly none); <c>request</c> sends a PGN request (J1939-21).
/// </summary>
public static class J1939Reads
{
    /// <summary>Bit rates tried at connect: 250 kbit/s (J1939-11/-15), then 500 kbit/s (J1939-14).</summary>
    public static readonly IReadOnlyList<int> Bitrates = new[] { 250_000, 500_000 };

    /// <summary>Longer than the 1 s broadcast period of DM1 and the temperature messages.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(1500);

    private static readonly uint[] LivePgns =
    {
        J1939Pgn.ElectronicEngineController1,
        J1939Pgn.ElectronicEngineController2,
        J1939Pgn.EngineTemperature1,
        J1939Pgn.EngineFluidLevelPressure1,
        J1939Pgn.CruiseControlVehicleSpeed,
    };

    /// <summary>True as soon as any frame arrives. Transmits nothing.</summary>
    public static async Task<bool> HearsTrafficAsync(
        Func<IReadOnlyList<J1939CanFrame>> read, TimeSpan window, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + window;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (read().Count > 0)
                return true;
            await Task.Delay(5, cancellationToken).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>Active (DM1) then previously active (DM2) codes, from single frames and transport sessions.</summary>
    public static async Task<IReadOnlyList<Core.Contracts.DtcReadout>> ReadDtcsAsync(
        J1939TransportProtocol transport, Action<uint> request, Func<IReadOnlyList<J1939CanFrame>> read,
        TimeSpan window, CancellationToken cancellationToken)
    {
        var results = new List<Core.Contracts.DtcReadout>();
        foreach (var pgn in new[] { J1939Pgn.Dm1, J1939Pgn.Dm2 })
        {
            request(pgn);
            await ListenAsync(read, window, frame =>
            {
                if (transport.Receive(frame.Id, frame.Data) is { } message && message.Pgn == pgn)
                    results.AddRange(J1939DtcCodec.ToReadouts(
                        J1939DtcCodec.DecodeDmMessage(message.Data, isDm2: pgn == J1939Pgn.Dm2)));
            }, cancellationToken).ConfigureAwait(false);
        }

        // DM1 repeats every second, so one window can hold the same code twice.
        return results.DistinctBy(static d => (d.Code, d.Status)).ToArray();
    }

    /// <summary>Requests Vehicle Identification (PGN 65260) and returns the first VIN heard, or null.</summary>
    public static async Task<string?> ReadVinAsync(
        J1939TransportProtocol transport, Action<uint> request, Func<IReadOnlyList<J1939CanFrame>> read,
        TimeSpan window, CancellationToken cancellationToken)
    {
        string? vin = null;
        request(J1939Pgn.VehicleIdentification);
        await ListenAsync(read, window, frame =>
        {
            if (vin is null
                && transport.Receive(frame.Id, frame.Data) is { Pgn: J1939Pgn.VehicleIdentification } message)
                vin = J1939Vin.Decode(message.Data);
        }, cancellationToken).ConfigureAwait(false);
        return vin;
    }

    /// <summary>The newest value of each parameter heard in one window.</summary>
    public static async Task<IReadOnlyList<J1939LiveDataValue>> ReadLiveDataAsync(
        Action<uint> request, Func<IReadOnlyList<J1939CanFrame>> read, TimeSpan window,
        CancellationToken cancellationToken)
    {
        foreach (var pgn in LivePgns)
            request(pgn);

        var latest = new Dictionary<string, J1939LiveDataValue>();
        await ListenAsync(read, window, frame =>
        {
            var pgn = J1939Identifier.Parse(frame.Id).Pgn;
            if (!LivePgns.Contains(pgn))
                return;
            foreach (var reading in J1939LiveData.Extract(pgn, frame.Data))
                latest[reading.Name] = reading;
        }, cancellationToken).ConfigureAwait(false);
        return latest.Values.ToArray();
    }

    private static async Task ListenAsync(
        Func<IReadOnlyList<J1939CanFrame>> read, TimeSpan window, Action<J1939CanFrame> handle,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + window;
        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            var frames = read();
            if (frames.Count == 0)
                await Task.Delay(5, CancellationToken.None).ConfigureAwait(false);
            foreach (var frame in frames)
                handle(frame);
        }
    }
}
