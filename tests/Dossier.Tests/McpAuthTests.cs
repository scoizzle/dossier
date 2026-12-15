using System.Net;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Dossier.Tests;

public sealed class McpAuthTests
{
    private static Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        TestMcpHttp.ReadJsonAsync(response);

    private static string? Challenge(HttpResponseMessage response) =>
        response.Headers.TryGetValues("WWW-Authenticate", out var values) ? string.Join(",", values) : null;

    [Test]
    public async Task Auth_AcceptsValidTokenAndRejectsMissingMalformedClaimsAndSignature()
    {
        using var db = new TempDb();
        using var key = new TestRsaKey("k1");
        using var unknownKey = new TestRsaKey("other");
        using var oidc = new OidcTestServer(withKey: false);
        oidc.AddKey(key);

        var options = new WebServerOptions
        {
            Auth = new McpAuthOptions
            {
                Issuer = oidc.Issuer,
                Audience = "dossier",
                RequiredScope = "dossier.read",
                RequiredRole = "dossier-user",
            },
        };
        using var server = await TestServers.StartAsync(db.Store, options: options);
        using var http = TestMcpHttp.Client(server);

        async Task ExpectRejected(HttpRequestMessage request, string? challengeContains = null)
        {
            using (request)
            {
                var response = await http.SendAsync(request);
                await Assert.That((int)response.StatusCode).IsEqualTo(401);
                var header = Challenge(response);
                await Assert.That(header).IsNotNull();
                await Assert.That(header!.StartsWith("Bearer", StringComparison.Ordinal)).IsTrue();
                if (challengeContains is not null)
                {
                    await Assert.That(header.Contains(challengeContains, StringComparison.Ordinal)).IsTrue();
                }
            }
        }

        await ExpectRejected(TestMcpHttp.Post(TestMcpHttp.InitializeBody()));

        await ExpectRejected(TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Basic abc"), "invalid_request");

        await ExpectRejected(TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer not-a-jwt"), "invalid_token");

        var valid = oidc.Sign(key, scope: "dossier.read dossier.write", role: "dossier-user");
        using (var init = TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + valid))
        {
            var response = await http.SendAsync(init);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            await Assert.That(response.Headers.Contains("Mcp-Session-Id")).IsFalse();
            var body = await JsonAsync(response);
            await Assert.That(body.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString()).IsEqualTo("dossier");

            // GET and DELETE on the protected endpoint require the same bearer token.
            await ExpectRejected(TestMcpHttp.Request(HttpMethod.Get, accept: "text/event-stream"));
            await ExpectRejected(TestMcpHttp.Request(HttpMethod.Delete));

            using var ping = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), authorization: "Bearer " + valid);
            var pingResponse = await http.SendAsync(ping);
            await Assert.That((int)pingResponse.StatusCode).IsEqualTo(200);
        }

