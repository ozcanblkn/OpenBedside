using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenBedside.Contracts;
using OpenBedside.Gateway;
using OpenBedside.Messaging;

namespace OpenBedside.Tests;

public class FhirExportTests
{
    private static VitalsObserved Sample() => new()
    {
        Site = "site-a/icu-1",
        Bed = "ICU-02",
        PatientMrn = "MRN300184",
        PatientName = "Selin Tanaka",
        MonitorId = "BSP-ICU-02",
        OccurredAt = new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero),
        Vitals =
        [
            new("HeartRate", 112, "/min", "147842"),
            new("SpO2", 91, "%", "150456"),
            new("NibpSystolic", 96, "mm[Hg]", "150021"),
            new("NibpDiastolic", 54, "mm[Hg]", "150022"),
            new("NibpMean", 68, "mm[Hg]", "150023"),
        ],
        News2 = 7,
        News2Risk = "High",
    };

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Seen { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return respond(request);
        }
    }

    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
    }

    private static FhirExporter Exporter(Stub stub, int attempts = 3) => new(
        new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance), new Factory(stub),
        Options.Create(new FhirExportOptions { BaseUrl = "https://fhir.example.test/r4/", BearerToken = "t0k", MaxAttempts = attempts }),
        NullLogger<FhirExporter>.Instance);

    [Fact]
    public void Transaction_bundle_is_idempotent_and_uses_vital_signs_profiles()
    {
        var b = JsonDocument.Parse(JsonSerializer.Serialize(FhirExporter.BuildTransaction(Sample()), EventTypes.Json)).RootElement;
        Assert.Equal("transaction", b.GetProperty("type").GetString());
        var entries = b.GetProperty("entry").EnumerateArray().ToList();

        // Patient: conditional update on the MRN, so the EHR's existing record is matched, not duplicated
        var patient = entries[0];
        Assert.Equal("PUT", patient.GetProperty("request").GetProperty("method").GetString());
        Assert.Equal("Patient?identifier=urn:openbedside:mrn|MRN300184", patient.GetProperty("request").GetProperty("url").GetString());
        Assert.Equal("Tanaka", patient.GetProperty("resource").GetProperty("name")[0].GetProperty("family").GetString());
        string patientRef = patient.GetProperty("fullUrl").GetString()!;

        var obs = entries.Skip(1).ToList();
        Assert.All(obs, o =>
        {
            Assert.Equal("POST", o.GetProperty("request").GetProperty("method").GetString());
            Assert.StartsWith("identifier=urn:openbedside:observation|", o.GetProperty("request").GetProperty("ifNoneExist").GetString());
            Assert.Equal(patientRef, o.GetProperty("resource").GetProperty("subject").GetProperty("reference").GetString());
        });
        string Code(JsonElement o) => o.GetProperty("resource").GetProperty("code").GetProperty("coding")[0].GetProperty("code").GetString()!;
        var codes = obs.Select(Code).ToList();
        Assert.Equal(["8867-4", "59408-5", "8478-0", "85354-9", "NEWS2"], codes);

        var bp = obs.Single(o => Code(o) == "85354-9").GetProperty("resource");
        Assert.Equal("http://hl7.org/fhir/StructureDefinition/bp", bp.GetProperty("meta").GetProperty("profile")[0].GetString());
        Assert.Equal(96, bp.GetProperty("component")[0].GetProperty("valueQuantity").GetProperty("value").GetDouble());
        var hr = obs.First().GetProperty("resource");
        Assert.Equal("147842", hr.GetProperty("code").GetProperty("coding")[1].GetProperty("code").GetString()); // MDC kept alongside LOINC
        Assert.Equal("/min", hr.GetProperty("valueQuantity").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Posts_to_the_server_with_auth_and_fhir_media_type()
    {
        var stub = new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"resourceType\":\"Bundle\",\"type\":\"transaction-response\"}") });
        await Exporter(stub).ExportAsync(Sample(), default);

        var (req, body) = Assert.Single(stub.Seen);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://fhir.example.test/r4", req.RequestUri!.ToString());
        Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
        Assert.Equal("application/fhir+json", req.Content!.Headers.ContentType!.MediaType);
        Assert.Contains("\"resourceType\":\"Bundle\"", body);
    }

    [Fact]
    public async Task Retries_transient_failures_but_not_validation_errors()
    {
        int calls = 0;
        var flaky = new Stub(_ => ++calls < 3 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : new HttpResponseMessage(HttpStatusCode.OK));
        await Exporter(flaky).ExportAsync(Sample(), default);
        Assert.Equal(3, calls);

        var invalid = new Stub(_ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("{\"resourceType\":\"OperationOutcome\"}") });
        var ex = await Assert.ThrowsAsync<FhirExportException>(() => Exporter(invalid).ExportAsync(Sample(), default));
        Assert.Contains("422", ex.Message);
        Assert.Single(invalid.Seen); // a 422 will not get better by asking again
    }
}
