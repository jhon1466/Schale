using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.MX.NetworkProtocol;
using Schale_Server.Core;
using Schale_Server.Services;

namespace Schale_Server.Core.NetworkProtocol.Handlers;

public class DailyRecordHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly DailyRecordAttendanceService _dailyRecordAttendance;

    public DailyRecordHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        DailyRecordAttendanceService dailyRecordAttendance) : base(registry)
    {
        _sessionService = sessionService;
        _dailyRecordAttendance = dailyRecordAttendance;
    }

    [ProtocolHandler(Protocol.DailyRecord_Reward)]
    public async Task<DailyRecordRewardResponse> Reward(
        SchaleDataContext db,
        DailyRecordRewardRequest request,
        DailyRecordRewardResponse response)
    {
        // Daily record books ride on cash product purchases, which never happen here; official omits DailyRecordDBs from Account_Auth so the client never has a record to claim against.
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        return response;
    }

    [ProtocolHandler(Protocol.DailyRecord_ClaimStreakReward)]
    public async Task<DailyRecordClaimStreakRewardResponse> ClaimStreakReward(
        SchaleDataContext db,
        DailyRecordClaimStreakRewardRequest request,
        DailyRecordClaimStreakRewardResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var (parcelResult, record) = await _dailyRecordAttendance.ClaimStreakRewardAsync(db, account, request.StreakRecordId);
        response.ParcelResultDB = parcelResult;
        response.StreakRecordDB = record;
        return response;
    }

    [ProtocolHandler(Protocol.DailyRecord_RestoreStreakAttendance)]
    public async Task<DailyRecordRestoreStreakAttendanceResponse> RestoreStreakAttendance(
        SchaleDataContext db,
        DailyRecordRestoreStreakAttendanceRequest request,
        DailyRecordRestoreStreakAttendanceResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var (parcelResult, record) = await _dailyRecordAttendance.RestoreStreakAttendanceAsync(db, account, request.StreakRecordId);
        response.ParcelResultDB = parcelResult;
        response.StreakRecordDB = record;
        return response;
    }

    [ProtocolHandler(Protocol.DailyRecord_ClaimSeasonReward)]
    public async Task<DailyRecordClaimSeasonRewardResponse> ClaimSeasonReward(
        SchaleDataContext db,
        DailyRecordClaimSeasonRewardRequest request,
        DailyRecordClaimSeasonRewardResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var (parcelResult, record) = await _dailyRecordAttendance.ClaimSeasonRewardAsync(db, account, request.SeasonRecordId);
        response.ParcelResultDB = parcelResult;
        response.SeasonRecordDB = record;
        return response;
    }

    [ProtocolHandler(Protocol.DailyRecord_SupplementSeasonAttendance)]
    public async Task<DailyRecordSupplementSeasonAttendanceResponse> SupplementSeasonAttendance(
        SchaleDataContext db,
        DailyRecordSupplementSeasonAttendanceRequest request,
        DailyRecordSupplementSeasonAttendanceResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var (parcelResult, record) = await _dailyRecordAttendance.SupplementSeasonAttendanceAsync(db, account, request.SeasonRecordId, request.SupplementDays);
        response.ParcelResultDB = parcelResult;
        response.SeasonRecordDB = record;
        return response;
    }
}
