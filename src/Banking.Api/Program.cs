using System.Text;
using Banking.Api.Middleware;
using Banking.Api.Workers;
using Banking.Application.Feature1_Ledger;
using Banking.Application.Feature2_ExternalTransfers;
using Banking.Application.Feature3_DeviceAuth;
using Banking.Domain.Common;
using Banking.Infrastructure.Persistence;
using Banking.Infrastructure.Rail;
using Banking.Infrastructure.Repositories;
using Banking.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

// 1. PostgreSQL + EF Core DbContext (with runtime immutability guards)
var connectionString = builder.Configuration.GetConnectionString("BankingDb")!;
builder.Services.AddDbContext<BankDbContext>(options => options.UseNpgsql(connectionString));

// 2. Unit of Work & Split Repositories
builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();

// 3. Domain & Application Services
builder.Services.AddScoped<InternalTransferService>();
builder.Services.AddScoped<LedgerQueryService>();
builder.Services.AddScoped<ReconciliationService>();
builder.Services.AddScoped<DeviceAuthService>();

// 4. Chaos Rail Simulator & Crypto Verifier
builder.Services.AddSingleton(new ChaosConfiguration());
builder.Services.AddSingleton<ChaosRailSimulator>();
builder.Services.AddSingleton<IRailGatewayClient>(sp => sp.GetRequiredService<ChaosRailSimulator>());

builder.Services.AddScoped<ExternalTransferService>(sp =>
    new ExternalTransferService(
        sp.GetRequiredService<IUnitOfWork>(),
        sp.GetRequiredService<ICryptoVerifier>(),
        sp.GetRequiredService<IRailGatewayClient>(),
        Guid.Parse("44444444-4444-4444-4444-444444444444")));

var jwtIssuer = builder.Configuration["Jwt:Issuer"]!;
var jwtAudience = builder.Configuration["Jwt:Audience"]!;
var jwtSigningKey = builder.Configuration["Jwt:SigningKey"]!;
builder.Services.AddSingleton<ICryptoVerifier>(new EcdsaJwtCryptoVerifier(jwtSigningKey, jwtIssuer, jwtAudience));

// 5. Stateless 5-Minute JWT Authentication (Zero Redis session lookup)
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,
            ValidateAudience = true,
            ValidAudience = jwtAudience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSigningKey)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(5)
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddControllers();
builder.Services.AddCors(options =>
{
    options.AddPolicy("ClientWebPolicy", policy =>
        policy.WithOrigins(
                "http://localhost:8081",
                "http://localhost:19006",
                "http://localhost:3000")
            .AllowAnyHeader()
            .AllowAnyMethod());
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// 6. Background Outbox Relay & Status Inquiry Workers
builder.Services.AddHostedService<OutboxRelayHostedService>();
builder.Services.AddHostedService<StatusInquiryHostedService>();

var app = builder.Build();

using (var startupScope = app.Services.CreateScope())
{
    var db = startupScope.ServiceProvider.GetRequiredService<BankDbContext>();
    await DatabaseSeeder.InitializeAndSeedAsync(db);
}

app.UseMiddleware<DomainExceptionMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors("ClientWebPolicy");

app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

app.Run();
