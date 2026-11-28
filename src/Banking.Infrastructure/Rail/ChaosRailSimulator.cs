using System.Collections.Concurrent;
using System.Net.Http.Json;
using Banking.Application.Feature2_ExternalTransfers;

namespace Banking.Infrastructure.Rail;

public sealed class ChaosConfiguration
{
    public double TimeoutProbability { get; set; } = 0.20;
    public double RejectProbability { get; set; } = 0.10;
    public double DuplicateWebhookProbability { get; set; } = 0.25;
    public double OutOfOrderSettlementProbability { get; set; } = 0.30;
    public int MinJitterMs { get; set; } = 50;
    public int MaxJitterMs { get; set; } = 400;
}

/// <summary>
/// In-process Chaos Payment Rail Simulator (simulates Raast / Instant Rail).
/// Injects socket timeouts, duplicate webhooks, and out-of-order SETTLED callbacks
/// before synchronous ACCEPTED returns so recovery flows can be tested deterministically.
/// </summary>
public sealed class ChaosRailSimulator(ChaosConfiguration config, IHttpClientFactory? httpClientFactory = null) : IRailGatewayClient
{
    private readonly ConcurrentDictionary<string, RailTransferRecord> _railLedger = new();
    private readonly Random _rng = new();
    public string CallbackBaseUrl { get; set; } = "http://localhost:5000";

    public async Task<RailSubmissionResult> SubmitPaymentAsync(
        string endToEndId, string beneficiaryIban, string bic, long amountMinorUnits, string currency, CancellationToken ct)
    {
        await Task.Delay(_rng.Next(config.MinJitterMs, config.MaxJitterMs), ct);

        // Idempotent deduplication on EndToEndId at the rail boundary
        if (_railLedger.TryGetValue(endToEndId, out var existing))
        {
            return new RailSubmissionResult(existing.Accepted, false, existing.RailRef, existing.Status, existing.Reason);
        }

        // Simulate receiving bank rejection
        if (_rng.NextDouble() < config.RejectProbability)
        {
            var rej = new RailTransferRecord(false, $"RAIL-{Guid.NewGuid():N}", "REJECTED", "AC04_CLOSED_ACCOUNT", amountMinorUnits, currency);
            _railLedger[endToEndId] = rej;
            return new RailSubmissionResult(false, false, rej.RailRef, "REJECTED", rej.Reason);
        }

        var railRef = $"RAIL-{Guid.NewGuid():N}";
        var record = new RailTransferRecord(true, railRef, "SETTLED", null, amountMinorUnits, currency);
        _railLedger[endToEndId] = record;

        // Bug 1 reproduction: Fire async SETTLED webhook BEFORE returning synchronous ACCEPTED
        if (_rng.NextDouble() < config.OutOfOrderSettlementProbability && httpClientFactory is not null)
        {
            _ = FireWebhookAsync(endToEndId, railRef, "SETTLED", amountMinorUnits, currency);
            await Task.Delay(120, ct); // Hold synchronous reply briefly so webhook wins the race
        }

        // Bug 2 reproduction: Simulate socket timeout even though the rail actually accepted & settled it!
        if (_rng.NextDouble() < config.TimeoutProbability)
        {
            return new RailSubmissionResult(false, TimedOut: true, null, "TIMEOUT", "Simulated socket timeout after rail commit");
        }

        if (httpClientFactory is not null)
        {
            _ = FireWebhookAsync(endToEndId, railRef, "SETTLED", amountMinorUnits, currency);
        }

        return new RailSubmissionResult(true, false, railRef, "ACCEPTED", null);
    }

    public Task<RailStatusResult> InquireStatusAsync(string endToEndId, CancellationToken ct)
    {
        if (_railLedger.TryGetValue(endToEndId, out var rec))
            return Task.FromResult(new RailStatusResult(rec.Status, rec.RailRef, rec.Reason));

        return Task.FromResult(new RailStatusResult("NOT_FOUND", null, "Never reached rail"));
    }

    public IReadOnlyList<RailSettlementLine> ExportEndOfDaySettlementFile() =>
        _railLedger
            .Where(kv => kv.Value.Status == "SETTLED")
            .Select(kv => new RailSettlementLine(kv.Key, kv.Value.RailRef, kv.Value.Amount, kv.Value.Currency))
            .ToList();

    private async Task FireWebhookAsync(string endToEndId, string railRef, string eventType, long amount, string currency)
    {
        try
        {
            var client = httpClientFactory!.CreateClient();
            var eventId = $"EVT-{Guid.NewGuid():N}";
            var payload = new { RailId = "RAAST_SIM", ExternalEventId = eventId, EndToEndId = endToEndId, EventType = eventType, RailReference = railRef, Amount = amount, Currency = currency };

            await client.PostAsJsonAsync($"{CallbackBaseUrl}/api/v1/webhooks/rail", payload);

            // Inject duplicate webhook delivery
            if (_rng.NextDouble() < config.DuplicateWebhookProbability)
            {
                await Task.Delay(50);
                await client.PostAsJsonAsync($"{CallbackBaseUrl}/api/v1/webhooks/rail", payload);
            }
        }
        catch { /* Best-effort background callback in simulator */ }
    }

    private sealed record RailTransferRecord(bool Accepted, string RailRef, string Status, string? Reason, long Amount, string Currency);
}
