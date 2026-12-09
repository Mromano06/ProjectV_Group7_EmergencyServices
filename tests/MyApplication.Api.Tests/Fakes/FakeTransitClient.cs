using System.Collections.Concurrent;
using MyApplication.Api.Clients;
using MyApplication.Api.Models;
using MyApplication.Api.Dtos;

namespace MyApplication.Api.Tests;

/// <summary>
/// A pretend Public Transport service. Records what we sent and
/// can be told to "fail" so we can test what happens when Transit is down.
/// Used by both the unit tests and the API (integration) tests.
/// </summary>
public class FakeTransitClient : ITransitWarningClient
{
    public bool ShouldSucceed { get; set; } = true;

    private readonly ConcurrentQueue<TransitWarningNotice> _sent = new();
    public IReadOnlyCollection<TransitWarningNotice> Sent => _sent.ToArray();

    public Task<bool> SendWarningNoticeAsync(TransitWarningNotice notice)
    {
        _sent.Enqueue(notice);
        return Task.FromResult(ShouldSucceed);
    }

    // A tiny stand-in for Transit's road-closures store (Dec 2 API): POST creates and returns an id,
    // PATCH changes a closure by id, and the lookup finds our active ones by incident ID.
    private readonly ConcurrentQueue<TransitRoadClosure> _closures = new();
    private readonly ConcurrentQueue<SentUpdate> _updates = new();
    private readonly ConcurrentDictionary<long, StoredClosure> _store = new();
    private long _nextId = 100;

    /// <summary>A PATCH we sent: Transit's closure id, the incident it belongs to, and what we changed.</summary>
    public sealed record SentUpdate(long ClosureId, string IncidentId, TransitRoadClosureUpdate Update);

    private sealed record StoredClosure(string IncidentId, string Status);

    /// <summary>Road closures we created (POST) for our incidents (ES-FR-015, PT-FR-019), oldest first.</summary>
    public IReadOnlyCollection<TransitRoadClosure> SentClosures => _closures.ToArray();

    /// <summary>Updates and resolves we sent (PATCH /road-closures/{id}), oldest first.</summary>
    public IReadOnlyCollection<SentUpdate> SentUpdates => _updates.ToArray();

    /// <summary>Transit's current status for a closure we created ("active" / "resolved").</summary>
    public string? StatusOf(long closureId) => _store.TryGetValue(closureId, out var c) ? c.Status : null;

    public Task<long?> CreateRoadClosureAsync(TransitRoadClosure closure)
    {
        _closures.Enqueue(closure);
        if (!ShouldSucceed) return Task.FromResult<long?>(null);
        var id = Interlocked.Increment(ref _nextId);
        _store[id] = new StoredClosure(closure.ExternalId, closure.Status);
        return Task.FromResult<long?>(id);
    }

    public Task<bool> UpdateRoadClosureAsync(long closureId, TransitRoadClosureUpdate update)
    {
        var incidentId = _store.TryGetValue(closureId, out var stored) ? stored.IncidentId : "";
        _updates.Enqueue(new SentUpdate(closureId, incidentId, update));
        if (!ShouldSucceed || stored is null) return Task.FromResult(false);
        if (update.Status is not null) _store[closureId] = stored with { Status = update.Status };
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<long>?> FindActiveRoadClosuresAsync(string incidentId)
    {
        if (!ShouldSucceed) return Task.FromResult<IReadOnlyList<long>?>(null);
        IReadOnlyList<long> ids = _store
            .Where(c => c.Value.IncidentId == incidentId && c.Value.Status == "active")
            .Select(c => c.Key).OrderBy(id => id).ToList();
        return Task.FromResult<IReadOnlyList<long>?>(ids);
    }
}