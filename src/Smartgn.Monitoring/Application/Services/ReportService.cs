using Com.Ventrax.Monitoring.Application.Dtos;
using Com.Ventrax.Monitoring.Application.Exceptions;
using Com.Ventrax.Monitoring.Application.Interfaces;
using Com.Ventrax.Monitoring.Domain.Aggregates;
using Com.Ventrax.Monitoring.Domain.Entities;
using Com.Ventrax.Monitoring.Domain.Services;
using Microsoft.Extensions.Options;

namespace Com.Ventrax.Monitoring.Application.Services;

// Report Service: reportes consolidados de consumo y gasto (US18, función Pro).
public class ReportService
{
    private const string ReportCacheKind = "report-v3";

    private readonly IMonitoringRepository _repository;
    private readonly ITelemetryGrpcClient _telemetryClient;
    private readonly IPaymentsGrpcClient _billingClient;
    private readonly MeterAccessGuard _guard;
    private readonly ConsumptionAggregationService _aggregation;
    private readonly IAnalyticsCache _cache;
    private readonly CacheOptions _cacheOptions;
    private readonly TimeProvider _clock;

    // Inyección de dependencias
    public ReportService(
        IMonitoringRepository repository,
        ITelemetryGrpcClient telemetryClient,
        IPaymentsGrpcClient billingClient,
        MeterAccessGuard guard,
        ConsumptionAggregationService aggregation,
        IAnalyticsCache cache,
        IOptions<CacheOptions> cacheOptions,
        TimeProvider clock)
    {
        _repository = repository;
        _telemetryClient = telemetryClient;
        _billingClient = billingClient;
        _guard = guard;
        _aggregation = aggregation;
        _cache = cache;
        _cacheOptions = cacheOptions.Value;
        _clock = clock;
    }

    public async Task<CachedResult<ConsumptionReportDto>> GenerateReportAsync(
        Guid accountId,
        IEnumerable<Guid> meterIds,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow();
        var meters = AnalyticsQueryRules.ValidateMeters(meterIds);
        AnalyticsQueryRules.ValidateReportPeriod(from, to, now);

        // 1. Permisos por medidor (IAM) y beneficio Pro (Payments gRPC).
        //    Van ANTES de la caché: la autorización nunca depende solo de Redis.
        //    Si Payments no responde, el cliente lanza DependencyUnavailableException (503): no se asume Free.
        var principalId = await _guard.ResolveAuthorizedPrincipalAsync(accountId, meters, MeterFunctions.UseReports, ct);
        if (!await _billingClient.HasProEntitlementAsync(principalId, ct))
        {
            throw new ProSubscriptionRequiredException();
        }

        // 2. Cache-Aside: buscar primero en Redis
        var cacheKey = AnalyticsCacheKey.For($"{ReportCacheKind}-{principalId}", accountId, meters, from, to);
        var cached = await _cache.GetAsync<ConsumptionReportDto>(cacheKey, ct);
        if (cached is not null)
        {
            return new CachedResult<ConsumptionReportDto>(cached, FromCache: true);
        }

        var report = new ConsumptionReport(accountId);
        var history = await _telemetryClient.GetConsumptionHistoryAsync(principalId, meters, from, to, ct);
        if (from < history.AvailableFrom)
        {
            if (from < now.AddDays(-30))
            {
                throw new ArgumentException(
                    $"Historical coverage for this period starts at {history.AvailableFrom:u}.");
            }

            // During migration the existing raw query serves dates still in detail retention.
            var readings = await _telemetryClient.GetReadingsBatchAsync(principalId, meters, from, to, ct);
            foreach (var row in _aggregation.Aggregate(meters, readings, from, to))
            {
                report.AddRow(new ReportLine(row.MeterId, row.VolumeM3, row.EstimatedCost));
            }
        }
        else
        {
            if (history.Meters.Any(meter => !meter.Complete))
            {
                throw new ArgumentException(
                    "Complete data is unavailable for the requested period. For archived dates, try UTC-hour boundaries.");
            }

            var volumes = history.Meters.ToDictionary(meter => meter.MeterId, meter => meter.VolumeM3);
            foreach (var meter in meters)
            {
                var volume = volumes.GetValueOrDefault(meter);
                var cost = ExpenseEstimator.Cost(volume, _aggregation.Tariff.PricePerM3);
                report.AddRow(new ReportLine(meter, volume, cost));
            }
        }
        report.MarkAsGenerated();

        // 4. Persistir el reporte en PostgreSQL (fuente de verdad)
        await _repository.SaveReportAsync(report);

        // 5. Guardar en Redis con TTL según el periodo
        var dto = ConsumptionReportDto.FromDomain(report, from, to, _aggregation.Tariff.Currency);
        await _cache.SetAsync(cacheKey, dto, CacheTtl.For(to, now, _cacheOptions), ct);

        return new CachedResult<ConsumptionReportDto>(dto, FromCache: false);
    }
}
