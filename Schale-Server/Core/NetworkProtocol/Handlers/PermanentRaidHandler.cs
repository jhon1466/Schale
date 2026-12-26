using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Schale_Server.Core;
using Schale_Server.GameClient;
using Schale_Server.Services;
using Schale.Services;

namespace Schale_Server.Core.NetworkProtocol.Handlers;

public class PermanentRaidHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly ExcelTableService _excelService;
    private readonly PermanentRaidService _raids;

    public PermanentRaidHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        ExcelTableService excelService,
        PermanentRaidService raids) : base(registry)
    {
        _sessionService = sessionService;
        _excelService = excelService;
        _raids = raids;
    }

    [ProtocolHandler(Protocol.PermanentRaid_Lobby)]
    public async Task<PermanentRaidLobbyResponse> Lobby(
        SchaleDataContext db,
        PermanentRaidLobbyRequest request,
        PermanentRaidLobbyResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        // MaxValue lock dates read as "the lock never starts", so every managed group stays open.
        response.BossManageDBs = _excelService.GetTable<PermanentRaidManageExcelT>()
            .Select(x => new PermanentRaidBossManageDB { GroupType = x.Type, LockStartDate = DateTime.MaxValue, LockEndDate = DateTime.MaxValue })
            .ToList();
        response.BestScoreHistoryDBs = _raids.BestScores(db, account);
        response.BattleHistoryDB = await _raids.CurrentRun(db, account);

        return response;
    }

    [ProtocolHandler(Protocol.PermanentRaid_EnterBattle)]
    public async Task<PermanentRaidEnterBattleResponse> EnterBattle(
        SchaleDataContext db,
        PermanentRaidEnterBattleRequest request,
        PermanentRaidEnterBattleResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        if (request.AssistUseInfo != null)
        {
            var assist = SchaleService.GetAssistCharacter(request.AssistUseInfo.EchelonType)
                .FirstOrDefault(x => x.AssistCharacterServerId == request.AssistUseInfo.CharacterDBId);
            response.AssistCharacterDB = RaidService.FinishingAssistCharacterInfo(assist, request.AssistUseInfo);
        }

        response.BattleHistoryDB = await _raids.Enter(db, account, request.StageId, request.AssistUseInfo);

        return response;
    }

    [ProtocolHandler(Protocol.PermanentRaid_EndBattle)]
    public async Task<PermanentRaidEndBattleResponse> EndBattle(
        SchaleDataContext db,
        PermanentRaidEndBattleRequest request,
        PermanentRaidEndBattleResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        (response.BattleHistoryDB, response.ScoreInfo) = await _raids.EndBattle(db, account, request.Summary);

        return response;
    }

    [ProtocolHandler(Protocol.PermanentRaid_GiveUp)]
    public async Task<PermanentRaidGiveUpResponse> GiveUp(
        SchaleDataContext db,
        PermanentRaidGiveUpRequest request,
        PermanentRaidGiveUpResponse response)
    {
        await _raids.GiveUp(db, await _sessionService.GetAuthenticatedUser(db, request.SessionKey));
        return response;
    }
}
