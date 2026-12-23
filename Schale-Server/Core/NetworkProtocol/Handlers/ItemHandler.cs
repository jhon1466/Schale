using Schale_Server.Services;
using AutoMapper;
using Microsoft.EntityFrameworkCore;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Data.ModelMapping;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Schale.MX.GameLogic.Parcel;
using Schale.FlatData;
using Schale_Server.Core;
using Schale_Server.Managers;

namespace Schale_Server.Core.NetworkProtocol.Handlers;

public class ItemHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly IMapper _mapper;
    private readonly ItemManager _itemManager;
    private readonly ExcelTableService _excelService;
    private readonly ILogger<ItemHandler> _logger;

    public ItemHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        IMapper mapper,
        ItemManager itemManager,
        ExcelTableService excelService,
        ILogger<ItemHandler> logger) : base(registry)
    {
        _sessionService = sessionService;
        _mapper = mapper;
        _itemManager = itemManager;
        _excelService = excelService;
        _logger = logger;
    }

    [ProtocolHandler(Protocol.Item_List)]
    public async Task<ItemListResponse> List(
        SchaleDataContext db,
        ItemListRequest request,
        ItemListResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var staleTokens = RecruitTokenCleaner.RemoveStale(db, account, _excelService);
        if (staleTokens > 0)
        {
            await db.SaveChangesAsync();
            _logger.LogInformation("Removed {Count} bulk-granted token(s) of closed recruitments for account {AccountId}", staleTokens, account.ServerId);
        }

        var items = db.GetAccountItems(account.ServerId).ToList();
        if (_excelService.IsTableComplete<ItemExcelT>())
        {
            var validIds = _excelService.GetTable<ItemExcelT>().Select(x => x.Id).ToHashSet();
            var unknown = items.Where(x => !validIds.Contains(x.UniqueId)).ToList();
            if (unknown.Count > 0)
            {
                // Client ItemObject..ctor dereferences ItemExcel without a null guard and hangs login if any item is missing from ExcelDB.
                _logger.LogWarning(
                    "Filtering {Count} item(s) with no ItemExcel entry for account {AccountId}: {UniqueIds}",
                    unknown.Count,
                    account.ServerId,
                    string.Join(", ", unknown.Select(x => x.UniqueId)));
                items = items.Where(x => validIds.Contains(x.UniqueId)).ToList();
            }
        }

        response.ItemDBs = items.ToMapList(_mapper);
        response.ExpiryItemDBs = [];

        return response;
    }

    [ProtocolHandler(Protocol.Item_Sell)]
    public async Task<ItemSellResponse> Sell(
        SchaleDataContext db,
        ItemSellRequest request,
        ItemSellResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        // nothing in ItemExcel carries a sell price, so selling just discards the stacks
        var targetIds = request.TargetServerIds ?? [];
        var targets = db.GetAccountItems(account.ServerId).Where(x => targetIds.Contains(x.ServerId)).ToList();
        db.Items.RemoveRange(targets);
        await db.SaveChangesAsync();

        response.AccountCurrencyDB = db.GetAccountCurrencies(account.ServerId).FirstMapTo(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Item_Lock)]
    public async Task<ItemLockResponse> Lock(
        SchaleDataContext db,
        ItemLockRequest request,
        ItemLockResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        // lock state lives client-side; the wire ItemDB has no field to carry it back anyway
        response.ItemDB = db.GetAccountItems(account.ServerId).Where(x => x.ServerId == request.TargetServerId).FirstMapTo(_mapper);

        return response;
    }

    [ProtocolHandler(Protocol.Item_SelectTicket)]
    public async Task<ItemSelectTicketResponse> SelectTicket(
        SchaleDataContext db,
        ItemSelectTicketRequest request,
        ItemSelectTicketResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (usedItem, parcelResultDB) = await _itemManager.SelectTicket(db, account, request);

        response.UsedItemDB = usedItem.ToMap(_mapper);
        response.ParcelResultDB = parcelResultDB;

        return response;
    }

    [ProtocolHandler(Protocol.Item_Consume)]
    public async Task<ItemConsumeResponse> Consume(
        SchaleDataContext db,
        ItemConsumeRequest request,
        ItemConsumeResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (usedItem, parcelResultDB) = await _itemManager.Consume(db, account, request);

        response.UsedItemDB = usedItem.ToMap(_mapper);
        response.NewParcelResultDB = parcelResultDB;

        return response;
    }

    [ProtocolHandler(Protocol.Item_BulkConsume)]
    public async Task<ItemBulkConsumeResponse> BulkConsume(
        SchaleDataContext db,
        ItemBulkConsumeRequest request,
        ItemBulkConsumeResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (usedItem, parcelInfos) = await _itemManager.BulkConsume(db, account, request);

        response.UsedItemDB = usedItem.ToMap(_mapper);
        response.ParcelInfosInMailBox = parcelInfos;

        return response;
    }

    [ProtocolHandler(Protocol.Item_AutoSynth)]
    public async Task<ItemAutoSynthResponse> AutoSynth(
        SchaleDataContext db,
        ItemAutoSynthRequest request,
        ItemAutoSynthResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var (itemDBParcel, equipmentDBParcel) = await _itemManager.AutoSynth(db, account, request);
            
        Dictionary<long, ItemDB> itemDB = _mapper.Map<Dictionary<long, ItemDB>>(itemDBParcel);
        Dictionary<long, EquipmentDB> eqDb = _mapper.Map<Dictionary<long, EquipmentDB>>(equipmentDBParcel);

        response.ParcelResultDB = new()
        {
            AccountDB = account.ToMap(_mapper),
            AccountCurrencyDB = db.GetAccountCurrencies(account.ServerId).FirstMapTo(_mapper),
            ItemDBs = itemDB,
            EquipmentDBs = eqDb
        };

        return response;
    }
}
