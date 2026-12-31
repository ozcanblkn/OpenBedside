using System.Globalization;
using OpenBedside.Protocol;

namespace OpenBedside.Gateway;

/// <summary>
/// Read-only FHIR R4 facade over the live ward. Observations follow the FHIR vital-signs
/// profile (LOINC + category vital-signs) and also carry the device's IEEE 11073 MDC code.
/// </summary>
public sealed record FhirResource(string Type, string Id, object Body);

public static class Fhir
{
    private const string Loinc = "http://loinc.org";
    private const string Mdc = "urn:iso:std:iso:11073:10101";
    private const string Ucum = "http://unitsofmeasure.org";

    private static readonly Dictionary<VitalParameter, (string code, string display)> LoincCodes = new()
    {
        [VitalParameter.HeartRate] = ("8867-4", "Heart rate"),
        [VitalParameter.SpO2] = ("59408-5", "Oxygen saturation in Arterial blood by Pulse oximetry"),
        [VitalParameter.RespRate] = ("9279-1", "Respiratory rate"),
        [VitalParameter.Temperature] = ("8310-5", "Body temperature"),
    };

    public static FhirResource? Patient(BedState b)
    {
        if (b.Patient is not { } p) return null;
        return new("Patient", p.Mrn, new
        {
            resourceType = "Patient",
            id = p.Mrn,
            identifier = new[] { new { system = "urn:openbedside:mrn", value = p.Mrn } },
            name = new[] { new { family = p.Family, given = new[] { p.Given } } },
            gender = p.Sex switch { "F" => "female", "M" => "male", "O" => "other", _ => "unknown" },
            birthDate = p.BirthDate is { Length: 8 } d ? $"{d[..4]}-{d[4..6]}-{d[6..]}" : null,
        });
    }

    public static IEnumerable<FhirResource> Devices(BedState b, TimeSpan timeout)
    {
        foreach (var (link, type) in new[] { (b.Monitor, "Patient monitor"), (b.Ventilator, "Ventilator"), (b.PumpLink, "Infusion pump rack") })
        {
            if (link.DeviceId is null) continue;
            yield return new("Device", link.DeviceId, new
            {
                resourceType = "Device",
                id = link.DeviceId,
                identifier = new[] { new { system = "urn:openbedside:device", value = link.DeviceId } },
                deviceName = new[] { new { name = link.Model ?? type, type = "model-name" } },
                type = new { text = type },
                status = link.IsOnline(timeout) ? "active" : "inactive",
                location = new { display = b.Bed },
                patient = b.Patient is null ? null : new { reference = $"Patient/{b.Patient.Mrn}" },
            });
        }
    }

    public static object Bundle(string type, IEnumerable<FhirResource> resources, string baseUrl) => new
    {
        resourceType = "Bundle",
        type,
        timestamp = DateTimeOffset.UtcNow,
        entry = resources.Select(r => new
        {
            fullUrl = $"{baseUrl}/{r.Type}/{r.Id}",
            resource = r.Body,
            search = type == "searchset" ? new { mode = "match" } : null,
        }),
    };

    /// <summary>Latest vital-sign Observations for a bed (blood pressure as one panel with components).</summary>
    public static IEnumerable<FhirResource> Observations(BedState b)
    {
        if (b.ObservedAt is not { } at || b.Patient is null) yield break;
        string when = at.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture);
        var subject = new { reference = $"Patient/{b.Patient!.Mrn}" };
        var device = new { reference = $"Device/{b.Monitor.DeviceId}" };
        var category = new[] { new { coding = new[] { new { system = "http://terminology.hl7.org/CodeSystem/observation-category", code = "vital-signs", display = "Vital Signs" } } } };
        string stamp = at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        foreach (var r in b.Readings)
        {
            var info = r.Parameter.Info();
            if (!LoincCodes.TryGetValue(r.Parameter, out var loinc)) continue;
            var obsId = $"{b.Monitor.DeviceId}-{info.MdcRefId}-{stamp}".ToLowerInvariant().Replace('_', '-');
            yield return new FhirResource("Observation", obsId, new
            {
                resourceType = "Observation",
                id = obsId,
                status = "final",
                category,
                code = new
                {
                    coding = new object[]
                    {
                        new { system = Loinc, code = loinc.code, display = loinc.display },
                        new { system = Mdc, code = info.MdcCode, display = info.MdcRefId },
                    },
                    text = info.Display,
                },
                subject,
                device,
                effectiveDateTime = when,
                valueQuantity = new { value = r.Value, unit = info.UnitDisplay, system = Ucum, code = info.Ucum },
            });
        }

