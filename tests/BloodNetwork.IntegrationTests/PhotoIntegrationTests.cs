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

public class PhotoIntegrationTests : IClassFixture<CustomWebApplicationFactory>
{
    // Smallest thing the server accepts: JPEG start marker ... end marker.
    private static readonly byte[] TinyJpeg =
    {
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01,
        0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9,
    };

    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    public PhotoIntegrationTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private async Task<AuthResponse> RegisterAsync(string phone)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest("Photo", "User", phone, "Password1", Role: UserRole.Donor));
        var auth = (await response.Content.ReadFromJsonAsync<AuthResponse>(_jsonOptions))!;
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }

    private static ByteArrayContent Body(byte[] bytes, string contentType = "image/jpeg")
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return content;
    }

    private async Task<string> UploadAsync(byte[] bytes)
    {
        var response = await _client.PutAsync("/api/photos/me", Body(bytes));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("photoUrl").GetString()!;
    }

    [Fact]
    public async Task Upload_ValidJpeg_IsStoredServedPubliclyAndLinkedToUser()
    {
        var auth = await RegisterAsync("01797000001");

        var photoUrl = await UploadAsync(TinyJpeg);

        Assert.Contains($"/api/photos/{auth.User.Id}", photoUrl);
        using var anonymous = _factory.CreateClient();
        var served = await anonymous.GetAsync($"/api/photos/{auth.User.Id}");
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("image/jpeg", served.Content.Headers.ContentType?.MediaType);
        Assert.Equal(TinyJpeg, await served.Content.ReadAsByteArrayAsync());
        Assert.Contains("nosniff", served.Headers.GetValues("X-Content-Type-Options"));
        Assert.NotNull(served.Headers.ETag);

        var me = await _client.GetFromJsonAsync<UserDto>("/api/auth/me", _jsonOptions);
        Assert.Equal(photoUrl, me!.PhotoUrl);
    }

    [Fact]
    public async Task Upload_NotAJpeg_Returns400()
    {
        await RegisterAsync("01797000002");
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0xFF, 0xD9 };

        var response = await _client.PutAsync("/api/photos/me", Body(png));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Upload_WrongContentType_Returns415()
    {
        await RegisterAsync("01797000003");

        var response = await _client.PutAsync("/api/photos/me", Body(TinyJpeg, "image/png"));

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task Upload_TooLarge_Returns413()
    {
        await RegisterAsync("01797000004");
        var big = new byte[IUserPhotoService.MaxBytes + 1];
        big[0] = 0xFF; big[1] = 0xD8; big[2] = 0xFF; big[^2] = 0xFF; big[^1] = 0xD9;

        var response = await _client.PutAsync("/api/photos/me", Body(big));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Upload_Anonymous_Returns401()
    {
        using var anonymous = _factory.CreateClient();

        var response = await anonymous.PutAsync("/api/photos/me", Body(TinyJpeg));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Get_UserWithoutPhoto_Returns404()
    {
        using var anonymous = _factory.CreateClient();

        var response = await anonymous.GetAsync($"/api/photos/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Remove_DeletesPhotoAndClearsUrl()
    {
        var auth = await RegisterAsync("01797000005");
        await UploadAsync(TinyJpeg);

        var response = await _client.DeleteAsync("/api/photos/me");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/photos/{auth.User.Id}")).StatusCode);
        var me = await _client.GetFromJsonAsync<UserDto>("/api/auth/me", _jsonOptions);
        Assert.Null(me!.PhotoUrl);
    }

    [Fact]
    public async Task UpdateProfile_WithExternalPhotoLink_IsRejected()
    {
        var auth = await RegisterAsync("01797000006");

        var response = await _client.PutAsJsonAsync("/api/auth/profile",
            new UpdateProfileRequest("", NewPhotoUrl: "https://tracker.example/pixel.png"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var me = await _client.GetFromJsonAsync<UserDto>("/api/auth/me", _jsonOptions);
        Assert.Null(me!.PhotoUrl);
    }

    [Fact]
    public async Task DeleteAccount_RemovesThePhoto()
    {
        var auth = await RegisterAsync("01797000007");
        await UploadAsync(TinyJpeg);

        var response = await _client.PostAsJsonAsync("/api/auth/delete-account", new DeleteAccountRequest("Password1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BloodNetworkDbContext>();
        Assert.Equal(0, await db.Set<UserPhoto>().CountAsync(p => p.UserId == auth.User.Id));
        using var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/photos/{auth.User.Id}")).StatusCode);
    }
}
