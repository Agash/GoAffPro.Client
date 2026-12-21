using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using GoAffPro.Client.Events;
using GoAffPro.Client.Exceptions;
using GoAffPro.Client.Generated.Models;
using GoAffPro.Client.Generated.User.Sites;
using GoAffPro.Client.Kiota;
using GoAffPro.Client.Policies;
using Microsoft.Extensions.Http;
using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Abstractions.Authentication;
using Microsoft.Kiota.Http.HttpClientLibrary;
using GetOrderFieldsQueryParameterType = GoAffPro.Client.Generated.User.Feed.Orders.GetFieldsQueryParameterType;
using GetSiteFieldsQueryParameterType = GoAffPro.Client.Generated.User.Sites.GetFieldsQueryParameterType;

namespace GoAffPro.Client;

/// <summary>
/// High-level GoAffPro API client that wraps the generated Kiota client with
/// authentication management, resilience policies, and convenience methods suited
/// to streamer/vtuber tooling (Streamer.bot, subathon managers, overlays, etc.).
/// </summary>
/// <remarks>
/// <para>
/// All types returned — whether via convenience methods or <see cref="Api"/>
/// directly — are the same Kiota-generated types. There is no separate model
/// layer; the generated types <em>are</em> the models.
/// </para>
/// <para><b>Quick start</b></para>
/// <code>
/// // Authenticate
/// using var client = await GoAffProClient.CreateLoggedInAsync("you@example.com", "pass");
///
/// // Get your programs and referral links (same UserSite type as Api.User.Sites)
/// foreach (var site in await client.GetSitesAsync())
///     Console.WriteLine($"{site.Name}: {site.ReferralLink}  code={site.RefCode}");
///
/// // Stream new orders in real time
/// await foreach (var order in client.NewOrdersAsync(cancellationToken: cts.Token))
/// {
///     decimal? commission = GoAffProUtils.ParseMonetary(order.Commission?.String);
///     Console.WriteLine($"New order #{order.Number} — commission {commission} {order.Currency}");
/// }
/// </code>
/// </remarks>
public sealed partial class GoAffProClient : IGoAffProClient
{
    // All known order fields — requested in time-window observer polling.
    private static readonly GetOrderFieldsQueryParameterType[] _orderObserverFields =
    [
        GetOrderFieldsQueryParameterType.Id,
        GetOrderFieldsQueryParameterType.Number,
        GetOrderFieldsQueryParameterType.Total,
        GetOrderFieldsQueryParameterType.Subtotal,
        GetOrderFieldsQueryParameterType.Line_items,
        GetOrderFieldsQueryParameterType.Commission,
        GetOrderFieldsQueryParameterType.Created_at,
        GetOrderFieldsQueryParameterType.Currency,
        GetOrderFieldsQueryParameterType.Site_id,
        GetOrderFieldsQueryParameterType.Sub_id,
        GetOrderFieldsQueryParameterType.Conversion_details,
        GetOrderFieldsQueryParameterType.Website,
        GetOrderFieldsQueryParameterType.Store_name,
    ];

    // All known site fields — requested in GetSitesAsync.
    private static readonly GetSiteFieldsQueryParameterType[] _siteFields =
    [
        GetSiteFieldsQueryParameterType.Id,
        GetSiteFieldsQueryParameterType.Name,
        GetSiteFieldsQueryParameterType.Logo,
        GetSiteFieldsQueryParameterType.Website,
        GetSiteFieldsQueryParameterType.Status,
        GetSiteFieldsQueryParameterType.Currency,
        GetSiteFieldsQueryParameterType.Affiliate_portal,
        GetSiteFieldsQueryParameterType.Ref_code,
        GetSiteFieldsQueryParameterType.Referral_link,
        GetSiteFieldsQueryParameterType.Coupon,
    ];

    private readonly bool _disposeHttpClient;
    private readonly HttpClient _httpClient;
    private readonly IRequestAdapter _requestAdapter;
    private readonly GoAffProClientOptions _options;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _siteLookup = new(1, 1);
    private string? _approvedSiteIds;
    private DateTimeOffset _approvedSiteIdsReadAt;

    /// <summary>
    /// Initializes a new client instance with an internally managed
    /// <see cref="HttpClient"/> built from <paramref name="options"/>.
    /// </summary>
    /// <param name="options">Runtime client options.</param>
    /// <param name="timeProvider">The clock for polling; the system clock when null.</param>
    public GoAffProClient(GoAffProClientOptions options, TimeProvider? timeProvider = null)
        : this(
            CreateHttpClient(ValidateOptions(options)),
            ValidateOptions(options),
            disposeHttpClient: true,
            timeProvider ?? TimeProvider.System
        ) { }

