using System.Text.RegularExpressions;
using GseTechPro.Core.Contracts;

namespace GseTechPro.Oem.Internal;

/// <summary>
/// Content rules for the format-2 sections (ADR-015 §11): <c>topology.json</c>, <c>coding.json</c>,
/// <c>actuators.json</c>, <c>resets.json</c>, <c>signals.json</c>. Mirrored by <c>tools/oem-packager/oem_packager/validate.py</c>.
/// Entries that write to an ECU must name a capability the manifest declares and carry a safety warning,
/// like state-changing service templates (ADR-015 §5). An entry whose bus identifier is still unknown is
/// accepted as documentation only and reported as a warning.
/// </summary>
internal static partial class OemExtendedContentRules
{
    private const uint MaxCanId = 0x1FFFFFFF;

    private static readonly string[] ParameterTypes = { "byte", "uint16", "uint32", "bytes", "enum", "string" };

    [GeneratedRegex("^[0-9A-Fa-f]{2}( ?[0-9A-Fa-f]{2})*$")]
    private static partial Regex HexBytes();

    public static void Check(
        OemLoadedPackage p, IReadOnlySet<string> ecuIds, IReadOnlySet<string> procedureIds,
        List<string> errors, List<string> warnings)
    {
        var capabilities = new HashSet<string>(p.Manifest.Capabilities ?? Array.Empty<string>(), StringComparer.Ordinal);
        CheckTopology(p.Networks, ecuIds, errors);
        CheckCoding(p.Codings, ecuIds, capabilities, errors, warnings);
        CheckActuators(p.Actuators, ecuIds, capabilities, errors, warnings);
        CheckResets(p.Resets, ecuIds, procedureIds, capabilities, errors, warnings);
        CheckSignals(p.Signals, p.Networks, ecuIds, errors);
    }

    private static void CheckSignals(
        IReadOnlyList<OemCanMessage> messages, IReadOnlyList<OemNetwork> networks, IReadOnlySet<string> ecuIds,
        List<string> errors)
    {
        const string file = OemPackageLayout.SignalsFile;
        var networkIds = new HashSet<string>(networks.Select(n => n.Id ?? ""), StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in messages)
        {
            var id = CheckId(file, "message", m.Id, ids, errors);
            var what = $"message '{id}'";
            if (m.CanId > (m.IsExtended ? MaxCanId : 0x7FFu))
                errors.Add($"{file}: {what} can_id 0x{m.CanId:X} does not fit a {(m.IsExtended ? 29 : 11)}-bit identifier.");
            if (m.LengthBytes is < 0 or > 64)
                errors.Add($"{file}: {what} length_bytes must be 0..64.");
            if (m.CycleTimeMs is <= 0)
                errors.Add($"{file}: {what} cycle_time_ms must be positive.");
            if (m.NetworkId is not null && !networkIds.Contains(m.NetworkId))
                errors.Add($"{file}: {what} network_id '{m.NetworkId}' is not in topology.json.");
            CheckEcu(file, what, m.TransmitterEcuId, ecuIds, required: false, errors);
            CheckConfidence(file, what, m.Confidence, errors);
            CheckStrings(file, $"{what} platforms", m.Platforms, errors);

            var names = new HashSet<string>(StringComparer.Ordinal);
            var bits = (m.LengthBytes ?? 64) * 8;
            foreach (var s in m.Signals ?? Array.Empty<OemCanSignal>())
            {
                if (s is null || string.IsNullOrWhiteSpace(s.Name))
                {
                    errors.Add($"{file}: {what} has a signal without a name.");
                    continue;
                }

                if (!names.Add(s.Name))
                    errors.Add($"{file}: {what} lists signal '{s.Name}' twice.");
                if (!OemByteOrders.All.Contains(s.ByteOrder ?? "", StringComparer.Ordinal))
                    errors.Add($"{file}: {what} signal '{s.Name}' has unknown byte_order '{s.ByteOrder}'.");
                if (s.BitLength is < 1 or > 64 || s.StartBit < 0 || s.StartBit >= bits)
                    errors.Add($"{file}: {what} signal '{s.Name}' needs start_bit 0..{bits - 1} and bit_length 1-64.");
                else if (s.ByteOrder == OemByteOrders.LittleEndian && s.StartBit + s.BitLength > bits)
                    errors.Add($"{file}: {what} signal '{s.Name}' lies outside the {bits / 8}-byte payload.");
                if (double.IsNaN(s.Scale) || double.IsInfinity(s.Scale) || double.IsNaN(s.Offset) || double.IsInfinity(s.Offset))
                    errors.Add($"{file}: {what} signal '{s.Name}' scale and offset must be finite numbers.");
            }
        }
    }

