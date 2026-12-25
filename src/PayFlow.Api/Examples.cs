using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using System.Text.Json.Nodes;

internal sealed class Examples : IOpenApiOperationTransformer
{
    private const string Id = "018fa215-1011-7000-8000-000000000001";
    private static OpenApiParameter Header(string name, string example) => new()
    {
        Name = name,
        In = ParameterLocation.Header,
        Required = true,
        Example = JsonValue.Create(example),
        Schema = new OpenApiSchema { Type = JsonSchemaType.String }
    };
    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken ct)
    {
        string path = context.Description.RelativePath ?? "";
        bool hook = path.StartsWith("webhooks/");
        if (!hook && !path.StartsWith("api/v1/")) return Task.CompletedTask;
        bool post = context.Description.HttpMethod == "POST";
        operation.Parameters ??= [];
        if (post && !hook) operation.Parameters.Add(Header("Idempotency-Key", "demo-payment-0001"));
        if (hook)
        {
            operation.Parameters.Add(Header("X-Signature", "hex-encoded-HMAC"));
            operation.Parameters.Add(Header("X-Timestamp", "1790000000"));
        }
        operation.Description = hook ? "Signed raw JSON. Duplicate events are acknowledged after durable storage." :
            post ? "Use the required bearer scope. A matching retry returns the original receipt and Location." : "Read the current state in the authenticated merchant scope.";
        operation.Responses ??= new();
        if (post) operation.Responses.Remove("200");
        string ok = hook ? "204" : post ? "202" : "200";
        object example = path switch
        {
            "api/v1/payments" when post => new { paymentId = Id, orderId = "ORD-1001", status = "Pending" },
            "api/v1/payments" => new { items = Array.Empty<object>(), nextCursor = (string?)null },
            _ when path.EndsWith("/timeline") => new[] { new { type = "PaymentSucceeded", reason = "Succeeded", time = "2026-01-02T10:00:00Z", correlationId = Id } },
            _ when path.EndsWith("/refunds") => new { paymentId = Id, refundId = "018fa215-1011-7000-8000-000000000002", status = "Pending" },
            _ when path.Contains("/refunds/") => new { paymentId = Id, refundId = "018fa215-1011-7000-8000-000000000002", amountMinor = 2500, status = "Succeeded" },
            _ when path.Contains("/payments/") => new { paymentId = Id, orderId = "ORD-1001", status = "Succeeded", amountMinor = 12500, capturedMinor = 12500, refundedMinor = 2500, reservedMinor = 0, availableToRefundMinor = 10000, currency = "AED", refundStatus = "Partial" },
            _ when path.Contains("reconciliation") && post => new { runId = Id },
            _ when path.Contains("reconciliation") => new { run = new { id = Id, complete = true, lines = 2 }, issues = Array.Empty<object>() },
            _ when path.Contains("settlements") && post => new { batchId = Id },
            _ when path.Contains("settlements") => new { batch = new { id = Id, status = "Finalized", net = 10000 }, items = new[] { new { operation = Id, signed_minor = 10000 } } },
            _ when path.Contains("health") => new { open = 0, accounts = Array.Empty<object>(), queue = Array.Empty<object>() },
            _ when path.Contains("overview") => new[] { new { currency = "AED", payments = 1, captured = "12500", refunded = "2500", success = 100 } },
            _ when path.Contains("finance") => new { batches = Array.Empty<object>(), exceptions = Array.Empty<object>() },
            _ => new { auditId = Id }
        };
        operation.Responses[ok] = new OpenApiResponse
        {
            Description = hook ? "Stored" : post ? "Accepted" : "Current state",
            Content = hook ? null : new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Example = System.Text.Json.JsonSerializer.SerializeToNode(example) } }
        };
        foreach ((int status, string code) in new[] { (400, "invalid_input"), (401, "unauthorized"), (403, "insufficient_scope"), (404, "not_found"), (409, "idempotency_conflict"), (422, "unsupported_currency"), (429, "rate_limited"), (503, "service_unavailable") })
        {
            if (!post && status is 409 or 422) continue;
            operation.Responses[status.ToString()] = new OpenApiResponse
            {
                Description = code,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/problem+json"] = new() { Example = System.Text.Json.JsonSerializer.SerializeToNode(new { type = "about:blank", title = code, status, code, traceId = "example", errors = new[] { code } }) }
                }
            };
        }
        return Task.CompletedTask;
    }
}
