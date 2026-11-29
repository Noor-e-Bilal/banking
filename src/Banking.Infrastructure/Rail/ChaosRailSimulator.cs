using System.Collections.Concurrent;
using Banking.Application.Feature2_ExternalTransfers;
using Banking.Domain.Feature2_ExternalTransfers;

namespace Banking.Infrastructure.Rail;

public sealed class ChaosConfiguration
{
    public double TimeoutProbability { get; set; } = 0.20;
    public double RejectProbability { get; set; } = 0.10;
    public double DuplicateWebhookProbability { get; set; } = 0.25;
    public double OutOfOrderSettlementProbability { get; set; } = 0.30;
    public int MinJitterMs { get; set; } = 50;
    public int MaxJitterMs { get; set; } = 400;

    public double TimeoutRate { get => TimeoutProbability; set => TimeoutProbability = value; }
    public double DuplicateWebhookRate { get => DuplicateWebhookProbability; set => DuplicateWebhookProbability = value; }
    public double OutOfOrderSettlementRate { get => OutOfOrderSettlementProbability; set => OutOfOrderSettlementProbability = value; }
}

/// <summary>
/// In-process Chaos Payment Rail Simulator.
/// Implements IRailGatewayClient and keeps deterministic in-memory state for tests/workers.
/// </summary>
public sealed class ChaosRailSimulator(ChaosConfiguration config) : IRailGatewayClient
{
    private readonly ConcurrentDictionary<string, SimulatedRailRecord> _railLedger = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<RailWebhookPayload> _webhookQueue = new();
    private readonly Random _rng = new();

    public IReadOnlyCollection<RailWebhookPayload> PendingWebhooks => _webhookQueue.ToArray();

    public Task<RailSubmissionResult> SubmitTransferAsync(ExternalTransfer transfer, CancellationToken ct = default)
    {
        if (_railLedger.TryGetValue(transfer.EndToEndId, out var existing))
            return Task.FromResult(new RailSubmissionResult(existing.RailReference, existing.Status != "REJECTED", existing.RejectionReason));

        if (_rng.NextDouble() < config.RejectProbability)
        {
            var rejected = new SimulatedRailRecord(
                transfer.EndToEndId,
                transfer.AmountMinorUnits,
                transfer.Currency,
                "REJECTED",
                $"RAIL-{Guid.NewGuid():N}",
                "AC04_CLOSED_ACCOUNT",
                DateOnly.FromDateTime(DateTime.UtcNow));
            _railLedger[transfer.EndToEndId] = rejected;
            EnqueueWebhook(transfer.RailName, transfer.EndToEndId, "REJECTED", rejected.RejectionReason);
            return Task.FromResult(new RailSubmissionResult(rejected.RailReference, false, rejected.RejectionReason));
        }

        var railReference = $"RAIL-{Guid.NewGuid():N}";
        var timedOut = _rng.NextDouble() < config.TimeoutProbability;
        var record = new SimulatedRailRecord(
            transfer.EndToEndId,
            transfer.AmountMinorUnits,
            transfer.Currency,
            "SETTLED",
            railReference,
            null,
            DateOnly.FromDateTime(DateTime.UtcNow));
        _railLedger[transfer.EndToEndId] = record;

        // Simulate async webhooks; workers/tests can drain PendingWebhooks.
        if (_rng.NextDouble() < config.OutOfOrderSettlementProbability)
            EnqueueWebhook(transfer.RailName, transfer.EndToEndId, "SETTLED", null);
        else
        {
            EnqueueWebhook(transfer.RailName, transfer.EndToEndId, "ACCEPTED", null);
            EnqueueWebhook(transfer.RailName, transfer.EndToEndId, "SETTLED", null);
        }

        if (_rng.NextDouble() < config.DuplicateWebhookProbability)
            EnqueueWebhook(transfer.RailName, transfer.EndToEndId, "SETTLED", null);

        if (timedOut)
            return Task.FromResult(new RailSubmissionResult(railReference, false, "TIMEOUT_UNKNOWN"));

        return Task.FromResult(new RailSubmissionResult(railReference, true, null));
    }

    public Task<RailStatusResult> QueryStatusAsync(ExternalTransfer transfer, CancellationToken ct = default)
    {
        if (_railLedger.TryGetValue(transfer.EndToEndId, out var rec))
            return Task.FromResult(new RailStatusResult(rec.EndToEndId, rec.Status, rec.RejectionReason));

        return Task.FromResult(new RailStatusResult(transfer.EndToEndId, "PENDING", null));
    }

    public Task<IReadOnlyList<RailSettlementLine>> GetSettlementReportAsync(DateOnly date, CancellationToken ct = default)
    {
        IReadOnlyList<RailSettlementLine> lines = _railLedger.Values
            .Where(r => r.SettlementDate == date && r.Status == "SETTLED")
            .Select(r => new RailSettlementLine(r.EndToEndId, r.AmountMinorUnits, r.Currency, r.SettlementDate))
            .ToList();
        return Task.FromResult(lines);
    }

    public bool TryDequeueWebhook(out RailWebhookPayload? payload) => _webhookQueue.TryDequeue(out payload);

    private void EnqueueWebhook(string railName, string endToEndId, string eventType, string? reason)
    {
        _webhookQueue.Enqueue(new RailWebhookPayload(
            railName,
            $"EVT-{Guid.NewGuid():N}",
            endToEndId,
            eventType,
            reason));
    }

    private sealed record SimulatedRailRecord(
        string EndToEndId,
        long AmountMinorUnits,
        string Currency,
        string Status,
        string RailReference,
        string? RejectionReason,
        DateOnly SettlementDate);
}
