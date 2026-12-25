using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using OpenTelemetry.Resources;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace PayFlow.Infrastructure;

public static class Telemetry
{
    public static readonly ActivitySource Source = new("PayFlow");
    static readonly Meter Meter = new("PayFlow");
    public static readonly Counter<long> Duplicates = Meter.CreateCounter<long>("payflow_duplicates");
    public static readonly Counter<long> Outcomes = Meter.CreateCounter<long>("payflow_outcomes");
    public static readonly Histogram<double> Finality = Meter.CreateHistogram<double>("payflow_final_seconds");
    public static void Register(this WebApplicationBuilder builder, string service)
    {
        builder.Services.AddOpenTelemetry().ConfigureResource(r => r.AddService(service))
            .WithTracing(t =>
            {
                t.AddSource("PayFlow").AddAspNetCoreInstrumentation().AddHttpClientInstrumentation();
                if (Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT") != null) t.AddOtlpExporter();
            }).WithMetrics(m => m.AddAspNetCoreInstrumentation().AddMeter("PayFlow").AddPrometheusExporter());
    }
}