        var wrongAudience = oidc.Sign(key, scope: "dossier.read", role: "dossier-user", audienceOverride: "someone-else");
        await ExpectRejected(TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + wrongAudience));

        var wrongIssuer = oidc.Sign(key, scope: "dossier.read", role: "dossier-user", issuerOverride: "https://evil.example");
        await ExpectRejected(TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + wrongIssuer));

        var expired = oidc.Sign(key, scope: "dossier.read", role: "dossier-user", expires: DateTime.UtcNow.AddMinutes(-10));
        await ExpectRejected(TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + expired));

        var missingScope = oidc.Sign(key, scope: "other.scope", role: "dossier-user");
        await ExpectRejected(TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + missingScope), "insufficient_scope");

        var missingRole = oidc.Sign(key, scope: "dossier.read", role: "someone-else");
        await ExpectRejected(TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + missingRole));

        var wrongKey = oidc.Sign(unknownKey, scope: "dossier.read", role: "dossier-user");
        await ExpectRejected(TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + wrongKey));

        // When auth is enabled the whole app is protected, including the web UI and /api/*.
        using (var web = await http.GetAsync("api/subjects"))
        {
            await Assert.That((int)web.StatusCode).IsEqualTo(401);
        }
    }

    [Test]
    public async Task Auth_ProtectsWholeAppIncludingWebUi()
    {
        using var db = new TempDb();
        using var key = new TestRsaKey("k1");
        using var oidc = new OidcTestServer(withKey: false);
        oidc.AddKey(key);
        var options = new WebServerOptions
        {
            Auth = new McpAuthOptions
            {
                Issuer = oidc.Issuer,
                Audience = "dossier",
                RequiredScope = "dossier.read",
                RequiredRole = "dossier-user",
            },
        };
        using var server = await TestServers.StartAsync(db.Store, options: options);
        using var http = TestMcpHttp.Client(server);
        var token = oidc.Sign(key, scope: "dossier.read", role: "dossier-user");

        foreach (var path in new[] { "/", "/api/search", "/api/subjects", "/api/events", "/app.js" })
        {
            using var anonymous = await http.GetAsync(path);
            await Assert.That((int)anonymous.StatusCode).IsEqualTo(401);
            var challenge = Challenge(anonymous);
            await Assert.That(challenge).IsNotNull();
            await Assert.That(challenge!.StartsWith("Bearer", StringComparison.Ordinal)).IsTrue();

            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            using var authorized = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (path == "/api/events")
            {
                // The SSE stream stays open; 200 and the event-stream content type prove it passed auth.
                await Assert.That((int)authorized.StatusCode).IsEqualTo(200);
                await Assert.That(authorized.Content.Headers.ContentType?.MediaType).IsEqualTo("text/event-stream");
            }
            else
            {
                await Assert.That((int)authorized.StatusCode).IsEqualTo(200);
            }
        }
    }

    [Test]
    public async Task Auth_FailsClosedOnUnreachableJwksAndIssuerMismatch()
    {
        using var db = new TempDb();
        using var key = new TestRsaKey("k1");
        using var oidc = new OidcTestServer(withKey: false);
        oidc.AddKey(key);
        oidc.FailJwks = true;

        var options = new WebServerOptions
        {
            Auth = new McpAuthOptions
            {
                Issuer = oidc.Issuer,
                Audience = "dossier",
            },
        };
        using var server = await TestServers.StartAsync(db.Store, options: options);
        using var http = TestMcpHttp.Client(server);
        var token = oidc.Sign(key);

        using (var request = TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + token))
        {
            var response = await http.SendAsync(request);
            await Assert.That((int)response.StatusCode).IsEqualTo(401);
        }

        using var mismatchDb = new TempDb();
        using var mismatchKey = new TestRsaKey("m1");
        using var mismatchOidc = new OidcTestServer(withKey: false);
        mismatchOidc.AddKey(mismatchKey);
        mismatchOidc.MetadataIssuerOverride = "https://different-issuer.example";
        var mismatchOptions = new WebServerOptions
        {
            Auth = new McpAuthOptions
            {
                Issuer = mismatchOidc.Issuer,
                Audience = "dossier",
            },
        };
        using var mismatchServer = await TestServers.StartAsync(mismatchDb.Store, options: mismatchOptions);
        using var mismatchHttp = TestMcpHttp.Client(mismatchServer);
        using (var request = TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + mismatchOidc.Sign(mismatchKey)))
        {
            var response = await mismatchHttp.SendAsync(request);
            await Assert.That((int)response.StatusCode).IsEqualTo(401);
        }

        using var discoveryDb = new TempDb();
        using var discoveryOidc = new OidcTestServer(withKey: false);
        discoveryOidc.AddKey(mismatchKey);
        discoveryOidc.FailDiscovery = true;
        var discoveryOptions = new WebServerOptions
        {
            Auth = new McpAuthOptions { Issuer = discoveryOidc.Issuer, Audience = "dossier" },
        };
        using var discoveryServer = await TestServers.StartAsync(discoveryDb.Store, options: discoveryOptions);
        using var discoveryHttp = TestMcpHttp.Client(discoveryServer);
        using (var request = TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + discoveryOidc.Sign(mismatchKey)))
        {
            var response = await discoveryHttp.SendAsync(request);
            await Assert.That((int)response.StatusCode).IsEqualTo(401);
        }

        using var emptyDb = new TempDb();
        using var emptyOidc = new OidcTestServer(withKey: false);
        var emptyOptions = new WebServerOptions
        {
            Auth = new McpAuthOptions { Issuer = emptyOidc.Issuer, Audience = "dossier" },
        };
        using var emptyServer = await TestServers.StartAsync(emptyDb.Store, options: emptyOptions);
        using var emptyHttp = TestMcpHttp.Client(emptyServer);
        using (var request = TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + emptyOidc.Sign(mismatchKey)))
        {
            var response = await emptyHttp.SendAsync(request);
            await Assert.That((int)response.StatusCode).IsEqualTo(401);
        }
    }

    [Test]
    public async Task Auth_CachesJwksAndRefreshesOnRotation()
    {
        using var db = new TempDb();
        using var key1 = new TestRsaKey("k1");
        using var key2 = new TestRsaKey("k2");
        using var oidc = new OidcTestServer(withKey: false);
        oidc.AddKey(key1);
        var options = new WebServerOptions
        {
            Auth = new McpAuthOptions
            {
                Issuer = oidc.Issuer,
                Audience = "dossier",
            },
        };
        using var server = await TestServers.StartAsync(db.Store, options: options);
        using var http = TestMcpHttp.Client(server);

        using (var first = TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + oidc.Sign(key1)))
        {
            var response = await http.SendAsync(first);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
        }

        await Assert.That(oidc.JwksRequests).IsEqualTo(1);
        using (var second = TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + oidc.Sign(key1)))
        {
            var response = await http.SendAsync(second);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
        }

        await Assert.That(oidc.JwksRequests).IsEqualTo(1);

        var beforeRotation = oidc.JwksRequests;
        oidc.SetKeys(key2);
        var rotatedToken = oidc.Sign(key2);
        using (var rotated = TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + rotatedToken))
        {
            using var response = await http.SendAsync(rotated);
            if ((int)response.StatusCode != 200)
            {
                // JwtBearer refreshes an unknown signing key asynchronously, so a request that
                // arrives before the background refresh completes may still get 401.
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (oidc.JwksRequests <= beforeRotation && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(20);
                }

                using var retry = TestMcpHttp.Post(TestMcpHttp.InitializeBody(), authorization: "Bearer " + rotatedToken);
                using var retried = await http.SendAsync(retry);
                await Assert.That((int)retried.StatusCode).IsEqualTo(200);
            }
        }

        await Assert.That(oidc.JwksRequests).IsGreaterThan(beforeRotation);
    }

    [Test]
    public async Task Auth_RejectsInvalidConfigurationAndNonLoopbackWithoutAuth()
    {
        using var db = new TempDb();

        var invalidOptions = new[]
        {
            new McpAuthOptions(),
            new McpAuthOptions { Issuer = "http://127.0.0.1:1", Audience = "" },
            new McpAuthOptions { Issuer = "", Audience = "dossier" },
            new McpAuthOptions { Issuer = "not a url", Audience = "dossier" },
            new McpAuthOptions { Issuer = "http://issuer.example", Audience = "dossier" },
            new McpAuthOptions { Issuer = "https://issuer.example", Audience = "dossier", RequiredScope = " " },
            new McpAuthOptions { Issuer = "https://issuer.example", Audience = "dossier", RequiredRole = " " },
        };
        foreach (var invalid in invalidOptions)
        {
            await Assert.That(invalid.Validate()).IsNotNull();
            Exception? rejected = null;
            try
            {
                using var server = new WebServer(db.Store, 20890, null, new WebServerOptions { Auth = invalid });
            }
            catch (Exception exception)
            {
                rejected = exception;
            }

            await Assert.That(rejected is InvalidOperationException).IsTrue();
        }

        Exception? refused = null;
        try
        {
            using var unauthenticated = new WebServer(db.Store, 20888, null, new WebServerOptions { BindAddress = "0.0.0.0" });
        }
        catch (Exception exception)
        {
            refused = exception;
        }

        await Assert.That(refused is InvalidOperationException).IsTrue();
        await Assert.That(refused!.Message.Contains("non-loopback", StringComparison.Ordinal)).IsTrue();
        await Assert.That(refused.Message.Contains("bearer", StringComparison.OrdinalIgnoreCase)).IsTrue();

        // A non-loopback bind with valid auth configuration is allowed to construct the server.
        using var authenticated = new WebServer(db.Store, 20889, null, new WebServerOptions
        {
            BindAddress = "0.0.0.0",
            Auth = new McpAuthOptions
            {
                Issuer = "https://issuer.example",
                Audience = "dossier",
            },
        });
    }
}