    private static void CheckTopology(IReadOnlyList<OemNetwork> networks, IReadOnlySet<string> ecuIds, List<string> errors)
    {
        const string file = OemPackageLayout.TopologyFile;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in networks)
        {
            var id = CheckId(file, "network", n.Id, ids, errors);
            if (n.Kind is not null && !OemNetworkKinds.All.Contains(n.Kind, StringComparer.Ordinal))
                errors.Add($"{file}: network '{id}' has unknown kind '{n.Kind}'.");
            if (n.Bitrate is <= 0)
                errors.Add($"{file}: network '{id}' bitrate must be positive.");
            if (n.FunctionalRequestId is > MaxCanId)
                errors.Add($"{file}: network '{id}' functional_request_id is out of range.");
            if (n.GatewayEcuId is not null && !ecuIds.Contains(n.GatewayEcuId))
                errors.Add($"{file}: network '{id}' gateway_ecu_id '{n.GatewayEcuId}' is not in ecus.json.");
            CheckConfidence(file, $"network '{id}'", n.Confidence, errors);
            CheckStrings(file, $"network '{id}' platforms", n.Platforms, errors);

            var nodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in n.Nodes ?? Array.Empty<OemNetworkNode>())
            {
                if (node is null)
                {
                    errors.Add($"{file}: network '{id}' has a null node.");
                    continue;
                }

                if (!ecuIds.Contains(node.EcuId ?? ""))
                    errors.Add($"{file}: network '{id}' node references unknown ECU id '{node.EcuId}'.");
                else if (!nodes.Add(node.EcuId!))
                    errors.Add($"{file}: network '{id}' lists ECU '{node.EcuId}' twice.");
                if (node.RequestId is > MaxCanId || node.ResponseId is > MaxCanId)
                    errors.Add($"{file}: network '{id}' node '{node.EcuId}' CAN ids must be 0..0x1FFFFFFF.");
                if (node.DiagAddress is < 0 or > 0xFFFF)
                    errors.Add($"{file}: network '{id}' node '{node.EcuId}' diag_address must be 0..0xFFFF.");
                if (node.Confidence is not null)
                    CheckConfidence(file, $"network '{id}' node '{node.EcuId}'", node.Confidence, errors);
            }
        }
    }

    private static void CheckCoding(
        IReadOnlyList<OemCodingDefinition> codings, IReadOnlySet<string> ecuIds, HashSet<string> capabilities,
        List<string> errors, List<string> warnings)
    {
        const string file = OemPackageLayout.CodingFile;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var documentationOnly = 0;
        foreach (var c in codings)
        {
            var id = CheckId(file, "coding", c.Id, ids, errors);
            var what = $"coding '{id}'";
            CheckEcu(file, what, c.EcuId, ecuIds, required: true, errors);
            CheckName(file, what, c.Name, errors);
            if (!OemCodingKinds.All.Contains(c.Kind ?? "", StringComparer.Ordinal))
                errors.Add($"{file}: {what} has unknown kind '{c.Kind}'.");
            CheckIdentifier(file, what, "did", c.Did, errors);
            if (c.AdaptationChannel is < 0 or > 0xFFFF)
                errors.Add($"{file}: {what} adaptation_channel must be 0..0xFFFF.");
            if (c.LengthBytes is < 1 or > 4096)
                errors.Add($"{file}: {what} length_bytes must be 1..4096.");
            CheckSession(file, what, c.Session, errors);
            CheckWriteGate(file, what, c.RequiredCapability, c.SafetyWarningRefs, capabilities, errors);
            CheckConfidence(file, what, c.Confidence, errors);
            CheckStrings(file, $"{what} platforms", c.Platforms, errors);

            foreach (var f in c.Fields ?? Array.Empty<OemCodingField>())
            {
                if (f is null || string.IsNullOrWhiteSpace(f.Name))
                {
                    errors.Add($"{file}: {what} has a field without a name.");
                    continue;
                }

                if (f.ByteIndex < 0 || f.BitOffset is < 0 or > 7 || f.BitLength is < 1 or > 32)
                    errors.Add($"{file}: {what} field '{f.Name}' needs byte_index >= 0, bit_offset 0-7 and bit_length 1-32.");
                else if (c.LengthBytes is { } length && (long)f.ByteIndex * 8 + f.BitOffset + f.BitLength > (long)length * 8)
                    errors.Add($"{file}: {what} field '{f.Name}' lies outside the {length}-byte value.");
            }

            if (c.Did is null || (c.Fields ?? Array.Empty<OemCodingField>()).Count == 0)
                documentationOnly++;
        }

        if (documentationOnly > 0)
            warnings.Add($"{file}: {documentationOnly} coding definition(s) have no DID or no fields yet and are documentation only.");
    }

    private static void CheckActuators(
        IReadOnlyList<OemActuatorTest> actuators, IReadOnlySet<string> ecuIds, HashSet<string> capabilities,
        List<string> errors, List<string> warnings)
    {
        const string file = OemPackageLayout.ActuatorsFile;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var documentationOnly = 0;
        foreach (var t in actuators)
        {
            var id = CheckId(file, "actuator test", t.Id, ids, errors);
            var what = $"actuator test '{id}'";
            CheckEcu(file, what, t.EcuId, ecuIds, required: true, errors);
            CheckName(file, what, t.Name, errors);
            CheckIdentifier(file, what, "did", t.Did, errors);
            CheckIdentifier(file, what, "routine_id", t.RoutineId, errors);
            switch (t.Method)
            {
                case "io_control":
                    if (t.RoutineId is not null)
                        errors.Add($"{file}: {what} uses io_control and must not set routine_id.");
                    if (t.Did is null)
                        documentationOnly++;
                    break;
                case "routine":
                    if (t.Did is not null)
                        errors.Add($"{file}: {what} uses routine and must not set did.");
                    if (t.RoutineId is null)
                        documentationOnly++;
                    break;
                default:
                    errors.Add($"{file}: {what} has unknown method '{t.Method}' (expected io_control or routine).");
                    break;
            }

            foreach (var option in t.ControlOptions ?? Array.Empty<string>())
            {
                if (!OemActuatorKinds.ControlOptions.Contains(option ?? "", StringComparer.Ordinal))
                    errors.Add($"{file}: {what} has unknown control option '{option}'.");
            }

            foreach (var parameter in t.Parameters ?? Array.Empty<OemServiceParameter>())
            {
                if (!ParameterTypes.Contains(parameter?.Type ?? "", StringComparer.Ordinal))
                    errors.Add($"{file}: {what} parameter '{parameter?.Name}' has unknown type '{parameter?.Type}'.");
                else if (parameter!.Type == "enum" && (parameter.Choices is null || parameter.Choices.Count == 0))
                    errors.Add($"{file}: {what} enum parameter '{parameter.Name}' has no choices.");
            }

            if (t.EngineState is not null && !OemEngineStates.All.Contains(t.EngineState, StringComparer.Ordinal))
                errors.Add($"{file}: {what} has unknown engine_state '{t.EngineState}'.");
            if (t.MaxDurationSeconds is <= 0)
                errors.Add($"{file}: {what} max_duration_seconds must be positive.");
            CheckStrings(file, $"{what} preconditions", t.Preconditions, errors);
            CheckSession(file, what, t.Session, errors);
            CheckWriteGate(file, what, t.RequiredCapability, t.SafetyWarningRefs, capabilities, errors);
            CheckConfidence(file, what, t.Confidence, errors);
        }

        if (documentationOnly > 0)
            warnings.Add($"{file}: {documentationOnly} actuator test(s) have no DID/routine id yet and are documentation only.");
    }

    private static void CheckResets(
        IReadOnlyList<OemResetService> resets, IReadOnlySet<string> ecuIds, IReadOnlySet<string> procedureIds,
        HashSet<string> capabilities, List<string> errors, List<string> warnings)
    {
        const string file = OemPackageLayout.ResetsFile;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var documentationOnly = 0;
        foreach (var r in resets)
        {
            var id = CheckId(file, "reset", r.Id, ids, errors);
            var what = $"reset '{id}'";
            CheckEcu(file, what, r.EcuId, ecuIds, required: r.Method is "ecu_reset" or "routine" or "did_write", errors);
            CheckName(file, what, r.Name, errors);
            if (!OemResetKinds.Purposes.Contains(r.Purpose ?? "", StringComparer.Ordinal))
                errors.Add($"{file}: {what} has unknown purpose '{r.Purpose}'.");
            CheckIdentifier(file, what, "routine_id", r.RoutineId, errors);
            CheckIdentifier(file, what, "did", r.Did, errors);
            if (r.ResetType is < 0 or > 0x7F)
                errors.Add($"{file}: {what} reset_type must be 0x00..0x7F.");
            if (r.DataHex is not null && !HexBytes().IsMatch(r.DataHex))
                errors.Add($"{file}: {what} data_hex must be hex byte pairs, e.g. \"01 A0\".");
            if (r.ProcedureId is not null && !procedureIds.Contains(r.ProcedureId))
                errors.Add($"{file}: {what} procedure_id '{r.ProcedureId}' has no procedures/{r.ProcedureId}.json.");

            var known = r.Method switch
            {
                "ecu_reset" => r.ResetType is not null,
                "routine" => r.RoutineId is not null,
                "did_write" => r.Did is not null && r.DataHex is not null,
                "procedure" => r.ProcedureId is not null,
                _ => true,
            };
            if (!OemResetKinds.Methods.Contains(r.Method ?? "", StringComparer.Ordinal))
                errors.Add($"{file}: {what} has unknown method '{r.Method}'.");
            else if (!known)
                documentationOnly++;

            if (r.MaxDurationSeconds is <= 0 || (r.MaxDurationSeconds is not null && r.Method != "routine"))
                errors.Add($"{file}: {what} max_duration_seconds must be positive and is for routines only.");
            if (r.EngineState is not null && !OemEngineStates.All.Contains(r.EngineState, StringComparer.Ordinal))
                errors.Add($"{file}: {what} has unknown engine_state '{r.EngineState}'.");
            CheckStrings(file, $"{what} preconditions", r.Preconditions, errors);
            CheckStrings(file, $"{what} platforms", r.Platforms, errors);
            CheckSession(file, what, r.Session, errors);
            CheckWriteGate(file, what, r.RequiredCapability, r.SafetyWarningRefs, capabilities, errors);
            CheckConfidence(file, what, r.Confidence, errors);
        }

        if (documentationOnly > 0)
            warnings.Add($"{file}: {documentationOnly} reset(s) do not have the identifier their method needs yet and are documentation only.");
    }

    // ---------- shared ----------

    private static string CheckId(string file, string kind, string? id, HashSet<string> seen, List<string> errors)
    {
        if (!PackagePathRules.IsSafeId(id ?? "", lowerCaseOnly: false) || id!.EndsWith('.'))
            errors.Add($"{file}: {kind} id '{id}' is empty or contains unsupported characters.");
        else if (!seen.Add(id))
            errors.Add($"{file}: duplicate {kind} id '{id}'.");
        return id ?? "";
    }

    private static void CheckEcu(string file, string what, string? ecuId, IReadOnlySet<string> ecuIds, bool required, List<string> errors)
    {
        if (ecuId is null)
        {
            if (required)
                errors.Add($"{file}: {what} needs an ecu_id.");
            return;
        }

        if (!ecuIds.Contains(ecuId))
            errors.Add($"{file}: {what} references unknown ECU id '{ecuId}'.");
    }

    private static void CheckName(string file, string what, string? name, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(name))
            errors.Add($"{file}: {what} has no name.");
    }

    private static void CheckIdentifier(string file, string what, string field, int? value, List<string> errors)
    {
        if (value is < 0 or > 0xFFFF)
            errors.Add($"{file}: {what} {field} must be 0x0000..0xFFFF.");
    }

    private static void CheckSession(string file, string what, int? session, List<string> errors)
    {
        if (session is < 0 or > 0xFF)
            errors.Add($"{file}: {what} session must be 0x00..0xFF.");
    }

    private static void CheckConfidence(string file, string what, string? confidence, List<string> errors)
    {
        if (!OemConfidence.All.Contains(confidence ?? "", StringComparer.Ordinal))
            errors.Add($"{file}: {what} has unknown confidence '{confidence}' (expected source, derived, observed or unverified).");
    }

    private static void CheckStrings(string file, string what, IReadOnlyList<string>? values, List<string> errors)
    {
        if (values is not null && values.Any(string.IsNullOrWhiteSpace))
            errors.Add($"{file}: {what} must not contain empty values.");
    }

    private static void CheckWriteGate(
        string file, string what, string? capability, IReadOnlyList<string>? safetyRefs, HashSet<string> capabilities,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(capability))
            errors.Add($"{file}: {what} writes to the vehicle and must name a required_capability.");
        else if (!capabilities.Contains(capability))
            errors.Add($"{file}: {what} requires capability '{capability}', which the manifest does not declare.");
        if (safetyRefs is null || safetyRefs.Count == 0 || safetyRefs.Any(string.IsNullOrWhiteSpace))
            errors.Add($"{file}: {what} writes to the vehicle and must carry at least one safety_warning_refs entry.");
    }
}
