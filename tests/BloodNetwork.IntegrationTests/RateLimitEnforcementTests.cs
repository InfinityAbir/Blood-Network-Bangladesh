using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BloodNetwork.Application.DTOs;
using BloodNetwork.Domain.Enums;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace BloodNetwork.IntegrationTests;

/// <summary>
/// Regression tests for the rate limiter wiring. It used to be configured so that a blanket
/// "api" policy (60/min) overrode the stricter per-endpoint policies, which silently disabled the
/// login brute-force limit and the AI chat limit, and the limiter ran before authentication so
/// "per user" keys were always empty.
/// </summary>
public class RateLimitEnforcementTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    public RateLimitEnforcementTests(CustomWebApplicationFactory factory) => _factory = factory;

    private HttpClient ClientWithLimits(Dictionary<string, string?> limits)
        => _factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(limits)))
            .CreateClient();

    [Fact]
    public async Task Login_IsLimitedByItsOwnPolicy_EvenWhenGeneralLimitIsHigh()
    {
        using var client = ClientWithLimits(new() { ["RateLimit:AuthPerMinute"] = "3", ["RateLimit:ApiPerMinute"] = "100000" });
        var statuses = new List<HttpStatusCode>();

        for (var i = 0; i < 5; i++)
        {
            var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("01796000001", "WrongPassword1"));
            statuses.Add(response.StatusCode);
        }

        Assert.Equal(
            new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests },
            statuses);
    }

    [Fact]
    public async Task GeneralApiLimit_AppliesToApiCalls_ButNotHealthChecks()
    {
        using var client = ClientWithLimits(new() { ["RateLimit:ApiPerMinute"] = "2", ["RateLimit:AuthPerMinute"] = "100000" });

        // /api/auth/me is not response-cached (location lists are, and cached replies never reach
        // the limiter); unauthenticated calls are counted before authorization rejects them.
        var api = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
            api.Add((await client.GetAsync("/api/auth/me")).StatusCode);
        var health = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.Unauthorized, api[0]);
        Assert.Equal(HttpStatusCode.Unauthorized, api[1]);
        Assert.Equal(HttpStatusCode.TooManyRequests, api[2]);
        Assert.Equal(HttpStatusCode.TooManyRequests, api[3]);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, health.StatusCode);
    }

    [Fact]
    public async Task Chat_RequiresSignIn()
    {
        using var client = ClientWithLimits(new());

        var response = await client.PostAsJsonAsync("/api/chat", new { message = "hello" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Chat_IsLimitedPerSignedInUser()
    {
        using var client = ClientWithLimits(new() { ["RateLimit:ChatBurst"] = "2", ["RateLimit:ChatPerMinute"] = "1" });
        var register = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest("Chat", "Tester", "01796000002", "Password1", Role: UserRole.Requester));
        var auth = (await register.Content.ReadFromJsonAsync<AuthResponse>(_jsonOptions))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
            statuses.Add((await client.PostAsJsonAsync("/api/chat", new { message = "Can I donate?" })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, statuses[0]);
        Assert.Equal(HttpStatusCode.OK, statuses[1]);
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[2]);
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[3]);
    }

    [Fact]
    public async Task Chat_RejectsOversizedMessage()
    {
        using var client = ClientWithLimits(new());
        var register = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest("Chat", "Long", "01796000003", "Password1", Role: UserRole.Requester));
        var auth = (await register.Content.ReadFromJsonAsync<AuthResponse>(_jsonOptions))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var response = await client.PostAsJsonAsync("/api/chat", new { message = new string('a', 1001) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
