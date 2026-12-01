using System.Text.Json;
using BloodNetwork.Application.Common;
using BloodNetwork.Application.DTOs;
using BloodNetwork.Application.Interfaces;
using BloodNetwork.Domain.Entities;
using BloodNetwork.Domain.Enums;
using BloodNetwork.Domain.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BloodNetwork.Application.Services;

public class DonorService
{
    private readonly IRepository<DonorProfile> _donorProfileRepository;
    private readonly IRepository<User> _userRepository;
    private readonly IRepository<District> _districtRepository;
    private readonly IRepository<Upazila> _upazilaRepository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IMapService _mapService;
    private readonly INotificationService _notificationService;
    private readonly IRepository<BloodRequest> _bloodRequestRepository;
    private readonly IRepository<BloodRequestMatch> _matchRepository;
    private readonly IMatchingService _matchingService;
    private readonly ILogger<DonorService> _logger;

    private const double AvailabilityNotifyRadiusKm = 10;
    private const int AvailabilityNotifyMaxRequesters = 20;

    private readonly ISystemSettingsService _systemSettingsService;

    public DonorService(
        IRepository<DonorProfile> donorProfileRepository,
        IRepository<User> userRepository,
        IRepository<District> districtRepository,
        IRepository<Upazila> upazilaRepository,
        IUnitOfWork unitOfWork,
        IMapService mapService,
        INotificationService notificationService,
        IRepository<BloodRequest> bloodRequestRepository,
        IRepository<BloodRequestMatch> matchRepository,
        IMatchingService matchingService,
        ILogger<DonorService> logger,
        ISystemSettingsService systemSettingsService)
    {
        _donorProfileRepository = donorProfileRepository;
        _userRepository = userRepository;
        _districtRepository = districtRepository;
        _upazilaRepository = upazilaRepository;
        _unitOfWork = unitOfWork;
        _mapService = mapService;
        _notificationService = notificationService;
        _bloodRequestRepository = bloodRequestRepository;
        _matchRepository = matchRepository;
        _matchingService = matchingService;
        _logger = logger;
        _systemSettingsService = systemSettingsService;
    }

    private async Task<bool> IsWithinRecentDonationWindowAsync(DateTime? lastDonationDate)
    {
        if (!lastDonationDate.HasValue) return false;
        var settings = await _systemSettingsService.GetAppSettingsAsync();
        return (DateTime.UtcNow - lastDonationDate.Value).TotalDays < settings.MinimumDonationIntervalDays;
    }

