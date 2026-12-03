using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.MX.NetworkProtocol;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.GameLogic.Parcel;
using Schale.Data.GameModel;
using Schale_Server.Core;
using Schale_Server.Services;
using Schale.FlatData;

namespace Schale_Server.Core.NetworkProtocol.Handlers;

public class BattlePassHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly ExcelTableService _excelTableService;
    private readonly ParcelHandler _parcelHandler;
    private readonly BattlePassService _battlePassService;

    public BattlePassHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        ExcelTableService excelTableService,
        ParcelHandler parcelHandler,
        BattlePassService? battlePassService = null) : base(registry)
    {
        _sessionService = sessionService;
        _excelTableService = excelTableService;
        _parcelHandler = parcelHandler;
        _battlePassService = battlePassService ?? new BattlePassService(excelTableService);
    }

    [ProtocolHandler(Protocol.BattlePass_Check)]
    public async Task<BattlePassCheckResponse> Check(
        SchaleDataContext db,
        BattlePassCheckRequest request,
        BattlePassCheckResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var now = account.GameSettings.ServerDateTime();

        var battlePass = await _battlePassService.GetOrCreateAsync(db, account.ServerId, request.BattlePassId, now);

        response.HasNotReceiveReward =
            battlePass.ReceiveRewardLevel < battlePass.PassLevel ||
            (_battlePassService.IsPaidUnlocked(battlePass) && battlePass.ReceivePurchaseRewardLevel < battlePass.PassLevel);

        var maxLevel = _battlePassService.GetMaxLevel(request.BattlePassId);
        if (battlePass.PassLevel < maxLevel)
        {
            var bpMissionsById = _excelTableService.GetTable<BattlePassMissionExcelT>()
                .Where(x => x.BattlePassId == request.BattlePassId)
                .ToDictionary(x => x.Id, x => x);

            if (bpMissionsById.Count > 0)
            {
                var bpMissionIds = bpMissionsById.Keys.ToList();
                var completedProgresses = await db.MissionProgresses
                    .Where(x => x.AccountServerId == account.ServerId && x.Complete && bpMissionIds.Contains(x.MissionUniqueId))
                    .ToListAsync();

                var missionHistories = await db.MissionHistories
                    .Where(x => x.AccountServerId == account.ServerId && bpMissionIds.Contains(x.MissionUniqueId))
                    .ToListAsync();

                var claimedSet = missionHistories
                    .Where(h => bpMissionsById.TryGetValue(h.MissionUniqueId, out var excel) && !IsStale(excel.ResetType, h.CompleteTime, now))
                    .Select(h => h.MissionUniqueId)
                    .ToHashSet();

                response.HasCompleteMission = completedProgresses.Any(p =>
                    !claimedSet.Contains(p.MissionUniqueId) &&
                    bpMissionsById.TryGetValue(p.MissionUniqueId, out var excel) &&
                    !IsStale(excel.ResetType, p.StartTime, now));
            }
        }

        return response;
    }

    [ProtocolHandler(Protocol.BattlePass_GetInfo)]
    public async Task<BattlePassGetInfoResponse> GetInfo(
        SchaleDataContext db,
        BattlePassGetInfoRequest request,
        BattlePassGetInfoResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var now = account.GameSettings.ServerDateTime();

        var battlePass = await _battlePassService.GetOrCreateAsync(db, account.ServerId, request.BattlePassId, now);

        response.BattlePassInfo = BattlePassService.ToInfoDB(battlePass);

        return response;
    }

    [ProtocolHandler(Protocol.BattlePass_ReceiveReward)]
    public async Task<BattlePassReceiveRewardResponse> ReceiveReward(
        SchaleDataContext db,
        BattlePassReceiveRewardRequest request,
        BattlePassReceiveRewardResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var now = account.GameSettings.ServerDateTime();

        var battlePassInfoExcel = _battlePassService.GetSeasonInfo(request.BattlePassId);
        if (battlePassInfoExcel == null)
            throw new WebAPIException(WebAPIErrorCode.BattlePassSeasonNotOpen, "Battle Pass Info not found");

        var battlePass = await _battlePassService.GetOrCreateAsync(db, account.ServerId, request.BattlePassId, now);

        var rewardExcels = _excelTableService.GetTable<BattlePassRewardExcelT>();
        var parcels = new List<ParcelInfo>();

        if (battlePass.ReceiveRewardLevel < battlePass.PassLevel)
        {
            var newRewards = rewardExcels.Where(x =>
                x.RewardGroupId == battlePassInfoExcel.FreeRewardGroupID &&
                x.Level > battlePass.ReceiveRewardLevel &&
                x.Level <= battlePass.PassLevel);

            foreach (var reward in newRewards)
            {
                parcels.Add(new ParcelInfo
                {
                    Key = new ParcelKeyPair { Type = reward.RewardParcelType, Id = reward.RewardParcelUniqueId },
                    Amount = reward.RewardParcelAmount
                });
            }
            battlePass.ReceiveRewardLevel = battlePass.PassLevel;
        }

        if (_battlePassService.IsPaidUnlocked(battlePass) && battlePass.ReceivePurchaseRewardLevel < battlePass.PassLevel)
        {
            var newPaidRewards = rewardExcels.Where(x =>
                x.RewardGroupId == battlePassInfoExcel.PurchaseRewardGroupID &&
                x.Level > battlePass.ReceivePurchaseRewardLevel &&
                x.Level <= battlePass.PassLevel);

            foreach (var reward in newPaidRewards)
            {
                parcels.Add(new ParcelInfo
                {
                    Key = new ParcelKeyPair { Type = reward.RewardParcelType, Id = reward.RewardParcelUniqueId },
                    Amount = reward.RewardParcelAmount
                });
            }
            battlePass.ReceivePurchaseRewardLevel = battlePass.PassLevel;
        }

        if (parcels.Count > 0)
        {
            var parcelResolver = await _parcelHandler.BuildParcel(db, account, parcels);
            response.ParcelResult = parcelResolver.ParcelResult;
        }
        else
        {
            await db.SaveChangesAsync();
            response.ParcelResult = new ParcelResultDB();
        }

        response.BattlePassInfo = BattlePassService.ToInfoDB(battlePass);

        return response;
    }

    [ProtocolHandler(Protocol.BattlePass_BuyLevel)]
    public async Task<BattlePassBuyLevelResponse> BuyLevel(
        SchaleDataContext db,
        BattlePassBuyLevelRequest request,
        BattlePassBuyLevelResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var now = account.GameSettings.ServerDateTime();

        var battlePass = await _battlePassService.GetOrCreateAsync(db, account.ServerId, request.BattlePassId, now);

        // Levels are granted free and capped against BattlePassLevelExcel max level.
        _battlePassService.AddPassLevels(battlePass, request.BattlePassBuyLevelCount, now);

        await db.SaveChangesAsync();

        response.BattlePassInfo = BattlePassService.ToInfoDB(battlePass);

        // Client syncs currency off this response, so echo the current state back.
        var currency = await db.Currencies.FirstOrDefaultAsync(x => x.AccountServerId == account.ServerId);
        if (currency != null)
        {
            response.AccountCurrencyDB = new AccountCurrencyDB
            {
                AccountLevel = currency.AccountLevel,
                AcademyLocationRankSum = currency.AcademyLocationRankSum,
                CurrencyDict = currency.CurrencyDict,
                UpdateTimeDict = currency.UpdateTimeDict
            };
        }

        return response;
    }

    [ProtocolHandler(Protocol.BattlePass_MissionList)]
    public async Task<BattlePassMissionListResponse> MissionList(
        SchaleDataContext db,
        BattlePassMissionListRequest request,
        BattlePassMissionListResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var now = account.GameSettings.ServerDateTime();

        var bpMissionsById = _excelTableService.GetTable<BattlePassMissionExcelT>()
            .Where(x => x.BattlePassId == request.BattlePassId)
            .ToDictionary(x => x.Id, x => x);

        var bpMissionIds = bpMissionsById.Keys.ToList();

        var missionProgresses = await db.MissionProgresses
            .Where(x => x.AccountServerId == account.ServerId && bpMissionIds.Contains(x.MissionUniqueId))
            .ToListAsync();

        var missionHistories = await db.MissionHistories
            .Where(x => x.AccountServerId == account.ServerId && bpMissionIds.Contains(x.MissionUniqueId))
            .ToListAsync();

        var claimedIds = missionHistories
            .Where(h => bpMissionsById.TryGetValue(h.MissionUniqueId, out var excel) && !IsStale(excel.ResetType, h.CompleteTime, now))
            .Select(h => h.MissionUniqueId)
            .Distinct()
            .ToList();
        var claimedSet = claimedIds.ToHashSet();

        response.MissionHistoryUniqueIds = claimedIds;

        response.ProgressDBs = missionProgresses
            .Where(x => !claimedSet.Contains(x.MissionUniqueId)
                && bpMissionsById.TryGetValue(x.MissionUniqueId, out var excel)
                && !IsStale(excel.ResetType, x.StartTime, now))
            .GroupBy(x => x.MissionUniqueId)
            .Select(g => g.OrderByDescending(x => x.Complete).ThenByDescending(x => x.StartTime).First())
            .Select(x => new MissionProgressDB
            {
                MissionUniqueId = x.MissionUniqueId,
                ProgressParameters = x.ProgressParameters,
                StartTime = x.StartTime,
                Complete = x.Complete,
                ServerId = x.ServerId,
                AccountServerId = x.AccountServerId
            }).ToList();

        return response;
    }

    [ProtocolHandler(Protocol.BattlePass_MissionSingleReward)]
    public async Task<BattlePassMissionSingleRewardResponse> MissionSingleReward(
        SchaleDataContext db,
        BattlePassMissionSingleRewardRequest request,
        BattlePassMissionSingleRewardResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var now = account.GameSettings.ServerDateTime();

        var missionExcel = _excelTableService.GetTable<BattlePassMissionExcelT>()
            .FirstOrDefault(x => x.BattlePassId == request.BattlePassId && x.Id == request.MissionUniqueId);

        if (missionExcel == null)
            throw new WebAPIException(WebAPIErrorCode.DataEntityNotFound, "Battle Pass mission not found");

        var matchingProgresses = await db.MissionProgresses
            .Where(x => x.AccountServerId == account.ServerId && x.MissionUniqueId == request.MissionUniqueId)
            .ToListAsync();

        var missionProgress = matchingProgresses.FirstOrDefault(x => x.Complete);
        if (missionProgress == null)
            throw new WebAPIException(WebAPIErrorCode.MissionCannotComplete, "Battle Pass mission is not complete");

        var battlePass = await _battlePassService.GetOrCreateAsync(db, account.ServerId, request.BattlePassId, now);

        db.MissionProgresses.RemoveRange(matchingProgresses);

        db.MissionHistories.Add(new MissionHistoryDBServer
        {
            AccountServerId = account.ServerId,
            MissionUniqueId = missionProgress.MissionUniqueId,
            CompleteTime = now
        });

        // Pass missions pay out in BattlePassExp parcels; routing through BuildParcel populates DisplaySequence / ParcelForMission so the client shows the reward modal.
        if (missionExcel.BattlePassExpAmount > 0)
        {
            var parcelResolver = await _parcelHandler.BuildParcel(db, account, [
                new ParcelInfo
                {
                    Key = new ParcelKeyPair { Type = ParcelType.BattlePassExp, Id = request.BattlePassId },
                    Amount = missionExcel.BattlePassExpAmount
                }
            ]);
            response.ParcelResultDB = parcelResolver.ParcelResult;
        }
        else
        {
            await db.SaveChangesAsync();
            response.ParcelResultDB = new ParcelResultDB();
        }

        // Official's wire history carries only these two members - the detailed capture shows ServerId and AccountServerId omitted.
        response.AddedHistoryDB = new MissionHistoryDB
        {
            MissionUniqueId = missionProgress.MissionUniqueId,
            CompleteTime = now
        };
        response.BattlePassInfo = BattlePassService.ToInfoDB(battlePass);

        return response;
    }

    [ProtocolHandler(Protocol.BattlePass_MissionMultipleReward)]
    public async Task<BattlePassMissionMultipleRewardResponse> MissionMultipleReward(
        SchaleDataContext db,
        BattlePassMissionMultipleRewardRequest request,
        BattlePassMissionMultipleRewardResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        var now = account.GameSettings.ServerDateTime();

        var missionExcels = _excelTableService.GetTable<BattlePassMissionExcelT>()
            .Where(x => x.BattlePassId == request.BattlePassId
                && (request.MissionCategory == MissionCategory.All || x.Category == request.MissionCategory))
            .ToDictionary(x => x.Id, x => x);

        var targetProgresses = db.MissionProgresses
            .Where(x => x.AccountServerId == account.ServerId && x.Complete)
            .ToList()
            .Where(x => missionExcels.TryGetValue(x.MissionUniqueId, out var excel) && !IsStale(excel.ResetType, x.StartTime, now))
            .ToList();

        var battlePass = await _battlePassService.GetOrCreateAsync(db, account.ServerId, request.BattlePassId, now);

        var distinctTargets = targetProgresses
            .GroupBy(p => p.MissionUniqueId)
            .Select(g => g.First())
            .ToList();

        var addedHistory = new List<MissionHistoryDB>();
        long totalExp = 0;
        foreach (var progress in distinctTargets)
        {
            totalExp += missionExcels[progress.MissionUniqueId].BattlePassExpAmount;

            db.MissionHistories.Add(new MissionHistoryDBServer
            {
                AccountServerId = account.ServerId,
                MissionUniqueId = progress.MissionUniqueId,
                CompleteTime = now
            });
            addedHistory.Add(new MissionHistoryDB
            {
                MissionUniqueId = progress.MissionUniqueId,
                CompleteTime = now
            });
        }

        db.MissionProgresses.RemoveRange(targetProgresses);

        if (totalExp > 0)
        {
            var parcelResolver = await _parcelHandler.BuildParcel(db, account, [
                new ParcelInfo
                {
                    Key = new ParcelKeyPair { Type = ParcelType.BattlePassExp, Id = request.BattlePassId },
                    Amount = totalExp
                }
            ]);
            response.ParcelResultDB = parcelResolver.ParcelResult;
        }
        else
        {
            await db.SaveChangesAsync();
            response.ParcelResultDB = new ParcelResultDB();
        }

        response.AddedHistoryDBs = addedHistory;
        response.BattlePassInfo = BattlePassService.ToInfoDB(battlePass);

        return response;
    }

    private static bool IsStale(MissionResetType reset, DateTime timestamp, DateTime now)
    {
        var (day, week) = MissionService.WindowStarts(now);
        return reset switch
        {
            MissionResetType.Daily => timestamp < day,
            MissionResetType.Weekly => timestamp < week,
            _ => false
        };
    }
}
