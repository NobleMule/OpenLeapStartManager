using System.Net;
using System.Text;
using OpenLeapStartManager.Catalog;

namespace OpenLeapStartManager.Tests;

public class LeapFrogAuthClientTests
{
    [Fact]
    public async Task SignInAsync_PostsCredentialsThenFetchesCloudFrontCookiesViaGetSso()
    {
        var requests = new List<(HttpMethod Method, string Uri, string? CallerId, string? SessionToken, string? UserAgent, string? Body)>();

        var handler = new AsyncStubHttpMessageHandler(async (req, ct) =>
        {
            var callerId = req.Headers.TryGetValues("x-caller-id", out var cidVals) ? cidVals.SingleOrDefault() : null;
            var sessionToken = req.Headers.TryGetValues("x-session-token", out var tokVals) ? tokVals.SingleOrDefault() : null;
            var userAgent = req.Headers.TryGetValues("User-Agent", out var uaVals) ? string.Join(" ", uaVals) : null;
            var body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : null;
            requests.Add((req.Method, req.RequestUri!.ToString(), callerId, sessionToken, userAgent, body));

            if (req.Method == HttpMethod.Post)
            {
                const string postJson = """
                    {
                      "status": true,
                      "data": {
                        "token": "tok-abc-123",
                        "parent": { "parentID": 987654 }
                      }
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(postJson, Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get)
            {
                const string getJson = """
                    {
                      "status": true,
                      "data": {
                        "token": "tok-refreshed-456",
                        "CloudFront-Policy": "eyJTdGF0ZW1lbnQiOltdfQ__",
                        "CloudFront-Signature": "SigValue123~",
                        "CloudFront-Key-Pair-Id": "K123456789"
                      }
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(getJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });

        using var httpClient = new HttpClient(handler);
        using var auth = new LeapFrogAuthClient(httpClient);

        var session = await auth.SignInAsync("parent@example.com", "secret-pass");

        Assert.True(auth.IsSignedIn);
        Assert.Equal("parent@example.com", session.Email);
        Assert.Equal("tok-refreshed-456", session.SessionToken);
        Assert.Equal("987654", session.ParentId);
        Assert.True(session.HasCloudFrontCookies);
        Assert.Equal(
            "CloudFront-Policy=eyJTdGF0ZW1lbnQiOltdfQ__; CloudFront-Signature=SigValue123~; CloudFront-Key-Pair-Id=K123456789",
            session.CookieHeader);

        Assert.Equal(2, requests.Count);

        // Verify POST /sso
        Assert.Equal(HttpMethod.Post, requests[0].Method);
        Assert.Equal(LeapFrogEndpoints.SsoEndpointUrl, requests[0].Uri);
        Assert.Equal(LeapFrogEndpoints.DefaultCallerId, requests[0].CallerId);
        Assert.Null(requests[0].SessionToken);
        Assert.Equal(LeapFrogEndpoints.DefaultUserAgent, requests[0].UserAgent);
        Assert.Contains("email=parent%40example.com", requests[0].Body);
        Assert.Contains("password=secret-pass", requests[0].Body);
        Assert.Contains("ts=", requests[0].Body);

        // Verify GET /sso?keep=true&ts=...
        Assert.Equal(HttpMethod.Get, requests[1].Method);
        Assert.StartsWith($"{LeapFrogEndpoints.SsoEndpointUrl}?keep=true&ts=", requests[1].Uri);
        Assert.Equal(LeapFrogEndpoints.DefaultCallerId, requests[1].CallerId);
        Assert.Equal("tok-abc-123", requests[1].SessionToken);
        Assert.Equal(LeapFrogEndpoints.DefaultUserAgent, requests[1].UserAgent);
    }

    [Fact]
    public async Task SignInAsync_UsesCloudFrontCookiesFromPostResponseWhenAlreadyPresent()
    {
        var getCalled = false;
        var handler = new AsyncStubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                getCalled = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            const string postJson = """
                {
                  "status": true,
                  "data": {
                    "token": "tok-direct",
                    "parent": { "parentID": "P-42" },
                    "CloudFront-Policy": "PolA",
                    "CloudFront-Signature": "SigA",
                    "CloudFront-Key-Pair-Id": "KeyA"
                  }
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(postJson, Encoding.UTF8, "application/json")
            });
        });

        using var httpClient = new HttpClient(handler);
        using var auth = new LeapFrogAuthClient(httpClient);

        var session = await auth.SignInAsync("user@example.com", "pw");

        Assert.False(getCalled);
        Assert.Equal("tok-direct", session.SessionToken);
        Assert.Equal("P-42", session.ParentId);
        Assert.Equal("CloudFront-Policy=PolA; CloudFront-Signature=SigA; CloudFront-Key-Pair-Id=KeyA", session.CookieHeader);
    }

    [Fact]
    public async Task SignInAsync_ThrowsLeapFrogAuthenticationExceptionOn401()
    {
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"status":false,"data":{"faultType":"AccessDeniedFault"}}""", Encoding.UTF8, "application/json")
            }));

