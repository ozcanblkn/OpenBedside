using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenBedside.Contracts;
using OpenBedside.Hub;

namespace OpenBedside.Hub.Tests;

public class HubTests
{
    private static SiteHeartbeat Beat(string site, string name, DateTimeOffset at, params BedSummary[] beds) => new()
    {
        Site = site, DisplayName = name, OccurredAt = at, Beds = beds, DevicesOnline = beds.Length * 2,
    };

    private static BedSummary Bed(string bed, int? news2, string? risk, string? alarm = null, string? prio = null, string? forecast = null) =>
        new(bed, news2 is null ? null : $"MRN-{bed}", news2 is null ? null : $"Patient {bed}", news2, risk, alarm is null ? 0 : 1, alarm, prio, 90, 95, 75, forecast);

    [Fact]
    public void Ranks_patients_across_sites_sickest_first_and_skips_stale_sites()
    {
        var d = new SiteDirectory();
        var now = DateTimeOffset.UtcNow;
        d.Apply(Beat("a", "Site A", now, Bed("A-1", 2, "Low"), Bed("A-2", 8, "High", "SpO2 low", "High"), Bed("A-3", null, null)));
        d.Apply(Beat("b", "Site B", now, Bed("B-1", 5, "Medium", forecast: "MAP below 65 in ~9 min at the current rate")));
        d.Apply(Beat("c", "Site C (offline)", now.AddMinutes(-5), Bed("C-1", 12, "High")));

        var list = JsonSerializer.SerializeToElement(d.AtRisk(now, TimeSpan.FromSeconds(20))).EnumerateArray().ToList();
        Assert.Equal(["A-2", "B-1", "A-1"], list.Select(x => x.GetProperty("Bed").GetString()));

        var sites = JsonSerializer.SerializeToElement(d.Sites(now, TimeSpan.FromSeconds(20))).EnumerateArray().ToList();
        Assert.False(sites.Single(s => s.GetProperty("site").GetString() == "c").GetProperty("reachable").GetBoolean());
        var a = sites.Single(s => s.GetProperty("site").GetString() == "a");
        Assert.Equal(2, a.GetProperty("occupied").GetInt32());
        Assert.Equal(1, a.GetProperty("alarms").GetProperty("high").GetInt32());
    }

    [Fact]
    public void Late_heartbeats_never_overwrite_newer_ones_and_duplicates_are_ignored()
    {
        var d = new SiteDirectory();
        var now = DateTimeOffset.UtcNow;
        d.Apply(Beat("a", "Site A", now, Bed("A-1", 9, "High")));
        d.Apply(Beat("a", "Site A", now.AddSeconds(-10), Bed("A-1", 1, "Low"))); // arrived late
        var top = JsonSerializer.SerializeToElement(d.AtRisk(now, TimeSpan.FromSeconds(20))).EnumerateArray().First();
        Assert.Equal(9, top.GetProperty("News2").GetInt32());

        var alarm = new AlarmChanged { Site = "a", Bed = "A-1", AlarmId = "x", Transition = "Raised", Priority = "High", Code = "HR_HIGH", Text = "HR high", Value = "152" };
        d.Apply(alarm);
        d.Apply(alarm); // redelivered
        Assert.Single(d.Feed());
        Assert.Equal("HR high 152", d.Feed()[0].Text);
    }

    [Fact]
    public async Task Https_ingest_requires_the_sites_own_key_and_feeds_the_read_model()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Hub:IngestApiKeys:site-x", "secret-x")
            .UseSetting("Hub:IngestApiKeys:site-y", "secret-y"));
        var http = factory.CreateClient();
        var beat = Beat("site-x", "Site X", DateTimeOffset.UtcNow, Bed("X-1", 7, "High", "Apnoea", "High"));

        async Task<HttpStatusCode> Post(object e, string type, string? key)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/ingest/{type}") { Content = JsonContent.Create(e, options: EventTypes.Json) };
            if (key is not null) req.Headers.Add("X-Api-Key", key);
            return (await http.SendAsync(req)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await Post(beat, "site.heartbeat", null));
        Assert.Equal(HttpStatusCode.Unauthorized, await Post(beat, "site.heartbeat", "secret-y")); // valid key, wrong site
        Assert.Equal(HttpStatusCode.NotFound, await Post(beat, "no.such.type", "secret-x"));
        Assert.Equal(HttpStatusCode.Accepted, await Post(beat, "site.heartbeat", "secret-x"));

        JsonElement sites = default;
        for (int i = 0; i < 50; i++)
        {
            sites = JsonDocument.Parse(await http.GetStringAsync("/api/sites")).RootElement;
            if (sites.GetArrayLength() == 1) break;
            await Task.Delay(50);
        }
        Assert.Equal("Site X", sites[0].GetProperty("name").GetString());
        var risk = JsonDocument.Parse(await http.GetStringAsync("/api/at-risk")).RootElement;
        Assert.Equal("Apnoea", risk[0].GetProperty("alarm").GetString());
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/ready")).StatusCode);
    }
}
