using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR;
using OpenBedside.Clinical;
using OpenBedside.Protocol;
using static OpenBedside.Gateway.Api.EndpointHelpers;

namespace OpenBedside.Gateway.Api;

/// <summary>Read-only FHIR R4 facade over the live ward (CapabilityStatement, Patient, Device, Observation).</summary>
public static class FhirEndpoints
{
    public static void MapFhirApi(this IEndpointRouteBuilder app)
    {
        var fhirJson = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        IResult FhirOk(object body) => Results.Json(body, fhirJson, "application/fhir+json");
        IResult FhirNotFound(string what) => Results.Json(new
        {
            resourceType = "OperationOutcome",
            issue = new[] { new { severity = "error", code = "not-found", diagnostics = what } },
        }, fhirJson, "application/fhir+json", StatusCodes.Status404NotFound);
        string BaseUrl(HttpRequest r) => $"{r.Scheme}://{r.Host}/fhir";
        TimeSpan Timeout(HttpContext h) => TimeSpan.FromSeconds(Opt(h.RequestServices).OfflineAfterSeconds);

        var fhir = app.MapGroup("/fhir");
        fhir.MapGet("/metadata", () => FhirOk(new
        {
            resourceType = "CapabilityStatement",
            status = "active",
            date = DateTimeOffset.UtcNow,
            kind = "instance",
            fhirVersion = "4.0.1",
            format = new[] { "json" },
            software = new { name = "OpenBedside Gateway" },
            rest = new[]
            {
                new
                {
                    mode = "server",
                    resource = new object[]
                    {
                        new { type = "Patient", interaction = new[] { new { code = "read" }, new { code = "search-type" } } },
                        new { type = "Device", interaction = new[] { new { code = "read" }, new { code = "search-type" } } },
                        new
                        {
                            type = "Observation",
                            interaction = new[] { new { code = "search-type" } },
                            searchParam = new[] { new { name = "patient", type = "reference" }, new { name = "code", type = "token" } },
                        },
                    },
                },
            },
        }));
        fhir.MapGet("/Patient", (HttpRequest r, WardState w) => FhirOk(Fhir.Bundle("searchset", w.All.Select(Fhir.Patient).OfType<FhirResource>(), BaseUrl(r))));
        fhir.MapGet("/Patient/{id}", (string id, WardState w) => w.FindByPatient(id) is { } b && Fhir.Patient(b) is { } p ? FhirOk(p.Body) : FhirNotFound($"Patient/{id}"));
        fhir.MapGet("/Device", (HttpContext h, WardState w) => FhirOk(Fhir.Bundle("searchset", w.All.SelectMany(b => Fhir.Devices(b, Timeout(h))), BaseUrl(h.Request))));
        fhir.MapGet("/Device/{id}", (string id, HttpContext h, WardState w) =>
            w.FindByDevice(id) is { } b && Fhir.Devices(b, Timeout(h)).FirstOrDefault(d => d.Id == id) is { } d ? FhirOk(d.Body) : FhirNotFound($"Device/{id}"));
        fhir.MapGet("/Observation", (HttpRequest r, WardState w, string? patient, string? code) =>
        {
            var id = patient?.Replace("Patient/", "");
            var beds = id is null ? w.All : w.FindByPatient(id) is { } one ? [one] : [];
            var loinc = code?.Split('|').Last();
            var resources = loinc is null ? beds.SelectMany(Fhir.Observations) : beds.SelectMany(b => Fhir.History(b, loinc));
            return FhirOk(Fhir.Bundle("searchset", resources, BaseUrl(r)));
        });
    }
}
