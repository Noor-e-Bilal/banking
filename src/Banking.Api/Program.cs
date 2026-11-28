using Banking.Application.Abstractions;
using Banking.Application.Services;
using Banking.Infrastructure.Persistence;
using Banking.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var connStr = builder.Configuration.GetConnectionString("Postgres")
    ?? "Host=localhost;Port=5432;Database=banking_db;Username=postgres;Password=postgrespassword";

builder.Services.AddDbContext<BankDbContext>(opts => opts.UseNpgsql(connStr));
builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();
builder.Services.AddScoped<InternalTransferService>();

var app = builder.Build();

app.MapPost("/api/v1/transfers/internal", async (
    HttpRequest httpReq,
    InternalTransferRequestDto dto,
    InternalTransferService service,
    CancellationToken ct) =>
{
    if (!httpReq.Headers.TryGetValue("Idempotency-Key", out var idemKey) || string.IsNullOrWhiteSpace(idemKey))
        return Results.BadRequest(new { error = "Idempotency-Key header is required." });

    var result = await service.ExecuteAsync(new InternalTransferCommand(
        idemKey!,
        dto.SenderAccountId,
        dto.ReceiverAccountId,
        dto.FeeAccountId,
        dto.AmountMinorUnits,
        dto.FeeMinorUnits,
        dto.Currency,
        dto.Narrative), ct);

    return Results.Ok(result);
});

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));

app.Run();

public sealed record InternalTransferRequestDto(
    Guid SenderAccountId,
    Guid ReceiverAccountId,
    Guid FeeAccountId,
    long AmountMinorUnits,
    long FeeMinorUnits,
    string Currency,
    string Narrative);
