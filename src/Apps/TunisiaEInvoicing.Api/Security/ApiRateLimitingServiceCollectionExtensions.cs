namespace TunisiaEInvoicing.Api.Security;

using System;
using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

internal static class ApiRateLimitingServiceCollectionExtensions
{
    public const string ExceededErrorCode = "rate_limit.exceeded";

    public static IServiceCollection AddApiRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var rateLimitOptions = new ApiRateLimitingOptions
        {
            Expensive = new ApiRateLimitingOptions.SlidingWindowLimiterSettings
            {
                PermitLimit = 20,
                WindowSeconds = 60,
                SegmentsPerWindow = 6,
                QueueLimit = 0
            }
        };
        configuration.GetSection(ApiRateLimitingOptions.SectionName).Bind(rateLimitOptions);

        services.Configure<ApiRateLimitingOptions>(opts =>
        {
            opts.Login = rateLimitOptions.Login;
            opts.Global = rateLimitOptions.Global;
            opts.Expensive = rateLimitOptions.Expensive;
        });
        services.AddSingleton<IValidateOptions<ApiRateLimitingOptions>, ValidateApiRateLimitingOptions>();
        services.AddOptions<ApiRateLimitingOptions>().ValidateOnStart();

        var isDevelopmentOrTesting = environment.IsDevelopment() || environment.IsEnvironment("Testing");

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, token) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.HttpContext.Response.ContentType = "application/problem+json";

                var retryAfterSeconds = 60;
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfterSpan))
                {
                    retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfterSpan.TotalSeconds));
                }
                context.HttpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);

                var problem = new ProblemDetails
                {
                    Status = StatusCodes.Status429TooManyRequests,
                    Title = "Too Many Requests",
                    Detail = "Rate limit exceeded. Please retry after the indicated wait period.",
                    Instance = context.HttpContext.Request.Path,
                    Type = "https://tools.ietf.org/html/rfc6585#section-4"
                };
                problem.Extensions["code"] = ExceededErrorCode;
                problem.Extensions["traceId"] = Activity.Current?.TraceId.ToString() ?? context.HttpContext.TraceIdentifier;

                await context.HttpContext.Response.WriteAsync(
                    System.Text.Json.JsonSerializer.Serialize(problem),
                    cancellationToken: token);
            };

            // Global API limiter: health and Dev/Testing OpenAPI endpoints are exempt;
            // authenticated requests partition by JWT sub, anonymous requests by client IP (ForwardedHeaders-resolved).
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
            {
                if (IsExemptPath(httpContext, isDevelopmentOrTesting))
                {
                    return RateLimitPartition.GetNoLimiter("exempt");
                }

                var partitionKey = ResolvePartitionKey(httpContext);
                var global = rateLimitOptions.Global;
                return RateLimitPartition.GetSlidingWindowLimiter(
                    partitionKey,
                    _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = global.PermitLimit,
                        Window = TimeSpan.FromSeconds(global.WindowSeconds),
                        SegmentsPerWindow = global.SegmentsPerWindow,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = global.QueueLimit,
                        AutoReplenishment = true
                    });
            });

            // Login limiter: sliding window + concurrency limit per resolved client IP (ADR 0005, ADR 0012 §4.2).
            options.AddPolicy(ApiRateLimitingPolicyNames.Login, httpContext =>
            {
                var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var login = rateLimitOptions.Login;

                return RateLimitPartition.Get(
                    remoteIp,
                    key => new CompositeRateLimiter(
                        new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
                        {
                            PermitLimit = login.PermitLimit,
                            Window = TimeSpan.FromSeconds(login.WindowSeconds),
                            SegmentsPerWindow = login.SegmentsPerWindow,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                            QueueLimit = 0,
                            AutoReplenishment = true
                        }),
                        new ConcurrencyLimiter(new ConcurrencyLimiterOptions
                        {
                            PermitLimit = login.ConcurrencyLimit,
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                            QueueLimit = 0
                        })));
            });

            // Expensive endpoints (/pdf, /audit/verify, /submit): tighter sliding window partitioned by user sub or IP.
            options.AddPolicy(ApiRateLimitingPolicyNames.Expensive, httpContext =>
            {
                var partitionKey = ResolvePartitionKey(httpContext);
                var expensive = rateLimitOptions.Expensive;

                return RateLimitPartition.GetSlidingWindowLimiter(
                    partitionKey,
                    _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = expensive.PermitLimit,
                        Window = TimeSpan.FromSeconds(expensive.WindowSeconds),
                        SegmentsPerWindow = expensive.SegmentsPerWindow,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = expensive.QueueLimit,
                        AutoReplenishment = true
                    });
            });
        });

        return services;
    }

    internal static string ResolvePartitionKey(HttpContext httpContext)
    {
        if (httpContext.User?.Identity?.IsAuthenticated == true)
        {
            var userId = httpContext.User.FindFirst("sub")?.Value
                ?? httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            if (!string.IsNullOrWhiteSpace(userId))
            {
                return $"user:{userId.Trim()}";
            }
        }

        var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return $"ip:{remoteIp}";
    }

    private static bool IsExemptPath(HttpContext httpContext, bool isDevelopmentOrTesting)
    {
        var path = httpContext.Request.Path;
        if (path.Equals("/health", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/health/live", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/health/ready", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (isDevelopmentOrTesting && path.StartsWithSegments("/openapi", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }
}
