using BloodNetwork.Application.DTOs;
using BloodNetwork.Application.Interfaces;
using BloodNetwork.Domain.Entities;
using BloodNetwork.Domain.Enums;
using BloodNetwork.Domain.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace BloodNetwork.Api.Controllers;

[ApiController]
[Route("api/matches")]
[Authorize]
public class MatchesController : ControllerBase
{
    private readonly IMatchingService _matchingService;
    private readonly IRepository<BloodRequest> _bloodRequestRepository;
    private readonly IRepository<User> _userRepository;
    private readonly IRepository<DonorProfile> _donorProfileRepository;
    private readonly IRepository<BloodRequestMatch> _matchRepository;
    private readonly IUnitOfWork _unitOfWork;

    public MatchesController(
        IMatchingService matchingService,
        IRepository<BloodRequest> bloodRequestRepository,
        IRepository<User> userRepository,
        IRepository<DonorProfile> donorProfileRepository,
        IRepository<BloodRequestMatch> matchRepository,
        IUnitOfWork unitOfWork)
    {
        _matchRepository = matchRepository;
        _unitOfWork = unitOfWork;
        _matchingService = matchingService;
        _bloodRequestRepository = bloodRequestRepository;
        _userRepository = userRepository;
        _donorProfileRepository = donorProfileRepository;
    }

    [HttpGet("request/{requestId}")]
    public async Task<IActionResult> GetMatchesForRequest(Guid requestId)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        var bloodRequest = await _bloodRequestRepository.GetByIdAsync(requestId);
        if (bloodRequest == null) return NotFound();

        var isOwner = bloodRequest.RequesterId == userId.Value;
        var isAdmin = User.IsInRole("Admin");

        if (!isOwner && !isAdmin)
            return Forbid();