    /// <summary>
    /// Initializes a new client instance using an externally managed
    /// <see cref="HttpClient"/>. The caller retains ownership and disposes it.
    /// </summary>
    /// <param name="httpClient">Pre-configured HTTP client instance.</param>
    /// <param name="options">Runtime client options.</param>
    /// <param name="timeProvider">The clock for polling; the system clock when null.</param>
    public GoAffProClient(
        HttpClient httpClient,
        GoAffProClientOptions options,
        TimeProvider? timeProvider = null
    )
        : this(
            httpClient,
            ValidateOptions(options),
            disposeHttpClient: false,
            timeProvider ?? TimeProvider.System
        ) { }

    private GoAffProClient(
        HttpClient httpClient,
        GoAffProClientOptions options,
        bool disposeHttpClient,
        TimeProvider timeProvider
    )
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _time = timeProvider;
        _httpClient = httpClient;
        _disposeHttpClient = disposeHttpClient;

        _httpClient.BaseAddress = BuildBaseUri(options.BaseUrl);
        _httpClient.Timeout = options.Timeout;

        string baseUrl = _httpClient.BaseAddress?.ToString()
            ?? throw new InvalidOperationException("HttpClient.BaseAddress was not initialized.");

        IAuthenticationProvider authProvider = new AnonymousAuthenticationProvider();
        _requestAdapter = CreateRequestAdapter(authProvider, _httpClient, baseUrl);

        Api = new global::GoAffPro.Client.Generated.GoAffProApiClient(_requestAdapter);