    public async Task<Result<DonorProfileDto>> CreateProfileAsync(Guid userId, CreateDonorProfileRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var existingProfile = await _donorProfileRepository.FirstOrDefaultAsync(
                p => p.UserId == userId, cancellationToken);

            if (existingProfile is not null)
                return Result<DonorProfileDto>.Failure("Donor profile already exists");

            var user = await _userRepository.GetByIdAsync(userId, cancellationToken);
            if (user is null)
                return Result<DonorProfileDto>.Failure("User not found");

            var district = await _districtRepository.GetByIdAsync(request.DistrictId, cancellationToken);
            if (district is null)
                return Result<DonorProfileDto>.Failure("Invalid district");

            var upazila = await _upazilaRepository.GetByIdAsync(request.UpazilaId, cancellationToken);
            if (upazila is null)
                return Result<DonorProfileDto>.Failure("Invalid upazila");

            if (upazila.DistrictId != request.DistrictId)
                return Result<DonorProfileDto>.Failure("Upazila does not belong to district");

            var isWithinWindow = await IsWithinRecentDonationWindowAsync(request.LastDonationDate);
            var profile = new DonorProfile
            {
                UserId = userId,
                BloodGroup = request.BloodGroup,
                Gender = request.Gender,
                DateOfBirth = request.DateOfBirth,
                DistrictId = request.DistrictId,
                UpazilaId = request.UpazilaId,
                Area = request.Area,
                CustomAddress = request.CustomAddress,
                Latitude = request.Latitude,
                Longitude = request.Longitude,
                LastDonationDate = request.LastDonationDate,
                AvailabilityStatus = isWithinWindow
                    ? AvailabilityStatus.RecentlyDonated
                    : AvailabilityStatus.Available,
                VerificationStatus = VerificationStatus.Unverified,
                LastProfileConfirmedAt = DateTime.UtcNow
            };

            await _donorProfileRepository.AddAsync(profile, cancellationToken);

            if (user.Role == UserRole.Requester)
                user.Role = UserRole.Donor;

            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return Result<DonorProfileDto>.Success(MapToDto(profile, district.Name, upazila.Name));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CreateProfile failed for user {UserId}", userId);
            return Result<DonorProfileDto>.Failure($"Profile create failed: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    public async Task<Result<DonorProfileDto>> UpdateProfileAsync(Guid userId, UpdateDonorProfileRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var profile = await _donorProfileRepository.FirstOrDefaultAsync(
                p => p.UserId == userId, cancellationToken);

            if (profile is null)
                return Result<DonorProfileDto>.Failure("Donor profile not found");

            var district = await _districtRepository.GetByIdAsync(request.DistrictId, cancellationToken);
            if (district is null)
                return Result<DonorProfileDto>.Failure("Invalid district");

            var upazila = await _upazilaRepository.GetByIdAsync(request.UpazilaId, cancellationToken);
            if (upazila is null)
                return Result<DonorProfileDto>.Failure("Invalid upazila");

            if (upazila.DistrictId != request.DistrictId)
                return Result<DonorProfileDto>.Failure("Upazila does not belong to district");

            profile.BloodGroup = request.BloodGroup;
            profile.Gender = request.Gender;
            profile.DateOfBirth = request.DateOfBirth;
            profile.DistrictId = request.DistrictId;
            profile.UpazilaId = request.UpazilaId;
            profile.Area = request.Area;
            profile.CustomAddress = request.CustomAddress;
            profile.Latitude = request.Latitude;
            profile.Longitude = request.Longitude;
            // Downgrade to RecentlyDonated whenever the (possibly just-edited) date falls inside
            // the cooldown, unless the donor has manually marked themselves Unavailable for some
            // other reason — that stronger manual choice shouldn't get silently overwritten.
            // Conversely, auto-promote back to Available once the cooldown passes, but only if
            // this same auto-logic was what set RecentlyDonated in the first place.
            var wasWithinWindow = await IsWithinRecentDonationWindowAsync(profile.LastDonationDate);
            profile.LastDonationDate = request.LastDonationDate;
            profile.UpdatedAt = DateTime.UtcNow;
            profile.LastProfileConfirmedAt = DateTime.UtcNow;

            var isWithinWindow = await IsWithinRecentDonationWindowAsync(profile.LastDonationDate);
            if (isWithinWindow && profile.AvailabilityStatus != AvailabilityStatus.Unavailable)
            {
                profile.AvailabilityStatus = AvailabilityStatus.RecentlyDonated;
            }
            else if (!isWithinWindow && wasWithinWindow && profile.AvailabilityStatus == AvailabilityStatus.RecentlyDonated)
            {
                profile.AvailabilityStatus = AvailabilityStatus.Available;
            }
            // G6: enforce confirmation freshness (dynamic)
            var settings = await _systemSettingsService.GetAppSettingsAsync();
            if (profile.LastProfileConfirmedAt.HasValue && (DateTime.UtcNow - profile.LastProfileConfirmedAt.Value).TotalDays > settings.DonorProfileConfirmationDays)
            {
                profile.AvailabilityStatus = AvailabilityStatus.Unknown;
            }

            await _unitOfWork.SaveChangesAsync(cancellationToken);

            return Result<DonorProfileDto>.Success(MapToDto(profile, district.Name, upazila.Name));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "UpdateProfile failed for user {UserId}", userId);
            return Result<DonorProfileDto>.Failure($"Profile update failed: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    public async Task<Result<DonorProfileDto>> GetMyProfileAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        try
        {
            var profile = await _donorProfileRepository.FirstOrDefaultAsync(
                p => p.UserId == userId, cancellationToken);

            if (profile is null)
                return Result<DonorProfileDto>.Failure("Donor profile not found");

            // G6: auto-downgrade stale profiles to Unknown (dynamic)
            var settingsStale = await _systemSettingsService.GetAppSettingsAsync();
            if (profile.LastProfileConfirmedAt.HasValue && (DateTime.UtcNow - profile.LastProfileConfirmedAt.Value).TotalDays > settingsStale.DonorProfileConfirmationDays
                && profile.AvailabilityStatus != AvailabilityStatus.Unknown && profile.AvailabilityStatus != AvailabilityStatus.Unavailable)
            {
                profile.AvailabilityStatus = AvailabilityStatus.Unknown;
                profile.UpdatedAt = DateTime.UtcNow;
                await _unitOfWork.SaveChangesAsync(cancellationToken);
            }

            var district = await _districtRepository.GetByIdAsync(profile.DistrictId, cancellationToken);
            var upazila = await _upazilaRepository.GetByIdAsync(profile.UpazilaId, cancellationToken);

            return Result<DonorProfileDto>.Success(MapToDto(profile, district?.Name, upazila?.Name));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetMyProfile failed for user {UserId}", userId);
            return Result<DonorProfileDto>.Failure($"Profile load failed: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    public async Task<Result<DonorProfileDto>> ToggleAvailabilityAsync(Guid userId, ToggleAvailabilityRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var profile = await _donorProfileRepository.FirstOrDefaultAsync(
                p => p.UserId == userId, cancellationToken);

            if (profile is null)
                return Result<DonorProfileDto>.Failure("Donor profile not found");

            var settingsToggle = await _systemSettingsService.GetAppSettingsAsync();
            if (request.AvailabilityStatus == AvailabilityStatus.Available && await IsWithinRecentDonationWindowAsync(profile.LastDonationDate))
            {
                return Result<DonorProfileDto>.Failure(
                    $"You donated on {profile.LastDonationDate:yyyy-MM-dd} — donors need to wait {settingsToggle.MinimumDonationIntervalDays} days before donating again.");
            }

            // G6: enforce profile confirmation freshness (dynamic)
            if (profile.LastProfileConfirmedAt.HasValue && (DateTime.UtcNow - profile.LastProfileConfirmedAt.Value).TotalDays > settingsToggle.DonorProfileConfirmationDays)
            {
                profile.AvailabilityStatus = AvailabilityStatus.Unknown;
            }

            profile.AvailabilityStatus = request.AvailabilityStatus;
            profile.UpdatedAt = DateTime.UtcNow;

            await _unitOfWork.SaveChangesAsync(cancellationToken);

            if (request.AvailabilityStatus == AvailabilityStatus.Available)
            {
                IReadOnlyList<BloodRequest> openRequests = Array.Empty<BloodRequest>();
                try
                {
                    openRequests = await _bloodRequestRepository.FindAsync(
                        r => (r.Status == RequestStatus.Open || r.Status == RequestStatus.PartiallyFulfilled) &&
                             r.BloodGroup == profile.BloodGroup,
                        cancellationToken);

                    // Inline rather than fire-and-forget: a detached task has nothing holding
                    // the instance open once the response is sent, so the host is free to
                    // suspend an idle container and freeze the task on its outbound call to
                    // FCM — the match is recorded but the push never leaves. Same reason as
                    // in BloodRequestService.CreateAsync.
                    foreach (var openRequest in openRequests)
                    {
                        try
                        {
                            await _matchingService.MatchRequestAsync(openRequest.Id);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Matching failed for request {RequestId}", openRequest.Id);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Matching trigger failed for user {UserId} but availability was updated", userId);
                }

                try
                {
                    await NotifyRequestersOfAvailabilityAsync(userId, profile, openRequests, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Availability notify failed for user {UserId} but availability was updated", userId);
                }
            }

            var district = await _districtRepository.GetByIdAsync(profile.DistrictId, cancellationToken);
            var upazila = await _upazilaRepository.GetByIdAsync(profile.UpazilaId, cancellationToken);

            return Result<DonorProfileDto>.Success(MapToDto(profile, district?.Name, upazila?.Name));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ToggleAvailability failed for user {UserId}", userId);
            return Result<DonorProfileDto>.Failure($"Toggle failed: {ex.Message}");
        }
    }

    public async Task<Result<PagedResult<PublicDonorDto>>> SearchDonorsAsync(DonorSearchRequest request, CancellationToken cancellationToken = default)
    {
        var query = _donorProfileRepository.Query()
            .Where(p => p.VerificationStatus == VerificationStatus.Verified)
            .Where(p => _userRepository.Query().Any(u => u.Id == p.UserId && u.IsActive));

        if (request.BloodGroup.HasValue)
            query = query.Where(p => p.BloodGroup == request.BloodGroup.Value);
        if (request.DistrictId.HasValue)
            query = query.Where(p => p.DistrictId == request.DistrictId.Value);
        if (request.UpazilaId.HasValue)
            query = query.Where(p => p.UpazilaId == request.UpazilaId.Value);
        if (request.AvailabilityStatus.HasValue)
            query = query.Where(p => p.AvailabilityStatus == request.AvailabilityStatus.Value);

        var totalCount = await _donorProfileRepository.CountAsync(query);

        List<DonorProfile> items;
        if (request.Latitude.HasValue && request.Longitude.HasValue)
        {
            // "Nearest first" has to be sorted before paging; sorting only the current page (as before)
            // showed whoever signed up first, then re-ordered just those 20. Distances are computed in
            // memory, so cap the candidate set; a district/blood-group filter keeps it small anyway.
            var candidates = await _donorProfileRepository.ToListAsync(query.OrderBy(p => p.CreatedAt).Take(1000));
            double Dist(DonorProfile p) => p.Latitude.HasValue && p.Longitude.HasValue
                ? _mapService.CalculateDistanceKm(request.Latitude.Value, request.Longitude.Value, p.Latitude.Value, p.Longitude.Value)
                : double.MaxValue;
            items = candidates.OrderBy(Dist).Skip((request.Page - 1) * request.PageSize).Take(request.PageSize).ToList();
        }
        else
        {
            items = (await _donorProfileRepository.ToListAsync(
                query.OrderBy(p => p.CreatedAt).Skip((request.Page - 1) * request.PageSize).Take(request.PageSize))).ToList();
        }

        var userIds = items.Select(p => p.UserId).ToList();
        var districtIds = items.Select(p => p.DistrictId).Distinct().ToList();
        var upazilaIds = items.Select(p => p.UpazilaId).Distinct().ToList();

        var users = await _userRepository.ToListAsync(_userRepository.Query().Where(u => userIds.Contains(u.Id)));
        var userLookup = users.ToDictionary(u => u.Id);

        var districts = await _districtRepository.ToListAsync(_districtRepository.Query().Where(d => districtIds.Contains(d.Id)));
        var districtLookup = districts.ToDictionary(d => d.Id);

        var upazilas = await _upazilaRepository.ToListAsync(_upazilaRepository.Query().Where(u => upazilaIds.Contains(u.Id)));
        var upazilaLookup = upazilas.ToDictionary(u => u.Id);

        var publicDonors = new List<PublicDonorDto>();
        foreach (var item in items)
        {
            userLookup.TryGetValue(item.UserId, out var user);
            districtLookup.TryGetValue(item.DistrictId, out var district);
            upazilaLookup.TryGetValue(item.UpazilaId, out var upazila);

            double? distance = null;
            if (request.Latitude.HasValue && request.Longitude.HasValue &&
                item.Latitude.HasValue && item.Longitude.HasValue)
            {
                distance = _mapService.CalculateDistanceKm(
                    request.Latitude.Value, request.Longitude.Value,
                    item.Latitude.Value, item.Longitude.Value);
            }

            publicDonors.Add(new PublicDonorDto(
                item.Id,
                user?.FirstName ?? string.Empty,
                item.BloodGroup,
                district?.Name ?? string.Empty,
                upazila?.Name ?? string.Empty,
                item.Area,
                item.AvailabilityStatus,
                item.VerificationStatus,
                distance,
                user?.PhotoUrl,
                item.DistrictId,
                item.UpazilaId
            ));
        }

        if (request.Latitude.HasValue && request.Longitude.HasValue)
        {
            publicDonors = publicDonors
                .OrderBy(d => d.DistanceKm ?? double.MaxValue)
                .ToList();
        }

        return Result<PagedResult<PublicDonorDto>>.Success(new PagedResult<PublicDonorDto>
        {
            Items = publicDonors,
            TotalCount = totalCount,
            Page = request.Page,
            PageSize = request.PageSize
        });
    }

    /// <summary>
    /// When a donor becomes available, tells requesters who already matched this donor (and are
    /// still open) plus nearby (~10km) compatible open requesters — capped and deduped — so they
    /// know a donor just became reachable. Deliberately scoped narrower than "everyone in the
    /// district" to avoid notification spam.
    /// </summary>
    private async Task NotifyRequestersOfAvailabilityAsync(
        Guid donorUserId, DonorProfile profile, IReadOnlyList<BloodRequest> nearbyCandidateRequests, CancellationToken cancellationToken)
    {
        var recipients = new Dictionary<Guid, BloodRequest>();

        var myMatches = await _matchRepository.FindAsync(
            m => m.DonorId == donorUserId && m.DonorResponse != DonorResponse.Declined, cancellationToken);
        var matchedRequestIds = myMatches.Select(m => m.BloodRequestId).Distinct().ToList();
        if (matchedRequestIds.Count > 0)
        {
            var matchedRequests = await _bloodRequestRepository.FindAsync(
                r => matchedRequestIds.Contains(r.Id) && (r.Status == RequestStatus.Open || r.Status == RequestStatus.PartiallyFulfilled),
                cancellationToken);
            foreach (var r in matchedRequests)
            {
                if (r.RequesterId != donorUserId) recipients.TryAdd(r.RequesterId, r);
            }
        }

        if (profile.Latitude.HasValue && profile.Longitude.HasValue)
        {
            foreach (var r in nearbyCandidateRequests)
            {
                if (recipients.Count >= AvailabilityNotifyMaxRequesters) break;
                if (r.RequesterId == donorUserId || !r.Latitude.HasValue || !r.Longitude.HasValue) continue;

                var distance = _mapService.CalculateDistanceKm(profile.Latitude.Value, profile.Longitude.Value, r.Latitude.Value, r.Longitude.Value);
                if (distance <= AvailabilityNotifyRadiusKm) recipients.TryAdd(r.RequesterId, r);
            }
        }

        if (recipients.Count == 0) return;

        var metadata = JsonSerializer.Serialize(new
        {
            bloodGroup = profile.BloodGroup.ToString(),
            districtId = profile.DistrictId,
            availabilityStatus = profile.AvailabilityStatus.ToString(),
        });

        foreach (var (requesterId, request) in recipients.Take(AvailabilityNotifyMaxRequesters))
        {
            await _notificationService.SendNotificationAsync(
                requesterId,
                "A compatible donor is available",
                $"A {profile.BloodGroup.ToLabel()} donor near your blood request at {request.HospitalName} just became available.",
                NotificationType.Availability,
                request.Id,
                metadata);
        }
    }

    private static DonorProfileDto MapToDto(DonorProfile profile, string? districtName, string? upazilaName)
    {
        return new DonorProfileDto(
            profile.Id,
            profile.UserId,
            profile.BloodGroup,
            profile.Gender,
            profile.DateOfBirth,
            profile.DistrictId,
            districtName,
            profile.UpazilaId,
            upazilaName,
            profile.Area,
            profile.CustomAddress,
            profile.LastDonationDate,
            profile.AvailabilityStatus,
            profile.VerificationStatus,
            profile.TotalDonationCount,
            profile.Latitude,
            profile.Longitude,
            profile.CreatedAt
        );
    }

}
