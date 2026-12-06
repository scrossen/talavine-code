using System.Security.Cryptography;
using System.Text;

namespace SwarmCore.Abstractions.Crm;

/// <summary>
/// Narrow API key scopes used by external websites, storefronts, and customer portals
/// when integrating with a Talavine CRM workspace.
/// </summary>
public static class WebsiteIntegrationScopes
{
    public const string Leads = "website:leads";
    public const string Catalog = "website:catalog";
    public const string Orders = "website:orders";
    public const string Tickets = "website:tickets";

    public static readonly IReadOnlyList<string> All =
    [
        Leads,
        Catalog,
        Orders,
        Tickets
    ];
}

public static class WebsiteProductKinds
{
    public const string Physical = "Physical";
    public const string Digital = "Digital";
    public const string Subscription = "Subscription";
    public const string Service = "Service";
    public const string Bundle = "Bundle";

    public static readonly IReadOnlyList<string> All =
    [
        Subscription,
        Digital,
        Service,
        Physical,
        Bundle
    ];

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return Digital;

        foreach (var candidate in All)
        {
            if (string.Equals(candidate, value.Trim(), StringComparison.OrdinalIgnoreCase))
                return candidate;
        }

        return Digital;
    }
}

public static class WebsiteBillingIntervals
{
    public const string OneTime = "OneTime";
    public const string Monthly = "Monthly";
    public const string Annual = "Annual";

    public static readonly IReadOnlyList<string> All =
    [
        OneTime,
        Monthly,
        Annual
    ];

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return OneTime;

        foreach (var candidate in All)
        {
            if (string.Equals(candidate, value.Trim(), StringComparison.OrdinalIgnoreCase))
                return candidate;
        }

        return OneTime;
    }
}

public sealed record WebsiteCatalogBundleItemDto(
    string ProductCode,
    string ProductName,
    decimal Quantity = 1m);

public sealed record WebsiteCatalogItemDto
{
    public string ProductCode { get; init; } = string.Empty;
    public string ProductName { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string ProductKind { get; init; } = WebsiteProductKinds.Digital;
    public string BillingInterval { get; init; } = WebsiteBillingIntervals.OneTime;
    public decimal UnitPrice { get; init; }
    public string Currency { get; init; } = "USD";
    public string? UnitLabel { get; init; }
    public int TrialDays { get; init; }
    public string? ExternalLookupKey { get; init; }
    public bool IsPublishedOnWebsite { get; init; } = true;
    public bool IsActive { get; init; } = true;
    public IReadOnlyList<WebsiteCatalogBundleItemDto> BundleComponents { get; init; } = [];
}

public sealed record WebsiteCatalogSyncRequest
{
    public IReadOnlyList<WebsiteCatalogItemDto> Products { get; init; } = [];
}

public sealed record WebsiteCatalogResponseDto
{
    public string WorkspaceName { get; init; } = string.Empty;
    public DateTimeOffset GeneratedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<WebsiteCatalogItemDto> Products { get; init; } = [];
}

public sealed record WebsiteOrderLineDto
{
    public string ProductCode { get; init; } = string.Empty;
    public string ProductName { get; init; } = string.Empty;
    public decimal Quantity { get; init; } = 1m;
    public decimal UnitPrice { get; init; }
    public string? ProductKind { get; init; }
    public string? BillingInterval { get; init; }
    public string? ExternalLookupKey { get; init; }
    public string? Notes { get; init; }
}

public sealed record WebsiteOrderIntakeRequest
{
    public string ExternalSource { get; init; } = "website";
    public string ExternalOrderId { get; init; } = string.Empty;
    public string CustomerEmail { get; init; } = string.Empty;
    public string? CustomerFirstName { get; init; }
    public string? CustomerLastName { get; init; }
    public string? CustomerPhone { get; init; }
    public string? CompanyName { get; init; }
    public string? CompanyDomain { get; init; }
    public string Currency { get; init; } = "USD";
    public decimal TotalSale { get; init; }
    public decimal TotalPaid { get; init; }
    public string PaymentStatus { get; init; } = "Paid";
    public string FulfillmentStatus { get; init; } = "Unfulfilled";
    public DateTimeOffset? OrderDateUtc { get; init; }
    public DateTimeOffset? FulfilledAtUtc { get; init; }
    public string? FulfillmentSummary { get; init; }
    public string? Campaign { get; init; }
    public string? SourcePageUrl { get; init; }
    public bool CreateOnboardingTask { get; init; } = true;
    public bool AutoCreateBusinessCase { get; init; }
    public IReadOnlyList<WebsiteOrderLineDto> Lines { get; init; } = [];
}

public sealed record WebsiteOrderIntakeReceipt
{
    public bool Ok { get; init; }
    public bool Created { get; init; }
    public string IdempotencyKey { get; init; } = string.Empty;
    public long OrderId { get; init; }
    public long ContactId { get; init; }
    public long? CompanyId { get; init; }
    public long? OnboardingTaskId { get; init; }
    public long? BusinessCaseId { get; init; }
    public string OrderStatus { get; init; } = string.Empty;
}

public sealed record PublicKbSearchItemDto(
    long Id,
    string Title,
    string Summary,
    string? Category,
    string Url);

public sealed record WebsiteSupportTicketReceipt
{
    public bool Ok { get; init; }
    public string? TicketNumber { get; init; }
    public string? StatusUrl { get; init; }
    public long? InquiryId { get; init; }
}

/// <summary>
/// Builds deterministic, collision-resistant idempotency keys (at most 45 chars)
/// suitable for <c>Order.SerialNumber</c> (max 50 chars).
/// </summary>
public static class WebsiteOrderIntakeKey
{
    public const int MaxLength = 50;

    public static string Build(string? externalSource, string externalOrderId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalOrderId);

        var sourceSlug = NormalizeSource(externalSource);
        var trimmedId = externalOrderId.Trim();
        var canonical = $"{sourceSlug}:{trimmedId}";
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        var hashHex = Convert.ToHexStringLower(hashBytes)[..28];
        return $"web:{sourceSlug}:{hashHex}";
    }

    public static string NormalizeSource(string? externalSource)
    {
        if (string.IsNullOrWhiteSpace(externalSource))
            return "web";

        var sb = new StringBuilder(12);
        foreach (var ch in externalSource.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-')
            {
                sb.Append(ch);
                if (sb.Length == 12)
                    break;
            }
            else if (ch == '_' || ch == '.' || ch == ' ')
            {
                if (sb.Length > 0 && sb[^1] != '-')
                {
                    sb.Append('-');
                    if (sb.Length == 12)
                        break;
                }
            }
        }

        var slug = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(slug) ? "web" : slug;
    }
}
