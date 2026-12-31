using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using OpenBedside.Clinical;
using OpenBedside.Hl7;

namespace OpenBedside.Gateway;

public sealed record AdtResult(string AckCode, string Text, string? Bed, string Trigger);

/// <summary>
/// Applies ADT to the ward: the HIS is the source of truth for who lies in which bed.
/// A01/A04 admit, A02 transfer, A03/A11 discharge, A08 demographic update. Pure logic, unit-tested.
/// </summary>
public static class AdtProcessor
{
    /// <summary>PV1-3 "ICU^^03" (point of care ^ room ^ bed) → "ICU-03".</summary>
    public static string? BedFrom(Hl7Message m, int field)
    {
        var unit = m.Get("PV1", field, 1);
        var bed = m.Get("PV1", field, 3);
        if (bed.Length == 0) return unit.Length == 0 ? null : unit;
        return unit.Length == 0 ? bed : $"{unit}-{bed}";
    }

    public static Patient PatientFrom(Hl7Message m) => new(
        m.Get("PID", 3, 1), m.Get("PID", 5, 1), m.Get("PID", 5, 2),
        m.Get("PID", 7) is { Length: > 0 } dob ? dob : null,
        m.Get("PID", 8) is { Length: > 0 } sex ? sex : null,
        m.Get("PV1", 19) is { Length: > 0 } visit ? visit : null);

    public static AdtResult Apply(Hl7Message m, WardState ward, AlarmEngine alarms, DateTimeOffset now)
    {
        if (m.Get("MSH", 9, 1) != "ADT")
            return new("AR", $"Unsupported message type {m.MessageType} — this interface accepts ADT only", null, "");
        var trigger = m.Get("MSH", 9, 2);
        if (trigger.Length == 0) trigger = m.Get("EVN", 1);
        if (!m.Has("PID")) return new("AE", "PID segment missing", null, trigger);
        var patient = PatientFrom(m);
        if (patient.Mrn.Length == 0) return new("AE", "PID-3 patient identifier missing", null, trigger);
        var bedName = BedFrom(m, 3);

        switch (trigger)
        {
            case "A01" or "A04":
            {
                if (bedName is null) return new("AE", "PV1-3 assigned location missing", null, trigger);
                ward.FindByPatient(patient.Mrn)?.Discharge(); // re-admission elsewhere: one patient, one bed
                var bed = ward.GetOrAdd(bedName);
                alarms.ClearBed(bed.Bed, now);
                bed.Admit(patient, now);
                return new("AA", $"Admitted {patient.Mrn} to {bed.Bed}", bed.Bed, trigger);
            }
            case "A02":
            {
                if (bedName is null) return new("AE", "PV1-3 new location missing", null, trigger);
                var from = ward.FindByPatient(patient.Mrn) ?? (BedFrom(m, 6) is { } prior ? ward.Get(prior) : null);
                var admittedAt = from?.AdmittedAt ?? now;
                if (from is not null) { alarms.ClearBed(from.Bed, now); from.Discharge(); }
                var to = ward.GetOrAdd(bedName);
                to.Admit(patient, admittedAt);
                return new("AA", $"Transferred {patient.Mrn} {from?.Bed ?? "?"} → {to.Bed}", to.Bed, trigger);
            }
            case "A03" or "A11":
            {
                var bed = ward.FindByPatient(patient.Mrn);
                if (bed is null) return new("AE", $"Patient {patient.Mrn} is not admitted", bedName, trigger);
                alarms.ClearBed(bed.Bed, now);
                bed.Discharge();
                return new("AA", $"Discharged {patient.Mrn} from {bed.Bed}", bed.Bed, trigger);
            }
            case "A08":
            {
                var bed = ward.FindByPatient(patient.Mrn);
                if (bed is null) return new("AA", $"Patient {patient.Mrn} not on this unit — update ignored", bedName, trigger);
                bed.UpdateDemographics(patient);
                return new("AA", $"Updated {patient.Mrn}", bed.Bed, trigger);
            }
            default:
                return new("AA", $"ADT^{trigger} accepted, no action", bedName, trigger);
        }
    }
}

