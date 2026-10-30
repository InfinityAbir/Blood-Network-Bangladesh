using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BloodNetwork.Application.DTOs;
using BloodNetwork.Application.Interfaces;
using BloodNetwork.Domain.Entities;
using BloodNetwork.Domain.Enums;
using BloodNetwork.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BloodNetwork.IntegrationTests;

public class AccountDeletionIntegrationTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string Password = "Password1";

    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    public AccountDeletionIntegrationTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private async Task<AuthResponse> RegisterAsync(string phone, UserRole role)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest("Delete", "Me", phone, Password, Role: role));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>(_jsonOptions))!;
    }

    private void SignInAs(string accessToken)
        => _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

    private Task<HttpResponseMessage> DeleteAsync(string password)
        => _client.PostAsJsonAsync("/api/auth/delete-account", new DeleteAccountRequest(password));

    [Fact]
    public async Task DeleteAccount_WithoutToken_ReturnsUnauthorized()
    {
        using var anonymous = _factory.CreateClient();

        var response = await anonymous.PostAsJsonAsync("/api/auth/delete-account", new DeleteAccountRequest(Password));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task DeleteAccount_WrongPassword_Returns400AndKeepsAccount()
    {
        var auth = await RegisterAsync("01795000001", UserRole.Requester);
        SignInAs(auth.AccessToken);

        var response = await DeleteAsync("not-the-password");

        // 400, not 401: the app treats 401 as an expired session and would sign the user out.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BloodNetworkDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == auth.User.Id);
        Assert.False(user.IsDeleted);
        Assert.Equal("Delete", user.FirstName);
    }

    [Fact]
    public async Task DeleteAccount_CorrectPassword_RemovesRequestsAndAnonymisesUser()
    {
        TestDataSeeder.EnsureDhakaLocations(_factory.Services);
        var auth = await RegisterAsync("01795000002", UserRole.Requester);
        SignInAs(auth.AccessToken);
        var created = await _client.PostAsJsonAsync("/api/blood-requests", new CreateBloodRequestRequest(
            BloodGroup.APositive, 1, "Test Hospital", "Dhaka", TestDataSeeder.DhakaDistrict, TestDataSeeder.GulshanUpazila,
            "Gulshan 1", DateTime.UtcNow.AddDays(2), Urgency.Urgent, "Patient Name", "Self", "01795000002", "", 23.78, 90.41));
        Assert.True(created.IsSuccessStatusCode);

        var response = await DeleteAsync(Password);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BloodNetworkDbContext>();
        Assert.Equal(0, await db.BloodRequests.IgnoreQueryFilters().CountAsync(r => r.RequesterId == auth.User.Id));
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == auth.User.Id);
        Assert.True(user.IsDeleted);
        Assert.False(user.IsActive);
        Assert.Equal("Deleted", user.FirstName);
        Assert.Equal("User", user.LastName);
        Assert.StartsWith("del-", user.PhoneNumber);
        Assert.True(user.PhoneNumber.Length <= 20);
        Assert.Null(user.Email);
        Assert.Null(user.PhotoUrl);

        // The old credentials no longer work, and the phone number is free to register again.
        var login = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest("01795000002", Password));
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
    }

    [Fact]
    public async Task DeleteAccount_Donor_RemovesProfileTokensAndRevokesSession()
    {
        TestDataSeeder.EnsureDhakaLocations(_factory.Services);
        var auth = await RegisterAsync("01795000003", UserRole.Donor);
        SignInAs(auth.AccessToken);
        var profile = await _client.PostAsJsonAsync("/api/donors/me/profile", new CreateDonorProfileRequest(
            BloodGroup.OPositive, "Male", new DateTime(1995, 5, 5), TestDataSeeder.DhakaDistrict, TestDataSeeder.GulshanUpazila,
            "Gulshan", null, null, null));
        Assert.True(profile.IsSuccessStatusCode);
        var push = await _client.PostAsJsonAsync("/api/push/tokens", new RegisterPushTokenRequest("fcm-delete-account-token-abcdef123456"));
        Assert.True(push.IsSuccessStatusCode);

        var deletedAfter = DateTime.UtcNow;
        var response = await DeleteAsync(Password);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BloodNetworkDbContext>();
        Assert.Equal(0, await db.DonorProfiles.IgnoreQueryFilters().CountAsync(p => p.UserId == auth.User.Id));
        Assert.Equal(0, await db.DeviceTokens.IgnoreQueryFilters().CountAsync(t => t.UserId == auth.User.Id));
        // Only what existed at deletion time is asserted: the in-memory database is shared with
        // other test classes running in parallel, which may add notifications of their own later.
        var leftoverNotifications = await db.Notifications.IgnoreQueryFilters()
            .Where(n => n.UserId == auth.User.Id && n.CreatedAt <= deletedAfter)
            .Select(n => n.Type + ": " + n.Title)
            .ToListAsync();
        Assert.True(leftoverNotifications.Count == 0, "Notifications left: " + string.Join("; ", leftoverNotifications));
        Assert.Equal(0, await db.RefreshTokens.IgnoreQueryFilters().CountAsync(t => t.UserId == auth.User.Id));

        using var anonymous = _factory.CreateClient();
        var refresh = await anonymous.PostAsJsonAsync("/api/auth/refresh", new RefreshTokenRequest(auth.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
    }

    [Fact]
    public async Task DeleteAccount_Admin_IsRefused()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BloodNetworkDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();
            db.Users.Add(new User
            {
                FirstName = "Site",
                LastName = "Admin",
                PhoneNumber = "01795000004",
                PasswordHash = hasher.HashPassword(Password),
                Role = UserRole.Admin,
                IsActive = true,
                IsPhoneVerified = true
            });
            await db.SaveChangesAsync();
        }
        var login = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest("01795000004", Password));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var auth = (await login.Content.ReadFromJsonAsync<AuthResponse>(_jsonOptions))!;
        SignInAs(auth.AccessToken);

        var response = await DeleteAsync(Password);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var verify = _factory.Services.CreateScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<BloodNetworkDbContext>();
        Assert.False((await verifyDb.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == auth.User.Id)).IsDeleted);
    }
}
