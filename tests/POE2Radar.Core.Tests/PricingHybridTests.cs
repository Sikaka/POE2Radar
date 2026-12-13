using System.Net;
using System.Net.Http;
using System.Text;
using POE2Radar.Overlay.Pricing;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class PricingHybridTests
{
    private static PriceBook CreateTestPriceBook()
    {
        var cachePath = Path.Combine(Path.GetTempPath(), $"poe2radar-test-{Guid.NewGuid():N}.json");
        return new PriceBook(cachePath);
    }

    [Fact]
    public void UniqueCollision_ByNameDefaultsToHighVolumeBase_WhileNameAndBaseResolvesExactVariant()
    {
        var book = CreateTestPriceBook();
        const string json = """
        {
          "core": { "rates": { "exalted": 63.67, "chaos": 16.16 } },
          "lines": [
            {
              "id": 563,
              "name": "Tyranny's Grip",
              "baseType": "Runemastered Ironhead Spear",
              "icon": "https://web.poecdn.com/gen/image/xyz/ArmsLength.png",
              "primaryValue": 1.18,
              "listingCount": 53
            },
            {
              "id": 433,
              "name": "Tyranny's Grip",
              "baseType": "Runeforged Ironhead Spear",
              "icon": "https://web.poecdn.com/gen/image/xyz/ArmsLength.png",
              "primaryValue": 0.6186,
              "listingCount": 25
            },
            {
              "id": 46,
              "name": "Tyranny's Grip",
              "baseType": "Ironhead Spear",
              "icon": "https://web.poecdn.com/gen/image/xyz/ArmsLength.png",
              "primaryValue": 0.06186,
              "listingCount": 2916
            }
          ]
        }
        """;

        Assert.True(book.LoadUniqueOverviewJson("UniqueWeapons", json, liveExPerDivine: 100.1));

        // Bare name / art lookups must resolve to the high-volume base (2916 listings, ~3.94 ex),
        // never the rare Runemastered variant (53 listings, 1.18 div).
        var byNameDefault = book.TryByName("Tyranny's Grip");
        Assert.NotNull(byNameDefault);
        Assert.Equal("Ironhead Spear", byNameDefault.Value.BaseType);
        Assert.Equal(2916, byNameDefault.Value.Quantity);
        Assert.InRange(byNameDefault.Value.Exalted, 3.8, 4.1);

        var byArtDefault = book.TryByArt("ArmsLength");
        Assert.NotNull(byArtDefault);
        Assert.Equal("Ironhead Spear", byArtDefault.Value.BaseType);
        Assert.Equal(2916, byArtDefault.Value.Quantity);

        // Exact (name, baseType) and (art, baseType) select each distinct variant accurately.
        var common = book.TryByName("Tyranny's Grip", "Ironhead Spear");
        Assert.NotNull(common);
        Assert.Equal(2916, common.Value.Quantity);
        Assert.InRange(common.Value.Exalted, 3.8, 4.1);

        var runemastered = book.TryByName("Tyranny's Grip", "Runemastered Ironhead Spear");
        Assert.NotNull(runemastered);
        Assert.Equal(53, runemastered.Value.Quantity);
        Assert.InRange(runemastered.Value.Exalted, 118.0, 118.2);
        Assert.Equal($"{1.18:0.##} div", book.Format(runemastered.Value.Exalted));

        var runemasteredByArt = book.TryByArt("ArmsLength", "Runemastered Ironhead Spear");
        Assert.NotNull(runemasteredByArt);
        Assert.Equal(53, runemasteredByArt.Value.Quantity);

        var commonByArt = book.TryByArt("ArmsLength", "Ironhead Spear");
        Assert.NotNull(commonByArt);
        Assert.Equal(2916, commonByArt.Value.Quantity);
    }

    [Fact]
    public void ConvertUniquePrimaryToExalted_UsesSnapshotRateBelowOneDivine_AndLiveRateAtOrAboveOneDivine()
    {
        var subDivine = PriceBook.ConvertUniquePrimaryToExalted(0.06186, snapshotExPerDiv: 63.67, liveExPerDiv: 100.1);
        Assert.InRange(subDivine, 3.93, 3.95);

        var highDivine = PriceBook.ConvertUniquePrimaryToExalted(1.18, snapshotExPerDiv: 63.67, liveExPerDiv: 100.1);
        Assert.InRange(highDivine, 118.11, 118.12);
    }

    [Fact]
    public void TryCurrencyToExalted_ConvertsCoreAndUnknownCurrencies()
    {
        var book = CreateTestPriceBook();
        book.SetRates(exPerDivine: 100.1, exPerChaos: 4.71);

        Assert.True(book.TryCurrencyToExalted("exalted", out var ex));
        Assert.Equal(1.0, ex);

        Assert.True(book.TryCurrencyToExalted("divine", out var div));
        Assert.Equal(100.1, div);

        Assert.True(book.TryCurrencyToExalted("chaos", out var chaos));
        Assert.Equal(4.71, chaos);

        Assert.False(book.TryCurrencyToExalted("unknown-orb-xyz", out _));
        Assert.False(book.TryCurrencyToExalted(null, out _));
    }

    [Fact]
    public void TradeRateLimiter_ParsesGggHeaders_AndEnforcesHeadroomAndPenalties()
    {
        var limiter = new TradeRateLimiter();
        var t0 = new DateTime(2026, 12, 13, 16, 0, 0, DateTimeKind.Utc);

        limiter.UpdateFromHeaders(
            "search",
            limitHeader: "5:10:60,15:60:300",
            stateHeader: "1:10:0,1:60:0",
            statusCode: 200,
            retryAfterSeconds: null,
            t0);

        // 5 max in 10s with 1 headroom => effectiveMax = 4.
        for (var i = 0; i < 4; i++)
            limiter.RecordRequest("search", t0.AddMilliseconds(i * 100));

        var delayAtHeadroom = limiter.GetDelayUntilAllowed("search", t0.AddSeconds(1));
        Assert.True(delayAtHeadroom > TimeSpan.FromSeconds(8));

        // After the 10s window expires, local hits clear.
        Assert.Equal(TimeSpan.Zero, limiter.GetDelayUntilAllowed("search", t0.AddSeconds(11)));

        // Active server penalty + HTTP 429 Retry-After must block immediately.
        var t1 = t0.AddSeconds(12);
        limiter.UpdateFromHeaders(
            "search",
            limitHeader: "5:10:60,15:60:300",
            stateHeader: "6:10:45,6:60:0",
            statusCode: 429,
            retryAfterSeconds: 50,
            t1);

        var penaltyDelay = limiter.GetDelayUntilAllowed("search", t1);
        Assert.True(penaltyDelay >= TimeSpan.FromSeconds(50));
    }

    [Fact]
    public void ComputeRobustPriceEx_IgnoresPriceFixerOutliers()
    {
        Assert.Equal(55.0, LiveTradePricer.ComputeRobustPriceEx(new[] { 0.1, 0.1, 50.0, 52.0, 55.0, 58.0, 60.0 }));
        Assert.Equal(1.0, LiveTradePricer.ComputeRobustPriceEx(new[] { 1.0, 1.0, 1.0, 1.0, 1.0 }));
        Assert.Equal(51.0, LiveTradePricer.ComputeRobustPriceEx(new[] { 10.0, 50.0, 52.0 }));
        Assert.Equal(0.0, LiveTradePricer.ComputeRobustPriceEx(Array.Empty<double>()));
    }

    [Fact]
    public async Task QueryOnceAsync_UsesAvailableStatusAndConvertsMultiCurrencyListings()
    {
        var book = CreateTestPriceBook();
        book.SetRates(exPerDivine: 100.0, exPerChaos: 5.0);

        string? capturedSearchBody = null;
        string? capturedFetchUri = null;

        var handler = new StubHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.ToString() ?? "";
            if (uri.Contains("/api/trade2/search/", StringComparison.Ordinal))
            {
                capturedSearchBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                var res = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"id":"q123","total":202,"result":["id1","id2","id3","id4","id5"]}""",
                        Encoding.UTF8,
                        "application/json"),
                };
                res.Headers.TryAddWithoutValidation("X-Rate-Limit-Ip", "5:10:60,15:60:300");
                res.Headers.TryAddWithoutValidation("X-Rate-Limit-Ip-State", "1:10:0,1:60:0");
                return res;
            }

            capturedFetchUri = uri;
            var fetchRes = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "result": [
                        { "listing": { "price": { "amount": 1, "currency": "exalted" } } },
                        { "listing": { "price": { "amount": 1, "currency": "exalted" } } },
                        { "listing": { "price": { "amount": 10, "currency": "chaos" } } },
                        { "listing": { "price": { "amount": 55, "currency": "exalted" } } },
                        { "listing": { "price": { "amount": 0.6, "currency": "divine" } } }
                      ]
                    }
                    """,
                    Encoding.UTF8,
                    "application/json"),
            };
            fetchRes.Headers.TryAddWithoutValidation("X-Rate-Limit-Ip", "12:4:60,16:12:300");
            fetchRes.Headers.TryAddWithoutValidation("X-Rate-Limit-Ip-State", "1:4:0,1:12:0");
            return fetchRes;
        });

        using var pricer = new LiveTradePricer(book, handler, new TradeRateLimiter());
        var quote = await pricer.QueryOnceAsync(
            "Conquerors of Wraeclast",
            "Tyranny's Grip",
            "Runemastered Ironhead Spear",
            CancellationToken.None);

        Assert.NotNull(capturedSearchBody);
        Assert.Contains("\"option\":\"available\"", capturedSearchBody, StringComparison.Ordinal);
        Assert.Contains("\"name\":\"Tyranny\\u0027s Grip\"", capturedSearchBody, StringComparison.Ordinal);
        Assert.Contains("\"type\":\"Runemastered Ironhead Spear\"", capturedSearchBody, StringComparison.Ordinal);
        Assert.NotNull(capturedFetchUri);
        Assert.Contains("realm=poe2", capturedFetchUri, StringComparison.Ordinal);

        // Converted Exalted prices: [1, 1, 50, 55, 60] -> skips lowest 2 (1, 1), median of [50, 55, 60] = 55.
        Assert.True(quote.Found);
        Assert.Equal(202, quote.TotalListings);
        Assert.Equal(5, quote.SampleCount);
        Assert.Equal(55.0, quote.Exalted);
    }

    [Fact]
    public async Task QueryOnceAsync_OnHttp429_DoesNotThrowAndRecordsRateLimitPenalty()
    {
        var book = CreateTestPriceBook();
        var limiter = new TradeRateLimiter();
        var handler = new StubHttpMessageHandler(_ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"code":3,"message":"Rate limit exceeded"}}""", Encoding.UTF8, "application/json"),
            };
            res.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(42));
            res.Headers.TryAddWithoutValidation("X-Rate-Limit-Ip", "5:10:60");
            res.Headers.TryAddWithoutValidation("X-Rate-Limit-Ip-State", "5:10:60");
            return res;
        });

        using var pricer = new LiveTradePricer(book, handler, limiter);
        var quote = await pricer.QueryOnceAsync("Conquerors of Wraeclast", "Tyranny's Grip", "Ironhead Spear", CancellationToken.None);

        Assert.False(quote.Found);
        Assert.True(limiter.GetDelayUntilAllowed("search", DateTime.UtcNow) > TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task RequestQuote_OnHttp400_DoesNotCacheNotFoundAndCanSucceedOnRetry()
    {
        var book = CreateTestPriceBook();
        var searchRequests = 0;
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri?.AbsolutePath.Contains("/api/trade2/search/", StringComparison.Ordinal) == true)
            {
                if (Interlocked.Increment(ref searchRequests) == 1)
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"id":"q123","total":1,"result":["id1"]}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"result":[{"listing":{"price":{"amount":12,"currency":"exalted"}}}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        using var pricer = new LiveTradePricer(book, handler, new TradeRateLimiter());
        const string league = "Conquerors of Wraeclast";
        const string name = "Tyranny's Grip";
        const string baseType = "Ironhead Spear";

        Assert.True(pricer.RequestQuote(league, name, baseType));

        var retryQueued = false;
        var retryDeadline = DateTime.UtcNow.AddSeconds(5);
        while (!retryQueued && DateTime.UtcNow < retryDeadline)
        {
            retryQueued = pricer.RequestQuote(league, name, baseType);
            if (!retryQueued)
                await Task.Delay(10);
        }

        Assert.True(retryQueued, "The HTTP 400 response should not leave a cached not-found quote.");
        Assert.True(await WaitForAsync(
            () => pricer.TryGetQuote(league, name, baseType, out var quote) && quote.Found,
            TimeSpan.FromSeconds(5)));
        Assert.Equal(2, searchRequests);
    }

    [Fact]
    public async Task RequestQuote_OnHttp200WithEmptyResults_CachesNotFound()
    {
        var book = CreateTestPriceBook();
        var searchRequests = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref searchRequests);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"id":"qempty","total":0,"result":[]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        using var pricer = new LiveTradePricer(book, handler, new TradeRateLimiter());
        const string league = "Conquerors of Wraeclast";
        const string name = "Tyranny's Grip";
        const string baseType = "Ironhead Spear";

        Assert.True(pricer.RequestQuote(league, name, baseType));
        Assert.True(await WaitForAsync(
            () => pricer.TryGetQuote(league, name, baseType, out var quote) && !quote.Found,
            TimeSpan.FromSeconds(5)));

        Assert.False(pricer.RequestQuote(league, name, baseType));
        Assert.Equal(1, searchRequests);
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }

        return condition();
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }
}