        var matches = await _matchingService.GetMatchesForRequestAsync(requestId);
        var dtos = await MapMatchesToDtosAsync(matches);
        return Ok(dtos);
    }

    [HttpGet("donor")]
    public async Task<IActionResult> GetMatchesForDonor()
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        var matches = await _matchingService.GetMatchesForDonorAsync(userId.Value);
        var dtos = await MapMatchesToDtosAsync(matches);
        return Ok(dtos);
    }

    [HttpGet("{matchId}")]
    public async Task<IActionResult> GetMatch(Guid matchId)
    {
        var match = await _matchingService.GetMatchByIdAsync(matchId);
        if (match == null) return NotFound();

        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        if (match.DonorId != userId.Value && !User.IsInRole("Admin"))
        {
            var bloodRequest = await _bloodRequestRepository.GetByIdAsync(match.BloodRequestId);
            if (bloodRequest == null || bloodRequest.RequesterId != userId.Value)
                return Forbid();
        }

        var dtos = await MapMatchesToDtosAsync(new[] { match });
        return Ok(dtos.FirstOrDefault());
    }

    [HttpPost("{matchId}/respond")]
    public async Task<IActionResult> RespondToMatch(Guid matchId, [FromBody] RespondToMatchRequest request)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        var match = await _matchingService.RespondToMatchAsync(matchId, userId.Value, request.Response);
        if (match == null) return NotFound();

        var dtos = await MapMatchesToDtosAsync(new[] { match });
        return Ok(dtos.FirstOrDefault());
    }

    /// <summary>
    /// "I can donate": a donor offers to help with an open request they found in the nearby list,
    /// without having been matched automatically. It works exactly like accepting a match: the
    /// requester is notified and both phone numbers become visible to each other.
    /// </summary>
    [HttpPost("request/{requestId}/volunteer")]
    public async Task<IActionResult> Volunteer(Guid requestId)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        var profile = await _donorProfileRepository.FirstOrDefaultAsync(p => p.UserId == userId.Value);
        if (profile == null)
            return BadRequest(new { success = false, message = "Create your donor profile first." });
        if (profile.AvailabilityStatus == AvailabilityStatus.RecentlyDonated)
            return BadRequest(new { success = false, message = "You donated recently. Donors need a 90-day gap between donations." });

        var bloodRequest = await _bloodRequestRepository.GetByIdAsync(requestId);
        if (bloodRequest == null) return NotFound();
        if (bloodRequest.RequesterId == userId.Value)
            return BadRequest(new { success = false, message = "This is your own request." });
        if (bloodRequest.Status != RequestStatus.Open && bloodRequest.Status != RequestStatus.PartiallyFulfilled)
            return BadRequest(new { success = false, message = "This request is no longer open." });
        if (!CanDonateTo(profile.BloodGroup, bloodRequest.BloodGroup))
            return BadRequest(new { success = false, message = $"Your blood group ({profile.BloodGroup.ToLabel()}) can't be given for {bloodRequest.BloodGroup.ToLabel()}." });

        var existing = await _matchRepository.FirstOrDefaultAsync(m => m.BloodRequestId == requestId && m.DonorId == userId.Value);
        if (existing == null)
        {
            existing = new BloodRequestMatch
            {
                BloodRequestId = requestId,
                DonorId = userId.Value,
                MatchScore = 50,
                DonorResponse = DonorResponse.Pending,
                ContactedAt = DateTime.UtcNow,
            };
            await _matchRepository.AddAsync(existing);
            await _unitOfWork.SaveChangesAsync();
        }
        else if (existing.DonorResponse == DonorResponse.Accepted)
        {
            var current = await MapMatchesToDtosAsync(new[] { existing });
            return Ok(current.FirstOrDefault());
        }

        // Reuses the normal accept path, so the requester gets the same notification.
        var match = await _matchingService.RespondToMatchAsync(existing.Id, userId.Value, DonorResponse.Accepted);
        if (match == null) return NotFound();
        var dtos = await MapMatchesToDtosAsync(new[] { match });
        return Ok(dtos.FirstOrDefault());
    }

    /// <summary>Red-cell donation compatibility (donor group -> recipient groups).</summary>
    private static bool CanDonateTo(BloodGroup donor, BloodGroup recipient)
    {
        bool donorNeg = donor is BloodGroup.ANegative or BloodGroup.BNegative or BloodGroup.ABNegative or BloodGroup.ONegative;
        bool recipNeg = recipient is BloodGroup.ANegative or BloodGroup.BNegative or BloodGroup.ABNegative or BloodGroup.ONegative;
        if (!donorNeg && recipNeg) return false; // Rh+ blood can't go to an Rh- patient
        string Abo(BloodGroup g) => g switch
        {
            BloodGroup.APositive or BloodGroup.ANegative => "A",
            BloodGroup.BPositive or BloodGroup.BNegative => "B",
            BloodGroup.ABPositive or BloodGroup.ABNegative => "AB",
            _ => "O",
        };
        var d = Abo(donor);
        var r = Abo(recipient);
        return d == "O" || d == r || r == "AB";
    }

    [HttpPost("request/{requestId}/trigger-match")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> TriggerMatching(Guid requestId)
    {
        var matches = await _matchingService.MatchRequestAsync(requestId);
        var dtos = await MapMatchesToDtosAsync(matches, revealPhones: true);
        return Ok(new { MatchCount = dtos.Count, Matches = dtos });
    }

    private Guid? GetUserId()
    {
        var claim = User.FindFirst(ClaimTypes.NameIdentifier);
        return claim != null && Guid.TryParse(claim.Value, out var userId) ? userId : null;
    }

    /// <summary>
    /// The donor's and the requester's phone numbers are only included once the donor has accepted the
    /// match (the privacy policy promises this). Before that, anyone reading the API response - not
    /// just the app's UI, which merely hides its Call button - could collect numbers from pending or
    /// declined matches. <paramref name="revealPhones"/> is for the admin-only endpoint.
    /// </summary>
    private async Task<List<BloodRequestMatchDto>> MapMatchesToDtosAsync(IReadOnlyList<BloodRequestMatch> matches, bool revealPhones = false)
    {
        if (matches.Count == 0) return new List<BloodRequestMatchDto>();

        var donorIds = matches.Select(m => m.DonorId).Distinct().ToList();
        var requestIds = matches.Select(m => m.BloodRequestId).Distinct().ToList();

        var users = await _userRepository.Query()
            .Where(u => donorIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FirstName, u.LastName, u.PhoneNumber })
            .ToListAsync();

        var profiles = await _donorProfileRepository.Query()
            .Where(p => donorIds.Contains(p.UserId))
            .Select(p => new { p.UserId, p.BloodGroup })
            .ToListAsync();

        var requests = await _bloodRequestRepository.Query()
            .Where(r => requestIds.Contains(r.Id))
            .Select(r => new
            {
                r.Id, r.HospitalName, r.RequesterId, r.BloodGroup, r.UnitsRequired, r.Urgency, r.RequiredBy, r.Status, r.Area,
                DistrictName = r.District.Name,
                UpazilaName = r.Upazila.Name,
            })
            .ToListAsync();

        var requesterIds = requests.Select(r => r.RequesterId).Distinct().ToList();
        var requesters = await _userRepository.Query()
            .Where(u => requesterIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FirstName, u.LastName, u.PhoneNumber })
            .ToListAsync();

        var userLookup = users.ToDictionary(u => u.Id);
        var profileLookup = profiles.ToDictionary(p => p.UserId);
        var requestLookup = requests.ToDictionary(r => r.Id);
        var requesterLookup = requesters.ToDictionary(u => u.Id);

        return matches.Select(match =>
        {
            userLookup.TryGetValue(match.DonorId, out var user);
            profileLookup.TryGetValue(match.DonorId, out var profile);
            requestLookup.TryGetValue(match.BloodRequestId, out var bloodReq);
            var requester = bloodReq != null && requesterLookup.TryGetValue(bloodReq.RequesterId, out var r) ? r : null;

            return new BloodRequestMatchDto
            {
                Id = match.Id,
                BloodRequestId = match.BloodRequestId,
                DonorId = match.DonorId,
                DonorName = user != null ? $"{user.FirstName} {user.LastName}" : "Unknown",
                DonorPhone = (revealPhones || match.DonorResponse == DonorResponse.Accepted) ? (user?.PhoneNumber ?? string.Empty) : string.Empty,
                DonorBloodGroup = profile?.BloodGroup.ToString() ?? "Unknown",
                HospitalName = bloodReq?.HospitalName ?? string.Empty,
                RequestBloodGroup = bloodReq?.BloodGroup.ToLabel() ?? string.Empty,
                UnitsRequired = bloodReq?.UnitsRequired ?? 0,
                Urgency = bloodReq?.Urgency,
                RequiredBy = bloodReq?.RequiredBy,
                RequestLocation = bloodReq == null ? string.Empty : string.Join(", ",
                    new[] { bloodReq.Area, bloodReq.UpazilaName, bloodReq.DistrictName }.Where(s => !string.IsNullOrWhiteSpace(s))),
                RequestStatus = bloodReq?.Status,
                RequesterId = bloodReq?.RequesterId,
                RequesterName = requester != null ? $"{requester.FirstName} {requester.LastName}" : string.Empty,
                RequesterPhone = (revealPhones || match.DonorResponse == DonorResponse.Accepted) ? (requester?.PhoneNumber ?? string.Empty) : string.Empty,
                MatchScore = match.MatchScore,
                DistanceKm = match.DistanceKm,
                DonorResponse = match.DonorResponse,
                ContactedAt = match.ContactedAt,
                RespondedAt = match.RespondedAt,
                AcceptedAt = match.AcceptedAt,
                DeclinedAt = match.DeclinedAt,
                CreatedAt = match.CreatedAt
            };
        }).ToList();
    }
}
