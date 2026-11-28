using FuelTrack.Application.DTOs.OilTransactions;
using FuelTrack.Application.Interfaces;
using FuelTrack.Domain.Models;
using FuelTrack.Infrastructure;
using FuelTrack.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace FuelTrack.Tests.Services;

public sealed class OilTransactionServiceCommercialTests : IDisposable
{
    private readonly FuelTrackDbContext _db;

    public OilTransactionServiceCommercialTests()
    {
        _db = new FuelTrackDbContext(new DbContextOptionsBuilder<FuelTrackDbContext>()
            .UseInMemoryDatabase($"OilTransactionCommercial_{Guid.NewGuid()}").Options);

        var txTypeCat = new LookupCategory { Id = 100, Name = "TransactionType", DisplayName = "Transaction Type", IsActive = true };
        var oilCat = new LookupCategory { Id = 101, Name = "OilType", DisplayName = "Oil Type", IsActive = true };

        _db.AddRange(
            txTypeCat, oilCat,
            new Lookup { Id = 200, CategoryId = 100, Category = txTypeCat, Code = "Purchase", Name = "توريد", IsActive = true },
            new Lookup { Id = 300, CategoryId = 101, Category = oilCat, Code = "15W40", Name = "زيت 15W-40", IsActive = true },
            new Branch { Id = 1, Name = "Technical Branch", Code = "TECH-PS01", IsActive = true },
            new Station { Id = 1, BranchId = 1, Name = "Commercial Station", Code = "PS01", IsActive = true },
            // Seed exactly ONE active SubStation so CommercialStationModeService.GetScopeAsync returns a scope (requires Count==1)
            new SubStation { Id = 1, StationId = 1, Name = "Commercial Station", Code = "PS01", IsActive = true },
            new User { Id = 1, UserName = "admin@ft.com", Email = "admin@ft.com", FullName = "Admin User", IsActive = true }
        );
        _db.SaveChanges();    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    private void EnableCommercialMode()
    {
        var existing = _db.CustomerFeatureSettings.FirstOrDefault(f => f.Key == CommercialStationModeService.FeatureKey);
        if (existing != null)
        {
            existing.IsEnabled = true;
            existing.Value = CommercialStationModeService.CommercialModeValue;
        }
        else
        {
            _db.CustomerFeatureSettings.Add(new CustomerFeatureSetting
            {
                Key = CommercialStationModeService.FeatureKey,
                IsEnabled = true,
                Value = CommercialStationModeService.CommercialModeValue,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        }
        _db.SaveChanges();
    }

    [Fact]
    public async Task CreateAsync_CommercialMode_ResolvesTechnicalScopeAndStoresSubStationId()
    {
        EnableCommercialMode();
        var commercialMode = new CommercialStationModeService(_db);
        var service = new OilTransactionService(_db, new StubUserScopeFilterService(), new StubCurrentUserService(), commercialMode, new Mock<IAttachmentService>().Object);

        var dto = new CreateOilTransactionDto(
            SubStationId: 0,
            OilLookupId: 300,
            TransactionTypeLookupId: 0, // Should default to Purchase
            QuantityLiters: 250,
            Reference: "DN-101",
            SupplierCompany: "PetroCo");

        var result = await service.CreateAsync(dto, 1);

        Assert.NotNull(result);
        Assert.Equal(1, result.SubStationId);
        Assert.Equal(250, result.QuantityLiters);
        Assert.Equal("DN-101", result.Reference);
    }

    [Fact]
    public async Task CreateAsync_EnterpriseMode_RejectsInvalidSubStationId()
    {
        var commercialMode = new CommercialStationModeService(_db);
        var service = new OilTransactionService(_db, new StubUserScopeFilterService(), new StubCurrentUserService(), commercialMode, new Mock<IAttachmentService>().Object);

        var dto = new CreateOilTransactionDto(
            SubStationId: 999, // Non-existent site
            OilLookupId: 300,
            TransactionTypeLookupId: 200,
            QuantityLiters: 100);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.CreateAsync(dto, 1));
    }

    [Fact]
    public async Task GetAllAsync_CommercialMode_FiltersByTechnicalSubStation()
    {
        EnableCommercialMode();
        var commercialMode = new CommercialStationModeService(_db);
        var service = new OilTransactionService(_db, new StubUserScopeFilterService(), new StubCurrentUserService(), commercialMode, new Mock<IAttachmentService>().Object);

        // Add commercial transaction (site 1) — scope resolver sees exactly 1 active SubStation
        await service.CreateAsync(new CreateOilTransactionDto(
            SubStationId: 0,
            OilLookupId: 300,
            TransactionTypeLookupId: 200,
            QuantityLiters: 100), 1);

        // Now add a second SubStation (outside the commercial scope) and a transaction for it
        _db.SubStations.Add(new SubStation { Id = 2, StationId = 1, Name = "Other Site", Code = "OTH", IsActive = false });
        _db.SaveChanges();

        // Add transaction for other site (site 2)
        _db.OilTransactions.Add(new OilTransaction
        {
            SubStationId = 2,
            OilLookupId = 300,
            TransactionTypeLookupId = 200,
            QuantityLiters = 50,
            TransactionDate = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        _db.SaveChanges();

        var list = await service.GetAllAsync();

        Assert.Single(list);
        Assert.Equal(1, list[0].SubStationId);
    }

    [Fact]
    public async Task AddToGenerator_CommercialMode_DeductsStockOnlyAfterApproval()
    {
        EnableCommercialMode();
        var txCat = await _db.LookupCategories.FindAsync(100);
        var consumptionLookup = new Lookup { Id = 206, CategoryId = 100, Category = txCat!, Code = "Consumption", Name = "\u0627\u0633\u062a\u0647\u0644\u0627\u0643", IsActive = true };
        var generator = new Generator { Id = 1, SubStationId = 1, Name = "PER-01", SerialNumber = "SN-1", IsActive = true };
        var oil = new Oil { Id = 1, SubStationId = 1, StationId = 1, OilLookupId = 300, CurrentStock = 500m, MinStock = 50m, IsActive = true };
        _db.AddRange(consumptionLookup, generator, oil);
        await _db.SaveChangesAsync();

        var commercialMode = new CommercialStationModeService(_db);
        var oilService = new OilService(_db, new StubUserScopeFilterService(), new StubCurrentUserService(), commercialMode);
        var txService = new OilTransactionService(_db, new StubUserScopeFilterService(), new StubCurrentUserService(), commercialMode, new Mock<IAttachmentService>().Object);

        var created = await oilService.AddToGeneratorAsync(new FuelTrack.Application.DTOs.Oils.AddToGeneratorDto(generator.Id, oil.Id, 20, "top-up"), 1);

        Assert.False(created.IsApproved);
        Assert.Equal(generator.Id, (await _db.OilTransactions.SingleAsync(x => x.Id == created.Id)).GeneratorId);
        Assert.Equal(500m, (await _db.Oils.SingleAsync(x => x.Id == oil.Id)).CurrentStock);

        var otherGenTx = new OilTransaction
        {
            SubStationId = 1,
            GeneratorId = 99,
            OilLookupId = 300,
            TransactionTypeLookupId = consumptionLookup.Id,
            QuantityLiters = 7,
            TransactionDate = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        _db.OilTransactions.Add(otherGenTx);
        await _db.SaveChangesAsync();

        var gen1History = await txService.GetByGeneratorAsync(generator.Id);
        var item = Assert.Single(gen1History);
        Assert.Equal(created.Id, item.Id);

        await txService.RejectAsync(created.Id, 1, "rejected");
        Assert.Equal(500m, (await _db.Oils.SingleAsync(x => x.Id == oil.Id)).CurrentStock);

        var approved = await txService.ApproveAsync(created.Id, 1);
        Assert.True(approved.IsApproved);
        Assert.Equal(480m, (await _db.Oils.SingleAsync(x => x.Id == oil.Id)).CurrentStock);

        await txService.ApproveAsync(created.Id, 1);
        Assert.Equal(480m, (await _db.Oils.SingleAsync(x => x.Id == oil.Id)).CurrentStock);
    }

    [Fact]
    public async Task AddToGenerator_EnterpriseMode_DeductsStockImmediately()
    {
        var generator = new Generator { Id = 2, SubStationId = 1, Name = "GEN-ENT", SerialNumber = "SN-2", IsActive = true };
        var oil = new Oil { Id = 2, SubStationId = 1, StationId = 1, OilLookupId = 300, CurrentStock = 500m, MinStock = 50m, IsActive = true };
        _db.AddRange(generator, oil);
        await _db.SaveChangesAsync();

        var commercialMode = new CommercialStationModeService(_db);
        var oilService = new OilService(_db, new StubUserScopeFilterService(), new StubCurrentUserService(), commercialMode);

        await oilService.AddToGeneratorAsync(new FuelTrack.Application.DTOs.Oils.AddToGeneratorDto(generator.Id, oil.Id, 20, null), 1);

        Assert.Equal(480m, (await _db.Oils.SingleAsync(x => x.Id == oil.Id)).CurrentStock);
    }
}
