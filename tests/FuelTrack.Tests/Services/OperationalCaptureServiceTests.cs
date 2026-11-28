using FuelTrack.Application.DTOs.Operations;
using FuelTrack.Application.Interfaces;
using FuelTrack.Domain.Models;
using FuelTrack.Infrastructure;
using FuelTrack.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;

namespace FuelTrack.Tests.Services;

public sealed class OperationalCaptureServiceTests
{
    [Fact]
    public async Task SubmitAsync_CreatesRecordedTierOneCaptureAndReplaysIdempotentRequest()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var service = CreateService(db);
        var dto = CreateGeneratorCapture(fixture, DateTime.UtcNow.AddMinutes(-1));

        var first = await service.SubmitAsync(dto, fixture.UserId);
        var replay = await service.SubmitAsync(dto, fixture.UserId);

        Assert.True(first.IsSuccess);
        Assert.True(replay.IsSuccess);
        Assert.Equal(first.Value!.Id, replay.Value!.Id);
        var saved = await db.OperationalGeneratorReadings.SingleAsync();
        Assert.Equal(FuelTrack.Domain.Enums.OperationalReadingStatus.Recorded, saved.Status);
        Assert.Equal(1, await db.AttachmentLinks.CountAsync(x => x.EntityType == nameof(OperationalGeneratorReading)));
    }

    [Fact]
    public async Task SubmitAsync_RejectsFutureCaptureAndMissingPhoto()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var service = CreateService(db);
        var future = CreateGeneratorCapture(fixture, DateTime.UtcNow.AddMinutes(6));
        var noPhoto = CreateGeneratorCapture(fixture, DateTime.UtcNow.AddMinutes(-2)) with
        {
            GeneratorReadings = [CreateGeneratorCapture(fixture, DateTime.UtcNow.AddMinutes(-2)).GeneratorReadings[0] with { PhotoAttachmentIds = [] }]
        };

        var futureResult = await service.SubmitAsync(future, fixture.UserId);
        var photoResult = await service.SubmitAsync(noPhoto, fixture.UserId);
        // Per-line rejection: submission itself succeeds (200) but all lines carry outcome="rejected".
        Assert.True(futureResult.IsSuccess);
        Assert.True(photoResult.IsSuccess);
        Assert.Contains(futureResult.Value!.Lines!, x => x.Outcome == "rejected" && x.Reason != null && x.Reason.Contains("future", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(photoResult.Value!.Lines!, x => x.Outcome == "rejected" && x.Reason != null && x.Reason.Contains("photo", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SubmitAsync_ReturnsDuplicateTimeForSameGeneratorAndFreeCaptureMinute()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var service = CreateService(db);
        var capturedAt = DateTime.UtcNow.AddMinutes(-3);
        var first = CreateGeneratorCapture(fixture, capturedAt);
        var duplicate = CreateGeneratorCapture(fixture, capturedAt);

        Assert.True((await service.SubmitAsync(first, fixture.UserId)).IsSuccess);
        var result = await service.SubmitAsync(duplicate, fixture.UserId);

        Assert.True(result.IsSuccess);
        Assert.Contains(result.Value!.Lines!, x => x.Outcome == "duplicate_time");
    }

    [Fact]
    public async Task SubmitAsync_RequiresDistinctDeviceLineIds()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var service = CreateService(db);
        var dto = CreateGeneratorCapture(fixture, DateTime.UtcNow.AddMinutes(-1)) with
        {
            GeneratorReadings = [CreateGeneratorCapture(fixture, DateTime.UtcNow.AddMinutes(-1)).GeneratorReadings[0] with { ClientLineId = null }]
        };

        var result = await service.SubmitAsync(dto, fixture.UserId);

        Assert.False(result.IsSuccess);
        Assert.Contains("client line ID", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SubmitAsync_AcceptsValidLinesWhenAnotherLineIsRejected()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var service = CreateService(db);
        var valid = CreateGeneratorCapture(fixture, DateTime.UtcNow.AddMinutes(-1));
        var invalid = CreateGeneratorCapture(fixture, DateTime.UtcNow.AddMinutes(6));
        var dto = valid with { GeneratorReadings = [valid.GeneratorReadings[0], invalid.GeneratorReadings[0]] };

        var result = await service.SubmitAsync(dto, fixture.UserId);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.Value!.GeneratorReadingCount);
        Assert.Contains(result.Value.Lines!, x => x.Outcome == "accepted");
        Assert.Contains(result.Value.Lines!, x => x.Outcome == "rejected");
    }

    [Fact]
    public async Task SubmitAsync_HidesSiteOutsideCallerScope()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var service = new OperationalCaptureService(db, new SiteScope(false), new CurrentUser(), new IdempotencyService(db), Mock.Of<IFuelLoadSafetyService>());

        var result = await service.SubmitAsync(CreateGeneratorCapture(fixture, DateTime.UtcNow.AddMinutes(-1)), fixture.UserId);

        Assert.False(result.IsSuccess);
        Assert.Equal(404, result.StatusCode);
    }

    [Fact]
    public async Task SubmitAsync_CommercialDailyClosingWithoutDailyTank_ReturnsGeneratorNoDailyTank()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var commercial = new Mock<ICommercialStationModeService>();
        commercial.Setup(x => x.IsCommercialModeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        commercial.Setup(x => x.GetScopeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommercialStationScope(1, 10, fixture.SiteId));
        var service = new OperationalCaptureService(db, new SiteScope(), new CurrentUser(), new IdempotencyService(db), Mock.Of<IFuelLoadSafetyService>(), commercial.Object);
        var dto = new SubmitOperationalCaptureDto(
            Guid.NewGuid(), 0, [], [], [],
            [new MeterCaptureLineDto(
                FuelTrack.Domain.Enums.MeterReadingSubjectType.GeneratorEnergyProduced,
                fixture.GeneratorId, null, FuelTrack.Domain.Enums.MeterReadingKind.DailyClosing,
                DateTime.UtcNow.AddMinutes(-1), [], 10m, 1m, false, null, Guid.NewGuid())],
            IsOfflineQueue: true);

        var result = await service.SubmitAsync(dto, fixture.UserId);

        Assert.False(result.IsSuccess);
        Assert.Contains("GENERATOR_NO_DAILY_TANK", result.Error!);
    }

    [Fact]
    public async Task SubmitAsync_CommercialDailyClosingWithoutSubmittedDailyTankLevel_ReturnsRequiredReadingError()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        db.FuelTanks.Add(new FuelTank
        {
            SubStationId = fixture.SiteId,
            FuelLookupId = 1,
            Name = "Daily generator tank",
            Code = "DT-G-1",
            CapacityLiters = 1000,
            TankRole = FuelTrack.Domain.Enums.TankRole.Daily,
            GeneratorId = fixture.GeneratorId,
            CalibrationMode = FuelTrack.Domain.Enums.TankCalibrationMode.LitresPerCm,
            LitresPerCm = 10m,
            IsActive = true,
        });
        await db.SaveChangesAsync();

        var commercial = new Mock<ICommercialStationModeService>();
        commercial.Setup(x => x.IsCommercialModeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        commercial.Setup(x => x.GetScopeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommercialStationScope(1, 10, fixture.SiteId));
        var service = new OperationalCaptureService(db, new SiteScope(), new CurrentUser(), new IdempotencyService(db), Mock.Of<IFuelLoadSafetyService>(), commercial.Object);
        var dto = new SubmitOperationalCaptureDto(
            Guid.NewGuid(), 0, [], [], [],
            [new MeterCaptureLineDto(
                FuelTrack.Domain.Enums.MeterReadingSubjectType.GeneratorEnergyProduced,
                fixture.GeneratorId, null, FuelTrack.Domain.Enums.MeterReadingKind.DailyClosing,
                DateTime.UtcNow.AddMinutes(-1), [], 10m, 1m, false, null, Guid.NewGuid())],
            IsOfflineQueue: true);

        var result = await service.SubmitAsync(dto, fixture.UserId);

        Assert.False(result.IsSuccess);
        Assert.Contains("GENERATOR_DAILY_TANK_READING_REQUIRED", result.Error!);
    }

    [Fact]
    public async Task SubmitAsync_CommercialDailyClosingWithDailyTankAndGenerator_AcceptsAllFourLines()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var tankAttachment = new Attachment { StorageKey = "tank.jpg", OriginalFileName = "tank.jpg", ContentType = "image/jpeg", ByteSize = 5, Sha256 = "b", CreatedBy = fixture.UserId, UpdatedBy = fixture.UserId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var dailyTank = new FuelTank
        {
            SubStationId = fixture.SiteId,
            FuelLookupId = 1,
            Name = "PER-01 Tank",
            Code = "DT-G-1",
            CapacityLiters = 1000,
            TankRole = FuelTrack.Domain.Enums.TankRole.Daily,
            GeneratorId = fixture.GeneratorId,
            CalibrationMode = FuelTrack.Domain.Enums.TankCalibrationMode.LitresPerCm,
            LitresPerCm = 10m,
            IsActive = true,
        };
        db.AddRange(tankAttachment, dailyTank);
        await db.SaveChangesAsync();

        var commercial = new Mock<ICommercialStationModeService>();
        commercial.Setup(x => x.IsCommercialModeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        commercial.Setup(x => x.GetScopeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommercialStationScope(1, 10, fixture.SiteId));
        var service = new OperationalCaptureService(db, new SiteScope(), new CurrentUser(), new IdempotencyService(db), Mock.Of<IFuelLoadSafetyService>(), commercial.Object);
        var capturedAt = DateTime.UtcNow.AddMinutes(-1);
        var dto = new SubmitOperationalCaptureDto(
            Guid.NewGuid(),
            0,
            [new GeneratorCaptureLineDto(fixture.GeneratorId, capturedAt, [fixture.AttachmentId], false, null, null, null, null, null, null, null, null, null, null, null, Guid.NewGuid())],
            [new TankLevelCaptureLineDto(dailyTank.Id, capturedAt, [tankAttachment.Id], 25m, Guid.NewGuid())],
            [],
            [
                new MeterCaptureLineDto(FuelTrack.Domain.Enums.MeterReadingSubjectType.GeneratorEnergyProduced, fixture.GeneratorId, null, FuelTrack.Domain.Enums.MeterReadingKind.DailyClosing, capturedAt, [fixture.AttachmentId], 7500m, 1m, false, null, Guid.NewGuid()),
                new MeterCaptureLineDto(FuelTrack.Domain.Enums.MeterReadingSubjectType.GeneratorRunningHours, fixture.GeneratorId, null, FuelTrack.Domain.Enums.MeterReadingKind.DailyClosing, capturedAt, [fixture.AttachmentId], 224m, 1m, false, null, Guid.NewGuid()),
            ],
            IsOfflineQueue: false);

        var result = await service.SubmitAsync(dto, fixture.UserId);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(1, result.Value!.GeneratorReadingCount);
        Assert.Equal(1, result.Value.TankLevelReadingCount);
        Assert.Equal(2, result.Value.MeterReadingCount);
        Assert.DoesNotContain(result.Value.Lines!, l => l.Outcome == "rejected");
    }

    [Fact]
    public async Task GetPreviousReadingsAsync_ReturnsOnlyTheSiteCounterHistory()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var submission = new OperationalSubmission
        {
            SubStationId = fixture.SiteId, ClientRequestId = Guid.NewGuid(), ReceivedAtUtc = DateTime.UtcNow,
            Status = FuelTrack.Domain.Enums.OperationalReadingStatus.Approved,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, CreatedBy = fixture.UserId, UpdatedBy = fixture.UserId,
        };
        db.OperationalSubmissions.Add(submission);
        await db.SaveChangesAsync();
        db.MeterReadings.AddRange(
            new MeterReading
            {
                OperationalSubmissionId = submission.Id, ClientLineId = Guid.NewGuid(),
                SubjectType = FuelTrack.Domain.Enums.MeterReadingSubjectType.GeneratorEnergyProduced, SubjectId = fixture.GeneratorId,
                Kind = FuelTrack.Domain.Enums.MeterReadingKind.Periodic, BusinessDate = DateOnly.FromDateTime(DateTime.UtcNow),
                CapturedAtUtc = DateTime.UtcNow.AddMinutes(-10), ReceivedAtUtc = DateTime.UtcNow.AddMinutes(-10),
                Status = FuelTrack.Domain.Enums.OperationalReadingStatus.Recorded, RawValue = 100m, MultiplierSnapshot = 1m,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, CreatedBy = fixture.UserId, UpdatedBy = fixture.UserId,
            },
            new MeterReading
            {
                OperationalSubmissionId = submission.Id, ClientLineId = Guid.NewGuid(),
                SubjectType = FuelTrack.Domain.Enums.MeterReadingSubjectType.GeneratorEnergyProduced, SubjectId = fixture.GeneratorId,
                Kind = FuelTrack.Domain.Enums.MeterReadingKind.DailyClosing, BusinessDate = DateOnly.FromDateTime(DateTime.UtcNow),
                CapturedAtUtc = DateTime.UtcNow.AddMinutes(-5), ReceivedAtUtc = DateTime.UtcNow.AddMinutes(-5),
                Status = FuelTrack.Domain.Enums.OperationalReadingStatus.Approved, RawValue = 120m, MultiplierSnapshot = 1m,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, CreatedBy = fixture.UserId, UpdatedBy = fixture.UserId,
            });
        await db.SaveChangesAsync();

        var result = await CreateService(db).GetPreviousReadingsAsync(fixture.SiteId, fixture.UserId);

        Assert.True(result.IsSuccess);
        var energy = Assert.Single(result.Value!.Readings, x => x.SubjectType == FuelTrack.Domain.Enums.MeterReadingSubjectType.GeneratorEnergyProduced && x.SubjectId == fixture.GeneratorId);
        Assert.Equal(120m, energy.LatestAny!.RawValue);
        Assert.Equal(120m, energy.LatestOfficialDailyClosing!.RawValue);
    }

    [Fact]
    public async Task GetPreviousReadingsAsync_HidesSiteOutsideCallerScope()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var service = new OperationalCaptureService(db, new SiteScope(false), new CurrentUser(), new IdempotencyService(db), Mock.Of<IFuelLoadSafetyService>());

        var result = await service.GetPreviousReadingsAsync(fixture.SiteId, fixture.UserId);

        Assert.False(result.IsSuccess);
        Assert.Equal(404, result.StatusCode);
    }

    [Fact]
    public async Task SubmitAsync_TransferInFromParentMainTank_Succeeds()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var mainTank = new FuelTank
        {
            SubStationId = fixture.SiteId, FuelLookupId = 1, Name = "Main 1", Code = "MT-1",
            CapacityLiters = 5000, TankRole = FuelTrack.Domain.Enums.TankRole.Main,
            CalibrationMode = FuelTrack.Domain.Enums.TankCalibrationMode.LitresPerCm, LitresPerCm = 10m, IsActive = true,
        };
        db.FuelTanks.Add(mainTank);
        await db.SaveChangesAsync();

        var dailyTank = new FuelTank
        {
            SubStationId = fixture.SiteId, FuelLookupId = 1, Name = "Daily 1", Code = "DT-1",
            CapacityLiters = 1000, TankRole = FuelTrack.Domain.Enums.TankRole.Daily,
            ParentTankId = mainTank.Id,
            CalibrationMode = FuelTrack.Domain.Enums.TankCalibrationMode.LitresPerCm, LitresPerCm = 10m, IsActive = true,
        };
        db.FuelTanks.Add(dailyTank);
        await db.SaveChangesAsync();

        var outLineId = Guid.NewGuid();
        var inLineId = Guid.NewGuid();
        var now = DateTime.UtcNow.AddMinutes(-2);
        var dto = new SubmitOperationalCaptureDto(
            Guid.NewGuid(), fixture.SiteId, [],
            [
                new TankLevelCaptureLineDto(mainTank.Id, now, [fixture.AttachmentId], 90m, outLineId, FuelTrack.Domain.Enums.TankEventType.TransferOut, inLineId, 100m, [fixture.AttachmentId]),
                new TankLevelCaptureLineDto(dailyTank.Id, now, [fixture.AttachmentId], 30m, inLineId, FuelTrack.Domain.Enums.TankEventType.TransferIn, outLineId, 20m, [fixture.AttachmentId]),
            ],
            [], []);

        var result = await CreateService(db).SubmitAsync(dto, fixture.UserId);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Value!.TankLevelReadingCount);
    }

    [Fact]
    public async Task SubmitAsync_TransferInFromWrongMainTank_RejectsTransfer()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var parentMain = new FuelTank
        {
            SubStationId = fixture.SiteId, FuelLookupId = 1, Name = "Parent Main", Code = "MT-1",
            CapacityLiters = 5000, TankRole = FuelTrack.Domain.Enums.TankRole.Main,
            CalibrationMode = FuelTrack.Domain.Enums.TankCalibrationMode.LitresPerCm, LitresPerCm = 10m, IsActive = true,
        };
        var otherMain = new FuelTank
        {
            SubStationId = fixture.SiteId, FuelLookupId = 1, Name = "Other Main", Code = "MT-2",
            CapacityLiters = 5000, TankRole = FuelTrack.Domain.Enums.TankRole.Main,
            CalibrationMode = FuelTrack.Domain.Enums.TankCalibrationMode.LitresPerCm, LitresPerCm = 10m, IsActive = true,
        };
        db.FuelTanks.AddRange(parentMain, otherMain);
        await db.SaveChangesAsync();

        var dailyTank = new FuelTank
        {
            SubStationId = fixture.SiteId, FuelLookupId = 1, Name = "Daily 1", Code = "DT-1",
            CapacityLiters = 1000, TankRole = FuelTrack.Domain.Enums.TankRole.Daily,
            ParentTankId = parentMain.Id,
            CalibrationMode = FuelTrack.Domain.Enums.TankCalibrationMode.LitresPerCm, LitresPerCm = 10m, IsActive = true,
        };
        db.FuelTanks.Add(dailyTank);
        await db.SaveChangesAsync();

        var outLineId = Guid.NewGuid();
        var inLineId = Guid.NewGuid();
        var now = DateTime.UtcNow.AddMinutes(-2);
        var dto = new SubmitOperationalCaptureDto(
            Guid.NewGuid(), fixture.SiteId, [],
            [
                new TankLevelCaptureLineDto(otherMain.Id, now, [fixture.AttachmentId], 90m, outLineId, FuelTrack.Domain.Enums.TankEventType.TransferOut, inLineId, 100m, [fixture.AttachmentId]),
                new TankLevelCaptureLineDto(dailyTank.Id, now, [fixture.AttachmentId], 30m, inLineId, FuelTrack.Domain.Enums.TankEventType.TransferIn, outLineId, 20m, [fixture.AttachmentId]),
            ],
            [], []);

        var result = await CreateService(db).SubmitAsync(dto, fixture.UserId);

        Assert.True(result.IsSuccess);
        Assert.Equal(0, result.Value!.TankLevelReadingCount);
        Assert.Contains(result.Value.Lines!, x => x.Outcome == "rejected" && x.Reason!.Contains("daily tank of the outgoing main tank", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SubmitAsync_TransferInToUnparentedDailyTank_RejectsTransfer()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var mainTank = new FuelTank
        {
            SubStationId = fixture.SiteId, FuelLookupId = 1, Name = "Main 1", Code = "MT-1",
            CapacityLiters = 5000, TankRole = FuelTrack.Domain.Enums.TankRole.Main,
            CalibrationMode = FuelTrack.Domain.Enums.TankCalibrationMode.LitresPerCm, LitresPerCm = 10m, IsActive = true,
        };
        var dailyTank = new FuelTank
        {
            SubStationId = fixture.SiteId, FuelLookupId = 1, Name = "Unparented Daily", Code = "DT-U",
            CapacityLiters = 1000, TankRole = FuelTrack.Domain.Enums.TankRole.Daily,
            ParentTankId = null,
            CalibrationMode = FuelTrack.Domain.Enums.TankCalibrationMode.LitresPerCm, LitresPerCm = 10m, IsActive = true,
        };
        db.FuelTanks.AddRange(mainTank, dailyTank);
        await db.SaveChangesAsync();

        var outLineId = Guid.NewGuid();
        var inLineId = Guid.NewGuid();
        var now = DateTime.UtcNow.AddMinutes(-2);
        var dto = new SubmitOperationalCaptureDto(
            Guid.NewGuid(), fixture.SiteId, [],
            [
                new TankLevelCaptureLineDto(mainTank.Id, now, [fixture.AttachmentId], 90m, outLineId, FuelTrack.Domain.Enums.TankEventType.TransferOut, inLineId, 100m, [fixture.AttachmentId]),
                new TankLevelCaptureLineDto(dailyTank.Id, now, [fixture.AttachmentId], 30m, inLineId, FuelTrack.Domain.Enums.TankEventType.TransferIn, outLineId, 20m, [fixture.AttachmentId]),
            ],
            [], []);

        var result = await CreateService(db).SubmitAsync(dto, fixture.UserId);

        Assert.True(result.IsSuccess);
        Assert.Equal(0, result.Value!.TankLevelReadingCount);
        Assert.Contains(result.Value.Lines!, x => x.Outcome == "rejected" && x.Reason!.Contains("daily tank of the outgoing main tank", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SubmitAsync_RejectsOutOfRangeTankLevel_AndPreservesComputedLitresSnapshotAcrossCalibrationEdits()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var linearTank = new FuelTank
        {
            SubStationId = fixture.SiteId, FuelLookupId = 1, Name = "Linear Daily", Code = "DT-L",
            CapacityLiters = 1000, TankRole = FuelTrack.Domain.Enums.TankRole.Daily, GeneratorId = fixture.GeneratorId,
            CalibrationMode = FuelTrack.Domain.Enums.TankCalibrationMode.LitresPerCm, LitresPerCm = 10m, IsActive = true,
        };
        var geometryTank = new FuelTank
        {
            SubStationId = fixture.SiteId, FuelLookupId = 1, Name = "Geometry Daily", Code = "DT-G",
            CapacityLiters = 10000, TankRole = FuelTrack.Domain.Enums.TankRole.Daily,
            CalibrationMode = FuelTrack.Domain.Enums.TankCalibrationMode.Geometry,
            DiameterCm = 200m, ConeHeightCm = 50m, CylinderHeightCm = 150m, MultiplicationFactor = 1m, IsActive = true,
        };
        db.FuelTanks.AddRange(linearTank, geometryTank);
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var capturedAt = DateTime.UtcNow.AddMinutes(-5);

        // Out-of-range rejected for LitresPerCm (> 100 cm) and Geometry (> 200 cm)
        var overLinear = new SubmitOperationalCaptureDto(
            Guid.NewGuid(), fixture.SiteId, [],
            [new TankLevelCaptureLineDto(linearTank.Id, capturedAt, [fixture.AttachmentId], 101m, Guid.NewGuid())],
            [], []);
        var overLinearRes = await service.SubmitAsync(overLinear, fixture.UserId);
        Assert.True(overLinearRes.IsSuccess);
        Assert.Contains(overLinearRes.Value!.Lines!, l => l.Outcome == "rejected" && l.Reason!.Contains("between 0 and 100", StringComparison.OrdinalIgnoreCase));

        var overGeom = new SubmitOperationalCaptureDto(
            Guid.NewGuid(), fixture.SiteId, [],
            [new TankLevelCaptureLineDto(geometryTank.Id, capturedAt, [fixture.AttachmentId], 201m, Guid.NewGuid())],
            [], []);
        var overGeomRes = await service.SubmitAsync(overGeom, fixture.UserId);
        Assert.True(overGeomRes.IsSuccess);
        Assert.Contains(overGeomRes.Value!.Lines!, l => l.Outcome == "rejected" && l.Reason!.Contains("between 0 and 200", StringComparison.OrdinalIgnoreCase));

        // Valid submit stores ComputedLitres snapshot; subsequent calibration edit does not alter stored reading
        var validDto = new SubmitOperationalCaptureDto(
            Guid.NewGuid(), fixture.SiteId, [],
            [new TankLevelCaptureLineDto(linearTank.Id, capturedAt, [fixture.AttachmentId], 42m, Guid.NewGuid())],
            [], []);
        var validRes = await service.SubmitAsync(validDto, fixture.UserId);
        Assert.True(validRes.IsSuccess);
        Assert.Equal(1, validRes.Value!.TankLevelReadingCount);

        linearTank.LitresPerCm = 20m;
        await db.SaveChangesAsync();

        var saved = await db.TankLevelReadings.SingleAsync();
        Assert.Equal(42m, saved.LiquidLevelCm);
        Assert.Equal(420m, saved.ComputedLitres);

        var prev = await service.GetPreviousReadingsAsync(fixture.SiteId, fixture.UserId);
        Assert.True(prev.IsSuccess);
        var prevTank = Assert.Single(prev.Value!.TankReadings!);
        Assert.Equal(42m, prevTank.LiquidLevelCm);
        Assert.Equal(420m, prevTank.ComputedLitres);

        var history = await service.GetMyHistoryAsync(fixture.UserId);
        var historyItem = Assert.Single(history);
        var historyTank = Assert.Single(historyItem.TankReadings!);
        Assert.Equal(42m, historyTank.LiquidLevelCm);
        Assert.Equal(420m, historyTank.ComputedLitres);
        Assert.Equal("Linear Daily", historyTank.FuelTankName);
    }

    [Fact]
    public async Task SubmitAsync_PendingDailyClosingBlocksSameDateUntilRejected_AllowsOtherDatesAndHourly()
    {
        await using var db = CreateDatabase();
        var fixture = await SeedAsync(db);
        var tankAttachment = new Attachment { StorageKey = "tank-lock.jpg", OriginalFileName = "tank-lock.jpg", ContentType = "image/jpeg", ByteSize = 5, Sha256 = "c", CreatedBy = fixture.UserId, UpdatedBy = fixture.UserId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var dailyTank = new FuelTank
        {
            SubStationId = fixture.SiteId,
            FuelLookupId = 1,
            Name = "PER-01 Tank",
            Code = "DT-G-LOCK",
            CapacityLiters = 1000,
            TankRole = FuelTrack.Domain.Enums.TankRole.Daily,
            GeneratorId = fixture.GeneratorId,
            CalibrationMode = FuelTrack.Domain.Enums.TankCalibrationMode.LitresPerCm,
            LitresPerCm = 10m,
            IsActive = true,
        };
        db.AddRange(tankAttachment, dailyTank);
        await db.SaveChangesAsync();

        var commercial = new Mock<ICommercialStationModeService>();
        commercial.Setup(x => x.IsCommercialModeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        commercial.Setup(x => x.GetScopeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommercialStationScope(1, 10, fixture.SiteId));
        var service = new OperationalCaptureService(db, new SiteScope(), new CurrentUser(), new IdempotencyService(db), Mock.Of<IFuelLoadSafetyService>(), commercial.Object);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var otherDay = today.AddDays(-1);

        SubmitOperationalCaptureDto CreateDailyDto(DateTime capturedAt, DateOnly businessDate) => new(
            Guid.NewGuid(),
            fixture.SiteId,
            [new GeneratorCaptureLineDto(fixture.GeneratorId, capturedAt, [fixture.AttachmentId], false, null, null, null, null, null, null, null, null, null, null, null, Guid.NewGuid())],
            [new TankLevelCaptureLineDto(dailyTank.Id, capturedAt, [tankAttachment.Id], 25m, Guid.NewGuid())],
            [],
            [
                new MeterCaptureLineDto(FuelTrack.Domain.Enums.MeterReadingSubjectType.GeneratorEnergyProduced, fixture.GeneratorId, null, FuelTrack.Domain.Enums.MeterReadingKind.DailyClosing, capturedAt, [fixture.AttachmentId], 7500m, 1m, false, null, Guid.NewGuid(), businessDate),
                new MeterCaptureLineDto(FuelTrack.Domain.Enums.MeterReadingSubjectType.GeneratorRunningHours, fixture.GeneratorId, null, FuelTrack.Domain.Enums.MeterReadingKind.DailyClosing, capturedAt, [fixture.AttachmentId], 224m, 1m, false, null, Guid.NewGuid(), businessDate),
            ]);

        var t1 = DateTime.UtcNow.AddMinutes(-15);
        var first = await service.SubmitAsync(CreateDailyDto(t1, today), fixture.UserId);
        Assert.True(first.IsSuccess, first.Error);

        var prev = await service.GetPreviousReadingsAsync(fixture.SiteId, fixture.UserId);
        Assert.True(prev.IsSuccess);
        Assert.Contains(prev.Value!.DailyClosingStatuses!, s =>
            s.SubjectId == fixture.GeneratorId &&
            s.BusinessDate == today &&
            s.Status == FuelTrack.Domain.Enums.OperationalReadingStatus.Pending);

        // Same subject + same business date is blocked while Pending.
        var duplicateSameDay = await service.SubmitAsync(CreateDailyDto(t1.AddMinutes(2), today), fixture.UserId);
        Assert.False(duplicateSameDay.IsSuccess);
        Assert.StartsWith($"DAILY_CLOSING_PENDING_APPROVAL:{today:yyyy-MM-dd}", duplicateSameDay.Error);

        // Hourly (Periodic) reading on the same generator and day is NEVER blocked.
        var hourlyDto = CreateGeneratorCapture(fixture, t1.AddMinutes(3)) with
        {
            MeterReadings =
            [
                new MeterCaptureLineDto(FuelTrack.Domain.Enums.MeterReadingSubjectType.GeneratorEnergyProduced, fixture.GeneratorId, null, FuelTrack.Domain.Enums.MeterReadingKind.Periodic, t1.AddMinutes(3), [fixture.AttachmentId], 7505m, 1m, false, null, Guid.NewGuid()),
            ]
        };
        var hourlyResult = await service.SubmitAsync(hourlyDto, fixture.UserId);
        Assert.True(hourlyResult.IsSuccess, hourlyResult.Error);

        // Different business date is allowed even while today's daily closing is pending.
        var otherDayResult = await service.SubmitAsync(CreateDailyDto(t1.AddMinutes(4), otherDay), fixture.UserId);
        Assert.True(otherDayResult.IsSuccess, otherDayResult.Error);

        // Rejecting today's daily closing unlocks re-entry for today.
        var todayPendingRows = await db.MeterReadings
            .Where(x => x.Kind == FuelTrack.Domain.Enums.MeterReadingKind.DailyClosing && x.BusinessDate == today)
            .ToListAsync();
        foreach (var row in todayPendingRows)
            row.Status = FuelTrack.Domain.Enums.OperationalReadingStatus.Rejected;
        await db.SaveChangesAsync();

        var resubmitSameDay = await service.SubmitAsync(CreateDailyDto(t1.AddMinutes(6), today), fixture.UserId);
        Assert.True(resubmitSameDay.IsSuccess, resubmitSameDay.Error);

        // Approving locks the business date with DAILY_CLOSING_ALREADY_APPROVED.
        var todayNewRows = await db.MeterReadings
            .Where(x => x.Kind == FuelTrack.Domain.Enums.MeterReadingKind.DailyClosing && x.BusinessDate == today && x.Status == FuelTrack.Domain.Enums.OperationalReadingStatus.Pending)
            .ToListAsync();
        foreach (var row in todayNewRows)
            row.Status = FuelTrack.Domain.Enums.OperationalReadingStatus.Approved;
        await db.SaveChangesAsync();

        var approvedDuplicate = await service.SubmitAsync(CreateDailyDto(t1.AddMinutes(8), today), fixture.UserId);
        Assert.False(approvedDuplicate.IsSuccess);
        Assert.StartsWith($"DAILY_CLOSING_ALREADY_APPROVED:{today:yyyy-MM-dd}", approvedDuplicate.Error);
    }

    private static OperationalCaptureService CreateService(FuelTrackDbContext db) =>
        new(db, new SiteScope(), new CurrentUser(), new IdempotencyService(db), Mock.Of<IFuelLoadSafetyService>());

    private static async Task<(int UserId, int SiteId, int GeneratorId, int AttachmentId)> SeedAsync(FuelTrackDbContext db)
    {
        const int userId = 41;
        var station = new Station { Id = 10, BranchId = 1, Name = "Station", Code = "ST", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var site = new SubStation { Id = 20, StationId = station.Id, Name = "Site", Code = "SITE", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var generator = new Generator { Id = 30, SubStationId = site.Id, Name = "Generator", SerialNumber = "G-1", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        var attachment = new Attachment { StorageKey = "test.jpg", OriginalFileName = "test.jpg", ContentType = "image/jpeg", ByteSize = 5, Sha256 = "a", CreatedBy = userId, UpdatedBy = userId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.AddRange(station, site, generator, attachment);
        await db.SaveChangesAsync();
        return (userId, site.Id, generator.Id, attachment.Id);
    }

    private static SubmitOperationalCaptureDto CreateGeneratorCapture((int UserId, int SiteId, int GeneratorId, int AttachmentId) fixture, DateTime capturedAt) => new(
        Guid.NewGuid(), fixture.SiteId,
        [new GeneratorCaptureLineDto(fixture.GeneratorId, capturedAt, [fixture.AttachmentId], true, 400m, 1m, 80m, 2m, 90m, 100m, null, null, null, null, null, Guid.NewGuid())], [], [], []);

    private static FuelTrackDbContext CreateDatabase()
    {
        var options = new DbContextOptionsBuilder<FuelTrackDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var db = new FuelTrackDbContext(options);
        db.Database.EnsureCreated();
        return db;
    }

    private sealed class SiteScope(bool allowsSite = true) : IUserScopeFilterService
    {
        public Task<List<int>> GetAccessibleSubStationIdsAsync(int userId) => Task.FromResult(new List<int> { 20 });
        public Task<List<int>> GetAccessibleStationIdsAsync(int userId) => Task.FromResult(new List<int> { 10 });
        public Task<List<int>> GetAccessibleBranchIdsAsync(int userId) => Task.FromResult(new List<int> { 1 });
        public Task<List<int>> GetAccessibleMeterIdsAsync(int userId) => Task.FromResult(new List<int>());
        public Task<List<int>> GetUserIdsWithAccessToSubStationAsync(int subStationId) => Task.FromResult(new List<int>());
        public Task<bool> HasAccessToSubStationAsync(int userId, int subStationId) => Task.FromResult(allowsSite && subStationId == 20);
        public Task<bool> HasFullAccessToStationAsync(int userId, int stationId) => Task.FromResult(stationId == 10);
    }

    private sealed class CurrentUser : ICurrentUserService
    {
        public int? UserId => 41; public string? UserName => "operator"; public bool IsAuthenticated => true;
        public bool IsAdmin => false; public bool IsSystemOwner => false; public bool HasAnyAdminRole => false;
    }
}
