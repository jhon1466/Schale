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
using Schale_Server.Managers;
using Schale_Server.Services;

namespace Schale_Server.Core.NetworkProtocol.Handlers;

public class EquipmentHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly EquipmentManager _equipmentManager;
    private readonly IMapper _mapper;
    private readonly MissionService _missionService;

    public EquipmentHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        EquipmentManager equipmentManager,
        IMapper mapper,
        MissionService missionService) : base(registry)
    {
        _sessionService = sessionService;
        _equipmentManager = equipmentManager;
        _mapper = mapper;
        _missionService = missionService;
    }

    [ProtocolHandler(Protocol.Equipment_List)]
    public async Task<EquipmentItemListResponse> List(
        SchaleDataContext db,
        EquipmentItemListRequest request,
        EquipmentItemListResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        response.EquipmentDBs = db.GetAccountEquipments(account.ServerId).ToMapList(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Equipment_Equip)]
    public async Task<EquipmentItemEquipResponse> Equip(
        SchaleDataContext db,
        EquipmentItemEquipRequest request,
        EquipmentItemEquipResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (equippedCharacter, remainingStack, equippedEquipment) = await _equipmentManager.EquipmentEquip(db, account, request);

        response.CharacterDB = equippedCharacter.ToMap(_mapper);
        response.EquipmentDBs = remainingStack != null
            ? [equippedEquipment.ToMap(_mapper), remainingStack.ToMap(_mapper)]
            : [equippedEquipment.ToMap(_mapper)];

        return response;
    }

    [ProtocolHandler(Protocol.Equipment_LevelUp)]
    public async Task<EquipmentItemLevelUpResponse> LevelUp(
        SchaleDataContext db,
        EquipmentItemLevelUpRequest request,
        EquipmentItemLevelUpResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (targetEquipment, consumeResult) = await _equipmentManager.EquipmentLevelUp(db, account, request);

        response.EquipmentDB = targetEquipment.ToMap(_mapper);
        response.ConsumeResultDB = consumeResult;
        // Official's level-up always returns the updated currency (feeding costs gold) and ticks the equipment-growth missions.
        response.AccountCurrencyDB = db.GetAccountCurrencies(account.ServerId).FirstOrDefault()?.ToMap(_mapper);

        var updatedMissions = _missionService.UpdateMissionProgress(
            db, account, MissionCompleteConditionType.Achieve_EquipmentLevelUpCount);
        if (updatedMissions.Count > 0)
        {
            await db.SaveChangesAsync();
            response.MissionProgressDBs = updatedMissions;
        }

        return response;
    }

    [ProtocolHandler(Protocol.Equipment_TierUp)]
    public async Task<EquipmentItemTierUpResponse> TierUp(
        SchaleDataContext db,
        EquipmentItemTierUpRequest request,
        EquipmentItemTierUpResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (targetEquipment, parcelResult, consumeResult) = await _equipmentManager.EquipmentTierUp(db, account, request);

        response.EquipmentDB = targetEquipment.ToMap(_mapper);
        response.ParcelResultDB = parcelResult;
        response.ConsumeResultDB = consumeResult;

        var updatedMissions = _missionService.UpdateMissionProgress(
            db, account, MissionCompleteConditionType.Achieve_EquipmentTierUpCount);
        if (updatedMissions.Count > 0)
            response.MissionProgressDBs = updatedMissions;

        return response;
    }

    [ProtocolHandler(Protocol.Equipment_BatchGrowth)]
    public async Task<EquipmentBatchGrowthResponse> BatchGrowth(
        SchaleDataContext db,
        EquipmentBatchGrowthRequest request,
        EquipmentBatchGrowthResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (equipmentDBs, gearDB, consumeResultDB, parcelResultDB) = await _equipmentManager.EquipmentBatchGrowth(db, account, request);

        response.EquipmentDBs = equipmentDBs.ToMapList(_mapper);
        response.GearDB = gearDB?.ToMap(_mapper);
        response.ConsumeResultDB = consumeResultDB;
        response.ParcelResultDB = parcelResultDB;

        return response;
    }

    [ProtocolHandler(Protocol.Equipment_Sell)]
    public async Task<EquipmentItemSellResponse> Sell(
        SchaleDataContext db,
        EquipmentItemSellRequest request,
        EquipmentItemSellResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        // nothing in ItemExcel carries a sell price, so selling just discards the stacks
        var targetIds = request.TargetServerIds ?? [];
        var targets = db.GetAccountEquipments(account.ServerId).Where(x => targetIds.Contains(x.ServerId)).ToList();
        db.Equipments.RemoveRange(targets);
        await db.SaveChangesAsync();

        response.AccountCurrencyDB = db.GetAccountCurrencies(account.ServerId).FirstOrDefault()?.ToMap(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Equipment_Lock)]
    public async Task<EquipmentItemLockResponse> Lock(
        SchaleDataContext db,
        EquipmentItemLockRequest request,
        EquipmentItemLockResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var equipment = db.GetAccountEquipments(account.ServerId).FirstOrDefault(x => x.ServerId == request.TargetServerId);
        response.EquipmentDB = equipment.ToMap(_mapper);

        return response;
    }
}