        if (b.Value(VitalParameter.NibpSystolic) is { } sys && b.Value(VitalParameter.NibpDiastolic) is { } dia)
        {
            object Component(string code, string display, string mdc, string mdcRef, double v) => new
            {
                code = new { coding = new object[] { new { system = Loinc, code, display }, new { system = Mdc, code = mdc, display = mdcRef } } },
                valueQuantity = new { value = v, unit = "mmHg", system = Ucum, code = "mm[Hg]" },
            };
            var obsId = $"{b.Monitor.DeviceId}-nibp-{stamp}".ToLowerInvariant();
            yield return new FhirResource("Observation", obsId, new
            {
                resourceType = "Observation",
                id = obsId,
                status = "final",
                category,
                code = new { coding = new[] { new { system = Loinc, code = "85354-9", display = "Blood pressure panel with all children optional" } }, text = "Blood pressure" },
                subject,
                device,
                effectiveDateTime = when,
                component = new[]
                {
                    Component("8480-6", "Systolic blood pressure", "150021", "MDC_PRESS_BLD_NONINV_SYS", sys),
                    Component("8462-4", "Diastolic blood pressure", "150022", "MDC_PRESS_BLD_NONINV_DIA", dia),
                },
            });
        }

        if (b.News2 is { } n)
        {
            var obsId = $"{b.Monitor.DeviceId}-news2-{stamp}".ToLowerInvariant();
            yield return new FhirResource("Observation", obsId, new
            {
                resourceType = "Observation",
                id = obsId,
                status = "final",
                category = new[] { new { coding = new[] { new { system = "http://terminology.hl7.org/CodeSystem/observation-category", code = "survey", display = "Survey" } } } },
                code = new { coding = new[] { new { system = "urn:openbedside:score", code = "NEWS2", display = "National Early Warning Score 2" } }, text = "NEWS2" },
                subject,
                effectiveDateTime = when,
                valueInteger = n.Total,
                interpretation = new[] { new { text = $"{n.Risk}: {n.ClinicalResponse}" } },
                component = n.Components.Select(kv => new { code = new { text = kv.Key }, valueInteger = kv.Value }),
            });
        }
    }

    /// <summary>History for one LOINC code from the 5-second trend buffer (Observation?patient=…&amp;code=…).</summary>
    public static IEnumerable<FhirResource> History(BedState b, string code)
    {
        if (b.Patient is null) yield break;
        Func<TrendPoint, double?>? pick = code switch
        {
            "8867-4" => t => t.Hr, "59408-5" => t => t.SpO2, "9279-1" => t => t.Rr, "8310-5" => t => t.Temp,
            "8480-6" => t => t.Sys, "8462-4" => t => t.Dia, "8478-0" => t => t.Map,
            _ => null,
        };
        if (pick is null) yield break;
        var (display, ucum, unit) = code switch
        {
            "8867-4" => ("Heart rate", "/min", "bpm"), "59408-5" => ("Oxygen saturation", "%", "%"), "9279-1" => ("Respiratory rate", "/min", "rpm"),
            "8310-5" => ("Body temperature", "Cel", "°C"), "8480-6" => ("Systolic blood pressure", "mm[Hg]", "mmHg"),
            "8462-4" => ("Diastolic blood pressure", "mm[Hg]", "mmHg"), _ => ("Mean blood pressure", "mm[Hg]", "mmHg"),
        };
        foreach (var t in b.Trend())
        {
            if (pick(t) is not { } v) continue;
            var id = $"{b.Bed}-{code}-{t.T / 1000}".ToLowerInvariant();
            yield return new("Observation", id, new
            {
                resourceType = "Observation",
                id,
                status = "final",
                category = new[] { new { coding = new[] { new { system = "http://terminology.hl7.org/CodeSystem/observation-category", code = "vital-signs" } } } },
                code = new { coding = new[] { new { system = Loinc, code, display } } },
                subject = new { reference = $"Patient/{b.Patient.Mrn}" },
                effectiveDateTime = DateTimeOffset.FromUnixTimeMilliseconds(t.T).ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture),
                valueQuantity = new { value = v, unit, system = Ucum, code = ucum },
            });
        }
    }
}