        if (!string.IsNullOrWhiteSpace(options.BearerToken))
        {
            SetBearerToken(options.BearerToken);
        }
    }

    /// <inheritdoc />
    public global::GoAffPro.Client.Generated.GoAffProApiClient Api { get; }

    /// <inheritdoc />
    public string? BearerToken { get; private set; }

    /// <inheritdoc />
    public DateTimeOffset? OrderObserverStartTime { get; set; }

    /// <inheritdoc />
    public DateTimeOffset? TrafficObserverStartTime { get; set; }

    /// <inheritdoc />
    public DateTimeOffset? PayoutObserverStartTime { get; set; }

    /// <inheritdoc />
    public event EventHandler<OrderDetectedEventArgs>? OrderDetected;

    /// <inheritdoc />
    public event EventHandler<TrafficDetectedEventArgs>? TrafficDetected;

    /// <inheritdoc />
    public event EventHandler<PayoutDetectedEventArgs>? PayoutDetected;

    /// <inheritdoc />
    [Obsolete(
        "Disabled because /user/feed/rewards currently returns HTTP 404 (observed on 2026-02-18)."
    )]
    public event EventHandler<RewardDetectedEventArgs>? RewardDetected;

    // =========================================================================
    // Factory
    // =========================================================================

    /// <summary>
    /// Creates a new client and immediately authenticates using the provided credentials.
    /// </summary>
    /// <param name="email">Affiliate account email address.</param>
    /// <param name="password">Affiliate account password.</param>
    /// <param name="options">Optional client options. Defaults to production settings.</param>
    /// <param name="cancellationToken">Cancellation token for the login request.</param>
    /// <returns>A logged-in <see cref="GoAffProClient"/> with bearer token applied.</returns>
    public static async Task<GoAffProClient> CreateLoggedInAsync(
        string email,
        string password,
        GoAffProClientOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        GoAffProClient client = new(options ?? new GoAffProClientOptions());
        _ = await client.LoginAsync(email, password, cancellationToken).ConfigureAwait(false);
        return client;
    }

    // =========================================================================
    // Auth
    // =========================================================================

    /// <inheritdoc />
    public async Task<string> LoginAsync(
        string email,
        string password,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        LoginResponse response = await ExecuteAsync(async () =>
                await Api
                    .User.Login.PostAsync(
                        new Generated.User.Login.LoginPostRequestBody
                        {
                            Email = email,
                            Password = password,
                        },
                        cancellationToken: cancellationToken
                    )
                    .ConfigureAwait(false)
                ?? new LoginResponse()
            )
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(response.AccessToken))
        {
            throw new GoAffProApiException(
                "GoAffPro login response does not contain an access token.",
                HttpStatusCode.OK
            );
        }

        SetBearerToken(response.AccessToken);
        return response.AccessToken;
    }

    /// <inheritdoc />
    public void SetBearerToken(string bearerToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bearerToken);
        BearerToken = bearerToken;
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            bearerToken
        );
    }

    // =========================================================================
    // Convenience single-shot queries
    // Returns the same generated types as Api.* — no separate model layer.
    // =========================================================================

    /// <inheritdoc />
    public async Task<IReadOnlyList<UserSite>> GetSitesAsync(
        string? status = "APPROVED",
        CancellationToken cancellationToken = default
    )
    {
        UserSiteListResponse response = await ExecuteAsync(async () =>
                await Api
                    .User.Sites.GetAsync(
                        config =>
                        {
                            config.QueryParameters.Limit = 200; // generous; most affiliates have < 10 programs
                            config.QueryParameters.Offset = 0;
                            config.QueryParameters.FieldsAsGetFieldsQueryParameterType =
                                _siteFields;
                            if (!string.IsNullOrWhiteSpace(status))
                            {
                                config.QueryParameters.StatusAsGetStatusQueryParameterType =
                                    status.ToUpperInvariant() switch
                                    {
                                        "APPROVED" => GetStatusQueryParameterType.Approved,
                                        "PENDING" => GetStatusQueryParameterType.Pending,
                                        "BLOCKED" => GetStatusQueryParameterType.Blocked,
                                        _ => null,
                                    };
                            }
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false)
                ?? new UserSiteListResponse()
            )
            .ConfigureAwait(false);

        return response.Sites is { Count: > 0 } ? (IReadOnlyList<UserSite>)response.Sites : [];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UserStatsAggregateItem>> GetAggregateStatsAsync(
        string? siteIds = null,
        CancellationToken cancellationToken = default
    )
    {
        // limit + offset are empirically required — endpoint silently returns empty without them.
        UserStatsAggregateResponse response = await ExecuteAsync(async () =>
                await Api
                    .User.Stats.Aggregate.GetAsync(
                        config =>
                        {
                            config.QueryParameters.SiteIds = siteIds;
                            config.QueryParameters.Limit = 200;
                            config.QueryParameters.Offset = 0;
                            config.QueryParameters.FieldsAsGetFieldsQueryParameterType =
                            [
                                Generated
                                    .User
                                    .Stats
                                    .Aggregate
                                    .GetFieldsQueryParameterType
                                    .Total_sales,
                                Generated
                                    .User
                                    .Stats
                                    .Aggregate
                                    .GetFieldsQueryParameterType
                                    .Other_commission_earned,
                                Generated
                                    .User
                                    .Stats
                                    .Aggregate
                                    .GetFieldsQueryParameterType
                                    .Revenue_generated,
                                Generated
                                    .User
                                    .Stats
                                    .Aggregate
                                    .GetFieldsQueryParameterType
                                    .Sale_commission_earned,
                                Generated
                                    .User
                                    .Stats
                                    .Aggregate
                                    .GetFieldsQueryParameterType
                                    .Commission_paid,
                            ];
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false)
                ?? new UserStatsAggregateResponse()
            )
            .ConfigureAwait(false);

        return response.Data is { Count: > 0 }
            ? (IReadOnlyList<UserStatsAggregateItem>)response.Data
            : [];
    }

    /// <inheritdoc />
    public async Task<UserCommissionsResponse?> GetCommissionsAsync(
        string siteIds,
        CancellationToken cancellationToken = default
    )
    {
        return await ExecuteAsync(async () =>
                await Api
                    .User.Commissions.GetAsync(
                        config =>
                        {
                            config.QueryParameters.SiteIds = siteIds;
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            )
            .ConfigureAwait(false);
    }

    // =========================================================================
    // Disposal
    // =========================================================================

    /// <summary>Disposes resources owned by this client.</summary>
    public void Dispose()
    {
        _siteLookup.Dispose();
        if (!_disposeHttpClient)
        {
            return;
        }

        (_requestAdapter as IDisposable)?.Dispose();
        _httpClient.Dispose();
    }

    /// <summary>Asynchronously disposes resources owned by this client.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    // =========================================================================
    // Internal helpers
    // =========================================================================

    /// <summary>
    /// Normalizes a base URL to ensure it ends with a trailing slash.
    /// Called by the DI registration to set <see cref="HttpClient.BaseAddress"/>.
    /// </summary>
    internal static Uri BuildBaseUri(Uri? baseUrl)
    {
        string normalized = baseUrl?.ToString() ?? "https://api.goaffpro.com/v1/";
        if (normalized.Length == 0 || normalized[^1] != '/')
        {
            normalized += "/";
        }

        return new Uri(normalized, UriKind.Absolute);
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Ownership of the inner adapter is transferred to StrictUtcDateQueryRequestAdapter, which disposes it."
    )]
    private static StrictUtcDateQueryRequestAdapter CreateRequestAdapter(
        IAuthenticationProvider authProvider,
        HttpClient httpClient,
        string baseUrl
    )
    {
        return new StrictUtcDateQueryRequestAdapter(
            new HttpClientRequestAdapter(authProvider, httpClient: httpClient)
            {
                BaseUrl = baseUrl.TrimEnd('/'),
            }
        );
    }

    private async Task<IReadOnlyList<UserOrderFeedItem>> PollOrdersAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        int pageSize,
        CancellationToken ct
    )
    {
        string? siteIds = await OrderSiteIdsAsync(ct).ConfigureAwait(false);
        if (siteIds is null)
        {
            // Approved in no store: there are no orders to read, and the feed refuses a request without stores.
            return [];
        }

        // created_at_min/max use ISO-8601 UTC. limit + offset are required by the API
        // or it silently returns empty results (confirmed empirically 2026-02).
        UserOrderFeedResponse response = await ExecuteAsync(async () =>
                await Api
                    .User.Feed.Orders.GetAsync(
                        config =>
                        {
                            config.QueryParameters.CreatedAtMin = from;
                            config.QueryParameters.CreatedAtMax = to;
                            config.QueryParameters.FieldsAsGetFieldsQueryParameterType =
                                _orderObserverFields;
                            config.QueryParameters.Limit = pageSize;
                            config.QueryParameters.Offset = 0;
                            config.QueryParameters.SiteIds = siteIds;
                        },
                        ct
                    )
                    .ConfigureAwait(false)
                ?? new UserOrderFeedResponse()
            )
            .ConfigureAwait(false);

        return response.Orders is { Count: > 0 }
            ? (IReadOnlyList<UserOrderFeedItem>)response.Orders
            : [];
    }

    // The stores the orders feed is asked for, comma-separated; null when the affiliate is approved in none.
    private async Task<string?> OrderSiteIdsAsync(CancellationToken ct)
    {
        if (_options.SiteIds is { Count: > 0 } configured)
        {
            return string.Join(",", configured);
        }

        await _siteLookup.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DateTimeOffset now = _time.GetUtcNow();
            if (
                _approvedSiteIds is null
                || now - _approvedSiteIdsReadAt >= _options.SiteRefreshInterval
            )
            {
                IReadOnlyList<UserSite> sites = await GetSitesAsync("APPROVED", ct)
                    .ConfigureAwait(false);
                _approvedSiteIds = string.Join(
                    ",",
                    sites
                        .Where(static site => site.Id is not null)
                        .Select(static site => site.Id!.Value)
                        .Distinct()
                );
                _approvedSiteIdsReadAt = now;
            }

            return _approvedSiteIds.Length > 0 ? _approvedSiteIds : null;
        }
        finally
        {
            _ = _siteLookup.Release();
        }
    }

    private async Task<IReadOnlyList<UserTrafficFeedItem>> PollTrafficAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        int pageSize,
        CancellationToken ct
    )
    {
        // limit + offset are required by the API or it silently returns empty results.
        UserTrafficFeedResponse response = await ExecuteAsync(async () =>
                await Api
                    .User.Feed.Traffic.GetAsync(
                        config =>
                        {
                            config.QueryParameters.StartTime = from;
                            config.QueryParameters.EndTime = to;
                            config.QueryParameters.Limit = pageSize;
                            config.QueryParameters.Offset = 0;
                        },
                        ct
                    )
                    .ConfigureAwait(false)
                ?? new UserTrafficFeedResponse()
            )
            .ConfigureAwait(false);

        return response.Traffic is { Count: > 0 }
            ? (IReadOnlyList<UserTrafficFeedItem>)response.Traffic
            : [];
    }

    private async Task<IReadOnlyList<UserPayoutFeedItem>> PollPayoutsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        int pageSize,
        CancellationToken ct
    )
    {
        UserPayoutFeedResponse response = await ExecuteAsync(async () =>
                await Api
                    .User.Feed.Payouts.GetAsync(
                        config =>
                        {
                            config.QueryParameters.StartTime = from;
                            config.QueryParameters.EndTime = to;
                            config.QueryParameters.Limit = pageSize;
                            config.QueryParameters.Offset = 0;
                        },
                        ct
                    )
                    .ConfigureAwait(false)
                ?? new UserPayoutFeedResponse()
            )
            .ConfigureAwait(false);

        return response.Payouts is { Count: > 0 }
            ? (IReadOnlyList<UserPayoutFeedItem>)response.Payouts
            : [];
    }

    private async Task<(IReadOnlyList<UserProductFeedItem>, int? NextId)> PollProductsAsync(
        int? lastId,
        int pageSize,
        CancellationToken ct
    )
    {
        UserProductFeedResponse response = await ExecuteAsync(async () =>
                await Api
                    .User.Feed.Products.GetAsync(
                        config =>
                        {
                            config.QueryParameters.Limit = pageSize;
                            config.QueryParameters.Offset = 0;
                        },
                        ct
                    )
                    .ConfigureAwait(false)
                ?? new UserProductFeedResponse()
            )
            .ConfigureAwait(false);

        if (response.Products is not { Count: > 0 })
        {
            return ([], lastId);
        }

        int? maxId = response
            .Products.Select(p => ToNullableInt(p.ProductId) ?? ToNullableInt(p.Id))
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .DefaultIfEmpty(lastId ?? int.MinValue)
            .Max();

        if (!lastId.HasValue)
        {
            return ([], maxId == int.MinValue ? null : maxId);
        }

        var newItems = response
            .Products.Where(p =>
            {
                int? id = ToNullableInt(p.ProductId) ?? ToNullableInt(p.Id);
                return id > lastId;
            })
            .OrderBy(p => ToNullableInt(p.ProductId) ?? ToNullableInt(p.Id))
            .ToList();

        return (newItems, maxId == int.MinValue ? lastId : maxId);
    }

    private async Task<(IReadOnlyList<UserTransactionItem>, int? NextId)> PollTransactionsAsync(
        int? lastId,
        int pageSize,
        CancellationToken ct
    )
    {
        UserTransactionFeedResponse response = await ExecuteAsync(async () =>
                await Api
                    .User.Feed.Transactions.GetAsync(
                        config =>
                        {
                            config.QueryParameters.Limit = pageSize;
                            config.QueryParameters.Offset = 0;
                        },
                        ct
                    )
                    .ConfigureAwait(false)
                ?? new UserTransactionFeedResponse()
            )
            .ConfigureAwait(false);

        if (response.Transactions is not { Count: > 0 })
        {
            return ([], lastId);
        }

        int? maxId = response
            .Transactions.Select(t => t.TxId)
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .DefaultIfEmpty(lastId ?? int.MinValue)
            .Max();

        if (!lastId.HasValue)
        {
            return ([], maxId == int.MinValue ? null : maxId);
        }

        var newItems = response
            .Transactions.Where(t => t.TxId > lastId)
            .OrderBy(t => t.TxId)
            .ToList();

        return (newItems, maxId == int.MinValue ? lastId : maxId);
    }

    private static int? ToNullableInt(UserProductFeedItem.UserProductFeedItem_product_id? v)
    {
        return v?.Integer
            ?? (
                int.TryParse(
                    v?.String,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int p
                )
                    ? p
                    : null
            );
    }

    private static int? ToNullableInt(UserProductFeedItem.UserProductFeedItem_id? v)
    {
        return v?.Integer
            ?? (
                int.TryParse(
                    v?.String,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int p
                )
                    ? p
                    : null
            );
    }

    private static HttpClient CreateHttpClient(GoAffProClientOptions options)
    {
#pragma warning disable CA2000 // ownership transferred to HttpClient
        PolicyHttpMessageHandler handler = new(RetryPolicies.CreateCompositePolicy(options))
        {
            InnerHandler = new HttpClientHandler(),
        };
#pragma warning restore CA2000
        return new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = BuildBaseUri(options.BaseUrl),
            Timeout = options.Timeout,
        };
    }

    private static GoAffProClientOptions ValidateOptions(GoAffProClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options;
    }

    private static int ValidatePageSize(int pageSize)
    {
        return pageSize > 0
            ? pageSize
            : throw new ArgumentOutOfRangeException(
                nameof(pageSize),
                pageSize,
                "Page size must be greater than zero."
            );
    }

    private static async Task<T> ExecuteAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            int code = ex.ResponseStatusCode;
            HttpStatusCode status = Enum.IsDefined(typeof(HttpStatusCode), code)
                ? (HttpStatusCode)code
                : HttpStatusCode.InternalServerError;

            throw new GoAffProApiException(ex.Message, status, innerException: ex);
        }
    }
}
