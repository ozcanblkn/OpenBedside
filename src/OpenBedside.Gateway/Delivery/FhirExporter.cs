using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenBedside.Contracts;
using OpenBedside.Messaging;

namespace OpenBedside.Gateway;

public sealed class FhirExportOptions
{
    public const string Section = "FhirExport";
    /// <summary>Base URL of a FHIR R4 server (e.g. HAPI, Azure Health Data Services, Google Cloud Healthcare). Empty = off.</summary>
    public string? BaseUrl { get; set; }
    /// <summary>Optional static bearer token; in production obtain one via SMART Backend Services instead.</summary>
    public string? BearerToken { get; set; }
    /// <summary>Per-bed throttle: charting every few seconds floods an EHR; one set a minute matches a flowsheet.</summary>
    public int MinIntervalSeconds { get; set; } = 60;
    public int MaxAttempts { get; set; } = 3;
}

/// <summary>
/// Pushes scored vitals to an external FHIR R4 server as one <c>transaction</c> Bundle per set:
/// the Patient by conditional update on the MRN identifier, Observations by conditional create on an
/// event-derived identifier — so a redelivered event (at-least-once bus) never creates duplicates.
/// It consumes the integration event stream, so it can run in the gateway or as a separate service.
/// </summary>
public sealed class FhirExporter(IEventBus bus, IHttpClientFactory http, IOptions<FhirExportOptions> options, ILogger<FhirExporter> log)
    : EventConsumer<VitalsObserved>(bus)
{
    public const string HttpClientName = "fhir-export";
    private const string Loinc = "http://loinc.org", Mdc = "urn:iso:std:iso:11073:10101", Ucum = "http://unitsofmeasure.org";
    private const string MrnSystem = "urn:openbedside:mrn", EventSystem = "urn:openbedside:observation";
    private static readonly Dictionary<string, (string Code, string Display)> LoincByParameter = new()
    {
        ["HeartRate"] = ("8867-4", "Heart rate"),
        ["SpO2"] = ("59408-5", "Oxygen saturation in Arterial blood by Pulse oximetry"),
        ["RespRate"] = ("9279-1", "Respiratory rate"),
        ["Temperature"] = ("8310-5", "Body temperature"),
        ["NibpMean"] = ("8478-0", "Mean blood pressure"),
    };

    private readonly Dictionary<string, DateTimeOffset> _lastByBed = [];
    private long _exported, _failed, _skipped;
    private string? _lastError;
    private DateTimeOffset? _lastExportAt;

    protected override string Subscriber => "fhir-export";
    // Losing a vitals set while the EHR is down is acceptable (the next one follows in a minute); unbounded growth is not.
    protected override SubscriptionOptions Options => new(MaxLength: 10_000);

    public object Status => new
    {
        enabled = !string.IsNullOrWhiteSpace(options.Value.BaseUrl),
        target = options.Value.BaseUrl,
        exported = Interlocked.Read(ref _exported),
        failed = Interlocked.Read(ref _failed),
        throttled = Interlocked.Read(ref _skipped),
        lastExportAt = _lastExportAt,
        lastError = _lastError,
    };

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        string.IsNullOrWhiteSpace(options.Value.BaseUrl) ? Task.CompletedTask : base.ExecuteAsync(stoppingToken);

    protected override async Task HandleAsync(VitalsObserved e, CancellationToken ct)
    {
        if (e.PatientMrn is null) return; // never chart device data without an ADT association
        lock (_lastByBed)
        {
            if (_lastByBed.TryGetValue(e.Bed, out var last) && e.OccurredAt - last < TimeSpan.FromSeconds(options.Value.MinIntervalSeconds))
            {
                Interlocked.Increment(ref _skipped);
                return;
            }
            _lastByBed[e.Bed] = e.OccurredAt;
        }
        await ExportAsync(e, ct);
    }

    public async Task ExportAsync(VitalsObserved e, CancellationToken ct)
    {
        var o = options.Value;
        var body = JsonSerializer.Serialize(BuildTransaction(e), EventTypes.Json);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, o.BaseUrl!.TrimEnd('/'))
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/fhir+json"),
                };
                req.Headers.Accept.ParseAdd("application/fhir+json");
                if (!string.IsNullOrWhiteSpace(o.BearerToken)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.BearerToken);
                using var res = await http.CreateClient(HttpClientName).SendAsync(req, ct);
                if (res.IsSuccessStatusCode)
                {
                    Interlocked.Increment(ref _exported);
                    _lastExportAt = DateTimeOffset.UtcNow;
                    _lastError = null;
                    return;
                }
                var text = await res.Content.ReadAsStringAsync(ct);
                // 4xx other than 408/429 will not get better by retrying: surface it (dead-letter on RabbitMQ).
                bool transient = (int)res.StatusCode is >= 500 or 408 or 429;
                throw new FhirExportException($"FHIR server answered {(int)res.StatusCode}: {Trim(text)}", transient);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FhirExportException && !ct.IsCancellationRequested)
            {
                bool transient = ex is not FhirExportException { Transient: false };
                if (!transient || attempt >= o.MaxAttempts)
                {
                    Interlocked.Increment(ref _failed);
                    _lastError = ex.Message;
                    log.LogWarning("FHIR export for {Bed} failed after {Attempts} attempt(s): {Error}", e.Bed, attempt, ex.Message);
                    throw;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(250 * Math.Pow(4, attempt - 1)), ct);
            }
        }
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] + "…" : s;

    /// <summary>FHIR R4 transaction Bundle for one vitals set (vital-signs profile, LOINC + MDC + UCUM).</summary>
    public static object BuildTransaction(VitalsObserved e)
    {
        string patientUuid = "urn:uuid:" + Guid.NewGuid();
        string when = e.OccurredAt.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture);
        var (given, family) = SplitName(e.PatientName);
        var vitalSigns = new[] { new { coding = new[] { new { system = "http://terminology.hl7.org/CodeSystem/observation-category", code = "vital-signs", display = "Vital Signs" } } } };
        var subject = new { reference = patientUuid, display = e.PatientName };
        var device = e.MonitorId is null ? null : new { identifier = new { system = "urn:openbedside:device", value = e.MonitorId }, display = e.MonitorId };
        var entries = new List<object>
        {
            new
            {
                fullUrl = patientUuid,
                resource = new
                {
                    resourceType = "Patient",
                    identifier = new[] { new { system = MrnSystem, value = e.PatientMrn } },
                    name = new[] { new { family, given = given is null ? null : new[] { given } } },
                },
                request = new { method = "PUT", url = $"Patient?identifier={MrnSystem}|{e.PatientMrn}" },
            },
        };

        object Entry(string key, object resource) => new
        {
            fullUrl = "urn:uuid:" + Guid.NewGuid(),
            resource,
            request = new { method = "POST", url = "Observation", ifNoneExist = $"identifier={EventSystem}|{e.Id:N}-{key}" },
        };
        object[] Identifier(string key) => [new { system = EventSystem, value = $"{e.Id:N}-{key}" }];

        foreach (var v in e.Vitals)
        {
            if (!LoincByParameter.TryGetValue(v.Parameter, out var loinc)) continue;
            entries.Add(Entry(v.Parameter, new
            {
                resourceType = "Observation",
                meta = new { profile = new[] { "http://hl7.org/fhir/StructureDefinition/vitalsigns" } },
                identifier = Identifier(v.Parameter),
                status = "final",
                category = vitalSigns,
                code = new
                {
                    coding = new object?[] { new { system = Loinc, code = loinc.Code, display = loinc.Display }, v.Mdc is null ? null : new { system = Mdc, code = v.Mdc } }
                        .Where(c => c is not null),
                    text = loinc.Display,
                },
                subject,
                effectiveDateTime = when,
                device,
                valueQuantity = new { value = v.Value, unit = v.Ucum, system = Ucum, code = v.Ucum },
            }));
        }

        var sys = e.Vitals.FirstOrDefault(v => v.Parameter == "NibpSystolic");
        var dia = e.Vitals.FirstOrDefault(v => v.Parameter == "NibpDiastolic");
        if (sys is not null && dia is not null)
        {
            object Component(string code, string display, double value) => new
            {
                code = new { coding = new[] { new { system = Loinc, code, display } } },
                valueQuantity = new { value, unit = "mmHg", system = Ucum, code = "mm[Hg]" },
            };
            entries.Add(Entry("bp", new
            {
                resourceType = "Observation",
                meta = new { profile = new[] { "http://hl7.org/fhir/StructureDefinition/bp" } },
                identifier = Identifier("bp"),
                status = "final",
                category = vitalSigns,
                code = new { coding = new[] { new { system = Loinc, code = "85354-9", display = "Blood pressure panel with all children optional" } }, text = "Blood pressure" },
                subject,
                effectiveDateTime = when,
                device,
                component = new[] { Component("8480-6", "Systolic blood pressure", sys.Value), Component("8462-4", "Diastolic blood pressure", dia.Value) },
            }));
        }

        if (e.News2 is { } score)
        {
            entries.Add(Entry("news2", new
            {
                resourceType = "Observation",
                identifier = Identifier("news2"),
                status = "final",
                category = new[] { new { coding = new[] { new { system = "http://terminology.hl7.org/CodeSystem/observation-category", code = "survey" } } } },
                code = new { coding = new[] { new { system = "urn:openbedside:score", code = "NEWS2", display = "National Early Warning Score 2" } }, text = "NEWS2" },
                subject,
                effectiveDateTime = when,
                valueInteger = score,
                interpretation = e.News2Risk is null ? null : new[] { new { text = e.News2Risk } },
            }));
        }

        return new { resourceType = "Bundle", type = "transaction", timestamp = DateTimeOffset.UtcNow, entry = entries };
    }

    private static (string? Given, string Family) SplitName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return (null, "Unknown");
        int i = name.LastIndexOf(' ');
        return i < 0 ? (null, name) : (name[..i], name[(i + 1)..]);
    }
}

public sealed class FhirExportException(string message, bool transient) : Exception(message)
{
    public bool Transient { get; } = transient;
}
