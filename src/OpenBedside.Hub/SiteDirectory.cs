using System.Collections.Concurrent;
using OpenBedside.Contracts;

namespace OpenBedside.Hub;

public sealed class HubOptions
{
    public const string Section = "Hub";
    /// <summary>No heartbeat for this long → the site shows as unreachable (gateways beat every 5 s).</summary>
    public int StaleAfterSeconds { get; set; } = 20;
    /// <summary>Site id → API key for HTTPS ingestion from gateways that cannot reach the broker.</summary>
    public Dictionary<string, string> IngestApiKeys { get; set; } = [];
}

/// <summary>
/// The hub's read model: latest heartbeat per site plus a short alarm/ADT feed. Rebuilt from the event stream
/// (nothing to migrate, any replica can rebuild it), which is why the hub keeps no database.
/// </summary>
public sealed class SiteDirectory
{
    private readonly ConcurrentDictionary<string, SiteHeartbeat> _sites = new();
    private readonly ConcurrentDictionary<Guid, byte> _seen = new();
    private readonly LinkedList<FeedItem> _feed = new();
    private readonly Lock _gate = new();
    private const int FeedSize = 200;

    public sealed record FeedItem(DateTimeOffset At, string Site, string Kind, string? Bed, string Text, string? Priority);

    public void Apply(SiteHeartbeat hb) =>
        _sites.AddOrUpdate(hb.Site, hb, (_, old) => hb.OccurredAt >= old.OccurredAt ? hb : old); // out-of-order safe

    public void Apply(AlarmChanged a)
    {
        if (!FirstTime(a.Id) || a.Transition != "Raised") return;
        Add(new(a.OccurredAt, a.Site, "alarm", a.Bed, a.Text + (a.Value is null ? "" : $" {a.Value}"), a.Priority));
    }

    public void Apply(AdtOccurred e)
    {
        if (!FirstTime(e.Id)) return;
        string text = e.Trigger switch
        {
            "A01" => $"Admitted {e.PatientName ?? e.PatientMrn}",
            "A02" => $"Transferred {e.PatientName ?? e.PatientMrn}",
            "A03" => "Discharged",
            _ => $"ADT {e.Trigger}",
        };
        Add(new(e.OccurredAt, e.Site, "adt", e.Bed, text, null));
    }

    /// <summary>At-least-once delivery means duplicates: remember recent event ids (bounded).</summary>
    private bool FirstTime(Guid id)
    {
        if (!_seen.TryAdd(id, 0)) return false;
        if (_seen.Count > 20_000) foreach (var k in _seen.Keys.Take(10_000)) _seen.TryRemove(k, out _);
        return true;
    }

    private void Add(FeedItem item)
    {
        lock (_gate)
        {
            var node = _feed.First;
            while (node is not null && node.Value.At > item.At) node = node.Next;
            if (node is null) _feed.AddLast(item); else _feed.AddBefore(node, item);
            while (_feed.Count > FeedSize) _feed.RemoveLast();
        }
    }

    public IReadOnlyList<FeedItem> Feed(int max = 50)
    {
        lock (_gate) return [.. _feed.Take(max)];
    }

    public object Sites(DateTimeOffset now, TimeSpan staleAfter) => _sites.Values
        .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
        .Select(s =>
        {
            var occupied = s.Beds.Where(b => b.PatientMrn is not null).ToList();
            var age = now - s.OccurredAt;
            return new
            {
                site = s.Site,
                name = s.DisplayName,
                version = s.Version,
                lastSeenSeconds = Math.Max(0, Math.Round(age.TotalSeconds)),
                reachable = age <= staleAfter,
                beds = s.Beds.Count,
                occupied = occupied.Count,
                devicesOnline = s.DevicesOnline,
                outboundQueue = s.OutboundQueueDepth,
                hl7Delivered = s.Hl7Delivered,
                alarms = new
                {
                    high = s.Beds.Count(b => b.TopAlarmPriority == "High"),
                    medium = s.Beds.Count(b => b.TopAlarmPriority == "Medium"),
                    low = s.Beds.Count(b => b.TopAlarmPriority == "Low"),
                    total = s.Beds.Sum(b => b.ActiveAlarms),
                },
                risk = new
                {
                    high = occupied.Count(b => b.Risk == "High"),
                    medium = occupied.Count(b => b.Risk == "Medium"),
                    lowMedium = occupied.Count(b => b.Risk == "LowMedium"),
                    low = occupied.Count(b => b.Risk == "Low"),
                },
                maxNews2 = occupied.Max(b => b.News2),
                bedMap = s.Beds.Select(b => new { b.Bed, occupied = b.PatientMrn is not null, b.News2, b.Risk, b.TopAlarmPriority }),
            };
        });

    /// <summary>Every occupied bed across the enterprise, sickest first — the "who needs eyes now" list.</summary>
    public object AtRisk(DateTimeOffset now, TimeSpan staleAfter, int max = 25) => _sites.Values
        .Where(s => now - s.OccurredAt <= staleAfter)
        .SelectMany(s => s.Beds.Where(b => b.PatientMrn is not null).Select(b => (s, b)))
        .OrderByDescending(x => x.b.News2 ?? -1)
        .ThenByDescending(x => x.b.TopAlarmPriority switch { "High" => 3, "Medium" => 2, "Low" => 1, _ => 0 })
        .ThenBy(x => x.b.ForecastWarning is null)
        .Take(max)
        .Select(x => new
        {
            site = x.s.Site, siteName = x.s.DisplayName, x.b.Bed, patient = x.b.PatientName, mrn = x.b.PatientMrn,
            x.b.News2, x.b.Risk, hr = x.b.HeartRate, spo2 = x.b.SpO2, map = x.b.Map,
            alarm = x.b.TopAlarm, alarmPriority = x.b.TopAlarmPriority, forecast = x.b.ForecastWarning,
        });

    public int Count => _sites.Count;
}