        using var httpClient = new HttpClient(handler);
        using var auth = new LeapFrogAuthClient(httpClient);

        var ex = await Assert.ThrowsAsync<LeapFrogAuthenticationException>(() =>
            auth.SignInAsync("user@example.com", "wrong"));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.False(auth.IsSignedIn);
        Assert.Null(auth.CurrentSession);
    }

    [Fact]
    public async Task GetValidCookieHeaderAsync_RefreshesExpiredOrForcedCookieAndSignOutClearsSession()
    {
        var refreshCount = 0;
        var handler = new AsyncStubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                const string postJson = """
                    {
                      "status": true,
                      "data": {
                        "token": "tok-initial",
                        "CloudFront-Policy": "Pol1",
                        "CloudFront-Signature": "Sig1",
                        "CloudFront-Key-Pair-Id": "Key1"
                      }
                    }
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(postJson, Encoding.UTF8, "application/json")
                });
            }

            var call = Interlocked.Increment(ref refreshCount);
            var getJson = $$"""
                {
                  "status": true,
                  "data": {
                    "token": "tok-refresh-{{call}}",
                    "CloudFront-Policy": "Pol{{call + 1}}",
                    "CloudFront-Signature": "Sig{{call + 1}}",
                    "CloudFront-Key-Pair-Id": "Key{{call + 1}}"
                  }
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(getJson, Encoding.UTF8, "application/json")
            });
        });

        using var httpClient = new HttpClient(handler);
        using var auth = new LeapFrogAuthClient(httpClient, cookieRefreshInterval: TimeSpan.FromMinutes(10));

        await auth.SignInAsync("user@example.com", "pw");

        // Fresh cookie within refresh interval -> no GET refresh call
        var cached = await auth.GetValidCookieHeaderAsync(forceRefresh: false);
        Assert.Equal("CloudFront-Policy=Pol1; CloudFront-Signature=Sig1; CloudFront-Key-Pair-Id=Key1", cached);
        Assert.Equal(0, refreshCount);

        // Forced refresh -> invokes GET /sso?keep=true
        var refreshed = await auth.GetValidCookieHeaderAsync(forceRefresh: true);
        Assert.Equal("CloudFront-Policy=Pol2; CloudFront-Signature=Sig2; CloudFront-Key-Pair-Id=Key2", refreshed);
        Assert.Equal(1, refreshCount);
        Assert.Equal("tok-refresh-1", auth.CurrentSession?.SessionToken);

        // Sign out clears session completely
        auth.SignOut();
        Assert.False(auth.IsSignedIn);
        Assert.Null(auth.CurrentSession);
        Assert.Null(await auth.GetValidCookieHeaderAsync());
    }

    private sealed class AsyncStubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }
}
