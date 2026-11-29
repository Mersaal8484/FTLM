using FuelTrack.Application.DTOs.Operations;
using FuelTrack.Application.Interfaces;
using FuelTrack.Domain.Enums;
using FuelTrack.Domain.Models;
using FuelTrack.Domain.Services;
using FuelTrack.Infrastructure;
using FuelTrack.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FuelTrack.Tests.Services;

/// <summary>Phase 3 — Review queue, approve/reject state machine tests.</summary>
public sealed class OperationalReviewServiceTests
{
    // ── Helpers ──────────────────────────────────────────────────────────────

    private static FuelTrackDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<FuelTrackDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private static OperationalReviewService CreateService(
        FuelTrackDbContext db, bool sameUserAllowed = false, bool commercialMode = false)
    {
        var scope = new SiteScope();
        var notif = new StubNotificationService();
        var delta = new MeterDeltaService(db);
        var safety = new FuelLoadSafetyService(db, scope, notif);
        return new OperationalReviewService(
            db, scope, notif, delta, safety,
            commercialMode: commercialMode ? new CommercialStationModeService(db) : null);
    }

    private static async Task<(int SubmissionId, int SubmitterId, int ReviewerId, int SubStationId, int MeterReadingId)>
        SeedPendingSubmissionAsync(FuelTrackDbContext db, bool sameUser = false)
    {
        const int stationId = 1;
        const int subStationId = 10;
        const int submitterId = 100;
        int reviewerId = sameUser ? submitterId : 200;

        var station = new Station { Id = stationId, BranchId = 1, Name = "S", Code = "S", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var site = new SubStation { Id = subStationId, StationId = stationId, Name = "Site", Code = "SITE", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var settings = new StationOperationalSettings
        {
            StationId = stationId, RequiresDifferentReviewer = true,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        db.AddRange(station, site, settings);

        var submission = new OperationalSubmission
        {
            SubStationId = subStationId, ClientRequestId = Guid.NewGuid(),
            ReceivedAtUtc = DateTime.UtcNow, Status = OperationalReadingStatus.Pending,
            SubmittedByUserId = submitterId,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, CreatedBy = submitterId, UpdatedBy = submitterId
        };
        db.OperationalSubmissions.Add(submission);
        await db.SaveChangesAsync();

        var generator = new Generator { Id = 1, SubStationId = subStationId, Name = "G1", SerialNumber = "G1", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.Generators.Add(generator);

        var genReading = new OperationalGeneratorReading
        {
            OperationalSubmissionId = submission.Id, GeneratorId = generator.Id,
            ClientLineId = Guid.NewGuid(), CapturedAtUtc = DateTime.UtcNow.AddMinutes(-30),
            ReceivedAtUtc = DateTime.UtcNow, BusinessDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Status = OperationalReadingStatus.Pending, IsRunning = true, ActiveLoadKw = 100m,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, CreatedBy = submitterId, UpdatedBy = submitterId
        };

        // Seed a DailyClosing meter reading for monotonicity tests
        var meter = new Meter { Id = 1, SubStationId = subStationId, Name = "M1", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.Meters.Add(meter);

        var meterReading = new MeterReading
        {
            OperationalSubmissionId = submission.Id, ClientLineId = Guid.NewGuid(),
            SubjectType = MeterReadingSubjectType.GeneratorEnergyProduced, SubjectId = generator.Id,
            Kind = MeterReadingKind.DailyClosing, CapturedAtUtc = DateTime.UtcNow.AddMinutes(-10),
            ReceivedAtUtc = DateTime.UtcNow, BusinessDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Status = OperationalReadingStatus.Pending, RawValue = 500m, MultiplierSnapshot = 1m,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, CreatedBy = submitterId, UpdatedBy = submitterId
        };

        db.AddRange(genReading, meterReading);
        await db.SaveChangesAsync();

        return (submission.Id, submitterId, reviewerId, subStationId, meterReading.Id);
    }

    // ── Approve ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task ApproveSubmission_SetsAllLinesApproved()
    {
        await using var db = CreateDb();
        var (submissionId, _, reviewerId, _, _) = await SeedPendingSubmissionAsync(db);
        var service = CreateService(db);

        var result = await service.ApproveSubmissionAsync(submissionId, reviewerId);

        Assert.True(result.IsSuccess, result.Error);
        var genLine = await db.OperationalGeneratorReadings.FirstAsync();
        Assert.Equal(OperationalReadingStatus.Approved, genLine.Status);
        Assert.NotNull(genLine.ApprovedAt);
        Assert.Equal(reviewerId, genLine.ApprovedByUserId);
        var submission = await db.OperationalSubmissions.FindAsync(submissionId);
        Assert.Equal(OperationalReadingStatus.Approved, submission!.Status);
    }

    [Fact]
    public async Task ApproveGeneratorBundle_CommercialOilTopUp_DeductsOnlyWhenItsGeneratorIsApproved()
    {
        await using var db = CreateDb();
        var (submissionId, _, reviewerId, subStationId, _) = await SeedPendingSubmissionAsync(db);
        var now = DateTime.UtcNow;

        var oilCategory = new LookupCategory { Id = 20, Name = "OilType", DisplayName = "Oil", CreatedAt = now, UpdatedAt = now };
        var transactionCategory = new LookupCategory { Id = 100, Name = "OilTransactionType", DisplayName = "Oil transactions", CreatedAt = now, UpdatedAt = now };
        var oilLookup = new Lookup { Id = 21, CategoryId = oilCategory.Id, Category = oilCategory, Name = "15W-40", CreatedAt = now, UpdatedAt = now };
        var consumptionType = new Lookup { Id = 22, CategoryId = transactionCategory.Id, Category = transactionCategory, Name = "Consumption", Code = "Consumption", IsActive = true, CreatedAt = now, UpdatedAt = now };
        var oil = new Oil { Id = 23, OilLookupId = oilLookup.Id, OilLookup = oilLookup, SubStationId = subStationId, CurrentStock = 10m, MinStock = 1m, CreatedAt = now, UpdatedAt = now };
        var serviceItem = new ServiceItem { Id = 24, Code = "OIL", NameAr = "زيت", NameEn = "Oil", CreatedAt = now, UpdatedAt = now };
        var generatorOil = new GeneratorMaintenanceOilConfiguration { GeneratorId = 1, ServiceItemId = serviceItem.Id, OilId = oil.Id, QuantityLiters = 1m, CreatedAt = now, UpdatedAt = now };
        db.AddRange(
            oilCategory, transactionCategory, oilLookup, consumptionType, oil, serviceItem, generatorOil,
            new CustomerFeatureSetting
            {
                Key = CommercialStationModeService.FeatureKey,
                IsEnabled = true,
                Value = CommercialStationModeService.CommercialModeValue,
                CreatedAt = now,
                UpdatedAt = now
            });

        var reading = await db.OperationalGeneratorReadings.SingleAsync();
        reading.OilId = oil.Id;
        reading.OilAddedLitres = 2.5m;
        await db.SaveChangesAsync();

        Assert.Equal(10m, (await db.Oils.SingleAsync(x => x.Id == oil.Id)).CurrentStock);
        Assert.Empty(await db.OilTransactions.ToListAsync());

        var result = await CreateService(db, commercialMode: true).ApproveBundleAsync(submissionId, "generator", 1, reviewerId);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(7.5m, (await db.Oils.SingleAsync(x => x.Id == oil.Id)).CurrentStock);
        var transaction = Assert.Single(await db.OilTransactions.ToListAsync());
        Assert.Equal(oilLookup.Id, transaction.OilLookupId);
        Assert.Equal(consumptionType.Id, transaction.TransactionTypeLookupId);
        Assert.Equal(2.5d, transaction.QuantityLiters);
        Assert.True(transaction.IsApproved);
        Assert.NotNull((await db.OperationalGeneratorReadings.SingleAsync()).OilTransactionId);
    }

    [Fact]
    public async Task ApproveSubmission_CommercialMode_RequiresPerSubjectReview()
    {
        await using var db = CreateDb();
        var (submissionId, _, reviewerId, _, _) = await SeedPendingSubmissionAsync(db);
        db.Add(new CustomerFeatureSetting
        {
            Key = CommercialStationModeService.FeatureKey,
            IsEnabled = true,
            Value = CommercialStationModeService.CommercialModeValue,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var result = await CreateService(db, commercialMode: true).ApproveSubmissionAsync(submissionId, reviewerId);

        Assert.False(result.IsSuccess);
        Assert.Equal(422, result.StatusCode);
        Assert.All(await db.OperationalGeneratorReadings.ToListAsync(), line =>
            Assert.Equal(OperationalReadingStatus.Pending, line.Status));
    }

    [Fact]
    public async Task ApproveSubmission_EvaluatesDailyTankDeadStockAfterCommit()
    {
        await using var db = CreateDb();
        var (submissionId, _, reviewerId, subStationId, _) = await SeedPendingSubmissionAsync(db);
        var generator = await db.Generators.SingleAsync();
        var now = DateTime.UtcNow;
        var tank = new FuelTank
        {
            SubStationId = subStationId,
            GeneratorId = generator.Id,
            Name = "Daily tank",
            Code = "DT-1",
            DeadStockLiters = 100,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.FuelTanks.Add(tank);
        await db.SaveChangesAsync();
        db.TankLevelReadings.Add(new TankLevelReading
        {
            OperationalSubmissionId = submissionId,
            FuelTankId = tank.Id,
            ClientLineId = Guid.NewGuid(),
            CapturedAtUtc = now,
            ReceivedAtUtc = now,
            BusinessDate = DateOnly.FromDateTime(now),
            Status = OperationalReadingStatus.Pending,
            EventType = TankEventType.Level,
            ComputedLitres = 90m,
            DeadStockLitresSnapshot = 100m,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        var result = await CreateService(db).ApproveSubmissionAsync(submissionId, reviewerId);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Single(await db.TankDeadStockEpisodes.ToListAsync());
    }

    [Fact]
    public async Task ApproveSubmission_RejectsWhenApproverIsSubmitter()
    {
        await using var db = CreateDb();
        var (submissionId, submitterId, _, _, _) = await SeedPendingSubmissionAsync(db, sameUser: false);
        var service = CreateService(db);

        // Try to approve as the same user who submitted
        var result = await service.ApproveSubmissionAsync(submissionId, submitterId);

        Assert.False(result.IsSuccess);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task ApproveSubmission_IsIdempotent_WhenAlreadyApproved()
    {
        await using var db = CreateDb();
        var (submissionId, _, reviewerId, _, _) = await SeedPendingSubmissionAsync(db);
        var service = CreateService(db);

        var first = await service.ApproveSubmissionAsync(submissionId, reviewerId);
        var second = await service.ApproveSubmissionAsync(submissionId, reviewerId);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess); // idempotent
    }

    [Fact]
    public async Task ApproveBundle_ApprovesOnlyTheSelectedGeneratorAndItsCounter()
    {
        await using var db = CreateDb();
        var (submissionId, _, reviewerId, subStationId, _) = await SeedPendingSubmissionAsync(db);
        var now = DateTime.UtcNow;
        db.Controllers.Add(new Controller
        {
            GeneratorId = 1,
            Name = "Generator 1 controller",
            Code = "CTRL-G1",
            ControllerType = "DSE",
            EnergyReading = 100d,
            OperatingHours = 50d,
            CreatedAt = now,
            UpdatedAt = now
        });
        var secondGenerator = new Generator
        {
            Id = 2, SubStationId = subStationId, Name = "G2", SerialNumber = "G2",
            CreatedAt = now, UpdatedAt = now
        };
        db.Add(secondGenerator);
        db.AddRange(
            new OperationalGeneratorReading
            {
                OperationalSubmissionId = submissionId, GeneratorId = secondGenerator.Id,
                ClientLineId = Guid.NewGuid(), CapturedAtUtc = now, ReceivedAtUtc = now,
                BusinessDate = DateOnly.FromDateTime(now), Status = OperationalReadingStatus.Pending,
                CreatedAt = now, UpdatedAt = now
            },
            new MeterReading
            {
                OperationalSubmissionId = submissionId, ClientLineId = Guid.NewGuid(),
                SubjectType = MeterReadingSubjectType.GeneratorRunningHours, SubjectId = 1,
                Kind = MeterReadingKind.DailyClosing, CapturedAtUtc = now, ReceivedAtUtc = now,
                BusinessDate = DateOnly.FromDateTime(now), Status = OperationalReadingStatus.Pending,
                RawValue = 125m, MultiplierSnapshot = 1m, CreatedAt = now, UpdatedAt = now
            },
            new MeterReading
            {
                OperationalSubmissionId = submissionId, ClientLineId = Guid.NewGuid(),
                SubjectType = MeterReadingSubjectType.GeneratorEnergyProduced, SubjectId = secondGenerator.Id,
                Kind = MeterReadingKind.DailyClosing, CapturedAtUtc = now, ReceivedAtUtc = now,
                BusinessDate = DateOnly.FromDateTime(now), Status = OperationalReadingStatus.Pending,
                RawValue = 900m, MultiplierSnapshot = 1m, CreatedAt = now, UpdatedAt = now
            });
        await db.SaveChangesAsync();

        db.Add(new CustomerFeatureSetting
        {
            Key = CommercialStationModeService.FeatureKey,
            IsEnabled = true,
            Value = CommercialStationModeService.CommercialModeValue,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        var result = await CreateService(db, commercialMode: true).ApproveBundleAsync(submissionId, "generator", 1, reviewerId);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(OperationalReadingStatus.Approved,
            (await db.OperationalGeneratorReadings.SingleAsync(x => x.GeneratorId == 1)).Status);
        Assert.Equal(OperationalReadingStatus.Approved,
            (await db.MeterReadings.SingleAsync(x =>
                x.SubjectType == MeterReadingSubjectType.GeneratorEnergyProduced && x.SubjectId == 1)).Status);
        Assert.Equal(OperationalReadingStatus.Pending,
            (await db.OperationalGeneratorReadings.SingleAsync(x => x.GeneratorId == 2)).Status);
        Assert.Equal(OperationalReadingStatus.Pending,
            (await db.MeterReadings.SingleAsync(x => x.SubjectId == 2)).Status);
        Assert.Equal(OperationalReadingStatus.Pending,
            (await db.OperationalSubmissions.SingleAsync(x => x.Id == submissionId)).Status);
        var controller = await db.Controllers.SingleAsync(x => x.GeneratorId == 1);
        Assert.Equal(500d, controller.EnergyReading);
        Assert.Equal(125d, controller.OperatingHours);
    }

    [Fact]
    public async Task ApproveBundle_FeederClosingUpdatesLinkedMeterForTheNextPreviousReading()
    {
        await using var db = CreateDb();
        var (submissionId, submitterId, reviewerId, subStationId, _) = await SeedPendingSubmissionAsync(db);
        var now = DateTime.UtcNow;
        var meter = new Meter
        {
            Id = 2, SubStationId = subStationId, Name = "Feeder meter", EnergyReading = 7_500d,
            CreatedAt = now, UpdatedAt = now
        };
        var feeder = new Feeder
        {
            Id = 1, SubStationId = subStationId, Code = "F1", Name = "Feeder 1", MeterId = meter.Id,
            CreatedAt = now, UpdatedAt = now
        };
        db.AddRange(meter, feeder,
            new FeederLoadReading
            {
                OperationalSubmissionId = submissionId, FeederId = feeder.Id, ClientLineId = Guid.NewGuid(),
                CapturedAtUtc = now, ReceivedAtUtc = now, BusinessDate = DateOnly.FromDateTime(now),
                Status = OperationalReadingStatus.Pending, ActiveLoadKw = 500m,
                CreatedAt = now, UpdatedAt = now, CreatedBy = submitterId, UpdatedBy = submitterId
            },
            new MeterReading
            {
                OperationalSubmissionId = submissionId, ClientLineId = Guid.NewGuid(),
                SubjectType = MeterReadingSubjectType.FeederEnergySent, SubjectId = feeder.Id, MeterId = meter.Id,
                Kind = MeterReadingKind.DailyClosing, CapturedAtUtc = now, ReceivedAtUtc = now,
                BusinessDate = DateOnly.FromDateTime(now), Status = OperationalReadingStatus.Pending,
                RawValue = 8_000m, MultiplierSnapshot = 2m,
                CreatedAt = now, UpdatedAt = now, CreatedBy = submitterId, UpdatedBy = submitterId
            },
            new CustomerFeatureSetting
            {
                Key = CommercialStationModeService.FeatureKey,
                IsEnabled = true,
                Value = CommercialStationModeService.CommercialModeValue,
                CreatedAt = now,
                UpdatedAt = now
            });
        await db.SaveChangesAsync();

        var result = await CreateService(db, commercialMode: true)
            .ApproveBundleAsync(submissionId, "feeder", feeder.Id, reviewerId);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(OperationalReadingStatus.Approved,
            (await db.MeterReadings.SingleAsync(x => x.SubjectType == MeterReadingSubjectType.FeederEnergySent)).Status);
        Assert.Equal(8_000d, (await db.Meters.SingleAsync(x => x.Id == meter.Id)).EnergyReading);
    }

    // ── Reject ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RejectLine_SetsRejectedWithReason()
    {
        await using var db = CreateDb();
        var (submissionId, _, reviewerId, _, _) = await SeedPendingSubmissionAsync(db);
        var service = CreateService(db);
        var genLine = await db.OperationalGeneratorReadings.FirstAsync();

        var result = await service.RejectLineAsync("generator", genLine.Id,
            new RejectLineDto("Incorrect values"), reviewerId);

        Assert.True(result.IsSuccess, result.Error);
        await db.Entry(genLine).ReloadAsync();
        Assert.Equal(OperationalReadingStatus.Rejected, genLine.Status);
        Assert.Equal("Incorrect values", genLine.RejectionReason);
        Assert.Equal(reviewerId, genLine.RejectedByUserId);
    }

    [Fact]
    public async Task RejectLine_FailsOnEmptyReason()
    {
        await using var db = CreateDb();
        var (_, _, reviewerId, _, _) = await SeedPendingSubmissionAsync(db);
        var service = CreateService(db);
        var genLine = await db.OperationalGeneratorReadings.FirstAsync();

        var result = await service.RejectLineAsync("generator", genLine.Id,
            new RejectLineDto(""), reviewerId);

        Assert.False(result.IsSuccess);
        Assert.Equal(422, result.StatusCode);
    }

    [Fact]
    public async Task RejectLine_SubmissionStatusBecomesRejectedWhenAllLinesRejected()
    {
        await using var db = CreateDb();
        var (submissionId, _, reviewerId, _, meterReadingId) = await SeedPendingSubmissionAsync(db);
        var service = CreateService(db);

        var genLine = await db.OperationalGeneratorReadings.FirstAsync();
        await service.RejectLineAsync("generator", genLine.Id, new RejectLineDto("Bad gen"), reviewerId);
        await service.RejectLineAsync("meter", meterReadingId, new RejectLineDto("Bad meter"), reviewerId);

        var sub = await db.OperationalSubmissions.FindAsync(submissionId);
        Assert.Equal(OperationalReadingStatus.Rejected, sub!.Status);
    }

    [Fact]
    public async Task GetPendingSubmissions_FiltersToScope()
    {
        await using var db = CreateDb();
        var (submissionId, _, _, subStationId, _) = await SeedPendingSubmissionAsync(db);
        var service = CreateService(db);

        // SiteScope always returns subStationId=10
        var list = await service.GetPendingSubmissionsAsync(999, null);
        Assert.Contains(list, s => s.Id == submissionId);
    }

    // ── Stubs ─────────────────────────────────────────────────────────────────

    private sealed class SiteScope : IUserScopeFilterService
    {
        public Task<List<int>> GetAccessibleSubStationIdsAsync(int userId) => Task.FromResult(new List<int> { 10 });
        public Task<List<int>> GetAccessibleStationIdsAsync(int userId) => Task.FromResult(new List<int> { 1 });
        public Task<List<int>> GetAccessibleBranchIdsAsync(int userId) => Task.FromResult(new List<int> { 1 });
        public Task<List<int>> GetAccessibleMeterIdsAsync(int userId) => Task.FromResult(new List<int>());
        public Task<List<int>> GetUserIdsWithAccessToSubStationAsync(int subStationId) => Task.FromResult(new List<int>());
        public Task<bool> HasAccessToSubStationAsync(int userId, int subStationId) => Task.FromResult(subStationId == 10);
        public Task<bool> HasFullAccessToStationAsync(int userId, int stationId) => Task.FromResult(stationId == 1);
    }

    private sealed class StubNotificationService : INotificationService
    {
        public Task<FuelTrack.Application.DTOs.Notifications.NotificationsResponseDto> GetUserNotificationsAsync(int userId)
            => Task.FromResult(new FuelTrack.Application.DTOs.Notifications.NotificationsResponseDto([], 0));
        public Task<FuelTrack.Application.DTOs.Notifications.NotificationDto> CreateAsync(FuelTrack.Application.DTOs.Notifications.CreateNotificationDto dto, int? sentById)
            => Task.FromResult(new FuelTrack.Application.DTOs.Notifications.NotificationDto(0, null, "", "", "", null, false, null, null, null, null, DateTime.UtcNow));
        public Task<FuelTrack.Application.DTOs.Notifications.NotificationDto?> PublishScopedAsync(FuelTrack.Application.DTOs.Notifications.CreateNotificationDto dto, int? sentById, IReadOnlyCollection<string> moduleKeys, CancellationToken ct = default)
            => Task.FromResult<FuelTrack.Application.DTOs.Notifications.NotificationDto?>(null);
        public Task MarkAsReadAsync(int notificationId, int userId) => Task.CompletedTask;
        public Task MarkAllAsReadAsync(int userId) => Task.CompletedTask;
        public Task<int> GetUnreadCountAsync(int userId) => Task.FromResult(0);
        public Task DeleteAsync(int id) => Task.CompletedTask;
    }

    [Fact]
    public async Task Approval_Concurrency_SerializedExecution_PreventsRaceConditions()
    {
        await using var db = CreateDb();
        var (submissionId, submitterId, reviewerId, _, _) = await SeedPendingSubmissionAsync(db);
        var service1 = CreateService(db);
        var service2 = CreateService(db);

        var task1 = service1.ApproveSubmissionAsync(submissionId, reviewerId);
        var task2 = service2.ApproveSubmissionAsync(submissionId, reviewerId);

        var results = await Task.WhenAll(task1, task2);

        Assert.All(results, r => Assert.True(r.IsSuccess));

        var sub = await db.OperationalSubmissions.FindAsync(submissionId);
        Assert.Equal(OperationalReadingStatus.Approved, sub!.Status);
    }

    [Fact]
    public async Task GetSubmissionDetail_IncludesTankLevelCmAndStoredComputedLitres()
    {
        await using var db = CreateDb();
        var (submissionId, submitterId, _, subStationId, _) = await SeedPendingSubmissionAsync(db);
        var tank = new FuelTank
        {
            SubStationId = subStationId, FuelLookupId = 1, Name = "Daily Tank A", Code = "DT-A",
            CapacityLiters = 1000, CalibrationMode = TankCalibrationMode.LitresPerCm, LitresPerCm = 10m, IsActive = true
        };
        db.FuelTanks.Add(tank);
        await db.SaveChangesAsync();

        db.TankLevelReadings.Add(new TankLevelReading
        {
            OperationalSubmissionId = submissionId,
            FuelTankId = tank.Id,
            ClientLineId = Guid.NewGuid(),
            CapturedAtUtc = DateTime.UtcNow.AddMinutes(-5),
            ReceivedAtUtc = DateTime.UtcNow,
            BusinessDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Status = OperationalReadingStatus.Pending,
            EventType = TankEventType.Level,
            LiquidLevelCm = 42m,
            ComputedLitres = 420m,
            CreatedBy = submitterId,
            UpdatedBy = submitterId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        // Mutating tank calibration later must not affect review detail's stored ComputedLitres
        tank.LitresPerCm = 25m;
        await db.SaveChangesAsync();

        var detail = await CreateService(db).GetSubmissionDetailAsync(submissionId, 999);
        Assert.True(detail.IsSuccess);
        var tankLine = Assert.Single(detail.Value!.TankLines);
        var json = System.Text.Json.JsonSerializer.Serialize(tankLine.Values);
        Assert.Contains("42", json);
        Assert.Contains("420", json);
        Assert.Contains("Daily Tank A", json);
    }

    [Fact]
    public async Task GetSubmissionDetail_PreviewsPendingDailyTankConsumptionWithoutChangingOfficialStock()
    {
        await using var db = CreateDb();
        var (submissionId, submitterId, _, subStationId, _) = await SeedPendingSubmissionAsync(db);
        var now = DateTime.UtcNow;
        var tank = new FuelTank
        {
            SubStationId = subStationId,
            GeneratorId = 1,
            TankRole = TankRole.Daily,
            FuelLookupId = 1,
            Name = "Daily Tank A",
            Code = "DT-A",
            CapacityLiters = 1000d,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.FuelTanks.Add(tank);
        await db.SaveChangesAsync();
        db.TankLevelReadings.Add(new TankLevelReading
        {
            OperationalSubmissionId = submissionId,
            FuelTankId = tank.Id,
            ClientLineId = Guid.NewGuid(),
            CapturedAtUtc = now,
            ReceivedAtUtc = now,
            BusinessDate = DateOnly.FromDateTime(now),
            Status = OperationalReadingStatus.Pending,
            EventType = TankEventType.Level,
            BeforeComputedLitres = 600m,
            ComputedLitres = 300m,
            CreatedBy = submitterId,
            UpdatedBy = submitterId,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        var detail = await CreateService(db).GetSubmissionDetailAsync(submissionId, 999);

        Assert.True(detail.IsSuccess);
        var preview = Assert.Single(detail.Value!.DailyFuelConsumptions!);
        Assert.Equal(600m, preview.OpeningBalanceLitres);
        Assert.Equal(300m, preview.ClosingBalanceLitres);
        Assert.Equal(300m, preview.ConsumptionLitres);
        Assert.Equal(OperationalReadingStatus.Pending, (await db.TankLevelReadings.SingleAsync()).Status);
    }

    [Fact]
    public async Task GetSubmissionDetail_PendingDailyMeterShowsCurrentValueAndPreviousOfficialDelta()
    {
        await using var db = CreateDb();
        var (submissionId, submitterId, _, subStationId, meterReadingId) = await SeedPendingSubmissionAsync(db);
        var pendingMeter = await db.MeterReadings.SingleAsync(x => x.Id == meterReadingId);

        var priorSubmission = new OperationalSubmission
        {
            SubStationId = subStationId,
            ClientRequestId = Guid.NewGuid(),
            ReceivedAtUtc = pendingMeter.CapturedAtUtc.AddDays(-1),
            Status = OperationalReadingStatus.Approved,
            SubmittedByUserId = submitterId,
            CreatedAt = pendingMeter.CapturedAtUtc.AddDays(-1),
            UpdatedAt = pendingMeter.CapturedAtUtc.AddDays(-1),
            CreatedBy = submitterId,
            UpdatedBy = submitterId
        };
        db.OperationalSubmissions.Add(priorSubmission);
        await db.SaveChangesAsync();

        db.MeterReadings.Add(new MeterReading
        {
            OperationalSubmissionId = priorSubmission.Id,
            ClientLineId = Guid.NewGuid(),
            SubjectType = pendingMeter.SubjectType,
            SubjectId = pendingMeter.SubjectId,
            Kind = MeterReadingKind.DailyClosing,
            CapturedAtUtc = pendingMeter.CapturedAtUtc.AddDays(-1),
            ReceivedAtUtc = pendingMeter.ReceivedAtUtc.AddDays(-1),
            BusinessDate = pendingMeter.BusinessDate.AddDays(-1),
            Status = OperationalReadingStatus.Approved,
            RawValue = 100m,
            MultiplierSnapshot = 1m,
            CreatedAt = pendingMeter.CapturedAtUtc.AddDays(-1),
            UpdatedAt = pendingMeter.CapturedAtUtc.AddDays(-1),
            CreatedBy = submitterId,
            UpdatedBy = submitterId
        });
        await db.SaveChangesAsync();

        var detail = await CreateService(db).GetSubmissionDetailAsync(submissionId, 999);

        Assert.True(detail.IsSuccess);
        var meterLine = Assert.Single(detail.Value!.MeterLines);
        Assert.Equal(500m, meterLine.RawValue);
        Assert.Equal(100m, meterLine.PreviousApprovedValue);
        Assert.Equal(400m, meterLine.DeltaPreview);
    }

    [Fact]
    public async Task CommercialReview_SurfacesApprovesAndRejectsStandaloneGeneratorOilAdditions()
    {
        await using var db = CreateDb();
        var (submissionId, submitterId, reviewerId, subStationId, _) = await SeedPendingSubmissionAsync(db);
        var now = DateTime.UtcNow;

        var gen2 = new Generator
        {
            Id = 2,
            SubStationId = subStationId,
            Name = "Gen-2",
            SerialNumber = "G2",
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        var oilCategory = new LookupCategory { Id = 20, Name = "OilType", DisplayName = "Oil", CreatedAt = now, UpdatedAt = now };
        var txCategory = new LookupCategory { Id = 100, Name = "OilTransactionType", DisplayName = "Oil transactions", CreatedAt = now, UpdatedAt = now };
        var lockOilLookup = new Lookup { Id = 21, CategoryId = oilCategory.Id, Category = oilCategory, Name = "LOCK OIL", CreatedAt = now, UpdatedAt = now };
        var consumptionLookup = new Lookup { Id = 22, CategoryId = txCategory.Id, Category = txCategory, Name = "Consumption", Code = "Consumption", IsActive = true, CreatedAt = now, UpdatedAt = now };
        var oil = new Oil { Id = 23, OilLookupId = lockOilLookup.Id, OilLookup = lockOilLookup, SubStationId = subStationId, CurrentStock = 100m, MinStock = 10m, IsActive = true, CreatedAt = now, UpdatedAt = now };

        db.AddRange(
            gen2,
            oilCategory,
            txCategory,
            lockOilLookup,
            consumptionLookup,
            oil,
            new CustomerFeatureSetting
            {
                Key = CommercialStationModeService.FeatureKey,
                IsEnabled = true,
                Value = CommercialStationModeService.CommercialModeValue,
                CreatedAt = now,
                UpdatedAt = now
            });

        var pendingMeter = await db.MeterReadings.SingleAsync();
        var dayStartUtc = new DateTime(pendingMeter.BusinessDate.Year, pendingMeter.BusinessDate.Month, pendingMeter.BusinessDate.Day, 0, 0, 0, DateTimeKind.Utc);
        var txGen1 = new OilTransaction
        {
            SubStationId = subStationId,
            GeneratorId = 1,
            OilLookupId = lockOilLookup.Id,
            TransactionTypeLookupId = consumptionLookup.Id,
            TransactionDate = dayStartUtc.AddHours(10),
            QuantityLiters = 15,
            IsApproved = false,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = submitterId,
            UpdatedBy = submitterId
        };
        var txGen2 = new OilTransaction
        {
            SubStationId = subStationId,
            GeneratorId = 2,
            OilLookupId = lockOilLookup.Id,
            TransactionTypeLookupId = consumptionLookup.Id,
            TransactionDate = dayStartUtc.AddHours(11),
            QuantityLiters = 10,
            IsApproved = false,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = submitterId,
            UpdatedBy = submitterId
        };
        var txDifferentDay = new OilTransaction
        {
            SubStationId = subStationId,
            GeneratorId = 1,
            OilLookupId = lockOilLookup.Id,
            TransactionTypeLookupId = consumptionLookup.Id,
            TransactionDate = dayStartUtc.AddDays(-2).AddHours(10),
            QuantityLiters = 99,
            IsApproved = false,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = submitterId,
            UpdatedBy = submitterId
        };
        db.AddRange(txGen1, txGen2, txDifferentDay);
        db.OperationalGeneratorReadings.Add(new OperationalGeneratorReading
        {
            OperationalSubmissionId = submissionId,
            GeneratorId = 2,
            ClientLineId = Guid.NewGuid(),
            CapturedAtUtc = pendingMeter.CapturedAtUtc,
            ReceivedAtUtc = pendingMeter.ReceivedAtUtc,
            BusinessDate = pendingMeter.BusinessDate,
            Status = OperationalReadingStatus.Pending,
            IsRunning = false,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = submitterId,
            UpdatedBy = submitterId
        });
        await db.SaveChangesAsync();

        var service = CreateService(db, commercialMode: true);
        var detail = await service.GetSubmissionDetailAsync(submissionId, reviewerId);
        Assert.True(detail.IsSuccess, detail.Error);
        var additions = detail.Value!.StandaloneOilAdditions!;
        Assert.Equal(2, additions.Count);
        Assert.Contains(additions, x => x.GeneratorId == 1 && x.OilName == "LOCK OIL" && x.QuantityLitres == 15m);
        Assert.Contains(additions, x => x.GeneratorId == 2 && x.OilName == "LOCK OIL" && x.QuantityLitres == 10m);
        Assert.DoesNotContain(additions, x => x.QuantityLitres == 99m);

        // Approve generator 1 bundle -> deducts 15L and marks txGen1 approved, leaving txGen2 & stock untouched for gen2
        var approveRes = await service.ApproveBundleAsync(submissionId, "generator", 1, reviewerId);
        Assert.True(approveRes.IsSuccess, approveRes.Error);
        Assert.Equal(85m, (await db.Oils.SingleAsync(x => x.Id == oil.Id)).CurrentStock);
        Assert.True((await db.OilTransactions.SingleAsync(x => x.Id == txGen1.Id)).IsApproved);
        Assert.False((await db.OilTransactions.SingleAsync(x => x.Id == txGen2.Id)).IsApproved);

        // Reject generator 2 bundle -> does not deduct 10L and marks txGen2 rejected so it drops from review details
        var rejectRes = await service.RejectBundleAsync(submissionId, "generator", 2, new RejectLineDto("Wrong entry"), reviewerId);
        Assert.True(rejectRes.IsSuccess, rejectRes.Error);
        Assert.Equal(85m, (await db.Oils.SingleAsync(x => x.Id == oil.Id)).CurrentStock);
        var rejectedTx = await db.OilTransactions.SingleAsync(x => x.Id == txGen2.Id);
        Assert.False(rejectedTx.IsApproved);
        Assert.NotNull(rejectedTx.ApprovedAt);

        var afterRejectDetail = await service.GetSubmissionDetailAsync(submissionId, reviewerId);
        Assert.True(afterRejectDetail.IsSuccess);
        var remainingAddition = Assert.Single(afterRejectDetail.Value!.StandaloneOilAdditions!);
        Assert.Equal(txGen1.Id, remainingAddition.TransactionId);
    }
}
