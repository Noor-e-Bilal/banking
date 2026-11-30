using Banking.Application.Feature2_ExternalTransfers;
using Banking.Application.Feature3_DeviceAuth;
using Banking.Domain.Common;
using Banking.Domain.Feature1_Ledger;
using Banking.Domain.Feature2_ExternalTransfers;
using Banking.Domain.Feature3_DeviceAuth;
using Banking.Infrastructure.Security;
using Xunit;

namespace Banking.Tests;

public class ExternalTransferChaosTests
{
    [Fact]
    public async Task Timeout_TransitionsToUnknown_WithoutAutoReversal()
    {
        var uow = new FakeUow();
        var sender = SeedAccount(uow, 10_000);
        var transit = SeedTransit(uow);
        var settlement = SeedSettlement(uow);
        var fee = SeedFee(uow);
        var rail = new FakeRailClient { SubmitResult = new RailSubmissionResult("RAIL-1", false, "TIMEOUT_UNKNOWN") };
        var svc = new ExternalTransferService(uow, new NoopCrypto(), rail, settlement.AccountId);

        var req = new ExternalTransferRequest("idem-timeout", sender.AccountId, transit.AccountId, settlement.AccountId, fee.AccountId,
            "GB33BUKB20201555555555", "FAST", 2_000, 0, "PKR");

        await svc.InitiateAsync(req);
        var transfer = uow.ExternalTransfersStore.Single();

        await svc.ProcessOutboxBatchAsync(10);

        Assert.Equal(ExternalTransferState.UNKNOWN, transfer.State);
        Assert.DoesNotContain(uow.JournalsStore, j => j.ReferenceType == "EXTERNAL_TRANSFER_REVERSAL");
        Assert.Equal(8_000, sender.LedgerBalance);
        Assert.Equal(2_000, transit.LedgerBalance);
    }

    [Fact]
    public async Task OutOfOrderSettledWebhook_BeforeAccepted_CompletesTransfer()
    {
        var uow = new FakeUow();
        var sender = SeedAccount(uow, 10_000);
        var transit = SeedTransit(uow);
        var settlement = SeedSettlement(uow);
        SeedExternalTransfer(uow, transit.AccountId, settlement.AccountId, sender.AccountId, out var transfer);

        var svc = new ExternalTransferService(uow, new NoopCrypto(), new FakeRailClient(), settlement.AccountId);

        await svc.HandleRailWebhookAsync(SignWebhook(new RailWebhookPayload("RAIL", "evt-settled", transfer.EndToEndId, "SETTLED", null)), transit.AccountId);
        Assert.Equal(ExternalTransferState.COMPLETED, transfer.State);

        await svc.HandleRailWebhookAsync(SignWebhook(new RailWebhookPayload("RAIL", "evt-accepted", transfer.EndToEndId, "ACCEPTED", null)), transit.AccountId);
        Assert.Equal(ExternalTransferState.COMPLETED, transfer.State);
    }

    [Fact]
    public async Task DuplicateWebhook_IsDeduplicated()
    {
        var uow = new FakeUow();
        var sender = SeedAccount(uow, 10_000);
        var transit = SeedTransit(uow);
        var settlement = SeedSettlement(uow);
        SeedExternalTransfer(uow, transit.AccountId, settlement.AccountId, sender.AccountId, out var transfer);

        var svc = new ExternalTransferService(uow, new NoopCrypto(), new FakeRailClient(), settlement.AccountId);
        var payload = SignWebhook(new RailWebhookPayload("RAIL", "evt-dup", transfer.EndToEndId, "SETTLED", null));

        await svc.HandleRailWebhookAsync(payload, transit.AccountId);
        await svc.HandleRailWebhookAsync(payload, transit.AccountId);

        Assert.Equal(ExternalTransferState.COMPLETED, transfer.State);
        Assert.Single(uow.JournalsStore, j => j.ReferenceType == "EXTERNAL_TRANSFER_SETTLE");
    }

    [Fact]
    public void WebhookSignature_ValidatesHmacSha256()
    {
        const string secret = "test-rail-webhook-secret";
        const string body = """{"railName":"RAIL","externalEventId":"evt-1","endToEndId":"E2E-1","eventType":"SETTLED","reasonCode":null}""";

        var signature = RailWebhookSignature.Compute(body, secret);

        Assert.True(RailWebhookSignature.Verify(body, signature, secret));
        Assert.True(RailWebhookSignature.Verify(body, "sha256=" + signature, secret));
        Assert.False(RailWebhookSignature.Verify(body.Replace("SETTLED", "REJECTED"), signature, secret));
        Assert.False(RailWebhookSignature.Verify(body, null, secret));
        Assert.False(RailWebhookSignature.Verify(body, signature, "wrong-secret"));
    }

