using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OpenBedside.Contracts;
using OpenBedside.Hl7;
using OpenBedside.Messaging;

namespace OpenBedside.Tests;

/// <summary>
/// Boots the real gateway with a simulated 3-bed ICU — monitors over TCP, a ventilator over UDP,
/// pump racks polled over TCP, an HIS sending ADT over MLLP — under 5 % corruption, and checks that
/// data comes out of every interface.
/// </summary>
public class GatewayIntegrationTests
{
    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>Pump racks listen on base, base+1, …: find a block of 8 free ports so nothing else lands inside it.</summary>
    private static int PumpBase()
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            int b = Random.Shared.Next(20000, 30000);
            var held = new List<TcpListener>();
            try
            {
                for (int i = 0; i < 8; i++) { var l = new TcpListener(IPAddress.Loopback, b + i); l.Start(); held.Add(l); }
                return b;
            }
            catch (SocketException) { }
            finally { held.ForEach(l => l.Stop()); }
        }
        throw new InvalidOperationException("No free port block");
    }

    private static async Task<JsonElement> WaitFor(HttpClient http, string url, Func<JsonElement, bool> ok, DateTime deadline)
    {
        JsonElement last = default;
        while (DateTime.UtcNow < deadline)
        {
            last = JsonDocument.Parse(await http.GetStringAsync(url)).RootElement;
            if (ok(last)) return last;
            await Task.Delay(250);
        }
        Assert.Fail($"Timed out waiting for {url}: {last}");
        return last;
    }

    [Fact]
    public async Task Simulated_ICU_flows_through_every_interface()
    {
        int adtPort = FreePort();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Gateway:EmbeddedEmrPort", FreePort().ToString())
            .UseSetting("Gateway:BspPort", FreePort().ToString())
            .UseSetting("Gateway:VentilatorPort", FreePort().ToString())
            .UseSetting("Gateway:AdtPort", adtPort.ToString())
            .UseSetting("Gateway:SimulatorPumpBasePort", PumpBase().ToString())
            .UseSetting("Gateway:EmbeddedSimulatorBeds", "3")
            .UseSetting("Gateway:SimulatorCorruptionRate", "0.05") // stress resync, lost datagrams, LRC errors
            .UseSetting("Gateway:AdtEventSeconds", "0")
            .UseSetting("Gateway:Hl7IntervalSeconds", "1")
            .UseSetting("Gateway:OutboundQueuePath", "")
            .UseSetting("Messaging:Site", "test/icu"));
        var http = factory.CreateClient();
        var deadline = DateTime.UtcNow.AddSeconds(30);

        // the integration event stream, as an external consumer would see it
        var bus = factory.Services.GetRequiredService<IEventBus>();
        var vitalsSeen = new System.Collections.Concurrent.ConcurrentBag<VitalsObserved>();
        var heartbeats = new System.Collections.Concurrent.ConcurrentBag<SiteHeartbeat>();
        await using var s1 = bus.Subscribe<VitalsObserved>("test", (e, _) => { vitalsSeen.Add(e); return Task.CompletedTask; });
        await using var s2 = bus.Subscribe<SiteHeartbeat>("test", (e, _) => { heartbeats.Add(e); return Task.CompletedTask; });

        // all three beds admitted by the HIS, with vitals and NEWS2
        var ward = await WaitFor(http, "/api/ward", w => w.GetArrayLength() == 3 && w.EnumerateArray().All(b =>
            b.TryGetProperty("patient", out _) && b.TryGetProperty("news2", out _)), deadline);
        var bed1 = ward[0];
        Assert.Equal("ICU-01", bed1.GetProperty("bed").GetString());
        Assert.True(bed1.GetProperty("links").GetProperty("monitor").GetProperty("online").GetBoolean());
        Assert.InRange(bed1.GetProperty("hr").GetDouble(), 20, 220);

        // ventilator (UDP) on bed 3 and pumps (polled) on bed 2
        var bed3 = await WaitFor(http, "/api/beds/ICU-03", b => b.TryGetProperty("vent", out _), deadline);
        Assert.Equal("VC-AC", bed3.GetProperty("vent").GetProperty("mode").GetString());
        var bed2 = await WaitFor(http, "/api/beds/ICU-02", b => b.GetProperty("pumps").GetArrayLength() == 2, deadline);
        Assert.Equal("Norepinephrine", bed2.GetProperty("pumps")[0].GetProperty("drug").GetString());

        // HL7: ADT came in and was ACKed; ORU went out carrying the ADT demographics and device data
        var log = await WaitFor(http, "/api/hl7?max=200", l => l.EnumerateArray().Any(e => e.GetProperty("type").GetString() == "ORU^R01" && e.GetProperty("bed").GetString() == "ICU-02"), deadline);
        var adt = log.EnumerateArray().First(e => e.GetProperty("type").GetString() == "ADT^A01");
        Assert.Equal("AA", adt.GetProperty("ackCode").GetString());
        var oru = Hl7Message.Parse(log.EnumerateArray().First(e => e.GetProperty("type").GetString() == "ORU^R01" && e.GetProperty("bed").GetString() == "ICU-02").GetProperty("message").GetString()!);
        Assert.Equal(bed2.GetProperty("patient").GetProperty("mrn").GetString(), oru.Get("PID", 3));
        var raw = oru.Raw;
        Assert.Contains("147842^MDC_ECG_HEART_RATE^MDC", raw);
        Assert.Contains("157784^MDC_FLOW_FLUID_PUMP^MDC", raw);
        Assert.Contains("IPX-ICU-02-CH1", raw);

        // our MLLP listener answers a foreign HIS too — and rejects what it can't handle
        var ack = Hl7Message.Parse(await MllpClient.SendAsync("127.0.0.1", adtPort, "MSH|^~\\&|LAB|H|||||ORU^R01|X1|P|2.5\rPID|1||9", TimeSpan.FromSeconds(5), default));
        Assert.Equal("AR", ack.Get("MSA", 1));
        Assert.Equal("X1", ack.Get("MSA", 2));

        // FHIR
        var mrn = bed2.GetProperty("patient").GetProperty("mrn").GetString();
        var fhirRes = await http.GetAsync($"/fhir/Observation?patient=Patient/{mrn}");
        Assert.Equal("application/fhir+json", fhirRes.Content.Headers.ContentType?.MediaType);
        var bundle = JsonDocument.Parse(await fhirRes.Content.ReadAsStringAsync()).RootElement;
        var codes = bundle.GetProperty("entry").EnumerateArray()
            .Select(e => e.GetProperty("resource").GetProperty("code").GetProperty("coding")[0].GetProperty("code").GetString()).ToList();
        Assert.Contains("8867-4", codes);
        Assert.Contains("85354-9", codes);
        Assert.Contains("NEWS2", codes);
        var patient = JsonDocument.Parse(await http.GetStringAsync($"/fhir/Patient/{mrn}")).RootElement;
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", patient.GetProperty("birthDate").GetString()!);
        var devices = JsonDocument.Parse(await http.GetStringAsync("/fhir/Device")).RootElement.GetProperty("entry");
        Assert.True(devices.GetArrayLength() >= 6); // 3 monitors + 1 vent + 2 pump racks
        var missing = await http.GetAsync("/fhir/Patient/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        // operations + protocol lab
        var metrics = await http.GetStringAsync("/metrics");
        Assert.Contains("openbedside_devices_online{protocol=\"VNT/UDP\"} 1", metrics);
        Assert.Contains("openbedside_hl7_messages_total{direction=\"in\",type=\"ADT^A01\"} 3", metrics);
        var capture = JsonDocument.Parse(await http.GetStringAsync("/api/tap/capture?link=BSP")).RootElement.GetProperty("hex").GetString()!;
        var analysis = await http.PostAsync("/api/analyze", new StringContent(capture));
        var result = JsonDocument.Parse(await analysis.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("AA 55", result.GetProperty("syncHex").GetString());
        Assert.Contains("CRC-16/CCITT-FALSE", result.GetProperty("checksum").GetString());

        // integration events: scored vitals carry MDC codes and the site; the heartbeat summarises every bed
        var v = vitalsSeen.First(e => e.Bed == "ICU-02" && e.PatientMrn is not null);
        Assert.Equal("test/icu", v.Site);
        Assert.Contains(v.Vitals, x => x.Mdc == "147842" && x.Ucum == "/min");
        var hb = heartbeats.OrderBy(h => h.OccurredAt).Last();
        Assert.Equal(3, hb.Beds.Count);
        Assert.True(hb.DevicesOnline >= 6);
        var ready = await http.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
    }

    [Fact]
    public async Task Outbound_hl7_survives_an_emr_outage_in_order_and_rejects_go_to_dead_letters()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Gateway:EmbeddedEmrPort", FreePort().ToString())
            .UseSetting("Gateway:BspPort", FreePort().ToString())
            .UseSetting("Gateway:VentilatorPort", FreePort().ToString())
            .UseSetting("Gateway:AdtPort", FreePort().ToString())
            .UseSetting("Gateway:SimulatorPumpBasePort", PumpBase().ToString())
            .UseSetting("Gateway:EmbeddedSimulatorBeds", "2")
            .UseSetting("Gateway:SimulatorCorruptionRate", "0")
            .UseSetting("Gateway:AdtEventSeconds", "0")
            .UseSetting("Gateway:Hl7IntervalSeconds", "1")
            .UseSetting("Gateway:OutboundQueuePath", ""));
        var http = factory.CreateClient();
        var deadline = DateTime.UtcNow.AddSeconds(60);
        static JsonElement Q(JsonElement r) => r.GetProperty("queue");

        // interface operations need the clinical-engineer role
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PutAsync("/api/emr/mode/down", null)).StatusCode);
        (await http.PostAsync("/api/auth/login/biomed", null)).EnsureSuccessStatusCode();

        // 1. flowing normally
        await WaitFor(http, "/api/outbound", r => Q(r).GetProperty("delivered").GetInt64() >= 3, deadline);

        // 2. EMR goes down: messages pile up, nothing is lost
        (await http.PutAsync("/api/emr/mode/down", null)).EnsureSuccessStatusCode();
        await WaitFor(http, "/api/outbound", r => Q(r).GetProperty("depth").GetInt32() >= 5 && Q(r).GetProperty("retries").GetInt64() >= 1, deadline);
        long deliveredBefore = Q(JsonDocument.Parse(await http.GetStringAsync("/api/outbound")).RootElement).GetProperty("delivered").GetInt64();

        // 3. back online: the backlog drains
        (await http.PutAsync("/api/emr/mode/online", null)).EnsureSuccessStatusCode();
        await http.PostAsync("/api/outbound/retry", null);
        await WaitFor(http, "/api/outbound", r => Q(r).GetProperty("depth").GetInt32() <= 2 && Q(r).GetProperty("delivered").GetInt64() > deliveredBefore + 4, deadline);

        // ...and in order: the EMR's ACK control ids rise with our control ids
        var log = JsonDocument.Parse(await http.GetStringAsync("/api/hl7?max=400")).RootElement.EnumerateArray()
            .Where(e => e.GetProperty("direction").GetString() == "Out" && e.TryGetProperty("ackCode", out var c) && c.GetString() == "AA")
            .Select(e => (ours: e.GetProperty("controlId").GetString()!, theirs: Hl7Message.Parse(e.GetProperty("ack").GetString()!).ControlId))
            .OrderBy(x => x.ours, StringComparer.Ordinal).ToList();
        Assert.True(log.Count > 8);
        Assert.Equal(log.Select(x => x.theirs).OrderBy(x => x, StringComparer.Ordinal), log.Select(x => x.theirs));

        // 4. EMR rejects: messages are dead-lettered instead of blocking the line, and can be resent
        (await http.PutAsync("/api/emr/mode/reject", null)).EnsureSuccessStatusCode();
        var dead = await WaitFor(http, "/api/outbound", r => Q(r).GetProperty("deadLetters").GetArrayLength() >= 2, deadline);
        long id = Q(dead).GetProperty("deadLetters")[0].GetProperty("id").GetInt64();
        (await http.PutAsync("/api/emr/mode/online", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Accepted, (await http.PostAsync($"/api/outbound/dead/{id}/resend", null)).StatusCode);
        await WaitFor(http, "/api/outbound", r => !Q(r).GetProperty("deadLetters").EnumerateArray().Any(d => d.GetProperty("id").GetInt64() == id), deadline);
    }

    [Fact]
    public async Task Actions_are_role_based_and_audited_with_the_signed_in_name()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Gateway:EmbeddedEmrPort", "0")
            .UseSetting("Gateway:BspPort", FreePort().ToString())
            .UseSetting("Gateway:VentilatorPort", FreePort().ToString())
            .UseSetting("Gateway:AdtPort", FreePort().ToString())
            .UseSetting("Gateway:SimulatorPumpBasePort", PumpBase().ToString())
            .UseSetting("Gateway:EmbeddedSimulatorBeds", "1")
            .UseSetting("Gateway:AdtEventSeconds", "0")
            .UseSetting("Gateway:OutboundQueuePath", ""));
        var http = factory.CreateClient();
        await WaitFor(http, "/api/ward", w => w.GetArrayLength() > 0, DateTime.UtcNow.AddSeconds(30));
        var limits = new StringContent("""{"hrLow":45,"hrHigh":130,"spO2Low":88,"rrLow":8,"rrHigh":28,"mapLow":65,"sysHigh":170,"tempHigh":38.5}""", System.Text.Encoding.UTF8, "application/json");

        // reading is open, changing is not
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/beds/ICU-01/limits")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PutAsync("/api/beds/ICU-01/limits", limits)).StatusCode);

        // a nurse may chart but not change alarm limits
        var me = JsonDocument.Parse(await (await http.PostAsync("/api/auth/login/nurse", null)).Content.ReadAsStringAsync()).RootElement;
        Assert.Contains("validate-chart", me.GetProperty("can").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PutAsync("/api/beds/ICU-01/limits", limits)).StatusCode);

        // a physician may
        (await http.PostAsync("/api/auth/logout", null)).EnsureSuccessStatusCode();
        (await http.PostAsync("/api/auth/login/physician", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await http.PutAsync("/api/beds/ICU-01/limits", limits)).StatusCode);

        var audit = JsonDocument.Parse(await http.GetStringAsync("/api/audit")).RootElement.EnumerateArray().ToList();
        var change = audit.First(e => e.GetProperty("action").GetString() == "Alarm limits changed");
        Assert.Equal("Dr. Deniz Aras", change.GetProperty("user").GetString());
        Assert.Contains("HR low 50→45", change.GetProperty("detail").GetString());
    }
}
