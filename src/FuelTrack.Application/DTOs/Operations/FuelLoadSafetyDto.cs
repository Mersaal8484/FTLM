using FuelTrack.Domain.Enums;

namespace FuelTrack.Application.DTOs.Operations;

public sealed record FuelConsumptionReportDto(
    int GeneratorId, DateTime FromUtc, DateTime ToUtc, decimal ConsumptionLitres,
    decimal RefillLitres, decimal? ProducedKwh, decimal? KwhPerL,
    IReadOnlyList<string> Warnings);

public sealed record FuelReconciliationLineDto(
    int TankId, string TankName, decimal TransferOutLitres, decimal TransferInLitres,
    decimal ReceiptLitres, decimal MeasuredIncreaseLitres, decimal DifferenceLitres,
    IReadOnlyList<string> Warnings);

public sealed record FuelReconciliationReportDto(
    int SubStationId, DateTime FromUtc, DateTime ToUtc,
    decimal TotalMainTransferOutLitres,
    decimal TotalDailyTransferInLitres,
    decimal TotalGeneratorConsumptionLitres,
    decimal VarianceLitres,
    bool ThresholdFlagged,
    IReadOnlyList<FuelReconciliationLineDto> Lines);

public sealed record OverloadEventDto(
    int Id, int GeneratorId, string GeneratorName, int TriggerReadingId,
    DateTime StartedAtUtc, DateTime? ResolvedAtUtc, decimal PeakPercent);

public sealed record GeneratorOperatingLimitDto(
    int Id, int GeneratorId, GeneratorOperatingParameter Parameter,
    decimal? Minimum, decimal? Maximum);

public sealed record SaveGeneratorOperatingLimitDto(
    GeneratorOperatingParameter Parameter, decimal? Minimum, decimal? Maximum);

public sealed record OperationalTrendPointDto(
    DateTime CapturedAtUtc,
    decimal? ActiveLoadKw,
    decimal? ApparentLoadKva,
    decimal? PowerFactor,
    decimal? FrequencyHz,
    decimal? LineVoltageVolts,
    decimal? CurrentAmps,
    decimal? OilPressure,
    decimal? WaterTemperatureCelsius,
    decimal? OilTemperatureCelsius,
    decimal? PeakLoadKw,
    bool IsEstimated,
    IReadOnlyList<string> Markers,
    IReadOnlyList<int>? PhotoAttachmentIds = null);

public sealed record HourlyProductionPointDto(
    DateTime SlotStartUtc,
    decimal? Kwh,
    bool IsEstimated);

public sealed record OperationalDailyLogDto(
    int GeneratorId,
    DateOnly BusinessDate,
    IReadOnlyList<OperationalTrendPointDto> Rows,
    IReadOnlyList<HourlyProductionPointDto> HourlyProduction);

public sealed record DailyGeneratorFuelConsumptionDto(
    int GeneratorId,
    string GeneratorName,
    int? DailyTankId,
    string? DailyTankName,
    DateOnly BusinessDate,
    decimal OpeningBalanceLitres,
    decimal InboundRefillsLitres,
    decimal ClosingBalanceLitres,
    decimal ConsumptionLitres,
    decimal? ProducedKwh,
    decimal? KwhPerLiter,
    IReadOnlyList<string> Warnings);