    [Fact]
    public async Task Reconciliation_DetectsBreaks()
    {
        var uow = new FakeUow();
        var transfer = new ExternalTransfer(Guid.NewGuid(), "E2E-1", "idem", Guid.NewGuid(),
            "IBAN1", "RAIL", 1000, 0, "PKR")
        {
            TransitAccountId = Guid.NewGuid(),
            SettlementAccountId = Guid.NewGuid(),
            State = ExternalTransferState.COMPLETED
        };
        uow.ExternalTransfersStore.Add(transfer);

        var rail = new FakeRailClient
        {
            SettlementReport = new List<RailSettlementLine>
            {
                new("E2E-1", 900, "PKR", DateOnly.FromDateTime(DateTime.UtcNow)),
                new("E2E-MISSING", 500, "PKR", DateOnly.FromDateTime(DateTime.UtcNow))
            }
        };

        var recon = new ReconciliationService(uow, rail);
        var breaks = await recon.ReconcileDailyFileAsync("RAIL", DateOnly.FromDateTime(DateTime.UtcNow), rail.SettlementReport);

        Assert.Contains(breaks, b => b.BreakType == BreakType.AMOUNT_MISMATCH && b.EndToEndId == "E2E-1");
        Assert.Contains(breaks, b => b.BreakType == BreakType.MISSING_IN_LEDGER && b.EndToEndId == "E2E-MISSING");
    }

    private const string WebhookSecret = "test-rail-webhook-secret";

    private static RailWebhookPayload SignWebhook(RailWebhookPayload payload)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(payload, System.Text.Json.JsonSerializerOptions.Web);
        var signature = RailWebhookSignature.Compute(json, WebhookSecret);
        Assert.True(RailWebhookSignature.Verify(json, signature, WebhookSecret));
        return payload;
    }

    private static Account SeedAccount(FakeUow uow, long balance)
    {
        var a = new Account(Guid.NewGuid(), Guid.NewGuid(), AccountType.CUSTOMER_DEPOSIT, "PKR", balance, 0);
        uow.AccountsStore.Add(a);
        return a;
    }
    private static Account SeedTransit(FakeUow uow) { var a = new Account(Guid.NewGuid(), Guid.NewGuid(), AccountType.TRANSIT, "PKR", 0, 0); uow.AccountsStore.Add(a); return a; }
    private static Account SeedSettlement(FakeUow uow) { var a = new Account(Guid.NewGuid(), Guid.NewGuid(), AccountType.SETTLEMENT, "PKR", 0, 0); uow.AccountsStore.Add(a); return a; }
    private static Account SeedFee(FakeUow uow) { var a = new Account(Guid.NewGuid(), Guid.NewGuid(), AccountType.FEE_INCOME, "PKR", 0, 0); uow.AccountsStore.Add(a); return a; }

    private static void SeedExternalTransfer(FakeUow uow, Guid transitId, Guid settlementId, Guid senderId, out ExternalTransfer transfer)
    {
        var sender = uow.AccountsStore.First(a => a.AccountId == senderId);
        var transit = uow.AccountsStore.First(a => a.AccountId == transitId);
        sender.ApplyBalanceDelta(-1000);
        transit.ApplyBalanceDelta(1000);
        transfer = new ExternalTransfer(Guid.NewGuid(), $"E2E-{Guid.NewGuid():N}"[..16], "idem-x", senderId, "IBAN", "RAIL", 1000, 0, "PKR")
        {
            TransitAccountId = transitId,
            SettlementAccountId = settlementId,
            State = ExternalTransferState.SUBMITTED
        };
        uow.ExternalTransfersStore.Add(transfer);
    }

    private sealed class NoopCrypto : ICryptoVerifier
    {
        public bool VerifyEcdsaP256Signature(string publicKeyPem, string message, string signatureBase64) => true;
        public string MintAccessToken(Guid userId, string deviceId, Guid familyId, int keyVersion, TimeSpan ttl) => "jwt";
    }

    private sealed class FakeRailClient : IRailGatewayClient
    {
        public RailSubmissionResult SubmitResult { get; set; } = new("RAIL-OK", true);
        public RailStatusResult StatusResult { get; set; } = new("E2E", "PENDING");
        public IReadOnlyList<RailSettlementLine> SettlementReport { get; set; } = Array.Empty<RailSettlementLine>();

        public Task<RailSubmissionResult> SubmitTransferAsync(ExternalTransfer transfer, CancellationToken ct = default) => Task.FromResult(SubmitResult);
        public Task<RailStatusResult> QueryStatusAsync(ExternalTransfer transfer, CancellationToken ct = default) => Task.FromResult(StatusResult with { EndToEndId = transfer.EndToEndId });
        public Task<IReadOnlyList<RailSettlementLine>> GetSettlementReportAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(SettlementReport);
    }
}