/// <summary>MLLP server for ADT from the HIS. Every message is acknowledged (AA/AE/AR).</summary>
public sealed class AdtListener(
    IOptions<GatewayOptions> options,
    WardState ward,
    AlarmEngine alarms,
    MessageLog messages,
    IHubContext<MonitorHub> hub,
    ProtocolTap tap,
    IntegrationEvents events,
    ILogger<AdtListener> log) : BackgroundService
{
    private long _ackId;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Any, options.Value.AdtPort);
        listener.Start();
        log.LogInformation("ADT from HIS (HL7 v2 / MLLP) on tcp/{Port}", options.Value.AdtPort);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleAsync(client, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        var reader = new MllpReader();
        var buf = new byte[8192];
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                while (!ct.IsCancellationRequested)
                {
                    int n = await stream.ReadAsync(buf, ct);
                    if (n == 0) break;
                    tap.CaptureRaw("MLLP", remote, buf.AsSpan(0, n));
                    foreach (var text in reader.Feed(buf.AsSpan(0, n)))
                    {
                        var ack = await ProcessAsync(text, remote, ct);
                        var framed = Mllp.Frame(ack);
                        await stream.WriteAsync(framed, ct);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        }
    }

    private async Task<string> ProcessAsync(string text, string remote, CancellationToken ct)
    {
        string ackId = $"ACK{Interlocked.Increment(ref _ackId).ToString("D6", CultureInfo.InvariantCulture)}";
        Hl7Message msg;
        try { msg = Hl7Message.Parse(text); }
        catch (FormatException ex)
        {
            log.LogWarning("Unparseable HL7 from {Remote}: {Message}", remote, ex.Message);
            // can't echo MSH-10 of a message we can't read: minimal ACK
            return $"MSH|^~\\&|OPENBEDSIDE|ICU|||{OruBuilder.Timestamp(DateTimeOffset.Now)}||ACK|{ackId}|P|2.5\rMSA|AR||{OruBuilder.E(ex.Message)}";
        }

        var result = AdtProcessor.Apply(msg, ward, alarms, DateTimeOffset.UtcNow);
        var ack = AckBuilder.Build(msg, result.AckCode, result.AckCode == "AA" ? null : result.Text, ackId);
        log.LogInformation("{Type} {Control} → {Ack}: {Text}", msg.MessageType, msg.ControlId, result.AckCode, result.Text);

        if (result.AckCode == "AA") events.AdtOccurred(result, result.Bed is null ? null : ward.Get(result.Bed));

        var entry = messages.Add(Hl7Direction.In, msg.MessageType, result.Bed, msg.ControlId, msg.Raw, ack, options.Value.Hl7LensBaseUrl);
        await hub.Clients.All.SendAsync("hl7", entry, ct);
        if (result.Bed is not null)
        {
            var bed = ward.Get(result.Bed);
            if (bed is not null) await hub.Clients.All.SendAsync("bed", Dashboard.BedDto(bed, ward, alarms, options.Value), ct);
        }
        if (result.Trigger == "A02") foreach (var b in ward.All) await hub.Clients.All.SendAsync("bed", Dashboard.BedDto(b, ward, alarms, options.Value), ct);

        if (tap.Active)
        {
            var bytes = Mllp.Frame(msg.Raw);
            tap.Record("MLLP", remote, bytes, [new(0, 1, "sync"), new(1, bytes.Length - 3, "ascii"), new(bytes.Length - 2, 2, "sync")],
                $"← {msg.MessageType} {msg.ControlId} → {result.AckCode} {result.Text}");
            var ackBytes = Encoding.UTF8.GetBytes(ack);
            tap.Record("MLLP", remote, ackBytes, [new(0, ackBytes.Length, "ascii")], $"→ ACK {result.AckCode}");
        }
        return ack;
    }
}
