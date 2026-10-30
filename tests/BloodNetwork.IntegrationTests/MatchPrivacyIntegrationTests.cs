using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BloodNetwork.Application.DTOs;
using BloodNetwork.Domain.Enums;

namespace BloodNetwork.IntegrationTests;

/// <summary>
/// The privacy policy promises that a donor's and a requester's phone numbers are shared only after
/// the donor accepts. The mobile UI hides its Call button until then, but the API itself used to
/// return both numbers for every match, so this checks the response, not the UI.
/// </summary>
public class MatchPrivacyIntegrationTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string DonorPhone = "01798000001";
    private const string RequesterPhone = "01798000002";

    private readonly CustomWebApplicationFactory _factory;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    public MatchPrivacyIntegrationTests(CustomWebApplicationFactory factory) => _factory = factory;

    private async Task<HttpClient> SignedInAsync(string phone, UserRole role)
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest("Match", "Person", phone, "Password1", Role: role));
        var auth = (await response.Content.ReadFromJsonAsync<AuthResponse>(_jsonOptions))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    [Fact]
    public async Task PhoneNumbers_AreHiddenUntilTheDonorAccepts()
    {
        TestDataSeeder.EnsureDhakaLocations(_factory.Services);
        using var donor = await SignedInAsync(DonorPhone, UserRole.Donor);
        using var requester = await SignedInAsync(RequesterPhone, UserRole.Requester);

        var profile = await donor.PostAsJsonAsync("/api/donors/me/profile", new CreateDonorProfileRequest(
            BloodGroup.OPositive, "Male", new DateTime(1995, 5, 5), TestDataSeeder.DhakaDistrict, TestDataSeeder.GulshanUpazila,
            "Gulshan", null, null, null));
        Assert.True(profile.IsSuccessStatusCode);
        var available = await donor.PatchAsJsonAsync("/api/donors/me/availability", new ToggleAvailabilityRequest(AvailabilityStatus.Available));
        Assert.True(available.IsSuccessStatusCode);

        var created = await requester.PostAsJsonAsync("/api/blood-requests", new CreateBloodRequestRequest(
            BloodGroup.OPositive, 1, "Privacy Test Hospital", "Dhaka", TestDataSeeder.DhakaDistrict, TestDataSeeder.GulshanUpazila,
            "Gulshan 1", DateTime.UtcNow.AddDays(2), Urgency.Urgent, "Patient", "Self", RequesterPhone, "", 23.78, 90.41));
        Assert.True(created.IsSuccessStatusCode);
        var request = (await created.Content.ReadFromJsonAsync<BloodRequestDto>(_jsonOptions))!;

        // Pending: the donor must not receive the requester's number, nor the requester the donor's.
        var pendingForDonor = (await donor.GetFromJsonAsync<List<BloodRequestMatchDto>>("/api/matches/donor", _jsonOptions))!;
        var match = Assert.Single(pendingForDonor, m => m.BloodRequestId == request.Id);
        Assert.Equal(DonorResponse.Pending, match.DonorResponse);
        Assert.True(string.IsNullOrEmpty(match.RequesterPhone), "requester phone leaked to donor before acceptance");
        Assert.True(string.IsNullOrEmpty(match.DonorPhone));

        var pendingForRequester = (await requester.GetFromJsonAsync<List<BloodRequestMatchDto>>($"/api/matches/request/{request.Id}", _jsonOptions))!;
        var seenByRequester = Assert.Single(pendingForRequester);
        Assert.True(string.IsNullOrEmpty(seenByRequester.DonorPhone), "donor phone leaked to requester before acceptance");

        // Accepted: now both sides get the counterpart's number.
        var respond = await donor.PostAsJsonAsync($"/api/matches/{match.Id}/respond",
            new RespondToMatchRequest { Response = DonorResponse.Accepted });
        Assert.Equal(HttpStatusCode.OK, respond.StatusCode);

        var acceptedForDonor = (await donor.GetFromJsonAsync<List<BloodRequestMatchDto>>("/api/matches/donor", _jsonOptions))!;
        Assert.Equal(RequesterPhone, Assert.Single(acceptedForDonor, m => m.Id == match.Id).RequesterPhone);
        var acceptedForRequester = (await requester.GetFromJsonAsync<List<BloodRequestMatchDto>>($"/api/matches/request/{request.Id}", _jsonOptions))!;
        Assert.Equal(DonorPhone, Assert.Single(acceptedForRequester).DonorPhone);
    }
}

internal static class HttpClientPatchExtensions
{
    public static Task<HttpResponseMessage> PatchAsJsonAsync<T>(this HttpClient client, string uri, T value)
        => client.PatchAsync(uri, JsonContent.Create(value));
}
