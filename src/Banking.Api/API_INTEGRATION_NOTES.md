# Banking.Api Integration & Dependency Notes

## Project References (Clean Dependency Graph)
- `Banking.Domain` -> No project references. Holds all entities, domain exceptions, and repository/UoW interfaces (`IUnitOfWork`, `IImmutableRepository<T>`, `IRepository<T>`).
- `Banking.Application` -> References `Banking.Domain` only. Holds business services (`InternalTransferService`, `ExternalTransferService`, `ReconciliationService`, `DeviceAuthService`).
- `Banking.Infrastructure` -> References `Banking.Domain` and `Banking.Application`. Holds `BankDbContext`, `UnitOfWork`, repositories, `ChaosRailSimulator`, and `EcdsaJwtCryptoVerifier`.
- `Banking.Api` -> References `Banking.Application` and `Banking.Infrastructure`.

## Running Locally
1. Start PostgreSQL with the immutability triggers preloaded:
   ```bash
   cd Banking.Api
   docker compose up -d
   ```
2. Build and run the API:
   ```bash
   dotnet run --project Banking.Api
   ```
3. Open Swagger UI at `http://localhost:5000/swagger` (or the HTTPS port shown in console).
