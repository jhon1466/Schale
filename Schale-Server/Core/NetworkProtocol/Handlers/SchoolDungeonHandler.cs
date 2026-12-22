using Schale.MX.Logic.Battles;
using AutoMapper;
using Microsoft.EntityFrameworkCore;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Data.ModelMapping;
using Schale.MX.NetworkProtocol;
using Schale.MX.GameLogic.Parcel;
using Schale.FlatData;
using Schale_Server.Core;
using Schale_Server.Services;

namespace Schale_Server.Core.NetworkProtocol.Handlers;

public class SchoolDungeonHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly SchoolDungeonManager _schoolDungeonManager;
    private readonly IMapper _mapper;

        private readonly MissionService _missions;

    public SchoolDungeonHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        SchoolDungeonManager schoolDungeonManager,
        IMapper mapper,
        MissionService missionService) : base(registry)
    {
        _missions = missionService;
        _sessionService = sessionService;
        _schoolDungeonManager = schoolDungeonManager;
        _mapper = mapper;
    }

    [ProtocolHandler(Protocol.SchoolDungeon_List)]
    public async Task<SchoolDungeonListResponse> List(
        SchaleDataContext db,
        SchoolDungeonListRequest request,
        SchoolDungeonListResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        response.SchoolDungeonStageHistoryDBList = db.GetAccountSchoolDungeonStageHistories(account.ServerId)
            .ToMapList(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.SchoolDungeon_EnterBattle)]
    public async Task<SchoolDungeonEnterBattleResponse> EnterBattle(
        SchaleDataContext db,
        SchoolDungeonEnterBattleRequest request,
        SchoolDungeonEnterBattleResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        response.ParcelResultDB = await _schoolDungeonManager.SchoolDungeonEnterStage(db, account, request.StageUniqueId);

        return response;
    }

    [ProtocolHandler(Protocol.SchoolDungeon_BattleResult)]
    public async Task<SchoolDungeonBattleResultResponse> BattleResult(
        SchaleDataContext db,
        SchoolDungeonBattleResultRequest request,
        SchoolDungeonBattleResultResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (historyDb, parcelResultDb, firstClearReward, threeStarReward) = await _schoolDungeonManager.SchoolDungeonBattleResult(db, account, request);

        response.SchoolDungeonStageHistoryDB = historyDb.ToMap(_mapper);
        if (request.Summary?.EndType == BattleEndType.Clear)
        {
            _missions.TickKills(db, account, request.Summary);
            response.MissionProgressDBs = _missions.UpdateMissionProgress(db, account, MissionCompleteConditionType.Achieve_ClearSchoolDungeonCount, 1);
            response.MissionProgressDBs.AddRange(_missions.UpdateMissionProgress(db, account, MissionCompleteConditionType.Reset_ClearGeneralSchoolDungeonCount, 1));
            await db.SaveChangesAsync();
        }
        response.LevelUpCharacterDBs = new();
        response.FirstClearReward = firstClearReward;
        response.ThreeStarReward = threeStarReward;
        response.ParcelResultDB = parcelResultDb;

        return response;
    }

    [ProtocolHandler(Protocol.SchoolDungeon_Retreat)]
    public async Task<SchoolDungeonRetreatResponse> Retreat(
        SchaleDataContext db,
        SchoolDungeonRetreatRequest request,
        SchoolDungeonRetreatResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        response.ParcelResultDB = await _schoolDungeonManager.SchoolDungeonRetreat(db, account, request.StageUniqueId);

        return response;
    }
}
